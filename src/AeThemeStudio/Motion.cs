using System;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AeThemeStudio;

/// <summary>
/// The app's motion: three durations, one easing curve, and the few moves the windows share. Everything is off
/// (durations of zero, moves that jump to their end) when Windows has animations switched off, and for the
/// off-screen --snapshot renders.
/// </summary>
public static class Motion
{
    public static readonly bool Enabled = SystemParameters.ClientAreaAnimation
        && !Environment.GetCommandLineArgs().Contains("--snapshot");

    // Windows' own control timings (83, 167 and 250 ms): short enough that nothing waits on an animation.
    /// <summary>Hover and press feedback.</summary>
    public static readonly Duration Fast = Ms(83);
    /// <summary>A control changing state: a switch, a tab, a selection.</summary>
    public static readonly Duration Base = Ms(167);
    /// <summary>Content arriving: a tab's page, a dialog, the window itself.</summary>
    public static readonly Duration Slow = Ms(250);

    /// <summary>Starts fast and slows to a stop: for anything arriving.</summary>
    public static readonly IEasingFunction EaseOut = Frozen(new QuarticEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction EaseInOut = Frozen(new CubicEase { EasingMode = EasingMode.EaseInOut });

    static Duration Ms(double ms) => new(TimeSpan.FromMilliseconds(Enabled ? ms : 0));

    static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    /// <summary>Fades an element in: content arriving after an action.</summary>
    public static void Enter(UIElement element, double delayMs = 0, double ms = 250)
    {
        if (!Enabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            return;
        }
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(ms)))
            { BeginTime = TimeSpan.FromMilliseconds(delayMs), EasingFunction = EaseOut });
    }

    /// <summary>Opacity to a value, over the base duration.</summary>
    public static void FadeTo(UIElement element, double to, double ms = 190, Action? then = null)
    {
        if (!Enabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = to;
            then?.Invoke();
            return;
        }
        var fade = new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(ms))) { EasingFunction = EaseOut };
        if (then != null) fade.Completed += (_, _) => then();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>Shows an element at full strength, then lets it fade away: an outline that confirms something happened.</summary>
    public static void Flash(UIElement element, double peak = 1, double ms = 1100)
    {
        if (!Enabled) return;
        var flash = new DoubleAnimationUsingKeyFrames { Duration = new Duration(TimeSpan.FromMilliseconds(ms)) };
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(peak, KeyTime.FromPercent(0.14), EaseOut));
        flash.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), EaseInOut));
        element.BeginAnimation(UIElement.OpacityProperty, flash);
    }

    /// <summary>
    /// Dims a window while a dialog it owns is open, so the question reads as being in front. Dispose (the dialog
    /// closed) to lift it.
    /// </summary>
    public static IDisposable Dim(Window? owner)
    {
        if (owner is not { IsVisible: true, Content: UIElement content } || AdornerLayer.GetAdornerLayer(content) is not { } layer)
            return new Lift(null, null);
        var shade = new Shade(content);
        layer.Add(shade);
        FadeTo(shade, 1, 160);
        return new Lift(layer, shade);
    }

    sealed class Shade : Adorner
    {
        static readonly Brush Fill = Frozen(new SolidColorBrush(Color.FromArgb(0x8C, 0x08, 0x08, 0x0C)));

        public Shade(UIElement adorned) : base(adorned)
        {
            IsHitTestVisible = false;
            Opacity = 0;
        }

        protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Fill, null, new Rect(AdornedElement.RenderSize));
    }

    sealed class Lift : IDisposable
    {
        readonly AdornerLayer? _layer;
        readonly Shade? _shade;

        public Lift(AdornerLayer? layer, Shade? shade)
        {
            _layer = layer;
            _shade = shade;
        }

        public void Dispose()
        {
            if (_layer == null || _shade == null) return;
            FadeTo(_shade, 0, 140, () => _layer.Remove(_shade));
        }
    }
}
