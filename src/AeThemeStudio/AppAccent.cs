using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AeThemeStudio.Core;

namespace AeThemeStudio;

/// <summary>
/// The app's accent color follows the theme being edited: pick Paper Moon and the studio turns periwinkle, pick
/// SEKAI and it turns teal. One set of live brushes is shared by every window (they sit in each window's own
/// resources, in front of the fixed ones in Styles.xaml), and a change glides from the old color to the new.
/// </summary>
public static class AppAccent
{
    /// <summary>The accent when a theme has no color of its own to lend: the same soft white as the text.</summary>
    public static readonly Color Default = Color.FromRgb(0xED, 0xED, 0xED);

    static readonly SolidColorBrush Accent = Live(Default);
    static readonly SolidColorBrush Hover = Live(AccentTone.Lighter(Default));
    static readonly SolidColorBrush Soft = Live(WithAlpha(Default, 0x2E));
    static Color _current = Default;

    /// <summary>
    /// A brush that stays changeable. WPF freezes the brushes it looks up for styles and templates, and a frozen
    /// brush can't change color; one that holds an animation can't be frozen, so each of these always holds one
    /// (at first, a still one).
    /// </summary>
    static SolidColorBrush Live(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, new Duration(TimeSpan.Zero)));
        return brush;
    }

    /// <summary>Gives a window the live accent brushes. Call before its content loads (in the constructor).</summary>
    public static void Attach(Window window)
    {
        window.Resources["Accent"] = Accent;
        window.Resources["AccentHover"] = Hover;
        window.Resources["AccentSoft"] = Soft;
    }

    /// <summary>The accent for a theme color ("#RRGGBB"), or the default for none or a grey.</summary>
    public static Color For(string? hex) =>
        ColorUtil.TryParseHex(hex, out var r, out var g, out var b) ? AccentTone.Readable(Color.FromRgb(r, g, b)) ?? Default : Default;

    public static void Set(Color color)
    {
        if (color == _current) return;
        _current = color;
        Glide(Accent, color);
        Glide(Hover, AccentTone.Lighter(color));
        Glide(Soft, WithAlpha(color, 0x2E));
    }

    static void Glide(SolidColorBrush brush, Color to)
    {
        // Always an animation, never a plain set (see Live): with motion off it has no length, so the color just changes.
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(to, new Duration(TimeSpan.FromMilliseconds(Motion.Enabled ? 300 : 0))) { EasingFunction = Motion.EaseOut });
    }

    static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
}

/// <summary>The color arithmetic behind the accent (no brushes, so it can be tested on its own).</summary>
internal static class AccentTone
{
    /// <summary>
    /// A theme color made fit for the app's dark surfaces: its hue, at a lightness where it reads as text on dark
    /// and carries dark text on top (the primary button). Greys (and near black or white) have no hue to lend: null.
    /// </summary>
    public static Color? Readable(Color c)
    {
        ToHsl(c, out var h, out var s, out var l);
        if (s < 0.12 || (l < 0.08 || l > 0.96)) return null;
        // Strong colors vibrate against dark surfaces, so the borrowed color is toned down as well as lightened.
        return FromHsl(h, Math.Clamp(s, 0.45, 0.72), 0.76);
    }

    public static Color Lighter(Color c)
    {
        ToHsl(c, out var h, out var s, out var l);
        return FromHsl(h, s, Math.Min(0.9, l + 0.07));
    }

    static void ToHsl(Color c, out double h, out double s, out double l)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;
        l = (max + min) / 2;
        s = d == 0 ? 0 : d / (1 - Math.Abs(2 * l - 1));
        if (d == 0) h = 0;
        else if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }

    static Color FromHsl(double h, double s, double l)
    {
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}
