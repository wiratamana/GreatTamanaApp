using Avalonia.Media.Imaging;
using SkiaSharp;

namespace GTA.Gemini.ImageGen;

/// <summary>In-memory WebP image plus dimensions and original byte count before conversion.</summary>
public sealed record EncodedWebpImage(
    byte[] WebpBytes,
    int    Width,
    int    Height,
    int    OriginalBytesLength,
    int    Quality);

/// <summary>
/// Pure in-memory image decoding and WebP encoding powered by SkiaSharp.
/// Never touches the disk during conversion or preview decoding.
/// </summary>
public static class WebpImageConverter
{
    /// <summary>
    /// Decodes any Skia-supported image (PNG, JPEG, WebP, BMP, GIF, ...) from memory,
    /// applies EXIF orientation if present, and encodes it as WebP at <paramref name="quality"/> (0..100).
    /// </summary>
    public static EncodedWebpImage ConvertToWebp(byte[] rawBytes, int quality)
    {
        if (rawBytes == null || rawBytes.Length == 0)
            throw new InvalidOperationException("Image data is empty.");

        int clampedQuality = Math.Clamp(quality, 1, 100);

        using SKBitmap bitmap = DecodeWithOrientation(rawBytes);
        using SKImage image   = SKImage.FromBitmap(bitmap);
        using SKData? data    = image.Encode(SKEncodedImageFormat.Webp, clampedQuality);

        if (data == null || data.Size == 0)
            throw new InvalidOperationException($"SkiaSharp failed to encode WebP (quality {clampedQuality}).");

        return new EncodedWebpImage(
            WebpBytes:           data.ToArray(),
            Width:               bitmap.Width,
            Height:              bitmap.Height,
            OriginalBytesLength: rawBytes.Length,
            Quality:             clampedQuality);
    }

    /// <summary>Reads a local image file and converts it in memory to WebP at <paramref name="quality"/>.</summary>
    public static EncodedWebpImage ConvertFileToWebp(string filePath, int quality)
    {
        byte[] rawBytes = File.ReadAllBytes(filePath);
        return ConvertToWebp(rawBytes, quality);
    }

    /// <summary>Re-encodes an in-memory image into another format (used only if user picks PNG/JPG in Save dialog).</summary>
    public static byte[] EncodeAs(byte[] encodedBytes, SKEncodedImageFormat format, int quality = 92)
    {
        using SKBitmap bitmap = DecodeWithOrientation(encodedBytes);
        using SKImage image   = SKImage.FromBitmap(bitmap);
        using SKData? data    = image.Encode(format, Math.Clamp(quality, 1, 100));
        if (data == null || data.Size == 0)
            throw new InvalidOperationException($"Failed to encode image as {format}.");
        return data.ToArray();
    }

    /// <summary>Creates an Avalonia Bitmap strictly from in-memory bytes (WebP, PNG, JPEG, ...).</summary>
    public static Bitmap CreateAvaloniaBitmap(byte[] encodedBytes)
    {
        using var ms = new MemoryStream(encodedBytes, writable: false);
        return new Bitmap(ms);
    }

    private static SKBitmap DecodeWithOrientation(byte[] rawBytes)
    {
        using var ms    = new MemoryStream(rawBytes, writable: false);
        using var codec = SKCodec.Create(ms);
        if (codec == null)
            throw new InvalidOperationException("Unsupported or corrupted image format.");

        var info   = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        SKCodecResult result = codec.GetPixels(info, bitmap.GetPixels());
        if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
        {
            bitmap.Dispose();
            throw new InvalidOperationException($"Failed to decode image pixels ({result}).");
        }

        SKEncodedOrigin origin = codec.EncodedOrigin;
        if (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
            return bitmap;

        try
        {
            return ApplyOrientation(bitmap, origin);
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    private static SKBitmap ApplyOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                           or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int w = swap ? src.Height : src.Width;
        int h = swap ? src.Width  : src.Height;

        var dst = new SKBitmap(w, h, src.ColorType, src.AlphaType);
        using var canvas = new SKCanvas(dst);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, w / 2f, 0);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, 0, h / 2f);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(w, 0);
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(90);
                canvas.Translate(0, -src.Height);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(w, h);
                canvas.RotateDegrees(270);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, h);
                canvas.RotateDegrees(270);
                break;
        }
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }
}
