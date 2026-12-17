using System;
using System.IO;
using System.Linq;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>Runs against copies of the real AE prefs on this machine (read-only); skipped where AE isn't installed.</summary>
public sealed class ThemeServiceTests : IDisposable
{
    readonly string _temp = Path.Combine(Path.GetTempPath(), "aets-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }

    AeInstallation? CopyRealInstall()
    {
        var real = AeInstallation.Discover().FirstOrDefault();
        if (real == null) return null;
        var dir = Path.Combine(_temp, "prefs", real.Version);
        Directory.CreateDirectory(dir);
        foreach (var f in real.ManagedFiles)
            if (File.Exists(f)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
        return real with { PrefsDir = dir };
    }

    [Fact]
    public void RealPrefsRoundTripByteForByte()
    {
        foreach (var ae in AeInstallation.Discover())
            foreach (var file in new[] { ae.MainPrefs, ae.GeneralPrefs })
            {
                var original = File.ReadAllBytes(file);
                var reparsed = System.Text.Encoding.Latin1.GetBytes(AePrefsFile.Load(file).ToText());
                Assert.True(original.SequenceEqual(reparsed), $"Round-trip changed {file}");
            }
    }

    [Fact]
    public void ApplyThenReadBackMatches()
    {
        var ae = CopyRealInstall();
        if (ae == null) return;
        var service = new ThemeService(Path.Combine(_temp, "backups"));

        foreach (var preset in new[] { Presets.AdobeDefault, Presets.All[0] })
        {
            service.Apply(ae, preset, checkAeRunning: false);
            var read = service.ReadCurrent(ae);

            if (preset.Brightness != null) Assert.Equal(preset.Brightness.Value, read.Brightness!.Value, 5);
            for (var i = 0; i < 16; i++)
            {
                Assert.Equal(preset.Labels![i].Color, read.Labels![i].Color);
                Assert.Equal(preset.Labels[i].Name, read.Labels[i].Name);
            }
            if (preset.Expression != null)
                foreach (var (key, hex) in preset.Expression)
                    Assert.Equal(hex, read.Expression![key]);
        }
    }

    [Fact]
    public void ApplyOnlyTouchesThemedEntries()
    {
        var ae = CopyRealInstall();
        if (ae == null) return;
        var before = File.ReadAllLines(ae.GeneralPrefs, System.Text.Encoding.Latin1);

        new ThemeService(Path.Combine(_temp, "backups")).Apply(ae, new Theme { Brightness = 0.5 }, checkAeRunning: false);

        var after = File.ReadAllLines(ae.GeneralPrefs, System.Text.Encoding.Latin1);
        Assert.Equal(before.Length, after.Length);
        var changed = before.Zip(after).Where(p => p.First != p.Second).ToList();
        Assert.Single(changed);
        Assert.Contains("User Interface Brightness", changed[0].Second);
        Assert.EndsWith("\"0.500000\"", changed[0].Second);
    }

    [Fact]
    public void BackToOriginalPutsBackOnlyWhatTheAppWrites()
    {
        var ae = CopyRealInstall();
        if (ae == null) return;
        var service = new ThemeService(Path.Combine(_temp, "backups"));
        var before = service.ReadCurrent(ae);

        var theme = Presets.All[0].Clone();
        theme.Interface = null;
        theme.Fonts = null;
        theme.Backgrounds = null;
        theme.Sounds = null;
        theme.Splash = null;
        theme.Brightness = 0.77;
        service.Apply(ae, theme, checkAeRunning: false);
        // A preference of After Effects' own that changed since the first Apply: it must survive going back.
        var general = AePrefsFile.Load(ae.GeneralPrefs);
        general.SetString("Main Pref Section v2", "AETS unrelated test pref", "kept");
        general.Save();

        var original = service.ListBackups(ae).First(b => b.IsOriginal);
        var restore = service.ReadOriginal(ae, original);
        Assert.Null(restore.Interface);
        Assert.Null(restore.Sounds);
        service.Apply(ae, restore, checkAeRunning: false);

        var after = service.ReadCurrent(ae);
        Assert.Equal(before.Brightness!.Value, after.Brightness!.Value, 3);
        Assert.Equal(before.Labels!.Select(l => l.Name + l.Color), after.Labels!.Select(l => l.Name + l.Color));
        Assert.Equal(before.Viewer!.Grid, after.Viewer!.Grid);
        Assert.Equal("kept", AePrefsFile.Load(ae.GeneralPrefs).GetString("Main Pref Section v2", "AETS unrelated test pref"));
    }

    [Fact]
    public void BackupAndRestore()
    {
        var ae = CopyRealInstall();
        if (ae == null) return;
        var service = new ThemeService(Path.Combine(_temp, "backups"));
        var original = File.ReadAllBytes(ae.GeneralPrefs);

        // A preset whose labels differ from the prefs now (the real prefs may already hold any one preset).
        var current = service.ReadCurrent(ae);
        var preset = new[] { Presets.AdobeDefault, Presets.All[0] }.First(p => p.Labels![0].Name != current.Labels?[0].Name);
        service.Apply(ae, preset, checkAeRunning: false);
        Assert.False(original.SequenceEqual(File.ReadAllBytes(ae.GeneralPrefs)));

        var backups = service.ListBackups(ae);
        Assert.Contains(backups, b => b.IsOriginal);
        if (AeInstallation.IsAeRunning()) return; // Restore refuses while AE runs.
        service.Restore(ae, backups.First(b => b.IsOriginal));
        Assert.True(original.SequenceEqual(File.ReadAllBytes(ae.GeneralPrefs)));
    }

    [Fact]
    public void ViewerColorsApplyAndReadBack()
    {
        var ae = CopyRealInstall();
        if (ae == null) return;
        var service = new ThemeService(Path.Combine(_temp, "backups"));
        service.Apply(ae, new Theme { Viewer = new ViewerColors { Grid = "#123456", Guide = "#ABCDEF", Background = 1 } }, checkAeRunning: false);

        var read = service.ReadCurrent(ae).Viewer!;
        Assert.Equal("#123456", read.Grid);
        Assert.Equal("#ABCDEF", read.Guide);
        Assert.Equal(1, read.Background);
        Assert.Contains("\"Pref_GRID_COLOR\" = \"0xff123456\"", File.ReadAllText(ae.GeneralPrefs, System.Text.Encoding.Latin1));
    }

    [Fact]
    public void Version4ThemeRoundTripsThroughFile()
    {
        var lib = new ThemeLibrary(Path.Combine(_temp, "themes"));
        var theme = Presets.All[0].Clone();
        theme.Interface!.Elements = new() { ["track-rows"] = "#FF0000" };
        theme.Viewer = new ViewerColors { Grid = "#112233", Guide = "#445566", Background = 0 };
        theme.Fonts = new UiFonts { Family = "Segoe UI", Scale = 1.1 };
        theme.Backgrounds = new PanelBackgrounds { ViewerImage = @"C:\img\comp.png", ViewerOpacity = 0.7, PanelOpacity = 0.2 };

        var loaded = ThemeLibrary.Read(lib.Save(theme));
        Assert.Equal(Theme.CurrentFormatVersion, loaded.FormatVersion);
        Assert.Equal(theme.Interface.Palette!.ToArray(), loaded.Interface!.Palette!.ToArray());
        Assert.Equal("#FF0000", loaded.Interface.Elements!["track-rows"]);
        Assert.Equal("#112233", loaded.Viewer!.Grid);
        Assert.Equal(0, loaded.Viewer.Background);
        Assert.Equal("Segoe UI", loaded.Fonts!.Family);
        Assert.Equal(1.1, loaded.Fonts.Scale, 3);
        Assert.Equal(@"C:\img\comp.png", loaded.Backgrounds!.ViewerImage);
        Assert.Null(loaded.Backgrounds.PanelImage);
        Assert.Equal(0.7, loaded.Backgrounds.ViewerOpacity, 3);
    }

    [Fact]
    public void EveryPresetHasAFullInterfaceTheme()
    {
        foreach (var preset in Presets.All)
        {
            Assert.NotNull(preset.Interface?.Palette);
            Assert.Equal(16, preset.Labels!.Count);
            Assert.Equal(ExpressionSlot.All.Count, preset.Expression!.Count);
            Assert.All(preset.Interface!.Palette!.ToArray(), c => Assert.NotNull(ColorUtil.Normalize(c)));
            // Per-element colors match AE's exact greys at the brightness they were measured at, so presets leave it alone.
            Assert.Null(preset.Brightness);
            Assert.All(preset.Interface.Elements!, e =>
            {
                Assert.NotNull(InterfaceElements.Find(e.Key));
                Assert.NotNull(ColorUtil.Normalize(e.Value));
            });
            Assert.Contains("playhead", preset.Interface.Elements!.Keys);
            Assert.NotEmpty(InterfaceElements.BuildOverrides(preset.Interface));
        }
    }

    [Fact]
    public void DebugFlagsToggle()
    {
        var ae = CopyRealInstall();
        if (ae == null) return;
        var service = new ThemeService(Path.Combine(_temp, "backups"));
        service.Apply(ae, new Theme { ThemeColorizingFlags = true }, checkAeRunning: false);
        Assert.True(service.ReadCurrent(ae).ThemeColorizingFlags);
        var text = File.ReadAllText(ae.DebugDatabase);
        Assert.Contains("Enable_Theme_Color_Menu\ttrue", text);
        service.Apply(ae, new Theme { ThemeColorizingFlags = false }, checkAeRunning: false);
        Assert.False(service.ReadCurrent(ae).ThemeColorizingFlags);
    }

    [Fact]
    public void ThemeLibrarySaveLoad()
    {
        var lib = new ThemeLibrary(Path.Combine(_temp, "themes"));
        var preset = Presets.All[0];
        var path = lib.Save(preset);
        var (loaded, loadedPath) = Assert.Single(lib.List());
        Assert.Equal(path, loadedPath);
        Assert.Equal(preset.Name, loaded.Name);
        Assert.Equal(preset.Expression!["keyword"], loaded.Expression!["keyword"]);
        Assert.Equal(preset.Interface!.Elements!["playhead"], loaded.Interface!.Elements!["playhead"]);
    }
}
