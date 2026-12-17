using System;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;

namespace AeThemeStudio.Core;

// The Windows app's picture code, as far as the shared files name it. On a Mac a theme's pictures ride along
// (in its pack, on its card): After Effects itself only gets the colors.

static class ThemeArt
{
    public static string? SendablePath(string path, double blur, double dim) => null;
}

static class PanelFills
{
    public const string BackgroundRole = "panel-background"; // the value in the Windows app's PanelFills.cs
}

static class MediaFiles
{
    public static bool IsAnimated(string? path) => false;
    public static bool IsPackedAlpha(string? path) => false;
}

static class PackImages
{
    public const int CoverWidth = 960, CoverHeight = 540;
    /// <summary>No side of a shared picture needs to be longer than After Effects' window is wide.</summary>
    const int MaxSide = 2560;

    public static byte[] Jpeg(Bitmap picture, int quality = 90)
    {
        using var stream = new MemoryStream();
        picture.Save(stream, new JpegBitmapEncoderOptions { Quality = quality });
        return stream.ToArray();
    }

    /// <summary>
    /// Copies a picture into a pack, one bigger than 2560 on its long side scaled down to that (a PNG stays a PNG,
    /// anything else becomes a JPEG); returns the file name it ended up with. A picture that can't be read is
    /// copied untouched.
    /// </summary>
    public static string CopyShrunk(string source, string targetWithoutExtension)
    {
        var extension = Path.GetExtension(source).ToLowerInvariant();
        try
        {
            using var image = new Bitmap(source);
            var longSide = Math.Max(image.PixelSize.Width, image.PixelSize.Height);
            if (longSide > MaxSide)
            {
                using var scaled = image.CreateScaledBitmap(new PixelSize(image.PixelSize.Width * MaxSide / longSide, image.PixelSize.Height * MaxSide / longSide));
                if (extension == ".png") scaled.Save(targetWithoutExtension + ".png", new PngBitmapEncoderOptions());
                else File.WriteAllBytes(targetWithoutExtension + (extension = ".jpg"), Jpeg(scaled));
                return Path.GetFileName(targetWithoutExtension + extension);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not IOException and not UnauthorizedAccessException) { } // not a picture the reader knows (a video, a sound); it fails in ways of its own
        File.Copy(source, targetWithoutExtension + extension, overwrite: true);
        return Path.GetFileName(targetWithoutExtension + extension);
    }

    /// <summary>A card picture made from any image: its middle, cropped to 16:9 and scaled to 960x540 (JPEG bytes). Null if it can't be read.</summary>
    public static byte[]? CoverFrom(string path)
    {
        try
        {
            using var image = new Bitmap(path);
            double width = image.PixelSize.Width, height = image.PixelSize.Height;
            var crop = width / height > 16.0 / 9 ? new Rect((width - height * 16 / 9) / 2, 0, height * 16 / 9, height) : new Rect(0, (height - width * 9 / 16) / 2, width, width * 9 / 16);
            using var cover = new RenderTargetBitmap(new PixelSize(CoverWidth, CoverHeight));
            using (var draw = cover.CreateDrawingContext()) draw.DrawImage(image, crop, new Rect(0, 0, CoverWidth, CoverHeight));
            return Jpeg(cover, 88);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>A picture from bytes (a card's cover fetched from the community store). Null if they aren't one.</summary>
    public static Bitmap? FromBytes(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try { return Bitmap.DecodeToWidth(new MemoryStream(bytes), 672); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; } // someone else's bytes: the reader fails in ways of its own
    }
}
