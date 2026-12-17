using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace AeThemeStudio.Overlay;

/// <summary>System tray icon that keeps the app alive while the wallpaper overlay (or a queued apply) is active.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly Forms.NotifyIcon _icon;
    readonly Forms.ToolStripMenuItem _wallpaperItem;
    readonly Icon _image;

    public TrayIcon(Action open, Action<bool> toggleWallpaper, Action exit)
    {
        _image = DrawIcon();
        _wallpaperItem = new Forms.ToolStripMenuItem("Wallpaper overlay") { CheckOnClick = true };
        _wallpaperItem.Click += (_, _) => toggleWallpaper(_wallpaperItem.Checked);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open AE Theme Studio", null, (_, _) => open());
        menu.Items.Add(_wallpaperItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _icon = new Forms.NotifyIcon { Icon = _image, Text = "AE Theme Studio", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) open();
        };
    }

    public void SetWallpaperChecked(bool on) => _wallpaperItem.Checked = on;

    public void Notify(string title, string text) => _icon.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        DestroyIcon(_image.Handle);
        _image.Dispose();
    }

    static Icon DrawIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var path = new GraphicsPath();
            const int r = 8;
            path.AddArc(0, 0, r * 2, r * 2, 180, 90);
            path.AddArc(31 - r * 2, 0, r * 2, r * 2, 270, 90);
            path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(0, 31 - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(0x99, 0x99, 0xFF));
            g.FillPath(fill, path);
            using var font = new Font("Segoe UI", 12, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var text = new SolidBrush(Color.FromArgb(0x0D, 0x0D, 0x1A));
            var size = g.MeasureString("Ae", font);
            g.DrawString("Ae", font, text, (32 - size.Width) / 2, (32 - size.Height) / 2);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);
}
