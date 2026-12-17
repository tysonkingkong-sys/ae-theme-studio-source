using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace AeThemeStudio.Core;

/// <summary>One After Effects version's preference folder (%APPDATA%\Adobe\After Effects\&lt;version&gt;).</summary>
public sealed record AeInstallation(string Version, string PrefsDir)
{
    public string MainPrefs => Path.Combine(PrefsDir, $"Adobe After Effects {Version} Prefs.txt");
    public string GeneralPrefs => Path.Combine(PrefsDir, $"Adobe After Effects {Version} Prefs-indep-general.txt");
    public string DebugDatabase => Path.Combine(PrefsDir, "Debug Database.txt");

    /// <summary>
    /// False when this version's settings don't say scripts may write files (After Effects starts out that way).
    /// The app's scripts answer through a file, so then After Effects takes a theme but can't say so.
    /// </summary>
    public bool ScriptsMayWrite
    {
        get
        {
            try { return AePrefsFile.Load(MainPrefs).GetRaw("Main Pref Section v2", "Pref_SCRIPTING_FILE_NETWORK_SECURITY") == "\"1\""; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    /// <summary>Files the app may modify (and therefore backs up).</summary>
    public IEnumerable<string> ManagedFiles => new[] { MainPrefs, GeneralPrefs, DebugDatabase };

    /// <summary>"2026 (26.0)" style label. AE 17.x was branded 2020 and 18.x 2021; from 22.x on, version + 2000.</summary>
    public string DisplayName
    {
        get
        {
            if (!System.Version.TryParse(Version, out var v)) return Version;
            int? year = v.Major switch { 17 => 2020, 18 => 2021, >= 22 => 2000 + v.Major, _ => null };
            return year == null ? Version : $"{year} ({Version})";
        }
    }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Adobe", "After Effects");

    public static IReadOnlyList<AeInstallation> Discover(string? root = null)
    {
        root ??= DefaultRoot;
        if (!Directory.Exists(root)) return Array.Empty<AeInstallation>();

        return Directory.GetDirectories(root)
            .Select(dir => new AeInstallation(Path.GetFileName(dir), dir))
            .Where(i => System.Version.TryParse(i.Version, out _) && File.Exists(i.MainPrefs) && File.Exists(i.GeneralPrefs))
            .OrderByDescending(i => System.Version.Parse(i.Version))
            .ToList();
    }

    public static bool IsAeRunning()
    {
        var procs = Process.GetProcessesByName("AfterFX");
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    /// <summary>"26.5" for an AfterFX.exe (its file version), or null if it can't be read.</summary>
    public static string? ExeVersion(string? exe)
    {
        try
        {
            if (exe == null || !File.Exists(exe)) return null;
            var info = FileVersionInfo.GetVersionInfo(exe);
            return info.FileMajorPart > 0 ? $"{info.FileMajorPart}.{info.FileMinorPart}" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The version ("26.5") of the After Effects that's running now, or null (closed, or its file can't be read).</summary>
    public static string? RunningVersion()
    {
        var procs = Process.GetProcessesByName("AfterFX");
        try
        {
            foreach (var p in procs)
            {
                try { if (ExeVersion(p.MainModule?.FileName) is { } v) return v; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
            return null;
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>
    /// True while the running After Effects shows a dialog (Preferences, an alert, Composition Settings…): its main
    /// window is switched off for the duration. Scripts sent then are dropped, each with an error box of AE's own.
    /// </summary>
    public static bool HasOpenDialog()
    {
        var procs = Process.GetProcessesByName("AfterFX");
        var pids = procs.Select(p => (uint)p.Id).ToHashSet();
        foreach (var p in procs) p.Dispose();
        if (pids.Count == 0) return false;
        var blocked = false;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            // An unowned, visible top-level window of AE's that takes no input: something modal is in front of it.
            if (pids.Contains(pid) && IsWindowVisible(hwnd) && GetWindow(hwnd, GwOwner) == IntPtr.Zero && !IsWindowEnabled(hwnd)) blocked = true;
            return !blocked;
        }, IntPtr.Zero);
        return blocked;
    }

    const uint GwOwner = 4;
    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
}
