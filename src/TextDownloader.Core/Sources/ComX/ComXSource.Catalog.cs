using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace TextDownloader.Core;

public sealed partial class ComXSource
{
    private static readonly Regex CatalogPath = new(@"^/(?<work>[1-9][0-9]{0,17})-[a-zA-Z0-9_][a-zA-Z0-9_-]{0,239}\.html$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Coordinates = new(@"^(?<volume>[0-9]+(?:[.,][0-9]+)?)\s*[-–—]\s*(?<number>[0-9]+(?:[.,][0-9]+)?)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Coordinate = new(@"^[0-9]+(?:[.,][0-9]+)?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public async Task<ComicCatalog> GetComicCatalogAsync(Uri url, bool confirmAdult, CancellationToken token)
    {
        try
        {
            var (catalog, _) = await ReadCatalogAsync(NormalizeToFirstPage(url), token).ConfigureAwait(false);
            return catalog;
        }
        catch (ReaderAccessException error)
        {
            throw new IOException(error.Message + " Откройте список глав через браузер.", error);
        }
    }

    private async Task<(ComicCatalog Catalog, Chapter First)> ReadCatalogAsync(Uri first, CancellationToken token)
    {
        Chapter chapter = await ReadChapterAsync(first, token).ConfigureAwait(false);
        var route = GetRoute(first)!;
        Uri? catalogPage = chapter.CatalogAddress is { } address
            ? ReadCatalogLink(first, address, route.Work) : chapter.CatalogPage;
        if (catalogPage is null) throw new InvalidDataException("Com-X не указал страницу со списком глав.");
        var catalog = await ReadDocumentAsync(catalogPage, html => ParseCatalog(catalogPage, html, route, chapter.Series),
            token, catalogReader: first).ConfigureAwait(false);
        return (catalog, chapter);
    }

    private async Task<SelectedChapter[]> PrepareSelectionAsync(Uri first, IReadOnlyList<string> selection,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        if (selection.Count is 0 or > MaxChapters)
            throw new InvalidDataException("Выберите хотя бы одну доступную главу Com-X.");
        var ids = selection.ToHashSet(StringComparer.Ordinal);
        if (ids.Count != selection.Count)
            throw new InvalidDataException("Выбранные главы Com-X содержат повторы.");

        try
        {
            var (catalog, firstChapter) = await ReadCatalogAsync(first, token).ConfigureAwait(false);
            var chosen = catalog.Chapters.Where(chapter => chapter.IsAvailable && ids.Contains(chapter.Id)).ToArray();
            if (chosen.Length != ids.Count)
                throw new InvalidDataException("Одна или несколько выбранных глав Com-X недоступны.");

            var plan = new SelectedChapter[chosen.Length];
            for (int index = 0; index < plan.Length; index++)
            {
                var metadata = chosen[index];
                progress?.Report(new DownloadProgress(0, null,
                    $"Проверяем выбранную главу {index + 1} из {plan.Length}…")
                {
                    Checkpoint = new DownloadCheckpoint(first, null, metadata.SourceUrl)
                });
                Chapter reader = metadata.SourceUrl == first ? firstChapter :
                    await ReadChapterAsync(metadata.SourceUrl, token).ConfigureAwait(false);
                plan[index] = new SelectedChapter(metadata, reader);
            }
            return plan;
        }
        catch (ReaderAccessException error)
        {
            throw new IOException(error.Message + " Нажмите «Продолжить через браузер».", error);
        }
    }

    private static ComicCatalog ParseCatalog(Uri address, string html, Route reader, string series)
    {
        if (html.Length > MaxHtmlBytes) throw new InvalidDataException("Список глав Com-X слишком велик.");
        var document = new HtmlDocument();
        document.LoadHtml(html);
        foreach (var link in document.DocumentNode.Descendants("link").Where(node =>
                     node.GetAttributeValue("rel", "").Equals("canonical", StringComparison.OrdinalIgnoreCase)))
        {
            string canonical = HtmlEntity.DeEntitize(link.GetAttributeValue("href", ""));
            if (ReadCatalogLink(address, canonical, reader.Work) != address)
                throw new InvalidDataException("Канонический адрес Com-X указывает на другое произведение.");
        }

        using JsonDocument data = ReadEmbeddedData(document, "Com-X не вернул список глав.");
        var root = data.RootElement;
        JsonElement list = Property(root, "chapters");
        if (ReadNumber(root, "news_id") != reader.Work || list.ValueKind != JsonValueKind.Array ||
            list.GetArrayLength() > MaxChapters)
            throw new InvalidDataException("Com-X вернул неверный список глав произведения.");

        var ids = new HashSet<long>();
        var chapters = new List<ComicCatalogChapter>(list.GetArrayLength());
        foreach (JsonElement row in list.EnumerateArray())
        {
            if (ReadNumber(row, "id") is not { } id || id <= 0 || !ids.Add(id))
                throw new InvalidDataException("Com-X вернул неверный или повторяющийся идентификатор главы.");

            string key = id.ToString(CultureInfo.InvariantCulture);
            string label = HtmlEntity.DeEntitize(ReadText(row, "title") ?? $"Глава {key}");
            var (labelVolume, labelNumber) = ReadChapterCoordinates(label);
            string? volume = ReadCoordinate(Property(row, "volume")) ?? labelVolume;
            string? number = ReadCoordinate(Property(row, "number")) ?? labelNumber;
            var url = new Uri(Site, $"reader/{reader.Work.ToString(CultureInfo.InvariantCulture)}/{key}");
            if (GetRoute(url) is null)
                throw new InvalidDataException("Com-X вернул неподдерживаемый адрес главы.");
            bool isAvailable = ReadNumber(row, "pages") is not <= 0;
            chapters.Add(new ComicCatalogChapter(key, label, volume, number, url, isAvailable));
        }
        // The title page lists its newest chapter first, including extras and duplicate displayed numbers.
        chapters.Reverse();
        int start = chapters.FindIndex(chapter => chapter.SourceUrl == reader.Url);
        if (start < 0) throw new InvalidDataException("Начальная глава отсутствует в списке глав Com-X.");
        string[] defaultIds = chapters.Skip(start).Where(chapter => chapter.IsAvailable).Select(chapter => chapter.Id).ToArray();
        return new ComicCatalog(HtmlEntity.DeEntitize(ReadText(root, "title") ?? series), chapters.AsReadOnly())
        {
            DefaultChapterIds = chapters.Take(start).Any(chapter => chapter.IsAvailable) ? Array.AsReadOnly(defaultIds) : null
        };
    }

    private static JsonDocument ReadEmbeddedData(HtmlDocument document, string missingMessage)
    {
        foreach (var script in document.DocumentNode.Descendants("script"))
        {
            string content = script.InnerText;
            Match assignment = DataAssignment.Match(content);
            if (!assignment.Success) continue;

            try
            {
                // Parse the single JSON value without evaluating any script.
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(content[(assignment.Index + assignment.Length)..]));
                return JsonDocument.ParseValue(ref reader);
            }
            catch (JsonException error)
            {
                throw new InvalidDataException("Com-X вернул некорректные данные.", error);
            }
        }
        throw new InvalidDataException(missingMessage);
    }

    private static Uri? FindCatalogPage(HtmlDocument document, Route route)
    {
        foreach (var link in document.DocumentNode.Descendants("a"))
        {
            string address = HtmlEntity.DeEntitize(link.GetAttributeValue("href", ""));
            if (ReadCatalogLink(route.Url, address, route.Work) is { } catalog) return catalog;
        }
        return null;
    }

    private static Uri? ReadCatalogLink(Uri current, string address, long work)
    {
        if (address.Length == 0 || !Uri.TryCreate(current, address, out Uri? target) || !IsHttps(target) ||
            !IsReaderHost(target.Host)) return null;
        Match match = CatalogPath.Match(target.AbsolutePath);
        if (!match.Success || match.Groups["work"].Value != work.ToString(CultureInfo.InvariantCulture)) return null;
        return new Uri(Site, target.AbsolutePath);
    }

    private static (string? Volume, string? Number) ReadChapterCoordinates(string title)
    {
        Match match = Coordinates.Match(title.Trim());
        return match.Success ? (match.Groups["volume"].Value.Replace(',', '.'),
            match.Groups["number"].Value.Replace(',', '.')) : (null, null);
    }

    private static string? ReadCoordinate(JsonElement item)
    {
        string? value = item.ValueKind switch
        {
            JsonValueKind.String => item.GetString()?.Trim(),
            JsonValueKind.Number => item.GetRawText(),
            _ => null
        };
        return value is not null && Coordinate.IsMatch(value) ? value.Replace(',', '.') : null;
    }

    private sealed record SelectedChapter(ComicCatalogChapter Metadata, Chapter Reader);
}
