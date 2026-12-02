using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TextDownloader.Core;

public static partial class BookExporter
{
    private sealed record ComicArchiveImage(string Id, string Href, string CbzPath, ComicPage Page);
    private sealed record ComicExportPart(BookDocument Book, ContentSection[] Sections, string Stem);

    private static IReadOnlyList<ComicExportPart> PrepareComicParts(BookDocument book,
        IReadOnlyList<ComicChapter> chapters, ComicExportMode mode, CancellationToken token)
    {
        string titleStem = SafeName(book.Title ?? "");
        if (mode == ComicExportMode.SingleBook)
            return [new ComicExportPart(book, SnapshotComic(book, chapters, token), titleStem)];
        if (mode is not (ComicExportMode.ByVolume or ComicExportMode.ByChapter))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (string.IsNullOrWhiteSpace(book.Title) || chapters.Count == 0 ||
            chapters.Any(chapter => chapter?.Pages is not { Count: > 0 }) ||
            chapters.Sum(chapter => (long)chapter.Pages.Count) != book.PageCount)
            throw new InvalidDataException("Нельзя разбить пустой или незавершённый комикс.");

        static string? Value(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        IEnumerable<(string Label, ComicChapter[] Chapters)> groups = mode == ComicExportMode.ByVolume
            ? chapters.GroupBy(chapter => Value(chapter.Volume), StringComparer.Ordinal).Select(group =>
                (group.Key is { } volume ? "Том " + volume : "Без тома", group.ToArray()))
            : chapters.Select((chapter, index) =>
            {
                string number = Value(chapter.Number) ?? (index + 1).ToString(CultureInfo.InvariantCulture);
                string label = Value(chapter.Volume) is { } volume ? $"Том {volume}, глава {number}" : "Глава " + number;
                return (label, new[] { chapter });
            });

        var result = new List<ComicExportPart>();
        var usedStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, partChapters) in groups)
        {
            token.ThrowIfCancellationRequested();
            var part = book with
            {
                Title = book.Title + " - " + label,
                ComicChapters = Array.AsReadOnly(partChapters),
                PageCount = partChapters.Sum(chapter => chapter.Pages.Count)
            };
            string stem = titleStem + " - " + SafeName(label);
            string uniqueStem = stem;
            for (int copy = 2; !usedStems.Add(uniqueStem); copy++)
                uniqueStem = $"{stem} ({copy})";
            result.Add(new ComicExportPart(part, SnapshotComic(part, partChapters, token), uniqueStem));
        }
        return result;
    }

    private static void VerifyComicSource(Uri source)
    {
        if (source is not { IsAbsoluteUri: true, IsFile: true }) VerifySource(source);
    }

    private static ContentSection[] SnapshotComic(BookDocument book,
        IReadOnlyList<ComicChapter> chapters, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(book.Title) || book.PageCount < 1 || chapters.Count == 0)
            throw new InvalidDataException("Нельзя экспортировать пустой или незавершённый комикс.");
        VerifyComicSource(book.SourceUrl);
        VerifyText([book.Title, book.Author ?? ""], token);

        int chapterDigits = Math.Max(4, chapters.Count.ToString(CultureInfo.InvariantCulture).Length);
        var sections = new ContentSection[chapters.Count];
        long pageCount = 0;
        for (int chapterIndex = 0; chapterIndex < sections.Length; chapterIndex++)
        {
            token.ThrowIfCancellationRequested();
            var chapter = chapters[chapterIndex];
            if (chapter is null || string.IsNullOrWhiteSpace(chapter.Title) || chapter.Pages is not { Count: > 0 })
                throw new InvalidDataException("Глава комикса должна содержать название и изображения.");
            VerifyComicSource(chapter.SourceUrl);
            VerifyText([chapter.Title], token);

            string chapterNumber = NumberForArchive(chapterIndex + 1, chapterDigits);
            string sectionId = "chapter" + chapterNumber;
            int pageDigits = Math.Max(6, chapter.Pages.Count.ToString(CultureInfo.InvariantCulture).Length);
            var images = new ComicArchiveImage[chapter.Pages.Count];
            for (int pageIndex = 0; pageIndex < images.Length; pageIndex++)
            {
                token.ThrowIfCancellationRequested();
                var page = chapter.Pages[pageIndex];
                if (page is null || string.IsNullOrWhiteSpace(page.FilePath) || !Path.IsPathFullyQualified(page.FilePath) ||
                    page.Length <= 0 || page.Sha256 is not { Length: 64 } || !page.Sha256.All(Uri.IsHexDigit))
                    throw new InvalidDataException("Для страницы комикса отсутствуют проверенные данные изображения.");
                string extension = page.MediaType switch
                {
                    "image/jpeg" => ".jpg",
                    "image/png" => ".png",
                    "image/gif" => ".gif",
                    "image/webp" => ".webp",
                    _ => throw new InvalidDataException("Неизвестный формат изображения комикса."),
                };
                string pageNumber = NumberForArchive(pageIndex + 1, pageDigits);
                string fileName = pageNumber + extension;
                images[pageIndex] = new ComicArchiveImage($"image-{chapterNumber}-{pageNumber}",
                    $"images/{sectionId}/{fileName}", $"{chapterNumber}/{fileName}", page);
            }
            pageCount += images.Length;
            sections[chapterIndex] = new ContentSection(sectionId, sectionId + ".xhtml", chapter.Title,
                chapter.SourceUrl.IsFile ? null : chapter.SourceUrl, [], images);
        }
        if (pageCount != book.PageCount)
            throw new InvalidDataException("Число изображений в главах не соответствует числу страниц комикса.");
        return sections;
    }

    private static string NumberForArchive(int number, int digits) =>
        number.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');

    private static async Task WriteCbzAsync(string path, IReadOnlyList<ComicArchiveImage> images, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true, Utf8))
        {
            foreach (var image in images)
                await WriteComicImageAsync(zip, image.CbzPath, image.Page, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        file.Flush(flushToDisk: true);
    }

    private static async Task ValidateCbzAsync(string path, IReadOnlyList<ComicArchiveImage> images, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count != images.Count)
            throw new InvalidDataException("Архив CBZ содержит неверное число страниц.");
        for (int i = 0; i < images.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.Entries[i];
            var image = images[i];
            if (entry.FullName != image.CbzPath)
                throw new InvalidDataException("Неверный порядок страниц в архиве CBZ.");
            await ValidateComicImageAsync(entry, image.Page, token).ConfigureAwait(false);
        }
    }

    private static async Task WriteComicImageAsync(ZipArchive zip, string path, ComicPage page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var source = new FileStream(page.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length != page.Length)
            throw new InvalidDataException("Размер изображения изменился после загрузки страницы.");
        await using var target = zip.CreateEntry(path, CompressionLevel.NoCompression).Open();
        await source.CopyToAsync(target, token).ConfigureAwait(false);
    }

    private static async Task ValidateComicImageAsync(ZipArchiveEntry? entry, ComicPage page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (entry is null || entry.Length != page.Length)
            throw new InvalidDataException("В архиве отсутствует изображение страницы нужного размера.");
        await using var source = entry.Open();
        byte[] hash = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
        if (!Convert.ToHexString(hash).Equals(page.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Изображение в архиве не прошло проверку целостности.");
    }
}
