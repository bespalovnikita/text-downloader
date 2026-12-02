using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TextDownloader.Core;

internal sealed class ComicImageCache(Func<Uri, CancellationToken, Task<HttpResponseMessage>> fetch,
    string sourceName, TimeSpan requestTimeout)
{
    private const int ImageHeaderLength = 12;
    private const long MaxImageBytes = 64 * 1024 * 1024;
    private const int CopyBufferSize = 81920;

    private static string CacheKey(string directory, Uri url) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri))));

    private sealed record ImageReceipt(string MediaType, long Length, string Sha256)
    {
        public string FilePath(string key) => key + "-" + Sha256 + ".image";
        public ComicPage Page(string key) => new(FilePath(key), MediaType, Length, Sha256);
    }

    internal async Task<ComicPage?> ReadAsync(string directory, Uri url, CancellationToken token)
    {
        string key = CacheKey(directory, url);
        try
        {
            await using var metadata = OpenRead(key + ".json");
            if (metadata.Length > 4096) return null;
            var receipt = await JsonSerializer.DeserializeAsync<ImageReceipt>(metadata, cancellationToken: token).ConfigureAwait(false);
            if (receipt is null || receipt.Length is < ImageHeaderLength or > MaxImageBytes ||
                receipt.Sha256 is not { Length: 64 } || !receipt.Sha256.All(Uri.IsHexDigit)) return null;
            return await MatchesAsync(receipt, key, token).ConfigureAwait(false) ? receipt.Page(key) : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<bool> MatchesAsync(ImageReceipt receipt, string key, CancellationToken token)
    {
        string file = receipt.FilePath(key);
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
        await using var input = OpenRead(file);
        if (input.Length != receipt.Length) return false;
        var header = new byte[ImageHeaderLength];
        await input.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (GetImageMediaType(header) != receipt.MediaType) return false;
        input.Position = 0;
        byte[] hash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), receipt.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<ComicPage> DownloadAsync(string directory, Uri url, CancellationToken token)
    {
        string key = CacheKey(directory, url);
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        string receiptTemp = temp + ".json";
        using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestStop.CancelAfter(requestTimeout);
        try
        {
            ImageReceipt receipt = await FetchImageAsync(url, temp, requestStop.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!await MatchesAsync(receipt, key, token).ConfigureAwait(false))
                File.Move(temp, receipt.FilePath(key), overwrite: true);

            await using (var output = OpenWrite(receiptTemp))
                await JsonSerializer.SerializeAsync(output, receipt, cancellationToken: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(receiptTemp, key + ".json", overwrite: true);
            return receipt.Page(key);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException($"Сервер изображений {sourceName} не ответил вовремя.", error);
        }
        finally
        {
            TryDelete(temp);
            TryDelete(receiptTemp);
        }
    }

    private async Task<ImageReceipt> FetchImageAsync(Uri url, string temp, CancellationToken token)
    {
        using HttpResponseMessage response = await fetch(url, token).ConfigureAwait(false);
        long? expectedLength = response.Content.Headers.ContentLength;
        if (expectedLength is < ImageHeaderLength or > MaxImageBytes)
            throw new InvalidDataException($"{sourceName} вернул изображение недопустимого размера.");

        await using Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[CopyBufferSize];
        int count = await input.ReadAtLeastAsync(buffer, ImageHeaderLength, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (count < ImageHeaderLength || GetImageMediaType(buffer) is not { } mediaType)
            throw new InvalidDataException($"{sourceName} не вернул поддерживаемое изображение страницы.");

        await using var output = OpenWrite(temp);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long length = 0;
        do
        {
            length += count;
            if (length > MaxImageBytes)
                throw new InvalidDataException($"Изображение {sourceName} превышает допустимый размер.");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
        }
        while (count > 0);

        if (expectedLength is { } expected && length != expected)
            throw new InvalidDataException($"{sourceName} вернул неполное изображение страницы.");
        await output.FlushAsync(token).ConfigureAwait(false);
        return new ImageReceipt(mediaType, length, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static string? GetImageMediaType(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "image/jpeg";
        if (header.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "image/png";
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)) return "image/gif";
        if (header.StartsWith("RIFF"u8) && header[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static FileStream OpenWrite(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
