using System.IO;
using System.Linq;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public class PresetsTests
{
    [Fact]
    public void PaperMoonComesFirst()
    {
        var preset = Presets.All[0];
        Assert.Equal("Snow Miku · Paper Moon", preset.Name);
    }

    [Fact]
    public void EveryBuiltInThemeIsCompleteAndReadable()
    {
        Assert.Equal(Presets.All.Count, Presets.All.Select(t => t.Name).Distinct().Count());
        Assert.All(Presets.All, theme =>
        {
            // Each is a whole look: colors, sixteen labels, editor colors, pictures, a splash and a sound for every slot.
            Assert.NotNull(theme.Interface?.Palette);
            Assert.Equal(16, theme.Labels!.Count);
            Assert.NotNull(theme.Expression);
            Assert.True(theme.Backgrounds!.AllLayers().Count >= 3, theme.Name);
            Assert.All(theme.Backgrounds.AllLayers(), l => Assert.True(File.Exists(l.Path), $"{theme.Name}: missing {l.Path}"));
            Assert.True(File.Exists(theme.Splash!.Image), $"{theme.Name}: missing splash");
            Assert.Equal(RenderSounds.Slots.Count, RenderSounds.Count(theme.Sounds));
            Assert.All(RenderSounds.Slots, slot =>
            {
                var choice = theme.Sounds!.Get(slot.Id)!;
                if (!choice.StartsWith(RenderSounds.BuiltInPrefix)) Assert.True(RenderSounds.IsWav(choice), $"{theme.Name}: {slot.Id} isn't a WAV");
            });
            // Its card has a poster.
            Assert.NotNull(theme.PackDir);
            Assert.Empty(ColorTheory.Check(theme));
        });
    }

    [Fact]
    public void PaperMoonShipsAllItsArt()
    {
        var preset = Presets.All[0];
        var files = preset.Backgrounds!.Layers!.Select(l => l.Path).Append(preset.Splash!.Image).ToList();
        Assert.Equal(5, files.Count);
        Assert.All(files, f =>
        {
            Assert.StartsWith(Presets.ArtDir, f);
            Assert.True(File.Exists(f), $"missing {f}");
        });
    }

    [Fact]
    public void PaperMoonHasASoundForEverySlot()
    {
        var sounds = Presets.All[0].Sounds!;
        Assert.All(RenderSounds.Slots, slot =>
        {
            var choice = sounds.Get(slot.Id);
            Assert.StartsWith(RenderSounds.BuiltInPrefix, choice);
            var id = choice![RenderSounds.BuiltInPrefix.Length..];
            Assert.Contains(RenderSounds.BuiltIns, b => b.Id == id);
            var wav = RenderSounds.Synthesize(id);
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
            Assert.True(wav.Length > 44 + 44100 * 2 / 10, $"{id} is under 0.1 s"); // more than a click
        });
        // The render sounds ring out in the room; the brush sounds stay short.
        Assert.True(RenderSounds.Synthesize("music-box").Length > 44100 * 2 * 2);
        Assert.True(RenderSounds.Synthesize("powder").Length < 44100 * 2 / 2);
    }

    [Fact]
    public void PaperMoonPassesTheReadabilityChecks() => Assert.Empty(ColorTheory.Check(Presets.All[0]));
}
