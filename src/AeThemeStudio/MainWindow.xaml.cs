using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AeThemeStudio.Controls;
using AeThemeStudio.Core;
using AeThemeStudio.Overlay;
using AeThemeStudio.ViewModels;
using Microsoft.Win32;

namespace AeThemeStudio;

public partial class MainWindow : Window
{
    readonly ThemeService _service = new();
    readonly ThemeLibrary _library = new();
    readonly EditorState _editor = new();
    readonly AppSettings _settings = AppSettings.Load();
    IReadOnlyList<AeInstallation> _installs = AeInstallation.Discover();
    readonly WallpaperOverlay _overlay = new();
    readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    readonly SplashService _splash = new();

    AeInstallation? _ae;
    Theme _current = Presets.AdobeDefault;
    ThemeEntry? _selected;
    bool _aeRunning;
    (AeInstallation ae, Theme theme)? _pending;
    TrayIcon? _tray;
    bool _exiting;
    string? _splashDll;
    IReadOnlyList<SplashService.Slot>? _splashSlots;
    bool _splashBusy;
    string? _supportDir;
    InterfaceTintService.Compatibility? _tintSupport;
    bool _tintBusy;

    public MainWindow()
    {
        WindowLook.Apply(this, "Rail");
        InitializeComponent();
        FitWindowToWorkArea();
        DataContext = _editor;
        _editor.Changed += (_, _) => RebuildPreviews();
        _editor.Changed += (_, _) => QueueThemePreview();
        _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); UpdateAccent(); _ = RefreshThemePreviewAsync(); RefreshThemeSplashPreview(); RefreshReadability(); };
        Loaded += (_, _) => { SizePreview(); QueueThemePreview(); Arrive(); _ = RefreshWorkspaceAsync(); if (!InterfaceTintService.Offline) _ = LoadReleasesAsync(); };
        // Back from After Effects (where panels may have moved or the workspace changed): look again.
        Activated += (_, _) => _ = RefreshWorkspaceAsync();
        StateChanged += (_, _) => OnWindowStateChanged();
        Tabs.SelectionChanged += Tabs_SelectionChanged;
        InitCommunity();
        SizeChanged += (_, _) => SizePreview();
        // Hover the "v4" badge to see which build this is (an old copy of the exe looks the same otherwise); click it for the update log.
        try
        {
            if (Environment.ProcessPath is { } exePath)
                VersionBadge.ToolTip = $"AE Theme Studio {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} by yuhframer · built {File.GetLastWriteTime(exePath):d MMM yyyy, HH:mm}. Click to see what's new.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _editor.Changed += (_, _) => OnEditorChanged();
        _editor.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(EditorState.LiveInAe)) { LiveSwitched(); UpdateLivePulse(); } };
        _liveTimer.Tick += LiveTimer_Tick;
        var elements = new ListCollectionView(_editor.ElementSlots);
        elements.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ElementSlot.Group)));
        ElementList.ItemsSource = elements;
        BuildSoundRows();

        BuildVersionChips();
        UpdateWallpaperButton();
        _overlay.Update(_settings.Wallpaper);

        _statusTimer.Tick += (_, _) => PollAe();
        _statusTimer.Start();
        PollAe();

        Closing += OnClosing;
    }

    // ---------------------------------------------------------------- AE versions

    /// <summary>Keeps the initial window inside smaller laptop screens (e.g. 1080p at 150% DPI) so the status bar and Backups stay visible.</summary>
    void FitWindowToWorkArea()
    {
        var work = SystemParameters.WorkArea;
        if (work.Width > 0 && Width > work.Width - 24) Width = Math.Max(MinWidth, work.Width - 24);
        if (work.Height > 0 && Height > work.Height - 24) Height = Math.Max(MinHeight, work.Height - 24);
        if (work.Width > 0 && MinWidth > work.Width) MinWidth = Math.Max(640, work.Width - 16);
        if (work.Height > 0 && MinHeight > work.Height) MinHeight = Math.Max(480, work.Height - 16);
    }

    void BuildVersionChips()
    {
        VersionChips.Children.Clear();
        _olderChips.Clear();
        _olderToggle = null;
        if (_installs.Count == 0)
        {
            VersionChips.Children.Add(new TextBlock
            {
                Text = "No After Effects settings found yet. Open After Effects once, close it, then check again.",
                Foreground = (Brush)FindResource("Warn"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 10, 4),
            });
            var recheck = new Button
            {
                Content = "Check again",
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 2, 0, 2),
                ToolTip = "Look for After Effects installations again",
            };
            recheck.Click += (_, _) => RediscoverInstalls(announce: true);
            VersionChips.Children.Add(recheck);
            ApplyButton.IsEnabled = false;
            UpdateApplyButton();
            RefreshThemeList(null);
            return;
        }
        ApplyButton.IsEnabled = true;

        // Which prefs folder the installed After Effects really uses: AE keeps the older ones around after an
        // update (26.0 next to 26.5), and a theme written into one of those changes nothing you can see.
        bool Live(AeInstallation i) => InstalledVersion(i) == i.Version;
        // The After Effects that's open now wins, then the version picked last time (unless an update left it
        // behind), then the newest installed one.
        var running = AeInstallation.RunningVersion();
        var initial = _installs.FirstOrDefault(i => i.Version == running)
            ?? _installs.FirstOrDefault(i => i.Version == _settings.LastVersion && Live(i))
            ?? _installs.FirstOrDefault(Live)
            ?? _installs.FirstOrDefault(i => i.Version == _settings.LastVersion)
            ?? _installs[0];
        foreach (var install in _installs)
        {
            var installed = InstalledVersion(install);
            var chip = new RadioButton
            {
                Content = installed == install.Version ? install.DisplayName
                    : installed != null ? install.DisplayName + " · old settings"
                    : install.DisplayName + " · not installed",
                ToolTip = installed == install.Version ? $"After Effects {install.DisplayName}, installed on this PC."
                    : installed != null ? $"Settings left over from After Effects {install.Version}. The installed After Effects is {installed}, which uses its own settings: pick that one to theme it."
                    : $"Settings from After Effects {install.Version}, which isn't installed any more. Labels and expression colors can still be written, but there's no After Effects to show them.",
                GroupName = "ae-version",
                Style = (Style)FindResource("Chip"),
                Margin = new Thickness(0, 2, 6, 2), // room between lines when the chips wrap
                Tag = install,
                IsChecked = install == initial,
            };
            chip.Checked += (s, _) => VersionChip_Checked((RadioButton)s);
            VersionChips.Children.Add(chip);
            // Settings left behind by an update, or of a removed version: rarely wanted, so tucked away
            // (the one in use always shows).
            if (installed != install.Version && install != initial) _olderChips.Add(chip);
        }
        if (_olderChips.Count > 0)
        {
            _olderToggle = new Button
            {
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 2, 6, 2),
                ToolTip = "Settings folders After Effects left behind after an update, and ones of versions that aren't installed",
            };
            _olderToggle.Click += (_, _) =>
            {
                _settings.ShowOlderVersions = !_settings.ShowOlderVersions;
                _settings.Save();
                UpdateOlderChips();
            };
            VersionChips.Children.Add(_olderToggle);
            UpdateOlderChips();
        }
        SelectInstall(initial);
    }

    void RediscoverInstalls(bool announce)
    {
        _installs = AeInstallation.Discover();
        BuildVersionChips();
        if (!announce) return;
        if (_installs.Count > 0)
            SetStatus($"Found After Effects {_ae?.DisplayName}. You're ready to apply themes.", good: true);
        else
            SetStatus("Still no After Effects settings found. Make sure After Effects has been opened and closed at least once.", error: true);
    }

    readonly List<RadioButton> _olderChips = new();
    Button? _olderToggle;

    void UpdateOlderChips()
    {
        var show = _settings.ShowOlderVersions;
        foreach (var chip in _olderChips)
            chip.Visibility = show || chip.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (_olderToggle != null)
            _olderToggle.Content = show ? "Hide older" : $"Show {_olderChips.Count} older";
    }

    /// <summary>The version of the After Effects installed for these settings' major version ("26.5"), or null if none is.</summary>
    static string? InstalledVersion(AeInstallation ae) =>
        SplashService.FindDll(ae) is { } dll ? AeInstallation.ExeVersion(Path.Combine(Path.GetDirectoryName(dll)!, "AfterFX.exe")) : null;

    /// <summary>
    /// Before writing a theme: if the After Effects that's open isn't the version picked above, offer to switch to
    /// it. False = the user cancelled.
    /// </summary>
    bool ConfirmTargetVersion()
    {
        if (_ae == null || AeInstallation.RunningVersion() is not { } running || running == _ae.Version) return true;
        if (_installs.FirstOrDefault(i => i.Version == running) is not { } open) return true;
        var answer = Dialogs.Ask(this, "Which After Effects?",
            $"After Effects {open.DisplayName} is open, but the theme would go to {_ae.DisplayName}, which is a different set of settings.",
            ($"Switch to {open.DisplayName}", MessageBoxResult.Yes), ($"Keep {_ae.DisplayName}", MessageBoxResult.No), ("Cancel", MessageBoxResult.Cancel));
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes)
        {
            // Keep the theme being edited on screen: only the target changes.
            _keepEditorOnSwitch = true;
            try
            {
                foreach (var chip in VersionChips.Children.OfType<RadioButton>())
                    if (ReferenceEquals(chip.Tag, open)) chip.IsChecked = true; // runs SelectInstall
            }
            finally { _keepEditorOnSwitch = false; }
        }
        return true;
    }

    bool _keepEditorOnSwitch;
    bool _revertingChip;

    /// <summary>
    /// Another After Effects version picked: the theme list is reloaded for it, so unsaved edits are asked about
    /// first (Cancel puts the previous version's chip back).
    /// </summary>
    void VersionChip_Checked(RadioButton chip)
    {
        if (_revertingChip) return;
        var install = (AeInstallation)chip.Tag;
        if (!_keepEditorOnSwitch && _ae != null && install != _ae && IsDirty)
        {
            // Stay on the current version until the question is answered (asked once this click is done, not inside it).
            CheckVersionChip(_ae);
            Dispatcher.BeginInvoke(() =>
            {
                if (!ConfirmLeaveEdits("Switching After Effects versions reloads the themes.")) return;
                CheckVersionChip(install, quietly: false);
            });
            return;
        }
        SelectInstall(install);
    }

    /// <summary>Checks a version's chip; quietly = without running the switch (to put the previous one back).</summary>
    void CheckVersionChip(AeInstallation install, bool quietly = true)
    {
        _revertingChip = quietly;
        try
        {
            foreach (var other in VersionChips.Children.OfType<RadioButton>())
                if (ReferenceEquals(other.Tag, install)) other.IsChecked = true;
        }
        finally { _revertingChip = false; }
    }

    void SelectInstall(AeInstallation ae)
    {
        _ae = ae;
        InterfaceTintService.ForAe(ae.Version); // its own colors, font and images
        UpdateOlderChips();
        _settings.LastVersion = ae.Version;
        _settings.Save();
        ReadCurrentFromAe();
        if (!_keepEditorOnSwitch) RefreshThemeList(selectPath: null, selectCurrent: true);
        UpdateApplyButton();
        LoadSplash();
        LoadInterfaceTint();
    }

    void ReadCurrentFromAe()
    {
        if (_ae == null) return;
        try
        {
            _current = _service.ReadCurrent(_ae);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            _current = Presets.AdobeDefault.Clone();
            SetStatus($"Couldn't read AE {_ae.DisplayName} prefs: {ex.Message}", error: true);
        }
    }

    // ---------------------------------------------------------------- Theme list

    void RefreshThemeList(string? selectPath, bool selectCurrent = false, string? selectBuiltIn = null)
    {
        var entries = new List<ThemeEntry>();
        if (_ae != null) entries.Add(new ThemeEntry(_current, ThemeKind.Current));
        entries.AddRange(Presets.All.Select(p => new ThemeEntry(p, ThemeKind.BuiltIn)));
        entries.AddRange(_library.List().Select(t => new ThemeEntry(t.theme, ThemeKind.User, t.path)));

        // One gallery, in this order: what After Effects has now, the built-in themes, then yours (each card says which).
        var view = new ListCollectionView(entries);
        SearchBox.Text = ""; // a rebuilt list shows everything, so the theme picked below is always in it
        ShowSearchWhenNeeded(entries.Count);
        // The app picks the row here (after a save, an apply, a version switch): no "keep your changes?" question.
        _listByCode = true;
        try
        {
            ThemeList.ItemsSource = view;
            var target = selectPath != null ? entries.FirstOrDefault(e => string.Equals(e.Path, selectPath, StringComparison.OrdinalIgnoreCase))
                : selectBuiltIn != null ? entries.FirstOrDefault(e => e.Kind == ThemeKind.BuiltIn && e.Name == selectBuiltIn)
                : selectCurrent ? entries.FirstOrDefault(e => e.Kind == ThemeKind.Current)
                : null;
            ThemeList.SelectedItem = target ?? entries.FirstOrDefault();
        }
        finally { _listByCode = false; }
    }

    // ---------------------------------------------------------------- Unsaved changes

    // The theme as it was loaded or last saved (its JSON): anything else on screen is an unsaved edit.
    string _baseline = "";
    int _cleanGen;
    bool _listByCode;
    bool _keepEditorOnRefresh;
    bool _revertingSelection;

    bool IsDirty => ThemeLibrary.Fingerprint(_editor.ToTheme()) != _baseline;

    void MarkClean()
    {
        var gen = ++_cleanGen;
        _baseline = ThemeLibrary.Fingerprint(_editor.ToTheme());
        UpdateEditedBadge();
        // Some controls write a value back once they're drawn (a dropdown picking its item): count that as loaded too,
        // unless the user already edited something in the meantime.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (gen != _cleanGen) return;
            _baseline = ThemeLibrary.Fingerprint(_editor.ToTheme());
            UpdateEditedBadge();
        });
    }

    void OnEditorChanged()
    {
        _cleanGen++;
        UpdateEditedBadge();
        RefreshSoundUi();
        if (_editor.LiveInAe) QueueLivePush();
    }

    void ThemeNameBox_LostFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_editor.Name)) _editor.Name = "Untitled";
    }

    /// <summary>On the Colors tab: which of the theme's text is hard to read against what it sits on (full color themes only).</summary>
    void RefreshReadability()
    {
        // The contrast findings of the interface colors, by their names ("text on panel: 3.1:1 (needs 7:1) …").
        var hard = ColorTheory.Check(_editor.ToTheme()).Where(i => i.Contains(":1 (needs") && !i.StartsWith("expression")).Select(i => i[..i.IndexOf(':')]).ToList();
        ReadabilityRow.Visibility = hard.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReadabilityText.Text = "Hard to read in After Effects: " + string.Join(", ", hard) + ".";
    }

    void FixReadability_Click(object sender, RoutedEventArgs e)
    {
        var theme = _editor.ToTheme();
        ColorTheory.Repair(theme);
        _editor.Load(theme, _current);
        // Loading is silent, so say what an edit would have said.
        RebuildPreviews();
        QueueThemePreview();
        OnEditorChanged();
        SetStatus("Adjusted the colors that were hard to read. Save or Apply to keep them.", good: true);
    }

    void UpdateEditedBadge()
    {
        var dirty = IsDirty;
        var shown = EditedBadge.Visibility == Visibility.Visible;
        EditedBadge.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        if (dirty && !shown && IsLoaded) Motion.Enter(EditedBadge, ms: 160);
        EditedText.Text = _editor.LiveInAe ? "Not saved, showing in AE" : "Not saved";
    }

    /// <summary>
    /// Before the edits on screen would be thrown away: keep them (save to My themes), drop them, or stay.
    /// True = go ahead (saved or discarded).
    /// </summary>
    bool _confirmingLeave;

    bool ConfirmLeaveEdits(string leaving)
    {
        if (!IsDirty) return true;
        // The question is already on screen (asked by a click, then again from the tray or a double-clicked file):
        // one question, one answer. Whatever asked second doesn't go ahead.
        if (_confirmingLeave) return false;
        _confirmingLeave = true;
        MessageBoxResult answer;
        var name = string.IsNullOrWhiteSpace(_editor.Name) ? "this theme" : $"“{_editor.Name.Trim()}”";
        try
        {
            answer = Dialogs.Ask(this, "Keep your changes?",
                $"You changed {name} and haven't saved it. {leaving}" +
                (_editor.LiveInAe ? "\n\nLive in AE is on, so After Effects is showing these changes; switching it off puts back what AE had." : ""),
                ("Save to My themes", MessageBoxResult.Yes), ("Don't save", MessageBoxResult.No), ("Cancel", MessageBoxResult.Cancel));
        }
        finally { _confirmingLeave = false; }
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes) return SaveTheme() != null;
        _baseline = ThemeLibrary.Fingerprint(_editor.ToTheme()); // dropped: nothing left to ask about
        return true;
    }

    void ThemeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_revertingSelection || ThemeList.SelectedItem is not ThemeEntry entry) return;
        // The open theme picked again (a search had hidden its card): it stays as it is, edits and all.
        if (ReferenceEquals(entry, _selected)) return;

        // Picking another theme while this one has unsaved edits: stay on it until the question is answered.
        if (!_listByCode && _selected != null && !ReferenceEquals(entry, _selected) && IsDirty)
        {
            var previous = _selected;
            var target = (entry.Kind, entry.Path, entry.Name);
            _revertingSelection = true;
            ThemeList.SelectedItem = previous;
            _revertingSelection = false;
            Dispatcher.BeginInvoke(() =>
            {
                if (!ConfirmLeaveEdits("Switching themes drops the changes.")) return;
                // Saving rebuilt the list: find the theme that was clicked in the new one.
                var again = ThemeList.Items.OfType<ThemeEntry>().FirstOrDefault(t => t.Kind == target.Kind && t.Path == target.Path && t.Name == target.Name);
                if (again == null) return;
                ThemeList.SelectedItem = again;
                ShowStudio();
            });
            return;
        }

        _selected = entry;
        DeleteButton.IsEnabled = entry.Kind == ThemeKind.User;
        SaveButton.Content = entry.Kind == ThemeKind.User ? "Save" : "Save a copy"; // anything else becomes a new theme of yours
        // After an apply the list is rebuilt to show AE's new settings; the theme being edited stays as it is.
        if (_keepEditorOnRefresh) return;
        var theme = entry.Theme.Clone();
        _editor.Load(theme, _current);
        MarkClean();
        UpdateAccent();
        if (IsLoaded)
        {
            Motion.Enter(TitleRow, ms: 280);
            // The old picture steps back until the new theme's is drawn (RefreshThemePreviewAsync brings it up).
            Motion.FadeTo(Preview, 0.25, 140);
            AwaitPreview();
        }
        SetStatus(entry.Kind switch
        {
            ThemeKind.Current => _ae == null ? "These are After Effects' current settings."
                : $"What After Effects {_ae.DisplayName} is set to now. Open another theme to change it.",
            ThemeKind.BuiltIn => $"Built-in theme “{entry.Name}”. Your changes are saved as a copy in My themes.",
            _ => $"“{entry.Name}” from My themes.",
        });
    }

    // ---------------------------------------------------------------- Previews

    static readonly (string text, string kind)[][] CodeSample =
    {
        new[] { ("// wiggle on the beat", "comment") },
        new[] { ("var", "keyword"), (" amp ", "text"), ("=", "operator"), (" ", "text"), ("40", "number"), (";", "operator") },
        new[] { ("var", "keyword"), (" beat ", "text"), ("=", "operator"), (" ", "text"), ("thisComp", "identifier"), (".", "operator"),
                ("layer", "identifier"), ("(", "operator"), ("\"Audio\"", "string"), (").", "operator"), ("effect", "identifier"),
                ("(", "operator"), ("\"Beat\"", "string"), (")(", "operator"), ("1", "number"), (");", "operator") },
        new[] { ("if", "keyword"), (" (", "operator"), ("time", "identifier"), (" > ", "operator"), ("2.5", "number"), (") ", "operator"), ("{", "braceLight") },
        new[] { ("│   ", "indentGuide"), ("wiggle", "identifier"), ("(", "operator"), ("beat", "text"), (" * ", "operator"), ("4", "number"),
                (", ", "operator"), ("amp", "text"), (");", "operator") },
        new[] { ("}", "braceLight"), (" ", "text"), ("else", "keyword"), (" ", "text"), ("{", "text") },
        new[] { ("│   ", "indentGuide"), ("value", "identifier"), (";", "operator") },
        new[] { ("}", "text"), (" ", "text"), (")", "braceBad"), ("   ", "text"), ("// stray paren", "comment") },
    };

    void RebuildPreviews()
    {
        RebuildTintPreview();
        if (_editor.Expression.Count == 0) return;
        SolidColorBrush Slot(string id) => _editor.ExpressionSlot(id).Brush;

        CodePreview.Background = Slot("background");
        CodeLines.Children.Clear();
        for (var i = 0; i < CodeSample.Length; i++)
        {
            var row = new Grid { Background = i == 2 ? WithAlpha(Slot("selection"), 0xB0) : Brushes.Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock
            {
                Text = (i + 1).ToString(),
                Foreground = Slot("lineNumbers"),
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 14, 2),
            });
            var code = new TextBlock { Margin = new Thickness(0, 2, 12, 2), TextWrapping = TextWrapping.NoWrap };
            foreach (var (text, kind) in CodeSample[i]) code.Inlines.Add(new Run(text) { Foreground = Slot(kind) });
            Grid.SetColumn(code, 1);
            row.Children.Add(code);
            CodeLines.Children.Add(row);
        }

        // Timeline: one bar per label, at pseudo-random but stable offsets.
        var bars = new List<UIElement>();
        foreach (var label in _editor.Labels)
        {
            var row = new Grid { Height = 22 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5 + (label.Index * 37) % 40, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(25 + (label.Index * 53) % 45, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10 + (label.Index * 29) % 30, GridUnitType.Star) });

            var name = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            name.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = label.Brush, Margin = new Thickness(0, 0, 8, 0) });
            name.Children.Add(new TextBlock { Text = label.Name, Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)), FontSize = 12 });
            row.Children.Add(name);

            var bar = new Border { Background = WithAlpha(label.Brush, 0xC8), CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 4, 0, 4) };
            Grid.SetColumn(bar, 2);
            row.Children.Add(bar);
            bars.Add(row);
        }
        TimelinePreview.ItemsSource = bars;
    }

    static Brush WithAlpha(SolidColorBrush brush, byte alpha)
    {
        var c = brush.Color;
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ColorSlot slot } button) return;
        ColorPickerWindow.Open(this, button, slot.Hex, hex => slot.Hex = hex);
    }

    void ElementReset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ElementSlot slot }) _editor.ResetElement(slot);
    }

    void TextHueAuto_Click(object sender, RoutedEventArgs e) => _editor.ResetTextHue();

    // ---------------------------------------------------------------- Background image layers

    /// <param name="loops">Background layers can also be a loop (an animated GIF or a short video).</param>
    string? PickImage(string title, bool loops = false)
    {
        var dialog = new OpenFileDialog
        {
            Filter = loops ? MediaFiles.DialogFilter
                           : "Images (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff",
            Title = title,
        };
        return dialog.ShowDialog(this) == true ? UsableImage(dialog.FileName, loops) : null;
    }

    /// <summary>The file if it's a picture (or loop) the app can use, else null with the reason in the status bar.</summary>
    string? UsableImage(string file, bool loops)
    {
        if (loops && MediaFiles.IsAnimated(file))
        {
            if (!MediaFiles.Sendable(file))
            {
                SetStatus("That loop is too big (up to 300 MB; a few seconds is plenty).", error: true);
                return null;
            }
            // A video Windows can't even make a picture of (damaged, or a kind it has no decoder for) won't play in
            // After Effects either: say so now instead of at Apply.
            if (MediaFiles.IsVideo(file) && MediaFiles.Still(file) == null)
            {
                SetStatus($"{Path.GetFileName(file)} couldn't be read as a video. Try an MP4 (H.264), or a GIF.", error: true);
                return null;
            }
            return file;
        }
        if (WallpaperOverlay.LoadImage(file) == null)
        {
            SetStatus($"{Path.GetFileName(file)} couldn't be read as an image.", error: true);
            return null;
        }
        return file;
    }

    void LayerAdd_Click(object sender, RoutedEventArgs e) =>
        AddLayer(_editor.Layers.Count >= InterfaceTintService.MaxLayers ? null : PickImage("Add a background image or loop", loops: true));

    /// <summary>Adds a picture or loop (picked, or dropped on the window) to the open theme as an image layer.</summary>
    void AddLayer(string? path)
    {
        if (_editor.Layers.Count >= InterfaceTintService.MaxLayers)
        {
            SetStatus($"Up to {InterfaceTintService.MaxLayers} images.", error: true);
            return;
        }
        if (path == null) return;
        _editor.ChangeBackgrounds = true;
        // The first image goes across all panels; later ones default to the comp viewer if it has none yet.
        var target = _editor.Layers.Count == 0 ? ImageLayer.Window
            : _editor.Layers.Any(l => l.Target == ImageLayer.Viewer) ? ImageLayer.Window : ImageLayer.Viewer;
        _editor.AddLayer(new ImageLayer { Path = path, Target = target, Opacity = target == ImageLayer.Viewer ? 0.8 : 0.35 });
        // Says so: otherwise an earlier "couldn't be read" stays on screen under a picture that did go in.
        SetStatus($"Added {Path.GetFileName(path)}. Use the layout editor to move or resize it.");
    }

    // ---------------------------------------------------------------- Live preview and Try in After Effects

    readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };

    /// <summary>One redraw per interval at most, so the preview follows a drag instead of waiting for it to stop.</summary>
    void QueueThemePreview()
    {
        if (!_previewTimer.IsEnabled) _previewTimer.Start();
    }

    DateTime _workspaceRead = DateTime.MinValue;
    bool _workspaceReading;

    /// <summary>
    /// Keeps the previews on your own workspace: asks the running After Effects where its panels are now and, when
    /// that changed (panels moved, another workspace picked), redraws with it. Not more than every 20 seconds, and
    /// not while a dialog of the app is open (the layout editor reads it itself).
    /// </summary>
    async System.Threading.Tasks.Task RefreshWorkspaceAsync(bool force = false)
    {
        if (_workspaceReading || _exiting || _supportDir == null || !AeInstallation.IsAeRunning()) return;
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) return;
        if (!force && DateTime.UtcNow - _workspaceRead < TimeSpan.FromSeconds(20)) return;
        _workspaceReading = true;
        _workspaceRead = DateTime.UtcNow;
        try
        {
            var json = await InterfaceTintService.ReadPanelLayoutAsync(_supportDir);
            if (json == null || AeLayout.FromPanelsJson(json) is not { Panels.Count: > 0 }) return;
            var prefs = Path.Combine(AppPaths.DataDir, "layout-editor.json");
            System.Text.Json.Nodes.JsonNode? root = null;
            try { if (File.Exists(prefs)) root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(prefs)); }
            catch (System.Text.Json.JsonException) { }
            if (root is not System.Text.Json.Nodes.JsonObject) root = new System.Text.Json.Nodes.JsonObject();
            if (root["LayoutJson"] is System.Text.Json.Nodes.JsonValue was && was.TryGetValue<string>(out var before) && before == json) return;
            root["LayoutJson"] = json;
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(prefs, root.ToJsonString());
            QueueThemePreview();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { _workspaceReading = false; }
    }

    /// <summary>The workspace the preview draws: the one last read from After Effects, else a standard one.</summary>
    static AeLayout PreviewLayout()
    {
        try
        {
            var prefs = Path.Combine(AppPaths.DataDir, "layout-editor.json");
            if (File.Exists(prefs))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(prefs));
                if (doc.RootElement.TryGetProperty("LayoutJson", out var json) && json.ValueKind == System.Text.Json.JsonValueKind.String
                    && AeLayout.FromPanelsJson(json.GetString()!) is { Panels.Count: > 0 } measured)
                    return measured;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        return AeLayout.Standard;
    }

    /// <summary>Redraws the preview from what's being edited: its interface colors (or AE's now), its images and splash.</summary>
    async System.Threading.Tasks.Task RefreshThemePreviewAsync()
    {
        if (PreviewCard.Visibility != Visibility.Visible) return;
        var theme = _editor.ToTheme();
        var tint = theme.Interface ?? (_editor.ChangeInterface ? null : InterfaceTintService.ReadConfig());
        var layers = _editor.CurrentBackgrounds().AllLayers();
        var splash = _editor.ChangeSplash && _editor.SplashImage.Length > 0 ? _editor.SplashImage : null;
        var assets = AssetThumb.For(layers, splash);
        // The same pictures as before stay on screen: a new list would load and fade every one in again.
        if (PreviewAssets.ItemsSource is not IEnumerable<AssetThumb> shown || !shown.Select(a => a.Path + a.Caption).SequenceEqual(assets.Select(a => a.Path + a.Caption)))
            PreviewAssets.ItemsSource = assets;
        var images = assets.Count(a => a.Caption != "Splash screen");
        var sounds = RenderSounds.Count(theme.Sounds);
        var adds = new List<string>();
        if (images > 0) adds.Add(images == 1 ? "1 image" : $"{images} images");
        if (splash != null) adds.Add("a splash screen");
        if (sounds > 0) adds.Add(sounds == 1 ? "1 sound" : $"{sounds} sounds");
        PreviewCaption.Text = (adds.Count == 0 ? "This theme adds no images or sounds."
                : "Adds " + (adds.Count == 1 ? adds[0] : string.Join(", ", adds.Take(adds.Count - 1)) + " and " + adds[^1]) + (assets.Count > 0 ? ":" : "."))
            + (theme.Interface == null && !_editor.ChangeInterface ? " Shown in your current interface colors." : "");
        // Image files that aren't there (moved, deleted, on an unplugged drive) or aren't pictures at all (an empty
        // or half-downloaded file, something else renamed to .png): After Effects would just show nothing.
        var files = layers.Where(l => !l.Hidden && l.Path.Length > 0).Select(l => l.Path).Append(splash ?? "")
            .Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var missing = files.Where(f => !File.Exists(f)).ToList();
        var unreadable = files.Where(f => File.Exists(f) && !MediaFiles.IsVideo(f) && ThemeArt.ImageSize(f) == null).ToList();
        static string Names(List<string> list) => string.Join(", ", list.Take(3).Select(Path.GetFileName)) + (list.Count > 3 ? "…" : "");
        var problems = new List<string>();
        if (missing.Count > 0)
            problems.Add(missing.Count == 1
                ? $"1 image file is missing, so After Effects won't show it: {Names(missing)}"
                : $"{missing.Count} image files are missing, so After Effects won't show them: {Names(missing)}");
        if (unreadable.Count > 0)
            problems.Add(unreadable.Count == 1
                ? $"1 file isn't a picture that can be read, so After Effects won't show it: {Names(unreadable)}"
                : $"{unreadable.Count} files aren't pictures that can be read, so After Effects won't show them: {Names(unreadable)}");
        PreviewMissing.Visibility = problems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewMissing.Text = string.Join("\n", problems);
        PreviewMissing.ToolTip = problems.Count == 0 ? null : string.Join("\n", missing.Concat(unreadable));
        await Preview.ShowAsync(PreviewLayout(), ThemePreview.ColorsFor(tint), layers);
        if (_previewArrives)
        {
            _previewArrives = false;
            PreviewLoader.Visibility = Visibility.Collapsed;
            Motion.FadeTo(Preview, 1, 340);
        }
    }

    bool _previewArrives;

    /// <summary>A new picture is on its way to the stage: the ring turns there until it's drawn (after a beat, so a quick one never shows it).</summary>
    void AwaitPreview()
    {
        _previewArrives = true;
        PreviewLoader.Opacity = 0;
        PreviewLoader.Visibility = Visibility.Visible;
        Motion.Enter(PreviewLoader, delayMs: 180, ms: 220);
    }

    /// <summary>A card's or thumbnail's picture finished loading: it fades in over the loader that held its place.</summary>
    void Picture_TargetUpdated(object? sender, DataTransferEventArgs e)
    {
        if (sender is Image { Source: not null } picture && IsLoaded) Motion.Enter(picture, ms: 300);
    }

    // The picture takes the workspace's shape (AE's window is wide) and all the room the canvas has.
    void PreviewArea_SizeChanged(object sender, SizeChangedEventArgs e) => SizePreview();

    void SizePreview()
    {
        double roomWidth = PreviewGrid.ActualWidth, roomHeight = PreviewGrid.ActualHeight;
        if (roomWidth < 50 || roomHeight < 50) return;
        var w = PreviewLayout().Window;
        var shape = w.H / Math.Max(1.0, w.W); // height per width
        var width = Math.Floor(Math.Min(roomWidth, roomHeight / Math.Max(0.05, shape)));
        PreviewFrame.Width = width;
        PreviewFrame.Height = Math.Floor(width * shape);
    }

    // ---------------------------------------------------------------- Library and Studio

    bool InStudio => StudioView.Visibility == Visibility.Visible;

    DispatcherTimer? _studioClickGuard;

    /// <summary>Opens the selected theme in the Studio: its picture, and the inspector on its Overview.</summary>
    void ShowStudio(bool animate = true)
    {
        if (InStudio) return;
        LibraryView.Visibility = Visibility.Collapsed;
        LibraryBar.Visibility = Visibility.Collapsed;
        StudioView.Visibility = Visibility.Visible;
        StudioBar.Visibility = Visibility.Visible;
        _ = RefreshWorkspaceAsync();
        StudioActions.Visibility = Visibility.Visible;
        Tabs.SelectedIndex = 0;
        if (animate)
        {
            // A double-click on a theme card in the Library opens the Studio on the first click; briefly guard
            // hit-testing so the second click can't accidentally flip a switch or press a button underneath.
            StudioView.IsHitTestVisible = false;
            _studioClickGuard?.Stop();
            _studioClickGuard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _studioClickGuard.Tick += (_, _) => { _studioClickGuard.Stop(); StudioView.IsHitTestVisible = true; };
            _studioClickGuard.Start();
            Motion.Enter(StudioView);
            Motion.Enter(StudioBar);
        }
        else
        {
            StudioView.IsHitTestVisible = true;
        }
        QueueThemePreview();
    }

    /// <summary>Back to all the themes. The open theme stays loaded (and selected), with any changes.</summary>
    void ShowLibrary(bool animate = true)
    {
        if (!InStudio) return;
        _studioClickGuard?.Stop();
        StudioView.IsHitTestVisible = true;
        StudioView.Visibility = Visibility.Collapsed;
        StudioBar.Visibility = Visibility.Collapsed;
        StudioActions.Visibility = Visibility.Collapsed;
        LibraryView.Visibility = Visibility.Visible;
        LibraryBar.Visibility = Visibility.Visible;
        if (animate)
        {
            Motion.Enter(LibraryView);
            Motion.Enter(LibraryBar);
        }
        if (_editor.LiveInAe)
            SetStatus("Live in AE is still on: clicking a theme shows it in After Effects. Open any theme to switch Live in AE off.");
    }

    void Back_Click(object sender, RoutedEventArgs e) => ShowLibrary();

    /// <summary>A click on a theme's card opens it (the click has already selected it, unless unsaved changes are being asked about).</summary>
    void ThemeCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) return;
        if (sender is ListBoxItem { DataContext: ThemeEntry entry } && ReferenceEquals(entry, _selected)) ShowStudio();
    }

    // ---- A card's menu (right-click, or its "…" button). Its actions work on the open theme, which a click on the card made this one.

    void CardMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(ThemeList, (DependencyObject)sender) is not ListBoxItem { ContextMenu: { } menu } card) return;
        card.IsSelected = true;
        menu.PlacementTarget = card;
        menu.IsOpen = true;
    }

    void CardMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        // A card that didn't become the open theme (unsaved changes are still being asked about) gets no menu.
        if (menu.PlacementTarget is not ListBoxItem { DataContext: ThemeEntry entry } || !ReferenceEquals(entry, _selected)) { menu.IsOpen = false; return; }
        ((MenuItem)menu.Items[^1]).IsEnabled = entry.Kind == ThemeKind.User; // Delete: only your own themes
    }

    void CardOpen_Click(object sender, RoutedEventArgs e) => ShowStudio();

    void Duplicate_Click(object sender, RoutedEventArgs e) => SaveTheme(copy: true);

    /// <summary>Enter opens the selected theme, Delete removes it after asking (the arrow keys move between cards).</summary>
    void ThemeList_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_selected == null) return;
        if (e.Key == System.Windows.Input.Key.Enter) ShowStudio();
        else if (e.Key == System.Windows.Input.Key.Delete) Delete_Click(sender, e);
        else return;
        e.Handled = true;
    }

    /// <summary>Ctrl+S saves the open theme, Esc goes back to the themes, Ctrl+F goes to the search box.</summary>
    void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var ctrl = System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control;
        if (ctrl && e.Key == System.Windows.Input.Key.S && InStudio) SaveTheme();
        else if (e.Key == System.Windows.Input.Key.Escape && InStudio && e.OriginalSource is not TextBox) ShowLibrary();
        else if (ctrl && e.Key == System.Windows.Input.Key.F && !InStudio && SearchArea.IsVisible) SearchBox.Focus();
        else return;
        e.Handled = true;
    }

    /// <summary>
    /// Files dropped on the window. A theme file is imported. Pictures become a new theme on the Library, and
    /// image layers of the open theme in the Studio.
    /// </summary>
    async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        if (App.ThemeFileArgument(files) is { } theme) ImportFromFile(theme);
        else if (InStudio)
            foreach (var file in files) AddLayer(UsableImage(file, loops: true));
        else if (!_packBusy && ConfirmLeaveEdits("Making a new theme opens it in the Studio and drops your unsaved changes."))
            await NewThemeFromAsync(files);
    }

    /// <summary>The search box is there once the lists are long enough to lose a theme in.</summary>
    void ShowSearchWhenNeeded(int mine) =>
        SearchArea.Visibility = SearchBox.Text.Length > 0 || mine + _communityCards.Count > 8 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Narrows your themes and the Community's to the names that have the typed text in them.</summary>
    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        var text = SearchBox.Text.Trim();
        bool Has(string name) => name.Contains(text, StringComparison.CurrentCultureIgnoreCase);
        if (ThemeList.ItemsSource is ListCollectionView mine) mine.Filter = text.Length == 0 ? null : o => o is ThemeEntry t && Has(t.Name);
        CollectionViewSource.GetDefaultView(_communityCards).Filter = text.Length == 0 ? null : o => o is CommunityCard c && Has(c.Theme.Name);
        // The open theme's card is lit again when it comes back into view.
        if (ThemeList.SelectedItem == null && _selected != null && ThemeList.Items.Contains(_selected)) ThemeList.SelectedItem = _selected;
    }

    /// <summary>A part of the theme in the Overview: goes to the tab where it's edited (the button's Tag).</summary>
    void Jump_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tab }) return;
        foreach (var item in Tabs.Items.OfType<TabItem>())
            if ((string)item.Header == tab) Tabs.SelectedItem = item;
    }

    // ---------------------------------------------------------------- The window's own title bar

    void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    void CloseWindow_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// A maximized window hangs over the screen's edges by the width of its resize border, so the content steps
    /// in by that much; and the maximize button becomes "restore".
    /// </summary>
    void OnWindowStateChanged()
    {
        var maximized = WindowState == WindowState.Maximized;
        RootGrid.Margin = maximized ? new Thickness(8) : new Thickness(0);
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    // ---------------------------------------------------------------- Live in AE

    // What After Effects had when "Live in AE" was switched on, put back when it's switched off. Kept until that
    // works (a busy AE can refuse), and dropped by Apply: then the theme is AE's own and there's nothing to undo.
    sealed record LiveBackup(InterfaceTint? Tint, UiFonts? Fonts, PanelBackgrounds Images, ThemeSounds? Sounds);
    LiveBackup? _liveBackup;
    bool _liveSoundsChanged;
    string? _liveSoundsSent;
    bool _settingLive;

    readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    bool _livePending;

    /// <summary>Raised after a live update reached After Effects (message, ok): the layout editor shows it.</summary>
    public event Action<string, bool>? LiveLayersSent;

    /// <summary>Sets the switch from code without running its on/off work.</summary>
    void SetLiveSwitch(bool on)
    {
        _settingLive = true;
        try { _editor.LiveInAe = on; }
        finally { _settingLive = false; }
        UpdateEditedBadge();
    }

    async void LiveSwitched()
    {
        if (_settingLive) return;
        await LiveSwitchedAsync();
    }

    async System.Threading.Tasks.Task LiveSwitchedAsync()
    {
        UpdateEditedBadge();
        if (_editor.LiveInAe)
        {
            string? problem = _supportDir == null || !AeInstallation.IsAeRunning() ? "Open After Effects first: Live in AE shows your changes in the running After Effects."
                : AeInstallation.HasOpenDialog() ? InterfaceTintService.DialogOpenMessage : null;
            if (problem != null)
            {
                SetLiveSwitch(false);
                SetStatus(problem, error: true);
                return;
            }
            _liveBackup ??= new LiveBackup(InterfaceTintService.ReadConfig(), InterfaceTintService.ReadFonts(), InterfaceTintService.ReadBackgrounds(), RenderSounds.ReadApplied());
            _liveSoundsSent = ThemeLibrary.Fingerprint(new Theme { Sounds = RenderSounds.ReadApplied() });
            SetStatus("Live in AE is on: what you change here shows up in After Effects.");
            QueueLivePush(immediately: true);
            return;
        }
        await TurnLiveOffAsync();
    }

    /// <summary>Puts back what After Effects had before Live in AE was switched on (the switch is already off).</summary>
    async System.Threading.Tasks.Task TurnLiveOffAsync()
    {
        _liveTimer.Stop();
        _livePending = false;
        if (_liveBackup is not { } backup) return;
        if (_supportDir == null || !AeInstallation.IsAeRunning())
        {
            // AE closed meanwhile: its saved settings go back, so the next start shows what it had.
            InterfaceTintService.WriteConfig(backup.Tint is { Strength: > 0 } ? backup.Tint : null, backup.Fonts is { IsDefault: false } ? backup.Fonts : null, backup.Images);
            if (_liveSoundsChanged && _supportDir != null) await RenderSounds.ApplyAsync(_supportDir, backup.Sounds);
            _liveBackup = null;
            _liveSoundsChanged = false;
            SetStatus("Live in AE is off. After Effects will start with what it had before.");
            return;
        }
        // Wait for a push still on its way, so it can't land after the old look went back.
        while (_tintBusy) await System.Threading.Tasks.Task.Delay(100);
        // Switched back on while waiting (the switch flipped quickly): nothing to put back, the theme stays showing.
        if (_editor.LiveInAe) { QueueLivePush(immediately: true); return; }
        // Put back exactly what AE had (off counts: colors or font that were off go off again).
        var panels = PluginPanels.ColorAsync(null); // plug-in panels go back to their own greys alongside
        var (message, ok) = await ApplyInterfaceTintAsync(backup.Tint ?? new InterfaceTint { Strength = 0 }, backup.Fonts ?? new UiFonts(), backup.Images);
        await panels;
        // Switched on again while the old look was going back: keep what AE had on record and show the theme again,
        // or the switch would say On with nothing live behind it.
        if (_editor.LiveInAe) { _liveBackup ??= backup; QueueLivePush(immediately: true); return; }
        string? soundError = null;
        if (_liveSoundsChanged && _supportDir != null) soundError = await RenderSounds.ApplyAsync(_supportDir, backup.Sounds);
        if (ok && soundError == null)
        {
            _liveBackup = null;
            _liveSoundsChanged = false;
            SetStatus("Live in AE is off: After Effects is back to what it had.", good: true);
        }
        else
        {
            SetStatus(JoinAll(message, soundError, "Switch Live in AE on and off again once After Effects is free to put it back."), error: true);
        }
        LiveLayersSent?.Invoke(ok ? "After Effects is back to what it had." : message, ok);
    }

    /// <summary>
    /// Apply made the theme After Effects' own: switch Live off without putting the old look back. Plug-in panels
    /// are only colored while Live is on, so they do go back (the task is that).
    /// </summary>
    System.Threading.Tasks.Task EndLiveKeepingAe()
    {
        var panels = _editor.LiveInAe ? PluginPanels.ColorAsync(null) : System.Threading.Tasks.Task.CompletedTask;
        _liveBackup = null;
        _liveSoundsChanged = false;
        _liveTimer.Stop();
        _livePending = false;
        SetLiveSwitch(false);
        return panels;
    }

    void QueueLivePush(bool immediately = false)
    {
        _liveTimer.Stop();
        _liveTimer.Interval = TimeSpan.FromMilliseconds(immediately ? 50 : 500);
        _liveTimer.Start();
    }

    async void LiveTimer_Tick(object? sender, EventArgs e)
    {
        _liveTimer.Stop();
        if (!_editor.LiveInAe || _liveBackup is not { } backup) return;
        if (_supportDir == null || !AeInstallation.IsAeRunning())
        {
            SetStatus("After Effects isn't open, so Live in AE has nothing to show your changes in.", error: true);
            LiveLayersSent?.Invoke("After Effects isn't open.", false);
            return;
        }
        if (_tintBusy) { _livePending = true; QueueLivePush(); return; }
        _livePending = false;

        var theme = _editor.ToTheme();
        // A theme without its own colors or font shows After Effects' (as it was before Live), not the last theme's.
        var (message, ok) = await ApplyInterfaceTintAsync(theme.Interface ?? backup.Tint ?? new InterfaceTint { Strength = 0 },
            theme.Fonts ?? backup.Fonts ?? new UiFonts(), theme.Backgrounds ?? _editor.CurrentBackgrounds());
        // Plug-in panels follow the theme's own interface colors; without any they keep (or get back) their greys.
        if (ok) _ = PluginPanels.ColorAsync(theme.Interface is { Strength: > 0 } ? theme.Interface : null);
        // Sounds are files AE reads each time it plays them: written only when they changed.
        string? soundError = null;
        var sounds = ThemeLibrary.Fingerprint(new Theme { Sounds = theme.Sounds ?? backup.Sounds });
        if (sounds != _liveSoundsSent)
        {
            soundError = await RenderSounds.ApplyAsync(_supportDir, theme.Sounds ?? backup.Sounds);
            if (soundError == null) { _liveSoundsSent = sounds; _liveSoundsChanged = true; }
        }
        var good = ok && soundError == null;
        SetStatus(good ? $"Showing “{theme.Name}” in After Effects: interface colors, font, images and sounds. Labels, brightness and the splash need Apply."
            : JoinAll(ok ? null : message, soundError), error: !good, good: good);
        LiveLayersSent?.Invoke(good ? "Updated in After Effects." : JoinAll(ok ? null : message, soundError), good);
        if (_livePending) QueueLivePush();
    }

    void LayoutEditor_Click(object sender, RoutedEventArgs e) => OpenLayoutEditor();

    /// <summary>Opens the visual image layout editor on this window's layers.</summary>
    public void OpenLayoutEditor() => OpenLayoutEditor(null);

    /// <summary>Opens the editor; <paramref name="panel"/> picks one of the workspace's panels to style ("all", "viewer" or a tab name).</summary>
    public void OpenLayoutEditor(string? panel)
    {
        var editor = new LayoutEditorWindow(_editor, _supportDir) { Owner = this, StartPanel = panel };
        editor.ShowDialog();
        QueueThemePreview(); // the editor reads the workspace from After Effects as it opens: the preview follows
    }

    static LayerSlot? SlotOf(object sender) => (sender as FrameworkElement)?.DataContext as LayerSlot;

    void LayerUp_Click(object sender, RoutedEventArgs e) { if (SlotOf(sender) is { } s) _editor.MoveLayer(s, -1); }
    void LayerDown_Click(object sender, RoutedEventArgs e) { if (SlotOf(sender) is { } s) _editor.MoveLayer(s, +1); }
    void LayerRemove_Click(object sender, RoutedEventArgs e) { if (SlotOf(sender) is { } s) _editor.RemoveLayer(s); }

    bool _panelNamesBusy;

    async void PanelNames_DropDownOpened(object? sender, EventArgs e)
    {
        if (_panelNamesBusy || _supportDir == null || !AeInstallation.IsAeRunning()) return;
        _panelNamesBusy = true;
        try
        {
            var names = await InterfaceTintService.ReadPanelNamesAsync(_supportDir);
            if (names.Count == 0) return;
            foreach (var n in names)
                if (!_editor.KnownPanels.Contains(n)) _editor.KnownPanels.Add(n);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        finally { _panelNamesBusy = false; }
    }

    void LayerChange_Click(object sender, RoutedEventArgs e)
    {
        if (SlotOf(sender) is { } s && PickImage("Choose another image or loop", loops: true) is { } path) s.Path = path;
    }

    // ---------------------------------------------------------------- Apply / save

    void CancelQueued_Click(object sender, RoutedEventArgs e)
    {
        if (_pending is not { } pending) return;
        _pending = null;
        SetStatus($"Cancelled: nothing more of “{pending.theme.Name}” will be written when After Effects closes.");
        UpdateApplyButton();
    }

    async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        SetApplying(true);
        try { await ApplyAsync(); }
        finally { SetApplying(false); }
    }

    async System.Threading.Tasks.Task ApplyAsync()
    {
        if (_ae == null) return;

        var theme = _editor.ToTheme();
        // Parts written while AE is closed: its prefs, and the splash (inside AE's install).
        var hasPrefsParts = theme.Brightness != null || theme.Labels != null || theme.Expression != null || theme.ThemeColorizingFlags != null || theme.Viewer != null
            || theme.Splash != null;
        var hasLiveParts = theme.Interface != null || theme.Fonts != null || theme.Backgrounds != null;
        if (!hasPrefsParts && !hasLiveParts && theme.Sounds == null)
        {
            SetStatus("Nothing to apply: every section has Include switched off.", error: true);
            return;
        }
        if (!ConfirmTargetVersion()) return;
        var ae = _ae;

        // Render sounds are files AE reads each time it plays them, so they change right away, even with AE open.
        string? soundError = null;
        if (theme.Sounds != null && _supportDir != null)
        {
            SetStatus("Putting the theme's sounds into After Effects…");
            soundError = await RenderSounds.ApplyAsync(_supportDir, theme.Sounds);
            if (!hasPrefsParts && !hasLiveParts)
            {
                SetStatus(soundError ?? $"After Effects now plays {SoundsPhrase(theme.Sounds)}. (Backups & reset… › Back to stock After Effects puts Adobe's back.)",
                    error: soundError != null, good: soundError == null);
                return;
            }
        }

        // Interface colors, font and background images don't live in AE's prefs, so they apply right away, even with AE open.
        string? liveError = null;
        if (hasLiveParts)
        {
            var (message, ok) = await ApplyInterfaceTintAsync(theme.Interface, theme.Fonts, theme.Backgrounds);
            // The theme is After Effects' saved one now (even when a busy AE didn't take it live): what Live in AE
            // was showing is no longer something to put back.
            _ = EndLiveKeepingAe();
            if (!ok) liveError = message;
            if (!hasPrefsParts)
            {
                SetStatus(JoinAll(ok ? message : null, theme.Sounds != null && soundError == null ? $"After Effects also plays {SoundsPhrase(theme.Sounds)}." : null, liveError, soundError),
                    error: !ok || soundError != null, good: ok && soundError == null);
                return;
            }
        }
        var problems = JoinAll(liveError, soundError);

        if (AeInstallation.IsAeRunning())
        {
            var inNow = PartsList(theme, live: true);
            // The splash doesn't have to wait for After Effects to close: it goes in now and shows at its next start.
            if (theme.Splash != null && ae == _ae)
            {
                var splashError = await ApplyThemeSplashAsync(theme.Splash, theme.Name);
                if (splashError == null)
                {
                    theme = theme.Clone();
                    theme.Splash = null;
                    inNow = inNow.Length == 0 ? "the loading splash (you'll see it the next time After Effects starts)" : inNow + ", and the loading splash (from its next start)";
                }
                else problems = JoinAll(problems, splashError);
                if (theme.Brightness == null && theme.Labels == null && theme.Expression == null && theme.ThemeColorizingFlags == null && theme.Viewer == null && theme.Splash == null)
                {
                    SetStatus(JoinAll(problems.Length == 0 ? $"In After Effects now: {inNow}." : $"Saved for After Effects: {inNow}.", problems), error: problems.Length > 0, good: problems.Length == 0);
                    return;
                }
            }
            var later = PartsList(theme, live: false);
            // "Already" only when After Effects really took them; otherwise they're saved and show from its next start.
            var answer = Dialogs.Ask(this, "Finish when After Effects closes?",
                (inNow.Length == 0 ? "" : problems.Length == 0 ? $"In After Effects already: {inNow}.\n\n" : $"Saved for After Effects: {inNow}. {problems}\n\n") +
                $"Still to write: {later}. After Effects saves its own settings when it quits, so these can only go in while it's closed.\n\n" +
                "Write them automatically as soon as you close After Effects?",
                ("When AE closes", MessageBoxResult.Yes), ("Not now", MessageBoxResult.No));
            if (answer != MessageBoxResult.Yes)
            {
                SetStatus(JoinAll(inNow.Length == 0 ? $"Not written: {later}." : problems.Length == 0 ? $"In After Effects now: {inNow}. Not written: {later}." : $"Saved for After Effects: {inNow}. Not written: {later}.", problems), error: problems.Length > 0);
                return;
            }
            _pending = (ae, theme);
            // The banner says what's waiting; the status says what's already in.
            SetStatus(JoinAll(inNow.Length == 0 ? null : problems.Length == 0 ? $"In After Effects now: {inNow}." : $"Saved for After Effects: {inNow}.", problems),
                error: problems.Length > 0, good: problems.Length == 0 && inNow.Length > 0);
            UpdateApplyButton();
            return;
        }

        await ApplyNowAsync(ae, theme, problems);
    }

    static string JoinAll(params string?[] parts) => string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    static string SoundsPhrase(ThemeSounds sounds)
    {
        var n = RenderSounds.Count(sounds);
        return n == 0 ? "its own sounds again" : n == 1 ? "1 new sound" : $"{n} new sounds";
    }

    /// <summary>
    /// What a theme changes, in words. <paramref name="live"/>: the parts that go in while AE is open (true), the
    /// ones that need it closed (false), or everything (null).
    /// </summary>
    internal static string PartsList(Theme t, bool? live = null)
    {
        var parts = new List<string>();
        if (live != false)
        {
            if (t.Interface != null) parts.Add(t.Interface.Strength > 0 ? "interface colors" : "AE's own interface colors");
            if (t.Fonts is { IsDefault: false }) parts.Add("interface font");
            if (t.Backgrounds != null)
            {
                var images = t.Backgrounds.AllLayers().Count(l => !l.Hidden);
                parts.Add(images == 0 ? "no background images" : images == 1 ? "1 background image" : $"{images} background images");
            }
            if (t.Sounds != null)
            {
                var n = RenderSounds.Count(t.Sounds);
                parts.Add(n == 0 ? "AE's own sounds" : n == 1 ? "1 sound" : $"{n} sounds");
            }
        }
        if (live != true)
        {
            if (t.Brightness != null) parts.Add("brightness");
            if (t.Labels != null) parts.Add("label colors and names");
            if (t.Expression != null) parts.Add("expression editor colors");
            if (t.Viewer != null) parts.Add("viewer colors");
            if (t.Splash != null) parts.Add("loading splash");
        }
        return parts.Count <= 1 ? string.Concat(parts) : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }

    /// <summary>Writes the prefs parts and the splash (AE is closed), then says once everything the theme changed.</summary>
    async System.Threading.Tasks.Task ApplyNowAsync(AeInstallation ae, Theme theme, string? problems = null)
    {
        try
        {
            _service.Apply(ae, theme);
            var selectedPath = _selected?.Path;
            var selectedBuiltIn = _selected?.Kind == ThemeKind.BuiltIn ? _selected.Name : null;
            if (ae == _ae)
            {
                ReadCurrentFromAe();
                // "Current AE settings" shows the new state; the theme being edited (saved or not) stays on screen.
                _keepEditorOnRefresh = true;
                try { RefreshThemeList(selectedPath, selectCurrent: _selected?.Kind == ThemeKind.Current, selectBuiltIn: selectedBuiltIn); }
                finally { _keepEditorOnRefresh = false; }
                // Edits to "Current AE settings" are what AE has now: nothing left unsaved.
                if (_selected?.Kind == ThemeKind.Current) MarkClean();
            }
            string? splashError = null;
            if (theme.Splash != null)
                splashError = ae == _ae ? await ApplyThemeSplashAsync(theme.Splash, theme.Name)
                    : $"The splash wasn't written: pick After Effects {ae.DisplayName} above and Apply again.";
            var trouble = JoinAll(problems, splashError);
            SetStatus(JoinAll($"Applied “{theme.Name}” to After Effects {ae.DisplayName}: {PartsList(theme)}. Start After Effects to see it. Backups… can put everything back.", trouble),
                error: trouble.Length > 0, good: trouble.Length == 0);
            _tray?.Notify("Theme applied", $"“{theme.Name}” is ready. Start After Effects to see it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException)
        {
            SetStatus($"Apply didn't finish: {ex.Message.Split('\n')[0]} Close After Effects and press Apply again; Backups… can put everything back.", error: true);
            _tray?.Notify("Apply didn't finish", ex.Message.Split('\n')[0]);
        }
    }

    void Save_Click(object sender, RoutedEventArgs e) => SaveTheme();

    /// <summary>Saves the theme on screen to My themes and selects it; returns its path, or null if saving failed.</summary>
    string? SaveTheme(bool copy = false)
    {
        var theme = _editor.ToTheme();
        // One of your own themes is saved over itself, renamed or not; anything else (a built-in theme, After
        // Effects' current settings, or any theme being duplicated) becomes a new theme of yours.
        var overwrite = !copy && _selected is { Kind: ThemeKind.User } ? _selected.Path : null;
        if (copy || (overwrite == null && _selected?.Kind != ThemeKind.User && Presets.All.Any(p => p.Name == theme.Name)))
        {
            theme.Name += " (copy)";
            _editor.Name = theme.Name;
        }
        try
        {
            var path = _library.Save(theme, overwrite);
            RefreshThemeList(path);
            SetStatus($"Saved “{theme.Name}” to My themes.", good: true);
            return path;
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus($"Save failed: Windows won't let the app write to your My themes folder ({AppPaths.ThemesDir}). The theme is still open here.", error: true);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever went wrong, the theme on screen is still there to fix or save again.
            SetStatus($"Save failed: {ex.Message.Split('\n')[0]} The theme is still open here: try Save again, or Export… it to another folder.", error: true);
            return null;
        }
    }

    bool _packBusy;

    async void PackFromFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_packBusy) return;
        if (!ConfirmLeaveEdits("Making a new theme opens it in the Studio and drops your unsaved changes.")) return;
        var dialog = new OpenFileDialog
        {
            Title = "Choose one or more pictures for your theme",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff)|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff",
            Multiselect = true,
            // Starts in Pictures, then wherever pictures were last picked from. Its own memory (the id), so it never
            // opens in a folder some other dialog of the app was last in.
            ClientGuid = new Guid("6C0F7C1E-2B7A-4E0B-9B0C-5A7E3D0F9A41"),
            DefaultDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0) await NewThemeFromAsync(dialog.FileNames);
    }

    /// <summary>Builds a theme from pictures (picked, or dropped on the Library) and opens it.</summary>
    async System.Threading.Tasks.Task NewThemeFromAsync(string[] files)
    {
        _packBusy = true;
        SetBusy(true);
        SetStatus("Building a theme from your pictures…");
        try
        {
            var theme = await System.Threading.Tasks.Task.Run(() => ThemePacks.FromFiles(files));
            var path = _library.Save(theme);
            RefreshThemeList(path);
            ShowStudio();
            var layers = theme.Backgrounds!.Layers!.Count;
            SetStatus($"Made “{theme.Name}” from {layers} image{(layers == 1 ? "" : "s")}. Adjust anything, then Apply (with AE closed, so the splash and labels go in too).", good: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            SetStatus("Couldn't make a theme from those pictures: " + ex.Message, error: true);
        }
        finally
        {
            _packBusy = false;
            SetBusy(false);
        }
    }

    /// <summary>The button opens its menu; a pick from the menu makes a theme that changes that one thing and opens it.</summary>
    void QuickStart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
            return;
        }
        if (sender is not MenuItem { Tag: string kind }) return;
        if (!ConfirmLeaveEdits("Making a new theme opens it in the Studio and drops your unsaved changes.")) return;
        var (theme, next) = kind switch
        {
            // After Effects' own greys, so only what is blue in After Effects changes. (Secondary text is a touch
            // lighter than its #909090: that one is under what the readability check asks for.)
            "highlight" => (new Theme
            {
                Name = "My highlight color",
                Interface = new InterfaceTint { Color = "#FF4FA3", Strength = 1, Palette = new InterfacePalette { Background = "#1D1D1D", Panel = "#323232", Surface = "#3F3F3F", TextDim = "#999999", Text = "#EBEBEB", Accent = "#FF4FA3" } },
            }, "Pick your color under Accent, then Apply."),
            // After Effects' own lightest setting, with its own colors.
            "light" => (new Theme { Name = "Light look", Brightness = 1, Interface = new InterfaceTint { Strength = 0 } }, "Close After Effects, then Apply."),
            _ => (new Theme { Name = "Bigger text", Fonts = new UiFonts { Scale = 1.15 } }, "Set the size under Interface font, then Apply."),
        };
        try
        {
            RefreshThemeList(_library.Save(theme));
            ShowStudio();
            Tabs.SelectedItem = Tabs.Items.OfType<TabItem>().First(t => (string)t.Header == "Colors");
            SetStatus($"Made “{theme.Name}”. {next}", good: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Couldn't make that theme: " + ex.Message, error: true);
        }
    }

    /// <summary>The theme's six colors (and the few that go with them) taken from a picture. Nothing else changes.</summary>
    async void ColorsFromPicture_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a picture to take the colors from",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff)|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff",
        };
        if (dialog.ShowDialog(this) != true) return;
        var picture = dialog.FileName;
        var tint = await System.Threading.Tasks.Task.Run(() => ThemeArt.ImageSize(picture) == null ? null : ThemePacks.PaletteFrom(picture));
        if (tint == null)
        {
            SetStatus("Couldn't read that picture. Try a PNG or JPEG.", error: true);
            return;
        }
        var theme = _editor.ToTheme();
        theme.Interface = tint;
        ColorTheory.Repair(theme);
        _editor.Load(theme, _current);
        // Loading is silent, so say what an edit would have said.
        RebuildPreviews();
        QueueThemePreview();
        OnEditorChanged();
        SetStatus("Took the colors from that picture. Save or Apply to keep them.", good: true);
    }

    /// <summary>A picture of After Effects wearing the theme (the standard workspace, as packs and the Community show it).</summary>
    async void SavePicture_Click(object sender, RoutedEventArgs e)
    {
        var theme = _editor.ToTheme();
        var dialog = new SaveFileDialog
        {
            Filter = "Picture (*.png)|*.png",
            FileName = string.Concat(theme.Name.Split(Path.GetInvalidFileNameChars())).Trim(),
            Title = "Save a picture of this theme",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (await RenderAePreviewAsync(theme, 1920, 1080, AeLayout.Standard) is not { } picture)
            {
                SetStatus("Couldn't draw the picture. Try again.", error: true);
                return;
            }
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(picture));
            using (var file = File.Create(dialog.FileName)) png.Save(file);
            SetStatus($"Saved a picture to {dialog.FileName}.", good: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Couldn't save the picture: {ex.Message.Split('\n')[0]} Try another folder or file name.", error: true);
        }
    }

    void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { Kind: ThemeKind.User, Path: { } path }) return;
        var deletedName = _selected.Name;
        if (Dialogs.Ask(this, "Delete this theme?", $"“{deletedName}” will be removed from My themes. After Effects keeps whatever is applied now.",
                ("Delete", MessageBoxResult.OK), ("Cancel", MessageBoxResult.Cancel)) != MessageBoxResult.OK) return;
        try
        {
            _library.Delete(path);
            RefreshThemeList(null, selectCurrent: true);
            ShowLibrary();
            SetStatus($"Deleted “{deletedName}” from My themes.", good: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Couldn't delete “{deletedName}”: {ex.Message}", error: true);
        }
    }

    async void Backups_Click(object sender, RoutedEventArgs e)
    {
        if (_ae == null)
        {
            SetStatus("No After Effects installation was found yet, so there are no backups to restore.", error: true);
            return;
        }
        var window = new BackupsWindow(_service, _ae) { Owner = this };
        bool restored;
        using (Motion.Dim(this)) restored = window.ShowDialog() == true;
        if (window.RestoreEverything)
        {
            await RestoreEverythingAsync();
            return;
        }
        if (restored)
        {
            ReadCurrentFromAe();
            RefreshThemeList(null, selectCurrent: true);
            SetStatus("Preferences backup restored. Start After Effects to see it. (For interface colors, images, sounds and splash, use Back to stock After Effects.)", good: true);
        }
    }

    /// <summary>
    /// Back to stock After Effects, in one go: the interface theme and its startup loader, the sounds, the loading
    /// splash and the prefs (the "original" backup) all go back. AE must be closed (the Backups window checks).
    /// </summary>
    async System.Threading.Tasks.Task RestoreEverythingAsync()
    {
        if (_ae == null) return;
        if (AeInstallation.IsAeRunning())
        {
            SetStatus("Close After Effects first, then restore again.", error: true);
            return;
        }
        var ae = _ae;
        var done = new List<string>();
        var failed = new List<string>();
        _pending = null;
        _ = EndLiveKeepingAe();
        UpdateApplyButton();
        SetStatus("Putting After Effects back…");

        try
        {
            // Interface colors, font and images: the settings the loader reads, and the loader itself.
            InterfaceTintService.WriteConfig(null, null, new PanelBackgrounds());
            var loaderError = _supportDir != null && File.Exists(InterfaceTintService.StartupScriptPath(_supportDir))
                ? await InterfaceTintService.SetStartupAsync(_supportDir, install: false) : null;
            if (loaderError == null) done.Add("interface theme and startup loader removed");
            else failed.Add("the startup loader is still installed (" + loaderError + ")");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            failed.Add("the interface theme wasn't removed (" + ex.Message + ")");
        }

        if (_settings.Wallpaper.Enabled)
        {
            _settings.Wallpaper.Enabled = false;
            UpdateWallpaper();
            _wallpaperWindow?.Sync();
            done.Add("wallpaper overlay turned off");
        }

        if (_supportDir != null && RenderSounds.ReadApplied() != null)
        {
            var soundError = await RenderSounds.ApplyAsync(_supportDir, null);
            if (soundError == null) done.Add("Adobe's sounds back");
            else failed.Add(soundError);
        }

        LoadSplash();
        if (_splashDll != null && _splashSlots != null && _splash.HasSavedOriginals(_splashDll) && _splash.GetState(_splashDll, _splashSlots) != SplashService.State.Original)
        {
            var originals = _splash.LoadOriginals(_splashDll);
            var splashError = originals.Count == 0 ? "Adobe's splash images weren't found in the app's backup." : await InstallSplash(originals, restoring: true, announce: false);
            if (splashError == null) done.Add("Adobe's splash back");
            else failed.Add(splashError);
        }

        try
        {
            if (_service.ListBackups(ae).FirstOrDefault(b => b.IsOriginal) is { } original)
            {
                // Only what this app writes goes back (read out of the original backup and written like a theme):
                // copying the old prefs files over today's would also undo every other After Effects preference
                // changed since the first Apply.
                var before = _service.ReadOriginal(ae, original);
                _service.Apply(ae, before);
                done.Add("labels, brightness, expression and viewer colors as they were before the first Apply");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException)
        {
            failed.Add("the original labels and colors weren't restored (" + ex.Message + ")");
        }

        ReadCurrentFromAe();
        RefreshThemeList(null, selectCurrent: true);
        LoadInterfaceTint();
        var summary = done.Count == 0 ? "Nothing of this app's was in After Effects." : $"After Effects {ae.DisplayName} is back to stock: {string.Join("; ", done)}.";
        SetStatus(failed.Count == 0 ? summary : $"{summary} Not finished: {string.Join("; ", failed)}.", error: failed.Count > 0, good: failed.Count == 0);
    }

    // ---------------------------------------------------------------- AE status

    void PollAe()
    {
        var wasRunning = _aeRunning;
        _aeRunning = AeInstallation.IsAeRunning();
        if (_installs.Count == 0 && wasRunning && !_aeRunning)
        {
            // After Effects just closed after a first run: re-check so the user doesn't have to restart this app.
            var found = AeInstallation.Discover();
            if (found.Count > 0) RediscoverInstalls(announce: true);
        }
        AeStatusDot.Fill = (Brush)FindResource(_aeRunning ? "Good" : "Faint");
        AeStatusText.Text = !_aeRunning ? "After Effects is closed" : _editor.LiveInAe ? "Live in After Effects" : "After Effects is open";
        AeStatusPill.ToolTip = _aeRunning
            ? "After Effects is open: colors, font, images and sounds go in right away. Labels, brightness and the splash are written once it closes."
            : "After Effects is closed: Apply writes the whole theme now, and you'll see it when After Effects starts.";

        if (_pending is { } pending && !_aeRunning)
        {
            _pending = null;
            _ = ApplyNowAsync(pending.ae, pending.theme);
        }
        UpdateApplyButton();
    }

    void UpdateApplyButton()
    {
        // The button always means the same thing; a queued apply shows in its own banner, with its own Cancel.
        if (_pending is { } pending)
        {
            QueuedBanner.Visibility = Visibility.Visible;
            var later = PartsList(pending.theme, live: false);
            QueuedText.Text = $"Waiting for After Effects {pending.ae.DisplayName} to close to finish “{pending.theme.Name}”" +
                (later.Length > 0 ? $": {later} go in then." : ".");
        }
        else QueuedBanner.Visibility = Visibility.Collapsed;
        ApplyButton.ToolTip = _ae == null
            ? "No After Effects settings found yet. Open After Effects once, close it, then click Check again on the Themes page."
            : _aeRunning
                ? $"After Effects {_ae.DisplayName} is open: colors, font, images and sounds go in now; labels, brightness, expression and viewer colors and the splash are written when it closes (you'll be asked)."
                : $"Write this theme into After Effects {_ae.DisplayName}";
    }

    string _statusShown = "";

    void SetStatus(string text, bool error = false, bool good = false)
    {
        var changed = text != _statusShown;
        _statusShown = text;
        StatusText.Text = text;
        StatusText.ToolTip = text.Length > 90 ? new ToolTip { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 } } : null;
        StatusText.Foreground = (Brush)FindResource(error ? "Danger" : good ? "Good" : "Muted");
        // Info, done, or something's wrong: the icon says which before the words do.
        StatusIcon.Text = error ? "\uE7BA" : good ? "\uE930" : "\uE946";
        StatusIcon.Foreground = (Brush)FindResource(error ? "Danger" : good ? "Good" : "Faint");
        CopyReportButton.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        if (error && changed)
        {
            // The last 40 things that went wrong, with when: what "Copy report" hands over.
            try { File.WriteAllLines(ProblemsPath, (File.Exists(ProblemsPath) ? File.ReadAllLines(ProblemsPath).TakeLast(39) : []).Append($"{DateTime.Now:yyyy-MM-dd HH:mm}  {text}")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        // A new message fades in, and a result lights the bar's edge once. Not while Live
        // in AE is on: there the line changes with every edit, and it would never sit still.
        if (!changed || !IsLoaded || _editor.LiveInAe) return;
        Motion.Enter(StatusRow, ms: 240);
        if (!error && !good) return;
        FooterFlash.BorderBrush = (Brush)FindResource(error ? "Danger" : "Good");
        Motion.Flash(FooterFlash);
    }

    static string ProblemsPath => Path.Combine(AppPaths.DataDir, "problems.txt");

    /// <summary>Puts what someone helping needs on the clipboard: versions, the settings that matter, and what went wrong lately.</summary>
    void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        var problems = "";
        try { if (File.Exists(ProblemsPath)) problems = File.ReadAllText(ProblemsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var report = string.Join(Environment.NewLine,
            $"AE Theme Studio {Updates.Current} report, {DateTime.Now:yyyy-MM-dd HH:mm}",
            $"Windows: {Environment.OSVersion.Version}",
            $"After Effects: {_ae?.DisplayName ?? "not found"}, open now: {(AeInstallation.IsAeRunning() ? "yes" : "no")}",
            $"After Effects program folder: {_supportDir ?? "not found"}",
            $"Scripts may write files: {(_ae == null ? "unknown" : _ae.ScriptsMayWrite ? "yes" : "no")}",
            $"App data folder: {AppPaths.DataDir}",
            $"Last answer from After Effects: {InterfaceTintService.ReadStatus()?.Message ?? "none"}",
            "", "What went wrong (newest last):", problems);
        try { Clipboard.SetText(report); }
        catch (System.Runtime.InteropServices.ExternalException) { SetStatus("The clipboard is busy. Press Copy report again.", error: true); return; }
        SetStatus("Report copied. Paste it in a message to whoever is helping you.", good: true);
    }

    // ---------------------------------------------------------------- Look, motion and the tour

    /// <summary>The window's one entrance: the sidebar slides in and the page follows. First time ever, the tour starts.</summary>
    void Arrive()
    {
        Motion.Enter(TitleBar, ms: 300);
        Motion.Enter(LibraryView, delayMs: 50, ms: 300);
        UpdateAccent();
        AwaitPreview();
        var args = Environment.GetCommandLineArgs();
        if (_settings.TourSeen || args.Contains("--snapshot") || args.Contains("--layout-editor", StringComparer.OrdinalIgnoreCase)) return;
        // Once the window has arrived, not on top of its entrance.
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        wait.Tick += (_, _) => { wait.Stop(); if (IsVisible) StartTour(); };
        wait.Start();
    }

    /// <summary>Another tab picked: the stage shows what it's about, and its page fades up into place.</summary>
    void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Dropdowns and lists inside a tab raise this event too: only the tabs themselves count.
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        // Label colors on a timeline, the expression editor, the splash; every other tab keeps the workspace.
        var tab = (Tabs.SelectedItem as TabItem)?.Header as string;
        StageTimeline.Visibility = tab == "Labels" ? Visibility.Visible : Visibility.Collapsed;
        StageCode.Visibility = tab == "Expressions" ? Visibility.Visible : Visibility.Collapsed;
        StageSplash.Visibility = tab == "Splash" ? Visibility.Visible : Visibility.Collapsed;
        PreviewFrame.Visibility = tab is "Labels" or "Expressions" or "Splash" ? Visibility.Collapsed : Visibility.Visible;
        if (!IsLoaded) return;
        if (Tabs.Template.FindName("PART_SelectedContentHost", Tabs) is UIElement page) Motion.Enter(page, ms: 240);
    }

    /// <summary>The app's accent follows the theme on screen: its accent color (or tint), or the default when it has no interface colors.</summary>
    void UpdateAccent()
    {
        var tint = _editor.ChangeInterface ? _editor.ToTheme().Interface : null;
        AppAccent.Set(AppAccent.For(tint is { Strength: > 0 } ? tint.Palette?.Accent ?? tint.Color : null));
    }

    int _busy;

    /// <summary>While the app waits for After Effects to answer, dots take the status icon's place.</summary>
    void SetBusy(bool on)
    {
        _busy = Math.Max(0, _busy + (on ? 1 : -1));
        StatusLoader.Visibility = _busy > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusIcon.Visibility = _busy > 0 ? Visibility.Hidden : Visibility.Visible;
    }

    bool _applying;

    /// <summary>While an Apply is under way the button says so, with a ring, and can't be pressed again.</summary>
    void SetApplying(bool on)
    {
        _applying = on;
        ApplyButton.IsHitTestVisible = !on;
        // Keeps its width, so the buttons beside it don't shift.
        ApplyButton.MinWidth = on ? ApplyButton.ActualWidth : 0;
        if (!on)
        {
            ApplyButton.Content = "Apply to After Effects";
            return;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Loader { Kind = LoaderKind.Ring, Width = 14, Height = 14, Margin = new Thickness(0, 0, 9, 0) });
        row.Children.Add(new TextBlock { Text = "Applying…" });
        ApplyButton.Content = row;
    }

    /// <summary>While Live in AE is on, signal arcs take the status dot's place: the app is connected and sending.</summary>
    void UpdateLivePulse()
    {
        LiveSignal.Visibility = _editor.LiveInAe ? Visibility.Visible : Visibility.Collapsed;
        AeStatusDot.Visibility = _editor.LiveInAe ? Visibility.Hidden : Visibility.Visible;
    }

    TourOverlay? _tour;

    void Tour_Click(object sender, RoutedEventArgs e) => StartTour();

    /// <summary>The guided tour of this window: shown the first time the app runs, and from the ? button.</summary>
    void StartTour()
    {
        if (_tour != null) return;
        if (!_settings.TourSeen)
        {
            _settings.TourSeen = true;
            _settings.Save();
        }
        var wasInStudio = InStudio;
        var previousSelection = _selected;
        var demoSwitched = false;
        void Studio()
        {
            // If only blank "Current AE settings" is selected, show the first built-in theme during the tour so a
            // newcomer immediately sees After Effects wearing a real theme.
            if (!wasInStudio && !IsDirty && _selected?.Kind == ThemeKind.Current
                && ThemeList.Items.OfType<ThemeEntry>().FirstOrDefault(t => t.Kind == ThemeKind.BuiltIn) is { } showcase)
            {
                _listByCode = true;
                try { ThemeList.SelectedItem = showcase; }
                finally { _listByCode = false; }
                demoSwitched = true;
            }
            ShowStudio(animate: false);
            Tabs.SelectedIndex = 0;
        }
        _tour = TourOverlay.Start(TourHost, new TourOverlay.Step[]
        {
            new("Welcome to AE Theme Studio",
                "Give After Effects a whole new look: its colors, pictures behind the panels, sounds and the loading splash. Here's how it works, in five short stops.",
                null, () => ShowLibrary(animate: false)),
            new("Start with a theme",
                "Each card is a complete look for After Effects. Click one to open it in the Studio. Nothing in After Effects changes yet.",
                () => ThemeList, () => ShowLibrary(animate: false)),
            new("See it first",
                "This is After Effects wearing the theme, redrawn as you edit. Under it are the images the theme adds.",
                () => PreviewFrame, Studio),
            new("Choose what changes",
                "The Overview lists every part of the look. Switch a part off and Apply leaves it alone. The tabs along the top are where you edit each part.",
                () => Tabs, Studio),
            new("Watch it in After Effects",
                "With After Effects open, switch this on: your changes show up there a moment after you make them. Switch it off to put back what was there.",
                () => LiveToggle, Studio),
            new("Apply keeps it",
                "Apply writes the theme into After Effects. Changed your mind? Backups & reset, at the bottom right, puts everything back to stock After Effects.",
                () => ApplyButton, Studio),
        }, () =>
        {
            _tour = null;
            if (demoSwitched && previousSelection != null && !IsDirty)
            {
                _listByCode = true;
                try { ThemeList.SelectedItem = previousSelection; }
                finally { _listByCode = false; }
            }
            if (!wasInStudio) ShowLibrary();
        });
    }

    // ---------------------------------------------------------------- Wallpaper

    // The wallpaper overlay is an app feature, not part of a theme: its settings have their own window.
    WallpaperWindow? _wallpaperWindow;

    void OpenWallpaper_Click(object sender, RoutedEventArgs e) => OpenWallpaperWindow();

    void OpenWallpaperWindow()
    {
        if (_wallpaperWindow != null) { _wallpaperWindow.Activate(); return; }
        _wallpaperWindow = new WallpaperWindow(_settings.Wallpaper, UpdateWallpaper) { Owner = this };
        _wallpaperWindow.Closed += (_, _) => _wallpaperWindow = null;
        _wallpaperWindow.Show();
    }

    /// <summary>Saves the wallpaper settings and puts them on screen: the overlay, the tray menu, the sidebar button.</summary>
    void UpdateWallpaper()
    {
        var w = _settings.Wallpaper;
        _settings.Save();
        _overlay.Update(w);
        _tray?.SetWallpaperChecked(w.Enabled);
        UpdateWallpaperButton();
    }

    void UpdateWallpaperButton() =>
        WallpaperButton.Content = _settings.Wallpaper.Enabled ? "Wallpaper overlay: on" : "Wallpaper overlay…";

    /// <summary>The tray menu's switch.</summary>
    void SetWallpaperFromTray(bool on)
    {
        if (on && (_settings.Wallpaper.ImagePath == null || !File.Exists(_settings.Wallpaper.ImagePath)))
        {
            // Nothing to show yet: open its window to pick an image.
            _tray?.SetWallpaperChecked(false);
            BringToFront();
            OpenWallpaperWindow();
            return;
        }
        _settings.Wallpaper.Enabled = on;
        UpdateWallpaper();
        _wallpaperWindow?.Sync();
    }

    // ---------------------------------------------------------------- Sounds

    readonly Dictionary<string, ComboBox> _soundBoxes = new();
    bool _soundUiUpdating;
    string _soundsShown = "";

    /// <summary>The Sounds tab: one row per sound After Effects plays, a picker and a play button each.</summary>
    void BuildSoundRows()
    {
        SoundRows.Children.Clear();
        _soundBoxes.Clear();
        foreach (var slot in RenderSounds.Slots)
        {
            var row = new Grid { Margin = new Thickness(0, 16, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var text = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            Grid.SetColumnSpan(text, 2);
            text.Children.Add(new TextBlock { Text = slot.Name });
            text.Children.Add(new TextBlock { Text = slot.Description, Style = (Style)FindResource("Caption") });
            row.Children.Add(text);

            var box = new ComboBox { SelectedValuePath = "Value", DisplayMemberPath = "Name", Tag = slot, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(box, slot.Name);
            box.SelectionChanged += SoundBox_SelectionChanged;
            Grid.SetRow(box, 1);
            row.Children.Add(box);
            _soundBoxes[slot.Id] = box;

            var play = new Button { Content = "\uE768", Style = (Style)FindResource("IconButton"), FontSize = 13, Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "Play it", VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(play, "Play " + slot.Name);
            play.Click += (_, _) => PlaySound(slot);
            Grid.SetRow(play, 1);
            Grid.SetColumn(play, 1);
            row.Children.Add(play);

            SoundRows.Children.Add(row);
        }
        RefreshSoundUi(force: true);
    }

    /// <summary>Shows the theme's sounds in the pickers (only when they changed: this runs on every edit).</summary>
    void RefreshSoundUi(bool force = false)
    {
        var key = ThemeLibrary.Fingerprint(new Theme { Sounds = _editor.Sounds });
        if (!force && key == _soundsShown) return;
        _soundsShown = key;
        _soundUiUpdating = true;
        try
        {
            foreach (var slot in RenderSounds.Slots)
            {
                if (!_soundBoxes.TryGetValue(slot.Id, out var box)) continue;
                var current = _editor.SoundFor(slot.Id);
                box.ItemsSource = LayoutEditorWindow.SoundChoices(slot, current);
                box.SelectedValue = current;
            }
        }
        finally { _soundUiUpdating = false; }
    }

    void SoundBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_soundUiUpdating || sender is not ComboBox { Tag: RenderSounds.Slot slot } box || box.SelectedValue is not string value) return;
        if (value == "custom")
        {
            var dialog = new OpenFileDialog { Title = "Sound for " + slot.Name, Filter = "WAV sounds|*.wav|All files|*.*" };
            if (dialog.ShowDialog(this) != true) { RefreshSoundUi(force: true); return; }
            if (!RenderSounds.IsWav(dialog.FileName))
            {
                SetStatus($"{Path.GetFileName(dialog.FileName)} isn't a WAV file. After Effects plays WAV sounds only.", error: true);
                RefreshSoundUi(force: true);
                return;
            }
            value = dialog.FileName;
        }
        _editor.SetSound(slot.Id, value);
        RefreshSoundUi(force: true);
        PlaySound(slot);
    }

    System.Media.SoundPlayer? _soundPlayer;

    void PlaySound(RenderSounds.Slot slot)
    {
        var path = RenderSounds.PreviewPath(_supportDir, _editor.SoundFor(slot.Id), slot);
        if (path == null || !File.Exists(path)) { SetStatus("There's no sound file to play.", error: true); return; }
        if (!RenderSounds.IsWav(path)) { SetStatus($"Can't play {Path.GetFileName(path)}: it isn't a WAV sound file.", error: true); return; }
        try
        {
            _soundPlayer?.Stop();
            _soundPlayer?.Dispose();
            _soundPlayer = new System.Media.SoundPlayer(path);
            _soundPlayer.Play();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { SetStatus($"Couldn't play {Path.GetFileName(path)}: Windows can't read it as a sound.", error: true); }
    }

    void SoundsDefault_Click(object sender, RoutedEventArgs e)
    {
        foreach (var slot in RenderSounds.Slots) _editor.SetSound(slot.Id, null);
        RefreshSoundUi(force: true);
        SetStatus("Every sound in this theme is After Effects' own again. Apply (or Live in AE) puts them in.");
    }

    // ---------------------------------------------------------------- Splash screen

    void LoadSplash()
    {
        _splashDll = _ae == null ? null : SplashService.FindDll(_ae);
        if (_splashDll != null) SplashService.CleanLeftovers(_splashDll);
        _splashSlots = null;
        SplashCurrent.Source = null;
        if (_splashDll == null)
        {
            SplashDllText.Text = "No After Effects install was found for this version.";
            ShowSplashState(null);
            UpdateSplashButtons();
            RenderSplashPreview();
            return;
        }

        SplashDllText.Text = _splashDll;
        SplashDllText.ToolTip = _splashDll;
        try
        {
            _splashSlots = SplashService.ReadSlots(_splashDll);
            SplashCurrent.Source = SplashRenderer.Decode(_splashSlots[0].Png);
            ShowSplashState(_splash.GetState(_splashDll, _splashSlots));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            SplashDllText.Text = "Couldn't read the splash: " + ex.Message;
            ShowSplashState(null);
        }
        UpdateSplashButtons();
        RenderSplashPreview();
    }

    void ShowSplashState(SplashService.State? state)
    {
        var (text, fg, bg) = state switch
        {
            SplashService.State.Custom => ("Your splash is in AE", "Accent", "AccentSoft"),
            SplashService.State.Original => ("Adobe's splash is in AE", "Muted", "Subtle"),
            SplashService.State.Unknown => ("Changed by something else", "Warn", "WarnSoft"),
            _ => ("Can't read AE's splash", "Muted", "Subtle"),
        };
        SplashStateText.Text = text;
        SplashStateText.SetResourceReference(TextBlock.ForegroundProperty, fg);
        SplashStateBadge.SetResourceReference(Border.BackgroundProperty, bg);
    }

    void UpdateSplashButtons()
    {
        var ready = _splashSlots != null && !_splashBusy;
        SplashRestoreButton.IsEnabled = ready && _splashDll != null && _splash.HasSavedOriginals(_splashDll);
    }

    // The Splash tab shows the theme's own splash (it goes in with Apply): redraw when that splash changes.
    string _themeSplashKey = "";

    void RefreshThemeSplashPreview()
    {
        var key = $"{_editor.ChangeSplash}|{_editor.SplashImage}|{_editor.SplashShadeLeft}";
        if (key == _themeSplashKey) return;
        _themeSplashKey = key;
        RenderSplashPreview();
    }

    void RenderSplashPreview()
    {
        var image = _editor.ChangeSplash && _editor.SplashImage.Length > 0 ? WallpaperOverlay.LoadImage(_editor.SplashImage) : null;
        SplashNewTitle.Text = image != null ? "This theme's splash (press Apply to put it in After Effects)" : "This theme's splash";
        SplashNewPlaceholder.Text = _editor.SplashImage.Length > 0 && image == null && _editor.ChangeSplash
            ? "This theme's splash image can't be opened. Choose another one."
            : "This theme has no splash. Choose an image to add one.";
        SplashNewPlaceholder.Visibility = image == null ? Visibility.Visible : Visibility.Collapsed;
        SplashNew.Source = image == null
            ? null
            : _splashSlots == null
                ? image
                : SplashRenderer.Render(image, SplashRenderer.Decode(_splashSlots[0].Png), _editor.SplashShadeLeft, AeIcon());
    }

    /// <summary>After Effects' own icon (from the AfterFX.exe of the version picked), for the corner of a splash.</summary>
    BitmapSource? AeIcon() => _splashDll == null ? null : MediaFiles.AppIcon(Path.Combine(Path.GetDirectoryName(_splashDll)!, "AfterFX.exe"));

    /// <summary>
    /// A theme's splash: rendered for each of AE's splash sizes and written in (AE must be closed). Returns what
    /// went wrong, or null; the caller reports it.
    /// </summary>
    async System.Threading.Tasks.Task<string?> ApplyThemeSplashAsync(ThemeSplash splash, string themeName)
    {
        LoadSplash();
        if (_splashDll == null || _splashSlots == null) return "The splash wasn't written: this After Effects install wasn't found.";
        var image = WallpaperOverlay.LoadImage(splash.Image);
        if (image == null) return $"The splash image of “{themeName}” couldn't be opened ({splash.Image}).";
        var pngs = _splashSlots.ToDictionary(s => s.Name,
            s => SplashRenderer.EncodePng(SplashRenderer.Render(image, SplashRenderer.Decode(s.Png), splash.ShadeLeft, AeIcon())));
        return await InstallSplash(pngs, restoring: false, announce: false);
    }

    void SplashImageBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (PickImage("Choose a loading splash image") is not { } path) return;
        _editor.ChangeSplash = true;
        _editor.SplashImage = path;
        if (_splashSlots != null && WallpaperOverlay.LoadImage(path) is { } image
            && (image.PixelWidth < _splashSlots[^1].Width || image.PixelHeight < _splashSlots[^1].Height))
            SetStatus($"Tip: this image is smaller than AE's largest splash ({_splashSlots[^1].Width}×{_splashSlots[^1].Height}), so it may look soft on high-DPI screens.");
        else
            SetStatus("This theme's splash is set. Press Apply to put it in After Effects; it shows the next time After Effects starts.");
    }

    async void RestoreSplash_Click(object sender, RoutedEventArgs e)
    {
        if (_splashDll == null) return;
        var originals = _splash.LoadOriginals(_splashDll);
        if (originals.Count == 0)
        {
            SetStatus("Nothing to restore: this app hasn't changed this version's splash.");
            return;
        }
        await InstallSplash(originals, restoring: true);
    }

    /// <summary>
    /// Writes splash images into AE's DLL. Returns what went wrong, or null. With <paramref name="announce"/> off
    /// the result isn't put in the status line (the caller folds it into its own message).
    /// </summary>
    async System.Threading.Tasks.Task<string?> InstallSplash(Dictionary<string, byte[]> pngs, bool restoring, bool announce = true)
    {
        var dll = _splashDll!;
        string? Fail(string text)
        {
            if (announce) SetStatus(text, error: true);
            return text;
        }
        // After Effects may be open: the new splash is swapped in beside the file it's using, and shows the next
        // time After Effects starts.
        _splashBusy = true;
        SetBusy(true);
        UpdateSplashButtons();
        SetStatus(restoring ? "Restoring Adobe's splash…" : "Writing your splash into After Effects…");
        try
        {
            if (!restoring) await System.Threading.Tasks.Task.Run(() => _splash.PrepareBackups(dll, _splashSlots!));

            string? error = null;
            if (SplashService.IsWritable(dll))
                await System.Threading.Tasks.Task.Run(() => SplashService.Install(dll, pngs));
            else
                error = await ElevatedSplashJob.RunAsync(dll, pngs);

            if (error != null) return Fail("Splash not changed: " + error);

            if (restoring) _splash.ClearApplied(dll);
            else _splash.RecordApplied(dll, pngs);
            if (announce) SetStatus(restoring ? "Adobe's splash is back." : "Splash applied. You'll see it next time After Effects starts.", good: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Fail("Splash not changed: " + ex.Message);
        }
        finally
        {
            _splashBusy = false;
            SetBusy(false);
            LoadSplash();
        }
    }

    // ---------------------------------------------------------------- Interface color

    void LoadInterfaceTint()
    {
        _supportDir = _ae == null ? null : SplashService.FindDll(_ae) is { } dll ? Path.GetDirectoryName(dll) : null;
        _tintSupport = _supportDir == null
            ? new InterfaceTintService.Compatibility(InterfaceTintService.Support.None, "No After Effects install was found for this version.")
            : InterfaceTintService.CheckCompatibility(_supportDir);
        UpdateTintUi();
    }

    void UpdateTintUi()
    {
        var support = _tintSupport?.Support ?? InterfaceTintService.Support.None;
        TintSupportText.Text = _ae == null ? "" : $"After Effects {_ae.DisplayName}: {_tintSupport?.Detail}";
        TintSupportText.Foreground = (Brush)FindResource(support switch
        {
            InterfaceTintService.Support.Full => "Good",
            InterfaceTintService.Support.Partial => "Warn",
            _ => "Danger",
        });

        var installed = _supportDir != null && InterfaceTintService.IsStartupInstalled(_supportDir);
        TintLoaderText.Text = installed
            ? "Loads automatically every time After Effects starts. Remove the loader to go back to AE's own colors from the next start."
            : "Not loading at AE startup yet. Apply (or Install loader) adds a small script to AE's Scripts\\Startup folder; Windows may ask for admin permission once.";
        TintLoaderButton.Content = installed ? "Remove loader" : "Install loader";
        TintLoaderButton.IsEnabled = !_tintBusy && _supportDir != null && (installed || support != InterfaceTintService.Support.None);
    }

    /// <summary>
    /// Saves the interface colors and font (null = keep what's set now), makes sure AE loads them at startup, and
    /// applies them live if AE is running.
    /// </summary>
    async System.Threading.Tasks.Task<(string message, bool ok)> ApplyInterfaceTintAsync(InterfaceTint? tint, UiFonts? fonts, PanelBackgrounds? backgrounds = null)
    {
        if (_supportDir == null || _tintSupport is not { Support: not InterfaceTintService.Support.None })
            return ($"Interface colors and font skipped: {_tintSupport?.Detail}", false);

        _tintBusy = true;
        SetBusy(true);
        UpdateTintUi();
        try
        {
            tint ??= InterfaceTintService.ReadConfig();
            fonts ??= InterfaceTintService.ReadFonts();
            var colorsOn = tint is { Strength: > 0 };
            var fontsOn = fonts is { IsDefault: false };
            backgrounds ??= InterfaceTintService.ReadBackgrounds();
            var imagesOn = !backgrounds.IsEmpty;
            // Off the UI thread: a blurred or dimmed picture takes up to a second to prepare.
            await System.Threading.Tasks.Task.Run(() =>
            {
                InterfaceTintService.WriteConfig(colorsOn ? tint : null, fontsOn ? fonts : null, backgrounds);
                ThemeArt.PruneCache();
            });

            string? loaderError = null;
            // An older loader is replaced even with everything off: it reads the settings every version once shared.
            if ((colorsOn || fontsOn || imagesOn || File.Exists(InterfaceTintService.StartupScriptPath(_supportDir))) && !InterfaceTintService.IsStartupInstalled(_supportDir))
            {
                SetStatus("Setting up the interface loader…");
                loaderError = await InterfaceTintService.SetStartupAsync(_supportDir, install: true);
            }

            string live;
            var ok = loaderError == null;
            if (AeInstallation.IsAeRunning())
            {
                SetStatus("Sending the interface theme to After Effects…");
                var status = await InterfaceTintService.ApplyLiveAsync(_supportDir);
                // No answer, and After Effects' settings don't let scripts write files: the answer is a file.
                if (status.Message == InterfaceTintService.NoAnswerMessage && _ae is { ScriptsMayWrite: false })
                    status = status with { Message = "After Effects didn't answer, and its settings don't let scripts write files, which is how it answers. In After Effects open Edit > Preferences > Scripting & Expressions, tick “Allow Scripts to Write Files and Access Network”, then try again." };
                ok &= status.Ok;
                live = !status.Ok ? "Interface: " + status.Message
                    : colorsOn || fontsOn || imagesOn ? "Interface theme is live in After Effects." + (fontsOn ? " The font applies to new text now and everywhere after AE restarts." : "")
                    : "After Effects is back to its own colors and font.";
            }
            else
            {
                live = colorsOn || fontsOn || imagesOn ? "Interface theme is set; you'll see it when After Effects starts." : "Interface colors and font are AE's own.";
            }
            return (loaderError == null ? live : $"{live} The startup loader wasn't installed ({loaderError}), so it won't come back after AE restarts.", ok);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ("Interface colors failed: " + ex.Message, false);
        }
        finally
        {
            _tintBusy = false;
            SetBusy(false);
            UpdateTintUi();
        }
    }

    async void TintLoader_Click(object sender, RoutedEventArgs e)
    {
        if (_supportDir == null) return;
        var install = !InterfaceTintService.IsStartupInstalled(_supportDir);
        _tintBusy = true;
        SetBusy(true);
        UpdateTintUi();
        try
        {
            if (install)
            {
                // Keep whatever color is saved; if none, use the editor's.
                if (InterfaceTintService.ReadConfig() == null && _editor.TintStrength > 0)
                    InterfaceTintService.WriteConfig(_editor.Tint, InterfaceTintService.ReadFonts());
                var error = await InterfaceTintService.SetStartupAsync(_supportDir, true);
                SetStatus(error == null ? "Loader installed: the interface color now loads every time After Effects starts." : "Loader not installed: " + error,
                    error: error != null, good: error == null);
            }
            else
            {
                var error = await InterfaceTintService.SetStartupAsync(_supportDir, false);
                if (error != null)
                {
                    SetStatus("Loader not removed: " + error, error: true);
                    return;
                }
                InterfaceTintService.WriteConfig(null, null, new PanelBackgrounds());
                var live = AeInstallation.IsAeRunning() ? await InterfaceTintService.ApplyLiveAsync(_supportDir) : null;
                SetStatus(live is { Ok: true } ? "Loader removed and After Effects is back to its own colors and images."
                    : "Loader removed. After Effects shows its own look from the next start.", good: true);
                ReadCurrentFromAe();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus("Loader change failed: " + ex.Message, error: true);
        }
        finally
        {
            _tintBusy = false;
            SetBusy(false);
            UpdateTintUi();
        }
    }

    /// <summary>
    /// Small AE layout drawn with AE 2026 Darkest's real element colors (see InterfaceElements), run through the same
    /// override table and palette math as the native library, so every element change shows here.
    /// </summary>
    void RebuildTintPreview()
    {
        // The Studio's canvas shows the real picture now; this miniature is only drawn where it's shown.
        if (TintPreview.Visibility != Visibility.Visible) return;
        var tint = _editor.ChangeInterface ? _editor.Tint : _current.Interface ?? new InterfaceTint { Strength = 0 };
        SolidColorBrush Ae(uint rgb) => Tinted(tint, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        TextBlock Text(string text, uint rgb, double size = 8) => new() { Text = text, FontSize = size, Foreground = Ae(rgb), VerticalAlignment = VerticalAlignment.Center };

        var root = new Grid { Background = Ae(0x1D1D1D) };                       // app background (gaps)
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Background = Ae(0x323232), Margin = new Thickness(0, 0, 0, 2) };
        foreach (var on in new[] { true, false, false, false, false })
            toolbar.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Margin = new Thickness(on ? 8 : 0, 0, 6, 0),
                Background = on ? Ae(0x0367E0) : Ae(0xD1D1D1) });                     // selected tool / toolbar icons
        Grid.SetColumnSpan(toolbar, 3);
        root.Children.Add(toolbar);

        void Panel(int r, int c, string title, UIElement? content = null, int span = 1)
        {
            var body = new DockPanel { Background = Ae(0x323232) };              // panel background
            var header = new DockPanel { Height = 15 };
            header.Children.Add(new Border { Height = 1, Background = Ae(0x545454) }); // divider under tabs
            DockPanel.SetDock(header.Children[0], Dock.Bottom);
            header.Children.Add(new TextBlock { Text = title, FontSize = 8.5, Foreground = Ae(0xD1D1D1), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            DockPanel.SetDock(header, Dock.Top);
            body.Children.Add(header);
            if (content != null) body.Children.Add(content);
            var panel = new Border { Child = body, Margin = new Thickness(1), CornerRadius = new CornerRadius(3), ClipToBounds = true };
            Grid.SetRow(panel, r);
            Grid.SetColumn(panel, c);
            Grid.SetColumnSpan(panel, span);
            root.Children.Add(panel);
        }

        var project = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
        var row = 0;
        foreach (var label in _editor.Labels.Take(4))
        {
            var selected = row++ == 1;
            var item = new StackPanel { Orientation = Orientation.Horizontal };
            item.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(1), Background = label.Brush, Margin = new Thickness(0, 0, 5, 0) });
            item.Children.Add(Text($"Comp {row}", 0xEBEBEB));
            project.Children.Add(new Border { Child = item, Padding = new Thickness(6, 1, 6, 1), BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = Ae(0x262626), Background = selected ? Ae(0x096FD1) : Brushes.Transparent });   // list lines / selection
        }
        Panel(1, 0, "Project", project);
        Panel(1, 1, "Composition", new Border { Background = new SolidColorBrush(Color.FromRgb(0x5A, 0x7D, 0x9A)), Margin = new Thickness(28, 8, 28, 8),
            Child = new Border { Background = new LinearGradientBrush(Color.FromRgb(0xE8, 0xB0, 0x6A), Color.FromRgb(0x6A, 0x3F, 0x8E), 90) } });
        Panel(1, 2, "Effect Controls", new StackPanel { Margin = new Thickness(6, 5, 6, 0), Children =
        {
            new DockPanel { Children = { Text("Opacity", 0xEBEBEB), new TextBlock { Text = "100 %", FontSize = 8, Foreground = Ae(0x72B7F9), HorizontalAlignment = HorizontalAlignment.Right } } },
            new Border { Height = 11, CornerRadius = new CornerRadius(2), Background = Ae(0x262626), Margin = new Thickness(0, 4, 0, 0),
                Child = new TextBlock { Text = "None", FontSize = 7.5, Foreground = Ae(0xEBEBEB), Margin = new Thickness(4, 0, 0, 0) } },
        } });

        // Timeline: layer list on the left, tracks on the right, work area + playhead.
        var timeline = new Grid { Margin = new Thickness(0, 1, 0, 0) };
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeline.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star) });
        var list = new StackPanel();
        var tracks = new StackPanel();
        tracks.Children.Add(new Border { Height = 5, Background = Ae(0x4D4D4D), Margin = new Thickness(0, 0, 0, 1) });   // work area bar
        list.Children.Add(new Border { Height = 6 });
        var layer = 0;
        foreach (var label in _editor.Labels.Take(3))
        {
            var lr = new StackPanel { Orientation = Orientation.Horizontal, Background = Ae(0x3F3F3F), Height = 11, Margin = new Thickness(0, 0, 0, 1) };
            lr.Children.Add(new Border { Width = 6, Height = 6, Margin = new Thickness(4, 0, 4, 0), Background = Ae(0xB2B2B2), CornerRadius = new CornerRadius(1) });   // switch icon
            lr.Children.Add(new Border { Width = 6, Height = 6, Margin = new Thickness(0, 0, 4, 0), Background = label.Brush });
            lr.Children.Add(Text($"Layer {++layer}", 0xEBEBEB, 7.5));
            list.Children.Add(lr);
            var track = new Grid { Background = Ae(0x434343), Height = 11, Margin = new Thickness(0, 0, 0, 1) };
            track.Children.Add(new Border { Background = label.Brush, Margin = new Thickness(layer * 14, 2, 30 - layer * 6, 2), CornerRadius = new CornerRadius(1) });
            tracks.Children.Add(track);
            if (layer == 2)
            {
                list.Children.Add(new Border { Height = 9, Background = Ae(0x393939), Margin = new Thickness(0, 0, 0, 1),
                    Child = Text("   Position", 0xEBEBEB, 7) });
                var prop = new Grid { Height = 9, Background = Ae(0x393939), Margin = new Thickness(0, 0, 0, 1) };
                prop.Children.Add(new Border { Width = 6, Height = 6, Background = Ae(0x707070), RenderTransform = new RotateTransform(45, 3, 3),
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(40, 0, 0, 0) });                         // keyframe
                tracks.Children.Add(prop);
            }
        }
        Grid.SetColumn(tracks, 1);
        timeline.Children.Add(list);
        timeline.Children.Add(tracks);
        var playhead = new Border { Width = 1, Background = Ae(0x54A3F6), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(70, 0, 0, 0) };
        Grid.SetColumn(playhead, 1);
        timeline.Children.Add(playhead);
        Panel(2, 0, "Timeline", timeline, span: 3);

        TintPreview.Child = root;
    }

    static SolidColorBrush Tinted(InterfaceTint tint, byte r, byte g, byte b)
    {
        var (tr, tg, tb) = tint.Apply(r, g, b);
        return Solid(tr, tg, tb);
    }

    static SolidColorBrush Solid(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    // ---------------------------------------------------------------- Tray / lifetime

    public void StartInTray() => EnsureTray();

    /// <summary>
    /// Dev aid (--snapshot &lt;dir&gt;): renders the Library, then the Studio on each tab (and each tab's whole
    /// page, however far it scrolls), to PNG off-screen, then exits.
    /// </summary>
    public void RenderSnapshots(string dir, string? themeName = null)
    {
        Directory.CreateDirectory(dir);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -20000;
        ShowActivated = false;
        ShowInTaskbar = false;
        AllColorsExpander.IsExpanded = true;
        FineTuneExpander.IsExpanded = true;
        AdvancedExpander.IsExpanded = true;
        ((Panel)Content).Background = Background;
        Show();
        if (themeName != null)
            ThemeList.SelectedItem = ThemeList.Items.OfType<ThemeEntry>().FirstOrDefault(t => t.Name == themeName) ?? ThemeList.SelectedItem;
        // The preview draws a moment after a theme is picked: wait for it (and the cards' pictures), so the renders show them.
        _previewTimer.Stop();
        var drawn = RefreshThemePreviewAsync();
        var waiting = new DispatcherFrame();
        drawn.ContinueWith(_ => waiting.Continue = false, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(waiting);
        RefreshThemeSplashPreview();
        var settle = new DispatcherFrame();
        var settleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        settleTimer.Tick += (_, _) => { settleTimer.Stop(); settle.Continue = false; };
        settleTimer.Start();
        Dispatcher.PushFrame(settle);

        void Window(string name)
        {
            Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            var content = (FrameworkElement)Content;
            var dpi = VisualTreeHelper.GetDpi(this);
            var bmp = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX), (int)(content.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var file = File.Create(Path.Combine(dir, name));
            encoder.Save(file);
        }

        Window("library.png");
        ShowStudio(animate: false);
        for (var i = 0; i < Tabs.Items.Count; i++)
        {
            Tabs.SelectedIndex = i;
            var header = (string)((TabItem)Tabs.Items[i]).Header;
            Window($"tab{i}-{header}.png");
            // The whole page of the tab too, however far it scrolls.
            if (((TabItem)Tabs.Items[i]).Content is ScrollViewer { Content: FrameworkElement page })
                SnapshotElement(page, Path.Combine(dir, $"page{i}-{header}.png"));
        }
        SnapshotLoaders(Path.Combine(dir, "loaders.png"));
        // The preview a published or exported pack carries (drawn on the standard workspace, not yours).
        var shared = RenderAePreviewAsync(_editor.ToTheme(), PackImages.CoverWidth, PackImages.CoverHeight, AeLayout.Standard);
        var sharedDone = new DispatcherFrame();
        shared.ContinueWith(_ => sharedDone.Continue = false, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(sharedDone);
        if (shared.Result is { } picture) File.WriteAllBytes(Path.Combine(dir, "shared-preview.jpg"), PackImages.Jpeg(picture));
        ExitApp();
    }

    /// <summary>Every loader at eight moments of its loop, on tiles: a contact sheet to check how they're drawn.</summary>
    static void SnapshotLoaders(string path)
    {
        const int tile = 56, gap = 10, steps = 8;
        var kinds = Enum.GetValues<LoaderKind>();
        double width = gap + steps * (tile + gap), height = gap + kinds.Length * (tile + gap);
        var page = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x1C));
        var card = new SolidColorBrush(Color.FromRgb(0x1D, 0x1E, 0x25));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(page, null, new Rect(0, 0, width, height));
            for (var row = 0; row < kinds.Length; row++)
                for (var step = 0; step < steps; step++)
                {
                    var box = new Rect(gap + step * (tile + gap), gap + row * (tile + gap), tile, tile);
                    dc.DrawRoundedRectangle(card, null, box, 10, 10);
                    box.Inflate(-16, -16);
                    Loader.Draw(dc, kinds[row], Brushes.White, box, step / (double)steps);
                }
        }
        var bmp = new RenderTargetBitmap((int)width * 2, (int)height * 2, 192, 192, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>Renders one element (even when scrolled out of view) to a PNG.</summary>
    void SnapshotElement(FrameworkElement element, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var w = element.ActualWidth;
        var h = element.ActualHeight;
        if (w < 1 || h < 1) return;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Background, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, w, h));
        }
        var bmp = new RenderTargetBitmap((int)(w * dpi.DpiScaleX), (int)(h * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    void EnsureTray()
    {
        if (_tray != null) return;
        _tray = new TrayIcon(
            open: ShowFromTray,
            toggleWallpaper: SetWallpaperFromTray,
            exit: () => _ = ExitAsync());
        _tray.SetWallpaperChecked(_settings.Wallpaper.Enabled);
    }

    void ShowFromTray() => BringToFront();

    /// <summary>Shows the window (from the tray or minimized) in front of everything; also what a second launch does.</summary>
    public void BringToFront()
    {
        if (_exiting) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        // Activate alone can leave the window behind others when another app has the foreground: a brief topmost flip gets it there.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;
        if (_settings.Wallpaper.Enabled || _pending != null)
        {
            e.Cancel = true;
            Hide();
            var first = _tray == null;
            EnsureTray();
            if (first)
                _tray!.Notify("Still running", _pending != null
                    ? "Waiting for After Effects to close so the theme can be applied."
                    : "Keeping your AE wallpaper on. Right-click the tray icon to exit.");
            return;
        }
        e.Cancel = true;
        _ = ExitAsync();
    }

    /// <summary>
    /// Quits, asking first if there are unsaved edits or if Live in AE is currently showing a preview in After Effects.
    /// </summary>
    async System.Threading.Tasks.Task ExitAsync()
    {
        if (_exiting) return;
        if (IsDirty)
        {
            if (!IsVisible) BringToFront();
            if (!ConfirmLeaveEdits("Quitting drops the changes.")) return;
        }
        if (_liveBackup != null)
        {
            if (!IsVisible) BringToFront();
            var name = string.IsNullOrWhiteSpace(_editor.Name) ? "this theme" : $"“{_editor.Name.Trim()}”";
            var answer = Dialogs.Ask(this, "Keep this look in After Effects?",
                $"Live in AE is showing {name} in After Effects right now. Do you want to put After Effects back to how it was before, or keep this look in After Effects?",
                ("Put AE back", MessageBoxResult.Yes), ("Keep in AE", MessageBoxResult.No), ("Cancel", MessageBoxResult.Cancel));
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.No)
            {
                await EndLiveKeepingAe();
            }
            else
            {
                SetLiveSwitch(false);
                await TurnLiveOffAsync();
            }
        }
        ExitApp();
    }

    void ExitApp()
    {
        _exiting = true;
        _statusTimer.Stop();
        _soundPlayer?.Stop();
        _soundPlayer?.Dispose();
        _soundPlayer = null;
        _overlay.Dispose();
        _tray?.Dispose();
        _tray = null;
        Application.Current.Shutdown();
    }
}
