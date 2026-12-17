using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AeThemeStudio.Core;

/// <summary>User themes stored as JSON files (.aetheme.json) in %APPDATA%\AeThemeStudio\themes.</summary>
public sealed class ThemeLibrary
{
    public const string Extension = ".aetheme.json";

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    readonly string _dir;

    public ThemeLibrary(string? dir = null) => _dir = dir ?? AppPaths.ThemesDir;

    public IReadOnlyList<(Theme theme, string path)> List()
    {
        if (!Directory.Exists(_dir)) return Array.Empty<(Theme, string)>();
        var result = new List<(Theme, string)>();
        foreach (var file in Directory.GetFiles(_dir, "*" + Extension).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            // A theme that can't be read is skipped, never fatal: bad JSON, a locked or unreadable file, a folder
            // with a theme-like name, too big, or broken in a way nobody thought of (one bad file in this folder
            // must never stop the app from starting).
            try { result.Add((Read(file), file)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        // Themes that came as packs (imported, or from the community) keep their folder: pictures, sounds and all.
        foreach (var dir in Directory.GetDirectories(_dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (!ThemePack.IsPackFolder(dir)) continue;
            try { result.Add((ThemePack.Load(dir), Path.Combine(dir, ThemePack.ThemeFile))); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        return result;
    }

    /// <summary>Adds a theme pack file to My themes (unzipped into a folder of its own); returns its theme.json.</summary>
    public string ImportPack(string packFile) => Path.Combine(ThemePack.Unzip(packFile, _dir), ThemePack.ThemeFile);

    /// <summary>The pack folder a theme of My themes lives in, or null for a single-file theme.</summary>
    string? PackFolderOf(string path)
    {
        if (!string.Equals(Path.GetFileName(path), ThemePack.ThemeFile, StringComparison.OrdinalIgnoreCase)) return null;
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        var root = Path.GetFullPath(_dir);
        // Only a folder directly inside My themes: never the themes folder itself, never anything outside it.
        return folder != null && string.Equals(Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase) ? folder : null;
    }

    /// <summary>
    /// Saves a theme and returns its path. With <paramref name="existingPath"/> it saves over that theme (its own
    /// file, whatever it is called now); without, it is a new theme and gets a file name of its own, derived from
    /// its name: a new theme never replaces another one that happens to share its name or file name.
    /// </summary>
    public string Save(Theme theme, string? existingPath = null)
    {
        Directory.CreateDirectory(_dir);
        if (existingPath != null)
        {
            Write(theme, existingPath);
            return existingPath;
        }
        var path = ClaimFreePath(theme.Name);
        try { Write(theme, path); }
        catch
        {
            // The name was claimed with an empty file: don't leave that behind as a "theme".
            try { if (File.Exists(path) && new FileInfo(path).Length == 0) File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return path;
    }

    /// <summary>
    /// A file in My themes that nothing uses yet (name.aetheme.json, then name-2, name-3…), created empty to claim
    /// it: two saves at the same moment (this window and a double-clicked file, two copies of the app) can never
    /// both pick the same name.
    /// </summary>
    string ClaimFreePath(string? name)
    {
        var slug = Slug(name);
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(_dir, (n == 1 ? slug : $"{slug}-{n}") + Extension);
            if (Directory.Exists(path)) continue;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    return path;
                }
                // Taken, maybe this very moment ("already exists" can come back even while the file that's there is
                // mid-swap and doesn't show as existing): the next name.
                catch (IOException ex) when (ex.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7) || File.Exists(path)) { break; }
                catch (UnauthorizedAccessException) when (File.Exists(path)) { break; }
                // Windows also answers "access denied" for the instant another save is swapping its finished file in
                // under this name. A folder that really can't be written keeps saying it: then it's the caller's to report.
                catch (UnauthorizedAccessException) when (attempt < 5) { System.Threading.Thread.Sleep(15); }
            }
        }
    }

    public void Delete(string path)
    {
        if (PackFolderOf(path) is { } folder)
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return;
        }
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// The single-file theme in My themes that is the same as this theme file (every setting equal), or null. Stops
    /// one file opened several times from piling up as name, name-2, name-3.
    /// </summary>
    public string? FindSame(string sourcePath)
    {
        if (!Directory.Exists(_dir)) return null;
        var theme = Read(sourcePath);
        var print = Fingerprint(theme);
        foreach (var file in Directory.GetFiles(_dir, Slug(theme.Name) + "*" + Extension))
        {
            try { if (Fingerprint(Read(file)) == print) return file; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        return null;
    }

    public string Import(string sourcePath)
    {
        var theme = Read(sourcePath);
        Directory.CreateDirectory(_dir);
        return Save(theme);
    }

    /// <summary>Largest theme file read. Real ones are a few KB; this keeps a bad file from eating memory.</summary>
    public const long MaxFileBytes = 4 * 1024 * 1024;

    public static Theme Read(string path)
    {
        var size = new FileInfo(path).Length;
        if (size > MaxFileBytes) throw new InvalidDataException($"Theme file is too big ({size / 1024 / 1024} MB).");
        Theme? theme;
        try { theme = JsonSerializer.Deserialize<Theme>(File.ReadAllText(path, Encoding.UTF8), Json); }
        catch (JsonException ex)
        {
            // Said in plain words: the person who double-clicked a half-downloaded file can't use "invalid start of a value".
            throw new InvalidDataException(NotATheme, ex);
        }
        if (theme == null) throw new InvalidDataException(NotATheme);
        Validate(theme);
        Clean(theme);
        return theme;
    }

    internal const string NotATheme = "That file isn't a theme: it's empty or damaged, or it's something else with a theme's name.";

    /// <summary>
    /// Makes a theme read from a file safe to use: text without control characters and within sane lengths,
    /// numbers finite and in range, at most <see cref="InterfaceTintService.MaxLayers"/> image layers. Theme files
    /// get shared, so nothing in one is trusted.
    /// </summary>
    internal static void Clean(Theme theme)
    {
        theme.Name = Text(theme.Name, 120) is { Length: > 0 } name ? name : "Untitled";
        theme.Author = Text(theme.Author, 120);
        if (theme.Labels != null)
            foreach (var l in theme.Labels) l.Name = Text(l.Name, 63);
        if (theme.Fonts != null) theme.Fonts.Family = Text(theme.Fonts.Family, 128);
        if (theme.Splash != null) theme.Splash.Image = Text(theme.Splash.Image, 1024);
        if (theme.Backgrounds is { } b)
        {
            b.ViewerImage = b.ViewerImage == null ? null : Text(b.ViewerImage, 1024);
            b.PanelImage = b.PanelImage == null ? null : Text(b.PanelImage, 1024);
            b.ViewerOpacity = Num(b.ViewerOpacity, 0.6, 0, 1);
            b.PanelOpacity = Num(b.PanelOpacity, 0.25, 0, 1);
            b.AnimationFps = Num(b.AnimationFps, 12, 0, 30);
            if (b.Layers != null)
            {
                b.Layers = b.Layers.Where(l => l != null).Take(InterfaceTintService.MaxLayers).ToList();
                foreach (var l in b.Layers)
                {
                    l.Path = Text(l.Path, 1024);
                    l.Panel = l.Panel == null ? null : Text(l.Panel, 128);
                    l.Target = l.Target is ImageLayer.Window or ImageLayer.EachPanel or ImageLayer.OnePanel or ImageLayer.Viewer ? l.Target : ImageLayer.Window;
                    l.X = Num(l.X, 0.5, -10, 10);
                    l.Y = Num(l.Y, 0.5, -10, 10);
                    l.Scale = Num(l.Scale, 1, 0.02, 10);
                    l.Rotation = Num(l.Rotation, 0, -3600, 3600);
                    l.Opacity = Num(l.Opacity, 0.5, 0, 1);
                    l.Blur = Num(l.Blur, 0, 0, 200);
                    l.Dim = Num(l.Dim, 0, 0, 1);
                    l.Role = l.Role == null ? null : Text(l.Role, 64);
                }
            }
        }
        if (theme.Sounds is { } s)
        {
            s.RenderDone = s.RenderDone == null ? null : Text(s.RenderDone, 1024);
            s.RenderFailed = s.RenderFailed == null ? null : Text(s.RenderFailed, 1024);
            if (s.Other != null)
                s.Other = s.Other.Where(p => RenderSounds.Slots.Any(slot => slot.Id == p.Key) && p.Value != null)
                    .ToDictionary(p => p.Key, p => Text(p.Value, 1024));
        }
        if (theme.Interface != null) theme.Interface = InterfaceTintService.Sanitize(theme.Interface);
    }

    static string Text(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var c in s)
        {
            if (sb.Length >= max) break;
            // Control characters go, and so do the invisible marks that flip text direction: a name ending in
            // "gnp.exe" must not be shown as "exe.png".
            if (!char.IsControl(c) && c is not (>= (char)0x202A and <= (char)0x202E) and not (>= (char)0x2066 and <= (char)0x2069)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    static double Num(double v, double fallback, double min, double max) => double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

    /// <summary>The theme as its saved JSON: two themes with the same fingerprint save the same file (used to tell edited from saved).</summary>
    public static string Fingerprint(Theme theme) => JsonSerializer.Serialize(theme, Json);

    public static void Write(Theme theme, string path)
    {
        // What is written is what would be read back: text and numbers cleaned the same way, so a saved file is
        // always one the app can open again.
        Clean(theme);
        Validate(theme);
        theme.FormatVersion = Theme.CurrentFormatVersion;
        // Written beside the file and swapped in: a crash or a full disk mid-save leaves the old theme, never half a file.
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(theme, Json), new UTF8Encoding(false));
            // Something else looking at the file for an instant (a virus scanner, the search indexer, another save
            // checking the name) makes the swap fail with "in use" or "access denied": try again a few times first.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 8)
                {
                    System.Threading.Thread.Sleep(20 * (attempt + 1));
                }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static void Validate(Theme theme)
    {
        if (theme.Labels != null)
        {
            if (theme.Labels.Count != ThemeService.LabelCount)
                throw new InvalidDataException($"That theme is damaged: it has {theme.Labels.Count} labels, and After Effects has {ThemeService.LabelCount}.");
            foreach (var l in theme.Labels)
                if (l == null || !ColorUtil.TryParseHex(l.Color, out _, out _, out _))
                    throw new InvalidDataException(string.IsNullOrWhiteSpace(l?.Color)
                        ? "That theme is damaged: one of its labels has no color."
                        : $"That theme is damaged: “{Text(l!.Color, 30)}” isn't a label color.");
        }
        if (theme.Expression != null)
            foreach (var (key, value) in theme.Expression)
                if (!ColorUtil.TryParseHex(value, out _, out _, out _))
                    throw new InvalidDataException($"That theme is damaged: “{Text(value, 30)}” isn't a color (expression editor, {Text(key, 30)}).");
        if (theme.Brightness is < 0 or > 1)
            throw new InvalidDataException("That theme is damaged: its brightness isn't between 0 and 1.");
    }

    /// <summary>
    /// A file name for a theme: letters and digits joined by dashes, at most 80 characters, never one of Windows'
    /// reserved device names (con, nul, com1…), which can't be files.
    /// </summary>
    public static string Slug(string? name)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? "").Trim().ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 80) slug = slug[..80].TrimEnd('-');
        if (slug.Length == 0) return "theme";
        return System.Text.RegularExpressions.Regex.IsMatch(slug, "^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])$") ? slug + "-theme" : slug;
    }
}
