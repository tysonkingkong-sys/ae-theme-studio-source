using System;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public sealed class ThemePackTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "aets-pack-" + Guid.NewGuid().ToString("N"));

    public ThemePackTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A w x h PNG: a solid color, or (transparent) a colored block in the middle of a transparent canvas.</summary>
    void Png(string name, int w, int h, Color color, bool transparent)
    {
        var pixels = new uint[w * h];
        uint c = (uint)(0xFF << 24 | color.R << 16 | color.G << 8 | color.B);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var inside = !transparent || (x > w / 4 && x < w * 3 / 4 && y > h / 8 && y < h * 7 / 8);
                pixels[y * w + x] = inside ? c : 0;
            }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(Path.Combine(_dir, name));
        encoder.Save(file);
    }

    [Fact]
    public void FolderBecomesAFullPack()
    {
        Png("scene.png", 1600, 900, Color.FromRgb(40, 90, 200), transparent: false);      // wallpaper + splash
        Png("hero.png", 500, 900, Color.FromRgb(230, 60, 120), transparent: true);        // cut-out
        Png("chibi.png", 300, 260, Color.FromRgb(250, 220, 80), transparent: true);      // sticker

        var theme = ThemePacks.FromFolder(_dir, "Test Pack");
        var layers = theme.Backgrounds!.Layers!;

        Assert.Equal("Test Pack", theme.Name);
        Assert.EndsWith("scene.png", layers[0].Path);
        Assert.Equal(ImageLayer.Window, layers[0].Target);
        Assert.True(layers[0].Blur > 0);
        Assert.Contains(layers, l => l.Path.EndsWith("hero.png") && l.Target == ImageLayer.Viewer);
        Assert.Contains(layers, l => l.Path.EndsWith("chibi.png") && l.Target == ImageLayer.Viewer && l.Scale < 0.3); // corner badge
        Assert.EndsWith("scene.png", theme.Splash!.Image);
        Assert.Equal(-1, theme.Viewer!.Background); // keeps the themed viewer background

        // Colors come mostly from the character (the pink cut-out counts more than the blue wallpaper).
        var (r, g, b) = ColorUtil.ParseHex(theme.Interface!.Palette!.Panel);
        ColorUtil.RgbToHsv(r, g, b, out var hue, out _, out _);
        Assert.InRange(hue, 320, 350);
        Assert.Equal(16, theme.Labels!.Count);
        Assert.Equal(ExpressionSlot.All.Count, theme.Expression!.Count);
    }

    [Fact]
    public void FileNamesOverrideTheGuesses()
    {
        Png("a-photo.png", 1600, 900, Color.FromRgb(40, 90, 200), transparent: false);
        Png("splash-key-art.png", 1920, 1080, Color.FromRgb(200, 60, 60), transparent: false);
        Png("left-char.png", 600, 1000, Color.FromRgb(230, 60, 120), transparent: true);

        var theme = ThemePacks.FromFolder(_dir);
        Assert.EndsWith("splash-key-art.png", theme.Splash!.Image);
        var left = theme.Backgrounds!.Layers!.Single(l => l.Path.EndsWith("left-char.png"));
        Assert.True(left.X < 0.5);
    }

    [Fact]
    public void SingleImageBecomesAFullTheme()
    {
        Png("sunset_beach.png", 1920, 1080, Color.FromRgb(230, 120, 60), transparent: false);
        var file = Path.Combine(_dir, "sunset_beach.png");

        var theme = ThemePacks.FromFiles(new[] { file });
        Assert.Equal("sunset beach", theme.Name);
        var layers = theme.Backgrounds!.Layers!;
        Assert.Single(layers);
        Assert.Equal(file, layers[0].Path);
        Assert.Equal(file, theme.Splash!.Image);
        Assert.NotNull(theme.Interface?.Palette);
        Assert.Equal(16, theme.Labels!.Count);
    }
    /// <summary>What the Colors tab's "From a picture…" does with a picture: its hue, made readable.</summary>
    [Theory]
    [InlineData(0xE0, 0x30, 0x40)]   // red
    [InlineData(0x20, 0xC0, 0x60)]   // green
    [InlineData(0xFF, 0xE0, 0x20)]   // yellow: the hardest to read on
    [InlineData(0x80, 0x80, 0x80)]   // no color at all
    public void ColorsFromAPictureAreReadable(byte r, byte g, byte b)
    {
        Png("one.png", 64, 64, Color.FromRgb(r, g, b), transparent: false);
        var theme = new Theme { Name = "From a picture", Interface = ThemePacks.PaletteFrom(Path.Combine(_dir, "one.png")) };
        ColorTheory.Repair(theme);
        Assert.DoesNotContain(ColorTheory.Check(theme), issue => issue.Contains("(needs"));
        Assert.NotNull(theme.Interface!.Palette);
    }
}
