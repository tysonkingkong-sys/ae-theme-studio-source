using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AeThemeStudio.Controls;
using AeThemeStudio.Core;
using AeThemeStudio.ViewModels;
using Microsoft.Win32;

namespace AeThemeStudio;

/// <summary>A published theme's card in the Library's Community section.</summary>
public sealed class CommunityCard : INotifyPropertyChanged
{
    ImageSource? _cover, _preview;
    bool _coverLoaded, _busy, _previewAsked;

    public CommunityCard(CommunityTheme theme) => Theme = theme;

    public CommunityTheme Theme { get; }
    public string Name => Theme.Name;
    public string Byline => IsAnonymous ? "Shared by someone" : "by " + Theme.Author;
    public bool IsAnonymous => string.IsNullOrWhiteSpace(Theme.Author);
    public event PropertyChangedEventHandler? PropertyChanged;

    void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public ImageSource? Cover { get => _cover; set { _cover = value; Changed(nameof(Cover)); } }
    /// <summary>True until the cover has arrived (or turned out not to exist): a loader holds its place.</summary>
    public bool CoverLoading => !_coverLoaded;
    public void CoverDone() { _coverLoaded = true; Changed(nameof(CoverLoading)); }
    public ImageSource? Preview { get => _preview; set { _preview = value; Changed(nameof(Preview)); Changed(nameof(HasPreview)); } }
    public bool HasPreview => _preview != null;
    /// <summary>True while the theme is being downloaded and added.</summary>
    public bool Busy { get => _busy; set { _busy = value; Changed(nameof(Busy)); } }

    public bool WantsPreview()
    {
        if (_previewAsked || Theme.PreviewUrl == null) return false;
        return _previewAsked = true;
    }
}

public partial class MainWindow
{
    // ---------------------------------------------------------------- Cards: After Effects on hover

    /// <summary>The pointer is on a theme's card: the first time, draw After Effects wearing the theme for it to show.</summary>
    void ThemeCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: ThemeEntry entry } && entry.WantsPreview()) _ = DrawCardPreviewAsync(entry);
    }

    async Task DrawCardPreviewAsync(ThemeEntry entry)
    {
        // A pack that came with its preview (a published theme) shows that; otherwise it's drawn here.
        if (ThemePack.FileIn(entry.Theme.PackDir, ThemePack.PreviewFile) is { } file && await Thumbnails.GetAsync(file, 640) is { } saved)
        {
            entry.Preview = saved;
            return;
        }
        entry.Preview = await RenderAePreviewAsync(entry.Theme, 632, 352);
    }

    /// <summary>
    /// After Effects wearing a theme, as a picture of the given size (the same drawing as the Studio's canvas,
    /// filling the frame). Drawn on your own measured workspace unless <paramref name="layout"/> says otherwise.
    /// </summary>
    async Task<BitmapSource?> RenderAePreviewAsync(Theme theme, int width, int height, AeLayout? layout = null)
    {
        try
        {
            var view = new ThemePreview { Stretch = Stretch.UniformToFill };
            var tint = theme.Interface ?? InterfaceTintService.ReadConfig();
            await view.ShowAsync(layout ?? PreviewLayout(), ThemePreview.ColorsFor(tint), theme.Backgrounds?.AllLayers() ?? new List<ImageLayer>());
            var frame = new Border { Width = width, Height = height, ClipToBounds = true, Background = (Brush)FindResource("Well"), Child = view };
            frame.Measure(new Size(width, height));
            frame.Arrange(new Rect(0, 0, width, height));
            frame.UpdateLayout();
            var picture = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            picture.Render(frame);
            picture.Freeze();
            return picture;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- Updates: newer versions and what changed

    IReadOnlyList<Release>? _releases;

    /// <summary>Reads the published versions and shows the update button when one is newer than this build.</summary>
    async Task<bool> LoadReleasesAsync()
    {
        try { _releases = await Updates.ListAsync(); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { return false; }
        if (_releases.FirstOrDefault() is { } newest && newest.Version > Updates.Current)
        {
            UpdateButton.Content = $"Update to {newest.Version}";
            UpdateButton.Tag = newest;
            UpdateButton.Visibility = Visibility.Visible;
        }
        return true;
    }

    /// <summary>
    /// Downloads the newer version's installer, checks it against the checksum GitHub lists, and runs it: the
    /// installer closes this app, puts the new version in its place and opens it. A release without an installer
    /// opens its page in the browser instead.
    /// </summary>
    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (UpdateButton.Tag is not Release newest) return;
        if (newest.Installer == null)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(newest.Page) { UseShellExecute = true }); }
            catch (Win32Exception) { SetStatus("Couldn't open the download page in your browser.", error: true); }
            return;
        }
        if (!ConfirmLeaveEdits("Updating closes the app and drops the changes.")) return;
        UpdateButton.IsEnabled = false;
        try
        {
            var file = Path.Combine(Path.GetTempPath(), $"AE-Theme-Studio-{newest.Version}-Setup.exe");
            await Updates.DownloadAsync(newest, file, new Progress<double>(p => UpdateButton.Content = $"Downloading {p:P0}"));
            UpdateButton.Content = "Installing…";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /REOPEN=1") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            UpdateButton.Content = $"Update to {newest.Version}";
            UpdateButton.IsEnabled = true;
            SetStatus("The update didn't install: " + ex.Message.Split('\n')[0] + " Nothing was changed.", error: true);
        }
    }

    async void VersionBadge_Click(object sender, RoutedEventArgs e)
    {
        if (_releases == null && !await LoadReleasesAsync())
        {
            Dialogs.Tell(this, "What's new", "Couldn't reach the list of versions. Check your internet connection and try again.");
            return;
        }
        Dialogs.Tell(this, "What's new", "AE Theme Studio is made by yuhframer. It is free software under the GNU General Public License, version 3.\n\n"
            + (_releases!.Count == 0 ? "No versions have been published yet." : string.Join("\n\n", _releases.Select(r =>
            $"Version {r.Version} · {r.Published.ToLocalTime():d MMM yyyy}{(r.Version == Updates.Current ? " · the one you have" : "")}\n{r.Notes}"))));
    }

    // ---------------------------------------------------------------- Community: themes other people published

    ICommunityStore? _community;
    readonly ObservableCollection<CommunityCard> _communityCards = new();
    int _communityLoadGen;

    void InitCommunity()
    {
        _community = CommunityConfig.Open();
        CommunityList.ItemsSource = _communityCards;
        _ = LoadCommunityAsync();
    }

    async void CommunityRefresh_Click(object sender, RoutedEventArgs e) => await LoadCommunityAsync();

    /// <summary>Fills the Community section from the store (or says why it's empty).</summary>
    async Task LoadCommunityAsync()
    {
        if (_community == null)
        {
            CommunityRefreshButton.Visibility = Visibility.Collapsed;
            CommunityNote.Text = "Community themes aren't connected right now. You can still share themes with Export… and Import.";
            CommunityNote.Visibility = Visibility.Visible;
            return;
        }
        var gen = ++_communityLoadGen;
        CommunityRefreshButton.Visibility = Visibility.Visible;
        CommunityRefreshButton.IsEnabled = false;
        CommunityLoader.Visibility = Visibility.Visible;
        CommunityNote.Visibility = Visibility.Collapsed;
        try
        {
            var themes = await _community.ListAsync();
            if (gen != _communityLoadGen) return;
            _communityCards.Clear();
            // What others published is shown cleaned, and not more of it than a list can sensibly hold.
            foreach (var theme in themes.Take(500).Select(t => t.Tidy()))
            {
                var card = new CommunityCard(theme);
                _communityCards.Add(card);
                _ = LoadCardCoverAsync(card);
            }
            ShowSearchWhenNeeded(ThemeList.Items.Count);
            if (themes.Count == 0)
            {
                CommunityNote.Text = "Nobody has published a theme yet. Open one of yours and press Publish to be the first.";
                CommunityNote.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The Community section is other people's servers and files: whatever goes wrong there is a note here,
            // never an error box over the rest of the app.
            if (gen != _communityLoadGen) return;
            _communityCards.Clear();
            var why = ex.Message.Split('\n')[0];
            CommunityNote.Text = $"Couldn't reach {_community.Name}: {(why.Length > 300 ? why[..300] + "…" : why)}";
            CommunityNote.Visibility = Visibility.Visible;
        }
        finally
        {
            if (gen == _communityLoadGen)
            {
                CommunityLoader.Visibility = Visibility.Collapsed;
                CommunityRefreshButton.IsEnabled = true;
            }
        }
    }

    static readonly System.Threading.SemaphoreSlim CoverGate = new(4);

    /// <summary>
    /// A card's cover: four are fetched at a time, read off the UI thread, and kept on disk beside the thumbnails
    /// after the first download (a published cover never changes), so later starts don't download them again.
    /// </summary>
    async Task LoadCardCoverAsync(CommunityCard card)
    {
        if (_community is not { } store) return;
        var address = card.Theme.CoverUrl;
        var kept = Path.Combine(AppPaths.DataDir, "thumbs",
            "cover-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(address)))[..20] + ".jpg");
        await CoverGate.WaitAsync();
        try
        {
            card.Cover = await Task.Run(async () =>
            {
                try
                {
                    if (File.Exists(kept)) return PackImages.FromBytes(File.ReadAllBytes(kept));
                    var bytes = await store.PictureAsync(address);
                    var cover = PackImages.FromBytes(bytes);
                    if (cover != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
                        File.WriteAllBytes(kept, bytes!);
                    }
                    return cover;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            });
        }
        finally
        {
            CoverGate.Release();
            card.CoverDone();
        }
    }

    async void CommunityCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_community == null || sender is not ListBoxItem { DataContext: CommunityCard card } || !card.WantsPreview()) return;
        card.Preview = PackImages.FromBytes(await _community.PictureAsync(card.Theme.PreviewUrl!));
    }

    bool _communityInstalling;

    /// <summary>A click on a published theme: download it, add it to My themes, open it in the Studio.</summary>
    async void CommunityCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) return;
        if (sender is ListBoxItem { DataContext: CommunityCard card }) await InstallCommunityThemeAsync(card);
    }

    async void CommunityList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || CommunityList.SelectedItem is not CommunityCard card) return;
        e.Handled = true;
        await InstallCommunityThemeAsync(card);
    }

    async Task InstallCommunityThemeAsync(CommunityCard card)
    {
        if (_community == null || card.Busy || _communityInstalling) return;
        if (!ConfirmLeaveEdits("Opening another theme drops the changes.")) return;

        // If this community theme is already in My themes, open that copy instead of downloading duplicates.
        var existing = ThemeList.Items.OfType<ThemeEntry>().FirstOrDefault(t =>
            t.Kind == ThemeKind.User && t.Theme.PackDir != null
            && string.Equals(t.Theme.Name, card.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.Theme.Author ?? "", card.Theme.Author ?? "", StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            _listByCode = true;
            try { ThemeList.SelectedItem = existing; }
            finally { _listByCode = false; }
            ShowStudio();
            SetStatus($"“{card.Name}” is already in My themes. Nothing in After Effects changes until you Apply.");
            return;
        }

        var file = Path.Combine(Path.GetTempPath(), "aetheme-" + Guid.NewGuid().ToString("N") + ThemePack.Extension);
        _communityInstalling = true;
        card.Busy = true;
        SetBusy(true);
        try
        {
            SetStatus($"Getting “{card.Name}”…");
            await _community.DownloadAsync(card.Theme, file);
            var path = _library.ImportPack(file);
            RefreshThemeList(path);
            ShowStudio();
            SetStatus($"“{card.Name}”{(card.IsAnonymous ? "" : " " + card.Byline)} is in My themes now. Nothing in After Effects changes until you Apply.", good: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) // someone else's server and file: any failure is a message, not an error box
        {
            SetStatus($"Couldn't add “{card.Name}”: {ex.Message}", error: true);
        }
        finally
        {
            card.Busy = false;
            _communityInstalling = false;
            SetBusy(false);
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    async void CommunityReport_Click(object sender, RoutedEventArgs e)
    {
        if (_community == null || sender is not FrameworkElement { DataContext: CommunityCard card }) return;
        if (Dialogs.Ask(this, "Report this theme?",
                $"Tell whoever runs {_community.Name} that “{card.Name}” shouldn't be there (it's offensive, broken, or someone else's work). Enough reports hide a theme until it's looked at.",
                ("Report", MessageBoxResult.OK), ("Cancel", MessageBoxResult.Cancel)) != MessageBoxResult.OK) return;
        try
        {
            await _community.ReportAsync(card.Theme);
            SetStatus($"Reported “{card.Name}”. Thanks.", good: true);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            SetStatus($"The report didn't go through: {ex.Message}", error: true);
        }
    }

    // ---------------------------------------------------------------- Packs: publish, export, import

    /// <summary>
    /// The theme on screen as a pack file in the temp folder, with its card pictures: the pack's own cover if it
    /// has one, else its splash or biggest art cropped to a card, else After Effects wearing it.
    /// </summary>
    async Task<(string file, byte[] cover, byte[]? preview)> BuildPackAsync(Theme theme)
    {
        // On After Effects' standard workspace, not yours: your measured one shows your own panels' names
        // (plug-ins, workspace names), which don't belong in a picture that's sent or published.
        var rendered = await RenderAePreviewAsync(theme, PackImages.CoverWidth, PackImages.CoverHeight, AeLayout.Standard);
        var preview = rendered == null ? null : PackImages.Jpeg(rendered, 86);
        var ownCover = ThemePack.FileIn(_selected?.Theme.PackDir, ThemePack.CoverFile);
        var art = theme.Splash?.Image is { Length: > 0 } splash && File.Exists(splash) ? splash
            : theme.Backgrounds?.AllLayers().Select(l => l.Path).FirstOrDefault(File.Exists);
        var cover = (ownCover != null ? PackImages.CoverFrom(ownCover) : null) ?? (art != null ? PackImages.CoverFrom(art) : null) ?? preview
            ?? throw new InvalidDataException("This theme has nothing to show on its card: add an image or interface colors first.");

        var folder = Path.Combine(Path.GetTempPath(), "aetheme-" + Guid.NewGuid().ToString("N"));
        var file = folder + ThemePack.Extension;
        try
        {
            await Task.Run(() =>
            {
                ThemePack.Save(theme, folder, cover, preview, forSharing: true);
                ThemePack.Zip(folder, file);
            });
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (new FileInfo(file).Length > ThemePack.MaxPackBytes)
        {
            File.Delete(file);
            throw new InvalidDataException($"With its pictures and sounds this theme is over {ThemePack.MaxPackBytes / 1024 / 1024} MB. Use fewer or smaller images.");
        }
        return (file, cover, preview);
    }

    async void Publish_Click(object sender, RoutedEventArgs e)
    {
        if (_community == null)
        {
            Dialogs.Tell(this, "Community isn't connected right now",
                "Published themes need a community server connection. Until it's available, use Export… to save a theme file you can send directly to someone.");
            return;
        }
        var theme = _editor.ToTheme();
        var answer = PublishDialog.Ask(this, theme.Name, _settings.PublisherName ?? "", _community.Name);
        if (answer is not { } asked) return;
        // One line each, card-sized, whatever was pasted or pushed into the boxes.
        var publish = asked with { Name = CommunityTheme.Label(asked.Name, CommunityTheme.MaxName), Author = CommunityTheme.Label(asked.Author, CommunityTheme.MaxAuthor) };
        if (publish.Name.Length == 0) { SetStatus("Give the theme a name to publish it.", error: true); return; }
        _settings.PublisherName = publish.Author;
        _settings.Save();
        theme.Name = publish.Name;
        theme.Author = publish.Author;

        string? file = null;
        SetBusy(true);
        PublishButton.IsEnabled = false;
        try
        {
            SetStatus($"Packing “{theme.Name}”…");
            var pack = await BuildPackAsync(theme);
            file = pack.file;
            SetStatus($"Publishing “{theme.Name}”…");
            await _community.PublishAsync(pack.file, theme.Name, publish.Author, pack.cover, pack.preview);
            SetStatus($"Published “{theme.Name}”. It's in everyone's Community section now.", good: true);
            await LoadCommunityAsync();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
        {
            SetStatus($"Publishing didn't work: {ex.Message}", error: true);
        }
        finally
        {
            PublishButton.IsEnabled = true;
            SetBusy(false);
            try { if (file != null) File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "AE themes (*.aethemepack;*.aetheme.json;*.json)|*.aethemepack;*.aetheme.json;*.json",
            Title = "Import a theme",
        };
        if (dialog.ShowDialog(this) != true) return;
        ImportFromFile(dialog.FileName, openStudio: true);
    }

    /// <summary>Imports a .aethemepack or theme JSON file (from Import… or by double-clicking it in Explorer).</summary>
    string? _openWhenFree;
    System.Windows.Threading.DispatcherTimer? _openWhenFreeTimer;

    /// <summary>
    /// Opens a double-clicked theme file. While a question or dialog of the app is up, it waits for that to be
    /// answered (the last file asked for wins) instead of stacking another question on top.
    /// </summary>
    public void OpenWhenFree(string file)
    {
        if (!System.Windows.Interop.ComponentDispatcher.IsThreadModal)
        {
            ImportFromFile(file, openStudio: true);
            return;
        }
        _openWhenFree = file;
        _openWhenFreeTimer ??= new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(400), System.Windows.Threading.DispatcherPriority.ApplicationIdle, (_, _) =>
        {
            if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) return;
            _openWhenFreeTimer!.Stop();
            if (_openWhenFree is { } waiting)
            {
                _openWhenFree = null;
                ImportFromFile(waiting, openStudio: true);
            }
        }, Dispatcher);
        _openWhenFreeTimer.Start();
    }

    public void ImportFromFile(string file, bool openStudio = true)
    {
        if (!ConfirmLeaveEdits("Importing a theme opens it and drops your unsaved changes.")) return;
        try
        {
            var isPack = file.EndsWith(ThemePack.Extension, StringComparison.OrdinalIgnoreCase);
            // The same theme file opened again (double-clicked twice, imported last week): show the one already here.
            if (!isPack && _library.FindSame(file) is { } already)
            {
                RefreshThemeList(already);
                if (openStudio) ShowStudio();
                SetStatus($"“{_selected?.Name}” is already in My themes.", good: true);
                return;
            }
            var path = isPack ? _library.ImportPack(file) : _library.Import(file);
            RefreshThemeList(path);
            if (openStudio) ShowStudio();
            var name = _selected?.Path == path ? _selected.Name : Path.GetFileName(file);
            SetStatus(openStudio
                ? $"Imported “{name}”. Nothing in After Effects changes until you Apply."
                : $"Imported “{name}”.", good: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Any file can be dropped here; whatever is wrong with it, say so and carry on.
            SetStatus("Couldn't import " + Path.GetFileName(file) + ". " + ex.Message.Split('\n')[0], error: true);
        }
    }

    bool _exportBusy;

    async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_exportBusy) return;
        var theme = _editor.ToTheme();
        var safeName = string.Concat(theme.Name.Split(Path.GetInvalidFileNameChars())).Trim();
        if (safeName.Length == 0) safeName = "theme";
        var dialog = new SaveFileDialog
        {
            Filter = $"Theme pack, with its pictures and sounds (*{ThemePack.Extension})|*{ThemePack.Extension}|Settings only (*{ThemeLibrary.Extension})|*{ThemeLibrary.Extension}",
            FileName = safeName,
            Title = "Export theme",
        };
        if (dialog.ShowDialog(this) != true) return;
        _exportBusy = true;
        ExportButton.IsEnabled = false;
        SetBusy(true);
        SetStatus($"Exporting “{theme.Name}”…");
        string? built = null;
        try
        {
            if (dialog.FileName.EndsWith(ThemeLibrary.Extension, StringComparison.OrdinalIgnoreCase))
            {
                ThemeLibrary.Write(theme, dialog.FileName);
            }
            else
            {
                var pack = await BuildPackAsync(theme);
                built = pack.file;
                File.Move(pack.file, dialog.FileName, overwrite: true);
            }
            SetStatus($"Exported to {dialog.FileName}", good: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetStatus($"Export failed: {ex.Message.Split('\n')[0]} Try another folder or file name.", error: true);
        }
        finally
        {
            // The pack is built in the temp folder first: when it couldn't be moved to where it was wanted, it goes.
            try { if (built != null && File.Exists(built)) File.Delete(built); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            ExportButton.IsEnabled = true;
            _exportBusy = false;
            SetBusy(false);
        }
    }

    void ExportMac_Click(object sender, RoutedEventArgs e)
    {
        var theme = _editor.ToTheme();
        if (InterfaceTintService.BuildMacZip(theme.Name, theme.Interface) is not { } zip)
        {
            SetStatus("This theme has no interface colors to export for Mac. Switch on its interface colors first.", error: true);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "Zip to open on a Mac (*.zip)|*.zip",
            FileName = string.Concat(theme.Name.Split(Path.GetInvalidFileNameChars())).Trim() + " for Mac",
            Title = "Export for Mac",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllBytes(dialog.FileName, zip);
            SetStatus($"Exported to {dialog.FileName}. On the Mac: unzip it and double-click “Apply theme” with After Effects open.", good: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Export failed: {ex.Message.Split('\n')[0]} Try another folder or file name.", error: true);
        }
    }
}
