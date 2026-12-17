using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>Pictures on their way into a pack that gets shared: kept to a sensible size, and a theme's card picture.</summary>
public static class PackImages
{
    /// <summary>No side of a shared picture needs to be longer than After Effects' window is wide.</summary>
    const int MaxSide = 2560;
    /// <summary>Files under this go in as they are.</summary>
    const long KeepAsIsBytes = 1_500_000;

    public const int CoverWidth = 960, CoverHeight = 540;

    static BitmapSource Decode(string path, int decodeWidth = 0)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(path);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
        image.EndInit();
        image.Freeze();
        return image;
    }

    static bool HasTransparency(BitmapSource source)
    {
        if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32 && source.Format != PixelFormats.Rgba64 && source.Format != PixelFormats.Prgba64) return false;
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bgra.PixelWidth * 4;
        var row = new byte[stride];
        // Every fourth row is plenty to tell a cut-out from a full picture.
        for (var y = 0; y < bgra.PixelHeight; y += 4)
        {
            bgra.CopyPixels(new Int32Rect(0, y, bgra.PixelWidth, 1), row, stride, 0);
            for (var x = 3; x < stride; x += 4)
                if (row[x] < 250) return true;
        }
        return false;
    }

    public static byte[] Jpeg(BitmapSource source, int quality = 90)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Copies a picture into a pack. A big one is scaled to at most 2560 on its long side and, unless it has
    /// see-through parts, saved as JPEG; returns the file name it ended up with (the extension can change).
    /// A picture that can't be read is copied untouched.
    /// </summary>
    public static string CopyShrunk(string source, string targetWithoutExtension)
    {
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (new FileInfo(source).Length <= KeepAsIsBytes)
        {
            File.Copy(source, targetWithoutExtension + extension, overwrite: true);
            return Path.GetFileName(targetWithoutExtension + extension);
        }
        try
        {
            BitmapSource image = Decode(source);
            var longSide = Math.Max(image.PixelWidth, image.PixelHeight);
            if (longSide > MaxSide)
            {
                var scaled = new TransformedBitmap(image, new ScaleTransform((double)MaxSide / longSide, (double)MaxSide / longSide));
                scaled.Freeze();
                image = scaled;
            }
            if (HasTransparency(image))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var file = File.Create(targetWithoutExtension + ".png");
                encoder.Save(file);
                return Path.GetFileName(targetWithoutExtension + ".png");
            }
            File.WriteAllBytes(targetWithoutExtension + ".jpg", Jpeg(image));
            return Path.GetFileName(targetWithoutExtension + ".jpg");
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            File.Copy(source, targetWithoutExtension + extension, overwrite: true);
            return Path.GetFileName(targetWithoutExtension + extension);
        }
    }

    /// <summary>A card picture made from any image: its middle, cropped to 16:9 and scaled to 960x540 (JPEG bytes). Null if it can't be read.</summary>
    public static byte[]? CoverFrom(string path)
    {
        try
        {
            var image = Decode(path, 1920);
            return Jpeg(Fit(image, CoverWidth, CoverHeight), 88);
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            return null;
        }
    }

    /// <summary>Crops a picture to a shape (keeping its middle) and scales it to exactly that size.</summary>
    public static BitmapSource Fit(BitmapSource image, int width, int height)
    {
        var shape = (double)width / height;
        int cropWidth = image.PixelWidth, cropHeight = image.PixelHeight;
        if ((double)cropWidth / cropHeight > shape) cropWidth = (int)Math.Round(cropHeight * shape);
        else cropHeight = (int)Math.Round(cropWidth / shape);
        var crop = new CroppedBitmap(image, new Int32Rect((image.PixelWidth - cropWidth) / 2, (image.PixelHeight - cropHeight) / 2, cropWidth, cropHeight));
        var scaled = new TransformedBitmap(crop, new ScaleTransform((double)width / cropWidth, (double)height / cropHeight));
        scaled.Freeze();
        return scaled;
    }

    /// <summary>A picture from bytes (a card's cover fetched from the community store). Null if they aren't one.</summary>
    public static BitmapSource? FromBytes(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(bytes);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = 640;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or FileFormatException)
        {
            return null;
        }
    }
}
