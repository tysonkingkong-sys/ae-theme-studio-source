using System;
using System.IO;

namespace AeThemeStudio.Core;

public static class AppPaths
{
    /// <summary>
    /// Where the app keeps its themes, settings and caches: %APPDATA%\AeThemeStudio. The AETHEMESTUDIO_DATA
    /// environment variable points it elsewhere (the automated tests use a scratch folder, so running them never
    /// touches a real person's themes or settings).
    /// </summary>
    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("AETHEMESTUDIO_DATA") is { Length: > 0 } elsewhere
            ? Path.GetFullPath(elsewhere) // one spelling of the folder everywhere (a short 8.3 name would differ from its long one)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AeThemeStudio");

    public static string ThemesDir => Path.Combine(DataDir, "themes");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
}
