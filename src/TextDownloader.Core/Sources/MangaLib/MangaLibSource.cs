using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TextDownloader.Core;

/// <summary>Reads open MangaLib chapters and caches their images for comic book export.</summary>
public sealed class MangaLibSource : IComicStorySource
{
    private static readonly Uri Site = new("https://mangalib.me/");
    private static readonly Uri Api = new("https://api.cdnlibs.org/");
    private static readonly Uri Images = new("https://img3.cdnlibs.org/");
    private static readonly Regex TitlePath = new(@"^/(?:ru/)?manga/(?<slug>[a-zA-Z0-9][a-zA-Z0-9_-]{0,199})/?$", RegexOptions.CultureInvariant);
    private static readonly Regex ChapterNumber = new(@"^[0-9]+(?:\.[0-9]+)?$", RegexOptions.CultureInvariant);
    private const int MaxChapters = 10000;
    private const int MaxChapterPages = 10000;
    private const long MaxJsonBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _client;
    private readonly TimeSpan _delay;
    private readonly PageRequestThrottle _throttle;
    private readonly IProgress<DownloadLogEvent>? _log;
    private readonly ComicImageCache _imageCache;

    public MangaLibSource(HttpMessageHandler? handler = null, TimeSpan? delay = null)
        : this(handler, delay ?? TimeSpan.FromSeconds(1), new PageRequestThrottle(), null) { }

    internal MangaLibSource(HttpMessageHandler? handler, TimeSpan delay, PageRequestThrottle throttle,
        IProgress<DownloadLogEvent>? log)
    {
        _client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false
        });
        _delay = delay;
        _throttle = throttle;
        _log = log;
        _imageCache = new ComicImageCache((target, token) => SendAsync(target, image: true, token), "MangaLib", RequestTimeout);
    }

    public bool CanHandle(Uri uri) => GetTitleSlug(uri) is not null;
    public bool CanRecover(Uri uri) => false;
    public Uri NormalizeToFirstPage(Uri uri) => new(Site, "ru/manga/" + (GetTitleSlug(uri)
        ?? throw new ArgumentException("Укажите ссылку на произведение MangaLib.")));
    public StorySourceInfo Describe(Uri uri) => new("MangaLib");
    public string DescribePreview(StoryPage page) => "Открытые главы будут сохранены в EPUB с оглавлением и в CBZ.";

    public async Task<StoryPage> GetPageAsync(Uri uri, bool confirmAdult, CancellationToken cancellationToken)
    {
        Uri titleUrl = NormalizeToFirstPage(uri);
        string slug = GetTitleSlug(titleUrl)!;
        Title title = await GetTitleAsync(slug, confirmAdult, cancellationToken).ConfigureAwait(false);
        Chapter[] chapters = await GetChaptersAsync(slug, cancellationToken).ConfigureAwait(false);
        int closed = chapters.Count(chapter => !chapter.IsAvailable);
        string description = AccessSummary(chapters.Length - closed, closed);
        if (title.Summary.Length > 0) description += "\n\n" + title.Summary;
        return new StoryPage(titleUrl, 1, title.Name, title.Author, description, null, null);
    }

    public async Task<ComicCatalog> GetComicCatalogAsync(Uri url, bool confirmAdult, CancellationToken token)
    {
        Uri titleUrl = NormalizeToFirstPage(url);
        string slug = GetTitleSlug(titleUrl)!;
        Title title = await GetTitleAsync(slug, confirmAdult, token).ConfigureAwait(false);
        Chapter[] chapters = await GetChaptersAsync(slug, token).ConfigureAwait(false);
        return new ComicCatalog(title.Name, Array.AsReadOnly(chapters.Select(chapter => new ComicCatalogChapter(
            chapter.SelectionId, chapter.Title, chapter.Volume, chapter.Number, ReaderUrl(titleUrl, chapter),
            chapter.IsAvailable)).ToArray()));
    }

    public async Task<BookDocument> DownloadBookAsync(Uri url, bool confirmAdult, bool refresh, string cacheDirectory,
        IProgress<DownloadProgress>? progress, CancellationToken cancellationToken, DownloadRecovery? recovery = null)
    {
        Uri titleUrl = NormalizeToFirstPage(url);
        string slug = GetTitleSlug(titleUrl)!;
        progress?.Report(new DownloadProgress(0, null, "Читаем список глав MangaLib…"));
        Title title = await GetTitleAsync(slug, confirmAdult, cancellationToken).ConfigureAwait(false);
        Chapter[] catalog = await GetChaptersAsync(slug, cancellationToken).ConfigureAwait(false);
        Chapter[] available = catalog.Where(chapter => chapter.IsAvailable).ToArray();
        Chapter[] chapters = available;
        Uri[][]? selectedImages = null;
        if (recovery?.ComicChapterIds is { } selection)
        {
            var ids = selection.ToHashSet(StringComparer.Ordinal);
            chapters = available.Where(chapter => ids.Contains(chapter.SelectionId)).ToArray();
            if (ids.Count == 0 || ids.Count != selection.Count || chapters.Length != ids.Count)
                throw new InvalidDataException("Одна или несколько выбранных глав MangaLib недоступны.");

            selectedImages = new Uri[chapters.Length][];
            for (int index = 0; index < chapters.Length; index++)
            {
                progress?.Report(new DownloadProgress(0, null,
                    $"Проверяем выбранную главу {index + 1} из {chapters.Length}…"));
                selectedImages[index] = await GetImagesAsync(slug, title, chapters[index], cancellationToken).ConfigureAwait(false);
            }
        }
        if (chapters.Length == 0) throw new InvalidDataException("У произведения MangaLib нет открытых глав.");
        progress?.Report(new DownloadProgress(0, null, selectedImages is null
            ? AccessSummary(available.Length, catalog.Length - available.Length)
            : $"Выбранных глав: {chapters.Length}."));

        string cache = StoryCacheLayout.MangaLib(Path.GetFullPath(cacheDirectory), titleUrl);
        var comicChapters = new List<ComicChapter>(chapters.Length);
        int completed = 0;
        bool useCache = !refresh;
        for (int index = 0; index < chapters.Length; index++)
        {
            Chapter chapter = chapters[index];
            progress?.Report(new DownloadProgress(completed, null, $"Получаем список страниц · {chapter.Title}"));
            Uri[] imageUrls = selectedImages?[index] ??
                await GetImagesAsync(slug, title, chapter, cancellationToken).ConfigureAwait(false);
            int? total = index == chapters.Length - 1 ? completed + imageUrls.Length : null;
            string chapterCache = Path.Combine(cache, chapter.Id.ToString(CultureInfo.InvariantCulture));
            var pages = new ComicPage[imageUrls.Length];
            for (int i = 0; i < pages.Length; i++)
            {
                ComicPage? page = useCache
                    ? await _imageCache.ReadAsync(chapterCache, imageUrls[i], cancellationToken).ConfigureAwait(false) : null;
                bool cached = page is not null;
                if (page is null)
                {
                    useCache = false;
                    progress?.Report(new DownloadProgress(completed, total,
                        $"{chapter.Title} · получаем страницу {i + 1} из {pages.Length}"));
                    page = await _imageCache.DownloadAsync(chapterCache, imageUrls[i], cancellationToken).ConfigureAwait(false);
                }
                pages[i] = page;
                completed++;
                progress?.Report(new DownloadProgress(completed, total,
                    $"{chapter.Title} · страница {i + 1} из {pages.Length} {(cached ? "из кеша" : "загружена")}"));
            }
            comicChapters.Add(new ComicChapter(chapter.Title, ReaderUrl(titleUrl, chapter), Array.AsReadOnly(pages))
            {
                Volume = chapter.Volume,
                Number = chapter.Number
            });
        }

        progress?.Report(new DownloadProgress(completed, completed, "Страницы проверены. Подготавливаем EPUB и CBZ."));
        return new BookDocument(title.Name, title.Author, titleUrl, [], completed)
        {
            ComicChapters = comicChapters.AsReadOnly(),
            ComicTitle = title.Name
        };
    }

    private async Task<Title> GetTitleAsync(string slug, bool confirmAdult, CancellationToken token)
    {
        JsonElement data = await GetDataAsync(slug,
            "?fields%5B%5D=summary&fields%5B%5D=type_id&fields%5B%5D=authors", token).ConfigureAwait(false);
        long id = RequiredId(data, "id");
        string? actualSlug = Text(data, "slug");
        int separator = slug.IndexOf("--", StringComparison.Ordinal);
        bool matches = separator > 0 && long.TryParse(slug.AsSpan(0, separator), out long requestedId)
            ? id == requestedId
            : string.Equals(slug, actualSlug, StringComparison.OrdinalIgnoreCase);
        if (!matches || actualSlug is null || GetTitleSlug(new Uri(Site, "ru/manga/" + Uri.EscapeDataString(actualSlug))) is null)
            throw new InvalidDataException("MangaLib вернул сведения о другом произведении.");
        if (!confirmAdult && string.Equals(Text(Property(data, "ageRestriction"), "label"), "18+", StringComparison.Ordinal))
            throw new AgeConfirmationRequiredException("MangaLib");
        string title = Text(data, "rus_name") ?? Text(data, "name")
            ?? throw new InvalidDataException("MangaLib не указал название произведения.");
        JsonElement authors = Property(data, "authors");
        string? author = authors.ValueKind == JsonValueKind.Array
            ? string.Join(", ", authors.EnumerateArray().Select(a => Text(a, "rus_name") ?? Text(a, "name")).OfType<string>())
            : null;
        var summary = new StringBuilder();
        AppendSummary(Property(data, "summary"), summary);
        return new Title(id, actualSlug, title, author is { Length: > 0 } ? author : null, summary.ToString().Trim());
    }

    private async Task<Chapter[]> GetChaptersAsync(string slug, CancellationToken token)
    {
        JsonElement data = await GetDataAsync(slug, "/chapters", token).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > MaxChapters)
            throw new InvalidDataException("MangaLib вернул некорректный список глав.");

        var chapters = new List<Chapter>();
        var coordinates = new HashSet<(decimal Volume, decimal Number)>();
        var ids = new HashSet<long>();
        foreach (JsonElement row in data.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            JsonElement branches = Property(row, "branches");
            if (branches.ValueKind != JsonValueKind.Array || branches.GetArrayLength() == 0)
                throw new InvalidDataException("MangaLib не указал варианты перевода главы.");
            JsonElement branch = branches.EnumerateArray().Where(b => !IsClosed(b))
                .OrderBy(b => Property(b, "branch_id").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                .FirstOrDefault();
            bool isAvailable = branch.ValueKind != JsonValueKind.Undefined;

            var (volume, volumeNumber) = ReadChapterNumber(row, "volume");
            var (number, chapterNumber) = ReadChapterNumber(row, "number");
            long id = isAvailable ? RequiredId(branch, "id") : 0;
            long? branchId = Property(branch, "branch_id").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                ? null : RequiredId(branch, "branch_id");
            if (!coordinates.Add((volumeNumber, chapterNumber)) || (isAvailable && !ids.Add(id)))
                throw new InvalidDataException("MangaLib вернул повторяющиеся главы.");
            string chapterTitle = $"Том {volume}, глава {number}";
            if (Text(row, "name") is { } name) chapterTitle += " · " + name;
            chapters.Add(new Chapter(id, branchId, volume, number, volumeNumber, chapterNumber, chapterTitle, isAvailable));
        }
        return chapters.OrderBy(c => c.VolumeNumber).ThenBy(c => c.ChapterNumber).ToArray();
    }

    private async Task<Uri[]> GetImagesAsync(string slug, Title title, Chapter chapter, CancellationToken token)
    {
        string branch = chapter.BranchId is { } id ? "&branch_id=" + id.ToString(CultureInfo.InvariantCulture) : "";
        JsonElement data = await GetDataAsync(slug, $"/chapter?volume={chapter.Volume}&number={chapter.Number}{branch}", token)
            .ConfigureAwait(false);
        if (RequiredId(data, "manga_id") != title.Id || RequiredId(data, "id") != chapter.Id ||
            ReadChapterNumber(data, "volume").Value != chapter.VolumeNumber ||
            ReadChapterNumber(data, "number").Value != chapter.ChapterNumber ||
            (chapter.BranchId is { } selected && RequiredId(data, "branch_id") != selected))
            throw new InvalidDataException("MangaLib вернул страницы другой главы.");
        if (IsClosed(data))
            throw new InvalidDataException($"Доступ к главе изменился. {chapter.Title} сейчас закрыта.");
        JsonElement pages = Property(data, "pages");
        if (pages.ValueKind != JsonValueKind.Array || pages.GetArrayLength() is 0 or > MaxChapterPages)
            throw new InvalidDataException($"MangaLib не вернул страницы. {chapter.Title}.");

        var urls = new Uri[pages.GetArrayLength()];
        var unique = new HashSet<Uri>();
        foreach (JsonElement page in pages.EnumerateArray())
        {
            long position = RequiredId(page, "slug");
            if (position > urls.Length || urls[position - 1] is not null || RequiredId(page, "chapter_id") != chapter.Id)
                throw new InvalidDataException("MangaLib вернул неполную или повторяющуюся последовательность страниц.");
            Uri image = ImageUrl(Text(page, "url"), title.Slug, chapter);
            if (!unique.Add(image)) throw new InvalidDataException("MangaLib вернул повторяющийся адрес изображения.");
            urls[position - 1] = image;
        }
        return urls;
    }

    private async Task<JsonElement> GetDataAsync(string slug, string suffix, CancellationToken token)
    {
        using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestStop.CancelAfter(RequestTimeout);
        try
        {
            using HttpResponseMessage response = await SendAsync(new Uri(Api, "api/manga/" + slug + suffix),
                image: false, requestStop.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxJsonBytes)
                throw new InvalidDataException("Ответ MangaLib превышает допустимый размер.");
            await response.Content.LoadIntoBufferAsync(MaxJsonBytes).WaitAsync(requestStop.Token).ConfigureAwait(false);
            await using Stream input = await response.Content.ReadAsStreamAsync(requestStop.Token).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(input, cancellationToken: requestStop.Token).ConfigureAwait(false);
            JsonElement data = Property(document.RootElement, "data");
            if (data.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                throw new InvalidDataException("MangaLib не вернул данные.");
            return data.Clone();
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("MangaLib вернул некорректный ответ.", error);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("MangaLib не ответил вовремя.", error);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri target, bool image, CancellationToken token)
    {
        Uri original = target;
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            request.Headers.Referrer = Site;
            request.Headers.UserAgent.ParseAdd("TextDownloader/1.0");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(image ? "image/*" : "application/json"));
            if (!image)
            {
                request.Headers.Add("Site-Id", "1");
                request.Headers.Add("Origin", Site.GetLeftPart(UriPartial.Authority));
            }

            await _throttle.EnterAsync(_delay, token).ConfigureAwait(false);
            HttpResponseMessage response;
            try
            {
                _log?.Report(new(DownloadLogLevel.Detail, "GET " + StoryRedirect.DescribeLocation(target)));
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            finally { _throttle.Exit(); }

            try
            {
                _log?.Report(new(DownloadLogLevel.Detail, $"MangaLib · HTTP {(int)response.StatusCode}"));
                Uri actual = response.RequestMessage?.RequestUri ?? target;
                if (!ValidTransportAddress(original, actual, image))
                    throw new InvalidDataException("MangaLib вернул ответ с неподдерживаемого адреса.");
                if (response.IsSuccessStatusCode) return response;
                if (!StoryRedirect.IsRedirect(response.StatusCode))
                    throw new HttpRequestException($"MangaLib · HTTP {(int)response.StatusCode}.", null, response.StatusCode);

                target = StoryRedirect.ReadLocation(actual, response, redirects);
                if (!ValidTransportAddress(original, target, image))
                    throw new InvalidDataException("MangaLib перенаправил запрос за пределы ожидаемого адреса.");
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
        }
    }

    private static bool ValidTransportAddress(Uri original, Uri target, bool image) =>
        IsHttps(target) && (image ? IsImageHost(target.Host) : target.Host == Api.Host) &&
        original.PathAndQuery == target.PathAndQuery;

    private static string? GetTitleSlug(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Host is not ("mangalib.me" or "www.mangalib.me")) return null;
        Match match = TitlePath.Match(uri.AbsolutePath);
        return match.Success ? match.Groups["slug"].Value.ToLowerInvariant() : null;
    }

    private static Uri ImageUrl(string? value, string slug, Chapter chapter)
    {
        if (value is not null && value.StartsWith("//manga/", StringComparison.Ordinal)) value = value[1..];
        Uri? image = null;
        if (value is not null)
            image = value.StartsWith("/manga/", StringComparison.Ordinal)
                ? new Uri(Images, value) : Uri.TryCreate(value, UriKind.Absolute, out Uri? absolute) ? absolute : null;
        string prefix = "/manga/" + slug + "/chapters/";
        string idPath = prefix + chapter.Id.ToString(CultureInfo.InvariantCulture) + "/";
        string numberedPath = prefix + chapter.Volume + "-" + chapter.Number + "/";
        if (image is null || !IsHttps(image) || !IsImageHost(image.Host) ||
            !(image.AbsolutePath.StartsWith(idPath, StringComparison.Ordinal) ||
              image.AbsolutePath.StartsWith(numberedPath, StringComparison.Ordinal)) ||
            image.AbsolutePath.EndsWith('/'))
            throw new InvalidDataException("MangaLib вернул неподдерживаемый адрес изображения главы.");
        return image;
    }

    private static bool IsHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static bool IsImageHost(string host) =>
        host is "img3.cdnlibs.org" or "img3.cdnrulib.link" or "img2.imglib.info";

    private static Uri ReaderUrl(Uri title, Chapter chapter)
    {
        string path = title.AbsolutePath + $"/v{chapter.Volume}/c{chapter.Number}";
        if (chapter.BranchId is { } branch) path += "?branch_id=" + branch.ToString(CultureInfo.InvariantCulture);
        return new Uri(Site, path);
    }

    private static string AccessSummary(int open, int closed) => closed == 0
        ? $"Открытых глав: {open}."
        : $"Открытых глав: {open} из {open + closed}. Закрытых глав: {closed}.";

    private static bool IsClosed(JsonElement element) =>
        Property(Property(element, "restricted_view"), "is_open").ValueKind == JsonValueKind.False;

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) ? value : default;

    private static string? Text(JsonElement element, string name)
    {
        JsonElement property = Property(element, name);
        return property.ValueKind == JsonValueKind.String && property.GetString()?.Trim() is { Length: > 0 } text ? text : null;
    }

    private static long RequiredId(JsonElement element, string name)
    {
        JsonElement property = Property(element, name);
        if ((property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out long id) ||
             property.ValueKind == JsonValueKind.String && long.TryParse(property.GetString(), NumberStyles.None,
                 CultureInfo.InvariantCulture, out id)) && id > 0) return id;
        throw new InvalidDataException($"MangaLib не указал идентификатор {name}.");
    }

    private static (string Text, decimal Value) ReadChapterNumber(JsonElement element, string name)
    {
        string? text = Text(element, name);
        if (text is null || !ChapterNumber.IsMatch(text) ||
            !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value))
            throw new InvalidDataException("MangaLib вернул некорректный номер главы.");
        return (text, value);
    }

    private static void AppendSummary(JsonElement node, StringBuilder summary)
    {
        if (summary.Length >= 3000) return;
        if (node.ValueKind == JsonValueKind.String) { summary.Append(node.GetString()); return; }
        if (Text(node, "type") is "hardBreak") { summary.AppendLine(); return; }
        if (Property(node, "text") is { ValueKind: JsonValueKind.String } text) summary.Append(text.GetString());
        JsonElement children = Property(node, "content");
        if (children.ValueKind == JsonValueKind.Array)
            foreach (JsonElement child in children.EnumerateArray()) AppendSummary(child, summary);
        if (Text(node, "type") is "paragraph") summary.AppendLine();
    }

    public void Dispose() => _client.Dispose();

    private sealed record Title(long Id, string Slug, string Name, string? Author, string Summary);
    private sealed record Chapter(long Id, long? BranchId, string Volume, string Number,
        decimal VolumeNumber, decimal ChapterNumber, string Title, bool IsAvailable)
    {
        public string SelectionId => VolumeNumber.ToString("G29", CultureInfo.InvariantCulture) + ":" +
            ChapterNumber.ToString("G29", CultureInfo.InvariantCulture);
    }
}
