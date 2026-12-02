using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TextDownloader;

internal sealed record ComicReadPosition(string PageName, double Fraction);

internal sealed class ComicReadPositionStore
{
    private readonly string _path;

    public ComicReadPositionStore(string archivePath, string profileDirectory)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(archivePath.ToUpperInvariant())));
        _path = Path.Combine(profileDirectory, "comic-reading", key + ".json");
    }

    public async Task<ComicReadPosition?> ReadAsync(CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is 0 or > 16384) return null;
            var value = await JsonSerializer.DeserializeAsync<ComicReadPosition>(stream, cancellationToken: token)
                .ConfigureAwait(false);
            return value is { PageName.Length: > 0, Fraction: >= 0 and <= 1 } ? value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(ComicReadPosition position)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, position).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
