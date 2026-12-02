using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TextDownloader.Core;

public static partial class BookExporter
{
    private sealed record ComicArchiveEntry(string Name, ComicPage Page);

    private static IReadOnlyList<ComicArchiveEntry> SnapshotComic(BookDocument book,
        IReadOnlyList<ComicChapter> chapters, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(book.Title) || book.PageCount < 1 || chapters.Count == 0)
            throw new InvalidDataException("Нельзя экспортировать пустой или незавершённый комикс.");
        VerifySource(book.SourceUrl);

        int chapterDigits = Math.Max(4, chapters.Count.ToString(CultureInfo.InvariantCulture).Length);
        var entries = new List<ComicArchiveEntry>();
        for (int chapterIndex = 0; chapterIndex < chapters.Count; chapterIndex++)
        {
            token.ThrowIfCancellationRequested();
            var chapter = chapters[chapterIndex];
            if (chapter is null || string.IsNullOrWhiteSpace(chapter.Title) || chapter.Pages is not { Count: > 0 })
                throw new InvalidDataException("Глава комикса должна содержать название и изображения.");
            VerifySource(chapter.SourceUrl);

            string directory = NumberForArchive(chapterIndex + 1, chapterDigits);
            int pageDigits = Math.Max(6, chapter.Pages.Count.ToString(CultureInfo.InvariantCulture).Length);
            for (int pageIndex = 0; pageIndex < chapter.Pages.Count; pageIndex++)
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
                string number = NumberForArchive(pageIndex + 1, pageDigits);
                entries.Add(new ComicArchiveEntry(directory + "/" + number + extension, page));
            }
        }
        if (entries.Count != book.PageCount)
            throw new InvalidDataException("Число изображений в главах не соответствует числу страниц комикса.");
        return entries;
    }

    private static string NumberForArchive(int number, int digits) =>
        number.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');

    private static async Task WriteCbzAsync(string path, IReadOnlyList<ComicArchiveEntry> entries, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true, Utf8))
        {
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                await using var image = new FileStream(entry.Page.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (image.Length != entry.Page.Length)
                    throw new InvalidDataException("Размер изображения изменился после загрузки страницы.");
                await using var target = zip.CreateEntry(entry.Name, CompressionLevel.NoCompression).Open();
                await image.CopyToAsync(target, token).ConfigureAwait(false);
            }
        }
        token.ThrowIfCancellationRequested();
        file.Flush(flushToDisk: true);
    }

    private static async Task ValidateCbzAsync(string path, IReadOnlyList<ComicArchiveEntry> expected, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, FileOptions.Asynchronous);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        if (zip.Entries.Count != expected.Count)
            throw new InvalidDataException("Архив CBZ содержит неверное число страниц.");
        for (int index = 0; index < expected.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.Entries[index];
            var source = expected[index];
            if (entry.FullName != source.Name || entry.Length != source.Page.Length)
                throw new InvalidDataException("Неверный порядок или размер страниц в архиве CBZ.");
            await using var image = entry.Open();
            byte[] hash = await SHA256.HashDataAsync(image, token).ConfigureAwait(false);
            if (!Convert.ToHexString(hash).Equals(source.Page.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Изображение в архиве CBZ не прошло проверку целостности.");
        }
    }
}
