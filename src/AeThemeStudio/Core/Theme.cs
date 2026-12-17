using System;
using System.Collections.Generic;
using System.Linq;

namespace AeThemeStudio.Core;

/// <summary>
/// A theme. Every part is optional: a null part means "leave AE's current setting alone".
/// Serialized as JSON in %APPDATA%\AeThemeStudio\themes.
/// </summary>
public sealed class Theme
{
    public string Name { get; set; } = "Untitled";
    public string? Author { get; set; }

    /// <summary>The pack folder this theme was read from (its cover and preview are there). Not saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PackDir { get; set; }

    /// <summary>Interface brightness, 0 (darkest) to 1 (lightest).</summary>
    public double? Brightness { get; set; }

    /// <summary>Exactly 16 entries, label 1..16.</summary>
    public List<LabelColor>? Labels { get; set; }

    /// <summary>Expression editor colors keyed by <see cref="ExpressionSlot.Id"/>, values "#RRGGBB".</summary>
    public Dictionary<string, string>? Expression { get; set; }

    /// <summary>Hidden, undocumented AE debug flags (Enable_Theme_Colorizing / Enable_Theme_Color_Menu).</summary>
    public bool? ThemeColorizingFlags { get; set; }

    /// <summary>Tint for AE's panels, tabs and toolbars. Strength 0 means AE's own greys.</summary>
    public InterfaceTint? Interface { get; set; }

    /// <summary>Composition viewer settings (grid, guides, viewer background).</summary>
    public ViewerColors? Viewer { get; set; }

    /// <summary>AE interface font and text size. Applied inside AE by the interface loader.</summary>
    public UiFonts? Fonts { get; set; }

    /// <summary>Background images behind the composition viewer and the panels. Applied inside AE by the loader.</summary>
    public PanelBackgrounds? Backgrounds { get; set; }

    /// <summary>AE's loading splash. Written into AE's install when AE is closed (like the prefs).</summary>
    public ThemeSplash? Splash { get; set; }

    /// <summary>The sounds After Effects plays when a render finishes or fails (null: leave them as they are).</summary>
    public ThemeSounds? Sounds { get; set; }

    /// <summary>Theme file format. 4 = AE Theme Studio 4 (interface palette, per-element colors, viewer).</summary>
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    public const int CurrentFormatVersion = 4;

    public Theme Clone() => new()
    {
        Name = Name,
        Author = Author,
        PackDir = PackDir,
        Brightness = Brightness,
        Labels = Labels?.Select(l => new LabelColor(l.Name, l.Color)).ToList(),
        Expression = Expression == null ? null : new Dictionary<string, string>(Expression),
        ThemeColorizingFlags = ThemeColorizingFlags,
        Interface = Interface?.Clone(),
        Viewer = Viewer?.Clone(),
        Fonts = Fonts?.Clone(),
        Backgrounds = Backgrounds?.Clone(),
        Splash = Splash?.Clone(),
        Sounds = Sounds?.Clone(),
        FormatVersion = FormatVersion,
    };
}

/// <summary>The loading splash: an image, cover-fitted to AE's splash and its rounded corners.</summary>
public sealed class ThemeSplash
{
    public string Image { get; set; } = "";

    /// <summary>Darken the left side, where AE draws its loading text.</summary>
    public bool ShadeLeft { get; set; } = true;

    public ThemeSplash Clone() => (ThemeSplash)MemberwiseClone();
}

/// <summary>
/// Images drawn natively by AE, behind panel content and around the comp in the composition viewer, as a stack
/// of layers (first = bottom). The ViewerImage/PanelImage properties are the older two-image form, still read
/// from older theme files.
/// </summary>
public sealed class PanelBackgrounds
{
    public List<ImageLayer>? Layers { get; set; }

    public string? ViewerImage { get; set; }
    public double ViewerOpacity { get; set; } = 0.6;
    public string? PanelImage { get; set; }
    public double PanelOpacity { get; set; } = 0.25;

    /// <summary>How many times a second loops (animated GIFs, videos) advance in After Effects; 0 holds them still.</summary>
    public double AnimationFps { get; set; } = 12;

    /// <summary>The layers, with the older two-image form converted.</summary>
    public List<ImageLayer> AllLayers()
    {
        if (Layers is { Count: > 0 }) return Layers;
        var list = new List<ImageLayer>();
        if (!string.IsNullOrWhiteSpace(ViewerImage))
            list.Add(new ImageLayer { Path = ViewerImage, Target = ImageLayer.Viewer, Opacity = ViewerOpacity });
        if (!string.IsNullOrWhiteSpace(PanelImage))
            list.Add(new ImageLayer { Path = PanelImage, Target = ImageLayer.EachPanel, Opacity = PanelOpacity });
        return list;
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => AllLayers().Count == 0;

    public PanelBackgrounds Clone() => new()
    {
        Layers = Layers?.Select(l => l.Clone()).ToList(),
        ViewerImage = ViewerImage, ViewerOpacity = ViewerOpacity, PanelImage = PanelImage, PanelOpacity = PanelOpacity,
        AnimationFps = AnimationFps,
    };
}

/// <summary>
/// One background image. Position is the image center as a fraction of the target area (0.5, 0.5 = middle);
/// Scale 1 = the image just covers the area; Rotation in degrees, clockwise.
/// </summary>
public sealed class ImageLayer
{
    /// <summary>One image across the whole AE window: every panel and the comp viewer show their part of it.</summary>
    public const string Window = "window";
    /// <summary>Fitted into every panel separately.</summary>
    public const string EachPanel = "each";
    /// <summary>Only panels whose name contains <see cref="Panel"/>.</summary>
    public const string OnePanel = "panel";
    /// <summary>The composition viewer, around the comp.</summary>
    public const string Viewer = "viewer";

    public string Path { get; set; } = "";
    public string Target { get; set; } = Window;
    public string? Panel { get; set; }
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public double Scale { get; set; } = 1;
    public double Rotation { get; set; }
    public double Opacity { get; set; } = 0.5;

    /// <summary>Frosted-glass blur, in pixels of a 1920-wide image (0 = sharp).</summary>
    public double Blur { get; set; }

    /// <summary>0..1: darkens the image (keeps text over busy art readable).</summary>
    public double Dim { get; set; }

    /// <summary>Kept in the theme but not sent to After Effects (the layout editor's eye toggle).</summary>
    public bool Hidden { get; set; }

    /// <summary>Can't be picked or moved on the layout editor's canvas.</summary>
    public bool Locked { get; set; }

    /// <summary>What the layer is for, to the editor: null for a free image, or <see cref="PanelFills.BackgroundRole"/>
    /// for a panel's background (its color, gradient or picture). After Effects draws both the same way.</summary>
    public string? Role { get; set; }

    public ImageLayer Clone() => (ImageLayer)MemberwiseClone();

    /// <summary>The native library's form: "path|target|panel|x|y|scale|rotation|opacity".</summary>
    public string ToSpec()
    {
        static string N(double v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
        // Every number finite and in a sane range, every text without separators or control characters: the native
        // library inside After Effects reads this.
        static double F(double v, double fallback, double min, double max) => double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
        static string Clean(string? s) => new string((s ?? "").Where(c => c != '|' && !char.IsControl(c)).ToArray()).Trim();
        var target = Target is Window or EachPanel or OnePanel or Viewer ? Target : Window;
        return $"{Clean(Path)}|{target}|{Clean(Panel)}|{N(F(X, 0.5, -10, 10))}|{N(F(Y, 0.5, -10, 10))}|{N(F(Scale, 1, 0.05, 10))}|{N(F(Rotation, 0, -3600, 3600))}|{N(F(Opacity, 0.5, 0, 1))}";
    }

    public static ImageLayer? FromSpec(string spec)
    {
        var f = spec.Split('|');
        if (f.Length != 8 || string.IsNullOrWhiteSpace(f[0])) return null;
        static double D(string s, double fallback) =>
            double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
        return new ImageLayer
        {
            Path = f[0], Target = f[1], Panel = f[2].Length > 0 ? f[2] : null,
            X = D(f[3], 0.5), Y = D(f[4], 0.5), Scale = D(f[5], 1), Rotation = D(f[6], 0), Opacity = D(f[7], 0.5),
        };
    }
}

/// <summary>AE's interface font. An empty family keeps AE's own (Adobe Clean); Scale multiplies text size (0.8–1.3).</summary>
public sealed class UiFonts
{
    public string Family { get; set; } = "";
    public double Scale { get; set; } = 1.0;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsDefault => string.IsNullOrWhiteSpace(Family) && Math.Abs(Scale - 1.0) < 0.001;

    public UiFonts Clone() => (UiFonts)MemberwiseClone();
}

/// <summary>Composition/Layer/Footage viewer colors that AE keeps in its prefs.</summary>
public sealed class ViewerColors
{
    /// <summary>Grid color, "#RRGGBB" (Pref_GRID_COLOR).</summary>
    public string? Grid { get; set; }

    /// <summary>Guide color, "#RRGGBB" (Pref_GUIDE_COLOR).</summary>
    public string? Guide { get; set; }

    /// <summary>Viewer background preset (Current Panel Back Color): -1 default, 0 black … 4 white.</summary>
    public int? Background { get; set; }

    public static readonly IReadOnlyList<(int value, string name)> Backgrounds = new[]
    {
        (-1, "AE default"), (0, "Black"), (1, "Dark gray"), (2, "Medium gray"), (3, "Light gray"), (4, "White"),
    };

    public ViewerColors Clone() => (ViewerColors)MemberwiseClone();
}

public sealed class LabelColor
{
    public LabelColor() { }

    public LabelColor(string name, string color)
    {
        Name = name;
        Color = color;
    }

    public string Name { get; set; } = "";
    public string Color { get; set; } = "#808080";
}

/// <summary>An expression editor color and the prefs key prefix AE stores it under (R/G/B suffixes appended).</summary>
public sealed record ExpressionSlot(string Id, string Label, string PrefsKey)
{
    public static readonly IReadOnlyList<ExpressionSlot> All = new[]
    {
        new ExpressionSlot("background", "Background", "Theme - Color - Background"),
        new ExpressionSlot("text", "Default text", "Theme - Color - Default"),
        new ExpressionSlot("comment", "Comments", "Syntax Highlighting - Color - Comment"),
        new ExpressionSlot("keyword", "Keywords", "Syntax Highlighting - Color - Keyword"),
        new ExpressionSlot("string", "Strings", "Syntax Highlighting - Color - String"),
        new ExpressionSlot("number", "Numbers", "Syntax Highlighting - Color - Number"),
        new ExpressionSlot("identifier", "Identifiers", "Syntax Highlighting - Color - Identifier"),
        new ExpressionSlot("operator", "Operators", "Syntax Highlighting - Color - Operator"),
        new ExpressionSlot("braceLight", "Matching brace", "Syntax Highlighting - Color - BraceLight"),
        new ExpressionSlot("braceBad", "Unmatched brace", "Syntax Highlighting - Color - BraceBad"),
        new ExpressionSlot("lineNumbers", "Line numbers", "Syntax Highlighting - Color - LineNumbers"),
        new ExpressionSlot("indentGuide", "Indent guides", "Syntax Highlighting - Color - IndentGuide"),
        new ExpressionSlot("selection", "Selection", "Syntax Highlighting - Color - Selection Back"),
    };
}
