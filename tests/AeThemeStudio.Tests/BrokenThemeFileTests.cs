using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Threading;
using AeThemeStudio.Core;
using AeThemeStudio.ViewModels;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>
/// Theme files get hand-edited, half-downloaded and shared. This breaks every field of a complete theme file in
/// every simple way (missing, null, the wrong kind of value, absurd numbers, junk text) and checks that each broken
/// file is either refused cleanly or can still be listed, opened in the editor and sent on, without the app
/// falling over. One bad file in My themes must never stop the app from starting.
/// </summary>
public sealed class BrokenThemeFileTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "aets-broken-" + Guid.NewGuid().ToString("N")[..8]);

    public BrokenThemeFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A theme with every part filled in, so every field can be broken.</summary>
    static string CompleteThemeJson()
    {
        var t = Presets.All[0].Clone();
        t.Author = "Someone";
        t.Brightness = 0.3;
        t.ThemeColorizingFlags = true;
        t.Fonts = new UiFonts { Family = "Arial", Scale = 1.1 };
        t.Splash = new ThemeSplash { Image = @"C:\pictures\splash.png", ShadeLeft = true };
        t.Sounds = new ThemeSounds
        {
            RenderDone = "builtin:chime", RenderFailed = @"C:\sounds\fail.wav",
            Other = new Dictionary<string, string> { [RenderSounds.Slots[2].Id] = "builtin:tick" },
        };
        t.Viewer = new ViewerColors { Grid = "#112233", Guide = "#445566", Background = 1 };
        t.Interface ??= new InterfaceTint();
        t.Interface.Elements = new Dictionary<string, string> { [InterfaceElements.All[0].Id] = "#123456" };
        t.Interface.TextHue = "#FF00FF";
        t.Backgrounds = new PanelBackgrounds
        {
            ViewerImage = @"C:\pictures\viewer.png", PanelImage = @"C:\pictures\panel.png",
            Layers = new List<ImageLayer>
            {
                new() { Path = @"C:\pictures\a.png", Target = ImageLayer.OnePanel, Panel = "Timeline", Role = PanelFills.BackgroundRole, Blur = 4, Dim = 0.2 },
                new() { Path = @"C:\pictures\b.gif", Target = ImageLayer.Viewer, Hidden = true, Locked = true },
            },
        };
        return ThemeLibrary.Fingerprint(t);
    }

    static readonly string[] Replacements =
    {
        "null", "\"banana\"", "\"\"", "\"   \"", "12345", "-1", "0", "1e300", "-1e300", "0.5", "true", "[]", "{}", "[null]", "[[]]",
        "{\"x\":null}", "\"#GGGGGG\"", "\"#FFF\"", "\"C:\\\\\"", "\"CON\"", "\"a|b\\r\\nc=d\"",
    };

    /// <summary>The complete theme with one field replaced or removed, once for every field and every replacement.</summary>
    static IEnumerable<(string what, string json)> Mutations()
    {
        var baseJson = CompleteThemeJson();
        var paths = new List<object[]>();
        void Walk(JsonNode? n, object[] path)
        {
            if (path.Length > 0) paths.Add(path);
            if (n is JsonObject o) foreach (var kv in o.ToList()) Walk(kv.Value, path.Append(kv.Key).ToArray());
            else if (n is JsonArray a) for (var i = 0; i < Math.Min(a.Count, 2); i++) Walk(a[i], path.Append((object)i).ToArray());
        }
        Walk(JsonNode.Parse(baseJson), Array.Empty<object>());
        var longText = "\"" + new string('x', 70_000) + "\"";

        foreach (var path in paths)
        {
            var where = string.Join(".", path);
            foreach (var value in Replacements.Append(longText))
            {
                var root = JsonNode.Parse(baseJson)!;
                var parent = path[..^1].Aggregate(root, (n, step) => step is string k ? n[k]! : n[(int)step]!);
                var node = JsonNode.Parse(value);
                if (path[^1] is string key) parent[key] = node; else parent[(int)path[^1]] = node;
                yield return ($"{where} = {(value.Length > 40 ? "(70,000 characters)" : value)}", root.ToJsonString());
            }
            {
                var root = JsonNode.Parse(baseJson)!;
                var parent = path[..^1].Aggregate(root, (n, step) => step is string k ? n[k]! : n[(int)step]!);
                if (path[^1] is string key) parent.AsObject().Remove(key); else parent.AsArray().RemoveAt((int)path[^1]);
                yield return ($"{where} removed", root.ToJsonString());
            }
        }
    }

    static bool Refusal(Exception ex) => ex is JsonException or InvalidDataException or IOException or NotSupportedException;

    [Fact]
    public void ABrokenFieldIsRefusedOrCleanedNeverACrash()
    {
        var failures = new List<string>();
        var read = 0;
        OnSta(() =>
        {
            var current = Presets.AdobeDefault;
            var n = 0;
            foreach (var (what, json) in Mutations())
            {
                var file = Path.Combine(_dir, $"m{n++}{ThemeLibrary.Extension}");
                File.WriteAllText(file, json);
                var step = "read";
                try
                {
                    Theme theme;
                    try { theme = ThemeLibrary.Read(file); }
                    catch (Exception ex) when (Refusal(ex)) { continue; }
                    finally { File.Delete(file); }
                    read++;

                    step = "copy"; _ = theme.Clone(); _ = ThemeLibrary.Fingerprint(theme);
                    step = "save again"; ThemeLibrary.Write(theme.Clone(), file); _ = ThemeLibrary.Read(file); File.Delete(file);
                    step = "card"; var entry = new ThemeEntry(theme, ThemeKind.User, file);
                    _ = entry.Name; _ = entry.Detail; _ = entry.Swatches; _ = entry.Assets; _ = entry.HasCover;
                    step = "open in the editor"; var editor = new EditorState(); editor.Load(theme, current);
                    step = "save from the editor"; var saved = editor.ToTheme(); ThemeLibrary.Write(saved, file); File.Delete(file);
                    step = "send to After Effects";
                    _ = InterfaceTintService.BuildConfig(theme.Interface, theme.Fonts, theme.Backgrounds ?? new PanelBackgrounds(), @"C:\x\AeInterfaceTint-0123456789.dll", l => l.Path);
                    _ = RenderSounds.Count(theme.Sounds);
                }
                catch (Exception ex)
                {
                    failures.Add($"{what}: {step} threw {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
                }
            }
        });
        Assert.True(read > 200, $"only {read} broken files were readable: the test isn't reaching the code after reading");
        Assert.True(failures.Count == 0, $"{failures.Count} broken files crashed:\n" + string.Join("\n", failures.Take(60)));
    }

    [Fact]
    public void BrokenFilesInMyThemesAreSkippedWhenListing()
    {
        var n = 0;
        foreach (var (_, json) in Mutations())
            if (n++ % 7 == 0) File.WriteAllText(Path.Combine(_dir, $"m{n}{ThemeLibrary.Extension}"), json);
        var listed = new ThemeLibrary(_dir).List();   // must not throw, whatever is in the folder
        Assert.NotEmpty(listed);
    }

    [Fact]
    public void EveryBrokenThemeThatReadsAppliesToRealPreferencesWithoutDamagingThem()
    {
        // This machine's real After Effects preferences, copied aside (nothing here touches the real ones).
        var real = AeInstallation.Discover().FirstOrDefault();
        if (real == null) return;
        var prefsDir = Path.Combine(_dir, "prefs");
        Directory.CreateDirectory(prefsDir);
        foreach (var f in real.ManagedFiles)
            if (File.Exists(f)) File.Copy(f, Path.Combine(prefsDir, Path.GetFileName(f)));
        var ae = real with { PrefsDir = prefsDir };
        var service = new ThemeService(Path.Combine(_dir, "backups"));
        var untouchedLines = File.ReadAllLines(ae.MainPrefs).Length;

        var failures = new List<string>();
        int n = 0, applied = 0;
        foreach (var (what, json) in Mutations())
        {
            if (n++ % 4 != 0) continue;   // every fourth broken file: a few hundred applies
            var file = Path.Combine(_dir, "apply" + ThemeLibrary.Extension);
            File.WriteAllText(file, json);
            Theme theme;
            try { theme = ThemeLibrary.Read(file); }
            catch (Exception ex) when (Refusal(ex)) { continue; }
            try
            {
                service.Apply(ae, theme, checkAeRunning: false);
                applied++;
                // What After Effects will read next time still parses, and reads back as a whole theme.
                var main = AePrefsFile.Load(ae.MainPrefs);
                var general = AePrefsFile.Load(ae.GeneralPrefs);
                Assert.True(main.ToText().Length > 1000 && general.ToText().Length > 1000);
                var back = service.ReadCurrent(ae);
                Assert.Equal(ThemeService.LabelCount, back.Labels!.Count);
                Assert.All(back.Labels, l => Assert.True(ColorUtil.TryParseHex(l.Color, out _, out _, out _)));
            }
            catch (Exception ex)
            {
                failures.Add($"{what}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
            }
            // Keep the backup folder from growing without end during the test.
            var backups = Path.Combine(_dir, "backups");
            if (applied % 40 == 0 && Directory.Exists(backups)) Directory.Delete(backups, recursive: true);
        }
        Assert.True(applied > 100, $"only {applied} broken themes were applied");
        Assert.True(failures.Count == 0, $"{failures.Count} broken themes failed to apply cleanly:\n" + string.Join("\n", failures.Take(40)));
        // Themes change values; they never add or remove whole stretches of the file.
        Assert.InRange(File.ReadAllLines(ae.MainPrefs).Length, untouchedLines - 60, untouchedLines + 60);
    }

    static void OnSta(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
