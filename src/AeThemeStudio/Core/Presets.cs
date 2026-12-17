using System;
using System.Collections.Generic;
using System.Linq;

namespace AeThemeStudio.Core;

public static class Presets
{
    /// <summary>AE's factory label colors/names. Brightness 0 is what untouched AE installs store.</summary>
    public static Theme AdobeDefault { get; } = new()
    {
        Name = "Adobe Default",
        Author = "Adobe",
        Brightness = 0,
        Labels = Labels(
            ("Red", "#B53838"), ("Yellow", "#E4D84C"), ("Aqua", "#A9CBC7"), ("Pink", "#E5BCC9"),
            ("Lavender", "#A9A9CA"), ("Peach", "#E7C19E"), ("Sea Foam", "#B3C7B3"), ("Blue", "#677DE0"),
            ("Green", "#4AA44C"), ("Purple", "#8E2C9A"), ("Orange", "#E8920D"), ("Brown", "#7F452A"),
            ("Fuchsia", "#F46DD6"), ("Cyan", "#3DA2A5"), ("Sandstone", "#A89677"), ("Dark Green", "#1E401E")),
        ThemeColorizingFlags = false,
        Interface = new InterfaceTint { Color = "#808080", Strength = 0 },
        Viewer = new ViewerColors { Background = -1, Grid = "#808080", Guide = "#00A2FF" },
    };

    /// <summary>
    /// The built-in themes, each made with care: Paper Moon (defined below), then the packs carried in the exe
    /// (art/presets/&lt;id&gt;/, see art/PACK-FORMAT.md) in the order they're meant to be seen.
    /// </summary>
    public static IReadOnlyList<Theme> All { get; } = LoadAll();

    static IReadOnlyList<Theme> LoadAll()
    {
        var themes = new List<Theme> { PaperMoon() };
        string[] order = { };
        // Only packs this build carries: the unpack folder can still hold ones from an older build.
        int Rank(string id) => Array.IndexOf(order, id) is >= 0 and var i ? i : int.MaxValue;
        var carried = typeof(Presets).Assembly.GetManifestResourceNames()
            .Select(n => n.Replace('\\', '/'))
            .Where(n => n.StartsWith(ArtResourcePrefix, StringComparison.Ordinal) && n.EndsWith("/" + ThemePack.ThemeFile, StringComparison.Ordinal))
            .Select(n => n[ArtResourcePrefix.Length..^(ThemePack.ThemeFile.Length + 1)])
            .Where(id => id != PaperMoonFolder && !id.Contains('/'))
            .OrderBy(Rank).ThenBy(id => id, StringComparer.Ordinal);
        foreach (var id in carried)
        {
            // A pack that doesn't read is left out, never fatal.
            try { themes.Add(ThemePack.Load(System.IO.Path.Combine(ArtDir, id))); }
            catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        }
        return themes;
    }

    const string PaperMoonFolder = "snow-miku";

    /// <summary>
    /// Where the presets' art is: art/presets in the repo, carried inside the app and unpacked here (once, and
    /// again whenever a newer build's art differs). A folder of the app's own, so After Effects keeps finding the
    /// pictures of an applied theme wherever the exe is moved to.
    /// </summary>
    public static string ArtDir => _artDir ??= UnpackArt();

    static string? _artDir;
    const string ArtResourcePrefix = "Presets/";

    static string UnpackArt()
    {
        var dir = System.IO.Path.Combine(AppPaths.DataDir, "presets");
        var assembly = typeof(Presets).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(ArtResourcePrefix, StringComparison.Ordinal)) continue;
            var relative = name[ArtResourcePrefix.Length..].Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (relative.Length == 0 || relative.Any(part => part is "." or "..")) continue;
            var target = System.IO.Path.Combine(new[] { dir }.Concat(relative).ToArray());
            try
            {
                using var stream = assembly.GetManifestResourceStream(name);
                if (stream == null) continue;
                // Same size isn't enough: a theme file whose colors changed keeps its length. A copy is kept only
                // when its bytes match.
                var carried = new byte[stream.Length];
                stream.ReadExactly(carried);
                if (System.IO.File.Exists(target) && new System.IO.FileInfo(target).Length == carried.Length
                    && System.IO.File.ReadAllBytes(target).AsSpan().SequenceEqual(carried)) continue;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                var temp = target + ".tmp";
                System.IO.File.WriteAllBytes(temp, carried);
                System.IO.File.Move(temp, target, overwrite: true);
            }
            // Read-only data folder, or After Effects has the picture open: keep whatever copy is there.
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        }
        return dir;
    }

    /// <summary>
    /// "Snow Miku · Paper Moon": a paper-cut winter night drawn from Snow Miku 2023's own details: the crescent
    /// moon on her broom, the gold snowflake, the pink bow. Art by art/paper-moon.jsx.
    /// Palette: night ink #161A3D, dusk #2B2F6B, periwinkle #7C86D9, lilac #B7A8EE, snow #EEF1FF,
    /// ribbon pink #F07F9A, moon gold #F3D08A.
    /// </summary>
    static Theme PaperMoon()
    {
        string Art(string file) => System.IO.Path.Combine(ArtDir, PaperMoonFolder, file);
        var theme = new Theme
        {
            Name = "Snow Miku · Paper Moon",
            PackDir = System.IO.Path.Combine(ArtDir, PaperMoonFolder),
            Author = "AE Theme Studio",
            Brightness = null,
            Interface = new InterfaceTint
            {
                Color = "#B7A8EE",
                Strength = 1,
                Palette = new InterfacePalette
                {
                    Background = "#12152F", Panel = "#1A1E42", Surface = "#252A57", TextDim = "#A3A8D4", Text = "#EDEFFF", Accent = "#B7A8EE",
                },
                Elements = new Dictionary<string, string>
                {
                    ["app-bg"] = "#12152F",
                    ["panel"] = "#1A1E42",
                    ["field"] = "#151935",
                    ["divider"] = "#343A72",
                    ["scroll-thumb"] = "#545BA0",
                    ["text"] = "#EDEFFF",
                    ["tab-text"] = "#C9CCF0",
                    ["switch-icons"] = "#B4B8E0",
                    ["keyframes"] = "#F3D08A",   // moon gold
                    ["layer-rows"] = "#222752",
                    ["track-rows"] = "#252A57",
                    ["property-rows"] = "#1F2349",
                    ["grid-lines"] = "#20244A",
                    ["work-area"] = "#3A3F86",
                    ["navigator"] = "#343A72",
                    ["playhead"] = "#F07F9A",    // ribbon pink
                    ["values"] = "#C7BCF7",      // lilac
                    ["selection"] = "#4A4FA0",
                },
                Vibrance = 0,
                TextColor = 0.6,
            },
            Labels = Labels(
                ("Ribbon", "#F07F9A"), ("Moon", "#F3D08A"), ("Hair", "#8CC8F0"), ("Lilac", "#B7A8EE"),
                ("Periwinkle", "#7C86D9"), ("Pompom", "#E4E8FF"), ("Pine", "#5FAE9A"), ("Broom", "#B5835A"),
                ("Bow Red", "#D9505F"), ("Star", "#FFE7A3"), ("Ice", "#5FA8D9"), ("Aurora", "#84DEC4"),
                ("Plum", "#8E6CC9"), ("Dusk", "#4A4FA0"), ("Blush", "#F7B6C8"), ("Ink", "#2B2F6B")),
            Expression = Expr(bg: "#1A1E42", text: "#EDEFFF", comment: "#7F86B8", keyword: "#F07F9A", str: "#F3D08A", number: "#B7A8EE",
                ident: "#8CC8F0", op: "#84DEC4", braceLight: "#FFE7A3", braceBad: "#F05653", lineNumbers: "#7F86B8", indent: "#252A57", selection: "#343A72"),
            Viewer = new ViewerColors { Background = -1, Grid = "#6F76B0", Guide = "#F07F9A" },
            Backgrounds = new PanelBackgrounds
            {
                Layers = new List<ImageLayer>
                {
                    // Drawn in this order: the first layer is at the bottom, the last on top.
                    // The night behind every panel, quiet enough to work over.
                    new() { Path = Art("wall.jpg"), Target = ImageLayer.Window, Opacity = 0.5, Blur = 2, Dim = 0.3 },
                    // Around the comp: the moon and the paper hills, open sky in the middle.
                    new() { Path = Art("viewer.jpg"), Target = ImageLayer.Viewer, Opacity = 0.85 },
                    // Miku as a paper cut-out, flying in from the right edge.
                    new() { Path = Art("miku.png"), Target = ImageLayer.Viewer, X = 0.885, Y = 0.55, Scale = 0.42, Opacity = 1 },
                    // The Timeline's own strip: the moon through its phases over the snowfield. Last, so it's on top
                    // and replaces the wallpaper there instead of mixing with it.
                    new()
                    {
                        Path = Art("timeline.jpg"), Target = ImageLayer.OnePanel, Panel = "Timeline", Role = PanelFills.BackgroundRole,
                        Opacity = 0.95,
                    },
                },
            },
            Splash = new ThemeSplash { Image = Art("splash.png"), ShadeLeft = false },
            // A music box, paper and snow (RenderSounds' Paper Moon set).
            Sounds = new ThemeSounds
            {
                RenderDone = RenderSounds.BuiltInPrefix + "music-box",
                RenderFailed = RenderSounds.BuiltInPrefix + "wind-down",
                Other = new Dictionary<string, string>
                {
                    ["snapshot"] = RenderSounds.BuiltInPrefix + "paper-snip",
                    ["roto-fg"] = RenderSounds.BuiltInPrefix + "powder",
                    ["roto-bg"] = RenderSounds.BuiltInPrefix + "powder-soft",
                    ["refine-fg"] = RenderSounds.BuiltInPrefix + "frost",
                    ["refine-bg"] = RenderSounds.BuiltInPrefix + "frost-low",
                },
            },
        };
        ColorTheory.Repair(theme);
        return theme;
    }

    static Dictionary<string, string> Expr(string bg, string text, string comment, string keyword, string str, string number, string ident,
        string op, string braceLight, string braceBad, string lineNumbers, string indent, string selection) => new()
    {
        ["background"] = bg, ["text"] = text, ["comment"] = comment, ["keyword"] = keyword,
        ["string"] = str, ["number"] = number, ["identifier"] = ident, ["operator"] = op,
        ["braceLight"] = braceLight, ["braceBad"] = braceBad, ["lineNumbers"] = lineNumbers,
        ["indentGuide"] = indent, ["selection"] = selection,
    };

    static List<LabelColor> Labels(params (string name, string color)[] labels) =>
        labels.Select(l => new LabelColor(l.name, l.color)).ToList();
}
