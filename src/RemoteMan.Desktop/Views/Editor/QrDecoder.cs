using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using ZXing;
using ZXing.Common;

namespace RemoteMan.Desktop.Views.Editor;

/// <summary>Reads the otpauth:// link out of a 2FA setup QR code (screenshot, clipboard or image file).</summary>
public static class QrDecoder
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff"];

    public static string? Decode(Bitmap source)
    {
        int w = source.PixelSize.Width, h = source.PixelSize.Height;
        using var wb = new WriteableBitmap(source.PixelSize, source.Dpi, PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        byte[] px;
        using (var fb = wb.Lock())
        {
            source.CopyPixels(fb);
            px = new byte[w * 4 * h];
            for (var y = 0; y < h; y++) Marshal.Copy(fb.Address + y * fb.RowBytes, px, y * w * 4, w * 4);
        }
        // Drop alpha: screenshots often come with an all-zero alpha channel.
        var rgb = new byte[w * 3 * h];
        for (int i = 0, j = 0; i < px.Length; i += 4, j += 3) { rgb[j] = px[i]; rgb[j + 1] = px[i + 1]; rgb[j + 2] = px[i + 2]; }
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { TryHarder = true, TryInverted = true, PossibleFormats = [BarcodeFormat.QR_CODE] },
        };
        return reader.Decode(new RGBLuminanceSource(rgb, w, h, RGBLuminanceSource.BitmapFormat.BGR24))?.Text;
    }

    public static string? DecodeFile(string path)
    {
        using var bmp = new Bitmap(path);
        return Decode(bmp);
    }

    /// <summary>Decodes a copied image or a copied image file. Null when there is none or no QR code in it.</summary>
    public static async Task<(bool HadImage, string? Text)> DecodeClipboardAsync(IClipboard? clipboard)
    {
        if (clipboard is null) return (false, null);
        try
        {
            if (await clipboard.TryGetBitmapAsync() is { } bmp)
                using (bmp) return (true, Decode(bmp));
        }
        catch (Exception) { /* no image */ }
        var had = false;
        try
        {
            if (await clipboard.TryGetFilesAsync() is { } files)
                foreach (var f in files)
                    if (f.TryGetLocalPath() is { } p && IsImageFile(p))
                    {
                        had = true;
                        if (DecodeFile(p) is { } text) return (true, text);
                    }
        }
        catch (Exception) { /* no files */ }
        return (had, null);
    }

    public static bool IsImageFile(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());
}
