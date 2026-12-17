using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace AeThemeStudio;

/// <summary>
/// What every window of the app shares: the live accent brushes, and a title bar in the app's own dark color
/// (Windows draws a light one otherwise).
/// </summary>
public static class WindowLook
{
    /// <summary>Call in the window's constructor. <paramref name="captionKey"/>: the brush the title bar takes its color from.</summary>
    public static void Apply(Window window, string captionKey = "Bg")
    {
        AppAccent.Attach(window);
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            var dark = 1;
            DwmSetWindowAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            // Windows 11: the title bar in the window's own color, so the window reads as one surface. Older
            // Windows ignores these and keeps its dark title bar.
            if (window.TryFindResource(captionKey) is SolidColorBrush caption)
            {
                var color = ColorRef(caption.Color);
                DwmSetWindowAttribute(handle, DWMWA_CAPTION_COLOR, ref color, sizeof(int));
            }
            if (window.TryFindResource("Line") is SolidColorBrush line)
            {
                var color = ColorRef(line.Color);
                DwmSetWindowAttribute(handle, DWMWA_BORDER_COLOR, ref color, sizeof(int));
            }
        };
    }

    static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_BORDER_COLOR = 34;
    const int DWMWA_CAPTION_COLOR = 35;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>
/// Rounds an element's corners by clipping it (a Border's CornerRadius rounds its own background, not the pictures
/// inside it): <c>local:RoundClip.Radius="8"</c>.
/// </summary>
public static class RoundClip
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(double), typeof(RoundClip), new PropertyMetadata(0.0, OnRadiusChanged));

    public static double GetRadius(DependencyObject element) => (double)element.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject element, double value) => element.SetValue(RadiusProperty, value);

    static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.SizeChanged -= Reclip;
        if ((double)e.NewValue > 0) element.SizeChanged += Reclip;
        Clip(element);
    }

    static void Reclip(object sender, SizeChangedEventArgs e) => Clip((FrameworkElement)sender);

    static void Clip(FrameworkElement element)
    {
        var radius = GetRadius(element);
        if (radius <= 0 || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            element.Clip = null;
            return;
        }
        var shape = new RectangleGeometry(new Rect(0, 0, element.ActualWidth, element.ActualHeight), radius, radius);
        shape.Freeze();
        element.Clip = shape;
    }
}
