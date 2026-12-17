using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AeThemeStudio.Core;

namespace AeThemeStudio.Overlay;

/// <summary>
/// A click-through, non-activating window that sits on top of the After Effects main window and shows
/// an image at low opacity. It is *owned* by AE's window, so it stays directly above AE in z-order
/// (not above other apps) and hides automatically when AE is minimized.
/// </summary>
public sealed class WallpaperOverlay : IDisposable
{
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly Image _image = new() { IsHitTestVisible = false };

    Window? _window;
    IntPtr _windowHandle;
    IntPtr _owner;
    IntPtr _ae;
    DateTime _lastLookup = DateTime.MinValue;
    Native.RECT _lastRect;
    bool _shown;

    public WallpaperOverlay() => _timer.Tick += (_, _) => Tick();

    public void Update(WallpaperSettings settings)
    {
        var source = settings.Enabled ? LoadImage(settings.ImagePath) : null;
        if (source == null)
        {
            _timer.Stop();
            DestroyWindow();
            return;
        }
        _image.Source = source;
        _image.Opacity = Math.Clamp(settings.Opacity, 0, 1);
        _image.Stretch = StretchFor(settings.Fit);
        _lastLookup = DateTime.MinValue;
        _timer.Start();
        Tick();
    }

    public static Stretch StretchFor(string fit) => fit switch
    {
        "Contain" => Stretch.Uniform,
        "Stretch" => Stretch.Fill,
        _ => Stretch.UniformToFill,
    };

    /// <summary>Loads without locking the file. Returns null if missing or unreadable.</summary>
    public static BitmapSource? LoadImage(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        // Read the size from the header first: an unreadable file is skipped, and a giant image is decoded
        // straight to at most 4096 wide instead of at full size.
        if (Core.ThemeArt.ImageSize(path) is not { } size) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (size.w > 4096) image.DecodePixelWidth = 4096;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or ArgumentException or COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    void Tick()
    {
        if (DateTime.UtcNow - _lastLookup > TimeSpan.FromSeconds(1))
        {
            _ae = FindAeMainWindow();
            _lastLookup = DateTime.UtcNow;
        }

        if (_ae == IntPtr.Zero || !Native.IsWindow(_ae) || !Native.IsWindowVisible(_ae) || Native.IsIconic(_ae))
        {
            Hide();
            return;
        }

        if (_window == null || _owner != _ae) CreateWindow(_ae);

        if (!Native.GetBounds(_ae, out var rect)) return;
        if (_shown && rect.Equals(_lastRect)) return;

        Native.SetWindowPos(_windowHandle, IntPtr.Zero, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            Native.SWP_NOACTIVATE | Native.SWP_NOZORDER | Native.SWP_SHOWWINDOW);
        _lastRect = rect;
        _shown = true;
    }

    void CreateWindow(IntPtr owner)
    {
        DestroyWindow();
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            Focusable = false,
            Left = -32000,
            Top = -32000,
            Width = 1,
            Height = 1,
            Title = "AE Theme Studio wallpaper",
            Content = new Grid { ClipToBounds = true, IsHitTestVisible = false, Children = { _image } },
        };
        var helper = new WindowInteropHelper(window) { Owner = owner };
        window.SourceInitialized += (_, _) =>
        {
            var style = Native.GetWindowLongPtr(helper.Handle, Native.GWL_EXSTYLE).ToInt64();
            style |= Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            Native.SetWindowLongPtr(helper.Handle, Native.GWL_EXSTYLE, new IntPtr(style));
        };
        window.Show();
        _window = window;
        _windowHandle = helper.Handle;
        _owner = owner;
        _shown = false;
    }

    void Hide()
    {
        if (_window == null || !_shown) return;
        Native.ShowWindow(_windowHandle, Native.SW_HIDE);
        _shown = false;
    }

    void DestroyWindow()
    {
        if (_window == null) return;
        if (_image.Parent is Grid host) host.Children.Remove(_image);
        _window.Content = null;
        _window.Close();
        _window = null;
        _windowHandle = IntPtr.Zero;
        _owner = IntPtr.Zero;
        _shown = false;
    }

    static IntPtr FindAeMainWindow()
    {
        var found = IntPtr.Zero;
        foreach (var p in Process.GetProcessesByName("AfterFX"))
        {
            try
            {
                if (found == IntPtr.Zero && p.MainWindowHandle != IntPtr.Zero) found = p.MainWindowHandle;
            }
            catch (InvalidOperationException) { }
            finally
            {
                p.Dispose();
            }
        }
        return found;
    }

    public void Dispose()
    {
        _timer.Stop();
        DestroyWindow();
    }

    static class Native
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        public const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        public const int SW_HIDE = 0;
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out RECT value, int size);

        /// <summary>Visible bounds (without the invisible resize border/shadow), falling back to the window rect.</summary>
        public static bool GetBounds(IntPtr hWnd, out RECT rect) =>
            DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0 || GetWindowRect(hWnd, out rect);
    }
}
