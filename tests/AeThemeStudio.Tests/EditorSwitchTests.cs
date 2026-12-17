using System.Collections.Generic;
using AeThemeStudio.Core;
using AeThemeStudio.ViewModels;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>Opening one theme after another: nothing of the first may still be on screen under the second.</summary>
public sealed class EditorSwitchTests
{
    [Fact]
    public void APictureCountDoesNotOutliveItsTheme()
    {
        var editor = new EditorState();
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var withPicture = new Theme
        {
            Name = "one picture",
            Backgrounds = new PanelBackgrounds { Layers = new List<ImageLayer> { new() { Path = @"C:\nowhere\a.png", Target = ImageLayer.Window } } },
        };
        editor.Load(withPicture, new Theme());
        Assert.Equal("1 image", editor.LayerCountText);

        changed.Clear();
        editor.Load(new Theme { Name = "colours only" }, new Theme());
        Assert.Equal("No images", editor.LayerCountText);
        Assert.Contains(nameof(EditorState.LayerCountText), changed); // the screen is told, not just the value changed
    }
}
