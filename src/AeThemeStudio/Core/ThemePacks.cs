using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>
/// Builds a full theme pack (like "Miku · SEKAI") from a folder of images:
///  - colors are taken from the art (the main hue for the panels, its most vivid colors for the accents)
///  - the largest opaque landscape image becomes the frosted wallpaper across all panels, and the loading splash
///  - tall transparent cut-outs stand on either side of the comp
///  - small transparent stickers become the viewer's corner badge and panel stickers
/// Files whose names start with "wallpaper", "splash", "left", "right", "badge" or "sticker" override the guesses.
/// </summary>
public static class ThemePacks
{
    public static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff" };

    public sealed record ImageInfo(string Path, int Width, int Height, double TransparentShare)
    {
        public double Aspect => (double)Width / Height;
        public bool Transparent => TransparentShare > 0.08;
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path).ToLowerInvariant();
    }

    static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Downloads", "Desktop", "Pictures", "My Pictures", "Documents", "My Documents", "Images", "Photos", "Screenshots", "AE Theme Packs",
    };

    public static Theme FromFolder(string folder, string? name = null)
    {
        var enumOptions = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 };
        var files = Directory.EnumerateFiles(folder, "*", enumOptions)
            .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Take(64)
            .ToList();
        if (files.Count == 0) throw new InvalidDataException($"No readable images were found in {folder}. Pick a folder with PNG, JPG, or WebP pictures.");
        return FromFiles(files, name ?? new DirectoryInfo(folder).Name);
    }

    /// <summary>Builds a full theme from one or more image files (no folder required).</summary>
    public static Theme FromFiles(IEnumerable<string> files, string? name = null)
    {
        var images = files
            .Where(f => !string.IsNullOrWhiteSpace(f) && ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .Select(Inspect).Where(i => i != null).Select(i => i!).ToList();
        if (images.Count == 0) throw new InvalidDataException("None of the chosen files could be read as an image. Try a PNG, JPG, or WebP picture.");

        ImageInfo? Named(string prefix) => images.FirstOrDefault(i => i.Name.StartsWith(prefix, StringComparison.Ordinal));
        var opaque = images.Where(i => !i.Transparent).OrderByDescending(i => (long)i.Width * i.Height).ToList();
        var wallpaper = Named("wallpaper") ?? opaque.FirstOrDefault(i => i.Aspect >= 1.1) ?? opaque.FirstOrDefault() ?? images.OrderByDescending(i => (long)i.Width * i.Height).First();
        var splash = Named("splash") ?? wallpaper; // the main key art, unless one is named
        var cutouts = images.Where(i => i.Transparent && i.Aspect < 0.95 && i.Height >= 400 && i != wallpaper).OrderByDescending(i => i.Height).ToList();
        var left = Named("left") ?? cutouts.ElementAtOrDefault(0);
        var right = Named("right") ?? cutouts.Where(i => i != left).FirstOrDefault();
        var stickers = images.Where(i => i.Transparent && i != left && i != right && i != wallpaper && (i.Aspect >= 0.75 || i.Height < 400))
            .OrderBy(i => i.Name.StartsWith("badge", StringComparison.Ordinal) ? 0 : i.Name.StartsWith("sticker", StringComparison.Ordinal) ? 1 : 2)
            .ThenBy(i => i.Name).ToList();

        name ??= DefaultName(images, wallpaper);

        // Colors: the characters (cut-outs and stickers) count most, then the wallpaper.
        var tint = PaletteFrom(new[] { (wallpaper.Path, 1.0) }
            .Concat(new[] { left, right }.Where(i => i != null).Select(i => (i!.Path, 2.5)))
            .Concat(stickers.Take(4).Select(i => (i.Path, 1.5))).ToList());

        // Bottom to top, laid out like Miku · SEKAI.
        var layers = new List<ImageLayer>
        {
            new() { Path = wallpaper.Path, Target = ImageLayer.Window, Opacity = 0.55, Blur = 18, Dim = 0.3 },
        };
        // Cut-outs stand ~88% of the viewer's height beside the comp (scale is relative to "just covers").
        if (left != null) layers.Add(new() { Path = left.Path, Target = ImageLayer.Viewer, X = 0.12, Y = 0.52, Scale = CutoutScale(left), Opacity = 0.95 });
        if (right != null) layers.Add(new() { Path = right.Path, Target = ImageLayer.Viewer, X = 0.87, Y = 0.52, Scale = CutoutScale(right), Opacity = 0.95 });
        var stickerSpots = new (string target, string? panel, double x, double y, double scale)[]
        {
            (ImageLayer.Viewer, null, 0.945, 0.86, 0.14),          // corner badge
            (ImageLayer.OnePanel, "Project", 0.5, 0.85, 0.2),
            (ImageLayer.OnePanel, "Effect Controls", 0.82, 0.8, 0.3),
            (ImageLayer.Window, null, 0.74, 0.9, 0.075),            // over the timeline
        };
        for (var i = 0; i < Math.Min(stickers.Count, stickerSpots.Length); i++)
        {
            var spot = stickerSpots[i];
            layers.Add(new() { Path = stickers[i].Path, Target = spot.target, Panel = spot.panel, X = spot.x, Y = spot.y, Scale = spot.scale, Opacity = 1 });
        }

        var labels = LabelsFrom(tint);
        return new Theme
        {
            Name = name,
            Author = "You",
            Interface = tint,
            Labels = labels,
            Expression = ExpressionFrom(tint),
            Viewer = new ViewerColors { Background = -1, Grid = tint.Palette!.TextDim, Guide = tint.Elements!["playhead"] },
            Backgrounds = new PanelBackgrounds { Layers = layers },
            Splash = new ThemeSplash { Image = splash.Path, ShadeLeft = true },
        };
    }

    /// <summary>A friendly default name for images picked directly: the folder's name if they share a named folder, else the main picture's file name.</summary>
    static string DefaultName(IReadOnlyList<ImageInfo> images, ImageInfo main)
    {
        if (images.Count > 1)
        {
            var parents = images.Select(i => Path.GetDirectoryName(i.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (parents.Count == 1 && parents[0] is { Length: > 0 } dir)
            {
                var folderName = new DirectoryInfo(dir).Name;
                if (!string.IsNullOrWhiteSpace(folderName) && !GenericFolderNames.Contains(folderName))
                    return folderName;
            }
        }
        var stem = Path.GetFileNameWithoutExtension(main.Path).Replace('_', ' ').Replace('-', ' ').Trim();
        return stem.Length > 0 ? stem : "My Theme";
    }

    /// <summary>A viewer about 1.66:1; a cut-out of aspect a covering its width, scaled to ~88% of its height.</summary>
    static double CutoutScale(ImageInfo i) => Math.Round(Math.Clamp(0.53 * i.Aspect, 0.15, 1.0), 2);

    static ImageInfo? Inspect(string path)
    {
        try
        {
            var source = Load(path, 160);
            if (source == null) return null;
            int width, height;
            // Size from the header only, through a stream that's closed right away (a decoder made from a path
            // would keep the user's file locked).
            using (var stream = File.OpenRead(path))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                width = decoder.Frames[0].PixelWidth;
                height = decoder.Frames[0].PixelHeight;
            }
            var pixels = Pixels(source);
            var transparent = pixels.Count(p => (p >> 24) < 40) / (double)pixels.Length;
            return new ImageInfo(path, width, height, transparent);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    static BitmapSource? Load(string path, int width)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(path);
        image.DecodePixelWidth = width;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    static uint[] Pixels(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return pixels;
    }

    /// <summary>
    /// The theme's colors from the art: the most common hue (weighted by saturation) colors the panels; the most
    /// vivid color near it is the accent, and the most vivid color far from it (or its complement) the second accent.
    /// </summary>
    public static InterfaceTint PaletteFrom(string imagePath) => PaletteFrom(new[] { (imagePath, 1.0) });

    /// <summary>Colors from several images; each image's pixels count with its weight (all images count equally per pixel budget).</summary>
    public static InterfaceTint PaletteFrom(IReadOnlyList<(string path, double weight)> images)
    {
        var bins = new double[36];
        var samples = new List<(double h, double s, double v)>();
        foreach (var (path, weight) in images)
        {
            var source = Load(path, 200);
            if (source == null) continue;
            var pixels = Pixels(source);
            var opaque = Math.Max(1, pixels.Count(p => (p >> 24) >= 128));
            foreach (var p in pixels)
            {
                if ((p >> 24) < 128) continue;
                ColorUtil.RgbToHsv((byte)(p >> 16), (byte)(p >> 8), (byte)p, out var h, out var s, out var v);
                if (s < 0.15 || v < 0.15) continue;
                bins[(int)(h / 10) % 36] += s * v * weight * 10000.0 / opaque; // same budget per image, times its weight
                samples.Add((h, s, v));
            }
        }
        var main = samples.Count == 0 ? 210.0 : Enumerable.Range(0, 36).OrderByDescending(i => bins[i] + bins[(i + 35) % 36] * 0.5 + bins[(i + 1) % 36] * 0.5).First() * 10 + 5.0;
        static double HueGap(double a, double b) { var d = Math.Abs(a - b) % 360; return d > 180 ? 360 - d : d; }
        var vivid = samples.Where(x => x.v > 0.45).OrderByDescending(x => x.s * x.v).ToList();
        var accent = vivid.FirstOrDefault(x => HueGap(x.h, main) < 25);
        var accentHue = accent == default ? main : accent.h;
        var second = vivid.FirstOrDefault(x => HueGap(x.h, accentHue) > 70);
        var markerHue = second == default ? (accentHue + 150) % 360 : second.h;

        string Hsv(double h, double s, double v)
        {
            var (r, g, b) = ColorUtil.HsvToRgb(h, Math.Clamp(s, 0, 1), Math.Clamp(v, 0, 1));
            return ColorUtil.ToHex(r, g, b);
        }

        var accentHex = Hsv(accentHue, 0.7, 0.85);
        var markerHex = Hsv(markerHue, 0.75, 1.0);
        return new InterfaceTint
        {
            Color = accentHex,
            Strength = 1,
            Vibrance = 0.6,
            TextColor = 0.7,
            Palette = new InterfacePalette
            {
                Background = Hsv(main, 0.65, 0.17),
                Panel = Hsv(main, 0.6, 0.26),
                Surface = Hsv(main, 0.55, 0.35),
                TextDim = Hsv(main, 0.35, 0.78),
                Text = Hsv(main, 0.04, 0.97),
                Accent = accentHex,
            },
            Elements = new Dictionary<string, string>
            {
                ["playhead"] = markerHex,
                ["selection"] = Hsv(accentHue, 0.75, 0.5),
                ["values"] = Hsv(accentHue, 0.45, 1.0),
                ["keyframes"] = Hsv(markerHue, 0.45, 0.85),
                ["scroll-thumb"] = accentHex,
                ["work-area"] = Hsv(accentHue, 0.6, 0.55),
                ["navigator"] = Hsv(accentHue, 0.55, 0.45),
            },
        };
    }

    internal static List<LabelColor> LabelsFrom(InterfaceTint tint)
    {
        ColorUtil.RgbToHsv(ColorUtil.ParseHex(tint.Palette!.Accent).r, ColorUtil.ParseHex(tint.Palette.Accent).g, ColorUtil.ParseHex(tint.Palette.Accent).b, out var h0, out _, out _);
        // Twelve evenly spaced hues starting at the accent, then four deeper shades of the first ones.
        var labels = new List<LabelColor>();
        for (var i = 0; i < 12; i++)
        {
            var (r, g, b) = ColorUtil.HsvToRgb(h0 + i * 30, 0.6, 0.95);
            labels.Add(new LabelColor($"Hue {i + 1}", ColorUtil.ToHex(r, g, b)));
        }
        for (var i = 0; i < 4; i++)
        {
            var (r, g, b) = ColorUtil.HsvToRgb(h0 + i * 90, 0.75, 0.55);
            labels.Add(new LabelColor($"Deep {i + 1}", ColorUtil.ToHex(r, g, b)));
        }
        return labels;
    }

    internal static Dictionary<string, string> ExpressionFrom(InterfaceTint tint)
    {
        var p = tint.Palette!;
        string Hue(int offset)
        {
            var (r0, g0, b0) = ColorUtil.ParseHex(p.Accent);
            ColorUtil.RgbToHsv(r0, g0, b0, out var h, out _, out _);
            var (r, g, b) = ColorUtil.HsvToRgb(h + offset, 0.55, 0.95);
            return ColorUtil.ToHex(r, g, b);
        }
        return new Dictionary<string, string>
        {
            ["background"] = p.Panel, ["text"] = p.Text, ["comment"] = p.TextDim, ["keyword"] = tint.Elements!["playhead"],
            ["string"] = Hue(120), ["number"] = Hue(60), ["identifier"] = p.Accent, ["operator"] = Hue(180),
            ["braceLight"] = Hue(90), ["braceBad"] = "#FF5C70", ["lineNumbers"] = p.TextDim, ["indentGuide"] = p.Surface,
            ["selection"] = p.Surface,
        };
    }
}
