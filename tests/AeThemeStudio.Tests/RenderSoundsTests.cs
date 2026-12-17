using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public class RenderSoundsTests
{
    static string Temp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aets-sounds-" + Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A stand-in AE install: every sound file AE has, each a distinct original.</summary>
    static (string support, string sounds, Dictionary<string, byte[]> originals) FakeInstall()
    {
        var support = Temp();
        var sounds = Directory.CreateDirectory(Path.Combine(support, "sounds")).FullName;
        var originals = new Dictionary<string, byte[]>();
        foreach (var slot in RenderSounds.Slots)
        {
            var bytes = RenderSounds.Synthesize("unknown").Concat(new[] { (byte)originals.Count }).ToArray();
            File.WriteAllBytes(Path.Combine(sounds, slot.File), bytes);
            originals[slot.File] = bytes;
        }
        return (support, sounds, originals);
    }

    [Fact]
    public void EveryBuiltInSoundIsAPlayableWav()
    {
        var dir = Temp();
        foreach (var b in RenderSounds.BuiltIns)
        {
            var path = RenderSounds.BuiltInPath(b.Id, dir);
            Assert.True(RenderSounds.IsWav(path), b.Id);
            Assert.InRange(new FileInfo(path).Length, 44 + 2 * 44100 / 20, 44 + 2 * 44100 * 3); // 0.05 s to 3 s
        }
    }

    [Fact]
    public void EverySoundAfterEffectsHasIsASlot()
    {
        var files = RenderSounds.Slots.Select(s => s.File).ToList();
        foreach (var file in new[] { "rnd_okay.wav", "rnd_fail.wav", "snap.wav", "samurai_fg.wav", "samurai_bg.wav", "hairbrush_fg.wav", "hairbrush_bg.wav" })
            Assert.Contains(file, files);
        Assert.Equal(files.Count, files.Distinct().Count());
    }

    [Fact]
    public void ApplyingSwapsTheFilesAndKeepsTheOriginals()
    {
        var (support, sounds, originals) = FakeInstall();
        var backup = Path.Combine(support, "backup");
        var builtIns = Path.Combine(support, "builtin");

        var theme = new ThemeSounds { RenderDone = "builtin:chime", RenderFailed = "builtin:buzz" };
        theme.Set("snapshot", "builtin:shutter");
        theme.Set("roto-fg", "builtin:swish");
        Assert.Null(RenderSounds.Apply(support, theme, backup, builtIns));
        Assert.Equal(File.ReadAllBytes(Path.Combine(builtIns, "chime.wav")), File.ReadAllBytes(Path.Combine(sounds, "rnd_okay.wav")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(builtIns, "shutter.wav")), File.ReadAllBytes(Path.Combine(sounds, "snap.wav")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(builtIns, "swish.wav")), File.ReadAllBytes(Path.Combine(sounds, "samurai_fg.wav")));
        Assert.Equal(originals["hairbrush_fg.wav"], File.ReadAllBytes(Path.Combine(sounds, "hairbrush_fg.wav"))); // not chosen: untouched
        foreach (var (file, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(backup, file)));

        // A second theme doesn't overwrite the kept originals; sounds it leaves out go back to AE's own.
        Assert.Null(RenderSounds.Apply(support, new ThemeSounds { RenderDone = "builtin:coin" }, backup, builtIns));
        Assert.Equal(originals["rnd_okay.wav"], File.ReadAllBytes(Path.Combine(backup, "rnd_okay.wav")));
        Assert.Equal(originals["snap.wav"], File.ReadAllBytes(Path.Combine(sounds, "snap.wav")));

        // All of AE's own again.
        Assert.Null(RenderSounds.Apply(support, null, backup, builtIns));
        foreach (var (file, bytes) in originals) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(sounds, file)));
    }

    [Fact]
    public void ABadFileChangesNothing()
    {
        var (support, sounds, originals) = FakeInstall();
        var mp3 = Path.Combine(support, "song.mp3");
        File.WriteAllBytes(mp3, new byte[] { 0x49, 0x44, 0x33, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        var theme = new ThemeSounds { RenderDone = "builtin:chime" };
        theme.Set("snapshot", mp3);
        var error = RenderSounds.Apply(support, theme, Path.Combine(support, "b"), Path.Combine(support, "c"));
        Assert.Contains("isn't a WAV", error);
        Assert.Contains("Snapshot", error);
        Assert.Equal(originals["rnd_okay.wav"], File.ReadAllBytes(Path.Combine(sounds, "rnd_okay.wav")));
    }

    [Fact]
    public void ThemeSoundsRoundTripThroughJson()
    {
        var theme = new ThemeSounds { RenderDone = "builtin:chime" };
        theme.Set("refine-bg", @"C:\sfx\erase.wav");
        theme.Set("snapshot", "builtin:shutter");
        theme.Set("snapshot", ""); // back to AE's own
        var again = JsonSerializer.Deserialize<ThemeSounds>(JsonSerializer.Serialize(theme))!;
        Assert.Equal("builtin:chime", again.Get(RenderSounds.DoneSlot));
        Assert.Equal(@"C:\sfx\erase.wav", again.Get("refine-bg"));
        Assert.Null(again.Get("snapshot"));
    }

    [Fact]
    public void ChoicesHaveFriendlyNames()
    {
        Assert.Equal("After Effects default", RenderSounds.Describe(null));
        Assert.Equal("Chime", RenderSounds.Describe("builtin:chime"));
        Assert.Equal("done.wav", RenderSounds.Describe(@"C:\sfx\done.wav"));
        Assert.Contains(RenderSounds.BuiltIns, b => b.ForFailure);
        Assert.Contains(RenderSounds.BuiltIns, b => b.Kind == "ui");
    }

    [Fact]
    public void ElevatedSoundHelperCopiesValidWavsAndRejectsUnknownTargets()
    {
        var (support, sounds, _) = FakeInstall();
        File.WriteAllBytes(Path.Combine(support, "AfterFX.exe"), new byte[] { 0x4D, 0x5A });
        var wav = Path.Combine(support, "chime.wav");
        File.WriteAllBytes(wav, RenderSounds.Synthesize("chime"));
        var resultFile = Path.Combine(support, "result.txt");
        var jobFile = Path.Combine(support, "job.json");

        // Valid slot succeeds.
        File.WriteAllText(jobFile, JsonSerializer.Serialize(new
        {
            SupportDir = support,
            Files = new Dictionary<string, string> { ["rnd_okay.wav"] = wav },
            Result = resultFile,
        }));
        Assert.Equal(0, RenderSounds.ExecuteElevated(jobFile));
        Assert.Equal("ok", File.ReadAllText(resultFile));
        Assert.Equal(File.ReadAllBytes(wav), File.ReadAllBytes(Path.Combine(sounds, "rnd_okay.wav")));

        // Arbitrary target filename is rejected.
        File.WriteAllText(jobFile, JsonSerializer.Serialize(new
        {
            SupportDir = support,
            Files = new Dictionary<string, string> { ["..\\evil.wav"] = wav },
            Result = resultFile,
        }));
        Assert.Equal(1, RenderSounds.ExecuteElevated(jobFile));
        Assert.Contains("Unexpected sound file name", File.ReadAllText(resultFile));
    }
}
