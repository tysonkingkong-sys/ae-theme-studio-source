using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AeThemeStudio.Core;

/// <summary>Turns any image into a splash PNG at an exact size, keeping the original's shape (rounded corners).</summary>
public static class SplashRenderer
{
    public static BitmapSource Decode(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    /// <param name="image">The user's picture; it is scaled to cover the splash and centered.</param>
    /// <param name="original">AE's original splash at this size; its alpha channel becomes the mask.</param>
    /// <param name="darkenLeft">Shade the left side, where AE writes its version and loading text in white.</param>
    /// <param name="icon">After Effects' own icon: drawn in the bottom right corner whatever the picture is, so the
    /// splash always says which app is starting. Null leaves it out.</param>
    public static BitmapSource Render(BitmapSource image, BitmapSource original, bool darkenLeft, BitmapSource? icon = null)
    {
        int w = original.PixelWidth, h = original.PixelHeight;
        var bounds = new Rect(0, 0, w, h);

        double iw = image.PixelWidth, ih = image.PixelHeight;
        var scale = Math.Max(w / iw, h / ih);
        var dest = new Rect((w - iw * scale) / 2, (h - ih * scale) / 2, iw * scale, ih * scale);

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.PushOpacityMask(new ImageBrush(original) { Stretch = Stretch.Fill, ViewportUnits = BrushMappingMode.Absolute, Viewport = bounds });
            dc.PushClip(new RectangleGeometry(bounds));
            dc.DrawRectangle(Brushes.Black, null, bounds);
            dc.DrawImage(image, dest);
            if (darkenLeft)
            {
                var shade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
                shade.GradientStops.Add(new GradientStop(Color.FromArgb(0xD0, 0, 0, 0), 0));
                shade.GradientStops.Add(new GradientStop(Color.FromArgb(0xA0, 0, 0, 0), 0.32));
                shade.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0.62));
                dc.DrawRectangle(shade, null, bounds);
            }
            if (icon != null)
            {
                // Clear of After Effects' own text (left side) and of where a picture's title usually sits (top left).
                var size = Math.Round(w * 0.085);
                var margin = Math.Round(w * 0.04);
                dc.DrawImage(icon, new Rect(w - margin - size, h - margin - size, size, size));
            }
            dc.Pop();
            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    public static byte[] EncodePng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
