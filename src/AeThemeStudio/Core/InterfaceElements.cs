using System;
using System.Collections.Generic;
using System.Linq;

namespace AeThemeStudio.Core;

/// <summary>
/// The individual AE interface elements a theme can color. Each one is identified by the exact color AE draws
/// it with (measured on AE 2026, Darkest theme, by flashing each color and seeing what changed). The native
/// library replaces exactly those colors, so one element can be changed without touching the others.
/// On another AE build or theme brightness the exact colors may differ; the palette gradient still applies.
/// </summary>
public static class InterfaceElements
{
    public sealed record Element(string Id, string Group, string Name, string[] AeColors, Func<InterfacePalette, string> Default);

    public static readonly IReadOnlyList<string> Groups = new[] { "Panels", "Text & icons", "Timeline", "Accent" };

    public static readonly IReadOnlyList<Element> All = new Element[]
    {
        new("app-bg", "Panels", "App background (gaps)", new[] { "1D1D1DFF" }, p => p.Background),
        new("panel", "Panels", "Panel background", new[] { "323232FF" }, p => p.Panel),
        new("field", "Panels", "Fields, dropdowns & list lines", new[] { "262626FF" }, p => Mix(p.Background, p.Panel, 0.5)),
        new("divider", "Panels", "Dividers & scrollbar tracks", new[] { "545454FF" }, p => Mix(p.Surface, p.TextDim, 0.35)),
        new("scroll-thumb", "Panels", "Scrollbar thumbs", new[] { "909090FF" }, p => p.TextDim),

        new("text", "Text & icons", "Text", new[] { "EBEBEBFF" }, p => p.Text),
        new("tab-text", "Text & icons", "Tab labels & toolbar icons", new[] { "D1D1D1FF" }, p => Mix(p.Text, p.TextDim, 0.25)),
        new("switch-icons", "Text & icons", "Layer switch icons", new[] { "B2B2B2FF" }, p => Mix(p.Text, p.TextDim, 0.5)),
        new("keyframes", "Text & icons", "Keyframes & inactive icons", new[] { "707070FF" }, p => Mix(p.TextDim, p.Surface, 0.2)),

        new("layer-rows", "Timeline", "Layer list rows", new[] { "3F3F3FFF" }, p => p.Surface),
        new("track-rows", "Timeline", "Layer track rows", new[] { "434343FF" }, p => Mix(p.Surface, p.TextDim, 0.08)),
        new("property-rows", "Timeline", "Property rows", new[] { "393939FF" }, p => Mix(p.Panel, p.Surface, 0.6)),
        new("grid-lines", "Timeline", "Grid lines", new[] { "383838FF" }, p => Mix(p.Panel, p.Surface, 0.5)),
        new("work-area", "Timeline", "Work area bar", new[] { "4D4D4DFF" }, p => Mix(p.Surface, p.TextDim, 0.25)),
        new("navigator", "Timeline", "Time navigator", new[] { "595959FF" }, p => Mix(p.Surface, p.TextDim, 0.4)),
        new("playhead", "Timeline", "Playhead & markers", new[] { "54A3F6FF" }, p => p.Accent),

        new("values", "Accent", "Values (blue numbers)", new[] { "72B7F9FF", "72B7F91A" }, p => Mix(p.Accent, "#FFFFFF", 0.2)),
        new("selection", "Accent", "Selection highlight", new[] { "096FD1FF", "0367E0FF" }, p => Mix(p.Accent, "#000000", 0.2)),
    };

    public static Element? Find(string id) => All.FirstOrDefault(e => e.Id == id);

    /// <summary>The element's color in this theme: the custom value if set, else derived from the palette.</summary>
    public static string ColorFor(Element element, InterfaceTint tint) =>
        tint.Elements?.GetValueOrDefault(element.Id) is { } custom && ColorUtil.Normalize(custom) is { } hex
            ? hex
            : tint.Palette != null ? element.Default(tint.Palette) : AeColorHex(element.AeColors[0]);

    /// <summary>
    /// The native override table ("RRGGBBAA=RRGGBB;…"). With a palette every element is listed (so each lands on
    /// its intended color); in tint mode only elements the user customized. Blended by strength like the palette.
    /// </summary>
    public static string BuildOverrides(InterfaceTint tint)
    {
        tint = tint.Effective();
        if (tint.Strength <= 0) return "";
        var parts = new List<string>();
        foreach (var element in All)
        {
            var custom = tint.Elements?.ContainsKey(element.Id) == true;
            if (tint.Palette == null && !custom) continue;
            var target = ColorUtil.ParseHex(ColorFor(element, tint));
            foreach (var key in element.AeColors)
            {
                var original = ColorUtil.ParseHex(AeColorHex(key));
                var blended = (Blend(original.r, target.r, tint.Strength), Blend(original.g, target.g, tint.Strength), Blend(original.b, target.b, tint.Strength));
                parts.Add($"{key}={blended.Item1:X2}{blended.Item2:X2}{blended.Item3:X2}");
            }
        }
        return string.Join(";", parts);
    }

    /// <summary>Looks up the override for an exact AE color (for previews); null if none.</summary>
    public static (byte r, byte g, byte b)? Override(InterfaceTint tint, byte r, byte g, byte b)
    {
        tint = tint.Effective();
        var key = $"{r:X2}{g:X2}{b:X2}FF";
        var element = All.FirstOrDefault(e => e.AeColors.Contains(key));
        if (element == null || tint.Strength <= 0) return null;
        if (tint.Palette == null && tint.Elements?.ContainsKey(element.Id) != true) return null;
        var target = ColorUtil.ParseHex(ColorFor(element, tint));
        return (Blend(r, target.r, tint.Strength), Blend(g, target.g, tint.Strength), Blend(b, target.b, tint.Strength));
    }

    static byte Blend(byte from, byte to, double t) => (byte)Math.Round(from + (to - from) * Math.Clamp(t, 0, 1));

    static string AeColorHex(string key) => "#" + key[..6];

    static string Mix(string a, string b, double t)
    {
        var (ar, ag, ab) = ColorUtil.ParseHex(a);
        var (br, bg, bb) = ColorUtil.ParseHex(b);
        return ColorUtil.ToHex(Blend(ar, br, t), Blend(ag, bg, t), Blend(ab, bb, t));
    }
}
