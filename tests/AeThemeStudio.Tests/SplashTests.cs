using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>Runs against a temp copy of the real AfterFXLib.dll; the installed DLL is only read.</summary>
public sealed class SplashTests : IDisposable
{
    readonly string _temp = Path.Combine(Path.GetTempPath(), "aets-splash-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }

    string? CopyRealDll()
    {
        var dll = AeInstallation.Discover().Select(SplashService.FindDll).FirstOrDefault(d => d != null);
        if (dll == null) return null;
        var dir = Path.Combine(_temp, "Adobe After Effects Test", "Support Files");
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, SplashService.DllName);
        File.Copy(dll, copy);
        return copy;
    }

    static T Sta<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw error;
        return result;
    }

    static Dictionary<string, byte[]> RenderTestSplash(IReadOnlyList<SplashService.Slot> slots) => Sta(() =>
    {
        var gradient = new DrawingVisual();
        using (var dc = gradient.RenderOpen())
            dc.DrawRectangle(new LinearGradientBrush(Colors.DeepPink, Colors.Teal, 45), null, new Rect(0, 0, 1600, 900));
        var image = new RenderTargetBitmap(1600, 900, 96, 96, PixelFormats.Pbgra32);
        image.Render(gradient);

        return slots.ToDictionary(s => s.Name,
            s => SplashRenderer.EncodePng(SplashRenderer.Render(image, SplashRenderer.Decode(s.Png), darkenLeft: true)));
    });

    [Fact]
    public void FindsSplashInEveryInstalledVersion()
    {
        foreach (var dll in AeInstallation.Discover().Select(SplashService.FindDll).Where(d => d != null).Distinct())
        {
            var slots = SplashService.ReadSlots(dll!);
            Assert.Equal(SplashService.ResourceNames.OrderBy(n => n), slots.Select(s => s.Name).OrderBy(n => n));
        }
    }

    [Fact]
    public void InstallThenRestoreOnCopy()
    {
        var dll = CopyRealDll();
        if (dll == null) return;
        var pristine = dll + ".pristine";
        File.Copy(dll, pristine);
        var service = new SplashService(Path.Combine(_temp, "data"));

        var original = SplashService.ReadSlots(dll);
        Assert.Equal(SplashService.State.Original, service.GetState(dll, original));
        service.PrepareBackups(dll, original);

        var custom = RenderTestSplash(original);
        SplashService.Install(dll, custom);
        service.RecordApplied(dll, custom);

        var after = SplashService.ReadSlots(dll);
        foreach (var slot in after)
        {
            Assert.Equal(custom[slot.Name], slot.Png);
            var before = original.Single(o => o.Name == slot.Name);
            Assert.Equal((before.Width, before.Height), (slot.Width, slot.Height));
        }
        Assert.Equal(SplashService.State.Custom, service.GetState(dll, after));
        PeResources.VerifyOnlyResourcesChanged(pristine, dll);
        Assert.True(PeResources.CanMapAsImage(dll));

        SplashService.Install(dll, service.LoadOriginals(dll));
        service.ClearApplied(dll);
        var restored = SplashService.ReadSlots(dll);
        foreach (var slot in restored) Assert.Equal(original.Single(o => o.Name == slot.Name).Png, slot.Png);
        Assert.Equal(SplashService.State.Original, service.GetState(dll, restored));
        PeResources.VerifyOnlyResourcesChanged(pristine, dll);
    }

    [Fact]
    public void RenderKeepsRoundedCornersTransparent()
    {
        var dll = AeInstallation.Discover().Select(SplashService.FindDll).FirstOrDefault(d => d != null);
        if (dll == null) return;
        var slot = SplashService.ReadSlots(dll).First();
        var png = RenderTestSplash(new[] { slot })[slot.Name];
        var (corner, center) = Sta(() =>
        {
            var bmp = new FormatConvertedBitmap(SplashRenderer.Decode(png), PixelFormats.Bgra32, null, 0);
            var px = new byte[4];
            bmp.CopyPixels(new Int32Rect(0, 0, 1, 1), px, 4, 0);
            var c = px[3];
            bmp.CopyPixels(new Int32Rect(bmp.PixelWidth / 2, bmp.PixelHeight / 2, 1, 1), px, 4, 0);
            return (c, px[3]);
        });
        Assert.Equal(0, corner);
        Assert.Equal(255, center);
    }

    [Fact]
    public void TheSplashFileIsSwappedInEvenWhileItIsLoaded()
    {
        // After Effects keeps its DLL loaded while it runs. Stand-in: a copy of a small Windows DLL, loaded here.
        var dir = Path.Combine(Path.GetTempPath(), "aets-swap-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var dll = Path.Combine(dir, "Lib.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), dll);
        var loaded = System.Runtime.InteropServices.NativeLibrary.Load(dll);
        try
        {
            var replacement = dll + ".aets-new";
            File.WriteAllText(replacement, "the new file");

            SplashService.SwapIn(replacement, dll);

            Assert.Equal("the new file", File.ReadAllText(dll));              // the next start gets the new one
            Assert.False(File.Exists(replacement));
            var old = Assert.Single(Directory.GetFiles(dir, "Lib.dll.aets-old-*"));   // the running app keeps the old one

            SplashService.CleanLeftovers(dll);
            Assert.True(File.Exists(old));                                      // still in use: left alone
        }
        finally { System.Runtime.InteropServices.NativeLibrary.Free(loaded); }

        SplashService.CleanLeftovers(dll);
        Assert.Empty(Directory.GetFiles(dir, "Lib.dll.aets-old-*"));            // let go of: gone
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void ASplashCarriesTheAppIconWhateverThePictureIs()
    {
        var (corner, middle) = Sta(() =>
        {
            BitmapSource Solid(int w, int h, Color c)
            {
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(c), null, new Rect(0, 0, w, h));
                var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(visual);
                bmp.Freeze();
                return bmp;
            }
            var splash = SplashRenderer.Render(Solid(900, 600, Colors.Red), Solid(766, 516, Colors.White), darkenLeft: false, icon: Solid(256, 256, Colors.Blue));
            var px = new byte[4];
            Color At(int x, int y) { splash.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0); return Color.FromRgb(px[2], px[1], px[0]); }
            // The icon: 8.5% of the width, 4% in from the bottom right corner.
            return (At(766 - 31 - 32, 516 - 31 - 32), At(383, 258));
        });
        Assert.Equal(Colors.Blue, corner);
        Assert.Equal(Colors.Red, middle);
    }
}
