using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace TextDownloader.Core;

public sealed partial class CbzArchive
{
    private const int ImagePrefixSize = 32;
    private const int MaxJpegHeaderBytes = 1024 * 1024;
    private const int MaxImageDimension = 200_000;
    private const long MaxImagePixels = 64_000_000;

    private async Task<CbzImageInfo> ReadPageInfoAsync(CbzPage page, ZipArchiveEntry entry, CancellationToken token)
    {
        if (_imageInfo.TryGetValue(page, out var cached)) return cached;
        try
        {
            await using var stream = entry.Open();
            var prefix = new byte[(int)Math.Min(page.Length, ImagePrefixSize)];
            await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
            CbzImageInfo? info;
            if (prefix[0] == 0xFF && prefix[1] == 0xD8 && prefix[2] == 0xFF)
            {
                int length = (int)Math.Min(page.Length, MaxJpegHeaderBytes);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    prefix.CopyTo(buffer, 0);
                    await stream.ReadExactlyAsync(buffer.AsMemory(prefix.Length, length - prefix.Length), token).ConfigureAwait(false);
                    info = ReadJpegInfo(buffer.AsSpan(0, length));
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            else info = ReadImagePrefix(prefix);
            if (info is null || info.Width is <= 0 or > MaxImageDimension || info.Height is <= 0 or > MaxImageDimension ||
                (long)info.Width * info.Height > MaxImagePixels)
                throw new InvalidDataException("В архиве CBZ есть изображение неподдерживаемого формата или размера.");
            _imageInfo.Add(page, info);
            return info;
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("В архиве CBZ повреждено изображение страницы.", error);
        }
    }

    private static CbzImageInfo? ReadImagePrefix(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 24 && header.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) &&
            BinaryPrimitives.ReadUInt32BigEndian(header[8..]) == 13 && header[12..].StartsWith("IHDR"u8))
            return new("image/png", BinaryPrimitives.ReadInt32BigEndian(header[16..]), BinaryPrimitives.ReadInt32BigEndian(header[20..]));
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))
            return new("image/gif", BinaryPrimitives.ReadUInt16LittleEndian(header[6..]), BinaryPrimitives.ReadUInt16LittleEndian(header[8..]));
        if (!header.StartsWith("RIFF"u8) || !header[8..].StartsWith("WEBP"u8)) return null;
        if (header.Length >= 30 && header[12..].StartsWith("VP8X"u8))
            return new("image/webp", ReadUInt24(header[24..]) + 1, ReadUInt24(header[27..]) + 1);
        if (header.Length >= 25 && header[12..].StartsWith("VP8L"u8) && header[20] == 0x2F)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[21..]);
            return new("image/webp", (int)(size & 0x3FFF) + 1, (int)((size >> 14) & 0x3FFF) + 1);
        }
        if (header.Length >= 30 && header[12..].StartsWith("VP8 "u8) &&
            header[23] == 0x9D && header[24] == 0x01 && header[25] == 0x2A)
            return new("image/webp", BinaryPrimitives.ReadUInt16LittleEndian(header[26..]) & 0x3FFF,
                BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) & 0x3FFF);
        return null;
    }

    private static CbzImageInfo? ReadJpegInfo(ReadOnlySpan<byte> header)
    {
        int offset = 2;
        while (offset + 4 <= header.Length)
        {
            if (header[offset++] != 0xFF) return null;
            while (offset < header.Length && header[offset] == 0xFF) offset++;
            if (offset >= header.Length - 2) return null;
            byte marker = header[offset++];
            if (marker is 0x00 or 0xD8 or 0xD9 or 0xDA) return null;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) continue;
            int length = BinaryPrimitives.ReadUInt16BigEndian(header[offset..]);
            if (length < 2 || length > header.Length - offset) return null;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return length >= 8
                    ? new("image/jpeg", BinaryPrimitives.ReadUInt16BigEndian(header[(offset + 5)..]),
                        BinaryPrimitives.ReadUInt16BigEndian(header[(offset + 3)..]))
                    : null;
            offset += length;
        }
        return null;
    }

    private static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
}
