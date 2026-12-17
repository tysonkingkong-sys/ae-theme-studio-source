using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace AeThemeStudio.Core;

/// <summary>
/// A theme pack: one folder (or that folder zipped, <see cref="Extension"/>) holding a theme and every picture
/// and sound it uses, so it can be moved to another PC whole. theme.json names its files instead of giving full
/// paths. The built-in themes are packs, and so is a theme someone publishes. See art/PACK-FORMAT.md.
/// </summary>
public static class ThemePack
{
    public const string Extension = ".aethemepack";
    public const string ThemeFile = "theme.json";
    /// <summary>The theme's poster: its card on the main menu.</summary>
    public const string CoverFile = "cover.jpg";
    /// <summary>After Effects wearing the theme: what the card shows under the pointer.</summary>
    public const string PreviewFile = "preview.jpg";

    /// <summary>Largest pack the app makes or takes in. A full theme (five pictures, seven sounds) is 3 to 8 MB.</summary>
    public const long MaxPackBytes = 48L * 1024 * 1024;
    const long MaxUnpackedBytes = 160L * 1024 * 1024;
    const int MaxEntries = 48;

    static readonly string[] AllowedExtensions = { ".json", ".jpg", ".jpeg", ".png", ".wav", ".gif", ".mp4", ".webm", ".mov", ".m4v" };

    public static bool IsPackFolder(string dir) => File.Exists(Path.Combine(dir, ThemeFile));

    /// <summary>A file of the pack (its cover, its preview) if it's there.</summary>
    public static string? FileIn(string? dir, string name) =>
        dir != null && File.Exists(Path.Combine(dir, name)) ? Path.Combine(dir, name) : null;

    /// <summary>
    /// Reads a pack folder. File names in theme.json become full paths inside the folder; anything that points
    /// outside it (a full path, "..\") is dropped, since a pack can come from a stranger.
    /// </summary>
    public static Theme Load(string dir)
    {
        var theme = ThemeLibrary.Read(Path.Combine(dir, ThemeFile));
        var root = Path.GetFullPath(dir);
        string Inside(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            try
            {
                if (Path.IsPathRooted(name)) return "";
                var full = Path.GetFullPath(Path.Combine(root, name));
                return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : "";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
        }

        if (theme.Backgrounds is { } backgrounds)
        {
            backgrounds.ViewerImage = backgrounds.ViewerImage == null ? null : Inside(backgrounds.ViewerImage);
            backgrounds.PanelImage = backgrounds.PanelImage == null ? null : Inside(backgrounds.PanelImage);
            if (backgrounds.Layers != null)
            {
                foreach (var layer in backgrounds.Layers) layer.Path = Inside(layer.Path);
                backgrounds.Layers = backgrounds.Layers.Where(l => l.Path.Length > 0).ToList();
            }
        }
        if (theme.Splash != null)
        {
            theme.Splash.Image = Inside(theme.Splash.Image);
            if (theme.Splash.Image.Length == 0) theme.Splash = null;
        }
        if (theme.Sounds is { } sounds)
            foreach (var slot in RenderSounds.Slots)
                if (sounds.Get(slot.Id) is { Length: > 0 } choice && !choice.StartsWith(RenderSounds.BuiltInPrefix, StringComparison.Ordinal))
                    sounds.Set(slot.Id, Inside(choice) is { Length: > 0 } file ? file : null);
        theme.PackDir = root;
        return theme;
    }

    /// <summary>
    /// Writes a theme as a pack folder: every picture and sound it uses is copied in beside theme.json, which then
    /// names them. <paramref name="cover"/> and <paramref name="preview"/> (JPEG bytes) become the card's pictures.
    /// </summary>
    /// <param name="forSharing">Scale down oversized pictures on the way in (a pack that's sent or published).</param>
    public static void Save(Theme source, string dir, byte[]? cover = null, byte[]? preview = null, bool forSharing = false)
    {
        var theme = source.Clone();
        Directory.CreateDirectory(dir);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ThemeFile, CoverFile, PreviewFile };
        var copied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Copies a file into the pack under a plain, unique name and returns that name ("" if the file is gone).
        string Bring(string? path, string folder = "")
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
            var full = Path.GetFullPath(path);
            if (copied.TryGetValue(full, out var known)) return known;
            var extension = Path.GetExtension(full).ToLowerInvariant();
            if (!AllowedExtensions.Contains(extension) || extension == ".json") return "";
            // "name.alpha.mp4" keeps its ".alpha": it says the video carries its transparency beside it.
            var bare = Path.GetFileNameWithoutExtension(full);
            var packedAlpha = MediaFiles.IsPackedAlpha(full) && bare.EndsWith(".alpha", StringComparison.OrdinalIgnoreCase);
            var stem = ThemeLibrary.Slug(packedAlpha ? bare[..^".alpha".Length] : bare) + (packedAlpha ? ".alpha" : "");
            var name = (folder.Length > 0 ? folder + "/" : "") + stem + extension;
            for (var n = 2; !used.Add(name); n++)
                name = (folder.Length > 0 ? folder + "/" : "") + (packedAlpha ? $"{stem[..^".alpha".Length]}-{n}.alpha" : $"{stem}-{n}") + extension;
            var target = Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Sounds and loops (GIF, video) go in as they are; pictures are scaled down for sharing.
            if (forSharing && extension != ".wav" && !MediaFiles.IsAnimated(full))
            {
                // The extension can change (a big opaque PNG goes in as a JPEG).
                var written = PackImages.CopyShrunk(full, Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target)));
                name = (folder.Length > 0 ? folder + "/" : "") + written;
                used.Add(name);
            }
            else if (!string.Equals(full, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) File.Copy(full, target, overwrite: true);
            copied[full] = name;
            return name;
        }

        if (theme.Backgrounds is { } backgrounds)
        {
            // The pack keeps the layers as one list (the older two single images fold into it).
            backgrounds.Layers = backgrounds.AllLayers();
            backgrounds.ViewerImage = null;
            backgrounds.PanelImage = null;
            foreach (var layer in backgrounds.Layers) layer.Path = Bring(layer.Path);
            backgrounds.Layers = backgrounds.Layers.Where(l => l.Path.Length > 0).ToList();
        }
        if (theme.Splash != null)
        {
            theme.Splash.Image = Bring(theme.Splash.Image);
            if (theme.Splash.Image.Length == 0) theme.Splash = null;
        }
        if (theme.Sounds is { } sounds)
            foreach (var slot in RenderSounds.Slots)
                if (sounds.Get(slot.Id) is { Length: > 0 } choice && !choice.StartsWith(RenderSounds.BuiltInPrefix, StringComparison.Ordinal))
                    sounds.Set(slot.Id, Bring(choice, "sounds") is { Length: > 0 } name ? name : null);

        ThemeLibrary.Write(theme, Path.Combine(dir, ThemeFile));
        if (cover != null) File.WriteAllBytes(Path.Combine(dir, CoverFile), cover);
        if (preview != null) File.WriteAllBytes(Path.Combine(dir, PreviewFile), preview);
    }

    /// <summary>Zips a pack folder into one file.</summary>
    public static void Zip(string dir, string packFile)
    {
        if (File.Exists(packFile)) File.Delete(packFile);
        using var zip = ZipFile.Open(packFile, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            if (!AllowedExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) continue;
            var name = Path.GetRelativePath(dir, file).Replace(Path.DirectorySeparatorChar, '/');
            // Pictures and sounds are compressed already; only the JSON gains from it.
            zip.CreateEntryFromFile(file, name, name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
        }
    }

    static ZipArchive OpenPack(string packFile)
    {
        try { return ZipFile.OpenRead(packFile); }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("That file isn't a theme pack: it's empty, damaged or only partly downloaded. Try getting it again.", ex);
        }
    }

    /// <summary>
    /// Unzips a pack file into a new folder under <paramref name="parent"/> and returns it. A pack can come from
    /// anyone, so only its own kinds of file come out (JSON, JPEG, PNG, WAV, and GIF/MP4/WebM/MOV loops), only into that folder, and only up to
    /// a sane size; anything else in the zip is skipped, and a zip without a theme.json is refused.
    /// </summary>
    public static string Unzip(string packFile, string parent)
    {
        if (new FileInfo(packFile).Length > MaxPackBytes)
            throw new InvalidDataException($"That theme pack is too big (over {MaxPackBytes / 1024 / 1024} MB).");
        using var zip = OpenPack(packFile);
        var themeEntry = zip.Entries.FirstOrDefault(e => e.FullName == ThemeFile)
            ?? throw new InvalidDataException("That file isn't a theme pack (no theme.json inside).");
        if (themeEntry.Length > ThemeLibrary.MaxFileBytes) throw new InvalidDataException("The pack's theme.json is too big.");

        // Its name comes from the theme inside, read before anything is written.
        string name;
        var probe = Path.Combine(Path.GetTempPath(), "aetheme-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            themeEntry.ExtractToFile(probe, overwrite: true);
            name = ThemeLibrary.Read(probe).Name;
        }
        finally { try { File.Delete(probe); } catch (IOException) { } }

        Directory.CreateDirectory(parent);
        var dir = Path.Combine(parent, ThemeLibrary.Slug(name));
        for (var n = 2; Directory.Exists(dir) || File.Exists(dir + ThemeLibrary.Extension); n++) dir = Path.Combine(parent, $"{ThemeLibrary.Slug(name)}-{n}");
        var root = Path.GetFullPath(dir);
        Directory.CreateDirectory(root);
        try
        {
            long total = 0;
            var count = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.Length == 0) continue;
                if (!AllowedExtensions.Contains(Path.GetExtension(entry.FullName).ToLowerInvariant())) continue;
                if (++count > MaxEntries) break;
                var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // Counted as it's written, not from the size the zip claims: a small file can unpack to a huge one.
                using var from = entry.Open();
                using var to = File.Create(target);
                var buffer = new byte[81920];
                int read;
                while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > MaxUnpackedBytes) throw new InvalidDataException("That theme pack unpacks to more than a theme needs; it wasn't added.");
                    to.Write(buffer, 0, read);
                }
            }
            Load(root); // it has to read as a theme, or it isn't kept
            return root;
        }
        catch
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
