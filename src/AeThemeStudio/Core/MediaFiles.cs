using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>
/// Moving pictures for image layers: a GIF with more than one frame, or a short video. After Effects gets the file
/// as it is (the native library decodes every frame and loops it); this app shows a still of it everywhere it
/// previews a layer: the GIF's first frame, or a video's poster frame from Windows (cached as a PNG).
/// </summary>
public static class MediaFiles
{
    public static readonly string[] VideoExtensions = { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".webm", ".mkv" };

    /// <summary>For open-file dialogs: every picture and moving picture a layer can use.</summary>
    public const string DialogFilter =
        "Images and loops|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.tif;*.tiff;*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv|" +
        "Images|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp;*.tif;*.tiff|Loops (GIF, video)|*.gif;*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv|All files|*.*";

    /// <summary>Largest moving picture sent to After Effects (it keeps a few seconds of frames in memory either way).</summary>
    public const long MaxMediaBytes = 300L * 1024 * 1024;

    public static bool IsVideo(string? path) =>
        !string.IsNullOrEmpty(path) && VideoExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    static readonly ConcurrentDictionary<string, bool> AnimatedGifs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A video, or a GIF with more than one frame.</summary>
    public static bool IsAnimated(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (IsVideo(path)) return true;
        if (!path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
        var key = $"{path}|{new FileInfo(path).LastWriteTimeUtc.Ticks}";
        return AnimatedGifs.GetOrAdd(key, _ =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                return decoder.Frames.Count > 1;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidOperationException or FileFormatException or COMException or UnauthorizedAccessException)
            {
                return false;
            }
        });
    }

    /// <summary>A file that can be sent to After Effects as a loop: exists, not empty, not too big.</summary>
    public static bool Sendable(string path) =>
        File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaxMediaBytes;

    /// <summary>
    /// The picture to show for a layer file: the file itself, or for a video its poster frame (a cached PNG made by
    /// Windows' own thumbnailer). Null when a video has no poster (no codec for it).
    /// </summary>
    public static string? Still(string? path)
    {
        if (string.IsNullOrEmpty(path) || !IsVideo(path)) return path;
        if (!File.Exists(path)) return null;
        try
        {
            var info = new FileInfo(path);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..20];
            var dir = Path.Combine(AppPaths.DataDir, "posters");
            var poster = Path.Combine(dir, key + ".png");
            if (File.Exists(poster)) return poster;
            var frame = OnStaThread(() => ShellPicture(info.FullName, 1920));
            if (frame == null) return null;
            if (IsPackedAlpha(path)) frame = Unpack(frame);
            Directory.CreateDirectory(dir);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            var temp = poster + "." + Environment.CurrentManagedThreadId + ".tmp";
            using (var stream = File.Create(temp)) encoder.Save(stream);
            File.Move(temp, poster, overwrite: true);
            return poster;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>"name.alpha.mp4": a video with its transparency packed beside it (color left half, matte right half).</summary>
    public static bool IsPackedAlpha(string? path) =>
        IsVideo(path) && Path.GetFileName(path!).Contains(".alpha.", StringComparison.OrdinalIgnoreCase);

    /// <summary>A packed-alpha frame as a transparent picture: the left half, see-through where the right half is dark.</summary>
    static BitmapSource Unpack(BitmapSource packed)
    {
        var src = new FormatConvertedBitmap(packed, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth / 2, h = src.PixelHeight, stride = src.PixelWidth * 4;
        var pixels = new byte[stride * h];
        src.CopyPixels(pixels, stride, 0);
        var output = new byte[w * 4 * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int i = y * stride + x * 4, m = y * stride + (x + w) * 4 + 1, o = (y * w + x) * 4;
                output[o] = pixels[i];
                output[o + 1] = pixels[i + 1];
                output[o + 2] = pixels[i + 2];
                output[o + 3] = pixels[m];
            }
        var result = BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, output, w * 4);
        result.Freeze();
        return result;
    }

    static T? OnStaThread<T>(Func<T?> work) where T : class
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return work();
        T? result = null;
        var thread = new Thread(() => { try { result = work(); } catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException) { } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(20));
        return result;
    }

    // ---- Windows' thumbnailer (the picture Explorer shows for the file)

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);

    static readonly Dictionary<string, BitmapSource?> AppIcons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A program's own icon at its largest size (the one Explorer shows), with its transparency. Null if it has none.</summary>
    public static BitmapSource? AppIcon(string exe)
    {
        lock (AppIcons)
        {
            if (AppIcons.TryGetValue(exe, out var known)) return known;
            BitmapSource? icon = null;
            try { if (File.Exists(exe)) icon = OnStaThread(() => ShellIcon(exe, 256)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException or InvalidOperationException or NotSupportedException) { }
            return AppIcons[exe] = icon;
        }
    }

    static BitmapSource? ShellIcon(string path, int size)
    {
        const int BiggerSizeOk = 0x1, IconOnly = 0x4;
        SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
        try
        {
            if (factory.GetImage(new SIZE { cx = size, cy = size }, BiggerSizeOk | IconOnly, out var hbitmap) != 0 || hbitmap == IntPtr.Zero) return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                // The shell hands back premultiplied color with alpha; WPF reads the handle as opaque, so say what it is.
                int w = source.PixelWidth, h = source.PixelHeight, stride = w * 4;
                var pixels = new byte[stride * h];
                source.CopyPixels(pixels, stride, 0);
                var hasAlpha = false;
                for (var i = 3; i < pixels.Length && !hasAlpha; i += 4) hasAlpha = pixels[i] != 0;
                var icon = BitmapSource.Create(w, h, 96, 96, hasAlpha ? System.Windows.Media.PixelFormats.Pbgra32 : System.Windows.Media.PixelFormats.Bgr32, null, pixels, stride);
                icon.Freeze();
                return icon;
            }
            finally { DeleteObject(hbitmap); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    static BitmapSource? ShellPicture(string path, int size)
    {
        const int ResizeToFit = 0x0, BiggerSizeOk = 0x1, ThumbnailOnly = 0x8;
        SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
        try
        {
            if (factory.GetImage(new SIZE { cx = size, cy = size }, ResizeToFit | BiggerSizeOk | ThumbnailOnly, out var hbitmap) != 0 || hbitmap == IntPtr.Zero) return null;
            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                // The thumbnail of a video is opaque: drop the alpha channel GDI leaves undefined.
                var opaque = new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgr32, null, 0);
                opaque.Freeze();
                return opaque;
            }
            finally { DeleteObject(hbitmap); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }
}
