using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>What a first-time user runs into: the exe on its own, what Apply says it changed, the loader's handshake.</summary>
public class FirstRunTests
{
    [Fact]
    public void PresetArtIsCarriedInTheAppNotInAFolderBesideIt()
    {
        // The exe used to need a Presets folder next to it; copied alone, the theme silently lost every picture.
        var resources = typeof(Presets).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("Presets/", StringComparison.Ordinal)).ToList();
        foreach (var file in new[] { "wall.jpg", "viewer.jpg", "miku.png", "timeline.jpg", "splash.png" })
            Assert.Contains(resources, r => r.Replace('\\', '/').EndsWith("snow-miku/" + file, StringComparison.Ordinal));

        Assert.False(Presets.ArtDir.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase), "art must not depend on where the exe is");
        Assert.StartsWith(AppPaths.DataDir, Presets.ArtDir);
    }

    [Fact]
    public void UnpackedArtMatchesWhatTheAppCarries()
    {
        var assembly = typeof(Presets).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Presets/", StringComparison.Ordinal)))
        {
            var relative = name["Presets/".Length..].Replace('\\', '/').Split('/');
            var onDisk = Path.Combine(new[] { Presets.ArtDir }.Concat(relative).ToArray());
            using var stream = assembly.GetManifestResourceStream(name)!;
            Assert.True(File.Exists(onDisk), $"not unpacked: {onDisk}");
            Assert.Equal(stream.Length, new FileInfo(onDisk).Length);
        }
    }

    [Fact]
    public void LoaderSaysItStartedBeforeDoingTheWork()
    {
        // The app waits for a loader that has started instead of sending it again: After Effects warns about (and
        // drops) a second script that arrives while one is running.
        var script = InterfaceTintService.LoaderScript();
        var started = script.IndexOf("interface-tint-started.txt", StringComparison.Ordinal);
        var settings = script.IndexOf("readText(base + \"interface-tint.txt\")", StringComparison.Ordinal);
        var library = script.IndexOf("new ExternalObject", StringComparison.Ordinal);
        Assert.True(started > 0 && started < settings && settings < library);
    }

    [Fact]
    public void SoundCountIsTheSlotsAThemeReplaces()
    {
        Assert.Equal(0, RenderSounds.Count(null));
        Assert.Equal(0, RenderSounds.Count(new ThemeSounds()));
        Assert.Equal(1, RenderSounds.Count(new ThemeSounds { RenderDone = RenderSounds.BuiltInPrefix + "music-box", RenderFailed = " " }));
        Assert.Equal(RenderSounds.Slots.Count, RenderSounds.Count(Presets.All[0].Sounds));
    }

    [Fact]
    public void ApplySummaryNamesEveryPartIncludingSounds()
    {
        var theme = Presets.All[0].Clone();
        var all = MainWindow.PartsList(theme);
        Assert.Contains("interface colors", all);
        Assert.Contains("4 background images", all);
        Assert.Contains("7 sounds", all);
        Assert.Contains("label colors and names", all);
        Assert.Contains("expression editor colors", all);
        Assert.EndsWith("and loading splash", all);

        // With After Effects open: what's in already, and what waits for it to close.
        var now = MainWindow.PartsList(theme, live: true);
        var later = MainWindow.PartsList(theme, live: false);
        Assert.Contains("7 sounds", now);
        Assert.DoesNotContain("label", now);
        Assert.DoesNotContain("sounds", later);
        Assert.Contains("loading splash", later);
    }

    [Fact]
    public void ApplySummaryOfSmallThemes()
    {
        Assert.Equal("", MainWindow.PartsList(new Theme { Brightness = null }));
        Assert.Equal("brightness", MainWindow.PartsList(new Theme { Brightness = 0.4 }));
        Assert.Equal("AE's own sounds and brightness", MainWindow.PartsList(new Theme { Brightness = 0.4, Sounds = new ThemeSounds() }));
        var oneImage = new Theme { Backgrounds = new PanelBackgrounds { Layers = new List<ImageLayer> { new() { Path = "a.png" }, new() { Path = "b.png", Hidden = true } } } };
        Assert.Equal("1 background image", MainWindow.PartsList(oneImage));
    }

    [Fact]
    public void ExeVersionOfAMissingFileIsNull()
    {
        Assert.Null(AeInstallation.ExeVersion(null));
        Assert.Null(AeInstallation.ExeVersion(Path.Combine(Path.GetTempPath(), "no-such-afterfx-" + Guid.NewGuid().ToString("N") + ".exe")));
    }
}
