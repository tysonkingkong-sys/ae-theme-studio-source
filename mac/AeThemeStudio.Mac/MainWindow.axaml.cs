using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using AeThemeStudio.Core;

namespace AeThemeStudio.Mac;

public sealed partial class MainWindow : Window
{
    /// <summary>One color in the editor: its swatch to click and its code to type.</summary>
    sealed class Slot
    {
        public string Label = "", Hex = "#808080";
        public InterfaceElements.Element? Element; // set for the "All colors" rows
        public bool CanReset, Custom;              // a color set by hand, instead of following the six main ones
        public Button Swatch = new() { Classes = { "swatch" } };
        public TextBox Box = new() { Classes = { "hex" } };
        public TextBlock Auto = new() { Text = "auto", Classes = { "caption" }, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        public Button Reset = new() { Content = "Reset", Classes = { "ghost" }, Padding = new Thickness(6, 3), Margin = new Thickness(2, 0, 0, 0) };
    }

    readonly ThemeLibrary _library = new();
    readonly AppSettings _settings = AppSettings.Load();
    readonly ICommunityStore? _community = CommunityConfig.Open();
    readonly List<Slot> _palette = new(), _elements = new();
    readonly Slot _textHue = new() { Label = "Text hue", CanReset = true };
    Theme _theme = new();  // the theme in the Studio; its parts the Mac version doesn't edit ride along untouched
    string? _path;         // its file in My themes; null for a built-in theme
    bool _dirty, _loading, _closing;

    public MainWindow()
    {
        InitializeComponent();
        TextHueRow.Children.Add(Row(_textHue));
        ShowLibrary();
        SetStatus("Open After Effects, pick a theme, and press Apply.");
        PublishButton.IsVisible = _community != null;
        _ = LoadCommunityAsync();

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (files is { Count: > 0 }) Import(files);
        });
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.S && (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0 && StudioView.IsVisible) Save();
        };
        Closing += (_, e) =>
        {
            if (!_dirty || _closing) return;
            e.Cancel = true;
            AskAboutChanges(() => { _closing = true; Close(); });
        };
    }

    /// <summary>A question in a small pop-up at a control. Each answer is a button; clicking away answers nothing.</summary>
    static void Ask(Control at, string question, params (string label, Action act)[] answers)
    {
        var flyout = new Flyout();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, act) in answers)
        {
            var button = new Button { Content = label };
            if (buttons.Children.Count == 0) button.Classes.Add("primary");
            button.Click += (_, _) => { flyout.Hide(); act(); };
            buttons.Children.Add(button);
        }
        flyout.Content = new StackPanel { Spacing = 10, MaxWidth = 280, Children = { new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap }, buttons } };
        flyout.ShowAt(at);
    }

    void SetStatus(string text, bool good = false, bool error = false)
    {
        Status.Text = text;
        Status.Foreground = (IBrush)this.FindResource(good ? "Good" : error ? "Danger" : "Muted")!;
    }

    static IBrush Brush(string hex) => new SolidColorBrush(Color.TryParse(hex, out var c) ? c : Colors.Gray);

    // ---------------------------------------------------------------- Library

    void ShowLibrary()
    {
        Cards.Children.Clear();
        foreach (var theme in Presets.All) Cards.Children.Add(Card(theme, null));
        foreach (var (theme, path) in _library.List()) Cards.Children.Add(Card(theme, path));
        StudioView.IsVisible = false;
        LibraryView.IsVisible = true;
        _dirty = false;
    }

    static MenuItem Item(string header, Action act)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => act();
        return item;
    }

    /// <summary>A card: its picture, its name with a "…" button for the card's menu (also on right-click), and a line under them.</summary>
    Button NewCard(string name, Panel picture, Control under, ContextMenu menu)
    {
        var more = new Button { Content = "…", Classes = { "ghost" }, Padding = new Thickness(8, 0), Margin = new Thickness(0, 8, 0, 0) };
        ToolTip.SetTip(more, "More actions");
        var title = new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 12, 4, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        var top = new DockPanel { Children = { more, title } };
        DockPanel.SetDock(more, Dock.Right);
        var frame = new Border { Height = 176, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = (IBrush)this.FindResource("Well")!, Child = picture };
        var card = new Button { Classes = { "card" }, Width = 336, ContextMenu = menu, Content = new StackPanel { Children = { frame, top, under } } };
        more.Click += (_, _) => menu.Open(card);
        return card;
    }

    /// <summary>While the pointer is on a card, something else lies over its picture (made the first time it's wanted).</summary>
    static void OnHover(Button card, Panel picture, Func<Task<Control?>> make)
    {
        Control? over = null;
        var asked = false;
        card.PointerEntered += async (_, _) =>
        {
            if (asked) { if (over != null) over.IsVisible = true; return; }
            asked = true;
            if ((over = await make()) == null) return;
            over.IsVisible = card.IsPointerOver;
            picture.Children.Add(over);
        };
        card.PointerExited += (_, _) => { if (over != null) over.IsVisible = false; };
    }

    /// <summary>Puts a picture on a card once it has been read, off the screen's thread. No picture: the card stays as it is.</summary>
    static async Task ShowCover(Panel picture, Func<Task<Bitmap?>> read)
    {
        if (await Task.Run(read) is { } bitmap) picture.Children[0] = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
    }

    Button Card(Theme theme, string? path)
    {
        // The picture: the theme's poster, else its splash, else its colors as stripes. Under the pointer: After Effects in its colors.
        var colors = new List<string>();
        if (theme.Interface is { Strength: > 0 } tint) colors.AddRange(tint.Palette is { } p ? new[] { p.Background, p.Panel, p.Surface, p.Accent } : new[] { tint.Color });
        if (theme.Labels != null) colors.AddRange(theme.Labels.Take(7 - colors.Count).Select(l => l.Color));
        var stripes = new UniformGrid { Rows = 1 };
        foreach (var hex in colors) stripes.Children.Add(new Border { Background = Brush(hex) });
        var picture = new Panel { Children = { stripes } };

        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var hex in colors) dots.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Brush(hex) });
        var kind = new TextBlock { Text = path == null ? "Built-in" : "My theme", Classes = { "caption" } };
        var caption = new DockPanel { Margin = new Thickness(4, 4, 4, 2), Children = { dots, kind } };
        DockPanel.SetDock(dots, Dock.Right);

        Button card = null!;
        var menu = new ContextMenu
        {
            Items =
            {
                Item("Open", () => Open(theme, path)),
                Item("Apply to After Effects", () => _ = RunInAfterEffects(theme.Name, theme.Interface, off: false)),
                Item("Duplicate", () => Duplicate(theme)),
                Item("Export…", () => _ = Export(theme)),
            },
        };
        if (path != null) // Delete: only your own themes
            menu.Items.Add(Item("Delete", () => Ask(card, $"Delete “{theme.Name}” from your themes? This can't be undone.", ("Delete it", () => Delete(path, theme.Name)))));
        card = NewCard(theme.Name, picture, caption, menu);
        card.Click += (_, _) => Open(theme, path);
        if ((ThemePack.FileIn(theme.PackDir, ThemePack.CoverFile) ?? theme.Splash?.Image) is { Length: > 0 } cover && File.Exists(cover))
            _ = ShowCover(picture, () =>
            {
                try
                {
                    using var stream = File.OpenRead(cover);
                    return Task.FromResult<Bitmap?>(Bitmap.DecodeToWidth(stream, 672));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { return Task.FromResult<Bitmap?>(null); } // not a picture: the stripes stay
            });
        if (theme.Interface is { } look)
            OnHover(card, picture, () =>
            {
                var view = new ThemePreview { Stretch = Stretch.UniformToFill };
                view.Show(look);
                return Task.FromResult<Control?>(view);
            });
        return card;
    }

    void Duplicate(Theme theme)
    {
        var copy = theme.Clone();
        copy.Name += " (copy)";
        try
        {
            _library.Save(copy);
            ShowLibrary();
            SetStatus($"Added “{copy.Name}” to your themes.", good: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Couldn't duplicate it: {ex.Message.Split('\n')[0]}", error: true);
        }
    }

    async void Import_Click(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a theme",
            AllowMultiple = true,
            FileTypeFilter = new[] { new FilePickerFileType("AE Theme Studio themes") { Patterns = new[] { "*" + ThemeLibrary.Extension, "*" + ThemePack.Extension } } },
        });
        Import(picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    void Import(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        var added = new List<string>();
        string? trouble = null;
        foreach (var file in files)
        {
            try
            {
                var pack = file.EndsWith(ThemePack.Extension, StringComparison.OrdinalIgnoreCase);
                var path = pack ? _library.ImportPack(file) : _library.FindSame(file) ?? _library.Import(file); // the same file twice: the one already here
                added.Add(pack ? ThemePack.Load(System.IO.Path.GetDirectoryName(path)!).Name : ThemeLibrary.Read(path).Name);
            }
            // Any file can be picked or dropped here; whatever is wrong with it, say so and carry on.
            catch (Exception ex) when (ex is not OutOfMemoryException) { trouble = $"Couldn't import {System.IO.Path.GetFileName(file)}. {ex.Message.Split('\n')[0]}"; }
        }
        if (added.Count > 0 && !StudioView.IsVisible) ShowLibrary();
        if (trouble != null) SetStatus(trouble, error: true);
        else SetStatus($"Added “{string.Join("”, “", added)}” to your themes.", good: true);
    }

    // ---------------------------------------------------------------- Studio

    void Open(Theme theme, string? path)
    {
        _loading = true;
        _theme = theme.Clone();
        _path = path;
        NameBox.Text = theme.Name;
        SaveButton.Content = path == null ? "Save a copy" : "Save";
        DeleteButton.IsVisible = path != null;

        // A theme without a full set of interface colors starts from the standard set.
        var tint = theme.Interface?.Clone() ?? new InterfaceTint { Strength = 1 };
        tint.Palette ??= new InterfacePalette();
        Strength.Value = tint.Strength;
        Vibrance.Value = tint.Vibrance;
        TextColor.Value = tint.TextColor;
        _textHue.Custom = tint.TextHue != null;
        _textHue.Hex = ColorUtil.Normalize(tint.TextHueSource) ?? "#FF4FA3";

        _palette.Clear();
        PaletteRows.Children.Clear();
        string[] names = { "Background", "Panels", "Rows & headers", "Secondary text", "Text", "Accent" };
        var six = tint.Palette.ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            var slot = new Slot { Label = names[i], Hex = ColorUtil.Normalize(six[i]) ?? "#808080" };
            _palette.Add(slot);
            PaletteRows.Children.Add(Row(slot));
        }

        _elements.Clear();
        ElementRows.Children.Clear();
        foreach (var group in InterfaceElements.Groups)
        {
            ElementRows.Children.Add(new TextBlock { Text = group, Classes = { "eyebrow" } });
            foreach (var element in InterfaceElements.All.Where(x => x.Group == group))
            {
                var custom = ColorUtil.Normalize(tint.Elements?.GetValueOrDefault(element.Id));
                var slot = new Slot { Label = element.Name, Element = element, CanReset = true, Custom = custom != null, Hex = custom ?? "#808080" };
                _elements.Add(slot);
                ElementRows.Children.Add(Row(slot));
            }
        }
        _loading = false;
        Refresh();
        _dirty = false;
        LibraryView.IsVisible = false;
        StudioView.IsVisible = true;
    }

    /// <summary>A color's line: swatch, name, code, and "auto" or Reset where it can follow the six main colors.</summary>
    Control Row(Slot slot)
    {
        var label = new TextBlock { Text = slot.Label, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(slot.CanReset ? "Auto,*,Auto,62" : "Auto,*,Auto"), Margin = new Thickness(0, 0, 0, slot.CanReset ? 6 : 8), Children = { slot.Swatch, label, slot.Box } };
        Grid.SetColumn(label, 1);
        Grid.SetColumn(slot.Box, 2);
        if (slot.CanReset)
        {
            grid.Children.Add(slot.Auto);
            grid.Children.Add(slot.Reset);
            Grid.SetColumn(slot.Auto, 3);
            Grid.SetColumn(slot.Reset, 3);
            ToolTip.SetTip(slot.Reset, "Go back to following the main colors");
            slot.Reset.Click += (_, _) => { slot.Custom = false; Refresh(); };
        }
        slot.Swatch.Click += (_, _) =>
        {
            var picker = new ColorPicker(slot.Hex);
            picker.Picked += hex => Set(slot, hex);
            new Flyout { Content = picker, Placement = PlacementMode.LeftEdgeAlignedTop }.ShowAt(slot.Swatch);
        };
        slot.Box.LostFocus += (_, _) => Set(slot, slot.Box.Text);
        slot.Box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Set(slot, slot.Box.Text); };
        return grid;
    }

    /// <summary>A color picked or typed by the person. Anything that isn't a color code puts the old one back.</summary>
    void Set(Slot slot, string? hex)
    {
        if (ColorUtil.Normalize(hex) is not { } color || color == slot.Hex)
        {
            slot.Box.Text = slot.Hex;
            return;
        }
        slot.Hex = color;
        slot.Custom = slot.CanReset;
        Refresh();
    }

    InterfaceTint Tint
    {
        get
        {
            var palette = InterfacePalette.FromArray(_palette.Select(s => s.Hex).ToArray()) ?? new InterfacePalette();
            var custom = _elements.Where(s => s.Custom).ToDictionary(s => s.Element!.Id, s => s.Hex);
            return new InterfaceTint
            {
                Color = palette.Accent,
                Strength = Math.Round(Strength.Value, 2),
                Vibrance = Math.Round(Vibrance.Value, 2),
                TextColor = Math.Round(TextColor.Value, 2),
                TextHue = _textHue.Custom ? _textHue.Hex : null,
                Palette = palette,
                Elements = custom.Count > 0 ? custom : null,
            };
        }
    }

    /// <summary>After any change: colors that follow the main ones are worked out again, and everything on screen is redrawn.</summary>
    void Refresh()
    {
        if (_loading) return;
        _dirty = true;
        var tint = Tint;
        var auto = new InterfaceTint { Strength = 1, Palette = tint.Palette };
        foreach (var slot in _elements.Where(s => !s.Custom)) slot.Hex = InterfaceElements.ColorFor(slot.Element!, auto);
        if (!_textHue.Custom) _textHue.Hex = ColorUtil.Normalize(tint.TextHueSource) ?? _textHue.Hex;
        foreach (var slot in _palette.Concat(_elements).Append(_textHue))
        {
            slot.Swatch.Background = Brush(slot.Hex);
            slot.Box.Text = slot.Hex;
            slot.Auto.IsVisible = !slot.Custom;
            slot.Reset.IsVisible = slot.Custom;
        }
        StrengthText.Text = tint.Strength <= 0 ? "Off" : $"{tint.Strength * 100:0}%";
        VibranceText.Text = tint.Vibrance <= 0 ? "As picked" : $"{tint.Vibrance * 100:0}%";
        TextColorText.Text = tint.TextColor <= 0 ? "White" : $"{tint.TextColor * 100:0}%";
        AllColorsCaption.Text = $"{_elements.Count(s => s.Custom)} set by hand; the rest follow the six colors above";
        Preview.Show(tint);

        // Which of the theme's text is hard to read against what it sits on ("text on panel: 3.1:1 (needs 7:1) …").
        var hard = ColorTheory.Check(Current()).Where(i => i.Contains(":1 (needs") && !i.StartsWith("expression")).Select(i => i[..i.IndexOf(':')]).ToList();
        ReadabilityRow.IsVisible = hard.Count > 0;
        ReadabilityText.Text = "Hard to read in After Effects: " + string.Join(", ", hard) + ".";
        if (Live.IsChecked == true) PushLive();
    }

    void FixReadability_Click(object? sender, RoutedEventArgs e)
    {
        var theme = Current();
        ColorTheory.Repair(theme);
        Open(theme, _path);
        _dirty = true;
        SetStatus("Adjusted the colors that were hard to read. Save or Apply to keep them.", good: true);
    }

    void Slider_Changed(object? sender, RangeBaseValueChangedEventArgs e) => Refresh();

    // Raised a moment after the text changes, so it is compared with the name the theme opened with.
    void Name_Changed(object? sender, TextChangedEventArgs e) => _dirty |= NameBox.Text != _theme.Name;

    /// <summary>The theme as it is on screen.</summary>
    Theme Current()
    {
        var theme = _theme.Clone();
        theme.Name = NameBox.Text?.Trim() is { Length: > 0 } name ? name : "Untitled";
        theme.Interface = Tint;
        return theme;
    }

    void Save_Click(object? sender, RoutedEventArgs e) => Save();

    /// <summary>Saves over your own theme; a built-in theme becomes a new theme of yours. False if saving failed.</summary>
    bool Save()
    {
        var theme = Current();
        if (_path == null && Presets.All.Any(p => p.Name == theme.Name)) theme.Name += " (copy)";
        try
        {
            _path = _library.Save(theme, _path);
            Open(theme, _path);
            SetStatus($"Saved “{theme.Name}” to your themes.", good: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Save failed: {ex.Message.Split('\n')[0]} The theme is still open here.", error: true);
            return false;
        }
    }

    void Back_Click(object? sender, RoutedEventArgs e)
    {
        if (_dirty) AskAboutChanges(ShowLibrary);
        else ShowLibrary();
    }

    /// <summary>Unsaved changes are never dropped without asking: Save or Don't save, then <paramref name="then"/>.</summary>
    void AskAboutChanges(Action then) => Ask(BackButton, $"Save your changes to “{NameBox.Text}”?",
        ("Save", () => { if (Save()) { _dirty = false; then(); } }),
        ("Don't save", () => { _dirty = false; then(); }));

    async void Export_Click(object? sender, RoutedEventArgs e) => await Export(Current());

    /// <summary>Saves a theme as a file to send: a pack with its pictures and sounds, or (named .aetheme.json) its settings alone.</summary>
    async Task Export(Theme theme)
    {
        var safeName = string.Concat(theme.Name.Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export theme",
            SuggestedFileName = (safeName.Length == 0 ? "theme" : safeName) + ThemePack.Extension,
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Theme pack, with its pictures and sounds") { Patterns = new[] { "*" + ThemePack.Extension } },
                new FilePickerFileType("Settings only") { Patterns = new[] { "*" + ThemeLibrary.Extension } },
            },
        });
        if (picked?.TryGetLocalPath() is not { } path) return;
        string? built = null;
        SetStatus($"Exporting “{theme.Name}”…");
        try
        {
            if (path.EndsWith(ThemeLibrary.Extension, StringComparison.OrdinalIgnoreCase)) ThemeLibrary.Write(theme, path);
            else
            {
                if (!path.EndsWith(ThemePack.Extension, StringComparison.OrdinalIgnoreCase)) path += ThemePack.Extension;
                built = (await BuildPackAsync(theme)).file;
                File.Move(built, path, overwrite: true);
            }
            SetStatus($"Exported to {path}", good: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetStatus($"Export failed: {ex.Message.Split('\n')[0]} Try another folder or file name.", error: true);
        }
        finally { Discard(built); }
    }

    /// <summary>A file made in the temp folder on the way to somewhere else: gone once it's no longer needed.</summary>
    static void Discard(string? file)
    {
        try { if (file != null) File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void Delete_Click(object? sender, RoutedEventArgs e)
    {
        DeleteButton.Flyout?.Hide();
        if (_path != null) Delete(_path, _theme.Name);
    }

    void Delete(string path, string name)
    {
        try
        {
            _library.Delete(path);
            ShowLibrary();
            SetStatus($"Deleted “{name}”.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Couldn't delete it: {ex.Message.Split('\n')[0]}", error: true);
        }
    }

    // ---------------------------------------------------------------- Packs and the Community

    /// <summary>
    /// A theme as a pack file in the temp folder, with its card pictures: the pack's own cover if it has one, else
    /// its splash or first picture cropped to a card, else After Effects in its colors.
    /// </summary>
    async Task<(string file, byte[] cover, byte[]? preview)> BuildPackAsync(Theme theme)
    {
        // After Effects wearing the theme is drawn here in colors only, so a theme with pictures goes without that one.
        byte[]? preview = null;
        if (theme.Interface is { } tint && theme.Backgrounds?.AllLayers().Count is null or 0)
        {
            var view = new ThemePreview { Stretch = Stretch.UniformToFill };
            view.Show(tint);
            var frame = new Border { Width = PackImages.CoverWidth, Height = PackImages.CoverHeight, ClipToBounds = true, Child = view };
            frame.Measure(new Size(PackImages.CoverWidth, PackImages.CoverHeight));
            frame.Arrange(new Rect(0, 0, PackImages.CoverWidth, PackImages.CoverHeight));
            using var drawn = new RenderTargetBitmap(new PixelSize(PackImages.CoverWidth, PackImages.CoverHeight));
            drawn.Render(frame);
            preview = PackImages.Jpeg(drawn, 86);
        }
        var art = new[] { ThemePack.FileIn(theme.PackDir, ThemePack.CoverFile), theme.Splash?.Image }.Concat(theme.Backgrounds?.AllLayers().Select(l => l.Path) ?? Array.Empty<string>())
            .FirstOrDefault(f => !string.IsNullOrEmpty(f) && File.Exists(f));
        var cover = (art != null ? PackImages.CoverFrom(art) : null) ?? preview
            ?? throw new InvalidDataException("This theme has nothing to show on its card: add an image or interface colors first.");

        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aetheme-" + Guid.NewGuid().ToString("N"));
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

    int _communityLoad;

    async void CommunityRefresh_Click(object? sender, RoutedEventArgs e) => await LoadCommunityAsync();

    /// <summary>Fills the Community section from the store (or says why it's empty).</summary>
    async Task LoadCommunityAsync()
    {
        void Note(string text) { CommunityNote.Text = text; CommunityNote.IsVisible = text.Length > 0; }
        CommunityRefresh.IsVisible = _community != null;
        if (_community == null)
        {
            Note("Community themes aren't connected right now. You can still share themes with Export… and Import….");
            return;
        }
        var load = ++_communityLoad;
        CommunityRefresh.IsEnabled = false;
        Note(CommunityCards.Children.Count == 0 ? "Loading…" : "");
        try
        {
            var themes = await _community.ListAsync();
            if (load != _communityLoad) return;
            CommunityCards.Children.Clear();
            // What others published is shown cleaned, and not more of it than a list can sensibly hold.
            foreach (var theme in themes.Take(500).Select(t => t.Tidy())) CommunityCards.Children.Add(CommunityCard(theme));
            Note(themes.Count == 0 ? "Nobody has published a theme yet. Open one of yours and press Publish to be the first." : "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The Community section is other people's servers and files: whatever goes wrong there is a note here.
            if (load != _communityLoad) return;
            CommunityCards.Children.Clear();
            var why = ex.Message.Split('\n')[0];
            Note($"Couldn't reach {_community.Name}: {(why.Length > 300 ? why[..300] + "…" : why)}");
        }
        finally
        {
            if (load == _communityLoad) CommunityRefresh.IsEnabled = true;
        }
    }

    static readonly SemaphoreSlim CoverGate = new(4);

    /// <summary>A published theme's card: click to add it to your themes. Under the pointer: After Effects wearing it, when it was published with that picture.</summary>
    Button CommunityCard(CommunityTheme theme)
    {
        var store = _community!;
        var picture = new Panel { Children = { new Panel() } };
        var byline = new TextBlock { Text = string.IsNullOrWhiteSpace(theme.Author) ? "Shared by someone" : "by " + theme.Author, Classes = { "caption" }, Margin = new Thickness(4, 4, 4, 2), TextTrimming = TextTrimming.CharacterEllipsis };
        Button card = null!;
        var menu = new ContextMenu
        {
            Items =
            {
                Item("Add to my themes", () => _ = AddFromCommunity(theme, card)),
                Item("Report…", () => Ask(card, $"Tell whoever runs {store.Name} that “{theme.Name}” shouldn't be there (it's offensive, broken, or someone else's work)? Enough reports hide a theme until it's looked at.",
                    ("Report", () => _ = Report(theme)))),
            },
        };
        card = NewCard(theme.Name, picture, byline, menu);
        card.Click += (_, _) => _ = AddFromCommunity(theme, card);

        // The cover: four are fetched at a time, and each is kept on disk after its first download (a published cover never changes).
        var kept = System.IO.Path.Combine(AppPaths.DataDir, "thumbs",
            "cover-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(theme.CoverUrl)))[..20] + ".jpg");
        _ = ShowCover(picture, async () =>
        {
            await CoverGate.WaitAsync();
            try
            {
                if (File.Exists(kept)) return PackImages.FromBytes(File.ReadAllBytes(kept));
                var bytes = await store.PictureAsync(theme.CoverUrl);
                var cover = PackImages.FromBytes(bytes);
                if (cover != null)
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(kept)!);
                    File.WriteAllBytes(kept, bytes!);
                }
                return cover;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            finally { CoverGate.Release(); }
        });
        if (theme.PreviewUrl is { } preview)
            OnHover(card, picture, async () => PackImages.FromBytes(await store.PictureAsync(preview)) is { } bitmap ? new Image { Source = bitmap, Stretch = Stretch.UniformToFill } : null);
        return card;
    }

    /// <summary>A click on a published theme: download it, add it to your themes, open it in the Studio.</summary>
    async Task AddFromCommunity(CommunityTheme theme, Button card)
    {
        if (_community == null || !card.IsEnabled) return;
        // Already in your themes: open that copy instead of downloading another.
        var mine = _library.List().FirstOrDefault(t => t.theme.PackDir != null
            && string.Equals(t.theme.Name, theme.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.theme.Author ?? "", theme.Author ?? "", StringComparison.OrdinalIgnoreCase));
        if (mine.theme != null)
        {
            Open(mine.theme, mine.path);
            SetStatus($"“{theme.Name}” is already in your themes. Nothing in After Effects changes until you Apply.");
            return;
        }
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aetheme-" + Guid.NewGuid().ToString("N") + ThemePack.Extension);
        card.IsEnabled = false;
        try
        {
            SetStatus($"Getting “{theme.Name}”…");
            await _community.DownloadAsync(theme, file);
            var path = _library.ImportPack(file);
            Open(ThemePack.Load(System.IO.Path.GetDirectoryName(path)!), path);
            SetStatus($"“{theme.Name}” is in your themes now. Nothing in After Effects changes until you Apply.", good: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) // someone else's server and file: any failure is a message
        {
            SetStatus($"Couldn't add “{theme.Name}”: {ex.Message.Split('\n')[0]}", error: true);
        }
        finally
        {
            card.IsEnabled = true;
            Discard(file);
        }
    }

    async Task Report(CommunityTheme theme)
    {
        try
        {
            await _community!.ReportAsync(theme);
            SetStatus($"Reported “{theme.Name}”. Thanks.", good: true);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            SetStatus($"The report didn't go through: {ex.Message.Split('\n')[0]}", error: true);
        }
    }

    /// <summary>Publish…: asks for the name to publish under and who it's by, then sends the theme to the Community.</summary>
    void Publish_Click(object? sender, RoutedEventArgs e)
    {
        var name = new TextBox { Text = NameBox.Text, MaxLength = CommunityTheme.MaxName };
        var author = new TextBox { Text = _settings.PublisherName ?? "", MaxLength = CommunityTheme.MaxAuthor, PlaceholderText = "Leave empty to stay anonymous" };
        var mine = new CheckBox { Content = new TextBlock { Text = "I made this, or I'm allowed to share everything in it (pictures, sounds, fonts).", TextWrapping = TextWrapping.Wrap } };
        var publish = new Button { Classes = { "primary" }, Content = "Publish", IsEnabled = false };
        mine.IsCheckedChanged += (_, _) => publish.IsEnabled = mine.IsChecked == true;
        var flyout = new Flyout
        {
            Placement = PlacementMode.Top,
            Content = new StackPanel
            {
                Spacing = 8, Width = 320,
                Children =
                {
                    new TextBlock { Text = "Publish this theme", Classes = { "section" } },
                    new TextBlock { Classes = { "caption" }, TextWrapping = TextWrapping.Wrap, Text = $"It goes to {_community!.Name} with its pictures and sounds, and shows up in the Community section of everyone using AE Theme Studio. Once it's published you can't edit it or take it back from here." },
                    new TextBlock { Text = "Theme name", Classes = { "caption" } }, name,
                    new TextBlock { Text = "Your name", Classes = { "caption" } }, author,
                    mine, publish,
                },
            },
        };
        publish.Click += (_, _) => { flyout.Hide(); _ = Publish(name.Text, author.Text); };
        flyout.ShowAt(PublishButton);
    }

    async Task Publish(string? name, string? author)
    {
        // One line each, card-sized, whatever was pasted into the boxes.
        var theme = Current();
        theme.Name = CommunityTheme.Label(name, CommunityTheme.MaxName);
        theme.Author = CommunityTheme.Label(author, CommunityTheme.MaxAuthor);
        if (theme.Name.Length == 0) { SetStatus("Give the theme a name to publish it.", error: true); return; }
        _settings.PublisherName = theme.Author;
        _settings.Save();

        string? file = null;
        PublishButton.IsEnabled = false;
        try
        {
            SetStatus($"Packing “{theme.Name}”…");
            var pack = await BuildPackAsync(theme);
            file = pack.file;
            SetStatus($"Publishing “{theme.Name}”…");
            await _community!.PublishAsync(pack.file, theme.Name, theme.Author, pack.cover, pack.preview);
            SetStatus($"Published “{theme.Name}”. It's in everyone's Community section now.", good: true);
            await LoadCommunityAsync();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
        {
            SetStatus($"Publishing didn't work: {ex.Message.Split('\n')[0]}", error: true);
        }
        finally
        {
            PublishButton.IsEnabled = true;
            Discard(file);
        }
    }

    // ---------------------------------------------------------------- After Effects

    async void Apply_Click(object? sender, RoutedEventArgs e)
    {
        var theme = Current();
        await RunInAfterEffects(theme.Name, theme.Interface, off: false);
    }

    async void TurnOff_Click(object? sender, RoutedEventArgs e) => await RunInAfterEffects("", null, off: true);

    void Live_Changed(object? sender, RoutedEventArgs e)
    {
        if (Live.IsChecked == true) PushLive();
        else SetStatus("Live is off. After Effects keeps what it shows now; Apply or Turn off changes that.");
    }

    bool _pushing, _pushAgain;

    /// <summary>Live: After Effects follows the editor. One push at a time; a change made meanwhile goes out right after it.</summary>
    async void PushLive()
    {
        _pushAgain = true;
        if (_pushing) return;
        _pushing = true;
        while (_pushAgain && Live.IsChecked == true)
        {
            _pushAgain = false;
            var theme = Current();
            await RunInAfterEffects(theme.Name, theme.Interface, off: false, live: true);
        }
        _pushing = false;
    }

    readonly SemaphoreSlim _afterEffects = new(1); // the "Apply theme" file runs once at a time

    /// <summary>
    /// Runs the "Apply theme" file (mac/AE Theme for Mac, the one "Export for Mac" on Windows ships) with this
    /// theme's colors: it finds the open After Effects, builds the add-on the first time, and sends the colors.
    /// Live only shows them: nothing is kept for After Effects' next start, and After Effects stays behind this app.
    /// </summary>
    async Task RunInAfterEffects(string name, InterfaceTint? tint, bool off, bool live = false)
    {
        var files = InterfaceTintService.BuildMacZip(name, tint);
        if (files == null && !off && !live)
        {
            SetStatus("Nothing to apply: Strength is Off. Move it up first.", error: true);
            return;
        }
        // No colors to send (Turn off, or Live with Strength at Off): the files are the same ones, built from a standard set.
        off |= files == null;
        files ??= InterfaceTintService.BuildMacZip("", new InterfaceTint { Strength = 1, Palette = new InterfacePalette() })!;
        await _afterEffects.WaitAsync();
        ApplyButton.IsEnabled = live;
        if (!live) SetStatus(off ? "Turning the theme off…" : "Applying… (the first time takes a little longer)");
        try
        {
            var (said, worked, kept) = await Task.Run(() =>
            {
                var folder = System.IO.Path.Combine(AppPaths.DataDir, "mac");
                using (var zip = new ZipArchive(new MemoryStream(files))) zip.ExtractToDirectory(folder, overwriteFiles: true);
                var status = System.IO.Path.Combine(AppPaths.DataDir, "status.txt"); // written by the add-on inside After Effects
                File.Delete(status);
                var start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/bin/bash" : "bash") { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add(System.IO.Path.Combine(folder, "AE Theme for Mac", "Apply theme.command"));
                start.ArgumentList.Add(off ? "off" : "on");
                if (live) start.ArgumentList.Add("live");
                using var process = Process.Start(start)!;
                process.StandardInput.Close(); // its "press Return to close" gets an answer at once
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                // The file's own outcome lines start with ">>>".
                var outcome = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(">>>", StringComparison.Ordinal))?[3..].Trim();
                var ok = File.Exists(status) && File.ReadLines(status).Any(l => l.Trim() == "error=");
                return (outcome, ok, output.Contains("opened again"));
            });
            if (!worked)
            {
                Live.IsChecked = false; // Live stops at the first push that fails, instead of failing again at every change
                // Turn off with After Effects closed has nothing to answer it, and still did its job.
                var done = off && !live && said?.Contains("when it next starts") == true;
                SetStatus(said ?? "After Effects didn't answer. The details are in ae-theme-report.txt in your home folder.", error: !done, good: done);
            }
            else if (live) SetStatus("Live: After Effects shows your changes. Nothing is kept until you press Apply.");
            else if (off) SetStatus("After Effects has its own colors again.", good: true);
            else SetStatus(kept ? $"Applied “{name}”. It stays on, also after After Effects restarts, until you press Turn off."
                : $"Applied “{name}”. Turn off, or quitting After Effects, brings its own colors back.", good: true);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Live.IsChecked = false;
            SetStatus($"Couldn't run Apply: {ex.Message.Split('\n')[0]}", error: true);
        }
        finally
        {
            ApplyButton.IsEnabled = true;
            _afterEffects.Release();
        }
    }

    // ---------------------------------------------------------------- Pictures of the screens

    /// <summary>Saves a picture of the library and of the Studio (first built-in theme, everything unfolded).</summary>
    public async Task SnapshotAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        void Picture(string name)
        {
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)ClientSize.Width, (int)ClientSize.Height));
            bitmap.Render(this);
            bitmap.Save(System.IO.Path.Combine(folder, name), new PngBitmapEncoderOptions());
        }
        await Task.Delay(1500); // the cards' pictures load in the background
        Picture("library.png");
        Open(Presets.All[0], null);
        AllColors.IsExpanded = FineTune.IsExpanded = true;
        await Task.Delay(600);
        Picture("studio.png");
    }
}
