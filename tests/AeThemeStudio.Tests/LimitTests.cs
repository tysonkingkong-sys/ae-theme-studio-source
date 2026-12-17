using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>
/// Limit tests: hostile and extreme input at every point where outside data enters the app (theme files, image
/// files, sound files, the settings file AE reads). Theme files are shared between people, so none of it is trusted.
/// </summary>
public class LimitTests
{
    const string Dll = @"C:\Users\x\AppData\Roaming\AeThemeStudio\native\AeInterfaceTint-0123456789.dll";
    const string Evil = @"dll=C:\evil\payload.dll";

    static string Temp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aets-limits-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static string[] Lines(string config) => config.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    static readonly Regex AllowedLine = new(
        @"^(#.*|(enabled|color|strength|palette|vibrance|textColor|textHue|baseColor|basePalette|elements|overrides|font|fontScale|animationFps|dll|layer\d{1,2}|layerSrc\d{1,2})=.*)$");

    // ------------------------------------------------------------------ The settings file AE's loader reads

    [Fact]
    public void ThemeTextCannotAddLinesToTheSettingsFile()
    {
        var tint = new InterfaceTint
        {
            Color = "#112233", Strength = 1,
            Palette = new InterfacePalette { Background = "#000000\n" + Evil, Panel = "#111111", Surface = "#222222", TextDim = "#888888", Text = "#EEEEEE", Accent = "#FF00FF" },
            Elements = new Dictionary<string, string> { ["panel"] = "#FFFFFF\n" + Evil, ["playhead\r\n" + Evil] = "#FF0000", ["text"] = "#EEEEEE" },
            TextHue = "#FF0000\n" + Evil,
        };
        var fonts = new UiFonts { Family = "Arial\r\n" + Evil };
        var backgrounds = new PanelBackgrounds
        {
            Layers = new List<ImageLayer>
            {
                new() { Path = @"C:\a.png" + "\r\n" + Evil, Panel = "Pro|ject\n" + Evil, Target = "panel\n" + Evil },
                new() { Path = @"C:\b.png", Target = ImageLayer.Viewer },
            },
        };
        var config = InterfaceTintService.BuildConfig(tint, fonts, backgrounds, Dll, l => l.Path);
        var lines = Lines(config);

        Assert.All(lines, l => Assert.Matches(AllowedLine, l));
        var dllLines = lines.Where(l => l.StartsWith("dll=", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "dll=" + Dll }, dllLines);
        Assert.Equal("dll=" + Dll, lines[^1]); // last: nothing after it can override it
        Assert.DoesNotContain(lines, l => l.StartsWith("dll=C:\\evil", StringComparison.Ordinal));
        // Bad colors don't go through at all; good ones do.
        Assert.Contains("elements=text=#EEEEEE", lines);
        Assert.Contains("textHue=", lines);

        // A color that carries a line break doesn't parse, so the whole tint is off rather than sent.
        var broken = InterfaceTintService.BuildConfig(new InterfaceTint { Color = "#112233\r\n" + Evil, Strength = 1 }, null, new PanelBackgrounds(), Dll, l => l.Path);
        Assert.Contains("enabled=0", Lines(broken));
        Assert.DoesNotContain("evil", broken);
    }

    [Fact]
    public void NumbersReachingAfterEffectsAreAlwaysFinite()
    {
        var tint = new InterfaceTint { Color = "#336699", Strength = double.NaN, Vibrance = double.PositiveInfinity, TextColor = double.NegativeInfinity };
        var layers = new List<ImageLayer>
        {
            new() { Path = @"C:\a.png", X = double.NaN, Y = double.PositiveInfinity, Scale = double.NegativeInfinity, Rotation = 1e300, Opacity = double.NaN, Blur = double.NaN, Dim = double.PositiveInfinity },
        };
        var config = InterfaceTintService.BuildConfig(tint, new UiFonts { Scale = double.NaN }, new PanelBackgrounds { Layers = layers }, Dll, l => l.Path);
        Assert.DoesNotContain("NaN", config);
        Assert.DoesNotContain("Infinity", config);
        Assert.DoesNotContain("∞", config);
        var spec = Lines(config).Single(l => l.StartsWith("layer1=", StringComparison.Ordinal))["layer1=".Length..].Split('|');
        Assert.Equal(8, spec.Length);
        foreach (var n in spec[3..]) Assert.True(double.TryParse(n, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && double.IsFinite(v), n);
    }

    [Fact]
    public void AtMostSixteenLayersAndUnusableImagesLeaveNoGaps()
    {
        var layers = Enumerable.Range(0, 40).Select(i => new ImageLayer { Path = $@"C:\img{i}.png" }).ToList();
        // Every third image "can't be sent" (missing or not an image).
        var config = InterfaceTintService.BuildConfig(null, null, new PanelBackgrounds { Layers = layers }, Dll,
            l => int.Parse(Path.GetFileNameWithoutExtension(l.Path)[3..]) % 3 == 0 ? null : l.Path);
        var numbers = Lines(config).Where(l => Regex.IsMatch(l, @"^layer\d+=")).Select(l => int.Parse(Regex.Match(l, @"^layer(\d+)=").Groups[1].Value)).ToList();
        Assert.Equal(Enumerable.Range(1, InterfaceTintService.MaxLayers), numbers);
        Assert.DoesNotContain(@"C:\img0.png", config);
        Assert.DoesNotContain(@"C:\img3.png|", config);
    }

    [Fact]
    public void ALongValueIsCappedButAeColorOverridesAreNot()
    {
        Assert.Equal(4096, InterfaceTintService.ConfigValue(new string('a', 100_000)).Length);
        Assert.Equal("", InterfaceTintService.ConfigValue(null));
        Assert.Equal("ab", InterfaceTintService.ConfigValue("a\u0000\u0007\r\n\tb"));
        Assert.Equal(100_000, InterfaceTintService.ConfigValue(new string('a', 100_000), int.MaxValue).Length);
    }

    [Fact]
    public void ABrokenTintIsCleanedNotThrown()
    {
        Assert.Null(InterfaceTintService.Sanitize(new InterfaceTint { Color = "not a color" }));
        var t = InterfaceTintService.Sanitize(new InterfaceTint
        {
            Color = "#AABBCC", Strength = 7, Vibrance = -3,
            Palette = new InterfacePalette { Background = "nope", Panel = "#111111", Surface = "#222222", TextDim = "#888888", Text = "#EEEEEE", Accent = "#FF00FF" },
            Elements = new Dictionary<string, string> { ["not-an-element"] = "#FFFFFF", ["panel"] = "zzz", ["text"] = "#eeeeee" },
        })!;
        Assert.Equal(1, t.Strength);
        Assert.Equal(0, t.Vibrance);
        Assert.Null(t.Palette);
        Assert.Equal(new[] { "text" }, t.Elements!.Keys);
        // And the cleaned tint goes all the way through (Effective used to throw on a bad palette color).
        InterfaceTintService.BuildConfig(t, null, new PanelBackgrounds(), Dll, l => l.Path);
    }

    [Fact]
    public void TheLoaderNamesNothingWithAnExtendScriptReservedWord()
    {
        // ExtendScript (ES3) reserves Java's words too; "var native = …" stopped the loader with a dialog in AE.
        var reserved = "abstract boolean byte char class const debugger double enum export extends final float goto implements import int interface long native package private protected public short static super synchronized throws transient volatile"
            .Split(' ');
        var names = Regex.Matches(InterfaceTintService.LoaderScript(), @"\b(?:var|function)\s+([A-Za-z_$][\w$]*)").Select(m => m.Groups[1].Value)
            .Concat(Regex.Matches(InterfaceTintService.LoaderScript(), @"function\s*\w*\s*\(([^)]*)\)").SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
        Assert.NotEmpty(names);
        Assert.Empty(names.Intersect(reserved));
    }

    [Fact]
    public void TheLoaderAlwaysSetsTheFontSoAPreviousThemesFontDoesntStick()
    {
        // Found by the live stress test: after a theme with a 1.3x font, Paper Moon (no font) left AE's text big.
        var script = InterfaceTintService.LoaderScript();
        Assert.Contains("try { status = lib.fonts(cfg.font || \"\", fontScale); }", script);
        Assert.DoesNotContain("if (cfg.font || fontScale !== 1)", script);
    }

    [Fact]
    public void TheLoaderOnlyLoadsTheAppsOwnLibrary()
    {
        var script = InterfaceTintService.LoaderScript();
        Assert.Contains("refused library outside the app folder", script);
        Assert.Contains(@"AeInterfaceTint-[0-9a-f]{10}\.dll", script);
    }

    // ------------------------------------------------------------------ Theme files

    [Fact]
    public void AHugeThemeFileIsRefusedNotLoaded()
    {
        var dir = Temp();
        var path = Path.Combine(dir, "big" + ThemeLibrary.Extension);
        using (var f = File.Create(path)) f.SetLength(ThemeLibrary.MaxFileBytes + 1);
        Assert.Throws<InvalidDataException>(() => ThemeLibrary.Read(path));
        Assert.Empty(new ThemeLibrary(dir).List()); // skipped, not fatal
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"name\":1e400}")]
   [InlineData("{\"labels\":[{\"name\":\"a\",\"color\":\"#000\"}]}")]
    [InlineData("{\"brightness\":5}")]
    [InlineData("\u0000\u0001\u0002binary")]
    public void BrokenThemeFilesAreSkippedNeverFatal(string json)
    {
        var dir = Temp();
        File.WriteAllText(Path.Combine(dir, "bad" + ThemeLibrary.Extension), json);
        File.WriteAllText(Path.Combine(dir, "good" + ThemeLibrary.Extension), "{\"name\":\"Good\"}");
        var list = new ThemeLibrary(dir).List();
        Assert.Equal("Good", Assert.Single(list).theme.Name);
    }

    [Fact]
    public void AnOutOfRangeNumberIsCleanedNotSkipped()
    {
        // System.Text.Json reads 1e400 as infinity rather than failing; the theme is kept with the value reset.
        var dir = Temp();
        var path = Path.Combine(dir, "inf" + ThemeLibrary.Extension);
        File.WriteAllText(path, "{\"name\":\"Inf\",\"backgrounds\":{\"layers\":[{\"path\":\"C:\\\\a.png\",\"x\":1e400,\"opacity\":-1e400}]}}");
        var layer = Assert.Single(ThemeLibrary.Read(path).Backgrounds!.Layers!);
        Assert.Equal(0.5, layer.X);
        Assert.Equal(0.5, layer.Opacity);
    }

    [Fact]
    public void ALockedThemeFileIsSkipped()
    {
        var dir = Temp();
        var path = Path.Combine(dir, "locked" + ThemeLibrary.Extension);
        File.WriteAllText(path, "{\"name\":\"Locked\"}");
        using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Empty(new ThemeLibrary(dir).List());
    }

    [Fact]
    public void ThemeFileContentIsCleanedOnRead()
    {
        var dir = Temp();
        var layers = string.Join(",", Enumerable.Range(0, 50).Select(i => $"{{\"path\":\"C:\\\\a{i}.png\\r\\ndll=evil\",\"x\":1e300,\"scale\":-5,\"opacity\":9,\"target\":\"bogus\",\"blur\":1e9}}"));
        var json = $"{{\"name\":null,\"author\":\"x\\u0000y\",\"fonts\":{{\"family\":\"Arial\\nEvil\"}},\"backgrounds\":{{\"layers\":[{layers},null]}}," +
                   "\"sounds\":{\"other\":{\"snapshot\":\"C:\\\\s.wav\\n\",\"not-a-slot\":\"x\"}}," +
                   "\"interface\":{\"color\":\"#123456\",\"strength\":1,\"elements\":{\"panel\":\"#000000\",\"bogus\":\"#FFFFFF\"}}}";
        var path = Path.Combine(dir, "t" + ThemeLibrary.Extension);
        File.WriteAllText(path, json);
        var theme = ThemeLibrary.Read(path);

        Assert.Equal("Untitled", theme.Name);
        Assert.Equal("xy", theme.Author);
        Assert.Equal("ArialEvil", theme.Fonts!.Family);
        Assert.Equal(InterfaceTintService.MaxLayers, theme.Backgrounds!.Layers!.Count);
        Assert.All(theme.Backgrounds.Layers, l =>
        {
            Assert.DoesNotContain('\n', l.Path);
            Assert.Equal(10, l.X);
            Assert.Equal(0.02, l.Scale);
            Assert.Equal(1, l.Opacity);
            Assert.Equal(ImageLayer.Window, l.Target);
            Assert.Equal(200, l.Blur);
        });
        Assert.Equal(new[] { "snapshot" }, theme.Sounds!.Other!.Keys);
        Assert.Equal(@"C:\s.wav", theme.Sounds.Other["snapshot"]);
        Assert.Equal(new[] { "panel" }, theme.Interface!.Elements!.Keys);
    }

    [Fact]
    public void LabelNamesAreCappedAndCleaned()
    {
        var dir = Temp();
        var labels = string.Join(",", Enumerable.Range(0, ThemeService.LabelCount).Select(i => $"{{\"name\":\"{new string('n', 500)}\\r\\n\\\"q\",\"color\":\"#102030\"}}"));
        var path = Path.Combine(dir, "l" + ThemeLibrary.Extension);
        File.WriteAllText(path, $"{{\"name\":\"L\",\"labels\":[{labels}]}}");
        var theme = ThemeLibrary.Read(path);
        Assert.All(theme.Labels!, l => { Assert.True(l.Name.Length <= 63); Assert.DoesNotContain('\n', l.Name); });
    }

    [Theory]
    [InlineData("con", "con-theme")]
    [InlineData("NUL", "nul-theme")]
    [InlineData("com1", "com1-theme")]
    [InlineData("../../Windows/System32", "windows-system32")]
    [InlineData("C:\\evil", "c-evil")]
    [InlineData("   ", "theme")]
    [InlineData(null, "theme")]
    [InlineData("Snow Miku · Paper Moon", "snow-miku-paper-moon")]
    public void FileNamesFromThemeNamesAreSafe(string? name, string expected) => Assert.Equal(expected, ThemeLibrary.Slug(name));

    [Fact]
    public void ANewThemeNeverReplacesAnotherWithTheSameFileName()
    {
        var dir = Temp();
        var lib = new ThemeLibrary(dir);
        var mine = Presets.All[0].Clone();
        mine.Name = "Miku · SEKAI";
        var first = lib.Save(mine);

        // Another theme whose name comes out as the same file name ("miku-sekai"): it gets a file of its own.
        var other = Presets.All[0].Clone();
        other.Name = "miku sekai";
        var second = lib.Save(other);
        Assert.NotEqual(first, second);
        Assert.Equal("Miku · SEKAI", ThemeLibrary.Read(first).Name);
        Assert.Equal("miku sekai", ThemeLibrary.Read(second).Name);

        // Names without a single letter or digit all fall back to "theme": still one file each.
        var dots = new[] { ".", "...", "·", "🔥🔥" }.Select(n => { var t = Presets.All[0].Clone(); t.Name = n; return lib.Save(t); }).ToList();
        Assert.Equal(4, dots.Distinct().Count());

        // Saving one of your own themes again, renamed, stays the same theme: no copy, nothing else touched.
        mine.Name = "Renamed";
        Assert.Equal(first, lib.Save(mine, first));
        Assert.Equal("Renamed", ThemeLibrary.Read(first).Name);
        Assert.Equal(6, lib.List().Count);
    }

    [Fact]
    public void NotANumberNeverGetsIntoAThemeOrStopsItSaving()
    {
        // Typed "NaN" in a number field of the layout editor: the value stays what it was.
        var slot = AeThemeStudio.ViewModels.LayerSlot.From(new ImageLayer { Path = "a.png", Scale = 1.5, Opacity = 0.4 });
        slot.Scale = double.NaN;
        slot.Opacity = double.NaN;
        slot.X = double.PositiveInfinity;
        Assert.Equal(1.5, slot.Scale);
        Assert.Equal(0.4, slot.Opacity);
        Assert.True(double.IsFinite(slot.X));

        // And a theme that got one anyway still saves, as a file that reads back.
        var theme = Presets.All[0].Clone();
        theme.Backgrounds = new PanelBackgrounds
        {
            AnimationFps = double.NaN,
            Layers = new List<ImageLayer> { new() { Path = "a.png", Scale = double.NaN, X = double.NegativeInfinity, Rotation = double.NaN } },
        };
        var path = new ThemeLibrary(Temp()).Save(theme);
        var layer = ThemeLibrary.Read(path).Backgrounds!.Layers![0];
        Assert.Equal(1, layer.Scale);
        Assert.True(double.IsFinite(layer.X) && double.IsFinite(layer.Rotation));
    }

    [Fact]
    public void TheSameThemeFileOpenedAgainIsFoundNotCopied()
    {
        var dir = Temp();
        var lib = new ThemeLibrary(Path.Combine(dir, "mine"));
        var source = Path.Combine(dir, "download.aetheme.json");
        var theme = Presets.All[0].Clone();
        theme.Name = "Good one";
        ThemeLibrary.Write(theme, source);

        Assert.Null(lib.FindSame(source));
        var imported = lib.Import(source);
        Assert.Equal(imported, lib.FindSame(source));

        // A different theme with the same name is not "the same".
        theme.Brightness = 0.9;
        ThemeLibrary.Write(theme, source);
        Assert.Null(lib.FindSame(source));
    }

    [Fact]
    public void ThemeFilesThatAreNotThemesSayItPlainly()
    {
        var dir = Temp();
        foreach (var (name, content) in new[] { ("empty", ""), ("page", "<html>Sign in</html>"), ("null", "null"), ("cut", "{\"name\": \"x\", \"labels\": [") })
        {
            var file = Path.Combine(dir, name + ThemeLibrary.Extension);
            File.WriteAllText(file, content);
            var ex = Assert.Throws<InvalidDataException>(() => ThemeLibrary.Read(file));
            Assert.DoesNotContain("LineNumber", ex.Message);
            Assert.DoesNotContain("JSON", ex.Message);
        }
        var pack = Path.Combine(dir, "junk" + ThemePack.Extension);
        File.WriteAllBytes(pack, new byte[4000]);
        var packError = Assert.Throws<InvalidDataException>(() => ThemePack.Unzip(pack, Path.Combine(dir, "out")));
        Assert.Contains("isn't a theme pack", packError.Message);
    }

    [Fact]
    public void ThemeNamesCannotFlipTheirOwnText()
    {
        var dir = Temp();
        var file = Path.Combine(dir, "x" + ThemeLibrary.Extension);
        File.WriteAllText(file, "{\"name\": \"photo\u202Egnp.exe\"}");
        Assert.Equal("photognp.exe", ThemeLibrary.Read(file).Name);
    }

    [Fact]
    public void AVeryLongThemeNameStillSaves()
    {
        var dir = Temp();
        var theme = new Theme { Name = new string('x', 5000) };
        var path = new ThemeLibrary(dir).Save(theme);
        Assert.True(Path.GetFileName(path).Length <= 80 + ThemeLibrary.Extension.Length);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void ImageLayerSpecNeverCarriesSeparatorsOrBadNumbers()
    {
        var spec = new ImageLayer { Path = "C:\\a|b\r\n.png", Panel = "P|x\ny", X = double.NaN, Y = 1e300, Scale = 0, Rotation = double.NegativeInfinity, Opacity = -4, Target = "evil" }.ToSpec();
        var f = spec.Split('|');
        Assert.Equal(8, f.Length);
        Assert.Equal("C:\\ab.png", f[0]);
        Assert.Equal("window", f[1]);
        Assert.Equal("Pxy", f[2]);
        Assert.Equal(new[] { "0.5", "10", "0.05", "0", "0" }, f[3..]);
    }

    // ------------------------------------------------------------------ Image files

    static string SavePng(string dir, string name, int w, int h)
    {
        var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, new byte[w * h * 4], w * 4);
        var path = Path.Combine(dir, name);
        using var stream = File.Create(path);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
        return path;
    }

    [Fact]
    public void UnreadableImagesAreNotSentToAfterEffects()
    {
        var dir = Temp();
        var text = Path.Combine(dir, "text.png");
        File.WriteAllText(text, "this is not a png");
        var empty = Path.Combine(dir, "empty.png");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        var truncated = Path.Combine(dir, "truncated.png");
        var good = SavePng(dir, "good.png", 64, 32);
        File.WriteAllBytes(truncated, File.ReadAllBytes(good)[..40]);
        var folder = Directory.CreateDirectory(Path.Combine(dir, "folder.png")).FullName;

        foreach (var bad in new[] { text, empty, truncated, folder, Path.Combine(dir, "missing.png"), "", "\0", "C:\\" + new string('a', 400) + ".png" })
        {
            Assert.Null(ThemeArt.ImageSize(bad));
            Assert.Null(ThemeArt.SendablePath(bad, 0, 0));
        }
        Assert.Equal((64, 32), ThemeArt.ImageSize(good));
        Assert.Equal(good, ThemeArt.SendablePath(good, 0, 0));
    }

    [Fact]
    public void AGiantImageGoesToAfterEffectsScaledDown() => Sta(() =>
    {
        var dir = Temp();
        var giant = SavePng(dir, "wide.png", ThemeArt.MaxSentSide + 808, 60); // over the side limit, small file
        var sent = ThemeArt.SendablePath(giant, 0, 0);
        Assert.NotNull(sent);
        Assert.NotEqual(giant, sent);
        var size = ThemeArt.ImageSize(sent!)!.Value;
        Assert.True(size.w <= 2560, $"sent {size.w} wide");
    });

    [Fact]
    public async System.Threading.Tasks.Task ABlurredCopyIsPreparedOffTheUiThreadToo()
    {
        var picture = SavePng(Temp(), "art.png", 320, 200);
        var sent = await System.Threading.Tasks.Task.Run(() => ThemeArt.SendablePath(picture, blur: 20, dim: 0.3));
        Assert.NotNull(sent);
        Assert.NotEqual(picture, sent);
        Assert.Equal((320, 200), ThemeArt.ImageSize(sent!));
    }

    [Fact]
    public void OldPreparedCopiesGoUnlessSavedSettingsStillNameThem()
    {
        var cache = Directory.CreateDirectory(Path.Combine(AppPaths.DataDir, "backgrounds", "cache")).FullName;
        string Copy(string name, int daysOld)
        {
            var path = Path.Combine(cache, name);
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
            return path;
        }
        var unused = Copy("prune-unused.png", 3);
        var named = Copy("prune-named.png", 3);
        var fresh = Copy("prune-fresh.png", 0);
        var settings = Path.Combine(AppPaths.DataDir, "interface-tint-99.txt");
        File.WriteAllText(settings, $"layer1={named}|window||0\r\n");
        try
        {
            ThemeArt.PruneCache();
            Assert.False(File.Exists(unused));
            Assert.True(File.Exists(named));
            Assert.True(File.Exists(fresh));
        }
        finally
        {
            File.Delete(settings);
            File.Delete(named);
            File.Delete(fresh);
        }
    }

    // WPF imaging (DrawingVisual, RenderTargetBitmap) needs an STA thread, as the app's UI thread is.
    static void Sta(Action test)
    {
        Exception? failure = null;
        var thread = new System.Threading.Thread(() => { try { test(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // ------------------------------------------------------------------ Sound files

    [Fact]
    public void AnOversizedSoundIsRefusedAndNothingChanges()
    {
        var dir = Temp();
        var support = Path.Combine(dir, "Support Files");
        var sounds = Directory.CreateDirectory(Path.Combine(support, "sounds")).FullName;
        foreach (var slot in RenderSounds.Slots) File.WriteAllBytes(Path.Combine(sounds, slot.File), RenderSounds.Synthesize("tick"));
        var before = File.ReadAllBytes(Path.Combine(sounds, RenderSounds.DoneFile));

        var huge = Path.Combine(dir, "huge.wav");
        using (var f = File.Create(huge))
        {
            f.Write(Encoding.ASCII.GetBytes("RIFF\0\0\0\0WAVE"));
            f.SetLength(RenderSounds.MaxWavBytes + 1);
        }
        var error = RenderSounds.Apply(support, new ThemeSounds { RenderDone = huge }, Path.Combine(dir, "backup"), Path.Combine(dir, "builtin"));
        Assert.NotNull(error);
        Assert.Contains("MB", error);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(sounds, RenderSounds.DoneFile)));
    }

    [Fact]
    public void ASoundThatIsntAWavIsRefused()
    {
        var dir = Temp();
        var support = Path.Combine(dir, "Support Files");
        Directory.CreateDirectory(Path.Combine(support, "sounds"));
        var fake = Path.Combine(dir, "song.wav");
        File.WriteAllText(fake, "ID3 not really a wav");
        Assert.Contains("isn't a WAV", RenderSounds.Apply(support, new ThemeSounds { RenderDone = fake }, Path.Combine(dir, "b"), Path.Combine(dir, "i")));
    }

    // ------------------------------------------------------------------ AE's prefs files

    [Fact]
    public void HostileLabelNamesStayInsideTheirPrefsLine()
    {
        var prefs = AePrefsFile.Parse("[\"Label Preference Text Section 7\"]\n\t\"Label Text ID 2 # 1\" = \"Red\"\n");
        var nasty = "a\"b\\c\r\n[\"Evil Section\"]\n\t\"x\" = \"y\"\u0000ü💥";
        prefs.SetString("Label Preference Text Section 7", "Label Text ID 2 # 1", nasty);
        var text = prefs.ToText();
        Assert.DoesNotContain("[\"Evil Section\"]", text);
        Assert.Equal(nasty, AePrefsFile.Parse(text).GetString("Label Preference Text Section 7", "Label Text ID 2 # 1"));
    }

    [Fact]
    public void PrefsSavesFromTwoWritersAtOnceDontCollide()
    {
        var dir = Temp();
        var path = Path.Combine(dir, "Prefs.txt");
        File.WriteAllText(path, "[\"S\"]\n\t\"k\" = \"v\"\n");
        var original = File.ReadAllText(path);
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        System.Threading.Tasks.Parallel.For(0, 40, i =>
        {
            try
            {
                var p = AePrefsFile.Parse(original);
                p.SetString("S", "k", "v" + i);
                for (var attempt = 0; ; attempt++)
                {
                    try { p.Save(path); break; }
                    catch (UnauthorizedAccessException) when (attempt < 20) { System.Threading.Thread.Sleep(5); } // the swap itself is exclusive
                    catch (IOException) when (attempt < 20) { System.Threading.Thread.Sleep(5); }
                }
            }
            catch (Exception ex) { errors.Add(ex); }
        });
        Assert.Empty(errors);
        Assert.StartsWith("v", AePrefsFile.Parse(File.ReadAllText(path)).GetString("S", "k"));
        Assert.Empty(Directory.GetFiles(dir, "*.aets-tmp")); // no temp files left behind
    }
}
