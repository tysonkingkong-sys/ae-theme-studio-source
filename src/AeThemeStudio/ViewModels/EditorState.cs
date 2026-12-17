using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using AeThemeStudio.Core;

namespace AeThemeStudio.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>A number kept in range; "not a number" (which no range check catches) leaves the value as it was.</summary>
    protected static double Clamp(double value, double min, double max, double current) =>
        double.IsNaN(value) ? current : Math.Clamp(value, min, max);
}

public class ColorSlot : ObservableObject
{
    string _hex;

    public ColorSlot(string id, string label, string hex)
    {
        Id = id;
        Label = label;
        _hex = ColorUtil.Normalize(hex) ?? "#808080";
    }

    public string Id { get; }
    public string Label { get; }

    /// <summary>Always "#RRGGBB". Invalid input is rejected and the old value re-shown.</summary>
    public string Hex
    {
        get => _hex;
        set
        {
            var normalized = ColorUtil.Normalize(value);
            if (normalized == null)
            {
                Raise(nameof(Hex));
                return;
            }
            if (Set(ref _hex, normalized)) Raise(nameof(Brush));
        }
    }

    public SolidColorBrush Brush
    {
        get
        {
            var (r, g, b) = ColorUtil.ParseHex(_hex);
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}

/// <summary>One AE interface element. Follows the palette ("auto") until the user picks a color for it.</summary>
public sealed class ElementSlot : ColorSlot
{
    bool _isCustom, _syncing;

    public ElementSlot(InterfaceElements.Element element, string hex, bool isCustom) : base(element.Id, element.Name, hex)
    {
        Element = element;
        _isCustom = isCustom;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Hex) && !_syncing) IsCustom = true;
        };
    }

    public InterfaceElements.Element Element { get; }
    public string Group => Element.Group;

    public bool IsCustom { get => _isCustom; set => Set(ref _isCustom, value); }

    /// <summary>Shows the palette-derived color without marking the element as customized.</summary>
    public void SetAuto(string hex)
    {
        _syncing = true;
        Hex = hex;
        _syncing = false;
    }
}

public sealed class LabelSlot : ColorSlot
{
    string _name;

    public LabelSlot(int index, string name, string hex) : base(index.ToString(), name, hex)
    {
        Index = index;
        _name = name;
    }

    public int Index { get; }

    public string Name
    {
        get => _name;
        set => Set(ref _name, value);
    }
}

/// <summary>The theme being edited. Parts with their "Change…" switch off are left untouched in AE.</summary>
public sealed class EditorState : ObservableObject
{
    string _name = "Untitled";
    bool _changeBrightness = true, _changeLabels = true, _changeExpression = true, _changeFlags, _changeInterface, _useFullPalette, _changeViewer;
    double _brightness, _tintStrength;
    int _viewerBackground = -1;
    bool _changeFonts;
    string _fontFamily = "";
    double _fontScale = 1.0;
    bool _flagsEnabled;
    bool _loading;

    public EditorState()
    {
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UseFullPalette)) RefreshElementDefaults();
            OnChanged();
        };
        TintColor.PropertyChanged += (_, _) => OnChanged();
        TextHueColor.PropertyChanged += (_, _) =>
        {
            if (!_loading) CustomTextHue = true; // picking a color means "use this one"
            OnChanged();
        };
        GridColor.PropertyChanged += (_, _) => OnChanged();
        GuideColor.PropertyChanged += (_, _) => OnChanged();
    }

    public event EventHandler? Changed;

    public ObservableCollection<LabelSlot> Labels { get; } = new();
    public ObservableCollection<ColorSlot> Expression { get; } = new();

    public string Name { get => _name; set => Set(ref _name, value); }
    public bool ChangeBrightness { get => _changeBrightness; set => Set(ref _changeBrightness, value); }
    public double Brightness { get => _brightness; set => Set(ref _brightness, Math.Round(Clamp(value, 0, 1, _brightness), 3)); }
    public bool ChangeLabels { get => _changeLabels; set => Set(ref _changeLabels, value); }
    public bool ChangeExpression { get => _changeExpression; set => Set(ref _changeExpression, value); }
    public bool ChangeFlags { get => _changeFlags; set => Set(ref _changeFlags, value); }
    public bool FlagsEnabled { get => _flagsEnabled; set => Set(ref _flagsEnabled, value); }

    public bool ChangeInterface { get => _changeInterface; set => Set(ref _changeInterface, value); }
    public ColorSlot TintColor { get; } = new("interface", "Interface color", "#8A5CF6");

    /// <summary>True: full color theme (<see cref="PaletteSlots"/>). False: one tint color over AE's greys.</summary>
    public bool UseFullPalette
    {
        get => _useFullPalette;
        set { if (Set(ref _useFullPalette, value)) Raise(nameof(UseTint)); }
    }

    public bool UseTint { get => !_useFullPalette; set => UseFullPalette = !value; }

    /// <summary>Background, Panels, Surfaces, Secondary text, Text, Accent (the native library's order).</summary>
    public ObservableCollection<ColorSlot> PaletteSlots { get; } = new();

    InterfacePalette CurrentPalette() =>
        InterfacePalette.FromArray(PaletteSlots.Select(s => s.Hex).ToArray()) ?? new InterfacePalette();

    void LoadPalette(InterfacePalette palette)
    {
        PaletteSlots.Clear();
        var names = new[] { ("background", "Background"), ("panel", "Panels"), ("surface", "Rows & headers"), ("textDim", "Secondary text"), ("text", "Text"), ("accent", "Accent") };
        var colors = palette.ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            var slot = new ColorSlot(names[i].Item1, names[i].Item2, colors[i]);
            slot.PropertyChanged += (_, _) =>
            {
                RefreshElementDefaults();
                OnChanged();
            };
            PaletteSlots.Add(slot);
        }
    }

    /// <summary>Every AE interface element, grouped (see <see cref="InterfaceElements"/>).</summary>
    public ObservableCollection<ElementSlot> ElementSlots { get; } = new();

    public int CustomElementCount => ElementSlots.Count(s => s.IsCustom);

    void LoadElements(IReadOnlyDictionary<string, string>? custom)
    {
        ElementSlots.Clear();
        foreach (var element in InterfaceElements.All)
        {
            var hex = custom?.GetValueOrDefault(element.Id);
            var slot = new ElementSlot(element, hex ?? "#808080", hex != null);
            slot.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ElementSlot.IsCustom)) Raise(nameof(CustomElementCount));
                OnChanged();
            };
            ElementSlots.Add(slot);
        }
        RefreshElementDefaults();
        Raise(nameof(CustomElementCount)); // a theme can arrive with colors already set by hand
    }

    /// <summary>Re-derives every element that isn't customized from the current palette (or AE's own color in tint mode).</summary>
    public void RefreshElementDefaults()
    {
        var auto = new InterfaceTint { Strength = 1, Palette = UseFullPalette ? CurrentPalette() : null };
        foreach (var slot in ElementSlots.Where(s => !s.IsCustom))
            slot.SetAuto(InterfaceElements.ColorFor(slot.Element, auto));
    }

    public void ResetElement(ElementSlot slot)
    {
        slot.IsCustom = false;
        RefreshElementDefaults();
        OnChanged();
    }

    // ---- Viewer (composition viewer prefs)

    public bool ChangeViewer { get => _changeViewer; set => Set(ref _changeViewer, value); }
    public ColorSlot GridColor { get; } = new("grid", "Grid", "#008000");
    public ColorSlot GuideColor { get; } = new("guide", "Guides", "#20E0FF");
    public int ViewerBackground { get => _viewerBackground; set => Set(ref _viewerBackground, value); }
    // ---- Interface font

    public bool ChangeFonts { get => _changeFonts; set => Set(ref _changeFonts, value); }

    /// <summary>Empty = AE's own font (Adobe Clean).</summary>
    public string FontFamily { get => _fontFamily; set => Set(ref _fontFamily, value?.Trim() ?? ""); }

    public double FontScale
    {
        get => _fontScale;
        set { if (Set(ref _fontScale, Math.Round(Clamp(value, 0.8, 1.3, _fontScale), 2))) Raise(nameof(FontScaleText)); }
    }

    public string FontScaleText => $"{FontScale * 100:0}%";

    public IReadOnlyList<string> SystemFonts { get; } = System.Windows.Media.Fonts.SystemFontFamilies
        .Select(f => f.Source).Distinct().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();

    // ---- Loading splash

    // ---- Render sounds ("" = After Effects' own, "builtin:<id>", or a WAV path)

    bool _changeSounds;
    public bool ChangeSounds { get => _changeSounds; set => Set(ref _changeSounds, value); }

    /// <summary>The chosen After Effects sounds, by slot (see RenderSounds.Slots).</summary>
    public ThemeSounds Sounds { get; private set; } = new();

    public string SoundFor(string slot) => Sounds.Get(slot) ?? "";

    public void SetSound(string slot, string? choice)
    {
        Sounds.Set(slot, choice);
        ChangeSounds = true;
        OnChanged();
    }

    bool _changeSplash, _splashShadeLeft = true;
    string _splashImage = "";
    public bool ChangeSplash { get => _changeSplash; set => Set(ref _changeSplash, value); }
    public string SplashImage { get => _splashImage; set { if (Set(ref _splashImage, value?.Trim() ?? "")) Raise(nameof(SplashThumbnail)); } }
    public bool SplashShadeLeft { get => _splashShadeLeft; set => Set(ref _splashShadeLeft, value); }

    public System.Windows.Media.ImageSource? SplashThumbnail
    {
        get
        {
            if (!System.IO.File.Exists(SplashImage)) return null;
            try
            {
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(SplashImage);
                image.DecodePixelWidth = 320;
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { return null; }
        }
    }

    // ---- Background image layers

    bool _changeBackgrounds;

    public bool ChangeBackgrounds { get => _changeBackgrounds; set => Set(ref _changeBackgrounds, value); }

    bool _liveInAe;

    /// <summary>
    /// "Live in AE": while on, every edit (interface colors, font, images, sounds) goes into the running After
    /// Effects a moment later; switching it off puts back what AE had. One switch for the main window and the
    /// layout editor. Off at start, so nothing reaches AE until asked.
    /// </summary>
    public bool LiveInAe { get => _liveInAe; set => Set(ref _liveInAe, value); }

    /// <summary>Like AE's layers: the first is drawn on top. (The theme stores them bottom to top.)</summary>
    public ObservableCollection<LayerSlot> Layers { get; } = new();

    /// <summary>Raised when any layer changes (for sending them to AE live).</summary>
    public event EventHandler? LayersChanged;

    public IReadOnlyList<LayerSlot.TargetChoice> LayerTargets => LayerSlot.Targets;

    /// <summary>Panel names open in AE right now (filled on request), for "In one panel".</summary>
    public ObservableCollection<string> KnownPanels { get; } = new();

    /// <summary>Adds a layer on top.</summary>
    public LayerSlot AddLayer(ImageLayer layer)
    {
        var slot = LayerSlot.From(layer);
        slot.PropertyChanged += (_, _) => LayersEdited();
        Layers.Insert(0, slot);
        LayersEdited();
        return slot;
    }

    /// <summary>Adds a layer at a position in the list (0 = top).</summary>
    public LayerSlot InsertLayer(int index, ImageLayer layer)
    {
        var slot = LayerSlot.From(layer);
        slot.PropertyChanged += (_, _) => LayersEdited();
        Layers.Insert(Math.Clamp(index, 0, Layers.Count), slot);
        LayersEdited();
        return slot;
    }

    /// <summary>Replaces every layer at once (undo/redo); <paramref name="topFirst"/> in list order.</summary>
    public void ReplaceLayers(IEnumerable<ImageLayer> topFirst)
    {
        var was = _loading;
        _loading = true;
        try
        {
            Layers.Clear();
            foreach (var layer in topFirst)
            {
                var slot = LayerSlot.From(layer);
                slot.PropertyChanged += (_, _) => LayersEdited();
                Layers.Add(slot);
            }
        }
        finally { _loading = was; }
        LayersEdited();
    }

    public void RemoveLayer(LayerSlot slot)
    {
        Layers.Remove(slot);
        LayersEdited();
    }

    public void MoveLayer(LayerSlot slot, int delta)
    {
        var i = Layers.IndexOf(slot);
        var j = i + delta;
        if (i < 0 || j < 0 || j >= Layers.Count) return;
        Layers.Move(i, j);
        LayersEdited();
    }

    bool _markingEnds;

    void LayersEdited()
    {
        if (_markingEnds) return;
        // The top image can't go higher and the bottom one can't go lower: their arrows are dimmed.
        _markingEnds = true;
        for (var i = 0; i < Layers.Count; i++) { Layers[i].CanMoveUp = i > 0; Layers[i].CanMoveDown = i < Layers.Count - 1; }
        _markingEnds = false;
        Raise(nameof(LayerCountText));
        if (_loading) return;
        OnChanged();
        LayersChanged?.Invoke(this, EventArgs.Empty);
    }

    public string LayerCountText => Layers.Count == 0 ? "No images" : Layers.Count == 1 ? "1 image" : $"{Layers.Count} images";

    public sealed record Choice(int Value, string Name);

    public IReadOnlyList<Choice> ViewerBackgrounds { get; } = ViewerColors.Backgrounds.Select(b => new Choice(b.value, b.name)).ToList();

    /// <summary>0..1: how far AE's greys move toward <see cref="TintColor"/>.</summary>
    public double TintStrength
    {
        get => _tintStrength;
        set { if (Set(ref _tintStrength, Math.Round(Clamp(value, 0, 1, _tintStrength), 2))) Raise(nameof(TintStrengthText)); }
    }

    public string TintStrengthText => TintStrength <= 0 ? "Off" : $"{TintStrength * 100:0}%";

    double _vibrance;

    /// <summary>0..1: how saturated and colorful the theme's colors get (see <see cref="InterfaceTint.Vibrance"/>).</summary>
    public double Vibrance
    {
        get => _vibrance;
        set { if (Set(ref _vibrance, Math.Round(Clamp(value, 0, 1, _vibrance), 2))) Raise(nameof(VibranceText)); }
    }

    public string VibranceText => Vibrance <= 0 ? "As picked" : $"{Vibrance * 100:0}%";

    double _textColor;

    /// <summary>0..1: how much AE's text, tab labels and icons take on the theme's accent hue.</summary>
    public double TextColor
    {
        get => _textColor;
        set { if (Set(ref _textColor, Math.Round(Clamp(value, 0, 1, _textColor), 2))) Raise(nameof(TextColorText)); }
    }

    public string TextColorText => TextColor <= 0 ? "White" : $"{TextColor * 100:0}%";

    bool _customTextHue;

    /// <summary>The color text takes its hue from. Shown even when automatic (the playhead color).</summary>
    public ColorSlot TextHueColor { get; } = new("text-hue", "Text hue", "#FF4FA3");

    /// <summary>False: text follows the theme's contrasting color (playhead). True: <see cref="TextHueColor"/>.</summary>
    public bool CustomTextHue
    {
        get => _customTextHue;
        set { if (Set(ref _customTextHue, value)) Raise(nameof(TextHueText)); }
    }

    public string TextHueText => CustomTextHue ? "Custom" : "Auto";

    /// <summary>Back to the automatic text hue.</summary>
    public void ResetTextHue()
    {
        _loading = true;
        try { TextHueColor.Hex = Tint.TextHueSource; }
        finally { _loading = false; }
        CustomTextHue = false;
    }

    public InterfaceTint Tint => new()
    {
        Color = UseFullPalette ? CurrentPalette().Accent : TintColor.Hex,
        Strength = TintStrength,
        Vibrance = Vibrance,
        TextColor = TextColor,
        TextHue = CustomTextHue ? TextHueColor.Hex : null,
        Palette = UseFullPalette ? CurrentPalette() : null,
        Elements = ElementSlots.Any(s => s.IsCustom) ? ElementSlots.Where(s => s.IsCustom).ToDictionary(s => s.Id, s => s.Hex) : null,
    };

    public ColorSlot ExpressionSlot(string id) => Expression.First(s => s.Id == id);

    /// <summary>Loads a theme; parts the theme doesn't define are shown from <paramref name="current"/> with their switch off.</summary>
    public void Load(Theme theme, Theme current)
    {
        _loading = true;
        try
        {
            Name = theme.Name;
            ChangeBrightness = theme.Brightness != null;
            Brightness = theme.Brightness ?? current.Brightness ?? 0;

            ChangeLabels = theme.Labels != null;
            Labels.Clear();
            var labels = theme.Labels ?? current.Labels ?? Presets.AdobeDefault.Labels!;
            for (var i = 0; i < labels.Count; i++)
            {
                var slot = new LabelSlot(i + 1, labels[i].Name, labels[i].Color);
                slot.PropertyChanged += (_, _) => OnChanged();
                Labels.Add(slot);
            }

            ChangeExpression = theme.Expression != null;
            Expression.Clear();
            foreach (var def in Core.ExpressionSlot.All)
            {
                var hex = theme.Expression?.GetValueOrDefault(def.Id)
                    ?? current.Expression?.GetValueOrDefault(def.Id)
                    ?? Presets.All[0].Expression![def.Id];
                var slot = new ColorSlot(def.Id, def.Label, hex);
                slot.PropertyChanged += (_, _) => OnChanged();
                Expression.Add(slot);
            }

            ChangeFlags = theme.ThemeColorizingFlags != null && theme.ThemeColorizingFlags != current.ThemeColorizingFlags;
            FlagsEnabled = theme.ThemeColorizingFlags ?? current.ThemeColorizingFlags ?? false;

            ChangeInterface = theme.Interface != null;
            var tint = theme.Interface ?? current.Interface;
            // A theme with the tint off (neutral grey) still offers a color to start from.
            TintColor.Hex = tint != null && tint.Color != "#808080" ? tint.Color : "#8A5CF6";
            TintStrength = tint?.Strength ?? 0;
            Vibrance = tint?.Vibrance ?? 0;
            TextColor = tint?.TextColor ?? 0;
            CustomTextHue = tint?.TextHue != null;
            TextHueColor.Hex = tint?.TextHueSource ?? "#FF4FA3";
            UseFullPalette = tint?.Palette != null;
            LoadPalette(tint?.Palette ?? new InterfacePalette { Accent = TintColor.Hex });
            LoadElements(tint?.Elements);

            ChangeViewer = theme.Viewer != null;
            var viewer = theme.Viewer ?? current.Viewer;
            GridColor.Hex = viewer?.Grid ?? "#008000";
            GuideColor.Hex = viewer?.Guide ?? "#20E0FF";
            ViewerBackground = viewer?.Background ?? -1;

            ChangeFonts = theme.Fonts != null;
            var fonts = theme.Fonts ?? current.Fonts;
            FontFamily = fonts?.Family ?? "";
            FontScale = fonts?.Scale ?? 1.0;

            // Presets don't carry images: their switch is off, so applying one keeps the images you have.
            ChangeBackgrounds = theme.Backgrounds != null;
            var images = theme.Backgrounds ?? current.Backgrounds;
            Layers.Clear();
            foreach (var layer in images?.AllLayers() ?? new List<ImageLayer>())
                AddLayer(layer.Clone());
            // A theme with no pictures adds none, so nothing above said the count changed: without this the
            // Overview kept showing the previous theme's "1 image".
            Raise(nameof(LayerCountText));

            // Only themes that carry a splash change it (applying one writes it into AE's install).
            // Only themes that carry sounds change them; otherwise the editor shows what AE has now.
            ChangeSounds = theme.Sounds != null;
            Sounds = (theme.Sounds ?? current.Sounds)?.Clone() ?? new ThemeSounds();

            ChangeSplash = theme.Splash != null;
            SplashImage = theme.Splash?.Image ?? "";
            SplashShadeLeft = theme.Splash?.ShadeLeft ?? true;
        }
        finally
        {
            _loading = false;
        }
        OnChanged();
    }

    public Theme ToTheme() => new()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "Untitled" : Name.Trim(),
        Brightness = ChangeBrightness ? Brightness : null,
        Labels = ChangeLabels ? Labels.Select(l => new LabelColor(l.Name, l.Hex)).ToList() : null,
        Expression = ChangeExpression ? Expression.ToDictionary(s => s.Id, s => s.Hex) : null,
        ThemeColorizingFlags = ChangeFlags ? FlagsEnabled : null,
        Interface = ChangeInterface ? Tint : null,
        Viewer = ChangeViewer ? new ViewerColors { Grid = GridColor.Hex, Guide = GuideColor.Hex, Background = ViewerBackground } : null,
        Fonts = ChangeFonts ? new UiFonts { Family = FontFamily, Scale = FontScale } : null,
        Backgrounds = ChangeBackgrounds ? CurrentBackgrounds() : null,
        Splash = ChangeSplash && SplashImage.Length > 0 ? new ThemeSplash { Image = SplashImage, ShadeLeft = SplashShadeLeft } : null,
        Sounds = ChangeSounds ? Sounds.Clone() : null,
    };

    /// <summary>Bottom to top, as AE draws them.</summary>
    public PanelBackgrounds CurrentBackgrounds() => new() { Layers = Layers.Reverse().Select(l => l.ToLayer()).ToList() };

    void OnChanged()
    {
        if (!_loading) Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>One background image layer in the editor.</summary>
public sealed class LayerSlot : ObservableObject
{
    public sealed record TargetChoice(string Value, string Name);

    public static readonly IReadOnlyList<TargetChoice> Targets = new[]
    {
        new TargetChoice(ImageLayer.Window, "Across all panels (one image)"),
        new TargetChoice(ImageLayer.EachPanel, "In every panel (fitted to each)"),
        new TargetChoice(ImageLayer.OnePanel, "In one panel"),
        new TargetChoice(ImageLayer.Viewer, "Composition viewer (around the comp)"),
    };

    string _path = "", _target = ImageLayer.Window, _panel = "";
    double _x = 0.5, _y = 0.5, _scale = 1, _rotation, _opacity = 0.5;
    System.Windows.Media.ImageSource? _thumbnail;

    public string Path
    {
        get => _path;
        set { if (Set(ref _path, value?.Trim() ?? "")) { _thumbnail = null; Raise(nameof(FileName)); Raise(nameof(Thumbnail)); } }
    }

    public string Target
    {
        get => _target;
        set { if (Set(ref _target, value)) { Raise(nameof(IsOnePanel)); Raise(nameof(TargetText)); } }
    }

    public string Panel { get => _panel; set { if (Set(ref _panel, value?.Trim() ?? "")) Raise(nameof(TargetText)); } }
    public double X { get => _x; set { if (Set(ref _x, Math.Round(Clamp(value, -0.5, 1.5, _x), 4))) Raise(nameof(PositionText)); } }
    public double Y { get => _y; set { if (Set(ref _y, Math.Round(Clamp(value, -0.5, 1.5, _y), 4))) Raise(nameof(PositionText)); } }
    public double Scale { get => _scale; set { if (Set(ref _scale, Math.Round(Clamp(value, 0.02, 5, _scale), 3))) Raise(nameof(ScaleText)); } }
    public double Rotation { get => _rotation; set { if (Set(ref _rotation, Math.Round(Clamp(value, -180, 180, _rotation), 1))) Raise(nameof(RotationText)); } }
    public double Opacity { get => _opacity; set { if (Set(ref _opacity, Math.Round(Clamp(value, 0, 1, _opacity), 2))) Raise(nameof(OpacityText)); } }

    double _blur, _dim;
    public double Blur { get => _blur; set { if (Set(ref _blur, Math.Round(Clamp(value, 0, 60, _blur), 0))) Raise(nameof(BlurText)); } }
    public double Dim { get => _dim; set { if (Set(ref _dim, Math.Round(Clamp(value, 0, 0.9, _dim), 2))) Raise(nameof(DimText)); } }
    public string BlurText => Blur <= 0 ? "Sharp" : $"{Blur:0} px";
    public string DimText => Dim <= 0 ? "Off" : $"{Dim * 100:0}%";

    public bool IsOnePanel => Target == ImageLayer.OnePanel;

    bool _canMoveUp, _canMoveDown;
    public bool CanMoveUp { get => _canMoveUp; set => Set(ref _canMoveUp, value); }
    public bool CanMoveDown { get => _canMoveDown; set => Set(ref _canMoveDown, value); }

    bool _hidden, _locked;
    /// <summary>Kept, but not shown in After Effects.</summary>
    public bool Hidden { get => _hidden; set { if (Set(ref _hidden, value)) Raise(nameof(Visible)); } }
    public bool Visible { get => !_hidden; set => Hidden = !value; }
    /// <summary>Can't be picked or moved on the layout canvas.</summary>
    public bool Locked { get => _locked; set => Set(ref _locked, value); }

    string? _role;
    /// <summary>Null for a free image; <see cref="PanelFills.BackgroundRole"/> for a panel's background.</summary>
    public string? Role { get => _role; set { if (Set(ref _role, value)) Raise(nameof(TargetText)); } }
    public bool IsPanelBackground => _role == PanelFills.BackgroundRole;

    /// <summary>Short form of the target, for lists.</summary>
    public string TargetText => IsPanelBackground ? "Background: " + (Target switch
    {
        ImageLayer.Viewer => "Viewer",
        ImageLayer.EachPanel => "All panels",
        _ => Panel,
    }) : Target switch
    {
        ImageLayer.Viewer => "Viewer",
        ImageLayer.EachPanel => "Every panel",
        ImageLayer.OnePanel => Panel.Length > 0 ? "Panel: " + Panel : "One panel",
        _ => "Whole window",
    };
    public string FileName => System.IO.Path.GetFileName(Path);
    public string PositionText => $"{X * 100:0}%, {Y * 100:0}%";
    public string ScaleText => $"{Scale * 100:0}%";
    public string RotationText => $"{Rotation:0}°";
    public string OpacityText => $"{Opacity * 100:0}%";

    /// <summary>Small preview of the image (loaded on first use).</summary>
    public System.Windows.Media.ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnail != null || !System.IO.File.Exists(Path)) return _thumbnail;
            try
            {
                if (Core.MediaFiles.Still(Path) is not { } still) return null;
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(still);
                image.DecodePixelWidth = 120;
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                _thumbnail = image;
            }
            catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
            return _thumbnail;
        }
    }

    public void ResetPlacement()
    {
        X = 0.5;
        Y = 0.5;
        Scale = 1;
        Rotation = 0;
    }

    public ImageLayer ToLayer() => new()
    {
        Path = Path, Target = Target, Panel = Panel.Length > 0 ? Panel : null,
        X = X, Y = Y, Scale = Scale, Rotation = Rotation, Opacity = Opacity, Blur = Blur, Dim = Dim, Hidden = Hidden, Locked = Locked, Role = Role,
    };

    public static LayerSlot From(ImageLayer l) => new()
    {
        _path = l.Path, _target = l.Target, _panel = l.Panel ?? "",
        _x = l.X, _y = l.Y, _scale = l.Scale, _rotation = l.Rotation, _opacity = l.Opacity, _blur = l.Blur, _dim = l.Dim,
        _hidden = l.Hidden, _locked = l.Locked, _role = l.Role,
    };
}

public enum ThemeKind { Current, BuiltIn, User }

public sealed class ThemeEntry : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public ThemeEntry(Theme theme, ThemeKind kind, string? path = null)
    {
        Theme = theme;
        Kind = kind;
        Path = path;
    }

    public Theme Theme { get; }
    public ThemeKind Kind { get; }
    public string? Path { get; }
    public string Name => Theme.Name;

    public string Group => Kind switch
    {
        ThemeKind.Current => "In After Effects now",
        ThemeKind.BuiltIn => "Built-in",
        _ => "My theme",
    };

    /// <summary>Small strip of colors for the list: expression background + the first labels.</summary>
    public IReadOnlyList<Brush> Swatches
    {
        get
        {
            var hexes = new List<string>();
            if (Theme.Interface is { Strength: > 0 } tint)
                hexes.AddRange(tint.Palette is { } p ? new[] { p.Panel, p.Accent } : new[] { tint.Color });
            if (Theme.Expression?.GetValueOrDefault("background") is { } bg) hexes.Add(bg);
            if (Theme.Labels != null) hexes.AddRange(Theme.Labels.Take(7 - hexes.Count).Select(l => l.Color));
            return hexes.Select(h =>
            {
                var (r, g, b) = ColorUtil.ParseHex(h);
                var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
                brush.Freeze();
                return (Brush)brush;
            }).ToList();
        }
    }

    IReadOnlyList<AssetThumb>? _assets;

    /// <summary>The images the theme adds (art, stickers, panel backgrounds, splash), for the list and the preview.</summary>
    public IReadOnlyList<AssetThumb> Assets => _assets ??= AssetThumb.For(Theme.Backgrounds?.AllLayers(), Theme.Splash?.Image);

    AssetThumb? _cover;

    /// <summary>
    /// The picture on the theme's card: its pack's cover (a poster made for the purpose), else its splash (made to
    /// be looked at), else its biggest art. Null = no images.
    /// </summary>
    public AssetThumb? Cover => _cover ??= ThemePack.FileIn(Theme.PackDir, ThemePack.CoverFile) is { } cover
        ? new AssetThumb { Path = cover, Caption = "Cover", Width = 640 }
        : (Assets.FirstOrDefault(a => a.Caption == "Splash screen") ?? Assets.FirstOrDefault()) is { } pick
            ? new AssetThumb { Path = pick.Path, Caption = pick.Caption, Width = 640 } : null;

    /// <summary>True when the card has a picture (a cover or any image): otherwise it shows the theme's colors as stripes.</summary>
    public bool HasCover => Cover != null;

    ImageSource? _preview;
    bool _previewAsked;

    /// <summary>After Effects wearing the theme: shown on the card while the pointer is on it. Drawn the first time it's wanted.</summary>
    public ImageSource? Preview
    {
        get => _preview;
        set
        {
            _preview = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Preview)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasPreview)));
        }
    }

    public bool HasPreview => _preview != null;

    /// <summary>True the first time it's called: whoever asks draws the preview and sets <see cref="Preview"/>.</summary>
    public bool WantsPreview()
    {
        if (_previewAsked) return false;
        return _previewAsked = true;
    }

    /// <summary>What the theme brings besides colors, for the card: "4 images, 7 sounds".</summary>
    public string Detail
    {
        get
        {
            var parts = new List<string>();
            var hasSplash = Assets.Any(a => a.Caption == "Splash screen");
            var nonSplash = Assets.Where(a => a.Caption != "Splash screen").ToList();
            var loops = nonSplash.Count(a => Core.MediaFiles.IsAnimated(a.Path));
            var images = nonSplash.Count - loops;
            if (images > 0) parts.Add(images == 1 ? "1 image" : $"{images} images");
            if (loops > 0) parts.Add(loops == 1 ? "1 loop" : $"{loops} loops");
            var sounds = RenderSounds.Count(Theme.Sounds);
            if (sounds > 0) parts.Add(sounds == 1 ? "1 sound" : $"{sounds} sounds");
            if (hasSplash) parts.Add("splash");
            return parts.Count == 0 ? "Colors only" : string.Join(", ", parts);
        }
    }
}

/// <summary>One image a theme adds, with what it's for and a thumbnail that loads in the background.</summary>
public sealed class AssetThumb : System.ComponentModel.INotifyPropertyChanged
{
    ImageSource? _image;
    bool _requested;
    bool _loaded;

    public required string Path { get; init; }
    public required string Caption { get; init; }
    /// <summary>How wide the picture is decoded (pixels): small for a row of thumbnails, bigger for a card's cover.</summary>
    public int Width { get; init; } = 120;
    public string Tip => $"{Caption}\n{System.IO.Path.GetFileName(Path)}";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public ImageSource? Image
    {
        get
        {
            if (!_requested)
            {
                _requested = true;
                _ = LoadAsync();
            }
            return _image;
        }
    }

    /// <summary>True until the picture has been read (or turned out unreadable): a loader shows in its place meanwhile.</summary>
    public bool Loading => !_loaded;

    async System.Threading.Tasks.Task LoadAsync()
    {
        _image = await Thumbnails.GetAsync(Path, Width);
        _loaded = true;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Image)));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Loading)));
    }

    /// <summary>
    /// A theme's images, most noticeable first: window and viewer art, then panel backgrounds and stickers, then
    /// the splash. Each file once.
    /// </summary>
    public static IReadOnlyList<AssetThumb> For(IEnumerable<ImageLayer>? layers, string? splash)
    {
        static string CaptionOf(ImageLayer l) =>
            l.Role == PanelFills.BackgroundRole || (l.Target == ImageLayer.OnePanel && l.Scale >= 0.9)
                ? l.Target == ImageLayer.Viewer ? "Viewer art" : l.Target == ImageLayer.EachPanel ? "All panels" : string.IsNullOrWhiteSpace(l.Panel) ? "Panel art" : l.Panel + " art"
            : l.Target switch
            {
                ImageLayer.Viewer => l.Scale >= 0.9 ? "Viewer art" : "Viewer sticker",
                ImageLayer.EachPanel => "Every panel",
                ImageLayer.OnePanel => "Sticker · " + l.Panel,
                _ => l.Scale >= 0.9 ? "Window art" : "Window sticker",
            };
        static int Rank(ImageLayer l) => l.Role == PanelFills.BackgroundRole ? 2 : l.Scale >= 0.9 ? (l.Target == ImageLayer.Viewer ? 1 : 0) : 3;
        var list = (layers ?? Enumerable.Empty<ImageLayer>())
            .Where(l => !l.Hidden && !string.IsNullOrWhiteSpace(l.Path) && System.IO.File.Exists(l.Path))
            .OrderBy(Rank)
            .GroupBy(l => l.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(l => new AssetThumb { Path = l.Path, Caption = CaptionOf(l) })
            .ToList();
        if (!string.IsNullOrWhiteSpace(splash) && System.IO.File.Exists(splash))
            list.Add(new AssetThumb { Path = splash, Caption = "Splash screen" });
        return list;
    }
}
