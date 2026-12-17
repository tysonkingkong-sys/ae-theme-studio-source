using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AeThemeStudio.Core;

public sealed class AppSettings
{
    public string? LastVersion { get; set; }
    public WallpaperSettings Wallpaper { get; set; } = new();
    public bool SplashShadeLeft { get; set; } = true;
    /// <summary>Show the chips for old and uninstalled After Effects settings folders.</summary>
    public bool ShowOlderVersions { get; set; }
    /// <summary>The guided tour has been shown (it starts by itself only the first time the app runs).</summary>
    public bool TourSeen { get; set; }
    /// <summary>The name last used when publishing a theme (offered again next time).</summary>
    public string? PublisherName { get; set; }

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), Json) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, Json), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class WallpaperSettings
{
    public bool Enabled { get; set; }
    public string? ImagePath { get; set; }
    public double Opacity { get; set; } = 0.12;
    /// <summary>Cover, Contain or Stretch.</summary>
    public string Fit { get; set; } = "Cover";
}
