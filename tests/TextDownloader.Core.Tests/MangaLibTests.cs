using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TextDownloader.Core;

internal static class MangaLibTests
{
    private const int MangaId = 987654;
    private const string Slug = "example-manhwa";
    private const string SlugUrl = "987654--" + Slug;
    private const string Title = "Синтетическая манхва";
    private const string ApiPath = "/api/manga/" + SlugUrl;
    private static readonly Uri Source = new("https://mangalib.me/ru/manga/" + SlugUrl);
    private static readonly Uri Example = new("https://mangalib.me/ru/manga/184230--akademi-peulleieoleul-jug-yeossda");
    private static readonly string[] ImagePaths = [ImagePath(101, 1), ImagePath(101, 2), ImagePath(103, 1), ImagePath(201, 1)];
    private static readonly byte[][] Pngs = new[]
    {
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGOQZGAAAABPABoSAV74AAAAAElFTkSuQmCC",
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNwY2AAAADWAEfF6ng8AAAAAElFTkSuQmCC",
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNoYmAAAAGKAINfSy7TAAAAAElFTkSuQmCC",
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGO4w8AAAAKYAN3rxP+VAAAAAElFTkSuQmCC",
    }.Select(Convert.FromBase64String).ToArray();

    public static async Task PreviewAndExportAsync()
    {
        using (var defaultRegistry = new SupportedStorySource())
        using (var sessionRegistry = SupportedStorySource.CreateFactory()(TimeSpan.Zero))
        {
            Check(defaultRegistry.CanHandle(Example), "The MangaLib title is missing from the default registry.");
            Check(sessionRegistry.CanHandle(Example), "The application source factory does not accept the MangaLib title.");
            foreach (string bad in new[]
            {
                "https://mangalib.me.example.invalid/ru/manga/" + SlugUrl,
                "https://user:secret@mangalib.me/ru/manga/" + SlugUrl,
                "https://mangalib.me:9443/ru/manga/" + SlugUrl,
                "https://mangalib.me/ru/manga/",
                "https://mangalib.me/ru/catalog",
            })
                Check(!defaultRegistry.CanHandle(new Uri(bad)), $"Unexpected title URL accepted: {bad}");
        }

        using var folder = new TemporaryDirectory();
        using var handler = new MangaHandler();
        using var source = new SupportedStorySource([new MangaLibSource(handler, TimeSpan.Zero)]);
        var downloader = new StoryDownloader(source, Path.Combine(folder.Path, "cache"));
        var decoratedUrl = new Uri(Source.AbsoluteUri + "?tracking=1#title");
        var preview = await downloader.PreviewAsync(decoratedUrl, false, CancellationToken.None);
        Equal(Source, preview.Url);
        Equal(Title, preview.Title);
        Check(handler.Calls.All(uri => uri.Host == "api.cdnlibs.org" && uri.AbsolutePath != ApiPath + "/chapter"),
            "The title preview started downloading chapter data or images.");

        handler.Calls.Clear();
        var book = await downloader.DownloadAsync(decoratedUrl, false, false, null, CancellationToken.None);
        Equal(Source, book.SourceUrl);
        Equal(Title, book.Title);
        Equal(4, book.PageCount);
        var chapters = book.ComicChapters ?? throw new InvalidOperationException("The comic model was not returned.");
        Sequence(new[] { 2, 1, 1 }, chapters.Select(chapter => chapter.Pages.Count));
        Sequence(ImagePaths, handler.ImageCalls);
        Sequence(new[] { "1:2:", "1:10.5:7", "2:1:" }, handler.ChapterCalls);
        Sequence(Pngs.Select(Convert.ToHexString), chapters.SelectMany(chapter => chapter.Pages)
            .Select(page => Convert.ToHexString(File.ReadAllBytes(page.FilePath))));

        string output = Path.Combine(folder.Path, "output");
        var images = Pngs.Select(bytes => ("image/png", bytes)).ToArray();
        var first = await BookExporter.ExportAsync(book, output, BookFormat.Both, CancellationToken.None);
        await ChapterExportTests.VerifyComicExportsAsync(first, book, images);
        var firstBytes = first.ToDictionary(path => path, File.ReadAllBytes);

        string occupied = Path.ChangeExtension(first[1], null) + " (2).cbz";
        const string sentinel = "Existing archive";
        await File.WriteAllTextAsync(occupied, sentinel);
        var second = await BookExporter.ExportAsync(book, output, BookFormat.Fb2, CancellationToken.None);
        await ChapterExportTests.VerifyComicExportsAsync(second, book, images);
        var third = await BookExporter.ExportAsync(book, output, BookFormat.Epub, CancellationToken.None);
        await ChapterExportTests.VerifyComicExportsAsync(third, book, images);
        var published = first.Concat(second).Concat(third).ToArray();
        Equal(6, published.Distinct().Count());
        Equal(sentinel, await File.ReadAllTextAsync(occupied));
        foreach (var original in firstBytes)
            Sequence(original.Value, await File.ReadAllBytesAsync(original.Key));
        await File.WriteAllBytesAsync(chapters[0].Pages[0].FilePath, Pngs[1]);
        await ThrowsAsync<InvalidDataException>(() => BookExporter.ExportAsync(book, output, BookFormat.Epub, CancellationToken.None));
        Sequence(published.Append(occupied).Order(), Directory.GetFiles(output).Order());
        Check(!Directory.EnumerateDirectories(output).Any(), "Comic export left staging directories.");
    }

    public static async Task RejectForeignOrIncompleteAsync()
    {
        await RejectAsync(new MangaHandler { ForeignManga = true }, expectedImageRequests: 0);
        await RejectAsync(new MangaHandler { InvalidPageUrl = "https://example.invalid/stolen.png" }, expectedImageRequests: 0);
        await RejectAsync(new MangaHandler { InvalidPageNumber = 3 }, expectedImageRequests: 0);
        await RejectAsync(new MangaHandler { NonImageResponse = true }, expectedImageRequests: 1);
    }

    public static async Task CatalogSelectionAsync()
    {
        using var folder = new TemporaryDirectory();
        using var handler = new MangaHandler();
        using var source = new SupportedStorySource([new MangaLibSource(handler, TimeSpan.Zero)]);
        IComicStorySource comicSource = source;
        Check(comicSource.CanListComicChapters(Source), "The MangaLib catalog is missing from the source registry.");
        var catalog = await comicSource.GetComicCatalogAsync(Source, false, CancellationToken.None);
        Equal(Title, catalog.Title);
        Sequence(new[] { "1:2", "1:10.5", "1:11", "2:1" }, catalog.Chapters.Select(chapter => chapter.Id));
        Sequence(new[] { true, true, false, true }, catalog.Chapters.Select(chapter => chapter.IsAvailable));
        Sequence(new[] { "1", "1", "1", "2" }, catalog.Chapters.Select(chapter => chapter.Volume));
        Sequence(new[] { "2", "10.5", "11", "1" }, catalog.Chapters.Select(chapter => chapter.Number));
        Check(catalog.Chapters.All(chapter => chapter.SourceUrl.Host == Source.Host), "The catalog contains foreign chapter links.");
        Check(!handler.ChapterCalls.Any() && !handler.ImageCalls.Any(), "Listing chapters fetched chapter details or images.");

        var downloader = new StoryDownloader(source, folder.Path);
        foreach (string[] ids in new[] { new[] { "1:2", "1:11" }, new[] { "1:2", "99:99" }, Array.Empty<string>() })
        {
            handler.Calls.Clear();
            await ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(Source, false, false, null,
                CancellationToken.None, new DownloadRecovery(null, null) { ComicChapterIds = ids }));
            Check(!handler.ChapterCalls.Any() && !handler.ImageCalls.Any(), "An invalid selection started downloading chapters.");
        }

        handler.Calls.Clear();
        var book = await downloader.DownloadAsync(Source, false, false, null, CancellationToken.None,
            new DownloadRecovery(null, null) { ComicChapterIds = ["2:1", "1:2"] });
        var chapters = book.ComicChapters ?? throw new InvalidOperationException("The selected manga chapters are missing.");
        Equal(3, book.PageCount);
        Sequence(new[] { "1", "2" }, chapters.Select(chapter => chapter.Volume));
        Sequence(new[] { "2", "1" }, chapters.Select(chapter => chapter.Number));
        Sequence(new[] { "1:2:", "2:1:" }, handler.ChapterCalls);
        Sequence(new[] { ImagePaths[0], ImagePaths[1], ImagePaths[3] }, handler.ImageCalls);
    }

    public static async Task SplitExportsAsync()
    {
        using var folder = new TemporaryDirectory();
        using var handler = new MangaHandler();
        using var source = new MangaLibSource(handler, TimeSpan.Zero);
        var book = await new StoryDownloader(source, Path.Combine(folder.Path, "cache"))
            .DownloadAsync(Source, false, false, null, CancellationToken.None);
        var loaded = book.ComicChapters ?? throw new InvalidOperationException("The split export fixture has no chapters.");
        ComicChapter[] chapters =
        [
            loaded[0] with { Volume = "10" },
            loaded[1] with { Volume = null, Number = null },
            loaded[2] with { Volume = "10" },
        ];
        book = book with { ComicChapters = chapters };

        var volumes = await BookExporter.ExportAsync(book, Path.Combine(folder.Path, "volumes"), BookFormat.Fb2,
            ComicExportMode.ByVolume, CancellationToken.None);
        Equal(4, volumes.Count);
        await VerifySplitPieceAsync(volumes.Take(2).ToArray(), book, "Том 10", [chapters[0], chapters[2]],
            [Pngs[0], Pngs[1], Pngs[3]]);
        await VerifySplitPieceAsync(volumes.Skip(2).ToArray(), book, "Без тома", [chapters[1]], [Pngs[2]]);

        string output = Path.Combine(folder.Path, "chapters");
        Directory.CreateDirectory(output);
        string occupied = Path.Combine(output, book.Title + " - Глава 2.cbz");
        const string sentinel = "Existing archive";
        await File.WriteAllTextAsync(occupied, sentinel);
        var split = await BookExporter.ExportAsync(book, output, BookFormat.Epub, ComicExportMode.ByChapter, CancellationToken.None);
        Equal(6, split.Count);
        await VerifySplitPieceAsync(split.Take(2).ToArray(), book, "Том 10, глава 2", [chapters[0]], [Pngs[0], Pngs[1]], " (2)");
        await VerifySplitPieceAsync(split.Skip(2).Take(2).ToArray(), book, "Глава 2", [chapters[1]], [Pngs[2]], " (2)");
        await VerifySplitPieceAsync(split.Skip(4).ToArray(), book, "Том 10, глава 1", [chapters[2]], [Pngs[3]], " (2)");
        Equal(sentinel, await File.ReadAllTextAsync(occupied));

        var before = split.ToDictionary(path => path, File.ReadAllBytes);
        await File.WriteAllBytesAsync(chapters[2].Pages[0].FilePath, Pngs[0]);
        await ThrowsAsync<InvalidDataException>(() => BookExporter.ExportAsync(book, output, BookFormat.Both,
            ComicExportMode.ByChapter, CancellationToken.None));
        Sequence(split.Append(occupied).Order(), Directory.GetFiles(output).Order());
        Check(!Directory.EnumerateDirectories(output).Any(), "A failed split export left staging directories.");
        foreach (var original in before)
            Sequence(original.Value, await File.ReadAllBytesAsync(original.Key));
    }

    private static async Task VerifySplitPieceAsync(IReadOnlyList<string> paths, BookDocument original, string label,
        ComicChapter[] chapters, byte[][] images, string collisionSuffix = "")
    {
        string title = original.Title + " - " + label;
        Sequence(new[] { title + collisionSuffix, title + collisionSuffix }, paths.Select(Path.GetFileNameWithoutExtension));
        var piece = original with { Title = title, ComicChapters = chapters, PageCount = images.Length };
        await ChapterExportTests.VerifyComicExportsAsync(paths, piece, images.Select(bytes => ("image/png", bytes)).ToArray());
    }

    private static async Task RejectAsync(MangaHandler handler, int expectedImageRequests)
    {
        using (handler)
        using (var folder = new TemporaryDirectory())
        using (var source = new MangaLibSource(handler, TimeSpan.Zero))
        {
            await ThrowsAsync<InvalidDataException>(() => new StoryDownloader(source, folder.Path)
                .DownloadAsync(Source, false, false, null, CancellationToken.None));
            Equal(expectedImageRequests, handler.ImageCalls.Count());
        }
    }

    public static async Task ResumeAndCacheIntegrityAsync()
    {
        using var folder = new TemporaryDirectory();
        using (var cancellation = new CancellationTokenSource())
        using (var blocked = new MangaHandler { HoldPath = ImagePaths[1] })
        using (var source = new MangaLibSource(blocked, TimeSpan.Zero))
        {
            var downloading = new StoryDownloader(source, folder.Path).DownloadAsync(Source, false, false, null, cancellation.Token);
            await blocked.HoldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => downloading);
            Sequence(ImagePaths.Take(2), blocked.ImageCalls);
        }

        using (var resumed = new MangaHandler())
        using (var source = new MangaLibSource(resumed, TimeSpan.Zero))
        {
            var book = await new StoryDownloader(source, folder.Path).DownloadAsync(Source, false, false, null, CancellationToken.None);
            Equal(4, book.PageCount);
            Sequence(ImagePaths.Skip(1), resumed.ImageCalls);
            await File.WriteAllBytesAsync(book.ComicChapters![0].Pages[0].FilePath, Pngs[1]);
        }

        using (var repaired = new MangaHandler())
        using (var source = new MangaLibSource(repaired, TimeSpan.Zero))
        {
            var book = await new StoryDownloader(source, folder.Path).DownloadAsync(Source, false, false, null, CancellationToken.None);
            Equal(4, book.PageCount);
            Equal(ImagePaths[0], repaired.ImageCalls.First());
            Sequence(Pngs[0], await File.ReadAllBytesAsync(book.ComicChapters![0].Pages[0].FilePath));
        }
    }

    private static string ImagePath(int chapter, int page)
    {
        string extension = chapter == 101 && page == 2 ? "jpg" : "png";
        return $"/manga/{Slug}/chapters/{chapter}/{page}.{extension}";
    }

    private sealed class MangaHandler : HttpMessageHandler
    {
        public List<Uri> Calls { get; } = [];
        public IEnumerable<string> ImageCalls => Calls.Where(uri => uri.Host == "img3.cdnlibs.org").Select(uri => uri.AbsolutePath);
        public IEnumerable<string> ChapterCalls => Calls.Where(uri => uri.AbsolutePath == ApiPath + "/chapter").Select(ChapterKey);
        public TaskCompletionSource HoldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? HoldPath { get; init; }
        public bool ForeignManga { get; init; }
        public string? InvalidPageUrl { get; init; }
        public int? InvalidPageNumber { get; init; }
        public bool NonImageResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Equal(HttpMethod.Get, request.Method);
            Uri uri = request.RequestUri!;
            Calls.Add(uri);
            if (uri.Host == "api.cdnlibs.org")
            {
                Check(request.Headers.TryGetValues("Site-Id", out var site) && site.Single() == "1", "MangaLib site header is missing.");
                return uri.AbsolutePath switch
                {
                    ApiPath => Json(new { id = MangaId, slug = Slug, slug_url = SlugUrl, name = "Synthetic manhwa", rus_name = Title, model = "manga", site = 1 }),
                    ApiPath + "/chapters" => Json(new[]
                    {
                        IndexChapter(201, 4, "2", "1", Branch(201, null)),
                        IndexChapter(104, 3, "1", "11", Branch(104, null, false)),
                        IndexChapter(102, 2, "1", "10.5", Branch(102, null, false), Branch(103, 7)),
                        IndexChapter(101, 1, "1", "2", Branch(105, 9), Branch(101, null)),
                    }),
                    ApiPath + "/chapter" => ChapterKey(uri) switch
                    {
                        "1:2:" => Chapter(101, "1", "2", null, 2, ForeignManga, InvalidPageUrl, InvalidPageNumber),
                        "1:10.5:7" => Chapter(103, "1", "10.5", 7, 1),
                        "2:1:" => Chapter(201, "2", "1", null, 1),
                        _ => throw new InvalidOperationException($"Unexpected chapter request: {uri}"),
                    },
                    _ => throw new InvalidOperationException($"Unexpected API request: {uri}"),
                };
            }

            int index = Array.IndexOf(ImagePaths, uri.AbsolutePath);
            if (uri.Host != "img3.cdnlibs.org" || index < 0)
                throw new InvalidOperationException($"Unexpected image request: {uri}");
            if (uri.AbsolutePath == HoldPath)
            {
                HoldStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            var content = new ByteArrayContent(NonImageResponse ? Encoding.UTF8.GetBytes("<html>Unavailable</html>") : Pngs[index]);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        private static string ChapterKey(Uri uri)
        {
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
            return $"{query["volume"]}:{query["number"]}:{query.GetValueOrDefault("branch_id")}";
        }

        private static object Branch(int id, int? branchId, bool? open = null) =>
            new { id, branch_id = branchId, restricted_view = open is null ? null : new { is_open = open.Value } };

        private static object IndexChapter(int id, int index, string volume, string number, params object[] branches) =>
            new { id, index, item_number = index, volume, number, name = "Глава " + number, branches_count = branches.Length, branches };

        private static HttpResponseMessage Chapter(int id, string volume, string number, int? branchId, int pageCount,
            bool foreignManga = false, string? invalidPageUrl = null, int? invalidPageNumber = null) =>
            Json(new
            {
                id,
                manga_id = foreignManga ? MangaId + 1 : MangaId,
                volume,
                number,
                branch_id = branchId,
                type = "chapter",
                name = "Глава " + number,
                pages = Enumerable.Range(1, pageCount).Reverse().Select(page => new
                {
                    chapter_id = id,
                    slug = page == 2 ? invalidPageNumber ?? page : page,
                    url = page == 2 && invalidPageUrl is not null ? invalidPageUrl : "/" + ImagePath(id, page),
                }),
            });

        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { data }), Encoding.UTF8, "application/json"),
        };
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("TextDownloader-MangaLib-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected [{expected}], got [{actual}].");

    private static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual) =>
        Check(expected.SequenceEqual(actual), $"Expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
