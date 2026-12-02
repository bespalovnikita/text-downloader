using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;
using TextDownloader.Core;

namespace TextDownloader;

internal static class ComicBitmapDecoder
{
    private const int MaxDecodedPixels = 64_000_000;
    private const int MaxDisplayedPixels = 24_000_000;
    private const int MaxTileHeight = 4096;

    public static IReadOnlyList<BitmapSource> DecodePage(Stream source, CbzImageInfo info, int requestedWidth,
        CancellationToken token)
    {
        using var codec = OpenCodec(source, info);
        int width = Math.Min(info.Width, Math.Min(requestedWidth, 1600));
        int bound = (int)Math.Sqrt((double)MaxDisplayedPixels * info.Width / info.Height);
        width = Math.Max(1, Math.Min(width, bound));
        int height = ScaledHeight(width, info);
        using var decoded = Decode(codec, Math.Min(1f, (float)width / info.Width), token);
        using var image = SKImage.FromBitmap(decoded);

        var frames = new List<BitmapSource>();
        for (int top = 0; top < height; top += MaxTileHeight)
        {
            token.ThrowIfCancellationRequested();
            int tileHeight = Math.Min(MaxTileHeight, height - top);
            var rectangle = new SKRect(0, (float)top * decoded.Height / height, decoded.Width,
                (float)(top + tileHeight) * decoded.Height / height);
            frames.Add(Draw(image, rectangle, width, tileHeight));
        }
        return frames;
    }

    public static BitmapSource DecodeCover(Stream source, CbzImageInfo info)
    {
        const int coverWidth = 128;
        const int coverHeight = 176;
        using var codec = OpenCodec(source, info);
        float scale = Math.Max((float)coverWidth / info.Width, (float)coverHeight / info.Height);
        using var decoded = Decode(codec, Math.Min(1f, scale), CancellationToken.None);
        using var image = SKImage.FromBitmap(decoded);
        float width = Math.Min(decoded.Width, (float)decoded.Height * coverWidth / coverHeight);
        float height = Math.Min(decoded.Height, (float)decoded.Width * coverHeight / coverWidth);
        float left = (decoded.Width - width) / 2;
        return Draw(image, new SKRect(left, 0, left + width, height), coverWidth, coverHeight);
    }

    private static SKCodec OpenCodec(Stream source, CbzImageInfo info)
    {
        if (info.Width < 1 || info.Height < 1 || (long)info.Width * info.Height > MaxDecodedPixels)
            throw new InvalidDataException("Изображение слишком велико для просмотра.");
        var codec = SKCodec.Create(source) ?? throw new InvalidDataException("Изображение не удалось прочитать.");
        if (codec.Info.Width == info.Width && codec.Info.Height == info.Height) return codec;
        codec.Dispose();
        throw new InvalidDataException("Размер изображения не совпадает с заголовком.");
    }

    private static SKBitmap Decode(SKCodec codec, float scale, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var size = codec.GetScaledDimensions(scale);
        var format = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap();
        try
        {
            if (!bitmap.TryAllocPixels(format) ||
                codec.GetPixels(format, bitmap.GetPixels()) != SKCodecResult.Success)
                throw new InvalidDataException("Изображение повреждено или не поддерживается.");
            token.ThrowIfCancellationRequested();
            bitmap.SetImmutable();
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static int ScaledHeight(int width, CbzImageInfo info) =>
        Math.Clamp((int)Math.Round((double)info.Height * width / info.Width), 1, MaxDisplayedPixels / width);

    private static BitmapSource Draw(SKImage image, SKRect source, int width, int height)
    {
        using var tile = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(tile);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawImage(image, source, new SKRect(0, 0, width, height), new SKSamplingOptions(SKFilterMode.Linear));
        canvas.Flush();
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null,
            tile.GetPixels(), checked(tile.RowBytes * height), tile.RowBytes);
        bitmap.Freeze();
        return bitmap;
    }
}
