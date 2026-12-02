using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TextDownloader.Core;

public sealed record CbzPage(string FullName, long Length);
public sealed record CbzChapter(string Title, IReadOnlyList<CbzPage> Pages);
public sealed record CbzImageInfo(string MediaType, int Width, int Height);
public sealed record CbzImportResult(string Title, string EpubPath, int PageCount, int ChapterCount);

/// <summary>Reads images from a local CBZ without using archive names as file paths.</summary>
public sealed partial class CbzArchive : IDisposable
{
    private const int MaxEntries = 50_000;
    private const int MaxDirectoryBytes = 16 * 1024 * 1024;
    private const long MaxPageBytes = 64 * 1024 * 1024;
    private const long MaxCompressedPageBytes = MaxPageBytes + 1024 * 1024;
    private const long MaxImageBytes = 8L * 1024 * 1024 * 1024;
    private const int CopyBufferSize = 81920;
    private static readonly uint[] CrcTable = CreateCrcTable();
    private readonly ZipArchive _archive;
    private readonly Dictionary<CbzPage, ZipArchiveEntry> _entries;
    private readonly Dictionary<CbzPage, CbzImageInfo> _imageInfo = new(ReferenceEqualityComparer.Instance);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private bool _disposed;

    private CbzArchive(ZipArchive archive, string title, CbzChapter[] chapters,
        Dictionary<CbzPage, ZipArchiveEntry> entries)
    {
        _archive = archive;
        _entries = entries;
        Title = title;
        Chapters = Array.AsReadOnly(chapters);
        Pages = Array.AsReadOnly(chapters.SelectMany(chapter => chapter.Pages).ToArray());
    }

    public string Title { get; }
    public IReadOnlyList<CbzPage> Pages { get; }
    public IReadOnlyList<CbzChapter> Chapters { get; }

    public static Task<CbzArchive> OpenAsync(string path, CancellationToken token = default) =>
        Task.Run(() => Open(path, token), token);

    private static CbzArchive Open(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.GetExtension(path).Equals(".cbz", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Выберите архив с расширением CBZ.");
        string title = Path.GetFileNameWithoutExtension(path).Trim();
        if (title.Length == 0) title = "Комикс";
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            CopyBufferSize, FileOptions.Asynchronous | FileOptions.RandomAccess);
        ZipArchive? archive = null;
        try
        {
            int entryCount = ValidateDirectory(file, token);
            archive = new ZipArchive(file, ZipArchiveMode.Read);
            if (archive.Entries.Count != entryCount)
                throw new InvalidDataException("В архиве CBZ повреждён список файлов.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = new Dictionary<CbzPage, ZipArchiveEntry>(ReferenceEqualityComparer.Instance);
            var groups = new Dictionary<string, List<CbzPage>>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                string name = ValidateName(entry);
                if (!names.Add(name))
                    throw new InvalidDataException("В архиве CBZ повторяется путь к файлу.");
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                int slash = name.LastIndexOf('/');
                string fileName = name[(slash + 1)..];
                if (name.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith("._", StringComparison.Ordinal))
                    continue;
                string extension = Path.GetExtension(fileName).ToLowerInvariant();
                if (extension is ".avif" or ".bmp" or ".heic" or ".jxl" or ".svg" or ".tif" or ".tiff")
                    throw new InvalidDataException($"Архив CBZ содержит изображение неподдерживаемого формата {extension}.");
                if (extension is not (".jpg" or ".jpeg" or ".jfif" or ".png" or ".gif" or ".webp")) continue;
                if (entry.Length is < 12 or > MaxPageBytes || entry.CompressedLength is < 1 or > MaxCompressedPageBytes ||
                    entry.Length > MaxImageBytes - totalBytes)
                    throw new InvalidDataException("Объём изображений в архиве CBZ превышает допустимый или указан неверно.");
                totalBytes += entry.Length;
                var page = new CbzPage(name, entry.Length);
                entries.Add(page, entry);
                string folder = slash < 0 ? "" : name[..slash];
                if (!groups.TryGetValue(folder, out var pages)) groups.Add(folder, pages = []);
                pages.Add(page);
            }
            if (entries.Count == 0)
                throw new InvalidDataException("В архиве CBZ нет поддерживаемых изображений.");
            var chapters = groups.OrderBy(group => group.Key, NaturalNameComparer.Instance)
                .Select(group => new CbzChapter(group.Key.Length == 0 ? title : group.Key,
                    Array.AsReadOnly(group.Value.OrderBy(page => page.FullName, NaturalNameComparer.Instance).ToArray())))
                .ToArray();
            token.ThrowIfCancellationRequested();
            return new CbzArchive(archive, title, chapters, entries);
        }
        catch
        {
            if (archive is null) file.Dispose();
            else archive.Dispose();
            throw;
        }
    }

    public async Task<CbzImageInfo> GetPageInfoAsync(CbzPage page, CancellationToken token = default)
    {
        await _readGate.WaitAsync(token).ConfigureAwait(false);
        try { return await ReadPageInfoAsync(page, GetEntry(page), token).ConfigureAwait(false); }
        finally { _readGate.Release(); }
    }

    public async Task<CbzImageInfo> CopyPageAsync(CbzPage page, Stream destination, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("Поток назначения закрыт для записи.", nameof(destination));
        await _readGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var entry = GetEntry(page);
            var info = await ReadPageInfoAsync(page, entry, token).ConfigureAwait(false);
            await using var source = entry.Open();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                long length = 0;
                uint crc = uint.MaxValue;
                int count;
                while ((count = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), token).ConfigureAwait(false)) != 0)
                {
                    if (count > page.Length - length)
                        throw new InvalidDataException("Фактический размер страницы превышает указанный в архиве CBZ.");
                    length += count;
                    for (int i = 0; i < count; i++)
                        crc = CrcTable[(byte)(crc ^ buffer[i])] ^ (crc >> 8);
                    await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                if (length != page.Length || ~crc != entry.Crc32)
                    throw new InvalidDataException("Изображение в архиве CBZ повреждено.");
                return info;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        finally { _readGate.Release(); }
    }

    public static Task<CbzImportResult> ConvertToEpubAsync(string archivePath, string outputDirectory,
        IProgress<DownloadProgress>? progress, CancellationToken token) =>
        Task.Run(() => ConvertAsync(archivePath, outputDirectory, progress, token), token);

    private static async Task<CbzImportResult> ConvertAsync(string archivePath, string outputDirectory,
        IProgress<DownloadProgress>? progress, CancellationToken token)
    {
        string fullPath = Path.GetFullPath(archivePath);
        using var archive = Open(fullPath, token);
        var source = new Uri(fullPath, UriKind.Absolute);
        var temp = Directory.CreateTempSubdirectory("TextDownloader-Cbz-");
        try
        {
            int completed = 0;
            var chapters = new List<ComicChapter>(archive.Chapters.Count);
            foreach (var chapter in archive.Chapters)
            {
                var pages = new List<ComicPage>(chapter.Pages.Count);
                foreach (var page in chapter.Pages)
                {
                    token.ThrowIfCancellationRequested();
                    string file = Path.Combine(temp.FullName, completed.ToString(CultureInfo.InvariantCulture) + ".image");
                    CbzImageInfo info;
                    await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                        info = await archive.CopyPageAsync(page, output, token).ConfigureAwait(false);
                    await using (var image = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
                        CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        byte[] hash = await SHA256.HashDataAsync(image, token).ConfigureAwait(false);
                        pages.Add(new ComicPage(file, info.MediaType, page.Length, Convert.ToHexString(hash)));
                    }
                    completed++;
                    progress?.Report(new DownloadProgress(completed, archive.Pages.Count,
                        $"Проверено страниц: {completed} из {archive.Pages.Count}."));
                }
                chapters.Add(new ComicChapter(chapter.Title, source, pages.AsReadOnly()));
            }
            progress?.Report(new DownloadProgress(completed, completed, "Записываем EPUB."));
            var book = new BookDocument(archive.Title, null, source, [], completed) { ComicChapters = chapters.AsReadOnly() };
            string path = await BookExporter.ExportComicEpubAsync(book, outputDirectory, token).ConfigureAwait(false);
            return new CbzImportResult(book.Title, path, completed, chapters.Count);
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _archive.Dispose();
        _readGate.Dispose();
    }

    private ZipArchiveEntry GetEntry(CbzPage page)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(page);
        return _entries.TryGetValue(page, out var entry) ? entry :
            throw new ArgumentException("Страница не из этого архива CBZ.", nameof(page));
    }

    private static string ValidateName(ZipArchiveEntry entry)
    {
        string name = entry.FullName.Replace('\\', '/').Normalize(NormalizationForm.FormC);
        if (name.EndsWith('/')) name = name[..^1];
        if (name.Length is 0 or > 1024 || name.Contains(':') || name.Any(char.IsControl) ||
            name.Split('/').Any(part => part is "" or "." or "..") ||
            ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
            (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("В архиве CBZ обнаружен недопустимый путь.");
        return name;
    }

    private static int ValidateDirectory(FileStream file, CancellationToken token)
    {
        const uint endSignature = 0x06054b50, locatorSignature = 0x07064b50, zip64Signature = 0x06064b50;
        const int endSize = 22, locatorSize = 20, zip64Size = 56;
        if (file.Length < endSize) throw new InvalidDataException("Файл CBZ не является ZIP-архивом.");
        long start = Math.Max(0, file.Length - endSize - ushort.MaxValue);
        var tail = new byte[(int)(file.Length - start)];
        file.Position = start;
        file.ReadExactly(tail);
        Span<byte> locator = stackalloc byte[locatorSize];
        Span<byte> zip64 = stackalloc byte[zip64Size];
        for (int offset = tail.Length - endSize; offset >= 0; offset--)
        {
            token.ThrowIfCancellationRequested();
            var end = tail.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != endSignature) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - endSize) break;

            if (BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != BinaryPrimitives.ReadUInt16LittleEndian(end[10..]))
                throw new InvalidDataException("Многотомные ZIP-архивы CBZ не поддерживаются.");
            ulong count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
            ulong size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
            ulong directoryStart = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
            long directoryEnd = start + offset;
            if (count == ushort.MaxValue || size == uint.MaxValue || directoryStart == uint.MaxValue ||
                directoryStart + size != (ulong)directoryEnd)
            {
                if (directoryEnd < locatorSize) break;
                file.Position = directoryEnd - locatorSize;
                file.ReadExactly(locator);
                ulong zip64Offset = BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]);
                if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != locatorSignature ||
                    BinaryPrimitives.ReadUInt32LittleEndian(locator[4..]) != 0 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(locator[16..]) != 1 ||
                    directoryEnd < locatorSize + zip64Size || zip64Offset > (ulong)(directoryEnd - locatorSize - zip64Size))
                    break;
                file.Position = (long)zip64Offset;
                file.ReadExactly(zip64);
                if (BinaryPrimitives.ReadUInt32LittleEndian(zip64) != zip64Signature ||
                    BinaryPrimitives.ReadUInt64LittleEndian(zip64[4..]) != (ulong)(directoryEnd - locatorSize - 12) - zip64Offset ||
                    BinaryPrimitives.ReadUInt64LittleEndian(zip64[16..]) != 0 ||
                    BinaryPrimitives.ReadUInt64LittleEndian(zip64[24..]) != BinaryPrimitives.ReadUInt64LittleEndian(zip64[32..]))
                    break;
                ulong zip64Count = BinaryPrimitives.ReadUInt64LittleEndian(zip64[32..]);
                ulong zip64DirectorySize = BinaryPrimitives.ReadUInt64LittleEndian(zip64[40..]);
                ulong zip64DirectoryStart = BinaryPrimitives.ReadUInt64LittleEndian(zip64[48..]);
                if ((count != ushort.MaxValue && count != zip64Count) ||
                    (size != uint.MaxValue && size != zip64DirectorySize) ||
                    (directoryStart != uint.MaxValue && directoryStart != zip64DirectoryStart)) break;
                count = zip64Count;
                size = zip64DirectorySize;
                directoryStart = zip64DirectoryStart;
                directoryEnd = (long)zip64Offset;
            }
            if (count > MaxEntries || size > MaxDirectoryBytes)
                throw new InvalidDataException("В архиве CBZ слишком много файлов или слишком велик их список.");
            if (directoryStart > (ulong)directoryEnd || size != (ulong)directoryEnd - directoryStart) break;
            ValidateDirectoryEntries(file, (long)directoryStart, (int)size, (int)count, token);
            return (int)count;
        }
        throw new InvalidDataException("В архиве CBZ повреждён список файлов ZIP.");
    }

    private static void ValidateDirectoryEntries(FileStream file, long start, int size, int count,
        CancellationToken token)
    {
        const int headerSize = 46;
        const uint entrySignature = 0x02014b50, digitalSignature = 0x05054b50;
        var directory = new byte[size];
        file.Position = start;
        file.ReadExactly(directory);
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = directory.AsSpan(offset);
            if (entry.Length < headerSize || BinaryPrimitives.ReadUInt32LittleEndian(entry) != entrySignature)
                throw new InvalidDataException("В архиве CBZ повреждён список файлов ZIP.");
            int name = BinaryPrimitives.ReadUInt16LittleEndian(entry[28..]);
            int extra = BinaryPrimitives.ReadUInt16LittleEndian(entry[30..]);
            int comment = BinaryPrimitives.ReadUInt16LittleEndian(entry[32..]);
            int length = headerSize + name + extra + comment;
            if (name is 0 or > 4096 || length > entry.Length)
                throw new InvalidDataException("В архиве CBZ повреждено имя файла или размер записи ZIP.");
            offset += length;
        }
        var rest = directory.AsSpan(offset);
        if (rest.Length != 0 && (rest.Length < 6 ||
            BinaryPrimitives.ReadUInt32LittleEndian(rest) != digitalSignature ||
            BinaryPrimitives.ReadUInt16LittleEndian(rest[4..]) != rest.Length - 6))
            throw new InvalidDataException("В архиве CBZ число записей ZIP указано неверно.");
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            uint crc = index;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320;
            table[index] = crc;
        }
        return table;
    }

    private sealed class NaturalNameComparer : IComparer<string>
    {
        internal static readonly NaturalNameComparer Instance = new();

        public int Compare(string? first, string? second)
        {
            if (first is null || second is null) return StringComparer.Ordinal.Compare(first, second);
            int left = 0, right = 0;
            while (left < first.Length && right < second.Length)
            {
                if (char.IsAsciiDigit(first[left]) && char.IsAsciiDigit(second[right]))
                {
                    var leftDigits = Number(first, ref left);
                    var rightDigits = Number(second, ref right);
                    int digitOrder = leftDigits.Length.CompareTo(rightDigits.Length);
                    if (digitOrder == 0) digitOrder = leftDigits.SequenceCompareTo(rightDigits);
                    if (digitOrder != 0) return digitOrder;
                    continue;
                }
                int order = char.ToUpperInvariant(first[left++]).CompareTo(char.ToUpperInvariant(second[right++]));
                if (order != 0) return order;
            }
            int remaining = (first.Length - left).CompareTo(second.Length - right);
            return remaining != 0 ? remaining : StringComparer.Ordinal.Compare(first, second);
        }

        private static ReadOnlySpan<char> Number(string text, ref int index)
        {
            int first = index;
            while (index < text.Length && char.IsAsciiDigit(text[index])) index++;
            while (first < index && text[first] == '0') first++;
            return text.AsSpan(first, index - first);
        }
    }
}
