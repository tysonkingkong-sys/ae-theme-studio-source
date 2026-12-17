using System;
using System.Collections.Generic;
using System.Linq;

namespace AeThemeStudio.Core;

/// <summary>
/// Color theory for themes.
///   - Colors are designed in OKLCH (perceptual lightness, chroma, hue), so equal steps look equal.
///   - Readability is measured with WCAG contrast ratios (text 7:1, secondary text and values 4.5:1, UI marks 3:1).
/// </summary>
public static class ColorTheory
{
    public readonly record struct Lch(double L, double C, double H);

    // ---- Conversions ---------------------------------------------------------------------------------------

    static double Lin(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    static double Gam(double c) => c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;

    static (double L, double a, double b) ToLab(string hex)
    {
        var (r8, g8, b8) = ColorUtil.ParseHex(hex);
        double r = Lin(r8 / 255.0), g = Lin(g8 / 255.0), b = Lin(b8 / 255.0);
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
                1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
                0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }

    public static Lch ToLch(string hex)
    {
        var (L, a, b) = ToLab(hex);
        var h = Math.Atan2(b, a) * 180 / Math.PI;
        return new Lch(L, Math.Sqrt(a * a + b * b), h < 0 ? h + 360 : h);
    }

    /// <summary>Linear RGB of an OKLCH color (may be out of gamut).</summary>
    static (double r, double g, double b) Linear(double L, double C, double H)
    {
        var a = C * Math.Cos(H * Math.PI / 180);
        var b = C * Math.Sin(H * Math.PI / 180);
        var l = L + 0.3963377774 * a + 0.2158037573 * b;
        var m = L - 0.1055613458 * a - 0.0638541728 * b;
        var s = L - 0.0894841775 * a - 1.2914855480 * b;
        l = l * l * l; m = m * m * m; s = s * s * s;
        return (4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
                -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
                -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s);
    }

    static bool InGamut((double r, double g, double b) c) =>
        c.r >= -1e-4 && c.r <= 1.0001 && c.g >= -1e-4 && c.g <= 1.0001 && c.b >= -1e-4 && c.b <= 1.0001;

    /// <summary>The most chroma a hue can have at a lightness and still be a real sRGB color.</summary>
    public static double MaxChroma(double L, double H)
    {
        double lo = 0, hi = 0.4;
        for (var i = 0; i < 24; i++)
        {
            var mid = (lo + hi) / 2;
            if (InGamut(Linear(L, mid, H))) lo = mid; else hi = mid;
        }
        return lo;
    }

    /// <summary>An OKLCH color as hex; chroma is reduced (hue and lightness kept) if it falls outside sRGB.</summary>
    public static string Hex(double L, double C, double H)
    {
        L = Math.Clamp(L, 0, 1);
        C = Math.Min(Math.Max(C, 0), MaxChroma(L, H));
        var (r, g, b) = Linear(L, C, ((H % 360) + 360) % 360);
        byte B(double x) => (byte)Math.Round(Math.Clamp(Gam(Math.Clamp(x, 0, 1)), 0, 1) * 255);
        return ColorUtil.ToHex(B(r), B(g), B(b));
    }

    public static string Hex(Lch c) => Hex(c.L, c.C, c.H);

    /// <summary>WCAG relative luminance.</summary>
    public static double Luminance(string hex)
    {
        var (r, g, b) = ColorUtil.ParseHex(hex);
        return 0.2126 * Lin(r / 255.0) + 0.7152 * Lin(g / 255.0) + 0.0722 * Lin(b / 255.0);
    }

    /// <summary>WCAG contrast ratio, 1..21.</summary>
    public static double Contrast(string a, string b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>Perceptual difference (OKLab distance; ~0.02 is just noticeable, 0.1+ clearly different).</summary>
    public static double DeltaE(string a, string b)
    {
        var p = ToLab(a);
        var q = ToLab(b);
        return Math.Sqrt((p.L - q.L) * (p.L - q.L) + (p.a - q.a) * (p.a - q.a) + (p.b - q.b) * (p.b - q.b));
    }

    static double Wrap(double h) => ((h % 360) + 360) % 360;

    // ---- Checks ----------------------------------------------------------------------------------------------

    /// <summary>The color AE ends up drawing for an element (with vibrance and text color applied).</summary>
    public static string Drawn(InterfaceTint effective, string id)
    {
        if (effective.Elements != null && effective.Elements.TryGetValue(id, out var hex) && ColorUtil.Normalize(hex) is { } n) return n;
        var element = InterfaceElements.Find(id)!;
        return effective.Palette != null ? element.Default(effective.Palette) : "#" + element.AeColors[0][..6];
    }

    /// <summary>Readability and color-theory problems in a theme (empty = passes).</summary>
    public static List<string> Check(Theme theme)
    {
        var issues = new List<string>();
        if (theme.Interface?.Palette == null) return issues;
        var e = theme.Interface.Effective();
        string C(string id) => Drawn(e, id);
        void Need(string what, string fg, string bg, double ratio)
        {
            var r = Contrast(fg, bg);
            if (r < ratio) issues.Add($"{what}: {r:0.0}:1 (needs {ratio}:1) {fg} on {bg}");
        }

        Need("text on panel", C("text"), C("panel"), 7);
        Need("text on layer rows", C("text"), C("layer-rows"), 4.5);
        Need("tab labels on frame", C("tab-text"), C("app-bg"), 4.5);
        Need("secondary text on panel", e.Palette!.TextDim, C("panel"), 4.5);
        Need("values on panel", C("values"), C("panel"), 4.5);
        Need("text on selection", C("text"), C("selection"), 3);
        Need("playhead on track rows", C("playhead"), C("track-rows"), 3);
        Need("keyframes on track rows", C("keyframes"), C("track-rows"), 2.5);
        if (!(Luminance(C("app-bg")) <= Luminance(C("panel")) && Luminance(C("panel")) <= Luminance(C("layer-rows"))))
            issues.Add("depth order: frame, panel and rows should step up in lightness");

        if (theme.Expression is { } x && x.TryGetValue("background", out var bg))
            foreach (var (key, min) in new[] { ("text", 7.0), ("keyword", 4.5), ("string", 4.5), ("number", 4.5), ("identifier", 4.5), ("operator", 4.5), ("comment", 3.0) })
                if (x.TryGetValue(key, out var fg)) Need("expression " + key, fg, bg, min);

        var main = (theme.Labels ?? new List<LabelColor>()).Take(8).Select(l => l.Color).Where(c => ColorUtil.Normalize(c) != null).ToList();
        for (var i = 0; i < main.Count; i++)
            for (var j = i + 1; j < main.Count; j++)
                if (DeltaE(main[i], main[j]) < 0.06) issues.Add($"labels {i + 1} and {j + 1} are too alike ({main[i]}, {main[j]})");
        return issues;
    }

    /// <summary>
    /// Makes an existing theme pass <see cref="Check"/> while keeping its identity: vibrance and text color are
    /// lowered only as far as needed, then failing colors move in lightness only (hue and chroma kept).
    /// </summary>
    public static void Repair(Theme theme)
    {
        var t = theme.Interface;
        if (t?.Palette == null) return;
        t.Elements ??= new Dictionary<string, string>();
        const string White = "#F2F2F2";

        // Vibrance: as much as the panels can take and still carry white text at AAA with headroom.
        while (t.Vibrance > 0)
        {
            var e = t.Effective();
            if (Contrast(White, Drawn(e, "panel")) >= 9 && Contrast(White, Drawn(e, "layer-rows")) >= 6.5 && Contrast(White, Drawn(e, "track-rows")) >= 6) break;
            t.Vibrance = Math.Max(0, Math.Round(t.Vibrance - 0.05, 2));
        }

        // Moves one element's lightness (base color, so vibrance still applies on top) until it meets a ratio.
        void Fix(string id, string against, double ratio, bool moveBackground = false)
        {
            for (var i = 0; i < 80; i++)
            {
                var e = t.Effective();
                string fg = Drawn(e, moveBackground ? against : id), bg = Drawn(e, moveBackground ? id : against);
                if (Contrast(fg, bg) >= ratio) return;
                var c = ToLch(Drawn(t, id));
                var lighter = moveBackground ? Luminance(fg) < 0.18 : Luminance(bg) < 0.18;
                var l = c.L + (lighter ? 0.01 : -0.01);
                if (l <= 0.02 || l >= 0.995) return;
                t.Elements[id] = Hex(l, c.C, c.H);
            }
        }

        // Text first gives up color, then gains lightness.
        while (t.TextColor > 0 && Contrast(Drawn(t.Effective(), "text"), Drawn(t.Effective(), "panel")) < 7.2)
            t.TextColor = Math.Max(0, Math.Round(t.TextColor - 0.05, 2));
        // Secondary text first: several row colors are mixed from it, so it has to settle before they're measured.
        for (var i = 0; i < 80 && Contrast(t.Effective().Palette!.TextDim, Drawn(t.Effective(), "panel")) < 4.5; i++)
        {
            var c = ToLch(t.Palette.TextDim);
            t.Palette.TextDim = Hex(c.L + 0.01, c.C, c.H);
        }

        // Fixes can move each other's backgrounds (depth fixes change rows), so run them until nothing changes.
        for (var pass = 0; pass < 4; pass++)
        {
            var before = string.Join(",", t.Elements.OrderBy(k => k.Key).Select(k => k.Key + k.Value));
            Fix("text", "panel", 7);
            Fix("text", "layer-rows", 4.5);
            Fix("tab-text", "app-bg", 4.5);
            Fix("values", "panel", 4.5);
            Fix("selection", "text", 3, moveBackground: true);

            // Depth: frame, panel and rows step up in lightness.
            var eff = t.Effective();
            if (Luminance(Drawn(eff, "app-bg")) > Luminance(Drawn(eff, "panel")))
            {
                var c = ToLch(Drawn(t, "panel"));
                t.Elements["app-bg"] = Hex(c.L - 0.05, c.C, c.H);
            }
            eff = t.Effective();
            if (Luminance(Drawn(eff, "panel")) > Luminance(Drawn(eff, "layer-rows")))
            {
                var c = ToLch(Drawn(t, "panel"));
                t.Elements["layer-rows"] = Hex(c.L + 0.05, c.C, c.H);
            }
            Fix("playhead", "track-rows", 3);
            Fix("keyframes", "track-rows", 2.5);
            if (before == string.Join(",", t.Elements.OrderBy(k => k.Key).Select(k => k.Key + k.Value))) break;
        }

        // Expression editor tokens.
        if (theme.Expression is { } x && x.TryGetValue("background", out var bg))
            foreach (var (key, min) in new[] { ("text", 7.0), ("keyword", 4.5), ("string", 4.5), ("number", 4.5), ("identifier", 4.5), ("operator", 4.5), ("comment", 3.0), ("lineNumbers", 3.0) })
                if (x.TryGetValue(key, out var fg) && ColorUtil.Normalize(fg) != null)
                {
                    var c = ToLch(fg);
                    var lighter = Luminance(bg) < 0.18;
                    for (var i = 0; i < 80 && Contrast(fg, bg) < min; i++)
                    {
                        c = c with { L = c.L + (lighter ? 0.01 : -0.01) };
                        fg = Hex(c);
                    }
                    x[key] = fg;
                }

        // Labels that read as the same color: turn the later one around the wheel until it stands apart.
        var labels = theme.Labels ?? new List<LabelColor>();
        for (var i = 1; i < Math.Min(8, labels.Count); i++)
        {
            if (!Enumerable.Range(0, i).Any(j => DeltaE(labels[j].Color, labels[i].Color) < 0.06)) continue;
            var c = ToLch(labels[i].Color);
            for (var step = 0; step < 18 && Enumerable.Range(0, i).Any(j => DeltaE(labels[j].Color, Hex(c)) < 0.06); step++)
                c = c with { H = Wrap(c.H + 20) };
            labels[i].Color = Hex(c);
        }
    }
}
