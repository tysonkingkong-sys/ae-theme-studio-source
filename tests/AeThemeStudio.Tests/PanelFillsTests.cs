using System.IO;
using System.Windows.Media.Imaging;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public class PanelFillsTests
{
    static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aets-fills-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        return dir;
    }

    static byte[] Pixel(string path, int x, int y)
    {
        var frame = BitmapDecoder.Create(new System.Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var px = new byte[4];
        new FormatConvertedBitmap(frame, System.Windows.Media.PixelFormats.Bgra32, null, 0).CopyPixels(new System.Windows.Int32Rect(x, y, 1, 1), px, 4, 0);
        return px;
    }

    [Fact]
    public void SolidFillsRoundTrip()
    {
        var path = PanelFills.Make("#2a1e3a", "#2A1E3A", 0, 271, 863, TempDir());
        Assert.True(File.Exists(path));
        Assert.Equal(("#2A1E3A", "#2A1E3A", 0), PanelFills.Parse(path));
        var p = Pixel(path, 0, 0);
        Assert.Equal(new byte[] { 0x3A, 0x1E, 0x2A, 255 }, p); // BGRA
    }

    [Fact]
    public void GradientsRunAlongTheirAngleAndKeepThePanelsShape()
    {
        var path = PanelFills.Make("#000000", "#FFFFFF", 0, 400, 200, TempDir());
        var frame = BitmapDecoder.Create(new System.Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(256, frame.PixelWidth);
        Assert.Equal(128, frame.PixelHeight); // 2:1 like the panel
        Assert.True(Pixel(path, 10, 0)[0] < 10);   // top: the first color
        Assert.True(Pixel(path, 10, 127)[0] > 245); // bottom: the second
        var across = PanelFills.Make("#000000", "#FFFFFF", 90, 400, 200, TempDir());
        Assert.True(Pixel(across, 0, 60)[0] < 10);
        Assert.True(Pixel(across, 255, 60)[0] > 245);
        Assert.Equal(("#000000", "#FFFFFF", 90), PanelFills.Parse(across));
    }

    [Fact]
    public void OtherImagesAreNotFills()
    {
        Assert.Null(PanelFills.Parse(@"C:\art\snow-miku.png"));
        Assert.Null(PanelFills.Parse(null));
    }
}
