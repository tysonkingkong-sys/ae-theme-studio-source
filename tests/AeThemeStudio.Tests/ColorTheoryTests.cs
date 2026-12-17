using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public sealed class ColorTheoryTests
{
    [Fact]
    public void OklchRoundTrips()
    {
        foreach (var hex in new[] { "#39C5BB", "#E12885", "#FFD54F", "#1E1B42", "#FFFFFF", "#000000", "#808080" })
            Assert.Equal(hex, ColorTheory.Hex(ColorTheory.ToLch(hex)));
    }

    [Fact]
    public void ContrastMatchesWcag()
    {
        Assert.Equal(21, ColorTheory.Contrast("#000000", "#FFFFFF"), 1);
        Assert.Equal(4.5, ColorTheory.Contrast("#767676", "#FFFFFF"), 1);
    }
}
