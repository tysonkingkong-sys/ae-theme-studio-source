using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>
/// Theme packs (a theme with its pictures and sounds in one folder or file) and the store published ones live in.
/// A pack can come from a stranger, so reading one is where the care goes.
/// </summary>
public class PackTests : IDisposable
{
    readonly string _temp = Path.Combine(Path.GetTempPath(), "aetheme-tests-" + Guid.NewGuid().ToString("N"));

    public PackTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    string Dir(string name) => Path.Combine(_temp, name);

    [Fact]
    public void LoopsGoToAfterEffectsAsTheyAreAndTravelInPacks()
    {
        var video = Path.Combine(_temp, "rain.alpha.mp4");
        File.WriteAllBytes(video, new byte[] { 0, 0, 0, 24, 0x66, 0x74, 0x79, 0x70 });
        Assert.True(MediaFiles.IsVideo(video));
        Assert.True(MediaFiles.IsAnimated(video));
        Assert.True(MediaFiles.IsPackedAlpha(video));
        // No blur or dim baked in, no conversion: After Effects decodes the frames itself.
        Assert.Equal(video, ThemeArt.SendablePath(video, blur: 12, dim: 0.4));

        var theme = new Theme { Name = "Loop", Backgrounds = new PanelBackgrounds { AnimationFps = 8, Layers = new() { new ImageLayer { Path = video, Target = ImageLayer.OnePanel, Panel = "Info" } } } };
        var dir = Dir("loop-pack");
        ThemePack.Save(theme, dir, forSharing: true);
        Assert.True(File.Exists(Path.Combine(dir, "rain.alpha.mp4")));
        var back = ThemePack.Load(dir)!;
        Assert.Equal(8, back.Backgrounds!.AnimationFps);
        Assert.EndsWith("rain.alpha.mp4", back.Backgrounds.AllLayers()[0].Path);
    }

    [Fact]
    public void AStillGifIsNotALoop()
    {
        var gif = Path.Combine(_temp, "still.gif");
        var encoder = new System.Windows.Media.Imaging.GifBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
            System.Windows.Media.Imaging.BitmapSource.Create(2, 2, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, new byte[4], 2)));
        using (var stream = File.Create(gif)) encoder.Save(stream);
        Assert.False(MediaFiles.IsAnimated(gif));
    }

    static Theme PaperMoon() => Presets.All[0].Clone();

    [Fact]
    public void APackCarriesEveryPictureAndNamesThemByFile()
    {
        var folder = Dir("pack");
        ThemePack.Save(PaperMoon(), folder, cover: new byte[] { 1, 2, 3 });

        var json = File.ReadAllText(Path.Combine(folder, ThemePack.ThemeFile));
        Assert.DoesNotContain(Presets.ArtDir.Replace("\\", "\\\\"), json); // no full paths left in it
        Assert.True(File.Exists(Path.Combine(folder, ThemePack.CoverFile)));

        var read = ThemePack.Load(folder);
        Assert.Equal(folder, read.PackDir);
        Assert.Equal(4, read.Backgrounds!.Layers!.Count);
        Assert.All(read.Backgrounds.Layers.Select(l => l.Path).Append(read.Splash!.Image), file =>
        {
            Assert.StartsWith(folder, file);
            Assert.True(File.Exists(file), $"missing {file}");
        });
        // The built-in sounds stay as their names: every copy of the app has them.
        Assert.StartsWith(RenderSounds.BuiltInPrefix, read.Sounds!.RenderDone);
    }

    [Fact]
    public void APackSurvivesBeingZippedAndUnzipped()
    {
        var folder = Dir("pack");
        ThemePack.Save(PaperMoon(), folder);
        var file = Dir("moon" + ThemePack.Extension);
        ThemePack.Zip(folder, file);

        var unpacked = ThemePack.Unzip(file, Dir("library"));
        var read = ThemePack.Load(unpacked);
        Assert.Equal("Snow Miku · Paper Moon", read.Name);
        Assert.Equal(16, read.Labels!.Count);
        Assert.All(read.Backgrounds!.Layers!, l => Assert.True(File.Exists(l.Path)));
        // A second copy of the same pack gets a folder of its own.
        Assert.NotEqual(unpacked, ThemePack.Unzip(file, Dir("library")));
    }

    [Fact]
    public void APackCannotPointOutsideItself()
    {
        var folder = Dir("pack");
        ThemePack.Save(PaperMoon(), folder);
        var path = Path.Combine(folder, ThemePack.ThemeFile);
        var json = File.ReadAllText(path)
            .Replace("\"wall.jpg\"", "\"C:\\\\Windows\\\\win.ini\"")
            .Replace("\"viewer.jpg\"", "\"..\\\\..\\\\secret.png\"");
        File.WriteAllText(path, json);

        var read = ThemePack.Load(folder);
        Assert.Equal(2, read.Backgrounds!.Layers!.Count); // the two that named files of the pack
        Assert.All(read.Backgrounds.Layers, l => Assert.StartsWith(folder, l.Path));
    }

    [Fact]
    public void UnzippingTakesOnlyAPacksOwnKindsOfFileAndOnlyIntoItsFolder()
    {
        var folder = Dir("pack");
        ThemePack.Save(PaperMoon(), folder);
        var file = Dir("odd" + ThemePack.Extension);
        ThemePack.Zip(folder, file);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("run-me.exe").Open())) writer.Write("MZ");
            using (var writer = new StreamWriter(zip.CreateEntry("../../escaped.png").Open())) writer.Write("x");
            using (var writer = new StreamWriter(zip.CreateEntry("notes.txt").Open())) writer.Write("hello");
        }

        var parent = Dir("library");
        var unpacked = ThemePack.Unzip(file, parent);
        Assert.False(File.Exists(Path.Combine(unpacked, "run-me.exe")));
        Assert.False(File.Exists(Path.Combine(unpacked, "notes.txt")));
        Assert.Empty(Directory.GetFiles(_temp, "escaped.png", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_temp)!, "escaped.png")));
    }

    [Fact]
    public void AZipThatIsNotAPackIsRefusedAndLeavesNothingBehind()
    {
        var file = Dir("not-a-pack" + ThemePack.Extension);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("picture.png").Open())) writer.Write("x");

        var parent = Dir("library");
        Assert.Throws<InvalidDataException>(() => ThemePack.Unzip(file, parent));
        Assert.True(!Directory.Exists(parent) || Directory.GetDirectories(parent).Length == 0);
    }

    [Fact]
    public void MyThemesListsPacksAndDeletesAPackWithItsFolder()
    {
        var folder = Dir("pack");
        ThemePack.Save(PaperMoon(), folder);
        var file = Dir("moon" + ThemePack.Extension);
        ThemePack.Zip(folder, file);

        var library = new ThemeLibrary(Dir("themes"));
        Directory.CreateDirectory(Dir("themes"));
        var path = library.ImportPack(file);
        var listed = Assert.Single(library.List());
        Assert.Equal(path, listed.path);
        Assert.NotNull(listed.theme.PackDir);

        library.Delete(path);
        Assert.Empty(library.List());
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        Assert.True(Directory.Exists(Dir("themes"))); // only the pack's own folder went
    }

    [Fact]
    public async Task APublishedThemeCanBeListedAndFetchedByAnyone()
    {
        var folder = Dir("pack");
        ThemePack.Save(PaperMoon(), folder);
        var file = Dir("moon" + ThemePack.Extension);
        ThemePack.Zip(folder, file);

        var store = new FolderCommunityStore(Dir("community"));
        Assert.Empty(await store.ListAsync());
        var published = await store.PublishAsync(file, "Paper Moon", "Tester", cover: new byte[] { 9, 9 }, preview: null);

        // Someone else's copy of the app, looking at the same store.
        var theirs = new FolderCommunityStore(Dir("community"));
        var listed = Assert.Single(await theirs.ListAsync());
        Assert.Equal(published.Id, listed.Id);
        Assert.Equal("Tester", listed.Author);
        Assert.Equal(new byte[] { 9, 9 }, await theirs.PictureAsync(listed.CoverUrl));
        Assert.Null(listed.PreviewUrl);

        var fetched = Dir("fetched" + ThemePack.Extension);
        await theirs.DownloadAsync(listed, fetched);
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(fetched));
        Assert.Equal("Snow Miku · Paper Moon", ThemePack.Load(ThemePack.Unzip(fetched, Dir("their-themes"))).Name);

        // A listing can't make the app read files outside the store.
        Assert.Null(await theirs.PictureAsync("..\\..\\outside.jpg"));
    }

    [Fact]
    public void TheStoreIsChosenByCommunityJson()
    {
        Assert.IsType<FolderCommunityStore>(new CommunityConfig { Kind = "folder", Path = Dir("x") }.Create());
        Assert.IsType<SupabaseCommunityStore>(new CommunityConfig { Kind = "supabase", Url = "https://abc.supabase.co", Key = "anon" }.Create());
        Assert.Null(new CommunityConfig { Kind = "supabase", Url = "http://abc.supabase.co", Key = "anon" }.Create()); // not https
        Assert.Null(new CommunityConfig { Kind = "supabase", Url = "https://abc.supabase.co" }.Create());             // no key
        Assert.Null(new CommunityConfig().Create());
    }

    [Fact]
    public void DoubleClickedThemeFilesAreRecognizedFromArguments()
    {
        var pack = Dir("shared" + ThemePack.Extension);
        var json = Dir("shared" + ThemeLibrary.Extension);
        var other = Dir("notes.txt");
        File.WriteAllText(pack, "x");
        File.WriteAllText(json, "{}");
        File.WriteAllText(other, "hi");

        Assert.Equal(pack, App.ThemeFileArgument(new[] { pack }));
        Assert.Equal(json, App.ThemeFileArgument(new[] { "--tray", json }));
        Assert.Null(App.ThemeFileArgument(new[] { other }));
        Assert.Null(App.ThemeFileArgument(new[] { Dir("missing" + ThemePack.Extension) }));
    }
}
