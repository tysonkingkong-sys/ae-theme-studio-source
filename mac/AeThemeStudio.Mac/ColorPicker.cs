using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AeThemeStudio.Core;

namespace AeThemeStudio.Mac;

/// <summary>
/// Picks a color: a square for how strong and how bright, a strip for the hue, and the color's code to type.
/// The half-swatch on the left keeps the color it opened with: a click goes back to it.
/// </summary>
public sealed class ColorPicker : StackPanel
{
    const double W = 268, SvH = 150;

    public event Action<string>? Picked;

    double _h, _s, _v;
    bool _typing;
    readonly Border _hueFill = new() { CornerRadius = new CornerRadius(5) }, _hueMarker, _now = new();
    readonly Ellipse _svMarker = new() { Width = 14, Height = 14, Stroke = Brushes.White, StrokeThickness = 2 };
    readonly TextBox _hex = new() { Classes = { "hex" }, Margin = new Thickness(8, 0, 0, 0) };

    public ColorPicker(string hex)
    {
        Width = W;

        var sv = new Panel { Height = SvH, Cursor = new Cursor(StandardCursorType.Cross) };
        sv.Children.Add(_hueFill);
        sv.Children.Add(new Border { CornerRadius = new CornerRadius(5), Background = Fade(Colors.White, Color.FromArgb(0, 255, 255, 255), across: true) });
        sv.Children.Add(new Border { CornerRadius = new CornerRadius(5), Background = Fade(Color.FromArgb(0, 0, 0, 0), Colors.Black, across: false) });
        sv.Children.Add(new Canvas { IsHitTestVisible = false, Children = { _svMarker } });
        Drag(sv, at => { _s = Math.Clamp(at.X / W, 0, 1); _v = 1 - Math.Clamp(at.Y / SvH, 0, 1); });

        var rainbow = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative) };
        string[] stops = { "#FF0000", "#FFFF00", "#00FF00", "#00FFFF", "#0000FF", "#FF00FF", "#FF0000" };
        for (var i = 0; i < stops.Length; i++) rainbow.GradientStops.Add(new GradientStop(Color.Parse(stops[i]), i / 6.0));
        _hueMarker = new Border { Width = 8, Height = 20, BorderBrush = Brushes.White, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4) };
        Canvas.SetTop(_hueMarker, -3);
        var hue = new Panel { Height = 14, Margin = new Thickness(0, 12, 0, 0), Cursor = new Cursor(StandardCursorType.Hand) };
        hue.Children.Add(new Border { CornerRadius = new CornerRadius(7), Background = rainbow });
        hue.Children.Add(new Canvas { IsHitTestVisible = false, Children = { _hueMarker } });
        Drag(hue, at => _h = Math.Clamp(at.X / W, 0, 1) * 360);

        var before = new Border { Background = new SolidColorBrush(Color.Parse(hex)), Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(before, "The color it had (click to go back)");
        before.PointerPressed += (_, _) => Set(hex);
        var both = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { before, _now } };
        Grid.SetColumn(_now, 1);
        var swatch = new Border { Width = 52, Height = 28, CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = both };
        _hex.TextChanged += (_, _) =>
        {
            if (_typing || ColorUtil.Normalize(_hex.Text) is not { } typed || typed == Hex) return;
            _typing = true;
            Set(typed);
            _typing = false;
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0), Children = { swatch, _hex } };

        Children.Add(sv);
        Children.Add(hue);
        Children.Add(row);
        var (r, g, b) = ColorUtil.ParseHex(hex);
        ColorUtil.RgbToHsv(r, g, b, out _h, out _s, out _v);
        Show();
    }

    static LinearGradientBrush Fade(Color from, Color to, bool across) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(across ? 1 : 0, across ? 0 : 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(from, 0), new GradientStop(to, 1) },
    };

    /// <summary>Press or drag on <paramref name="area"/> moves the color; <paramref name="move"/> gets the pointer's place in it.</summary>
    void Drag(Panel area, Action<Point> move)
    {
        void At(PointerEventArgs e)
        {
            move(e.GetPosition(area));
            Show();
            Picked?.Invoke(Hex);
        }
        area.PointerPressed += (_, e) => { e.Pointer.Capture(area); At(e); };
        area.PointerMoved += (_, e) => { if (ReferenceEquals(e.Pointer.Captured, area)) At(e); };
        area.PointerReleased += (_, e) => e.Pointer.Capture(null);
    }

    string Hex
    {
        get
        {
            var (r, g, b) = ColorUtil.HsvToRgb(_h, _s, _v);
            return ColorUtil.ToHex(r, g, b);
        }
    }

    void Set(string hex)
    {
        var (r, g, b) = ColorUtil.ParseHex(hex);
        ColorUtil.RgbToHsv(r, g, b, out var h, out _s, out _v);
        if (_s > 0) _h = h; // a grey has no hue of its own: the strip stays where it was
        Show();
        Picked?.Invoke(Hex);
    }

    void Show()
    {
        var (r, g, b) = ColorUtil.HsvToRgb(_h, 1, 1);
        _hueFill.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        _now.Background = new SolidColorBrush(Color.Parse(Hex));
        Canvas.SetLeft(_svMarker, _s * W - 7);
        Canvas.SetTop(_svMarker, (1 - _v) * SvH - 7);
        Canvas.SetLeft(_hueMarker, _h / 360 * W - 4);
        if (!_typing) _hex.Text = Hex;
    }
}
