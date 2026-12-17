using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>
/// Per-panel backgrounds. After Effects' interface library draws images into named panels, so a panel's color
/// or gradient is a small generated image (shaped like the panel, so cover-fit shows all of it) placed as that
/// panel's background layer. The colors and angle are kept in the file name, so the editor can read them back:
/// fill-RRGGBB-RRGGBB-angle-WxH.png.
/// </summary>
public static class PanelFills
{
    /// <summary><see cref="ImageLayer.Role"/> of a panel's background layer (as opposed to stickers on it).</summary>
    public const string BackgroundRole = "panel-background";

    static readonly Regex Name = new(@"^fill-([0-9A-F]{6})-([0-9A-F]{6})-(\d{1,3})-\d+x\d+\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Directory => Path.Combine(AppPaths.DataDir, "panel-fills");

    /// <summary>
    /// The fill image for a solid color (b = a) or a gradient from a to b. Angle: 0 top→bottom, 90 left→right,
    /// 45 top-left→bottom-right, 135 bottom-left→top-right. Shaped like the panel (w×h) so nothing is cropped.
    /// </summary>
    public static string Make(string colorA, string colorB, int angle, double panelW, double panelH, string? directory = null)
    {
        var a = Clean(colorA);
        var b = Clean(colorB);
        angle = ((angle % 360) + 360) % 360;
        var w = 256;
        var h = (int)Math.Clamp(Math.Round(256 * Math.Max(1, panelH) / Math.Max(1, panelW)), 8, 1024);
        if (a == b) { w = 16; h = Math.Max(4, (int)Math.Round(16.0 * h / 256)); } // a solid color needs no detail
        var dir = directory ?? Directory;
        var path = Path.Combine(dir, $"fill-{a}-{b}-{angle}-{w}x{h}.png");
        if (File.Exists(path)) return path;
        System.IO.Directory.CreateDirectory(dir);

        var (ra, ga, ba) = ColorUtil.ParseHex("#" + a);
        var (rb, gb, bb) = ColorUtil.ParseHex("#" + b);
        var rad = angle * Math.PI / 180;
        double sx = Math.Sin(rad), sy = Math.Cos(rad);
        var norm = Math.Abs(sx) + Math.Abs(sy);
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var t = Math.Clamp(((x + 0.5) / w - 0.5) * sx / norm + ((y + 0.5) / h - 0.5) * sy / norm + 0.5, 0, 1);
                var i = (y * w + x) * 4;
                pixels[i] = (byte)Math.Round(ba + (bb - ba) * t);
                pixels[i + 1] = (byte)Math.Round(ga + (gb - ga) * t);
                pixels[i + 2] = (byte)Math.Round(ra + (rb - ra) * t);
                pixels[i + 3] = 255;
            }
        var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var temp = path + ".tmp";
        using (var stream = File.Create(temp)) encoder.Save(stream);
        File.Move(temp, path, overwrite: true);
        return path;
    }

    /// <summary>The colors and angle of a generated fill, or null for any other image.</summary>
    public static (string a, string b, int angle)? Parse(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var m = Name.Match(Path.GetFileName(path));
        if (!m.Success) return null;
        return ("#" + m.Groups[1].Value.ToUpperInvariant(), "#" + m.Groups[2].Value.ToUpperInvariant(), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    static string Clean(string hex) => (ColorUtil.Normalize(hex) ?? "#000000").TrimStart('#').ToUpperInvariant();
}
