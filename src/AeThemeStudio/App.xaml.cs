using System;
using System.Linq;
using System.Threading;
using System.Windows;

namespace AeThemeStudio;

public partial class App : Application
{
    Mutex? _singleInstance;
    EventWaitHandle? _showSignal;
    RegisteredWaitHandle? _showWait;
    const string ShowSignalName = "AeThemeStudio.ShowWindow";

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // A command-line run (automation, the elevated helpers) has nobody watching: whatever goes wrong (a file
        // that isn't a theme, a folder that can't be written), it exits with code 3. No error box to hang on, no crash.
        var command = e.Args.Length > 0 && e.Args[0].StartsWith("--", StringComparison.Ordinal) && e.Args[0] is not ("--tray" or "--layout-editor");
        if (!command)
        {
            Start(e);
            return;
        }
        try { Start(e); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try { Console.Error.WriteLine(ex.Message); }
            catch (System.IO.IOException) { }
            Shutdown(3);
        }
    }

    void Start(StartupEventArgs e)
    {

        // Elevated helper for writing the splash into a protected AE folder: do the job, no UI.
        if (e.Args.Length == 2 && e.Args[0] == Core.ElevatedSplashJob.Argument)
        {
            Shutdown(Core.ElevatedSplashJob.Execute(e.Args[1]));
            return;
        }
        // Elevated helper for installing/removing the interface color startup loader.
        if (e.Args.Length > 0 && e.Args[0] == Core.InterfaceTintService.ElevatedArgument)
        {
            Shutdown(Core.InterfaceTintService.ExecuteElevated(e.Args));
            return;
        }
        // Elevated helper for copying WAV sounds into a protected AE sounds folder.
        if (e.Args.Length == 2 && e.Args[0] == Core.RenderSounds.ElevatedArgument)
        {
            Shutdown(Core.RenderSounds.ExecuteElevated(e.Args[1]));
            return;
        }

        // Dev/automation: send a theme's interface colors to the running AE and exit.
        // --live-theme <preset name | .aetheme.json> <AE Support Files dir>
        if (e.Args.Length == 3 && e.Args[0] == "--live-theme")
        {
            Shutdown(LiveTheme(e.Args[1], e.Args[2]));
            return;
        }

        // Apply a whole theme (prefs, interface, images and splash) while AE is closed. --apply-theme <file | preset name>
        if (e.Args.Length == 2 && e.Args[0] == "--apply-theme")
        {
            Shutdown(ApplyThemeClosed(e.Args[1]));
            return;
        }

        // Put a theme's sounds into After Effects; works while AE is open (it reads each file as it plays it).
        // --apply-sounds <file | preset name>. 0 ok, 2 theme not found, 5 no AE install, 7 the sounds failed.
        if (e.Args.Length == 2 && e.Args[0] == "--apply-sounds")
        {
            Shutdown(ApplySounds(e.Args[1]));
            return;
        }

        // Build a theme pack from a folder of images and save it to My themes. --make-pack <folder>
        if (e.Args.Length == 2 && e.Args[0] == "--make-pack")
        {
            try
            {
                var theme = Core.ThemePacks.FromFolder(e.Args[1]);
                new Core.ThemeLibrary().Save(theme);
                Shutdown(0);
            }
            catch (Exception) { Shutdown(1); }
            return;
        }

        // Dev: write a preset as a theme file. --export-preset <name> <file.aetheme.json>
        if (e.Args.Length == 3 && e.Args[0] == "--export-preset")
        {
            var preset = Core.Presets.All.FirstOrDefault(p => string.Equals(p.Name, e.Args[1], StringComparison.OrdinalIgnoreCase));
            if (preset == null) { Shutdown(2); return; }
            Core.ThemeLibrary.Write(preset.Clone(), e.Args[2]);
            Shutdown(0);
            return;
        }

        var openFile = ThemeFileArgument(e.Args);
        var snapshotOnly = e.Args.Contains("--snapshot");
        _singleInstance = new Mutex(true, "AeThemeStudio.SingleInstance", out var isFirst);
        if (!isFirst && !snapshotOnly)
        {
            // Already open (maybe minimized, or in the tray): hand over any double-clicked theme file and bring that window forward.
            if (openFile != null) WritePendingOpenFile(openFile);
            if (!SignalRunningInstance())
                MessageBox.Show("AE Theme Studio is already running. Look for its window, or its icon in the system tray.", "AE Theme Studio");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show($"Something went wrong and this action couldn't finish. The app is still open and your theme is as you left it: try again, and restart the app if it keeps happening.\n\nDetails: {args.Exception.Message}",
                "AE Theme Studio", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var window = new MainWindow();
        if (isFirst && !snapshotOnly) ListenForSecondLaunch(window);
        var snapshot = Array.IndexOf(e.Args, "--snapshot");
        if (snapshot >= 0 && snapshot + 1 < e.Args.Length)
            window.RenderSnapshots(e.Args[snapshot + 1], snapshot + 2 < e.Args.Length ? e.Args[snapshot + 2] : null);
        else if (e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
            window.StartInTray();
        else
        {
            window.Show();
            // --layout-editor: straight into the image layout editor (with what's in After Effects now).
            // --layout-editor [panel]: straight into the editor, optionally with one of your panels picked to style.
            var editorAt = Array.FindIndex(e.Args, a => string.Equals(a, "--layout-editor", StringComparison.OrdinalIgnoreCase));
            if (editorAt >= 0)
            {
                var panel = editorAt + 1 < e.Args.Length && !e.Args[editorAt + 1].StartsWith("--", StringComparison.Ordinal) ? e.Args[editorAt + 1] : null;
                window.Dispatcher.BeginInvoke(() => window.OpenLayoutEditor(panel), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            else if (openFile != null)
            {
                window.Dispatcher.BeginInvoke(() => window.ImportFromFile(openFile, openStudio: true), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
    }

    static string PendingOpenPath => System.IO.Path.Combine(Core.AppPaths.DataDir, "pending-open.txt");

    /// <summary>Returns a double-clicked .aethemepack or .aetheme.json path passed on the command line, if any.</summary>
    internal static string? ThemeFileArgument(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith("-", StringComparison.Ordinal)) continue;
            if ((arg.EndsWith(Core.ThemePack.Extension, StringComparison.OrdinalIgnoreCase)
                    || arg.EndsWith(Core.ThemeLibrary.Extension, StringComparison.OrdinalIgnoreCase))
                && System.IO.File.Exists(arg))
                return arg;
        }
        return null;
    }

    static void WritePendingOpenFile(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Core.AppPaths.DataDir);
            System.IO.File.WriteAllText(PendingOpenPath, path, new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException) { }
    }

    static string? TakePendingOpenFile()
    {
        try
        {
            if (!System.IO.File.Exists(PendingOpenPath)) return null;
            var path = System.IO.File.ReadAllText(PendingOpenPath).Trim();
            System.IO.File.Delete(PendingOpenPath);
            return ThemeFileArgument(new[] { path });
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException) { return null; }
    }

    /// <summary>Second launch: asks the copy that's already running to show its window. False if it couldn't be reached.</summary>
    static bool SignalRunningInstance()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ShowSignalName, out var signal)) return false;
            using (signal)
            {
                // Windows only lets the foreground process hand the foreground over: this launch is it right now.
                foreach (var other in System.Diagnostics.Process.GetProcessesByName(System.Diagnostics.Process.GetCurrentProcess().ProcessName))
                {
                    if (other.Id != Environment.ProcessId) AllowSetForegroundWindow(other.Id);
                    other.Dispose();
                }
                return signal.Set();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or InvalidOperationException) { return false; }
    }

    /// <summary>First launch: waits for later launches' signal and shows the main window each time one arrives.</summary>
    void ListenForSecondLaunch(MainWindow window)
    {
        try
        {
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal,
                (_, _) => window.Dispatcher.BeginInvoke(() =>
                {
                    window.BringToFront();
                    if (TakePendingOpenFile() is { } file) window.OpenWhenFree(file);
                }), null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or WaitHandleCannotBeOpenedException) { }
    }

    static int ApplySounds(string nameOrPath)
    {
        var theme = System.IO.File.Exists(nameOrPath)
            ? Core.ThemeLibrary.Read(nameOrPath)
            : Core.Presets.All.FirstOrDefault(p => string.Equals(p.Name, nameOrPath, StringComparison.OrdinalIgnoreCase))?.Clone();
        if (theme == null) return 2;
        var ae = Core.AeInstallation.Discover().Where(a => Core.SplashService.FindDll(a) != null)
            .OrderByDescending(a => Version.TryParse(a.Version, out var v) ? v : new Version(0, 0)).FirstOrDefault();
        if (ae == null) return 5;
        var supportDir = System.IO.Path.GetDirectoryName(Core.SplashService.FindDll(ae))!;
        return System.Threading.Tasks.Task.Run(() => Core.RenderSounds.ApplyAsync(supportDir, theme.Sounds)).GetAwaiter().GetResult() == null ? 0 : 7;
    }

    /// <summary>0 ok, 2 theme not found, 4 AE is running, 5 no AE install, 6 splash failed (the rest applied).</summary>
    static int ApplyThemeClosed(string nameOrPath)
    {
        var theme = System.IO.File.Exists(nameOrPath)
            ? Core.ThemeLibrary.Read(nameOrPath)
            : Core.Presets.All.FirstOrDefault(p => string.Equals(p.Name, nameOrPath, StringComparison.OrdinalIgnoreCase))?.Clone();
        if (theme == null) return 2;
        if (Core.AeInstallation.IsAeRunning()) return 4;
        var ae = Core.AeInstallation.Discover().Where(a => Core.SplashService.FindDll(a) != null)
            .OrderByDescending(a => Version.TryParse(a.Version, out var v) ? v : new Version(0, 0)).FirstOrDefault();
        if (ae == null) return 5;

        Core.InterfaceTintService.ForAe(ae.Version);
        new Core.ThemeService().Apply(ae, theme);
        var dll = Core.SplashService.FindDll(ae)!;
        if (theme.Interface != null || theme.Fonts != null || theme.Backgrounds != null)
        {
            Core.InterfaceTintService.WriteConfig(theme.Interface is { Strength: > 0 } ? theme.Interface : null, theme.Fonts, theme.Backgrounds);
            // Keep AE's startup loader current (an older copy lacks newer safety checks), where it can be written.
            var support = System.IO.Path.GetDirectoryName(dll)!;
            if (System.IO.File.Exists(Core.InterfaceTintService.StartupScriptPath(support)) && !Core.InterfaceTintService.IsStartupInstalled(support)
                && Core.InterfaceTintService.CanWriteStartup(support))
                Core.InterfaceTintService.SetStartup(support, install: true);
        }

        if (theme.Sounds != null && System.Threading.Tasks.Task.Run(() => Core.RenderSounds.ApplyAsync(System.IO.Path.GetDirectoryName(dll)!, theme.Sounds)).GetAwaiter().GetResult() != null) return 7;

        if (theme.Splash == null) return 0;
        var image = Overlay.WallpaperOverlay.LoadImage(theme.Splash.Image);
        if (image == null) return 6;
        var slots = Core.SplashService.ReadSlots(dll);
        var pngs = slots.ToDictionary(s => s.Name,
            s => Core.SplashRenderer.EncodePng(Core.SplashRenderer.Render(image, Core.SplashRenderer.Decode(s.Png), theme.Splash.ShadeLeft, Core.MediaFiles.AppIcon(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dll)!, "AfterFX.exe")))));
        var splash = new Core.SplashService();
        splash.PrepareBackups(dll, slots);
        string? error = null;
        if (Core.SplashService.IsWritable(dll)) Core.SplashService.Install(dll, pngs);
        else error = System.Threading.Tasks.Task.Run(() => Core.ElevatedSplashJob.RunAsync(dll, pngs)).GetAwaiter().GetResult();
        if (error != null) return 6;
        splash.RecordApplied(dll, pngs);
        return 0;
    }

    static int LiveTheme(string nameOrPath, string supportFilesDir)
    {
        try
        {
            // "Name@0.6" overrides the vibrance, "Name@0.6@0.5" also the text color.
            var parts = nameOrPath.Split('@');
            nameOrPath = parts[0];
            double? Num(int i) => i < parts.Length && double.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
            var vibrance = Num(1);
            var textColor = Num(2);
            var theme = System.IO.File.Exists(nameOrPath)
                ? Core.ThemeLibrary.Read(nameOrPath)
                : Core.Presets.All.FirstOrDefault(p => string.Equals(p.Name, nameOrPath, StringComparison.OrdinalIgnoreCase))?.Clone();
            if (theme == null) return 2;
            if (vibrance != null && theme.Interface != null) theme.Interface.Vibrance = vibrance.Value;
            if (textColor != null && theme.Interface != null) theme.Interface.TextColor = textColor.Value;
            // The settings of the After Effects in that folder.
            Core.InterfaceTintService.ForAe(System.Diagnostics.FileVersionInfo.GetVersionInfo(System.IO.Path.Combine(supportFilesDir, "AfterFX.exe")).FileMajorPart.ToString());
            Core.InterfaceTintService.WriteConfig(theme.Interface, theme.Fonts, theme.Backgrounds);
            // AfterFX.exe -r would start After Effects if it's closed; then the config alone is enough (the
            // startup loader reads it).
            if (!Core.AeInstallation.IsAeRunning()) return 0;
            var status = System.Threading.Tasks.Task.Run(() => Core.InterfaceTintService.ApplyLiveAsync(supportFilesDir)).GetAwaiter().GetResult();
            return status.Ok ? 0 : 1;
        }
        catch (Exception)
        {
            return 3;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showWait?.Unregister(null);
        _showSignal?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
