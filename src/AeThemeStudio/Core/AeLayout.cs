using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace AeThemeStudio.Core;

/// <summary>A rectangle in After Effects window pixels.</summary>
public readonly record struct Box(double X, double Y, double W, double H)
{
    public double Right => X + W;
    public double Bottom => Y + H;
    public double CenterX => X + W / 2;
    public double CenterY => Y + H / 2;
    public bool Contains(double px, double py) => px >= X && px <= Right && py >= Y && py <= Bottom;
}

/// <summary>A panel's content area (below its tab row) and its active tab name.</summary>
public sealed record PanelArea(string Name, Box Bounds);

/// <summary>Where an image layer lands: its center, size and rotation (degrees, clockwise) in window pixels.</summary>
public readonly record struct Placement(double CenterX, double CenterY, double Width, double Height, double Rotation)
{
    /// <summary>The axis-aligned box around the rotated image.</summary>
    public Box Bounds
    {
        get
        {
            var a = Rotation * Math.PI / 180;
            var (c, s) = (Math.Abs(Math.Cos(a)), Math.Abs(Math.Sin(a)));
            var w = Width * c + Height * s;
            var h = Width * s + Height * c;
            return new Box(CenterX - w / 2, CenterY - h / 2, w, h);
        }
    }

    /// <summary>A window point in the image's own frame: (0,0) top-left, (1,1) bottom-right; outside = beyond 0..1.</summary>
    public (double u, double v) ToImage(double px, double py)
    {
        var a = -Rotation * Math.PI / 180;
        var (dx, dy) = (px - CenterX, py - CenterY);
        var x = dx * Math.Cos(a) - dy * Math.Sin(a);
        var y = dx * Math.Sin(a) + dy * Math.Cos(a);
        return (x / Width + 0.5, y / Height + 0.5);
    }
}

/// <summary>
/// After Effects' workspace as image layers see it: the window, each panel's content area and the composition
/// viewer. Measured from the running AE (the interface library's panels() export), or a standard layout.
/// Placement follows the native library exactly: the image is scaled to just cover its area, times the layer's
/// scale, centered at (x, y) fractions of the area, then rotated about its center.
/// </summary>
public sealed class AeLayout
{
    public Box Window { get; init; }
    public IReadOnlyList<PanelArea> Panels { get; init; } = Array.Empty<PanelArea>();

    /// <summary>The composition viewer's pasteboard (inside the Composition panel, between its tab row and bottom bar).</summary>
    public Box Viewer { get; init; }

    /// <summary>True when read from the running AE.</summary>
    public bool Measured { get; init; }

    /// <summary>Where the layout's 0,0 sits in AE's top-level window (to crop a screenshot of it).</summary>
    public double OriginX { get; init; }
    public double OriginY { get; init; }

    public const string CompositionPanel = "Composition";

    /// <summary>A typical AE 2026 workspace at 2504×1309 (the default "Standard" arrangement).</summary>
    public static AeLayout Standard { get; } = FromPanelsJson("""
        [{"title":"Project","x":10,"y":117,"w":271,"h":863},
         {"title":"Effects & Presets","x":10,"y":1009,"w":271,"h":329},
         {"title":"Effect Controls","x":287,"y":117,"w":520,"h":462},
         {"title":"Character","x":287,"y":608,"w":520,"h":245},
         {"title":"Composition","x":813,"y":117,"w":1220,"h":736},
         {"title":"Properties","x":2039,"y":117,"w":471,"h":321},
         {"title":"Info","x":2039,"y":467,"w":471,"h":251},
         {"title":"Audio","x":2039,"y":747,"w":471,"h":106},
         {"title":"Timeline","x":287,"y":882,"w":1747,"h":456},
         {"title":"Align","x":2040,"y":882,"w":470,"h":456},
         {"title":"Workspaces","x":16,"y":51,"w":2496,"h":40}]
        """, measured: false)!;

    /// <summary>
    /// Reads the panels() export. Each panel reports twice (its frame with the tab row, then its content area);
    /// the content area is kept. A panel with no tab name ("(none)") is the Timeline with no comp open.
    /// </summary>
    public static AeLayout? FromPanelsJson(string json, bool measured = true)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            // The Timeline's tab carries the open comp's name; the library flags it ("timeline": true).
            var raw = doc.RootElement.EnumerateArray().Select(e => (
                Name: e.TryGetProperty("timeline", out var tl) && tl.ValueKind == JsonValueKind.True ? "Timeline"
                    : e.GetProperty("title").GetString() is { } title ? (title == "(none)" ? "Timeline" : title) : "",
                Box: new Box(e.GetProperty("x").GetDouble(), e.GetProperty("y").GetDouble(), e.GetProperty("w").GetDouble(), e.GetProperty("h").GetDouble())))
                .Where(p => p.Box.W > 4 && p.Box.H > 4).ToList();
            if (raw.Count == 0) return null;

            // After Effects reports a panel several times over: its frame (tabs and all), its body under the tabs,
            // and controls inside the body. A panel here is its body: for each frame (a box no other box of the same
            // name contains), the biggest box of that name inside it, or the frame itself when that's all there is.
            // Boxes without a name are controls, not panels (the Timeline with no comp open is "(none)", named above).
            raw = raw.GroupBy(p => (p.Name, p.Box)).Select(g => g.First()).Where(p => p.Name.Length > 0).ToList();
            if (raw.Count == 0) return null;
            var frames = raw.Where(p => !raw.Any(q => q.Name == p.Name && q.Box != p.Box && Inside(p.Box, q.Box))).ToList();
            var panels = frames.Select(f => raw.Where(q => q.Name == f.Name && q.Box != f.Box && Inside(q.Box, f.Box))
                    .OrderByDescending(q => q.Box.W * q.Box.H).Select(q => (Name: q.Name, Box: q.Box)).DefaultIfEmpty((Name: f.Name, Box: f.Box)).First())
                .Select(p => new PanelArea(p.Name, p.Box)).ToList();

            // The window's client area: AE's main window minus its 8 px resize border and the title bar.
            var right = raw.Max(p => p.Box.Right);
            var bottom = raw.Max(p => p.Box.Bottom);
            var left = Math.Max(0, Math.Min(8, raw.Min(p => p.Box.X))); // panels touch the 8 px border
            var top = Math.Max(0, Math.Min(31, raw.Min(p => p.Box.Y) - 20));
            var window = new Box(left, top, right - left, bottom - top);

            var comp = panels.FirstOrDefault(p => p.Name.StartsWith(CompositionPanel, StringComparison.OrdinalIgnoreCase))?.Bounds
                       ?? panels.OrderByDescending(p => p.Bounds.W * p.Bounds.H).First().Bounds;
            var viewer = new Box(comp.X, comp.Y + 30, comp.W, Math.Max(40, comp.H - 58));

            // Normalize so the window's client area starts at 0,0.
            Box Shift(Box b) => b with { X = b.X - window.X, Y = b.Y - window.Y };
            return new AeLayout
            {
                Window = new Box(0, 0, window.W, window.H),
                Panels = panels.Select(p => p with { Bounds = Shift(p.Bounds) }).ToList(),
                Viewer = Shift(viewer),
                Measured = measured,
                OriginX = window.X,
                OriginY = window.Y,
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    static bool Inside(Box inner, Box outer) =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

    /// <summary>Panels an image layer can be drawn in (the Composition panel's chrome excluded: its middle is the viewer).</summary>
    public IEnumerable<PanelArea> DrawablePanels =>
        Panels.Where(p => !p.Name.StartsWith(CompositionPanel, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The areas a layer is placed in: one area for the window and the viewer, one per panel for "each" and
    /// "panel" (an image is fitted to each panel separately).
    /// </summary>
    public IReadOnlyList<Box> AreasFor(string target, string? panel) => target switch
    {
        ImageLayer.Viewer => new[] { Viewer },
        ImageLayer.EachPanel => DrawablePanels.Select(p => p.Bounds).ToList(),
        ImageLayer.OnePanel => PanelsNamed(panel).Select(p => p.Bounds).ToList(),
        _ => new[] { Window },
    };

    /// <summary>
    /// Where a layer is visible: a window-wide image shows only where panels and the viewer paint their
    /// backgrounds; other targets show inside their own area.
    /// </summary>
    public IReadOnlyList<Box> VisibleFor(string target, string? panel) => target == ImageLayer.Window || string.IsNullOrEmpty(target)
        ? DrawablePanels.Select(p => p.Bounds).Append(Viewer).ToList()
        : AreasFor(target, panel);

    /// <summary>Panels whose tab name contains <paramref name="name"/> (case-insensitive), like the native library.</summary>
    public IEnumerable<PanelArea> PanelsNamed(string? name) => string.IsNullOrWhiteSpace(name)
        ? Enumerable.Empty<PanelArea>()
        : DrawablePanels.Where(p => p.Name.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The panel (or viewer) under a point, for dropping images and the status bar.</summary>
    public (string target, string? panel, Box area) HitArea(double x, double y)
    {
        if (Viewer.Contains(x, y)) return (ImageLayer.Viewer, null, Viewer);
        foreach (var p in DrawablePanels)
            if (p.Bounds.Contains(x, y)) return (ImageLayer.OnePanel, p.Name, p.Bounds);
        return (ImageLayer.Window, null, Window);
    }

    /// <summary>The native placement of an image of <paramref name="imageW"/>×<paramref name="imageH"/> pixels in an area.</summary>
    public static Placement Place(Box area, double imageW, double imageH, double x, double y, double scale, double rotation)
    {
        imageW = Math.Max(1, imageW);
        imageH = Math.Max(1, imageH);
        var k = CoverScale(area, imageW, imageH) * Math.Max(scale, 0.01);
        return new Placement(area.X + x * area.W, area.Y + y * area.H, imageW * k, imageH * k, rotation);
    }

    /// <summary>Image pixels → area pixels at layer scale 1 (the image just covers the area).</summary>
    public static double CoverScale(Box area, double imageW, double imageH) => Math.Max(area.W / Math.Max(1, imageW), area.H / Math.Max(1, imageH));

    /// <summary>The layer scale at which the whole image fits inside the area.</summary>
    public static double FitScale(Box area, double imageW, double imageH) =>
        Math.Min(area.W / Math.Max(1, imageW), area.H / Math.Max(1, imageH)) / CoverScale(area, imageW, imageH);

    /// <summary>The layer scale at which the image shows at its own pixel size.</summary>
    public static double PixelScale(Box area, double imageW, double imageH) => 1 / CoverScale(area, imageW, imageH);

    /// <summary>
    /// The layer position that puts the image's (rotated) bounding box against an edge of the area:
    /// h/v = 0 (left/top), 0.5 (center), 1 (right/bottom).
    /// </summary>
    public static (double x, double y) Align(Box area, Placement placed, double h, double v)
    {
        var b = placed.Bounds;
        double Pos(double t, double size, double areaSize) => t switch
        {
            <= 0 => size / 2 / areaSize,
            >= 1 => 1 - size / 2 / areaSize,
            _ => 0.5,
        };
        return (Pos(h, b.W, area.W), Pos(v, b.H, area.H));
    }
}
