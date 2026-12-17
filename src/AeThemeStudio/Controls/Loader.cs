using System;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AeThemeStudio.Controls;

/// <summary>What a <see cref="Loader"/> is waiting for: each kind of wait has its own shape.</summary>
public enum LoaderKind
{
    /// <summary>Working on it (drawing the preview, applying): an arc going round a ring.</summary>
    Ring,
    /// <summary>Talking to After Effects and waiting for its answer: three dots in a wave.</summary>
    Dots,
    /// <summary>Something will show up here (a picture still loading): a dot with a ring spreading from it.</summary>
    Pulse,
    /// <summary>Connected and sending (Live in AE): signal arcs filling up.</summary>
    Signal,
    /// <summary>Waiting for something else to happen first (After Effects to close): a ticking clock.</summary>
    Clock,
}

/// <summary>
/// A small animated mark that says the app is waiting, and for what. It's drawn in one color (the text color
/// around it, like an icon), at whatever size it's given. It only runs while it's on screen; with animations
/// switched off in Windows it holds one still frame.
/// </summary>
public sealed class Loader : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(LoaderKind), typeof(Loader), new FrameworkPropertyMetadata(LoaderKind.Ring, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((Loader)d).Restart()));

    /// <summary>Inherited like text color, so a loader in a button or beside a label matches it.</summary>
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Loader), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Where the loop is, 0 to 1. Animated; not meant to be set.</summary>
    static readonly DependencyProperty PhaseProperty = DependencyProperty.Register(
        "Phase", typeof(double), typeof(Loader), new FrameworkPropertyMetadata(0.3, FrameworkPropertyMetadataOptions.AffectsRender));

    public LoaderKind Kind
    {
        get => (LoaderKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Loader()
    {
        Width = 16;
        Height = 16;
        IsHitTestVisible = false;
        IsVisibleChanged += (_, _) => Restart();
    }

    /// <summary>One loop of each kind, in seconds: quick for work in hand, slow for a long wait.</summary>
    double LoopSeconds => Kind switch
    {
        LoaderKind.Ring => 1.3,
        LoaderKind.Dots => 1.15,
        LoaderKind.Pulse => 1.7,
        LoaderKind.Signal => 1.9,
        _ => 4.0,
    };

    void Restart()
    {
        if (!IsVisible || !Motion.Enabled)
        {
            BeginAnimation(PhaseProperty, null);
            return;
        }
        BeginAnimation(PhaseProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromSeconds(LoopSeconds))) { RepeatBehavior = RepeatBehavior.Forever });
    }

    protected override void OnRender(DrawingContext dc) =>
        Draw(dc, Kind, Foreground, new Rect(0, 0, ActualWidth, ActualHeight), (double)GetValue(PhaseProperty));

    /// <summary>Draws one moment of a loader's loop (<paramref name="phase"/> 0 to 1) into a box.</summary>
    internal static void Draw(DrawingContext dc, LoaderKind kind, Brush brush, Rect box, double phase)
    {
        var size = Math.Min(box.Width, box.Height);
        if (size < 2) return;
        var center = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
        switch (kind)
        {
            case LoaderKind.Ring: DrawRing(dc, brush, center, size, phase); break;
            case LoaderKind.Dots: DrawDots(dc, brush, center, size, phase); break;
            case LoaderKind.Pulse: DrawPulse(dc, brush, center, size, phase); break;
            case LoaderKind.Signal: DrawSignal(dc, brush, center, size, phase); break;
            default: DrawClock(dc, brush, center, size, phase); break;
        }
    }

    static Pen Stroke(Brush brush, double thickness) =>
        new(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

    static Point OnCircle(Point center, double radius, double degrees)
    {
        var a = (degrees - 90) * Math.PI / 180; // 0 = straight up, clockwise
        return new Point(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a));
    }

    static void Arc(DrawingContext dc, Pen pen, Point center, double radius, double from, double sweep)
    {
        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            g.BeginFigure(OnCircle(center, radius, from), false, false);
            g.ArcTo(OnCircle(center, radius, from + sweep), new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, pen, shape);
    }

    // A faint ring, and an arc that goes round it twice a loop while it stretches and gathers.
    static void DrawRing(DrawingContext dc, Brush brush, Point center, double size, double phase)
    {
        var thickness = Math.Max(1.5, size * 0.11);
        var radius = size / 2 - thickness / 2;
        dc.PushOpacity(0.2);
        dc.DrawEllipse(null, new Pen(brush, thickness), center, radius, radius);
        dc.Pop();
        var stretch = Math.Sin(Math.PI * phase);
        Arc(dc, Stroke(brush, thickness), center, radius, 720 * phase + 110 * stretch * stretch, 50 + 190 * stretch * stretch);
    }

    // Three dots; a wave passes through them, lifting and lighting each in turn.
    static void DrawDots(DrawingContext dc, Brush brush, Point center, double size, double phase)
    {
        var radius = size * 0.095;
        for (var i = 0; i < 3; i++)
        {
            var lift = Math.Max(0, Math.Sin(2 * Math.PI * (phase - i * 0.15)));
            dc.PushOpacity(0.32 + 0.68 * lift);
            dc.DrawEllipse(brush, null, new Point(center.X + (i - 1) * size * 0.31, center.Y - lift * size * 0.14), radius, radius);
            dc.Pop();
        }
    }

    // A dot, and a ring that spreads out from it and fades.
    static void DrawPulse(DrawingContext dc, Brush brush, Point center, double size, double phase)
    {
        var spread = 1 - Math.Pow(1 - phase, 3);
        var radius = size * (0.15 + 0.31 * spread);
        dc.PushOpacity(0.75 * (1 - phase));
        dc.DrawEllipse(null, new Pen(brush, Math.Max(1, size * 0.07)), center, radius, radius);
        dc.Pop();
        dc.DrawEllipse(brush, null, center, size * 0.13, size * 0.13);
    }

    // A dot with three arcs over it that light up from the inside out, then start again.
    static void DrawSignal(DrawingContext dc, Brush brush, Point center, double size, double phase)
    {
        var thickness = Math.Max(1.3, size * 0.1);
        var origin = new Point(center.X, center.Y + size * 0.34);
        dc.DrawEllipse(brush, null, origin, thickness * 0.75, thickness * 0.75);
        for (var i = 0; i < 3; i++)
        {
            var lit = Math.Clamp(phase * 4.2 - i - 0.2, 0, 1);
            dc.PushOpacity(0.22 + 0.78 * lit);
            Arc(dc, Stroke(brush, thickness), origin, size * (0.26 + 0.23 * i), -44, 88);
            dc.Pop();
        }
    }

    // A clock face whose hand ticks round, eight steps to the loop.
    static void DrawClock(DrawingContext dc, Brush brush, Point center, double size, double phase)
    {
        var thickness = Math.Max(1.3, size * 0.1);
        var radius = size / 2 - thickness / 2;
        dc.DrawEllipse(null, new Pen(brush, thickness), center, radius, radius);
        var step = phase * 8;
        var within = step - Math.Floor(step);
        // Each tick takes the first third of its step, then the hand rests.
        var eased = within < 0.35 ? 1 - Math.Pow(1 - within / 0.35, 3) : 1;
        var pen = Stroke(brush, thickness);
        dc.DrawLine(pen, center, OnCircle(center, radius * 0.62, (Math.Floor(step) + eased) * 45));
        dc.DrawLine(pen, center, OnCircle(center, radius * 0.4, 300));
    }
}
