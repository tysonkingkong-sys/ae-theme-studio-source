using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AeThemeStudio.Core;

namespace AeThemeStudio.Controls;

/// <summary>
/// Lightweight HSV picker that pops up next to a swatch. Changes are pushed live through the callback;
/// clicking away or Enter keeps them, Escape reverts.
/// </summary>
public partial class ColorPickerWindow : Window
{
    readonly string _original;
    readonly Action<string> _onChange;
    double _h, _s, _v;
    bool _closing;
    bool _updatingHex;

    ColorPickerWindow(string hex, Action<string> onChange)
    {
        AppAccent.Attach(this);
        InitializeComponent();
        _original = ColorUtil.Normalize(hex) ?? "#808080";
        _onChange = onChange;

        var (r, g, b) = ColorUtil.ParseHex(_original);
        ColorUtil.RgbToHsv(r, g, b, out _h, out _s, out _v);
        OldSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));

        Loaded += (_, _) =>
        {
            Refresh(updateHex: false, notify: false);
            HexInput.Text = _original;
            HexInput.Focus();
            HexInput.SelectAll();
        };
        Deactivated += (_, _) => CloseOnce(activateOwner: false);
        PreviewKeyDown += OnKey;
    }

    public static void Open(Window owner, FrameworkElement anchor, string hex, Action<string> onChange)
    {
        var picker = new ColorPickerWindow(hex, onChange) { Owner = owner };

        // Position under the swatch (the window has a 10px shadow margin), clamped to the work area.
        var source = PresentationSource.FromVisual(anchor);
        if (source == null) { picker.WindowStartupLocation = WindowStartupLocation.CenterOwner; picker.Show(); return; }
        var screen = anchor.PointToScreen(new Point(0, anchor.ActualHeight));
        var dip = source?.CompositionTarget?.TransformFromDevice.Transform(screen) ?? screen;
        picker.WindowStartupLocation = WindowStartupLocation.Manual;
        picker.Left = dip.X - 10;
        picker.Top = dip.Y - 4;
        picker.Loaded += (_, _) =>
        {
            // The work area of the monitor the swatch is on. SystemParameters.WorkArea is only the primary
            // monitor, which threw the picker onto the other screen when the app was on a second monitor.
            var area = MonitorWorkArea(screen, source) ?? SystemParameters.WorkArea;
            if (picker.Left + picker.ActualWidth > area.Right) picker.Left = area.Right - picker.ActualWidth;
            if (picker.Top + picker.ActualHeight > area.Bottom) picker.Top = dip.Y - anchor.ActualHeight - picker.ActualHeight + 8;
            if (picker.Left < area.Left) picker.Left = area.Left;
            if (picker.Top < area.Top) picker.Top = area.Top;
        };
        picker.Show();
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct NativePoint { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>Work area (in DIPs) of the monitor holding a device-pixel screen point.</summary>
    static Rect? MonitorWorkArea(Point devicePoint, PresentationSource? source)
    {
        var monitor = MonitorFromPoint(new NativePoint { X = (int)devicePoint.X, Y = (int)devicePoint.Y }, 2 /* nearest */);
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        var toDip = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = toDip.Transform(new Point(info.Work.Left, info.Work.Top));
        var bottomRight = toDip.Transform(new Point(info.Work.Right, info.Work.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    string CurrentHex
    {
        get
        {
            var (r, g, b) = ColorUtil.HsvToRgb(_h, _s, _v);
            return ColorUtil.ToHex(r, g, b);
        }
    }

    void Refresh(bool updateHex, bool notify = true)
    {
        var (hr, hg, hb) = ColorUtil.HsvToRgb(_h, 1, 1);
        HueFill.Fill = new SolidColorBrush(Color.FromRgb(hr, hg, hb));

        var (r, g, b) = ColorUtil.HsvToRgb(_h, _s, _v);
        NewSwatch.Background = new SolidColorBrush(Color.FromRgb(r, g, b));

        var w = SvArea.ActualWidth;
        var h = SvArea.ActualHeight;
        Canvas.SetLeft(SvMarker, _s * w - SvMarker.Width / 2);
        Canvas.SetTop(SvMarker, (1 - _v) * h - SvMarker.Height / 2);
        Canvas.SetLeft(HueMarker, _h / 360 * (HueArea.ActualWidth - HueMarker.Width));

        if (updateHex)
        {
            _updatingHex = true;
            HexInput.Text = CurrentHex;
            _updatingHex = false;
        }
        if (notify) _onChange(CurrentHex);
    }

    void SvArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SvArea.CaptureMouse();
        PickSv(e.GetPosition(SvArea));
    }

    void SvArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (SvArea.IsMouseCaptured) PickSv(e.GetPosition(SvArea));
    }

    void PickSv(Point p)
    {
        if (SvArea.ActualWidth <= 0 || SvArea.ActualHeight <= 0) return;
        _s = Math.Clamp(p.X / SvArea.ActualWidth, 0, 1);
        _v = 1 - Math.Clamp(p.Y / SvArea.ActualHeight, 0, 1);
        Refresh(updateHex: true);
    }

    void HueArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        HueArea.CaptureMouse();
        PickHue(e.GetPosition(HueArea));
    }

    void HueArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (HueArea.IsMouseCaptured) PickHue(e.GetPosition(HueArea));
    }

    void PickHue(Point p)
    {
        if (HueArea.ActualWidth <= 0) return;
        _h = Math.Clamp(p.X / HueArea.ActualWidth, 0, 0.9999) * 360;
        Refresh(updateHex: true);
    }

    void Area_MouseUp(object sender, MouseButtonEventArgs e) => ((UIElement)sender).ReleaseMouseCapture();

    void HexInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingHex || !IsLoaded) return;
        var text = HexInput.Text.Trim().TrimStart('#');
        if (text.Length != 6 || !ColorUtil.TryParseHex(text, out var r, out var g, out var b)) return;
        ColorUtil.RgbToHsv(r, g, b, out _h, out _s, out _v);
        Refresh(updateHex: false);
    }

    void OldSwatch_Click(object sender, MouseButtonEventArgs e)
    {
        var (r, g, b) = ColorUtil.ParseHex(_original);
        ColorUtil.RgbToHsv(r, g, b, out _h, out _s, out _v);
        Refresh(updateHex: true);
    }

    void Done_Click(object sender, RoutedEventArgs e) => CloseOnce();

    void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _onChange(_original);
        CloseOnce();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _onChange(_original);
            CloseOnce();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            CloseOnce();
            e.Handled = true;
        }
    }

    void CloseOnce(bool activateOwner = true)
    {
        if (_closing) return;
        _closing = true;
        var owner = Owner;
        Close();
        if (activateOwner) owner?.Activate();
    }
}
