using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AeThemeStudio.Core;
using AeThemeStudio.Overlay;
using Microsoft.Win32;

namespace AeThemeStudio;

/// <summary>
/// The wallpaper overlay's settings: a picture this app draws over the After Effects window. It's an app feature,
/// not part of a theme, so it lives in its own window rather than among the theme's tabs. Every change is handed to
/// <see cref="_changed"/>, which saves it and updates the overlay and the tray.
/// </summary>
public partial class WallpaperWindow : Window
{
    readonly WallpaperSettings _wallpaper;
    readonly Action _changed;
    bool _syncing;

    public WallpaperWindow(WallpaperSettings wallpaper, Action changed)
    {
        WindowLook.Apply(this);
        InitializeComponent();
        _wallpaper = wallpaper;
        _changed = changed;
        Sync();
    }

    /// <summary>Shows the settings as they are (also after the tray menu switched the overlay).</summary>
    public void Sync()
    {
        _syncing = true;
        try
        {
            WallpaperToggle.IsChecked = _wallpaper.Enabled;
            WallpaperPath.Text = _wallpaper.ImagePath ?? "No image chosen";
            WallpaperOpacity.Value = Math.Clamp(_wallpaper.Opacity, WallpaperOpacity.Minimum, WallpaperOpacity.Maximum);
            (_wallpaper.Fit switch { "Contain" => FitContain, "Stretch" => FitStretch, _ => FitCover }).IsChecked = true;
        }
        finally { _syncing = false; }
        RefreshPreview();
    }

    void RefreshPreview()
    {
        WallpaperOpacityText.Text = $"{_wallpaper.Opacity * 100:0}%";
        WallpaperPreview.Opacity = _wallpaper.Opacity;
        WallpaperPreview.Stretch = WallpaperOverlay.StretchFor(_wallpaper.Fit);
        WallpaperPreview.Source = WallpaperOverlay.LoadImage(_wallpaper.ImagePath);
    }

    void Changed()
    {
        RefreshPreview();
        _changed();
    }

    void WallpaperToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing || _wallpaper == null) return;
        var on = WallpaperToggle.IsChecked == true;
        if (on && (_wallpaper.ImagePath == null || !File.Exists(_wallpaper.ImagePath)) && !ChooseWallpaper())
        {
            _syncing = true;
            WallpaperToggle.IsChecked = false;
            _syncing = false;
            return;
        }
        _wallpaper.Enabled = on;
        Changed();
    }

    void ChooseWallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (ChooseWallpaper()) Changed();
    }

    bool ChooseWallpaper()
    {
        var dialog = new OpenFileDialog { Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp", Title = "Choose wallpaper" };
        if (dialog.ShowDialog(this) != true) return false;
        if (WallpaperOverlay.LoadImage(dialog.FileName) == null)
        {
            Dialogs.Tell(this, "Couldn't open that image", "That file couldn't be opened as an image. Try a PNG or JPEG.");
            return false;
        }
        _wallpaper.ImagePath = dialog.FileName;
        WallpaperPath.Text = dialog.FileName;
        return true;
    }

    void ClearWallpaper_Click(object sender, RoutedEventArgs e)
    {
        _wallpaper.ImagePath = null;
        _wallpaper.Enabled = false;
        WallpaperPath.Text = "No image chosen";
        _syncing = true;
        WallpaperToggle.IsChecked = false;
        _syncing = false;
        Changed();
    }

    void WallpaperOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || !IsInitialized || _wallpaper == null) return; // also raised while the window is being built
        _wallpaper.Opacity = Math.Round(e.NewValue, 2);
        Changed();
    }

    void Fit_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing || _wallpaper == null) return;
        _wallpaper.Fit = (string)((RadioButton)sender).Content;
        Changed();
    }
}
