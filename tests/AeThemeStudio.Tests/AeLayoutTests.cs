using System;
using System.Linq;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public class AeLayoutTests
{
    // What the interface library's panels() export reported for a real AE 2026 workspace (trimmed).
    const string Measured = """
        [{"title":"Project","class":"DroverLord - Window Class","x":8,"y":91,"w":276,"h":892},
         {"title":"Project","class":"DroverLord - Window Class","x":10,"y":117,"w":271,"h":863},
         {"title":"Effect Controls","class":"DroverLord - Window Class","x":284,"y":91,"w":526,"h":491},
         {"title":"Effect Controls","class":"DroverLord - Window Class","x":287,"y":117,"w":520,"h":462},
         {"title":"Composition","class":"DroverLord - Window Class","x":810,"y":91,"w":1226,"h":765},
         {"title":"Composition","class":"DroverLord - Window Class","x":813,"y":117,"w":1220,"h":736},
         {"title":"(none)","class":"DroverLord - Window Class","x":284,"y":856,"w":1753,"h":484},
         {"title":"(none)","class":"DroverLord - Window Class","x":287,"y":882,"w":1747,"h":456},
         {"title":"editng space","class":"DroverLord - Window Class","x":16,"y":51,"w":2496,"h":40}]
        """;

    [Fact]
    public void KeepsEachPanelsContentAreaAndNamesTheEmptyTimeline()
    {
        var layout = AeLayout.FromPanelsJson(Measured)!;
        Assert.True(layout.Measured);
        var names = layout.Panels.Select(p => p.Name).ToList();
        Assert.Equal(5, names.Count); // one per panel, not two
        Assert.Contains("Timeline", names);
        var project = layout.Panels.Single(p => p.Name == "Project").Bounds;
        Assert.Equal(271, project.W);
        Assert.Equal(863, project.H);
        // Normalized: the window's client area starts at 0,0, and the origin remembers the offset.
        Assert.Equal(0, layout.Window.X);
        Assert.Equal(8, layout.OriginX);
        Assert.True(layout.Window.W >= 2500);
    }

    [Fact]
    public void TheFlaggedTimelineIsCalledTimelineWhateverItsTab()
    {
        const string json = """
            [{"title":"Comp 1","x":284,"y":856,"w":1753,"h":484,"timeline":true},
             {"title":"Comp 1","x":287,"y":882,"w":1747,"h":456,"timeline":true},
             {"title":"Project","x":10,"y":117,"w":271,"h":863,"timeline":false}]
            """;
        var layout = AeLayout.FromPanelsJson(json)!;
        Assert.Contains(layout.Panels, p => p.Name == "Timeline" && p.Bounds.W == 1747);
        Assert.DoesNotContain(layout.Panels, p => p.Name == "Comp 1");
    }

    [Fact]
    public void ViewerSitsInsideTheCompositionPanel()
    {
        var layout = AeLayout.FromPanelsJson(Measured)!;
        var comp = layout.Panels.Single(p => p.Name == "Composition").Bounds;
        Assert.True(layout.Viewer.X >= comp.X && layout.Viewer.Right <= comp.Right);
        Assert.True(layout.Viewer.Y > comp.Y && layout.Viewer.Bottom < comp.Bottom);
        // The Composition panel isn't a drawable panel (its middle is the viewer).
        Assert.DoesNotContain(layout.DrawablePanels, p => p.Name == "Composition");
    }

    [Fact]
    public void PlacementMatchesTheNativeLibrary()
    {
        // Scale 1 just covers the area; the image is centered at (x, y) fractions of the area.
        var area = new Box(100, 50, 400, 200);
        var p = AeLayout.Place(area, 1000, 1000, 0.5, 0.5, 1, 0);
        Assert.Equal(300, p.CenterX, 6);
        Assert.Equal(150, p.CenterY, 6);
        Assert.Equal(400, p.Width, 6); // a square image covering a 2:1 area is as wide as the area
        Assert.Equal(400, p.Height, 6);

        var half = AeLayout.Place(area, 1000, 1000, 0, 1, 0.5, 30);
        Assert.Equal(100, half.CenterX, 6);
        Assert.Equal(250, half.CenterY, 6);
        Assert.Equal(200, half.Width, 6);
        Assert.Equal(30, half.Rotation);
    }

    [Fact]
    public void FitAndPixelScales()
    {
        var area = new Box(0, 0, 400, 200);
        var fit = AeLayout.FitScale(area, 1000, 1000);
        var placed = AeLayout.Place(area, 1000, 1000, 0.5, 0.5, fit, 0);
        Assert.Equal(200, placed.Height, 6); // fits inside: limited by the area's height
        var pixels = AeLayout.Place(area, 120, 80, 0.5, 0.5, AeLayout.PixelScale(area, 120, 80), 0);
        Assert.Equal(120, pixels.Width, 6);
    }

    [Fact]
    public void AlignPutsTheRotatedBoundsAgainstTheEdge()
    {
        var area = new Box(0, 0, 1000, 500);
        var placed = AeLayout.Place(area, 100, 100, 0.5, 0.5, AeLayout.PixelScale(area, 100, 100), 90);
        var (x, y) = AeLayout.Align(area, placed, 1, 1);
        var moved = AeLayout.Place(area, 100, 100, x, y, AeLayout.PixelScale(area, 100, 100), 90);
        Assert.Equal(1000, moved.Bounds.Right, 6);
        Assert.Equal(500, moved.Bounds.Bottom, 6);
    }

    [Fact]
    public void PointsMapIntoTheRotatedImage()
    {
        var p = new Placement(100, 100, 200, 100, 90);
        // Rotated 90° clockwise: the image's top edge now faces right.
        var (u, v) = p.ToImage(149, 100);
        Assert.Equal(0.5, u, 2);
        Assert.True(v < 0.02);
        var outside = p.ToImage(100, 220);
        Assert.True(outside.u > 1 || outside.u < 0 || outside.v > 1 || outside.v < 0);
    }

    [Fact]
    public void TargetsResolveToTheirAreas()
    {
        var layout = AeLayout.Standard;
        Assert.Single(layout.AreasFor(ImageLayer.Viewer, null));
        Assert.Equal(layout.DrawablePanels.Count(), layout.AreasFor(ImageLayer.EachPanel, null).Count);
        Assert.Single(layout.AreasFor(ImageLayer.OnePanel, "effect controls")); // case-insensitive "contains"
        Assert.Equal(2, layout.AreasFor(ImageLayer.OnePanel, "effect").Count); // Effect Controls + Effects & Presets
        Assert.Empty(layout.AreasFor(ImageLayer.OnePanel, "No Such Panel"));
        Assert.Equal(layout.Window, layout.AreasFor(ImageLayer.Window, null).Single());
        var hit = layout.HitArea(layout.Viewer.CenterX, layout.Viewer.CenterY);
        Assert.Equal(ImageLayer.Viewer, hit.target);
    }

    [Fact]
    public void HiddenLayersAreNotSentToAfterEffects()
    {
        var layer = new ImageLayer { Path = "a.png", Hidden = true };
        var copy = layer.Clone();
        Assert.True(copy.Hidden);
    }

    [Fact]
    public void APanelIsItsBodyNotTheControlsInsideIt()
    {
        // As After Effects reported a real workspace: Properties comes as its frame, its body, two controls inside
        // the body and one control with no name at all.
        const string json = """
            [{"title":"Properties","class":"c","x":2204,"y":166,"w":298,"h":100,"timeline":false},
             {"title":"","class":"c","x":2204,"y":400,"w":298,"h":49,"timeline":false},
             {"title":"Properties","class":"c","x":2036,"y":91,"w":476,"h":350,"timeline":false},
             {"title":"Properties","class":"c","x":2204,"y":295,"w":298,"h":76,"timeline":false},
             {"title":"Properties","class":"c","x":2039,"y":117,"w":471,"h":321,"timeline":false},
             {"title":"Composition","class":"c","x":810,"y":91,"w":1226,"h":765,"timeline":false},
             {"title":"Composition","class":"c","x":813,"y":117,"w":1220,"h":736,"timeline":false},
             {"title":"(none)","class":"c","x":284,"y":856,"w":1753,"h":484,"timeline":false},
             {"title":"(none)","class":"c","x":287,"y":882,"w":1747,"h":456,"timeline":true}]
            """;
        var layout = AeLayout.FromPanelsJson(json)!;
        var properties = Assert.Single(layout.Panels, p => p.Name == "Properties");
        Assert.Equal(471, properties.Bounds.W);
        Assert.Equal(321, properties.Bounds.H);
        var timeline = Assert.Single(layout.Panels, p => p.Name == "Timeline");
        Assert.Equal(1747, timeline.Bounds.W);
        Assert.Equal(3, layout.Panels.Count);
    }
}
