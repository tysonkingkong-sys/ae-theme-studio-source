using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using AeThemeStudio.Core;

namespace AeThemeStudio.Mac;

/// <summary>
/// A picture of After Effects in a theme's interface colors: a standard workspace with a sketch of each panel's
/// content. The Windows app's ThemePreview without the picture layers (the Mac version applies colors only).
/// </summary>
public sealed class ThemePreview : Viewbox
{
    readonly Canvas _canvas = new();

    public ThemePreview()
    {
        Stretch = Stretch.Uniform;
        Child = _canvas;
    }

    static Color C(string hex) => Color.TryParse(hex, out var c) ? c : Colors.Gray;

    static Color Mix(Color a, Color b, double t) => Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    public void Show(InterfaceTint tint)
    {
        // After Effects' own colors while the theme is off.
        Color frame = C("#1D1D1D"), panel = C("#232323"), surface = C("#2B2B2B"), dim = C("#8C8C8C"), text = C("#C9C9C9"), accent = C("#2D8CEB"), playhead = C("#54A3F6");
        var effective = tint.Effective();
        if (effective is { Strength: > 0, Palette: { } p })
        {
            (frame, panel, surface, dim, text, accent) = (C(p.Background), C(p.Panel), C(p.Surface), C(p.TextDim), C(p.Text), C(p.Accent));
            playhead = effective.Elements?.GetValueOrDefault("playhead") is { } ph ? C(ph) : accent;
        }

        var layout = AeLayout.Standard;
        _canvas.Children.Clear();
        _canvas.Width = layout.Window.W;
        _canvas.Height = layout.Window.H;
        Add(layout.Window, frame);

        // Panels: tab strip with the tab name, then the content area.
        foreach (var area in layout.Panels)
        {
            var b = area.Bounds;
            Add(new Box(b.X - 3, b.Y - 26, b.W + 6, b.H + 29), Mix(frame, panel, 0.4));
            Add(b, panel);
        }
        Add(layout.Viewer, Mix(panel, Colors.Black, 0.25));

        foreach (var area in layout.Panels)
        {
            var b = area.Bounds;
            var label = new TextBlock { Text = area.Name, FontSize = 13, Foreground = new SolidColorBrush(text), MaxWidth = Math.Max(10, b.W - 12), TextTrimming = TextTrimming.CharacterEllipsis };
            Canvas.SetLeft(label, b.X + 8);
            Canvas.SetTop(label, b.Y - 21);
            _canvas.Children.Add(label);

            // Bars standing in for a panel's text, rows and values, so the theme's colors read like After Effects.
            double y = b.Y + 14;
            if (area.Name.Equals("Timeline", StringComparison.OrdinalIgnoreCase))
            {
                var left = b.W * 0.34;
                for (var i = 0; i < 6 && y + 20 < b.Bottom; i++, y += 26)
                {
                    Add(new Box(b.X + 4, y, left - 8, 22), i % 2 == 0 ? surface : Mix(surface, panel, 0.5), 0.9);
                    Add(new Box(b.X + 40, y + 8, left * 0.45, 6), text, 0.8);
                    Add(new Box(b.X + left + 4, y + 3, b.W - left - 12, 16), Mix(accent, panel, 0.45), 0.85);
                }
                Add(new Box(b.X + left + b.W * 0.18, b.Y, 2, b.H), playhead);
            }
            else if (area.Name.StartsWith("Effect Controls", StringComparison.OrdinalIgnoreCase) || area.Name.StartsWith("Properties", StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 0; i < 8 && y + 14 < b.Bottom; i++, y += 24)
                {
                    Add(new Box(b.X + 16, y + 4, b.W * 0.32, 6), i == 0 ? text : dim, 0.85);
                    if (i > 0) Add(new Box(b.X + b.W * 0.5, y + 4, b.W * 0.16, 6), accent, 0.9);
                }
            }
            else
            {
                for (var i = 0; i < 7 && y + 14 < b.Bottom; i++, y += 22)
                    Add(new Box(b.X + 14, y + 4, Math.Min(b.W - 28, b.W * (0.35 + (i * 37 % 40) / 100.0)), 6), i == 0 ? text : dim, 0.7);
            }
        }

        // The comp: footage is never recolored.
        var v = layout.Viewer;
        var compW = Math.Min(v.W * 0.62, v.H * 0.6 * 16 / 9);
        Add(new Box(v.CenterX - compW / 2, v.CenterY - compW * 9 / 32, compW, compW * 9 / 16), Color.FromRgb(0x0C, 0x0C, 0x0E));
    }

    void Add(Box b, Color color, double opacity = 1)
    {
        var r = new Rectangle { Width = Math.Max(0, b.W), Height = Math.Max(0, b.H), Fill = new SolidColorBrush(color), Opacity = opacity };
        Canvas.SetLeft(r, b.X);
        Canvas.SetTop(r, b.Y);
        _canvas.Children.Add(r);
    }
}
