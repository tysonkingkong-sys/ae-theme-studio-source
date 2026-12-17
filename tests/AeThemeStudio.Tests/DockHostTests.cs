using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using AeThemeStudio.Controls;
using Xunit;

namespace AeThemeStudio.Tests;

public class DockHostTests
{
    // WPF elements need an STA thread.
    static void OnSta(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { test(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    static DockHost Host(params string[] ids)
    {
        var host = new DockHost();
        foreach (var id in ids) host.Register(id, () => id, new Border());
        return host;
    }

    static DockGroup G(params string[] panels) => new() { Panels = panels.ToList() };

    static string Shape(DockState.Node n) => n.Kind == "group"
        ? "[" + string.Join(",", n.Panels!) + "]"
        : (n.Horizontal ? "H(" : "V(") + string.Join(" ", n.Children!.Select(Shape)) + ")";

    [Fact]
    public void DroppingOnACenterAddsATab() => OnSta(() =>
    {
        var host = Host("a", "b", "c");
        host.SetLayout(new DockSplit { Horizontal = true, Children = { G("a"), G("b", "c") } });
        host.MovePanel("a", "b", "center");
        Assert.Equal("[b,c,a]", Shape(host.Save().Root!)); // the emptied group and its split collapse
    });

    [Fact]
    public void DroppingOnASideSplitsTheGroup() => OnSta(() =>
    {
        var host = Host("a", "b", "c");
        host.SetLayout(new DockSplit { Horizontal = true, Children = { G("a", "b"), G("c") } });
        host.MovePanel("b", "c", "bottom");
        Assert.Equal("H([a] V([c] [b]))", Shape(host.Save().Root!));
        // Beside a panel in a vertical stack: that panel becomes a row of two; the emptied column collapses.
        host.MovePanel("a", "c", "left");
        Assert.Equal("V(H([a] [c]) [b])", Shape(host.Save().Root!));
    });

    [Fact]
    public void WindowEdgeDocksAcrossEverything() => OnSta(() =>
    {
        var host = Host("a", "b", "t");
        host.SetLayout(new DockSplit { Horizontal = true, Children = { G("a", "t"), G("b") } });
        host.MovePanel("t", null, "bottom");
        Assert.Equal("V(H([a] [b]) [t])", Shape(host.Save().Root!));
    });

    [Fact]
    public void ClosingAndReopeningAPanel() => OnSta(() =>
    {
        var host = Host("a", "b");
        host.SetLayout(new DockSplit { Horizontal = true, Children = { G("a"), G("b") } });
        host.Close("b");
        Assert.False(host.IsOpen("b"));
        Assert.Equal("[a]", Shape(host.Save().Root!));
        host.Open("b");
        Assert.True(host.IsOpen("b"));
        Assert.Equal("[a,b]", Shape(host.Save().Root!));
    });

    [Fact]
    public void LayoutsSurviveSavingAndLoading() => OnSta(() =>
    {
        var host = Host("a", "b", "c");
        host.SetLayout(new DockSplit { Horizontal = false, Children = { new DockSplit { Horizontal = true, Children = { G("a"), G("b") } }, G("c") } });
        var json = System.Text.Json.JsonSerializer.Serialize(host.Save());
        var again = Host("a", "b", "c");
        again.Load(System.Text.Json.JsonSerializer.Deserialize<DockState>(json)!);
        Assert.Equal("V(H([a] [b]) [c])", Shape(again.Save().Root!));
    });

    [Fact]
    public void UnknownAndDuplicatePanelsAreDropped() => OnSta(() =>
    {
        var host = Host("a", "b");
        host.SetLayout(new DockSplit { Horizontal = true, Children = { G("a", "zzz"), G("a", "b") } });
        Assert.Equal("H([a] [b])", Shape(host.Save().Root!));
    });
}
