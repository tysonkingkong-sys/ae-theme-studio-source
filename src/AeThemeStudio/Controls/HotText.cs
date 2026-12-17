using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AeThemeStudio.Controls;

/// <summary>
/// A value shown the way After Effects shows property values: blue "hot text" that you drag left/right to
/// scrub (Shift ×10, Ctrl ×0.1) or click to type. The shown number is Value × Factor; Mode "rotation" shows
/// revolutions and degrees like AE ("0x+12.0°").
/// </summary>
public sealed class HotText : Grid
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(HotText),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((HotText)d).Refresh()));
    public static readonly DependencyProperty FactorProperty = DependencyProperty.Register(nameof(Factor), typeof(double), typeof(HotText),
        new PropertyMetadata(1.0, (d, _) => ((HotText)d).Refresh()));
    public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(nameof(Decimals), typeof(int), typeof(HotText),
        new PropertyMetadata(1, (d, _) => ((HotText)d).Refresh()));
    public static readonly DependencyProperty SuffixProperty = DependencyProperty.Register(nameof(Suffix), typeof(string), typeof(HotText),
        new PropertyMetadata("", (d, _) => ((HotText)d).Refresh()));
    public static readonly DependencyProperty ModeProperty = DependencyProperty.Register(nameof(Mode), typeof(string), typeof(HotText),
        new PropertyMetadata("", (d, _) => ((HotText)d).Refresh()));

    /// <summary>Shown units changed per pixel of drag.</summary>
    public double Step { get; set; } = 1;
    public double Minimum { get; set; } = double.MinValue;
    public double Maximum { get; set; } = double.MaxValue;

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Factor { get => (double)GetValue(FactorProperty); set => SetValue(FactorProperty, value); }
    public int Decimals { get => (int)GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }
    public string Suffix { get => (string)GetValue(SuffixProperty); set => SetValue(SuffixProperty, value); }
    public string Mode { get => (string)GetValue(ModeProperty); set => SetValue(ModeProperty, value); }

    public static readonly Brush HotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x72, 0xB7, 0xF9)));
    static readonly Brush HoverBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA8, 0xD3, 0xFF)));

    readonly TextBlock _text;
    readonly TextBox _box;
    double _startX, _startValue;
    bool _dragging, _moved;

    static Brush Freeze(Brush b) { b.Freeze(); return b; }

    public HotText()
    {
        VerticalAlignment = VerticalAlignment.Center;
        _text = new TextBlock { Foreground = HotBrush, Cursor = Cursors.SizeWE, VerticalAlignment = VerticalAlignment.Center, Background = Brushes.Transparent };
        _box = new TextBox
        {
            Visibility = Visibility.Collapsed, MinWidth = 56, Padding = new Thickness(2, 0, 2, 0), FontSize = 12,
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)), Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x09, 0x6F, 0xD1)), BorderThickness = new Thickness(1), CaretBrush = Brushes.White,
        };
        Children.Add(_text);
        Children.Add(_box);
        _text.MouseEnter += (_, _) => _text.Foreground = HoverBrush;
        _text.MouseLeave += (_, _) => { if (!_dragging) _text.Foreground = HotBrush; };
        _text.MouseLeftButtonDown += Text_Down;
        _text.MouseMove += Text_Move;
        _text.MouseLeftButtonUp += Text_Up;
        _box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
            else if (e.Key == Key.Escape) { EndEdit(); e.Handled = true; }
        };
        _box.LostKeyboardFocus += (_, _) => { if (_box.Visibility == Visibility.Visible) Commit(); };
        Refresh();
    }

    double Shown => Value * Factor;

    void Refresh()
    {
        if (_text == null) return;
        if (Mode == "rotation")
        {
            var total = Shown;
            var turns = (int)Math.Truncate(total / 360);
            var degrees = total - turns * 360;
            _text.Text = $"{turns}x{(degrees < 0 ? "" : "+")}{degrees.ToString("0.0", CultureInfo.CurrentCulture)}°";
        }
        else _text.Text = Shown.ToString("F" + Math.Clamp(Decimals, 0, 4), CultureInfo.CurrentCulture) + Suffix;
    }

    void Text_Down(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _moved = false;
        _startX = e.GetPosition(this).X;
        _startValue = Value;
        _text.CaptureMouse();
        e.Handled = true;
    }

    void Text_Move(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var dx = e.GetPosition(this).X - _startX;
        if (!_moved && Math.Abs(dx) < 3) return;
        _moved = true;
        var mult = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : (Keyboard.Modifiers & ModifierKeys.Control) != 0 ? 0.1 : 1;
        Value = Math.Clamp(_startValue + dx * Step * mult / (Factor == 0 ? 1 : Factor), Minimum, Maximum);
    }

    void Text_Up(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _text.ReleaseMouseCapture();
        _text.Foreground = HotBrush;
        if (!_moved) BeginEdit();
        e.Handled = true;
    }

    void BeginEdit()
    {
        _box.Text = Shown.ToString("0.###", CultureInfo.CurrentCulture);
        _text.Visibility = Visibility.Hidden;
        _box.Visibility = Visibility.Visible;
        _box.Focus();
        _box.SelectAll();
    }

    void Commit()
    {
        var text = _box.Text.Replace("%", "").Replace("°", "").Replace("px", "").Trim();
        double shown;
        // Rotation also accepts AE's "1x+30" form.
        var x = text.IndexOf('x');
        if (Mode == "rotation" && x > 0
            && double.TryParse(text[..x], NumberStyles.Float, CultureInfo.CurrentCulture, out var turns)
            && double.TryParse(text[(x + 1)..], NumberStyles.Float, CultureInfo.CurrentCulture, out var deg))
            shown = turns * 360 + deg;
        else if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out shown)
                 && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out shown))
        {
            EndEdit();
            return;
        }
        // "NaN" and "Infinity" parse as numbers; neither is a value anything here can use.
        if (double.IsFinite(shown)) Value = Math.Clamp(shown / (Factor == 0 ? 1 : Factor), Minimum, Maximum);
        EndEdit();
    }

    void EndEdit()
    {
        _box.Visibility = Visibility.Collapsed;
        _text.Visibility = Visibility.Visible;
        Refresh();
    }
}
