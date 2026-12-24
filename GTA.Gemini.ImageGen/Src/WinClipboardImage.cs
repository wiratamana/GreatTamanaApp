using System.Runtime.InteropServices;
using SkiaSharp;

namespace GTA.Gemini.ImageGen;

/// <summary>
/// Places an in-memory image (WebP/PNG/JPEG) onto the Windows clipboard in both:
///   - CF_DIB (32-bit bottom-up BGRA flattened onto white — universal across Paint, Word, PowerPoint, Teams, etc.)
///   - Registered "PNG" format (preserves exact pixels and alpha in modern apps)
/// Avalonia 11's IClipboard does not support writing bitmap images directly on Windows.
/// </summary>
internal static class WinClipboardImage
{
    private const uint CF_DIB        = 8;
    private const uint GMEM_MOVEABLE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] private static extern bool   OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool   CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool   EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool   GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);

    public static bool CopyImageToClipboard(byte[] encodedBytes, IntPtr ownerHwnd)
    {
        if (encodedBytes == null || encodedBytes.Length == 0) return false;

        using SKBitmap? decoded = SKBitmap.Decode(encodedBytes);
        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0) return false;

        // Convert to a predictable BGRA8888 bitmap for both PNG and CF_DIB export.
        int w = decoded.Width;
        int h = decoded.Height;
        using var bgra = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using (var canvas = new SKCanvas(bgra))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(decoded, 0, 0);
        }

        byte[] pngBytes;
        using (SKImage img = SKImage.FromBitmap(bgra))
        using (SKData? pngData = img.Encode(SKEncodedImageFormat.Png, 100))
        {
            if (pngData == null) return false;
            pngBytes = pngData.ToArray();
        }

        byte[] dibBytes = BuildBottomUpDib32(bgra);

        // Retry briefly in case another Windows app holds the clipboard lock for a moment.
        bool opened = false;
        for (int i = 0; i < 10 && !(opened = OpenClipboard(ownerHwnd)); i++)
            Thread.Sleep(25);
        if (!opened) return false;

        try
        {
            EmptyClipboard();
            bool okDib = Put(CF_DIB, dibBytes);
            bool okPng = Put(RegisterClipboardFormatW("PNG"), pngBytes);
            return okDib || okPng;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool Put(uint format, byte[] data)
    {
        if (format == 0 || data.Length == 0) return false;

        IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (h == IntPtr.Zero) return false;

        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero) { GlobalFree(h); return false; }
        Marshal.Copy(data, 0, p, data.Length);
        GlobalUnlock(h);

        // After a successful SetClipboardData, Windows owns h; on failure we must free it.
        if (SetClipboardData(format, h) == IntPtr.Zero)
        {
            GlobalFree(h);
            return false;
        }
        return true;
    }

    private static byte[] BuildBottomUpDib32(SKBitmap bgra)
    {
        int w = bgra.Width;
        int h = bgra.Height;
        int stride = w * 4;
        int pixelBytes = stride * h;

        byte[] src = new byte[pixelBytes];
        Marshal.Copy(bgra.GetPixels(), src, 0, pixelBytes);

        const int headerSize = 40;
        byte[] dib = new byte[headerSize + pixelBytes];
        BitConverter.GetBytes(headerSize).CopyTo(dib, 0);   // biSize
        BitConverter.GetBytes(w).CopyTo(dib, 4);            // biWidth
        BitConverter.GetBytes(h).CopyTo(dib, 8);            // biHeight (>0 = bottom-up)
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);    // biPlanes
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);   // biBitCount
        BitConverter.GetBytes(0).CopyTo(dib, 16);           // biCompression = BI_RGB
        BitConverter.GetBytes(pixelBytes).CopyTo(dib, 20);  // biSizeImage

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * stride;
            int dstRow = headerSize + (h - 1 - y) * stride;
            for (int x = 0; x < w; x++)
            {
                int s = srcRow + x * 4;
                int d = dstRow + x * 4;

                byte b = src[s];
                byte g = src[s + 1];
                byte r = src[s + 2];
                byte a = src[s + 3];

                if (a < 255)
                {
                    int inv = 255 - a;
                    b = (byte)((b * a + 255 * inv) / 255);
                    g = (byte)((g * a + 255 * inv) / 255);
                    r = (byte)((r * a + 255 * inv) / 255);
                }

                dib[d]     = b;
                dib[d + 1] = g;
                dib[d + 2] = r;
                dib[d + 3] = 255;
            }
        }

        return dib;
    }
}
