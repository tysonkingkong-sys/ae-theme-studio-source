using System.Windows.Media;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>The app's accent follows the theme: any theme color has to come out readable on the dark surfaces.</summary>
public class AccentTests
{
    static double Luminance(Color c)
    {
        static double Lin(byte v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : System.Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    static double Contrast(Color a, Color b)
    {
        var (hi, lo) = (System.Math.Max(Luminance(a), Luminance(b)), System.Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [Theory]
    [InlineData(0x12, 0x15, 0x2F)] // a near-black navy
    [InlineData(0xB7, 0xA8, 0xEE)] // Paper Moon's periwinkle
    [InlineData(0x39, 0xC5, 0xBB)] // teal
    [InlineData(0xFF, 0xE0, 0x00)] // a bright yellow
    [InlineData(0x80, 0x00, 0x00)] // a dark red
    public void AnyThemeColorReadsOnTheAppsSurfacesAndCarriesDarkText(byte r, byte g, byte b)
    {
        var accent = AccentTone.Readable(Color.FromRgb(r, g, b));
        Assert.NotNull(accent);
        var panel = Color.FromRgb(0x1D, 0x1E, 0x25);
        var onAccent = Color.FromRgb(0x0D, 0x0D, 0x1A);
        Assert.True(Contrast(accent.Value, panel) >= 4.5, $"on the panel: {Contrast(accent.Value, panel):0.0}");
        Assert.True(Contrast(accent.Value, onAccent) >= 4.5, $"under dark text: {Contrast(accent.Value, onAccent):0.0}");
    }

    [Theory]
    [InlineData(0x80, 0x80, 0x80)]
    [InlineData(0x00, 0x00, 0x00)]
    [InlineData(0xFF, 0xFF, 0xFF)]
    public void GreysHaveNoHueToLend(byte r, byte g, byte b) => Assert.Null(AccentTone.Readable(Color.FromRgb(r, g, b)));
}
