using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace AeThemeStudio.Core;

/// <summary>
/// AE's startup splash lives inside Support Files\AfterFXLib.dll as PNG resources at three DPI scales.
/// This swaps just those resources, verifies nothing else in the DLL changed, and can put the originals back.
/// </summary>
public sealed class SplashService
{
    public const string DllName = "AfterFXLib.dll";
    const string ResourceType = "PNG";

    /// <summary>1x, 1.5x and 2x splash. (The AE_BETA_* variants are only used by beta builds.)</summary>
    public static readonly IReadOnlyList<string> ResourceNames = new[] { "AE_SPLASH", "AE_SPLASH_AT_3TO2X", "AE_SPLASH_AT_2X" };

    readonly string _dataDir;

    public SplashService(string? dataDir = null) => _dataDir = dataDir ?? Path.Combine(AppPaths.DataDir, "splash");

    /// <summary>Install folder comes from HKLM\SOFTWARE\Adobe\After Effects\&lt;major&gt;.0\InstallPath.</summary>
    public static string? FindDll(AeInstallation ae)
    {
        if (!Version.TryParse(ae.Version, out var v)) return null;
        using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Adobe\After Effects\{v.Major}.0");
        if (key?.GetValue("InstallPath") is not string installPath) return null;
        var dll = Path.Combine(installPath, DllName);
        return File.Exists(dll) ? dll : null;
    }

    public sealed record Slot(string Name, ushort Language, int Width, int Height, byte[] Png);

    public static IReadOnlyList<Slot> ReadSlots(string dll)
    {
        var slots = PeResources.Read(dll, ResourceType, n => ResourceNames.Contains(n))
            .Select(r => PngSize(r.Data) is var (w, h) ? new Slot(r.Name, r.Language, w, h, r.Data) : null)
            .Where(s => s != null)
            .Select(s => s!)
            .OrderBy(s => s.Width)
            .ToList();
        if (!slots.Any(s => s.Name == ResourceNames[0]))
            throw new InvalidDataException($"No {ResourceNames[0]} image found in {DllName}. This AE version may store its splash differently.");
        return slots;
    }

    public enum State { Original, Custom, Unknown }

    /// <summary>Custom if the DLL still holds what we last installed; Original if it matches the saved originals.</summary>
    public State GetState(string dll, IReadOnlyList<Slot> slots)
    {
        var dir = VersionDir(dll);
        var current = Hash(slots.First(s => s.Name == ResourceNames[0]).Png);
        var applied = ReadApplied(dir);
        if (applied != null && applied.GetValueOrDefault(ResourceNames[0]) == current) return State.Custom;
        var original = Path.Combine(dir, "original", ResourceNames[0] + ".png");
        if (!File.Exists(original)) return State.Original; // never touched by this app
        return Hash(File.ReadAllBytes(original)) == current ? State.Original : State.Unknown;
    }

    public bool HasSavedOriginals(string dll) => Directory.Exists(Path.Combine(VersionDir(dll), "original"));

    /// <summary>
    /// Runs before the first change to a given DLL version: keeps the original splash PNGs and a full copy of the DLL.
    /// Doesn't need admin rights (only reads the DLL).
    /// </summary>
    public void PrepareBackups(string dll, IReadOnlyList<Slot> slots)
    {
        var dir = VersionDir(dll);
        var originalDir = Path.Combine(dir, "original");
        if (Directory.Exists(originalDir)) return;

        var tmp = originalDir + ".tmp";
        Directory.CreateDirectory(tmp);
        foreach (var slot in slots) File.WriteAllBytes(Path.Combine(tmp, slot.Name + ".png"), slot.Png);
        File.Copy(dll, Path.Combine(tmp, DllName), overwrite: true);
        Directory.Move(tmp, originalDir);
    }

    public Dictionary<string, byte[]> LoadOriginals(string dll)
    {
        var dir = Path.Combine(VersionDir(dll), "original");
        return ResourceNames
            .Select(n => (n, path: Path.Combine(dir, n + ".png")))
            .Where(x => File.Exists(x.path))
            .ToDictionary(x => x.n, x => File.ReadAllBytes(x.path));
    }

    /// <summary>
    /// Writes new splash PNGs into the DLL. Works on a copy next to the DLL, verifies that only resources
    /// changed and that the result still maps as a DLL, then swaps it in. Needs write access to the AE folder.
    /// </summary>
    public static void Install(string dll, IReadOnlyDictionary<string, byte[]> pngs)
    {
        var slots = ReadSlots(dll);
        var updates = slots
            .Where(s => pngs.ContainsKey(s.Name))
            .Select(s => new PeResources.Resource(ResourceType, s.Name, s.Language, pngs[s.Name]))
            .ToList();
        if (updates.Count == 0) throw new InvalidOperationException("Nothing to install.");

        var tmp = dll + ".aets-new";
        File.Copy(dll, tmp, overwrite: true);
        try
        {
            PeResources.Update(tmp, updates);
            PeResources.VerifyOnlyResourcesChanged(dll, tmp);
            if (!PeResources.CanMapAsImage(tmp)) throw new InvalidDataException("The patched DLL no longer loads.");
            var readBack = ReadSlots(tmp);
            foreach (var u in updates)
                if (!readBack.Single(s => s.Name == u.Name && s.Language == u.Language).Png.AsSpan().SequenceEqual(u.Data))
                    throw new InvalidDataException($"{u.Name} didn't read back correctly.");

            SwapIn(tmp, dll);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        CleanLeftovers(dll);
    }

    const string OldSuffix = ".aets-old-";

    /// <summary>
    /// Puts the new file in the DLL's place. A running After Effects has the DLL open, and a file in use can't be
    /// replaced, but it can be renamed: the running After Effects keeps the renamed old file, and its next start
    /// loads the new one. The old file is deleted once nothing uses it (<see cref="CleanLeftovers"/>).
    /// </summary>
    internal static void SwapIn(string newFile, string dll)
    {
        try
        {
            File.Move(newFile, dll, overwrite: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var old = dll + OldSuffix + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        File.Move(dll, old);
        try { File.Move(newFile, dll); }
        catch
        {
            File.Move(old, dll); // nothing changed: the DLL is back under its own name
            throw;
        }
    }

    /// <summary>Deletes old copies of the DLL left by <see cref="SwapIn"/>, as soon as After Effects has let go of them.</summary>
    public static void CleanLeftovers(string dll)
    {
        try
        {
            foreach (var old in Directory.GetFiles(Path.GetDirectoryName(dll)!, Path.GetFileName(dll) + OldSuffix + "*"))
            {
                try { File.Delete(old); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // still in use: next time
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void RecordApplied(string dll, IReadOnlyDictionary<string, byte[]> pngs)
    {
        var dir = VersionDir(dll);
        Directory.CreateDirectory(dir);
        var hashes = pngs.ToDictionary(p => p.Key, p => Hash(p.Value));
        File.WriteAllText(Path.Combine(dir, "applied.json"), JsonSerializer.Serialize(hashes));
    }

    public void ClearApplied(string dll)
    {
        var file = Path.Combine(VersionDir(dll), "applied.json");
        if (File.Exists(file)) File.Delete(file);
    }

    public static bool IsWritable(string dll)
    {
        try
        {
            var probe = Path.Combine(Path.GetDirectoryName(dll)!, ".aets-write-probe");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Backups are kept per DLL file version, so a Creative Cloud update never gets an older DLL's originals.</summary>
    string VersionDir(string dll)
    {
        var version = FileVersionInfo.GetVersionInfo(dll).FileVersion ?? "unknown";
        var folder = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(dll)!)) ?? "ae";
        return Path.Combine(_dataDir, $"{folder} {version}");
    }

    static Dictionary<string, string>? ReadApplied(string dir)
    {
        var file = Path.Combine(dir, "applied.json");
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    public static (int width, int height)? PngSize(byte[] png)
    {
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return null;
        int Read(int o) => (png[o] << 24) | (png[o + 1] << 16) | (png[o + 2] << 8) | png[o + 3];
        return (Read(16), Read(20));
    }
}
