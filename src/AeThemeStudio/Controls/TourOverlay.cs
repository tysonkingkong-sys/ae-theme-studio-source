using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace AeThemeStudio.Controls;

/// <summary>
/// The guided tour: the window dims except for one part of it at a time, and a card beside that part says what
/// it's for. The lit area glides from stop to stop. Next/Back (or the arrow keys) move through the stops; Skip or
/// Escape ends it. While it's up, nothing under it can be clicked.
/// </summary>
public sealed class TourOverlay : Grid
{
    /// <summary>One stop. A null <paramref name="Target"/> (or one that isn't on screen) puts the card in the middle with nothing lit.</summary>
    /// <param name="Before">Runs before the stop is shown: gets the window to where the stop's part is.</param>
    public sealed record Step(string Title, string Body, Func<FrameworkElement?>? Target = null, Action? Before = null);

    const double CardWidth = 348;
    const double Gap = 18;
    const double Edge = 16;

    readonly IReadOnlyList<Step> _steps;
    readonly Action _closed;
    readonly RectangleGeometry _all = new();
    readonly RectangleGeometry _hole = new() { RadiusX = 14, RadiusY = 14 };
    readonly Canvas _canvas = new();
    readonly Border _ring;
    readonly Border _card;
    readonly StackPanel _cardText = new();
    readonly TextBlock _count;
    readonly TextBlock _title;
    readonly TextBlock _body;
    readonly Button _back;
    readonly Button _next;
    int _index;
    bool _placed;
    bool _closing;

    /// <summary>Starts the tour over <paramref name="host"/> (a panel that covers the window). <paramref name="closed"/> runs once, when it ends.</summary>
    public static TourOverlay Start(Panel host, IReadOnlyList<Step> steps, Action closed)
    {
        var tour = new TourOverlay(steps, closed);
        host.Children.Add(tour);
        return tour;
    }

    TourOverlay(IReadOnlyList<Step> steps, Action closed)
    {
        _steps = steps;
        _closed = closed;
        Focusable = true;
        FocusVisualStyle = null;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);

        // Everything under the tour is out of reach, lit or not.
        Children.Add(new Rectangle { Fill = Brushes.Transparent });
        Children.Add(new Path
        {
            Fill = new SolidColorBrush(Color.FromArgb(0xB8, 0x06, 0x06, 0x0A)),
            Data = new CombinedGeometry(GeometryCombineMode.Exclude, _all, _hole),
            IsHitTestVisible = false,
        });

        _ring = new Border { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14), IsHitTestVisible = false, Opacity = 0 };
        _ring.SetResourceReference(Border.BorderBrushProperty, "Accent");
        _canvas.Children.Add(_ring);

        _count = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        _count.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        _title = new TextBlock { FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        _body = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 8, 0, 0) };
        _body.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _cardText.Children.Add(_count);
        _cardText.Children.Add(_title);
        _cardText.Children.Add(_body);

        var skip = new Button { Content = "Skip", ToolTip = "End the tour (Esc). The ? button in the title bar starts it again." };
        skip.SetResourceReference(StyleProperty, "GhostButton");
        skip.Click += (_, _) => Close();
        _back = new Button { Content = "Back", Margin = new Thickness(0, 0, 8, 0) };
        _back.Click += (_, _) => Go(_index - 1);
        _next = new Button { MinWidth = 86, IsDefault = true };
        _next.SetResourceReference(StyleProperty, "PrimaryButton");
        _next.Click += (_, _) => Go(_index + 1);
        var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(_back);
        right.Children.Add(_next);
        var buttons = new DockPanel { Margin = new Thickness(-9, 20, 0, 0) };
        DockPanel.SetDock(skip, Dock.Left);
        buttons.Children.Add(skip);
        buttons.Children.Add(right);

        var content = new StackPanel();
        content.Children.Add(_cardText);
        content.Children.Add(buttons);
        _card = new Border
        {
            Width = CardWidth,
            Padding = new Thickness(22, 20, 20, 16),
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            Child = content,
            Effect = new DropShadowEffect { BlurRadius = 34, ShadowDepth = 12, Direction = 270, Opacity = 0.5, Color = Colors.Black },
        };
        _card.SetResourceReference(Border.BackgroundProperty, "Raised");
        _card.SetResourceReference(Border.BorderBrushProperty, "Hairline");
        _canvas.Children.Add(_card);
        Children.Add(_canvas);

        SizeChanged += (_, _) => Place(animate: false);
        Loaded += (_, _) =>
        {
            Focus();
            Motion.Enter(this, ms: 260);
            Show(0, animate: false);
        };
        PreviewKeyDown += OnKey;
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Right: Go(_index + 1); break;
            case Key.Left: Go(_index - 1); break;
            default: return;
        }
        e.Handled = true;
    }

    void Go(int index)
    {
        if (index < 0) return;
        if (index >= _steps.Count) { Close(); return; }
        Show(index, animate: true);
    }

    void Show(int index, bool animate)
    {
        _index = index;
        var step = _steps[index];
        if (step.Before != null)
        {
            step.Before();
            // Twice: the first pass lays the new view out, and some of it sizes itself from that.
            Window.GetWindow(this)?.UpdateLayout();
            Window.GetWindow(this)?.UpdateLayout();
        }
        // The first stop is the welcome; the rest are counted.
        _count.Text = index == 0 ? "" : $"{index} of {_steps.Count - 1}";
        _count.Visibility = index == 0 ? Visibility.Collapsed : Visibility.Visible;
        _title.Text = step.Title;
        _body.Text = step.Body;
        _back.Visibility = index > 0 ? Visibility.Visible : Visibility.Collapsed;
        _next.Content = index == 0 ? "Start the tour" : index == _steps.Count - 1 ? "Done" : "Next";
        if (animate) Motion.Enter(_cardText, ms: 260);
        Place(animate);
    }

    /// <summary>Lights the current stop's part of the window and puts the card beside it.</summary>
    void Place(bool animate)
    {
        if (ActualWidth < 1 || ActualHeight < 1 || _closing) return;
        animate &= _placed && Motion.Enabled;
        var area = new Rect(0, 0, ActualWidth, ActualHeight);
        _all.Rect = area;

        Rect? lit = null;
        if (_steps[_index].Target?.Invoke() is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 } target)
        {
            var bounds = target.TransformToVisual(this).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            bounds.Inflate(8, 8);
            bounds.Intersect(new Rect(4, 4, Math.Max(0, area.Width - 8), Math.Max(0, area.Height - 8)));
            if (!bounds.IsEmpty) lit = bounds;
        }

        _card.Measure(new Size(CardWidth, double.PositiveInfinity));
        var card = _card.DesiredSize;
        var spot = CardSpot(area, lit, card);
        // Nothing lit: the hole closes to a point where the card is, so the next stop's light grows out of it.
        var hole = lit ?? new Rect(area.Width / 2, area.Height / 2, 0, 0);

        var time = new Duration(TimeSpan.FromMilliseconds(340));
        if (animate) _hole.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(hole, time) { EasingFunction = Motion.EaseInOut });
        else
        {
            _hole.BeginAnimation(RectangleGeometry.RectProperty, null);
            _hole.Rect = hole;
        }
        Move(_ring, Canvas.LeftProperty, hole.X, animate, time);
        Move(_ring, Canvas.TopProperty, hole.Y, animate, time);
        Move(_ring, WidthProperty, hole.Width, animate, time);
        Move(_ring, HeightProperty, hole.Height, animate, time);
        Motion.FadeTo(_ring, lit == null ? 0 : 1, animate ? 300 : 0);
        Move(_card, Canvas.LeftProperty, spot.X, animate, time);
        Move(_card, Canvas.TopProperty, spot.Y, animate, time);
        _placed = true;
    }

    /// <summary>Where the card goes: beside the lit part (whichever side has room), or the middle when nothing is lit.</summary>
    static Point CardSpot(Rect area, Rect? lit, Size card)
    {
        var middle = new Point(Math.Max(Edge, (area.Width - card.Width) / 2), Math.Max(Edge, (area.Height - card.Height) / 2));
        if (lit is not { } t) return middle;

        double ClampX(double x) => Math.Clamp(x, Edge, Math.Max(Edge, area.Width - card.Width - Edge));
        double ClampY(double y) => Math.Clamp(y, Edge, Math.Max(Edge, area.Height - card.Height - Edge));
        Point? Right() => t.Right + Gap + card.Width <= area.Width - Edge ? new Point(t.Right + Gap, ClampY(t.Top)) : null;
        Point? Left() => t.Left - Gap - card.Width >= Edge ? new Point(t.Left - Gap - card.Width, ClampY(t.Top)) : null;
        Point? Below() => t.Bottom + Gap + card.Height <= area.Height - Edge ? new Point(ClampX(t.Left), t.Bottom + Gap) : null;
        Point? Above() => t.Top - Gap - card.Height >= Edge ? new Point(ClampX(t.Right - card.Width), t.Top - Gap - card.Height) : null;

        // A wide strip reads best with the card under or over it; anything else, with the card at its side.
        var wide = t.Width > t.Height * 2;
        return (wide ? Below() ?? Above() ?? Right() ?? Left() : Right() ?? Left() ?? Below() ?? Above()) ?? middle;
    }

    static void Move(FrameworkElement element, DependencyProperty property, double to, bool animate, Duration time)
    {
        if (animate && element.GetValue(property) is double from && !double.IsNaN(from))
        {
            element.BeginAnimation(property, new DoubleAnimation(to, time) { EasingFunction = Motion.EaseInOut });
            return;
        }
        element.BeginAnimation(property, null);
        element.SetValue(property, to);
    }

    public void Close()
    {
        if (_closing) return;
        _closing = true;
        IsHitTestVisible = false;
        Motion.FadeTo(this, 0, 180, () =>
        {
            (Parent as Panel)?.Children.Remove(this);
            _closed();
        });
    }
}
