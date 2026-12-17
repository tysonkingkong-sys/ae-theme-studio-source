using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>
/// The pictures sent to After Effects: a size check from the header, and cached copies with blur, dimming or a
/// scale-down applied.
/// </summary>
public static class ThemeArt
{
    /// <summary>Largest image sent to AE as it is, per side and in pixels. Bigger ones get a scaled-down copy: AE
    /// decodes every layer at full size into its own memory, and a giant image there can take AE down.</summary>
    public const int MaxSentSide = 8192;
    public const long MaxSentPixels = 40_000_000;

    /// <summary>Largest image file opened at all.</summary>
    public const long MaxImageBytes = 200L * 1024 * 1024;

    /// <summary>The pixel size from the image's header (nothing decoded), or null if it isn't an image this can read.</summary>
    public static (int w, int h)? ImageSize(string path)
    {
        try
        {
            if (MediaFiles.IsVideo(path)) path = MediaFiles.Still(path) ?? "";
            if (!File.Exists(path) || new FileInfo(path).Length is 0 or > MaxImageBytes) return null;
            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            return frame.PixelWidth > 0 && frame.PixelHeight > 0 ? (frame.PixelWidth, frame.PixelHeight) : null;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidOperationException
                                       or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OverflowException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The image a layer sends to AE, or null when it shouldn't send one (missing, unreadable, not an image): the
    /// original, or a cached copy with frosted-glass blur and dimming applied (blur in pixels of a 1920-wide image),
    /// or scaled down when it's too big for AE to hold.
    /// </summary>
    public static string? SendablePath(string path, double blur, double dim)
    {
        // A loop (GIF, video) goes as it is: After Effects decodes its frames. Blur and dim don't apply to it.
        if (MediaFiles.IsAnimated(path)) return MediaFiles.Sendable(path) ? path : null;
        if (ImageSize(path) is not { } size) return null;
        var tooBig = size.w > MaxSentSide || size.h > MaxSentSide || (long)size.w * size.h > MaxSentPixels;
        if (!tooBig && blur <= 0.05 && dim <= 0.005) return path;
        try { return Processed(path, blur, dim, size); }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidOperationException
                                       or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or OutOfMemoryException or FormatException)
        {
            return tooBig ? null : path; // a plain image AE can still take; a giant one never goes as it is
        }
    }

    public static string Processed(string path, double blur, double dim) =>
        ImageSize(path) is { } size ? Processed(path, blur, dim, size) : path;

    static string Processed(string path, double blur, double dim, (int w, int h) size)
    {
        blur = double.IsFinite(blur) ? Math.Clamp(blur, 0, 200) : 0;
        dim = double.IsFinite(dim) ? Math.Clamp(dim, 0, 1) : 0;
        var info = new FileInfo(path);
        var key = Hash($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{blur:0.##}|{dim:0.###}");
        var output = Path.Combine(CacheDir, key[..16] + ".png");
        if (File.Exists(output)) return output;
        Directory.CreateDirectory(CacheDir);

        // Work at most 2560 wide (and 2560 tall): plenty for a background, and fast. Decoded straight to that
        // size, so a giant source never sits in memory at full size.
        var k = Math.Min(1.0, 2560.0 / Math.Max(size.w, size.h));
        var w = Math.Max(1, (int)(size.w * k));
        var h = Math.Max(1, (int)(size.h * k));
        var source = new BitmapImage();
        source.BeginInit();
        source.UriSource = new Uri(info.FullName);
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (k < 1) source.DecodePixelWidth = w;
        source.EndInit();
        source.Freeze();
        var radius = blur * w / 1920.0;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // Drawn a little larger, so the blur doesn't fade the edges in.
            var grow = radius > 0 ? radius * 2 : 0;
            dc.DrawImage(source, new Rect(-grow, -grow, w + grow * 2, h + grow * 2));
        }
        if (radius > 0) visual.Effect = new System.Windows.Media.Effects.BlurEffect
        {
            Radius = radius, KernelType = System.Windows.Media.Effects.KernelType.Gaussian, RenderingBias = System.Windows.Media.Effects.RenderingBias.Quality,
        };
        var blurred = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        blurred.Render(visual);

        BitmapSource result = blurred;
        if (dim > 0.005)
        {
            var dimmed = new DrawingVisual();
            using (var dc = dimmed.RenderOpen())
            {
                dc.DrawImage(blurred, new Rect(0, 0, w, h));
                // Darken only where the image is (transparent PNGs stay transparent).
                dc.PushOpacityMask(new ImageBrush(blurred));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(dim, 0, 1) * 255), 0, 0, 0)), null, new Rect(0, 0, w, h));
                dc.Pop();
            }
            var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            target.Render(dimmed);
            result = target;
        }
        result.Freeze();
        Save(result, output);
        return output;
    }

    static string CacheDir => Path.Combine(AppPaths.DataDir, "backgrounds", "cache");

    /// <summary>
    /// Deletes the prepared copies that no After Effects version's saved settings name any more, once they are a
    /// day old: every blur or dim value tried leaves one behind.
    /// </summary>
    public static void PruneCache()
    {
        try
        {
            var inUse = string.Concat(Directory.GetFiles(AppPaths.DataDir, "interface-tint*.txt").Select(File.ReadAllText));
            foreach (var file in new DirectoryInfo(CacheDir).GetFiles())
                if (!inUse.Contains(file.Name) && file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string Hash(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    static void Save(BitmapSource image, string path)
    {
        // Opaque art goes out as JPEG (about a quarter of the size); anything that may be transparent as PNG.
        BitmapEncoder encoder = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            ? new JpegBitmapEncoder { QualityLevel = 92 }
            : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        var temp = path + ".tmp";
        using (var stream = File.Create(temp)) encoder.Save(stream);
        File.Move(temp, path, overwrite: true);
    }
}
