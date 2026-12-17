using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AeThemeStudio.Mac;

public sealed class App : Application
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            // "--snapshot <folder>": saves pictures of the screens and quits (how the screens get checked).
            var at = Array.IndexOf(desktop.Args ?? Array.Empty<string>(), "--snapshot");
            if (at >= 0 && at + 1 < desktop.Args!.Length) window.Opened += async (_, _) => { await window.SnapshotAsync(desktop.Args[at + 1]); desktop.Shutdown(); };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
