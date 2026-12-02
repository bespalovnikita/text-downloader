using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace TextDownloader.Core;

/// <summary>Follows a Com-X reader link and its subsequent chapters.</summary>
public sealed class ComXSource : IBookStorySource
{
    private const string SourceName = "Com-X";
    private static readonly Uri Site = new("https://com-x.life/");
    private static readonly Regex ReaderPath = new(@"^/reader/(?<work>[1-9][0-9]{0,17})/(?<chapter>[1-9][0-9]{0,17})/?$", RegexOptions.CultureInvariant);
    private static readonly Regex DataAssignment = new(@"(?:^|[;\r\n])\s*window\.__DATA__\s*=\s*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const int MaxPages = 10000;
    private const int MaxChapters = 10000;
    private const int MaxHtmlBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    private readonly HttpClient _client;
    private readonly TimeSpan _delay;
    private readonly PageRequestThrottle _throttle;
    private readonly IProgress<DownloadLogEvent>? _log;
    private readonly IReadingBrowser? _browser;

    public ComXSource(HttpMessageHandler? handler = null, TimeSpan? delay = null, IReadingBrowser? browser = null)
        : this(handler, delay ?? TimeSpan.FromSeconds(1), new PageRequestThrottle(), null, browser) { }

    internal ComXSource(HttpMessageHandler? handler, TimeSpan delay, PageRequestThrottle throttle,
        IProgress<DownloadLogEvent>? log, IReadingBrowser? browser)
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
        _browser = browser;
    }

    public bool CanHandle(Uri uri) => GetRoute(uri) is not null;
    public Uri NormalizeToFirstPage(Uri uri) => (GetRoute(uri)
        ?? throw new ArgumentException("Укажите ссылку на главу в читалке Com-X.")).Url;
    public bool CanRecover(Uri uri) => false;
    public bool CanReadInBrowser(Uri uri) => CanHandle(uri);
    public StorySourceInfo Describe(Uri uri) => new(SourceName);
    public string DescribePreview(StoryPage page) => page.NextUrl is null
        ? "Выбранная глава будет сохранена в EPUB и CBZ."
        : "Выбранная глава и следующие за ней главы будут сохранены в EPUB с оглавлением и в CBZ.";

    public async Task<StoryPage> GetPageAsync(Uri uri, bool confirmAdult, CancellationToken cancellationToken)
    {
        Uri first = NormalizeToFirstPage(uri);
        Chapter chapter = await ReadChapterAsync(first, cancellationToken).ConfigureAwait(false);
        var (next, _) = GetNavigation(first, chapter.Navigation);
        string details = next is null ? "" : $"Страниц в начальной главе: {chapter.Images.Length}.";
        if (next is not null && chapter.Navigation.Index is { } remaining)
            details += $" Глав к загрузке: {remaining + 1}.";
        return new StoryPage(first, 1, chapter.Title, null, details, next, next is null ? chapter.Images.Length : null);
    }

    public async Task<BookDocument> DownloadBookAsync(Uri url, bool confirmAdult, bool refresh, string cacheDirectory,
        IProgress<DownloadProgress>? progress, CancellationToken cancellationToken, DownloadRecovery? recovery = null)
    {
        Uri first = NormalizeToFirstPage(url);
        string cacheRoot = Path.GetFullPath(cacheDirectory);
        string? title = null;
        var chapters = new List<ComicChapter>();
        var visited = new HashSet<Uri>();
        bool useCache = !refresh;
        int completed = 0;
        long? previousOrdinal = null;
        Uri? previous = null;
        for (Uri? current = first; current is not null;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chapters.Count >= MaxChapters || !visited.Add(current))
                throw new InvalidDataException("Список глав Com-X содержит повтор или превышает допустимый размер.");

            var checkpoint = new DownloadCheckpoint(first, previous, current);
            progress?.Report(new DownloadProgress(completed, null, $"Получаем сведения о главе {chapters.Count + 1}…")
            {
                Checkpoint = checkpoint
            });
            Chapter chapter;
            try { chapter = await ReadChapterAsync(current, cancellationToken).ConfigureAwait(false); }
            catch (ReaderAccessException error)
            {
                throw new IOException(error.Message + " Нажмите «Продолжить через браузер».", error);
            }

            var (next, ordinal) = GetNavigation(current, chapter.Navigation);
            if (previous is not null)
            {
                if (previousOrdinal + 1 != ordinal || chapter.Navigation.Previous is { } predecessor &&
                    ReadLinkedChapter(current, predecessor, allowCatalog: false) != previous)
                    throw new InvalidDataException("Com-X вернул главу с нарушением порядка чтения.");
            }
            if (next is not null && visited.Contains(next))
                throw new InvalidDataException("Com-X повторил ссылку на уже прочитанную главу.");

            title ??= next is null ? chapter.Title : chapter.Series;
            string directory = StoryCacheLayout.ComX(cacheRoot, current);
            var (pages, fullyCached) = await DownloadChapterAsync(current, chapter, directory, useCache, completed,
                next is null ? completed + chapter.Images.Length : null, progress, cancellationToken).ConfigureAwait(false);
            useCache = fullyCached;
            completed += pages.Length;
            chapters.Add(new ComicChapter(chapter.Title, current, Array.AsReadOnly(pages)));
            previous = current;
            previousOrdinal = ordinal;
            current = next;
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new DownloadProgress(completed, completed, "Страницы проверены. Подготавливаем EPUB и CBZ."));
        return new BookDocument(title!, null, first, [], completed) { ComicChapters = chapters.AsReadOnly() };
    }

    private async Task<(ComicPage[] Pages, bool FullyCached)> DownloadChapterAsync(Uri reader, Chapter chapter,
        string directory, bool useCache, int completed, int? total, IProgress<DownloadProgress>? progress,
        CancellationToken token)
    {
        string host = chapter.Images[0].Host;
        string? alternate = chapter.AlternateHost;
        var imageCache = new ComicImageCache(async (image, requestToken) =>
        {
            try
            {
                return await SendAsync(new UriBuilder(image) { Host = host }.Uri, reader, requestToken).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (alternate is not null &&
                error.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
            {
                var response = await SendAsync(new UriBuilder(image) { Host = alternate }.Uri, reader, requestToken).ConfigureAwait(false);
                (host, alternate) = (alternate, host);
                return response;
            }
        }, SourceName, RequestTimeout);

        var pages = new ComicPage[chapter.Images.Length];
        for (int i = 0; i < pages.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Uri image = chapter.Images[i];
            ComicPage? page = useCache ? await imageCache.ReadAsync(directory, image, token).ConfigureAwait(false) : null;
            bool cached = page is not null;
            if (page is null)
            {
                useCache = false;
                progress?.Report(new DownloadProgress(completed + i, total,
                    $"{chapter.Title} · получаем страницу {i + 1} из {pages.Length}…"));
                page = await imageCache.DownloadAsync(directory, image, token).ConfigureAwait(false);
            }
            pages[i] = page;
            progress?.Report(new DownloadProgress(completed + i + 1, total,
                $"{chapter.Title} · страница {i + 1} из {pages.Length} {(cached ? "из кеша" : "загружена")}"));
        }
        return (pages, useCache);
    }

    private async Task<Chapter> ReadChapterAsync(Uri first, CancellationToken token)
    {
        if (_browser is not null)
        {
            await _throttle.EnterAsync(_delay, token).ConfigureAwait(false);
            try
            {
                _log?.Report(new(DownloadLogLevel.Detail, $"Браузер · {first}"));
                return await _browser.ReadPageAsync(first, (actual, html) =>
                {
                    if (!IsHttps(actual) || GetRoute(actual)?.Url != first)
                        throw new InvalidDataException("Браузер открыл другой адрес вместо ожидаемой главы Com-X.");
                    return ParseChapter(first, html);
                }, token).ConfigureAwait(false);
            }
            finally { _throttle.Exit(); }
        }

        using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestStop.CancelAfter(RequestTimeout);
        try
        {
            using var response = await SendAsync(first, null, requestStop.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxHtmlBytes)
                throw new InvalidDataException("Страница читалки Com-X слишком велика.");
            await response.Content.LoadIntoBufferAsync(MaxHtmlBytes).WaitAsync(requestStop.Token).ConfigureAwait(false);
            string html = await response.Content.ReadAsStringAsync(requestStop.Token).ConfigureAwait(false);
            return ParseChapter(first, html);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("Com-X не ответил вовремя.", error);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri original, Uri? reader, CancellationToken token)
    {
        Uri current = original;
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("TextDownloader/1.0");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(reader is null ? "text/html" : "image/*"));
            request.Headers.Referrer = reader;

            await _throttle.EnterAsync(_delay, token).ConfigureAwait(false);
            HttpResponseMessage response;
            try
            {
                _log?.Report(new(DownloadLogLevel.Detail, "GET " + StoryRedirect.DescribeLocation(current)));
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            finally { _throttle.Exit(); }

            try
            {
                _log?.Report(new(DownloadLogLevel.Detail, $"Com-X · HTTP {(int)response.StatusCode}"));
                Uri actual = response.RequestMessage?.RequestUri ?? current;
                ValidateTransport(original, actual, reader is not null);
                if (response.IsSuccessStatusCode) return response;
                if (StoryRedirect.IsRedirect(response.StatusCode))
                {
                    current = StoryRedirect.ReadLocation(actual, response, redirects);
                    ValidateTransport(original, current, reader is not null);
                }
                else if (reader is null && response.StatusCode == HttpStatusCode.Forbidden)
                    throw new ReaderAccessException("Com-X ограничил доступ обычному запросу.");
                else
                    throw new HttpRequestException($"Com-X · HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
        }
    }

    private static void ValidateTransport(Uri original, Uri received, bool image)
    {
        if (!image && IsHttps(received) && IsReaderHost(received.Host) && received.AbsolutePath == "/_c")
            throw new ReaderAccessException("Com-X запросил проверку браузера.");
        if (image
            ? !IsHttps(received) || !IsImageHost(received.Host) || received.Fragment.Length != 0 ||
              received.PathAndQuery != original.PathAndQuery
            : !IsHttps(received) || GetRoute(received)?.Url != original)
            throw new InvalidDataException("Com-X перенаправил запрос за пределы ожидаемой главы.");
    }

    private static Chapter ParseChapter(Uri first, string html)
    {
        if (html.Length > MaxHtmlBytes) throw new InvalidDataException("Страница читалки Com-X слишком велика.");
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var route = GetRoute(first)!;
        foreach (var link in document.DocumentNode.Descendants("link").Where(node =>
                     node.GetAttributeValue("rel", "").Equals("canonical", StringComparison.OrdinalIgnoreCase)))
        {
            string canonical = HtmlEntity.DeEntitize(link.GetAttributeValue("href", ""));
            if (canonical.Length == 0 || !Uri.TryCreate(first, canonical, out var address) ||
                !IsHttps(address) || GetRoute(address)?.Url != first)
                throw new InvalidDataException("Канонический адрес Com-X указывает на другую главу.");
        }

        foreach (var script in document.DocumentNode.Descendants("script"))
        {
            string content = script.InnerText;
            Match assignment = DataAssignment.Match(content);
            if (!assignment.Success) continue;

            try
            {
                // Parse the single JSON value without evaluating the reader's script.
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(content[(assignment.Index + assignment.Length)..]));
                using var data = JsonDocument.ParseValue(ref reader);
                return ReadData(document, data.RootElement, route);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("Com-X вернул некорректные данные читалки.", error);
            }
        }

        throw new InvalidDataException("Com-X не вернул данные открытой главы.");
    }

    private static Chapter ReadData(HtmlDocument document, JsonElement data, Route route)
    {
        if (ReadNumber(data, "news_id") != route.Work || ReadNumber(data, "chapter_id") != route.Chapter)
            throw new InvalidDataException("Данные Com-X относятся к другой главе.");
        string host = ReadText(data, "host") ?? "";
        string? alternate = ReadText(data, "host_ru");
        if (!IsImageHost(host) || (alternate is not null && !IsImageHost(alternate)))
            throw new InvalidDataException("Com-X указал неподдерживаемый сервер изображений.");

        JsonElement list = Property(data, "images");
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > MaxPages ||
            ReadNumber(data, "pages") != list.GetArrayLength())
            throw new InvalidDataException("Com-X вернул неполный список страниц главы.");
        var seen = new HashSet<Uri>();
        string prefix = "/comix/" + route.Work.ToString(CultureInfo.InvariantCulture) + "/" +
            route.Chapter.ToString(CultureInfo.InvariantCulture) + "/";
        Uri[] images = list.EnumerateArray().Select(value =>
        {
            string path = value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            if (!Uri.TryCreate("https://" + host + "/comix/" + path, UriKind.Absolute, out Uri? uri) ||
                !IsHttps(uri) || uri.Host != host || uri.Fragment.Length != 0 ||
                !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) ||
                uri.AbsolutePath.Length == prefix.Length || uri.AbsolutePath.EndsWith('/') || !seen.Add(uri))
                throw new InvalidDataException("Com-X вернул неверный или повторяющийся адрес изображения.");
            return uri;
        }).ToArray();

        string series = ReadText(data, "post_title") ?? throw new InvalidDataException("Com-X не указал название произведения.");
        string title = HtmlEntity.DeEntitize(document.DocumentNode.SelectSingleNode("//title")?.InnerText ?? "").Trim();
        if (title.StartsWith("Читать ", StringComparison.OrdinalIgnoreCase)) title = title["Читать ".Length..].Trim();
        if (!title.StartsWith(series + " — ", StringComparison.OrdinalIgnoreCase))
            title = series + " — глава " + route.Chapter.ToString(CultureInfo.InvariantCulture);
        string[] nextLinks = document.DocumentNode.Descendants()
            .Where(node => (node.Name is "a" or "link") &&
                node.GetAttributeValue("rel", "").Equals("next", StringComparison.OrdinalIgnoreCase))
            .Select(node => HtmlEntity.DeEntitize(node.GetAttributeValue("href", ""))).ToArray();
        var navigation = new Navigation(ReadText(data, "next"), ReadText(data, "prev"), nextLinks,
            ReadNumber(data, "chapter_index"), ReadNumber(data, "chapters_total"));
        return new Chapter(title, series, images, alternate == host ? null : alternate, navigation);
    }

    private static long? GetChapterOrdinal(Navigation navigation)
    {
        // The reader lists the newest chapter at index zero.
        if (navigation.Index is null && navigation.Total is null) return null;
        if (navigation.Index is not { } index || navigation.Total is not { } total || index < 0 || index >= total)
            throw new InvalidDataException("Com-X вернул некорректный номер главы в оглавлении.");
        return total - index;
    }

    private static (Uri? Next, long? Ordinal) GetNavigation(Uri current, Navigation navigation)
    {
        long? ordinal = GetChapterOrdinal(navigation);
        Uri? next = navigation.Next is { } address ? ReadLinkedChapter(current, address, allowCatalog: true) : null;
        foreach (string link in navigation.NextLinks)
        {
            Uri? fromHtml = ReadLinkedChapter(current, link, allowCatalog: false);
            if ((next is not null || navigation.Next is not null) && fromHtml != next)
                throw new InvalidDataException("Ссылки на следующую главу Com-X расходятся.");
            next = fromHtml;
        }
        if (next == current || (navigation.Index is 0 && next is not null) || (navigation.Index is > 0 && next is null))
            throw new InvalidDataException("Com-X вернул некорректную ссылку на следующую главу.");
        return (next, ordinal);
    }

    private static Uri? ReadLinkedChapter(Uri current, string address, bool allowCatalog)
    {
        if (address.Length != 0 && Uri.TryCreate(current, address, out Uri? target) && IsHttps(target) &&
            IsReaderHost(target.Host))
        {
            var work = GetRoute(current)!.Work;
            if (GetRoute(target) is { } route && route.Work == work) return route.Url;
            // After the final chapter the reader links back to the work's catalog page.
            if (allowCatalog && target.AbsolutePath.StartsWith("/" + work.ToString(CultureInfo.InvariantCulture) + "-",
                    StringComparison.Ordinal) && target.AbsolutePath.EndsWith(".html", StringComparison.Ordinal))
                return null;
        }
        throw new InvalidDataException("Ссылка Com-X выходит за пределы того же произведения.");
    }

    private static JsonElement Property(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadText(JsonElement data, string name) =>
        Property(data, name) is { ValueKind: JsonValueKind.String } value &&
        value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    private static long? ReadNumber(JsonElement data, string name)
    {
        var value = Property(data, name);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ||
            value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out number)) return number;
        return null;
    }

    private static Route? GetRoute(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || !IsReaderHost(uri.Host)) return null;
        Match match = ReaderPath.Match(uri.AbsolutePath);
        if (!match.Success) return null;
        string work = match.Groups["work"].Value;
        string chapter = match.Groups["chapter"].Value;
        return new Route(new Uri(Site, $"reader/{work}/{chapter}"), long.Parse(work, CultureInfo.InvariantCulture),
            long.Parse(chapter, CultureInfo.InvariantCulture));
    }

    private static bool IsHttps(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0;
    private static bool IsReaderHost(string host) => host is "com-x.life" or "www.com-x.life";
    private static bool IsImageHost(string host) => host is "img.com-x.life" or "rus.com-x.life";

    public void Dispose() => _client.Dispose();

    private sealed record Route(Uri Url, long Work, long Chapter);
    private sealed record Chapter(string Title, string Series, Uri[] Images, string? AlternateHost, Navigation Navigation);
    private sealed record Navigation(string? Next, string? Previous, string[] NextLinks, long? Index, long? Total);
    private sealed class ReaderAccessException(string message) : IOException(message);
}
