using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TextDownloader.Core;

internal static class ComXTests
{
    private const int NewsId = 15627;
    private const int ChapterId = 480341;
    private const int LaterChapterId = 480101;
    private const string Title = "Синтетический комикс";
    private static readonly Uri Source = new($"https://com-x.life/reader/{NewsId}/{ChapterId}");
    private static readonly Uri Catalog = new($"https://com-x.life/{NewsId}-example-comic.html");
    private static readonly Uri OtherChapter = new($"https://com-x.life/reader/{NewsId}/{ChapterId + 1}");
    private static readonly Uri LockedChapter = new($"https://com-x.life/reader/{NewsId}/{ChapterId + 2}");
    private static readonly Uri LaterChapter = new($"https://com-x.life/reader/{NewsId}/{LaterChapterId}");
    private static readonly string[] ImagePaths = [$"{NewsId}/{ChapterId}/b.jpg", $"{NewsId}/{ChapterId}/a.jpg"];
    private static readonly Uri[] ImageUrls = ImagePaths.Select(path => new Uri("https://img.com-x.life/comix/" + path)).ToArray();
    private static readonly Uri[] FallbackImageUrls = ImagePaths.Select(path => new Uri("https://rus.com-x.life/comix/" + path)).ToArray();
    private static readonly string LaterImagePath = $"{NewsId}/{LaterChapterId}/b.png";
    private static readonly Uri LaterImageUrl = new("https://img.com-x.life/comix/" + LaterImagePath);
    private static readonly byte[] LaterPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNoYmAAAAGKAINfSy7TAAAAAElFTkSuQmCC");
    private static readonly (string MediaType, byte[] Bytes)[] Images =
    [
        ("image/jpeg", Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODwwQFxQYGBcUFhYaHSUfGhsjHBYWICwgIyYnKSopGR8tMC0oMCUoKSj/" +
            "2wBDAQcHBwoIChMKChMoGhYaKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCj/wAARCAACAAEDASIAAhEBAxEB/" +
            "8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABQf/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/" +
            "9oADAMBAAIRAxEAPwCXgAF7f//Z")),
        ("image/webp", Convert.FromBase64String("UklGRjoAAABXRUJQVlA4IC4AAACQAQCdASoBAAIAAUAmJaACdLoAA5gA/vW4f/wG6+LaZf/k2X/k2X/k2X/JOAAA")),
    ];

    public static async Task PreviewAndExportAsync()
    {
        using (var defaultRegistry = new SupportedStorySource())
        using (var sessionRegistry = SupportedStorySource.CreateFactory()(TimeSpan.Zero))
        {
            Check(defaultRegistry.CanHandle(Source) && sessionRegistry.CanHandle(Source), "Com-X is missing from a source registry.");
            foreach (string value in new[]
            {
                $"https://com-x.life.example.invalid/reader/{NewsId}/{ChapterId}",
                $"https://user:secret@com-x.life/reader/{NewsId}/{ChapterId}",
                $"https://com-x.life:9443/reader/{NewsId}/{ChapterId}",
                $"https://com-x.life/ru/reader/{NewsId}/{ChapterId}",
                $"https://com-x.life/reader/{NewsId}",
                $"https://com-x.life/reader/{NewsId}/0",
            })
                Check(!defaultRegistry.CanHandle(new Uri(value)), $"Rejected Com-X address was accepted: {value}");
        }

        using var folder = new TemporaryDirectory();
        using var handler = new ReaderHandler { RejectFirstPrimaryImage = true };
        using var source = new SupportedStorySource([new ComXSource(handler, TimeSpan.Zero)]);
        var downloader = new StoryDownloader(source, Path.Combine(folder.Path, "cache"));
        var decoratedUrl = new Uri(Source.AbsoluteUri + "?tracking=1#chapter");
        var preview = await downloader.PreviewAsync(decoratedUrl, false, CancellationToken.None);
        Equal(Source, preview.Url);
        Equal(2, preview.TotalPages);
        Check(preview.Title.Contains(Title, StringComparison.Ordinal), "Preview lost the comic title.");
        Sequence(new[] { Source }, handler.Calls);

        handler.Calls.Clear();
        var book = await downloader.DownloadAsync(decoratedUrl, false, false, null, CancellationToken.None);
        Equal(Source, book.SourceUrl);
        Equal(2, book.PageCount);
        var chapter = book.ComicChapters?.Single() ?? throw new InvalidOperationException("The selected chapter is missing.");
        Equal(Source, chapter.SourceUrl);
        Equal(2, chapter.Pages.Count);
        Check(book.Title.Contains(Title, StringComparison.Ordinal), "Export lost the comic title.");
        Sequence(FallbackImageUrls.Prepend(ImageUrls[0]).Prepend(Source), handler.Calls);
        await VerifyExportAsync(book, Path.Combine(folder.Path, "output"), Images);
    }

    private static async Task VerifyExportAsync(BookDocument book, string output,
        IReadOnlyList<(string MediaType, byte[] Bytes)> images)
    {
        var files = await BookExporter.ExportAsync(book, output, BookFormat.Both, CancellationToken.None);
        await ChapterExportTests.VerifyComicExportsAsync(files, book, images);
    }

    public static async Task FollowingChaptersAsync()
    {
        using var folder = new TemporaryDirectory();
        string cache = Path.Combine(folder.Path, "cache");
        var progress = new CaptureProgress();
        using (var challenged = SeriesHandler(challengeUrl: LaterChapter))
        using (var source = new SupportedStorySource([new ComXSource(challenged, TimeSpan.Zero)]))
        {
            await ThrowsAsync<IOException>(() => new StoryDownloader(source, cache)
                .DownloadAsync(Source, false, false, progress, CancellationToken.None));
            Sequence(ImageUrls.Prepend(Source).Append(LaterChapter), challenged.Calls);
        }

        var checkpoint = progress.Values.Select(report => report.Checkpoint).OfType<DownloadCheckpoint>().LastOrDefault()
            ?? throw new InvalidOperationException("No continuation checkpoint was recorded.");
        Equal(Source, checkpoint.AttemptStartUrl);
        Equal(Source, checkpoint.LastSuccessfulPageUrl);
        Equal(LaterChapter, checkpoint.PendingPageUrl);

        using var recovered = SeriesHandler();
        var browser = new ReaderBrowser(target => target == Source
            ? (Source, recovered.Html) : (LaterChapter, recovered.LaterHtml!));
        using var resumedSource = new SupportedStorySource([new ComXSource(recovered, TimeSpan.Zero, browser)]);
        var book = await new StoryDownloader(resumedSource, cache).DownloadAsync(Source, false, false, null,
            CancellationToken.None, new DownloadRecovery(checkpoint, null));
        Equal(Source, book.SourceUrl);
        Equal(Title, book.Title);
        Equal(3, book.PageCount);
        var chapters = book.ComicChapters ?? throw new InvalidOperationException("The selected and following chapters are missing.");
        Sequence(new[] { Source, LaterChapter }, chapters.Select(chapter => chapter.SourceUrl));
        Sequence(new[] { Source, LaterChapter }, browser.Calls);
        Sequence(new[] { LaterImageUrl }, recovered.Calls);
        await VerifyExportAsync(book, Path.Combine(folder.Path, "output"), [Images[0], Images[1], ("image/png", LaterPng)]);
    }

    public static async Task CatalogSelectionAsync()
    {
        using var folder = new TemporaryDirectory();
        using var handler = SeriesHandler();
        using var source = new SupportedStorySource([new ComXSource(handler, TimeSpan.Zero)]);
        IComicStorySource comicSource = source;
        Check(comicSource.CanListComicChapters(Source), "The Com-X catalog is missing from the source registry.");
        var catalog = await comicSource.GetComicCatalogAsync(Source, false, CancellationToken.None);
        Equal(Title, catalog.Title);
        Sequence(new[] { LockedChapter, OtherChapter, Source, LaterChapter }, catalog.Chapters.Select(chapter => chapter.SourceUrl));
        Sequence(new[] { "1", "1", "1", "2" }, catalog.Chapters.Select(chapter => chapter.Volume));
        Sequence(new[] { "6", "7", "8", "9" }, catalog.Chapters.Select(chapter => chapter.Number));
        Sequence(new[] { false, true, true, true }, catalog.Chapters.Select(chapter => chapter.IsAvailable));
        Sequence(catalog.Chapters.Skip(2).Select(chapter => chapter.Id),
            catalog.DefaultChapterIds ?? throw new InvalidOperationException("The catalog omitted the default reader suffix."));
        Sequence(new[] { Source, Catalog }, handler.Calls);

        string id = LaterChapterId.ToString(CultureInfo.InvariantCulture);
        Equal(id, catalog.Chapters[^1].Id);
        var downloader = new StoryDownloader(source, folder.Path);
        foreach (string[] ids in new[] { new[] { id, "99999999" }, new[] { id, catalog.Chapters[0].Id },
                     new[] { id, id }, Array.Empty<string>() })
        {
            handler.Calls.Clear();
            await ThrowsAsync<InvalidDataException>(() => downloader.DownloadAsync(Source, false, false, null,
                CancellationToken.None, new DownloadRecovery(null, null) { ComicChapterIds = ids }));
            Check(handler.Calls.All(uri => uri == Source || uri == Catalog), "An invalid selection started downloading chapters.");
        }

        handler.Calls.Clear();
        var book = await downloader.DownloadAsync(Source, false, false, null, CancellationToken.None,
            new DownloadRecovery(null, null) { ComicChapterIds = [id] });
        var selected = book.ComicChapters?.Single() ?? throw new InvalidOperationException("The selected chapter is missing.");
        Equal(1, book.PageCount);
        Equal(LaterChapter, selected.SourceUrl);
        Equal("2", selected.Volume);
        Equal("9", selected.Number);
        Sequence(new[] { Source, Catalog, LaterChapter, LaterImageUrl }, handler.Calls);
        Sequence(LaterPng, await File.ReadAllBytesAsync(selected.Pages.Single().FilePath));
    }

    public static async Task RejectChapterNavigationAsync()
    {
        string foreign = $"/reader/{NewsId + 1}/{LaterChapterId}";
        await RejectSeriesAsync(SeriesHandler(firstNext: foreign), reachedLater: false);
        await RejectSeriesAsync(SeriesHandler(firstIndex: 2), reachedLater: true);
        await RejectSeriesAsync(SeriesHandler(firstIndex: 2, laterIndex: 1), reachedLater: true);
        await RejectSeriesAsync(SeriesHandler(firstIndex: 2, laterIndex: 1, laterNext: Source.AbsolutePath), reachedLater: true);
        await RejectSeriesAsync(SeriesHandler(laterPrevious: OtherChapter.AbsolutePath), reachedLater: true);
    }

    private static async Task RejectSeriesAsync(ReaderHandler handler, bool reachedLater)
    {
        using (handler)
        using (var folder = new TemporaryDirectory())
        using (var source = new ComXSource(handler, TimeSpan.Zero))
        {
            await ThrowsAsync<InvalidDataException>(() => new StoryDownloader(source, folder.Path)
                .DownloadAsync(Source, false, false, null, CancellationToken.None));
            Sequence(reachedLater ? new[] { Source, LaterChapter } : new[] { Source },
                handler.Calls.Where(uri => uri.Host == Source.Host));
        }
    }

    private static ReaderHandler SeriesHandler(string? firstNext = null, int firstIndex = 1, int laterIndex = 0,
        string? laterNext = null, string? laterPrevious = null, Uri? challengeUrl = null) => new()
    {
        Html = ReaderHtml(next: firstNext ?? LaterChapter.AbsolutePath, previous: OtherChapter.AbsolutePath + "#last",
            chapterIndex: firstIndex, totalChapters: 10),
        LaterHtml = ReaderHtml(chapterId: LaterChapterId, canonical: LaterChapter, pages: 1, images: [LaterImagePath],
            next: laterNext ?? Catalog.AbsoluteUri, previous: laterPrevious ?? Source.AbsolutePath + "#last",
            chapterIndex: laterIndex, totalChapters: 10),
        CatalogHtml = ChapterCatalogHtml(),
        ChallengeUrl = challengeUrl,
    };

    private static string ChapterCatalogHtml()
    {
        var chapters = new[]
        {
            new { id = LaterChapterId, posi = 0, pages = 1, title = "2 - 9", volume = 2, number = 9, date = "03.01.2026" },
            new { id = ChapterId, posi = 1, pages = 2, title = "1 - 8", volume = 1, number = 8, date = "02.01.2026" },
            new { id = ChapterId + 1, posi = 2, pages = 1, title = "1 - 7", volume = 1, number = 7, date = "01.01.2026" },
            new { id = ChapterId + 2, posi = 3, pages = 0, title = "1 - 6", volume = 1, number = 6, date = "31.12.2025" },
        };
        string data = JsonSerializer.Serialize(new { news_id = NewsId, title = Title, chapters });
        return $"""
            <html><head>
              <title>{Title}</title>
              <link rel="canonical" href="{Catalog}">
              <script>window.__DATA__ = {data};</script>
            </head><body><header class="page__header"><h1>{Title}</h1></header></body></html>
            """;
    }

    public static async Task RejectForeignOrIncompleteAsync()
    {
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(newsId: NewsId + 1) });
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(chapterId: ChapterId + 1) });
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(canonical: OtherChapter) });
        await RejectAsync(new ReaderHandler { ResponseUrl = new Uri("https://example.invalid" + Source.AbsolutePath) });
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(host: "img.com-x.life.example.invalid") });
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(images: [ImagePaths[0], "https://example.invalid/foreign.png"]) });
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(images: [ImagePaths[0], ImagePaths[0]]) });
        await RejectAsync(new ReaderHandler { Html = ReaderHtml(pages: ImagePaths.Length + 1) });
        await RejectAsync(new ReaderHandler { IncorrectImageLength = true }, requestedFirstImage: true);
    }

    private static async Task RejectAsync(ReaderHandler handler, bool requestedFirstImage = false)
    {
        using (handler)
        using (var folder = new TemporaryDirectory())
        using (var source = new ComXSource(handler, TimeSpan.Zero))
        {
            await ThrowsAsync<InvalidDataException>(() => new StoryDownloader(source, folder.Path)
                .DownloadAsync(Source, false, false, null, CancellationToken.None));
            Sequence(requestedFirstImage ? new[] { Source, ImageUrls[0] } : new[] { Source }, handler.Calls);
        }
    }

    public static async Task BrowserRecoveryAsync()
    {
        using var folder = new TemporaryDirectory();
        var progress = new CaptureProgress();
        using (var handler = new ReaderHandler { ChallengeUrl = Source })
        using (var source = new ComXSource(handler, TimeSpan.Zero))
        {
            Check(source.CanReadInBrowser(Source), "The application cannot continue this chapter in the browser.");
            await ThrowsAsync<Exception>(() => new StoryDownloader(source, folder.Path)
                .DownloadAsync(Source, false, false, progress, CancellationToken.None));
            Sequence(new[] { Source }, handler.Calls);
        }
        DownloadCheckpoint checkpoint = progress.Values
            .Select(report => report.Checkpoint).OfType<DownloadCheckpoint>().LastOrDefault()
            ?? throw new InvalidOperationException("No recovery checkpoint was recorded before requesting the reader.");
        Equal(Source, checkpoint.AttemptStartUrl);
        Equal(Source, checkpoint.PendingPageUrl);
        Equal<Uri?>(null, checkpoint.LastSuccessfulPageUrl);
        var recovery = new DownloadRecovery(checkpoint, null);

        foreach (var browser in new[]
        {
            new ReaderBrowser(OtherChapter, ReaderHtml()),
            new ReaderBrowser(new Uri("https://example.invalid" + Source.AbsolutePath), ReaderHtml()),
            new ReaderBrowser(new Uri("http://com-x.life" + Source.AbsolutePath), ReaderHtml()),
            new ReaderBrowser(Source, ReaderHtml(canonical: OtherChapter)),
        })
        {
            using var handler = new ReaderHandler();
            using var source = new ComXSource(handler, TimeSpan.Zero, browser);
            await ThrowsAsync<InvalidDataException>(() => new StoryDownloader(source, folder.Path)
                .DownloadAsync(Source, false, false, null, CancellationToken.None, recovery));
            Sequence(new[] { Source }, browser.Calls);
            Sequence(Array.Empty<Uri>(), handler.Calls);
        }

        using var resumedHandler = new ReaderHandler();
        var resumedBrowser = new ReaderBrowser(Source, ReaderHtml());
        using var resumedSource = new ComXSource(resumedHandler, TimeSpan.Zero, resumedBrowser);
        var book = await new StoryDownloader(resumedSource, folder.Path)
            .DownloadAsync(Source, false, false, null, CancellationToken.None, recovery);
        Equal(2, book.PageCount);
        Sequence(new[] { Source }, resumedBrowser.Calls);
        Sequence(ImageUrls, resumedHandler.Calls);
    }

    private static string ReaderHtml(int newsId = NewsId, int chapterId = ChapterId, Uri? canonical = null,
        string host = "img.com-x.life", int pages = 2, string[]? images = null, string? next = null,
        string? previous = null, int? chapterIndex = null, int? totalChapters = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["news_id"] = newsId,
            ["chapter_id"] = chapterId,
            ["post_title"] = Title,
            ["host"] = host,
            ["host_ru"] = "rus.com-x.life",
            ["pages"] = pages,
            ["images"] = images ?? ImagePaths,
        };
        if (chapterIndex is int index)
        {
            fields["chapter_index"] = index;
            fields["chapters_total"] = totalChapters;
            fields["next"] = next;
            fields["prev"] = previous;
            fields["post_link"] = Catalog.AbsoluteUri;
        }
        string data = JsonSerializer.Serialize(fields);
        string nextLink = next?.StartsWith("/reader/", StringComparison.Ordinal) == true
            ? $"<a rel=\"next\" href=\"{WebUtility.HtmlEncode(next)}\">Далее</a>" : "";
        return $"""
            <html><head>
              <title>Читать {Title} — 1 - {(chapterId == LaterChapterId ? 9 : 8)}</title>
              <link rel="canonical" href="{canonical ?? Source}">
              <script>window.__DATA__ = {data}; window.other=42;</script>
            </head><body>{nextLink}</body></html>
            """;
    }

    private sealed class ReaderHandler : HttpMessageHandler
    {
        public List<Uri> Calls { get; } = [];
        public string Html { get; init; } = ReaderHtml();
        public string? LaterHtml { get; init; }
        public string? CatalogHtml { get; init; }
        public Uri? ResponseUrl { get; init; }
        public Uri? ChallengeUrl { get; init; }
        public bool RejectFirstPrimaryImage { get; init; }
        public bool IncorrectImageLength { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Equal(HttpMethod.Get, request.Method);
            Uri uri = request.RequestUri!;
            Calls.Add(uri);
            string? html = uri == Source ? Html : uri == LaterChapter ? LaterHtml : uri == Catalog ? CatalogHtml : null;
            if (html is not null)
            {
                bool challenge = uri == ChallengeUrl;
                var response = new HttpResponseMessage(challenge ? HttpStatusCode.Found : HttpStatusCode.OK)
                {
                    RequestMessage = ResponseUrl is null ? request : new HttpRequestMessage(HttpMethod.Get, ResponseUrl),
                    Content = new StringContent(html, Encoding.UTF8, "text/html"),
                };
                if (challenge) response.Headers.Location = new Uri("/_c?t=fixture", UriKind.Relative);
                return Task.FromResult(response);
            }

            if (uri == LaterImageUrl)
            {
                Equal(LaterChapter, request.Headers.Referrer);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(LaterPng), RequestMessage = request });
            }
            Equal(Source, request.Headers.Referrer);
            if (RejectFirstPrimaryImage && uri == ImageUrls[0])
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request });
            int index = Array.IndexOf(ImageUrls, uri);
            if (RejectFirstPrimaryImage && index < 0) index = Array.IndexOf(FallbackImageUrls, uri);
            Check(index >= 0, $"Unexpected Com-X request: {uri}");
            var content = new ByteArrayContent(Images[index].Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            if (IncorrectImageLength) content.Headers.ContentLength = Images[index].Bytes.Length + 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    private sealed class ReaderBrowser(Func<Uri, (Uri Actual, string Html)> read) : IReadingBrowser
    {
        public List<Uri> Calls { get; } = [];

        public ReaderBrowser(Uri actual, string html) : this(_ => (actual, html)) { }

        public Task<T> ReadPageAsync<T>(Uri target, Func<Uri, string, T> readPage, CancellationToken token) where T : class
        {
            token.ThrowIfCancellationRequested();
            Calls.Add(target);
            var (actual, html) = read(target);
            return Task.FromResult(readPage(actual, html));
        }
    }

    private sealed class CaptureProgress : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Values { get; } = [];

        public void Report(DownloadProgress value) => Values.Add(value);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("TextDownloader-ComX-").FullName;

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
