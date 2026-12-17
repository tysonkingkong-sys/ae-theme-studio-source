using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AeThemeStudio.Core;

namespace AeThemeStudio;

public partial class BackupsWindow : Window
{
    readonly ThemeService _service;
    readonly AeInstallation _ae;

    public BackupsWindow(ThemeService service, AeInstallation ae)
    {
        WindowLook.Apply(this);
        InitializeComponent();
        _service = service;
        _ae = ae;
        Heading.Text = $"Backups for After Effects {ae.DisplayName}";
        Reload();
    }

    void Reload()
    {
        var backups = _service.ListBackups(_ae);
        List.ItemsSource = backups;
        if (backups.Count == 0) List.ItemsSource = new[] { new { Label = "No backups yet. One is made automatically the first time you apply a theme." } };
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => RestoreButton.IsEnabled = List.SelectedItem is BackupInfo;

    void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not BackupInfo backup) return;
        try
        {
            _service.Restore(_ae, backup);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Dialogs.Tell(this, "Restore failed", ex.Message);
        }
    }

    /// <summary>Set when the user chose "Restore everything": the main window does it once this one has closed.</summary>
    public bool RestoreEverything { get; private set; }

    void Everything_Click(object sender, RoutedEventArgs e)
    {
        if (AeInstallation.IsAeRunning())
        {
            Dialogs.Tell(this, "Close After Effects first", "After Effects saves its own settings when it quits, and keeps the splash file open while it runs. Close it, then choose Restore everything again.");
            return;
        }
        var answer = Dialogs.Ask(this, "Back to stock After Effects?",
            $"This takes everything AE Theme Studio put into After Effects {_ae.DisplayName} back out:\n\n" +
            "•  the interface colors, font and images, and the startup loader\n" +
            "•  the sounds\n" +
            "•  the loading splash\n" +
            "•  the wallpaper overlay (if it's on)\n" +
            "•  labels, brightness, expression and viewer colors go back to what they were before the first Apply\n\n" +
            "Your other After Effects preferences aren't touched. Your themes stay in the app, and today's settings are backed up first, so you can come back.",
            ("Restore everything", MessageBoxResult.Yes), ("Cancel", MessageBoxResult.Cancel));
        if (answer != MessageBoxResult.Yes) return;
        RestoreEverything = true;
        DialogResult = false;
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.Combine(AppPaths.DataDir, "backups", _ae.Version);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Dialogs.Tell(this, "Couldn't open backups folder", ex.Message);
        }
    }
}
