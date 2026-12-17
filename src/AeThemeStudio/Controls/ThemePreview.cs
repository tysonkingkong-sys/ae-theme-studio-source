using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using AeThemeStudio.Core;

namespace AeThemeStudio.Controls;

/// <summary>
/// A picture of After Effects in a theme: the workspace (measured from the user's AE, or a standard one) in the
/// theme's interface colors, with a sketch of each panel's content, and every image layer placed exactly where the
/// native library will draw it (behind panel content, around the comp). Scales to fit.
/// </summary>
public sealed class ThemePreview : Viewbox
{
    /// <summary>The six interface colors: background (frame), panel, surface (rows), secondary text, text, accent.</summary>
    public sealed record Colors(Color Frame, Color Panel, Color Surface, Color TextDim, Color Text, Color Accent, Color Playhead);

    public static Colors AeDefault { get; } = new(C("#1D1D1D"), C("#232323"), C("#2B2B2B"), C("#8C8C8C"), C("#C9C9C9"), C("#2D8CEB"), C("#54A3F6"));

    static Color C(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch (FormatException) { return System.Windows.Media.Colors.Gray; }
    }

    static Color Mix(Color a, Color b, double t) => Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    /// <summary>The colors After Effects shows for an interface setting (null or off: AE's own).</summary>
    public static Colors ColorsFor(InterfaceTint? tint)
    {
        if (tint is not { Strength: > 0 }) return AeDefault;
        var effective = tint.Effective() ?? tint;
        var playhead = effective.Elements?.GetValueOrDefault("playhead") is { } ph ? C(ph) : (Color?)null;
        if (effective.Palette is { } p)
        {
            var accent = C(p.Accent);
            return new Colors(C(p.Background), C(p.Panel), C(p.Surface), C(p.TextDim), C(p.Text), accent, playhead ?? accent);
        }
        // One tint color over AE's greys.
        var c = C(effective.Color);
        var s = Math.Clamp(effective.Strength, 0, 1);
        var d = AeDefault;
        return d with { Frame = Mix(d.Frame, c, 0.25 * s), Panel = Mix(d.Panel, c, 0.3 * s), Surface = Mix(d.Surface, c, 0.3 * s), Playhead = playhead ?? d.Playhead };
    }

    readonly Canvas _canvas = new();
    readonly Dictionary<string, BitmapSource?> _pics = new(StringComparer.OrdinalIgnoreCase);
    int _generation;

    public ThemePreview()
    {
        Stretch = Stretch.Uniform;
        Child = _canvas;
        RenderOptions.SetBitmapScalingMode(_canvas, BitmapScalingMode.HighQuality);
    }

    /// <summary>Draws the preview; images load in the background (a newer call wins).</summary>
    public async Task ShowAsync(AeLayout layout, Colors colors, IReadOnlyList<ImageLayer> bottomToTop)
    {
        var generation = ++_generation;
        var paths = bottomToTop.Where(l => !l.Hidden && !string.IsNullOrWhiteSpace(l.Path)).Select(l => l.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // Only this theme's pictures stay in memory (each is several megabytes).
        foreach (var gone in _pics.Keys.Except(paths, StringComparer.OrdinalIgnoreCase).ToList()) _pics.Remove(gone);
        var pics = new Dictionary<string, BitmapSource?>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (var path in paths)
        {
            if (_pics.TryGetValue(path, out var cached)) pics[path] = cached;
            else missing.Add(path);
        }
        // Keep cached images on screen while drawing immediately (no blank-image flash on color/tab changes).
        Draw(layout, colors, bottomToTop, pics);
        if (missing.Count == 0) return;
        foreach (var path in missing)
        {
            var loaded = await Thumbnails.GetAsync(path, 1280);
            pics[path] = loaded;
            if (loaded != null) _pics[path] = loaded;
        }
        if (generation != _generation) return;
        Draw(layout, colors, bottomToTop, pics);
    }

    void Draw(AeLayout layout, Colors k, IReadOnlyList<ImageLayer> layers, Dictionary<string, BitmapSource?> pics)
    {
        _canvas.Children.Clear();
        var w = layout.Window;
        _canvas.Width = w.W;
        _canvas.Height = w.H;
        Add(Rect(w, k.Frame));

        // Panels: tab strip with the tab name, then the content area.
        foreach (var p in layout.Panels)
        {
            Add(Rect(new Box(p.Bounds.X - 3, p.Bounds.Y - 26, p.Bounds.W + 6, p.Bounds.H + 29), Mix(k.Frame, k.Panel, 0.4)));
            Add(Rect(p.Bounds, k.Panel));
        }
        Add(Rect(layout.Viewer, Mix(k.Panel, System.Windows.Media.Colors.Black, 0.25)));

        // Image layers, bottom to top, clipped like the native library draws them.
        foreach (var l in layers)
        {
            if (l.Hidden || !pics.TryGetValue(l.Path, out var pic) || pic == null) continue;
            var windowWide = l.Target is ImageLayer.Window or "" or null;
            Geometry? shared = windowWide ? ClipFor(layout.VisibleFor(l.Target ?? "", l.Panel)) : null;
            foreach (var area in layout.AreasFor(l.Target ?? "", l.Panel))
            {
                // Real pixel sizes only matter for proportions here; the preview bitmap has the same aspect.
                var placed = AeLayout.Place(area, pic.PixelWidth, pic.PixelHeight, l.X, l.Y, l.Scale, l.Rotation);
                var host = new Canvas { Width = w.W, Height = w.H, Clip = shared ?? ClipFor(new[] { area }), IsHitTestVisible = false };
                var holder = new Grid { Width = placed.Width, Height = placed.Height, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(placed.Rotation), Opacity = l.Opacity };
                var img = new Image { Source = pic, Stretch = Stretch.Fill };
                if (l.Blur > 0.05) img.Effect = new BlurEffect { Radius = l.Blur * placed.Width / 1920, RenderingBias = RenderingBias.Performance };
                holder.Children.Add(img);
                if (l.Dim > 0.005) holder.Children.Add(new Rectangle { Fill = Brushes.Black, Opacity = l.Dim, OpacityMask = new ImageBrush(pic) });
                Canvas.SetLeft(holder, placed.CenterX - placed.Width / 2);
                Canvas.SetTop(holder, placed.CenterY - placed.Height / 2);
                host.Children.Add(holder);
                Add(host);
            }
        }

        // Panel content sketched on top (AE draws its UI over the images), in the theme's text colors.
        foreach (var p in layout.Panels)
        {
            var label = new TextBlock { Text = p.Name, FontSize = 13, Foreground = new SolidColorBrush(k.Text), MaxWidth = Math.Max(10, p.Bounds.W - 12), TextTrimming = TextTrimming.CharacterEllipsis };
            Canvas.SetLeft(label, p.Bounds.X + 8);
            Canvas.SetTop(label, p.Bounds.Y - 21);
            Add(label);
            Sketch(p, k);
        }

        // The comp: footage is never covered.
        var v = layout.Viewer;
        var compH = v.H * 0.6;
        var compW = Math.Min(v.W * 0.62, compH * 16 / 9);
        compH = compW * 9 / 16;
        Add(Rect(new Box(v.CenterX - compW / 2, v.CenterY - compH / 2, compW, compH), Color.FromRgb(0x0C, 0x0C, 0x0E)));
    }

    /// <summary>Bars standing in for a panel's text, rows and values, so the theme's colors read like AE.</summary>
    void Sketch(PanelArea p, Colors k)
    {
        var b = p.Bounds;
        var name = p.Name;
        double y = b.Y + 14;
        if (name.Equals("Timeline", StringComparison.OrdinalIgnoreCase))
        {
            var left = b.W * 0.34;
            for (var i = 0; i < 6 && y + 20 < b.Bottom; i++, y += 26)
            {
                Add(Rect(new Box(b.X + 4, y, left - 8, 22), i % 2 == 0 ? k.Surface : Mix(k.Surface, k.Panel, 0.5), 0.9));
                Add(Rect(new Box(b.X + 40, y + 8, left * 0.45, 6), k.Text, 0.8));
                Add(Rect(new Box(b.X + left + 4, y + 3, b.W - left - 12, 16), Mix(k.Accent, k.Panel, 0.45), 0.85));
            }
            Add(Rect(new Box(b.X + left + b.W * 0.18, b.Y, 2, b.H), k.Playhead));
            return;
        }
        if (name.StartsWith("Effect Controls", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Properties", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < 8 && y + 14 < b.Bottom; i++, y += 24)
            {
                Add(Rect(new Box(b.X + 16, y + 4, b.W * 0.32, 6), i == 0 ? k.Text : k.TextDim, 0.85));
                if (i > 0) Add(Rect(new Box(b.X + b.W * 0.5, y + 4, b.W * 0.16, 6), k.Accent, 0.9));
            }
            return;
        }
        for (var i = 0; i < 7 && y + 14 < b.Bottom; i++, y += 22)
            Add(Rect(new Box(b.X + 14, y + 4, Math.Min(b.W - 28, b.W * (0.35 + (i * 37 % 40) / 100.0)), 6), i == 0 ? k.Text : k.TextDim, 0.7));
    }

    static Geometry ClipFor(IEnumerable<Box> boxes)
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var b in boxes) group.Children.Add(new RectangleGeometry(new Rect(b.X, b.Y, Math.Max(0, b.W), Math.Max(0, b.H))));
        group.Freeze();
        return group;
    }

    static Rectangle Rect(Box b, Color color, double opacity = 1)
    {
        var r = new Rectangle { Width = Math.Max(0, b.W), Height = Math.Max(0, b.H), Fill = new SolidColorBrush(color), Opacity = opacity, IsHitTestVisible = false };
        Canvas.SetLeft(r, b.X);
        Canvas.SetTop(r, b.Y);
        return r;
    }

    void Add(UIElement e) => _canvas.Children.Add(e);
}
