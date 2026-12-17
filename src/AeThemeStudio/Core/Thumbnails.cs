using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>
/// Small copies of images for lists and previews, decoded off the UI thread and cached on disk (a theme pack's
/// renders are large PNGs; decoding them every time the list shows would be slow). Two decode at a time.
/// </summary>
public static class Thumbnails
{
    static readonly SemaphoreSlim Gate = new(2);
    static string Dir => Path.Combine(AppPaths.DataDir, "thumbs");

    /// <summary>How much disk the cache may use; past it the oldest thumbnails go (they're remade when needed).</summary>
    public const long CacheBudgetBytes = 120L * 1024 * 1024;

    static int _pruned;

    public static async Task<BitmapSource?> GetAsync(string? path, int width)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        // Once per run, off to the side: keep the cache inside its budget.
        if (Interlocked.Exchange(ref _pruned, 1) == 0) _ = Task.Run(() => Prune(Dir, CacheBudgetBytes));
        await Gate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => Make(path, width)).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    static BitmapSource? Make(string path, int width)
    {
        try
        {
            var info = new FileInfo(path);
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{width}")))[..20];
            var cached = Path.Combine(Dir, key + ".png");
            if (File.Exists(cached)) return Load(cached, 0);
            if (MediaFiles.Still(path) is not { } still) return null; // a video's poster frame
            // Never bigger than the picture itself, never taller than twice the width asked for: a narrow, very
            // tall picture blown up to "thumbnail width" would be a hundred megabytes.
            if (ThemeArt.ImageSize(still) is not { } size) return null;
            var image = Load(still, DecodeWidth(size.w, size.h, width));
            Directory.CreateDirectory(Dir);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            var temp = cached + "." + Environment.CurrentManagedThreadId + ".tmp";
            using (var stream = File.Create(temp)) encoder.Save(stream);
            File.Move(temp, cached, overwrite: true);
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or FileFormatException or COMException)
        {
            return null;
        }
    }

    /// <summary>The width to decode a w x h picture at for a thumbnail <paramref name="width"/> wide.</summary>
    internal static int DecodeWidth(int w, int h, int width)
    {
        if (w <= 0 || h <= 0) return Math.Max(1, width);
        var scale = Math.Min(1.0, Math.Min((double)width / w, width * 2.0 / h));
        return Math.Max(1, (int)Math.Round(w * scale));
    }

    /// <summary>Deletes the oldest files of a cache folder until it fits the budget, and any half-written ones.</summary>
    internal static void Prune(string dir, long budget)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            long total = 0;
            foreach (var file in new DirectoryInfo(dir).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc))
            {
                var stale = file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) && file.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-10);
                var length = file.Length; // read now: a deleted file can't say how big it was
                if (!stale && total + length <= budget)
                {
                    total += length;
                    continue;
                }
                // Over the budget with this one (one oversized file doesn't take everything older with it), or half-written.
                try { file.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { total += length; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static BitmapImage Load(string path, int width)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.UriSource = new Uri(path);
        if (width > 0) b.DecodePixelWidth = width;
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        b.EndInit();
        b.Freeze();
        return b;
    }
}
