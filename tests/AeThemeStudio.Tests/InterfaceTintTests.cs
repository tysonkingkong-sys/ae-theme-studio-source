using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using AeThemeStudio.Core;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace AeThemeStudio.Tests;

public class InterfaceTintTests
{
    readonly ITestOutputHelper _output;

    public InterfaceTintTests(ITestOutputHelper output) => _output = output;

    static string[] InstalledSupportFolders()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Adobe\After Effects");
        if (root == null) return Array.Empty<string>();
        return root.GetSubKeyNames()
            .Select(name => { using var k = root.OpenSubKey(name); return k?.GetValue("InstallPath") as string; })
            .Where(p => p != null && Directory.Exists(p))
            .Select(p => p!.TrimEnd('\\'))
            .ToArray();
    }

    [Fact]
    public void ReportsCompatibilityForEveryInstall()
    {
        var folders = InstalledSupportFolders();
        if (folders.Length == 0) return; // no AE on this machine
        foreach (var folder in folders)
        {
            var c = InterfaceTintService.CheckCompatibility(folder);
            _output.WriteLine($"{folder}: {c.Support} - {c.Detail}");
        }

        // The build this was reverse-engineered on (and live-tested) must be fully supported.
        var ae2026 = folders.FirstOrDefault(f => File.Exists(Path.Combine(f, "dvaui.dll")) &&
            System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(f, "AfterFXLib.dll")).FileVersion?.StartsWith("26.5") == true);
        if (ae2026 != null) Assert.Equal(InterfaceTintService.Support.Full, InterfaceTintService.CheckCompatibility(ae2026).Support);
    }

    [Fact]
    public void CompatibilityRejectsMissingDvaui()
    {
        Assert.Equal(InterfaceTintService.Support.None, InterfaceTintService.CheckCompatibility(Path.GetTempPath()).Support);
    }

    [Fact]
    public void PreviewTintsDarkGreysOnly()
    {
        var tint = new InterfaceTint { Color = "#8A5CF6", Strength = 1 };

        var (r, g, b) = tint.Apply(0x26, 0x26, 0x26);
        Assert.True(b > r && r > g, "dark grey should turn purple");
        var lumBefore = 0.2126 * 0x26 + 0.7152 * 0x26 + 0.0722 * 0x26;
        var lumAfter = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        Assert.InRange(lumAfter, lumBefore - 2, lumBefore + 2); // brightness kept

        Assert.Equal(((byte)0xE0, (byte)0xE0, (byte)0xE0), tint.Apply(0xE0, 0xE0, 0xE0)); // text stays neutral
        Assert.Equal(((byte)0xB5, (byte)0x38, (byte)0x38), tint.Apply(0xB5, 0x38, 0x38)); // label color untouched
        Assert.Equal(((byte)0x26, (byte)0x26, (byte)0x26), new InterfaceTint { Strength = 0 }.Apply(0x26, 0x26, 0x26));
    }

    [Fact]
    public void PaletteMapsGreysByBrightnessAndBlueToAccent()
    {
        var palette = new InterfacePalette { Background = "#101020", Panel = "#202040", Surface = "#303060", TextDim = "#8080A0", Text = "#F0E0D0", Accent = "#FF8800" };
        var theme = new InterfaceTint { Strength = 1, Palette = palette };

        // AE 2026 Darkest's exact element colors land on their palette colors (override table).
        Assert.Equal(((byte)0x10, (byte)0x10, (byte)0x20), theme.Apply(0x1D, 0x1D, 0x1D)); // app background
        Assert.Equal(((byte)0x20, (byte)0x20, (byte)0x40), theme.Apply(0x32, 0x32, 0x32)); // panels
        Assert.Equal(((byte)0x30, (byte)0x30, (byte)0x60), theme.Apply(0x3F, 0x3F, 0x3F)); // layer rows = surface
        Assert.Equal(((byte)0xF0, (byte)0xE0, (byte)0xD0), theme.Apply(0xEB, 0xEB, 0xEB)); // text
        Assert.Equal(((byte)0xFF, (byte)0x88, (byte)0x00), theme.Apply(0x54, 0xA3, 0xF6)); // playhead = accent

        // Other greys follow the gradient; other blues become accent-colored; label colors don't move.
        var (r, g, b) = theme.Apply(0x37, 0x8E, 0xF0);
        Assert.True(r > b && g > b, "blue should become orange");
        Assert.Equal(((byte)0xB5, (byte)0x38, (byte)0x38), theme.Apply(0xB5, 0x38, 0x38));
        Assert.Equal(((byte)0x4A, (byte)0xA4, (byte)0x4C), theme.Apply(0x4A, 0xA4, 0x4C));

        // Half strength sits between AE's color and the palette.
        var half = new InterfaceTint { Strength = 0.5, Palette = palette }.Apply(0x32, 0x32, 0x32);
        Assert.Equal(((byte)0x29, (byte)0x29, (byte)0x39), half);
    }

    [Fact]
    public void CustomElementOverridesOnlyThatElement()
    {
        var palette = new InterfacePalette { Background = "#101020", Panel = "#202040", Surface = "#303060", TextDim = "#8080A0", Text = "#F0E0D0", Accent = "#FF8800" };
        var theme = new InterfaceTint { Strength = 1, Palette = palette, Elements = new() { ["track-rows"] = "#FF0000" } };

        Assert.Equal(((byte)0xFF, (byte)0x00, (byte)0x00), theme.Apply(0x43, 0x43, 0x43)); // the customized element
        Assert.Equal(((byte)0x30, (byte)0x30, (byte)0x60), theme.Apply(0x3F, 0x3F, 0x3F)); // its neighbour still follows the palette

        var overrides = InterfaceElements.BuildOverrides(theme);
        Assert.Contains("434343FF=FF0000", overrides);
        Assert.Contains("72B7F91A=", overrides); // alpha variants are listed too
        Assert.Equal(InterfaceElements.All.Sum(e => e.AeColors.Length), overrides.Split(';').Length);

        // Tint mode lists only customized elements.
        var tintOnly = new InterfaceTint { Strength = 1, Color = "#8A5CF6", Elements = new() { ["text"] = "#00FF00" } };
        Assert.Equal("EBEBEBFF=00FF00", InterfaceElements.BuildOverrides(tintOnly));
        Assert.Equal("", InterfaceElements.BuildOverrides(new InterfaceTint { Strength = 0, Palette = palette }));
    }

    [Fact]
    public void ElementColorsAreUnique()
    {
        var keys = InterfaceElements.All.SelectMany(e => e.AeColors).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Equal(InterfaceElements.All.Count, InterfaceElements.All.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void PaletteRoundTripsThroughArray()
    {
        var palette = new InterfacePalette { Background = "#010203", Accent = "#ABCDEF" };
        var copy = InterfacePalette.FromArray(palette.ToArray());
        Assert.NotNull(copy);
        Assert.Equal(palette.ToArray(), copy!.ToArray());
        Assert.Null(InterfacePalette.FromArray(new[] { "#000000" }));
    }

    [Fact]
    public void EachAfterEffectsVersionKeepsItsOwnSettings() => TestUi.Run(() => // with the window tests, which pick a version too
    {
        static string? Color() => InterfaceTintService.ReadConfig()?.Color;
        try
        {
            InterfaceTintService.ForAe(null);
            InterfaceTintService.WriteConfig(new InterfaceTint { Color = "#112233", Strength = 1 }, null, new PanelBackgrounds());
            InterfaceTintService.ForAe("26.5");
            Assert.Equal("#112233", Color()); // nothing of its own yet: what every version shared before
            InterfaceTintService.WriteConfig(new InterfaceTint { Color = "#445566", Strength = 1 }, null, new PanelBackgrounds());
            Assert.Equal("#445566", Color());
            InterfaceTintService.ForAe("25.6");
            Assert.Equal("#112233", Color()); // 2026's theme didn't reach 2025
            Assert.Contains("\"interface-tint-\" + parseInt(app.version, 10) + \".txt\"", InterfaceTintService.LoaderScript());
        }
        finally { InterfaceTintService.ForAe(null); }
    });

    [Fact]
    public void LoaderScriptReadsSettingsAndCallsLibrary()
    {
        var script = InterfaceTintService.LoaderScript();
        Assert.Contains("interface-tint.txt", script);
        Assert.Contains("new ExternalObject(\"lib:\"", script);
        Assert.Contains("lib.apply(", script);
        Assert.Contains("lib.palette(", script);
        Assert.Contains("lib.off()", script);
        Assert.True(script.All(c => c < 128), "loader should be plain ASCII (AE won't run a script with a BOM)");
    }

    [Fact]
    public void NativeLibraryIsEmbedded()
    {
        using var stream = typeof(InterfaceTintService).Assembly.GetManifestResourceStream("AeThemeStudio.Native.AeInterfaceTint.dll");
        Assert.NotNull(stream);
        var header = new byte[2];
        stream!.ReadExactly(header);
        Assert.Equal("MZ"u8.ToArray(), header);
    }

    [Fact]
    public void VibranceSaturatesColorsButKeepsGreysAndText()
    {
        Assert.Equal("#323232", InterfaceTint.Vivid("#323232", 1));   // grey stays grey
        Assert.Equal("#F0FFFD", InterfaceTint.Vivid("#F0FFFD", 1));   // near-white text stays readable
        Assert.Equal("#124745", InterfaceTint.Vivid("#124745", 0));

        static (double s, double v) Hsv(string hex)
        {
            var (r, g, b) = ColorUtil.ParseHex(hex);
            ColorUtil.RgbToHsv(r, g, b, out _, out var s, out var v);
            return (s, v);
        }
        var before = Hsv("#124745");
        var after = Hsv(InterfaceTint.Vivid("#124745", 0.6));
        Assert.True(after.s > before.s && after.v > before.v);

        // Dark backgrounds keep their order (frame < panel < rows) after the lift.
        var frame = Hsv(InterfaceTint.Vivid("#0A2F2E", 1)).v;
        var panel = Hsv(InterfaceTint.Vivid("#124745", 1)).v;
        var rows = Hsv(InterfaceTint.Vivid("#1B5C59", 1)).v;
        Assert.True(frame < panel && panel < rows);
    }

    [Fact]
    public void VibranceGoesToAeButNotBackIntoTheEditor()
    {
        var miku = Presets.All[0].Interface!.Clone();
        miku.Vibrance = 0.6; // designed presets ship at 0; the slider still works on top
        var sent = miku.Effective();
        Assert.Equal(0, sent.Vibrance);
        Assert.NotEqual(miku.Palette!.Panel, sent.Palette!.Panel);
        Assert.Contains("323232FF=" + sent.Palette.Panel.TrimStart('#'), InterfaceElements.BuildOverrides(miku));
        Assert.Equal(miku.Apply(0x32, 0x32, 0x32), sent.Apply(0x32, 0x32, 0x32));
    }

    [Fact]
    public void ImageLayersRoundTripAndConvertOldThemes()
    {
        var layer = new ImageLayer { Path = @"C:\Pics\miku|odd.png", Target = ImageLayer.OnePanel, Panel = "Project", X = 0.25, Y = 0.75, Scale = 1.5, Rotation = -12.5, Opacity = 0.4 };
        var spec = layer.ToSpec();
        Assert.Equal(8, spec.Split('|').Length); // a '|' in a path can't break the format
        var back = ImageLayer.FromSpec(spec)!;
        Assert.Equal(ImageLayer.OnePanel, back.Target);
        Assert.Equal("Project", back.Panel);
        Assert.Equal(1.5, back.Scale, 3);
        Assert.Equal(-12.5, back.Rotation, 3);
        Assert.Equal(0.4, back.Opacity, 3);

        var old = new PanelBackgrounds { ViewerImage = "a.png", ViewerOpacity = 0.7, PanelImage = "b.png", PanelOpacity = 0.2 };
        var converted = old.AllLayers();
        Assert.Equal(new[] { ImageLayer.Viewer, ImageLayer.EachPanel }, converted.Select(l => l.Target));
        Assert.Equal(0.7, converted[0].Opacity, 3);
        Assert.False(old.IsEmpty);
        Assert.True(new PanelBackgrounds().IsEmpty);
    }

    [Fact]
    public void LoaderSendsImageLayers()
    {
        var script = InterfaceTintService.LoaderScript();
        Assert.Contains("lib.layers(", script);
        Assert.Contains("/^layer\\d+$/", script);
    }

    [Fact]
    public void TextColorTintsTextButKeepsItBright()
    {
        var tint = new InterfaceTint
        {
            Strength = 1,
            Palette = new InterfacePalette { Background = "#0A2F2E", Panel = "#124745", Surface = "#1B5C59", TextDim = "#909090", Text = "#F0F0F0", Accent = "#39C5BB" },
            TextColor = 1,
        };
        var sent = tint.Effective();
        Assert.Equal("#F0F0F0", sent.Palette!.Text); // the palette's text also drives light fills, so it stays neutral
        var (r, g, b) = ColorUtil.ParseHex(sent.Elements!["text"]);
        ColorUtil.RgbToHsv(r, g, b, out var h, out var s, out var v);
        Assert.InRange(h, 170, 180);   // the accent's teal
        Assert.True(s > 0.3);
        Assert.Equal(0xF0 / 255.0, v, 2); // same brightness as before

        // Tint mode (no palette): the text elements are colored directly.
        var plain = new InterfaceTint { Strength = 1, Color = "#FF4FA3", TextColor = 1 };
        Assert.Contains("EBEBEBFF=", InterfaceElements.BuildOverrides(plain));
        Assert.DoesNotContain("EBEBEBFF=EBEBEB", InterfaceElements.BuildOverrides(plain));
    }

    [Fact]
    public void ScriptPathReachesAfterEffectsWhateverTheUserNameHolds()
    {
        // A space, an apostrophe and letters outside English: After Effects drops a script whose path needs quotes.
        var path = @"C:\Users\Zoë O'Brien Jr\AppData\Roaming\AeThemeStudio\interface-tint-apply.jsx";
        var arguments = InterfaceTintService.ScriptArguments(path);
        const string start = "-s \"$.evalFile(decodeURIComponent('", end = "'))\"";
        Assert.StartsWith(start, arguments);
        Assert.EndsWith(end, arguments);
        var coded = arguments[start.Length..^end.Length];
        Assert.Matches("^[A-Za-z0-9%._~-]+$", coded); // nothing left that a command line or a script would read as its own
        Assert.Equal(path.Replace('\\', '/'), Uri.UnescapeDataString(coded));
    }

    [Fact]
    public void MacExportHoldsTheMacFilesAndTheColorsWindowsSends()
    {
        var theme = Presets.All[0];
        var zip = InterfaceTintService.BuildMacZip(theme.Name, theme.Interface)!;
        using var archive = new ZipArchive(new MemoryStream(zip));
        Assert.Equal(new[] { "AeInterfaceTint.cpp", "Apply theme.command", "Turn off.command", "theme-colors.txt" },
            archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).Select(n => n.Replace("AE Theme for Mac/", "")));
        foreach (var entry in archive.Entries)
        {
            // A Mac runs the two double-click files only when they arrive marked runnable, with Unix line ends.
            Assert.Equal(entry.Name.EndsWith(".command") ? 0x81ED : 0x81A4, (entry.ExternalAttributes >> 16) & 0xFFFF);
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain('\r', reader.ReadToEnd());
        }
        // Every entry of the zip's directory ("PK\x01\x02") says it was made on Unix, or a Mac ignores the marks.
        var made = Enumerable.Range(0, zip.Length - 6).Where(i => zip[i] == 'P' && zip[i + 1] == 'K' && zip[i + 2] == 1 && zip[i + 3] == 2).Select(i => zip[i + 5]).ToArray();
        Assert.Equal(new byte[] { 3, 3, 3, 3 }, made);

        // The colors are the ones Windows sends, in the form the Apply file accepts.
        using var colors = new StreamReader(archive.GetEntry("AE Theme for Mac/theme-colors.txt")!.Open());
        var lines = colors.ReadToEnd().Split('\n');
        var sent = InterfaceTintService.BuildConfig(theme.Interface, null, new PanelBackgrounds(), @"C:\x\AeInterfaceTint.dll", _ => null).Split("\r\n");
        foreach (var key in new[] { "strength=", "palette=", "overrides=" })
            Assert.Equal(sent.Single(l => l.StartsWith(key)), lines.Single(l => l.StartsWith(key)));
        Assert.Matches("^palette=(#[0-9A-Fa-f]{6},){5}#[0-9A-Fa-f]{6}$", lines.Single(l => l.StartsWith("palette=")));
        Assert.Matches("^overrides=[0-9A-Fa-f=;]+$", lines.Single(l => l.StartsWith("overrides=")));

        // A name can't add lines of its own, and a theme without interface colors gives no zip.
        var named = InterfaceTintService.BuildMacZip("a\npalette=x", theme.Interface)!;
        using var second = new StreamReader(new ZipArchive(new MemoryStream(named)).GetEntry("AE Theme for Mac/theme-colors.txt")!.Open());
        Assert.Single(second.ReadToEnd().Split('\n'), l => l.StartsWith("palette="));
        Assert.Null(InterfaceTintService.BuildMacZip("x", null));
        Assert.Null(InterfaceTintService.BuildMacZip("x", new InterfaceTint { Strength = 0, Palette = theme.Interface!.Palette }));
    }
}
