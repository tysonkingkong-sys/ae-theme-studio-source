using System.Linq;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>The fingerprint tells an edited theme from the one that was loaded (the "Not saved" badge).</summary>
public class FingerprintTests
{
    [Fact]
    public void ACopyHasTheSameFingerprint()
    {
        var theme = Presets.All[0];
        Assert.Equal(ThemeLibrary.Fingerprint(theme), ThemeLibrary.Fingerprint(theme.Clone()));
    }

    [Fact]
    public void AnyEditChangesIt()
    {
        var theme = Presets.All[0];
        var before = ThemeLibrary.Fingerprint(theme);

        var renamed = theme.Clone();
        renamed.Name += " v2";
        Assert.NotEqual(before, ThemeLibrary.Fingerprint(renamed));

        var recolored = theme.Clone();
        recolored.Labels![0] = new LabelColor(recolored.Labels[0].Name, "#000000");
        Assert.NotEqual(before, ThemeLibrary.Fingerprint(recolored));

        var moved = theme.Clone();
        moved.Backgrounds!.Layers![0].X += 0.01;
        Assert.NotEqual(before, ThemeLibrary.Fingerprint(moved));
    }

    [Fact]
    public void ItDoesNotChangeTheTheme()
    {
        var theme = Presets.All[0].Clone();
        var layers = theme.Backgrounds!.Layers!.Count;
        ThemeLibrary.Fingerprint(theme);
        Assert.Equal(layers, theme.Backgrounds.Layers.Count);
        Assert.Equal(Presets.All[0].Name, theme.Name);
    }
}
