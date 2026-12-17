using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AeThemeStudio.Core;

/// <summary>
/// A theme's After Effects sounds. Each is null or "" (After Effects' own), "builtin:&lt;id&gt;" (a sound made by
/// the app), or the path of a WAV file. Render sounds have their own properties (older theme files); the rest are
/// kept by slot id in <see cref="Other"/>.
/// </summary>
public sealed class ThemeSounds
{
    public string? RenderDone { get; set; }
    public string? RenderFailed { get; set; }
    public Dictionary<string, string>? Other { get; set; }

    public string? Get(string slot) => slot switch
    {
        RenderSounds.DoneSlot => RenderDone,
        RenderSounds.FailedSlot => RenderFailed,
        _ => Other?.GetValueOrDefault(slot),
    };

    public void Set(string slot, string? value)
    {
        value = string.IsNullOrWhiteSpace(value) ? null : value;
        switch (slot)
        {
            case RenderSounds.DoneSlot: RenderDone = value; break;
            case RenderSounds.FailedSlot: RenderFailed = value; break;
            default:
                if (value == null) Other?.Remove(slot);
                else (Other ??= new Dictionary<string, string>())[slot] = value;
                break;
        }
    }

    public ThemeSounds Clone() => new() { RenderDone = RenderDone, RenderFailed = RenderFailed, Other = Other == null ? null : new Dictionary<string, string>(Other) };
}

/// <summary>
/// After Effects plays the WAV files in Support Files\sounds, reading the file each time it plays one, so
/// swapping a file changes that sound at once, even with AE open. The files (and what AE plays them for, from AE's
/// own names: "Samurai" is its internal name for Roto Brush, "HairBrush" for the Refine Edge brush) are listed in
/// <see cref="Slots"/>. Originals are copied aside before the first change and put back for "After Effects' own".
/// </summary>
public static class RenderSounds
{
    public const string DoneFile = "rnd_okay.wav", FailedFile = "rnd_fail.wav", BuiltInPrefix = "builtin:";
    public const string DoneSlot = "render-done", FailedSlot = "render-failed";

    /// <summary>One of AE's sounds. Kind ("done", "fail", "ui") orders the built-in choices that suit it.</summary>
    public sealed record Slot(string Id, string File, string Name, string Description, string Kind);

    public static readonly IReadOnlyList<Slot> Slots = new Slot[]
    {
        new(DoneSlot, DoneFile, "Render Finished", "When a render in the Render Queue finishes.", "done"),
        new(FailedSlot, FailedFile, "Render Failed", "When a render fails.", "fail"),
        new("snapshot", "snap.wav", "Snapshot", "When you take a snapshot in the viewer (the camera button).", "ui"),
        new("roto-fg", "samurai_fg.wav", "Roto Brush Stroke", "Roto Brush strokes that add to the object.", "ui"),
        new("roto-bg", "samurai_bg.wav", "Roto Brush Background Stroke", "Roto Brush strokes with Alt, which take away.", "ui"),
        new("refine-fg", "hairbrush_fg.wav", "Refine Edge Stroke", "Refine Edge brush strokes.", "ui"),
        new("refine-bg", "hairbrush_bg.wav", "Refine Edge Erase Stroke", "Refine Edge strokes with Alt, which erase.", "ui"),
    };

    public sealed record BuiltIn(string Id, string Name, string Kind)
    {
        public bool ForFailure => Kind == "fail";
    }

    public static readonly IReadOnlyList<BuiltIn> BuiltIns = new BuiltIn[]
    {
        new("chime", "Chime", "done"), new("sparkle", "Sparkle", "done"), new("level-up", "Level Up", "done"),
        new("coin", "Coin", "done"), new("bloop", "Bloop", "done"), new("fanfare", "Mini Fanfare", "done"),
        new("buzz", "Buzz", "fail"), new("descend", "Sad Descend", "fail"), new("error-blips", "Error Blips", "fail"),
        new("shutter", "Camera Shutter", "ui"), new("swish", "Swish", "ui"), new("tick", "Soft Tick", "ui"), new("pop", "Pop", "ui"),
        // Paper Moon's set: a music box, paper and snow.
        new("music-box", "Music Box", "done"), new("wind-down", "Music Box Wind-Down", "fail"),
        new("paper-snip", "Paper Snip", "ui"), new("powder", "Powder Brush", "ui"), new("powder-soft", "Powder Brush (Soft)", "ui"),
        new("frost", "Frost Shimmer", "ui"), new("frost-low", "Frost Shimmer (Low)", "ui"),
    };

    /// <summary>Built-ins played in a small room: they ring out instead of stopping dry.</summary>
    static readonly HashSet<string> Reverberant = new() { "music-box", "wind-down", "frost", "frost-low" };

    /// <summary>Largest sound file accepted (about two minutes of CD-quality stereo).</summary>
    public const long MaxWavBytes = 20 * 1024 * 1024;

    static string DataDir => Path.Combine(AppPaths.DataDir, "sounds");
    static string AppliedPath => Path.Combine(DataDir, "applied.json");

    /// <summary>Where AE's original sounds are kept for an install.</summary>
    public static string BackupDir(string supportDir)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(supportDir).ToLowerInvariant())))[..12];
        return Path.Combine(DataDir, "original", hash);
    }

    /// <summary>A choice as a WAV path: null for AE's own sound, a generated file for a built-in.</summary>
    public static string? Resolve(string? choice, string? builtInDir = null)
    {
        if (string.IsNullOrWhiteSpace(choice)) return null;
        return choice.StartsWith(BuiltInPrefix, StringComparison.Ordinal) ? BuiltInPath(choice[BuiltInPrefix.Length..], builtInDir) : choice;
    }

    /// <summary>A friendly name for a choice.</summary>
    public static string Describe(string? choice) =>
        string.IsNullOrWhiteSpace(choice) ? "After Effects default"
        : choice.StartsWith(BuiltInPrefix, StringComparison.Ordinal) ? BuiltIns.FirstOrDefault(b => b.Id == choice[BuiltInPrefix.Length..])?.Name ?? choice
        : Path.GetFileName(choice);

    public static string BuiltInPath(string id, string? directory = null)
    {
        var dir = directory ?? Path.Combine(DataDir, "builtin");
        var path = Path.Combine(dir, id + ".wav");
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, Synthesize(id));
        }
        return path;
    }

    /// <summary>True if the file is a RIFF/WAVE file (what AE's sound player can play).</summary>
    public static bool IsWav(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var head = new byte[12];
            return stream.Read(head, 0, 12) == 12 && Encoding.ASCII.GetString(head, 0, 4) == "RIFF" && Encoding.ASCII.GetString(head, 8, 4) == "WAVE";
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Puts a theme's sounds into an AE install; a sound with no choice (or null sounds) goes back to AE's own.
    /// Returns null on success, else why not.
    /// </summary>
    public static string? Apply(string supportDir, ThemeSounds? sounds, string? backupDir = null, string? builtInDir = null)
    {
        var folder = Path.Combine(supportDir, "sounds");
        if (!Directory.Exists(folder)) return "After Effects' sounds folder wasn't found.";
        var backup = backupDir ?? BackupDir(supportDir);
        try
        {
            Directory.CreateDirectory(backup);
            // Check every chosen file first, so a bad one doesn't leave some sounds changed and others not.
            foreach (var slot in Slots)
            {
                if (Resolve(sounds?.Get(slot.Id), builtInDir) is not { } source) continue;
                if (!File.Exists(source)) return $"{slot.Name}: {Path.GetFileName(source)} wasn't found.";
                if (!IsWav(source)) return $"{slot.Name}: {Path.GetFileName(source)} isn't a WAV file. After Effects plays WAV sounds only.";
                if (new FileInfo(source).Length > MaxWavBytes)
                    return $"{slot.Name}: {Path.GetFileName(source)} is over {MaxWavBytes / 1024 / 1024} MB. Use a short sound; After Effects plays the whole file every time.";
            }
            foreach (var slot in Slots)
            {
                var target = Path.Combine(folder, slot.File);
                var original = Path.Combine(backup, slot.File);
                if (!File.Exists(original) && File.Exists(target)) File.Copy(target, original);
                var source = Resolve(sounds?.Get(slot.Id), builtInDir);
                if (source == null)
                {
                    if (File.Exists(original)) File.Copy(original, target, overwrite: true);
                }
                else File.Copy(source, target, overwrite: true);
            }
            if (backupDir == null)
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(AppliedPath, JsonSerializer.Serialize(sounds ?? new ThemeSounds()));
            }
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "Windows didn't allow writing into After Effects' sounds folder.";
        }
        catch (IOException ex)
        {
            return "Couldn't change the sounds: " + ex.Message;
        }
    }

    public const string ElevatedArgument = "--sounds-install";

    sealed class SoundJob
    {
        public string SupportDir { get; set; } = "";
        public Dictionary<string, string> Files { get; set; } = new();
        public string Result { get; set; } = "";
    }

    public static bool CanWriteSounds(string supportDir)
    {
        var folder = Path.Combine(supportDir, "sounds");
        if (!Directory.Exists(folder)) return false;
        try
        {
            var probe = Path.Combine(folder, $".aets-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Puts a theme's sounds into an AE install, prompting Windows for admin permission once if AE's sounds folder
    /// is inside Program Files. Returns null on success, else why not.
    /// </summary>
    public static async Task<string?> ApplyAsync(string supportDir, ThemeSounds? sounds, string? backupDir = null, string? builtInDir = null)
    {
        var folder = Path.Combine(supportDir, "sounds");
        if (!Directory.Exists(folder)) return "After Effects' sounds folder wasn't found.";
        if (CanWriteSounds(supportDir)) return Apply(supportDir, sounds, backupDir, builtInDir);

        var backup = backupDir ?? BackupDir(supportDir);
        var plan = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Directory.CreateDirectory(backup);
            foreach (var slot in Slots)
            {
                if (Resolve(sounds?.Get(slot.Id), builtInDir) is not { } source) continue;
                if (!File.Exists(source)) return $"{slot.Name}: {Path.GetFileName(source)} wasn't found.";
                if (!IsWav(source)) return $"{slot.Name}: {Path.GetFileName(source)} isn't a WAV file. After Effects plays WAV sounds only.";
                if (new FileInfo(source).Length > MaxWavBytes)
                    return $"{slot.Name}: {Path.GetFileName(source)} is over {MaxWavBytes / 1024 / 1024} MB. Use a short sound; After Effects plays the whole file every time.";
            }
            foreach (var slot in Slots)
            {
                var target = Path.Combine(folder, slot.File);
                var original = Path.Combine(backup, slot.File);
                if (!File.Exists(original) && File.Exists(target)) File.Copy(target, original);
                var source = Resolve(sounds?.Get(slot.Id), builtInDir);
                if (source == null)
                {
                    if (File.Exists(original)) plan[slot.File] = original;
                }
                else plan[slot.File] = source;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Couldn't prepare the sounds: " + ex.Message;
        }

        if (plan.Count == 0) return null;

        var dir = Path.Combine(AppPaths.DataDir, "jobs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var job = new SoundJob
            {
                SupportDir = supportDir,
                Files = plan,
                Result = Path.Combine(dir, "result.txt"),
            };
            var jobFile = Path.Combine(dir, "job.json");
            await File.WriteAllTextAsync(jobFile, JsonSerializer.Serialize(job));

            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{ElevatedArgument} \"{jobFile}\"")
            {
                UseShellExecute = true,
                Verb = "runas",
            })!;
            await process.WaitForExitAsync();
            var result = File.Exists(job.Result) ? await File.ReadAllTextAsync(job.Result) : "The admin helper couldn't write to After Effects' sounds folder.";
            if (result != "ok") return result;

            if (backupDir == null)
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(AppliedPath, JsonSerializer.Serialize(sounds ?? new ThemeSounds()));
            }
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "Admin permission was declined, so the sounds weren't changed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return "Couldn't change the sounds: " + ex.Message;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Elevated side of <see cref="ApplyAsync"/>. Only copies valid WAV files onto AE's known sound slots.</summary>
    public static int ExecuteElevated(string jobFile)
    {
        SoundJob? job = null;
        try
        {
            job = JsonSerializer.Deserialize<SoundJob>(File.ReadAllText(jobFile)) ?? throw new InvalidDataException("Empty sound job.");
            if (!File.Exists(Path.Combine(job.SupportDir, "AfterFX.exe")))
                throw new InvalidDataException("That folder isn't an After Effects installation.");
            var soundsDir = Path.Combine(job.SupportDir, "sounds");
            if (!Directory.Exists(soundsDir))
                throw new InvalidDataException("After Effects' sounds folder wasn't found.");

            var allowed = Slots.Select(s => s.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (fileName, source) in job.Files)
            {
                if (!allowed.Contains(fileName)) throw new InvalidDataException($"Unexpected sound file name: {fileName}.");
                if (!File.Exists(source) || !IsWav(source)) throw new InvalidDataException($"{Path.GetFileName(source)} isn't a valid WAV file.");
                if (new FileInfo(source).Length > MaxWavBytes) throw new InvalidDataException($"{Path.GetFileName(source)} is too big.");
            }
            foreach (var (fileName, source) in job.Files)
                File.Copy(source, Path.Combine(soundsDir, fileName), overwrite: true);

            File.WriteAllText(job.Result, "ok");
            return 0;
        }
        catch (Exception ex)
        {
            if (job != null && !string.IsNullOrEmpty(job.Result))
            {
                try { File.WriteAllText(job.Result, ex.Message); }
                catch (IOException) { }
            }
            return 1;
        }
    }

    /// <summary>How many of After Effects' sounds a theme replaces.</summary>
    public static int Count(ThemeSounds? sounds) => sounds == null ? 0 : Slots.Count(s => !string.IsNullOrWhiteSpace(sounds.Get(s.Id)));

    /// <summary>The sounds last put into AE by the app (null if never).</summary>
    public static ThemeSounds? ReadApplied()
    {
        try { return File.Exists(AppliedPath) ? JsonSerializer.Deserialize<ThemeSounds>(File.ReadAllText(AppliedPath)) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The file a choice plays for a slot (AE's own: the kept original, or the file in AE now).</summary>
    public static string? PreviewPath(string? supportDir, string? choice, Slot slot)
    {
        if (Resolve(choice) is { } path) return path;
        if (supportDir == null) return null;
        var original = Path.Combine(BackupDir(supportDir), slot.File);
        return File.Exists(original) ? original : Path.Combine(supportDir, "sounds", slot.File);
    }

    // ---------------------------------------------------------------- the built-in sounds (made here, no files shipped)

    const int Rate = 44100;

    readonly record struct Note(double Freq, double Start, double Length, string Wave, double Gain, double Decay, double SweepTo = 0);

    static double N(string name)
    {
        // Scientific pitch: "C6", "F#4".
        var names = new[] { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
        var octave = name[^1] - '0';
        var semitone = Array.IndexOf(names, name[..^1]);
        return 440 * Math.Pow(2, (semitone - 9 + (octave - 4) * 12) / 12.0);
    }

    static IEnumerable<Note> Notes(string id) => id switch
    {
        "chime" => new[] { new Note(N("C6"), 0, 1.3, "bell", 0.8, 3.5), new Note(N("G6"), 0.12, 1.2, "bell", 0.6, 3.8), new Note(N("C7"), 0.24, 1.1, "bell", 0.5, 4) },
        "sparkle" => new[] { "C6", "E6", "G6", "C7", "E7" }.Select((n, i) => new Note(N(n), i * 0.06, 0.45, "sine", 0.5, 9)),
        "level-up" => new[] { "C5", "E5", "G5", "C6" }.Select((n, i) => new Note(N(n), i * 0.08, i == 3 ? 0.35 : 0.09, "square", 0.22, i == 3 ? 6 : 2)),
        "coin" => new[] { new Note(N("B5"), 0, 0.07, "square", 0.22, 0), new Note(N("E6"), 0.07, 0.4, "square", 0.22, 7) },
        "bloop" => new[] { new Note(900, 0, 0.2, "sine", 0.8, 6, SweepTo: 280) },
        "fanfare" => new[] { new Note(N("G4"), 0, 0.1, "triangle", 0.5, 3), new Note(N("C5"), 0.1, 0.1, "triangle", 0.5, 3), new Note(N("E5"), 0.2, 0.1, "triangle", 0.5, 3), new Note(N("G5"), 0.3, 0.12, "triangle", 0.5, 3), new Note(N("C6"), 0.44, 0.7, "triangle", 0.6, 3.5) },
        "buzz" => new[] { new Note(110, 0, 0.45, "buzz", 0.25, 2) },
        "descend" => new[] { new Note(N("G4"), 0, 0.3, "triangle", 0.55, 2), new Note(N("F#4"), 0.3, 0.3, "triangle", 0.55, 2), new Note(N("F4"), 0.6, 0.9, "vibrato", 0.55, 2.2) },
        "error-blips" => new[] { new Note(220, 0, 0.09, "square", 0.22, 0), new Note(220, 0.17, 0.09, "square", 0.22, 0) },
        // UI sounds: short, for snapshots and brush strokes. Freq is the noise filter's openness for "noise".
        "shutter" => new[] { new Note(0.6, 0, 0.03, "noise", 0.9, 60), new Note(0.35, 0.07, 0.05, "noise", 0.8, 45), new Note(1800, 0, 0.02, "sine", 0.3, 80) },
        "swish" => new[] { new Note(0.08, 0, 0.28, "swish", 0.9, 0) },
        "tick" => new[] { new Note(2200, 0, 0.03, "sine", 0.6, 120), new Note(0.7, 0, 0.012, "noise", 0.3, 200) },
        "pop" => new[] { new Note(520, 0, 0.09, "sine", 0.9, 25, SweepTo: 140) },
        // Paper Moon. An original phrase on music-box tines in E major pentatonic, rising like snow caught in
        // moonlight, with a low B under the last note and three sparkles after it.
        "music-box" => new[] { ("E6", 0.0), ("G#6", 0.13), ("B6", 0.26), ("C#7", 0.42), ("B6", 0.55), ("E7", 0.72) }
            .Select(x => new Note(N(x.Item1), x.Item2, x.Item2 < 0.7 ? 1.1 : 1.5, "musicbox", 0.55, x.Item2 < 0.7 ? 3.4 : 2.2))
            .Append(new Note(N("B5"), 0.72, 1.5, "musicbox", 0.35, 2.2))
            .Concat(new[] { ("B7", 0.95), ("E8", 1.06), ("G#7", 1.2) }.Select(x => new Note(N(x.Item1), x.Item2, 0.4, "sine", 0.07, 12))),
        // The same box running down: falling to the relative minor, slowing, the last note sagging flat.
        "wind-down" => new[] { new Note(N("B6"), 0, 0.9, "musicbox", 0.5, 3.6), new Note(N("G#6"), 0.24, 0.9, "musicbox", 0.5, 3.6),
            new Note(N("E6"), 0.54, 0.9, "musicbox", 0.5, 3.4), new Note(N("C#6"), 0.92, 1.4, "musicbox", 0.55, 2.4, SweepTo: N("C#6") * 0.965) },
        // Scissors through paper: two bright snips, each with a tiny blade click.
        "paper-snip" => new[] { new Note(0.95, 0, 0.035, "noise", 0.7, 70), new Note(4200, 0, 0.015, "sine", 0.25, 200),
            new Note(0.9, 0.075, 0.04, "noise", 0.75, 60), new Note(3900, 0.075, 0.015, "sine", 0.25, 200) },
        // Brushes through powder snow. Freq is how bright the snow sounds.
        "powder" => new[] { new Note(0.35, 0, 0.26, "powder", 0.6, 0) },
        "powder-soft" => new[] { new Note(0.16, 0, 0.3, "powder", 0.55, 0) },
        "frost" => new[] { new Note(0.5, 0, 0.18, "powder", 0.35, 0), new Note(N("E7"), 0.02, 0.35, "musicbox", 0.12, 14), new Note(N("B7"), 0.07, 0.35, "musicbox", 0.1, 14) },
        "frost-low" => new[] { new Note(0.25, 0, 0.2, "powder", 0.35, 0), new Note(N("G#6"), 0.03, 0.35, "musicbox", 0.11, 14), new Note(N("E6"), 0.08, 0.35, "musicbox", 0.09, 14) },
        _ => new[] { new Note(N("A5"), 0, 0.4, "sine", 0.7, 6) },
    };

    /// <summary>
    /// A small, soft room: four feedback combs (Schroeder) at prime-ish delays, their sum darkened by a one-pole
    /// low-pass and mixed under the dry sound.
    /// </summary>
    static double[] Room(double[] dry)
    {
        var wet = new double[dry.Length];
        foreach (var ms in new[] { 29.7, 37.1, 41.1, 43.7 })
        {
            var delay = (int)(ms / 1000 * Rate);
            var line = new double[dry.Length];
            for (var i = 0; i < dry.Length; i++)
                line[i] = dry[i] + (i >= delay ? 0.78 * line[i - delay] : 0);
            for (var i = 0; i < dry.Length; i++) wet[i] += line[i] / 4;
        }
        var outp = new double[dry.Length];
        var lp = 0.0;
        for (var i = 0; i < dry.Length; i++)
        {
            lp += 0.35 * (wet[i] - lp);
            outp[i] = dry[i] + 0.22 * lp;
        }
        return outp;
    }

    /// <summary>A built-in sound as a 16-bit mono 44.1 kHz WAV.</summary>
    public static byte[] Synthesize(string id)
    {
        var notes = Notes(id).ToList();
        var reverb = Reverberant.Contains(id);
        var total = notes.Max(n => n.Start + n.Length) + (reverb ? 0.6 : 0.05);
        var samples = new double[(int)(total * Rate)];
        uint seed = 0x9E3779B9;
        double Noise() { seed = seed * 1664525 + 1013904223; return (seed >> 8) / 8388608.0 - 1; }
        foreach (var n in notes)
        {
            var start = (int)(n.Start * Rate);
            var count = (int)(n.Length * Rate);
            var phase = 0.0;
            var low = 0.0;
            for (var i = 0; i < count && start + i < samples.Length; i++)
            {
                var t = (double)i / Rate;
                var freq = n.SweepTo > 0 ? n.Freq + (n.SweepTo - n.Freq) * (t / n.Length) : n.Freq;
                if (n.Wave == "vibrato") freq *= 1 + 0.012 * Math.Sin(2 * Math.PI * 5.5 * t);
                phase += 2 * Math.PI * freq / Rate;
                double v;
                switch (n.Wave)
                {
                    case "square": v = Math.Sign(Math.Sin(phase)); break;
                    case "triangle" or "vibrato": v = 2 / Math.PI * Math.Asin(Math.Sin(phase)); break;
                    case "bell": v = Math.Sin(phase) + 0.35 * Math.Sin(phase * 2.76) + 0.12 * Math.Sin(phase * 5.4); break;
                    // A music-box tine: the pure tone, plus the metallic inharmonic overtones of the pluck that
                    // die away almost at once.
                    case "musicbox": v = Math.Sin(phase) + 0.45 * Math.Sin(phase * 3.0) * Math.Exp(-18 * t) + 0.25 * Math.Sin(phase * 6.3) * Math.Exp(-30 * t); break;
                    case "buzz": v = Math.Sign(Math.Sin(phase)) * (0.6 + 0.4 * Math.Sin(2 * Math.PI * 12 * t)); break;
                    case "noise": low += n.Freq * (Noise() - low); v = low * 2; break;
                    case "swish":
                    {
                        // Filtered noise whose filter opens and closes: a brush sweeping past.
                        var shape = Math.Sin(Math.PI * t / n.Length);
                        low += (0.02 + 0.25 * shape) * (Noise() - low);
                        v = low * 3 * shape;
                        break;
                    }
                    case "powder":
                    {
                        // Like swish, but softer in and out and as bright as Freq says: a brush through powder snow.
                        var shape = Math.Pow(Math.Sin(Math.PI * t / n.Length), 1.5);
                        low += n.Freq * (0.3 + 0.7 * shape) * (Noise() - low);
                        v = low * 2.5 * shape;
                        break;
                    }
                    default: v = Math.Sin(phase); break;
                }
                // Envelope: 3 ms attack, exponential decay, 10 ms release at the end.
                var env = Math.Min(1, t / 0.003) * Math.Exp(-n.Decay * t) * Math.Min(1, (n.Length - t) / 0.01);
                samples[start + i] += v * env * n.Gain;
            }
        }
        if (reverb) samples = Room(samples);
        var peak = samples.Max(Math.Abs);
        var scale = peak > 0 ? 0.8 / peak : 0;

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        var dataBytes = samples.Length * 2;
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + dataBytes); w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(dataBytes);
        foreach (var s in samples) w.Write((short)Math.Round(Math.Clamp(s * scale, -1, 1) * 32767));
        w.Flush();
        return ms.ToArray();
    }
}
