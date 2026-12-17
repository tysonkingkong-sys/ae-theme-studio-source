using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AeThemeStudio.Core;

/// <summary>Reads the current theme out of AE's prefs, applies themes, and manages backups.</summary>
public sealed class ThemeService
{
    // Prefs-indep-general.txt
    const string MainSection = "Main Pref Section v2";
    const string BrightnessKey = "User Interface Brightness (4) [0.0..1.0]";
    const string LabelColorSection = "Label Preference Color Section 5";
    static readonly string[] LabelTextSections = { "Label Preference Text Section 5", "Label Preference Text Section 7" };

    // Prefs.txt
    const string ExpressionSettingsSection = "Expression Editor Settings (v9)";
    const string ExpressionLegacySection = "Expression Editor Preferences";
    const string CurrentExpressionThemeKey = "Current Expression Theme";
    const string CustomExpressionTheme = "Custom";

    // Debug Database.txt
    static readonly string[] ColorizingFlags = { "Enable_Theme_Colorizing", "Enable_Theme_Color_Menu" };

    public const int LabelCount = 16;

    readonly string _backupRoot;

    public ThemeService(string? backupRoot = null)
    {
        _backupRoot = backupRoot ?? Path.Combine(AppPaths.DataDir, "backups");
    }

    static string LabelColorKey(int i) => $"Label Color ID 2 # {i}";
    static string LabelTextKey(int i) => $"Label Text ID 2 # {i}";
    static string ExpressionThemeSection(string name) => $"Expression Editor Theme (v9) - {name}";

    /// <summary>Snapshot of what AE is currently configured with.</summary>
    public Theme ReadCurrent(AeInstallation ae)
    {
        var general = AePrefsFile.Load(ae.GeneralPrefs);
        var main = AePrefsFile.Load(ae.MainPrefs);
        var theme = new Theme { Name = "Current AE settings", Brightness = general.GetDouble(MainSection, BrightnessKey) ?? 0 };

        var labels = new List<LabelColor>();
        for (var i = 1; i <= LabelCount; i++)
        {
            var bytes = general.GetBytes(LabelColorSection, LabelColorKey(i));
            var color = bytes is { Length: 4 } ? ColorUtil.ToHex(bytes[1], bytes[2], bytes[3]) : Presets.AdobeDefault.Labels![i - 1].Color;
            var name = general.GetString(LabelTextSections[0], LabelTextKey(i)) ?? Presets.AdobeDefault.Labels![i - 1].Name;
            labels.Add(new LabelColor(name, color));
        }
        theme.Labels = labels;

        var current = main.GetString(ExpressionSettingsSection, CurrentExpressionThemeKey) ?? CustomExpressionTheme;
        var section = main.HasSection(ExpressionThemeSection(current)) ? ExpressionThemeSection(current) : ExpressionThemeSection(CustomExpressionTheme);
        var expression = new Dictionary<string, string>();
        foreach (var slot in ExpressionSlot.All)
        {
            var r = main.GetDouble(section, slot.PrefsKey + " R");
            var g = main.GetDouble(section, slot.PrefsKey + " G");
            var b = main.GetDouble(section, slot.PrefsKey + " B");
            if (r == null || g == null || b == null) continue;
            expression[slot.Id] = ColorUtil.ToHex(ToByte(r.Value), ToByte(g.Value), ToByte(b.Value));
        }
        theme.Expression = expression.Count > 0 ? expression : null;

        var db = DebugDatabase.Load(ae.DebugDatabase);
        theme.ThemeColorizingFlags = string.Equals(db.Get(ColorizingFlags[0]), "true", StringComparison.OrdinalIgnoreCase);
        // Interface color isn't in AE's prefs: it's the app's own setting that its loader applies inside AE.
        theme.Interface = InterfaceTintService.ReadConfig() ?? new InterfaceTint { Color = "#808080", Strength = 0 };
        theme.Fonts = InterfaceTintService.ReadFonts();
        theme.Backgrounds = InterfaceTintService.ReadBackgrounds();
        theme.Sounds = RenderSounds.ReadApplied();

        theme.Viewer = new ViewerColors
        {
            Grid = ArgbToHex(general.GetString(MainSection, GridColorKey)) ?? "#008000",
            Guide = ArgbToHex(general.GetString(MainSection, GuideColorKey)) ?? "#20E0FF",
            Background = int.TryParse(main.GetString(MainSection, ViewerBackgroundKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bg) ? bg : -1,
        };
        return theme;
    }

    /// <summary>
    /// What a backup held of the settings this app writes (brightness, labels, expression colors, viewer colors,
    /// colorizing flags), as a theme to apply: putting those back without touching any other preference.
    /// </summary>
    public Theme ReadOriginal(AeInstallation ae, BackupInfo backup)
    {
        var theme = ReadCurrent(new AeInstallation(ae.Version, backup.Path));
        theme.Name = "Before AE Theme Studio";
        // These aren't in After Effects' prefs (ReadCurrent fills them from the app's own files): not part of a backup.
        theme.Interface = null;
        theme.Fonts = null;
        theme.Backgrounds = null;
        theme.Sounds = null;
        theme.Splash = null;
        return theme;
    }

    // Viewer prefs: grid/guide colors in Prefs-indep-general.txt, viewer background in Prefs.txt.
    const string GridColorKey = "Pref_GRID_COLOR";
    const string GuideColorKey = "Pref_GUIDE_COLOR";
    const string ViewerBackgroundKey = "Current Panel Back Color";

    /// <summary>"0xffRRGGBB" → "#RRGGBB".</summary>
    internal static string? ArgbToHex(string? value) =>
        value is { Length: 10 } && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ColorUtil.Normalize("#" + value[4..]) : null;

    internal static string HexToArgb(string hex) => "0xff" + ColorUtil.Normalize(hex)![1..].ToLowerInvariant();

    /// <summary>Backs up the prefs, then writes every non-null part of the theme. AE must be closed.</summary>
    public string Apply(AeInstallation ae, Theme theme, bool checkAeRunning = true)
    {
        if (checkAeRunning && AeInstallation.IsAeRunning())
            throw new InvalidOperationException("After Effects is running. Close it first: AE rewrites its prefs when it quits, which would undo the theme.");

        var backup = Backup(ae);

        var viewer = theme.Viewer;
        if (theme.Brightness != null || theme.Labels != null || viewer?.Grid != null || viewer?.Guide != null)
        {
            var general = AePrefsFile.Load(ae.GeneralPrefs);
            if (theme.Brightness is { } brightness)
                general.SetDouble(MainSection, BrightnessKey, Math.Clamp(brightness, 0, 1));
            if (viewer?.Grid != null && ColorUtil.Normalize(viewer.Grid) != null) general.SetString(MainSection, GridColorKey, HexToArgb(viewer.Grid));
            if (viewer?.Guide != null && ColorUtil.Normalize(viewer.Guide) != null) general.SetString(MainSection, GuideColorKey, HexToArgb(viewer.Guide));

            if (theme.Labels != null)
            {
                if (theme.Labels.Count != LabelCount) throw new ArgumentException($"A theme needs exactly {LabelCount} labels.");
                for (var i = 1; i <= LabelCount; i++)
                {
                    var label = theme.Labels[i - 1];
                    var (r, g, b) = ColorUtil.ParseHex(label.Color);
                    general.SetBytes(LabelColorSection, LabelColorKey(i), new byte[] { 0xFF, r, g, b });
                    var name = string.IsNullOrWhiteSpace(label.Name) ? $"Label {i}" : label.Name.Trim();
                    foreach (var textSection in LabelTextSections)
                        if (textSection == LabelTextSections[0] || general.HasSection(textSection))
                            general.SetString(textSection, LabelTextKey(i), name);
                }
            }
            general.Save();
        }

        if (theme.Expression is { Count: > 0 } expression)
        {
            var main = AePrefsFile.Load(ae.MainPrefs);
            var section = ExpressionThemeSection(CustomExpressionTheme);
            foreach (var slot in ExpressionSlot.All)
            {
                if (!expression.TryGetValue(slot.Id, out var hex) || !ColorUtil.TryParseHex(hex, out var r, out var g, out var b)) continue;
                main.SetDouble(section, slot.PrefsKey + " R", r / 255.0);
                main.SetDouble(section, slot.PrefsKey + " G", g / 255.0);
                main.SetDouble(section, slot.PrefsKey + " B", b / 255.0);
            }
            main.SetString(ExpressionSettingsSection, CurrentExpressionThemeKey, CustomExpressionTheme);
            if (main.HasSection(ExpressionLegacySection))
                main.SetString(ExpressionLegacySection, CurrentExpressionThemeKey, CustomExpressionTheme);
            main.Save();
        }

        if (viewer?.Background is { } background)
        {
            var main = AePrefsFile.Load(ae.MainPrefs);
            main.SetString(MainSection, ViewerBackgroundKey, Math.Clamp(background, -1, 4).ToString(CultureInfo.InvariantCulture));
            main.Save();
        }

        if (theme.ThemeColorizingFlags is { } flags)
        {
            var db = DebugDatabase.Load(ae.DebugDatabase);
            foreach (var flag in ColorizingFlags) db.Set(flag, flags ? "true" : "false");
            db.Save();
        }

        return backup;
    }

    /// <summary>Copies the managed files to a timestamped backup. The very first backup per version is also kept as "original".</summary>
    public string Backup(AeInstallation ae)
    {
        var versionDir = Path.Combine(_backupRoot, ae.Version);
        var original = Path.Combine(versionDir, "original");
        if (!Directory.Exists(original)) CopyManaged(ae, original);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var dir = Path.Combine(versionDir, stamp);
        CopyManaged(ae, dir);
        Prune(versionDir, keep: 30);
        return dir;
    }

    public IReadOnlyList<BackupInfo> ListBackups(AeInstallation ae)
    {
        var versionDir = Path.Combine(_backupRoot, ae.Version);
        if (!Directory.Exists(versionDir)) return Array.Empty<BackupInfo>();
        return Directory.GetDirectories(versionDir)
            .Select(d => new BackupInfo(d, Path.GetFileName(d) == "original", Directory.GetCreationTime(d)))
            .OrderByDescending(b => b.IsOriginal)
            .ThenByDescending(b => b.Created)
            .ToList();
    }

    public void Restore(AeInstallation ae, BackupInfo backup)
    {
        if (AeInstallation.IsAeRunning())
            throw new InvalidOperationException("Close After Effects before restoring a backup.");
        Backup(ae);
        foreach (var target in ae.ManagedFiles)
        {
            var source = Path.Combine(backup.Path, Path.GetFileName(target));
            if (File.Exists(source)) File.Copy(source, target, overwrite: true);
        }
    }

    static void CopyManaged(AeInstallation ae, string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var file in ae.ManagedFiles)
            if (File.Exists(file)) File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
    }

    static void Prune(string versionDir, int keep)
    {
        var old = Directory.GetDirectories(versionDir)
            .Where(d => Path.GetFileName(d) != "original")
            .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .Skip(keep);
        foreach (var dir in old)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    static byte ToByte(double f) => (byte)Math.Clamp(Math.Round(f * 255), 0, 255);
}

public sealed record BackupInfo(string Path, bool IsOriginal, DateTime Created)
{
    public string Label => IsOriginal ? "Original (before AE Theme Studio first touched this version)" : Created.ToString("ddd d MMM yyyy, HH:mm:ss", CultureInfo.CurrentCulture);
}
