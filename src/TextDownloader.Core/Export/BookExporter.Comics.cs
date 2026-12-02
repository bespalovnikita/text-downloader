using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TextDownloader.Core;

public static partial class BookExporter
{
    private sealed record ComicArchiveImage(string Id, string Href, string CbzPath, ComicPage Page);

    private static ContentSection[] SnapshotComic(BookDocument book,
        IReadOnlyList<ComicChapter> chapters, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(book.Title) || book.PageCount < 1 || chapters.Count == 0)
            throw new InvalidDataException("Нельзя экспортировать пустой или незавершённый комикс.");
        VerifySource(book.SourceUrl);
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
            VerifySource(chapter.SourceUrl);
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
            sections[chapterIndex] = new ContentSection(sectionId, sectionId + ".xhtml", chapter.Title, chapter.SourceUrl, [], images);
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
