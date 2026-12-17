using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using AeThemeStudio.Controls;
using AeThemeStudio.Core;
using AeThemeStudio.ViewModels;
using Microsoft.Win32;
using IOPath = System.IO.Path;

namespace AeThemeStudio;

/// <summary>Shows a number times a factor ("100|0.#" = percent with one decimal); typing converts back.</summary>
public sealed class FactorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (factor, format) = Parse(parameter);
        return value is double d ? (d * factor).ToString(format, CultureInfo.CurrentCulture) : "";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var (factor, _) = Parse(parameter);
        var text = (value as string ?? "").Replace("%", "").Replace("°", "").Replace("px", "").Trim();
        return (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) && double.IsFinite(v)
            ? v / factor
            : Binding.DoNothing;
    }

    static (double factor, string format) Parse(object parameter)
    {
        var parts = (parameter as string ?? "1").Split('|');
        return (double.Parse(parts[0], CultureInfo.InvariantCulture), parts.Length > 1 ? parts[1] : "0.##");
    }
}

/// <summary>After Effects' label colors, by where an image lives (like AE colors layers by type).</summary>
public sealed class LabelBrushConverter : IValueConverter
{
    public static Color For(string? target) => target switch
    {
        ImageLayer.Viewer => Color.FromRgb(0xA9, 0xCB, 0xC7),     // Aqua
        ImageLayer.EachPanel => Color.FromRgb(0xB3, 0xC7, 0xB3),  // Sea Foam
        ImageLayer.OnePanel => Color.FromRgb(0xE7, 0xC1, 0x9E),   // Peach
        _ => Color.FromRgb(0xA9, 0xA9, 0xCA),                     // Lavender
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => new SolidColorBrush(For(value as string));
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Index → layer number (1-based), like the Timeline's # column.</summary>
public sealed class PlusOneConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is int i ? (i + 1).ToString(CultureInfo.CurrentCulture) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// A WYSIWYG editor for background image layers: After Effects' workspace drawn to scale (measured from the
/// running AE, or a standard layout), with every layer placed exactly as the native library will draw it.
/// Images are moved, resized and rotated on the canvas or in the inspector; each change goes to AE live.
/// It edits the main editor's layers directly, with its own undo history.
/// </summary>
public partial class LayoutEditorWindow : Window
{
    sealed class Prefs
    {
        public string? AssetFolder { get; set; }
        public bool Snap { get; set; } = true;
        public bool Names { get; set; } = true;
        public string? LayoutJson { get; set; }
        public DockState? Dock { get; set; }

        /// <summary>More tools: the After Effects-style editor (menus, tools, every panel). Off is the simple one.</summary>
        public bool Advanced { get; set; }
    }

    /// <summary>A decoded image: a preview bitmap, its real pixel size and a small alpha map for picking.</summary>
    sealed class Pic
    {
        public required BitmapSource Source { get; init; }
        public required ImageBrush Brush { get; init; }
        public double W { get; init; }
        public double H { get; init; }
        public required byte[] Alpha { get; init; }
        public int AW { get; init; }
        public int AH { get; init; }
        public bool HasAlpha { get; init; }
        public string Format { get; init; } = "";

        public byte AlphaAt(double u, double v)
        {
            var x = Math.Clamp((int)(u * AW), 0, AW - 1);
            var y = Math.Clamp((int)(v * AH), 0, AH - 1);
            return Alpha[y * AW + x];
        }
    }

    sealed class Part
    {
        public required Grid Holder { get; init; }
        public required Image Img { get; init; }
        public required Rectangle Dimmer { get; init; }
        public Box Area { get; init; }
    }

    public sealed class AssetItem : INotifyPropertyChanged
    {
        ImageSource? _thumbnail;
        bool _loading;

        public required string Path { get; init; }
        public required string Folder { get; init; }
        public long Bytes { get; init; }
        public string Name => IOPath.GetFileName(Path);
        public string Type => IOPath.GetExtension(Path).TrimStart('.').ToUpperInvariant();
        public string SizeText => Bytes >= 1 << 20 ? $"{Bytes / 1048576.0:0.0} MB" : $"{Math.Max(1, Bytes / 1024)} KB";
        public string Tip => $"{Name}\n{Folder}\nDrag onto a panel, or double-click to add to the viewer.";
        public event PropertyChangedEventHandler? PropertyChanged;

        public ImageSource? Thumbnail
        {
            get
            {
                if (_thumbnail != null || _loading) return _thumbnail;
                _loading = true;
                var path = Path;
                Task.Run(() =>
                {
                    try { return (ImageSource)LoadBitmap(path, 96); }
                    catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException or ArgumentException or InvalidOperationException or COMException or UnauthorizedAccessException) { return null; }
                }).ContinueWith(t =>
                {
                    _thumbnail = t.Result;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                }, TaskScheduler.FromCurrentSynchronizationContext());
                return null;
            }
        }
    }

    enum Gesture { None, Move, Scale, Rotate, Pan, Scrub }

    static readonly string[] ImageExtensions = new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".tif", ".tiff" }.Concat(MediaFiles.VideoExtensions).ToArray();
    static readonly Color GuideColor = Color.FromRgb(0xFF, 0x5F, 0xA2);

    readonly EditorState _editor;
    readonly string? _supportDir;
    readonly List<ImageLayer> _openedWith;
    readonly Prefs _prefs;
    AeLayout _layout = AeLayout.Standard;
    double _zoom = 0.5;
    LayerSlot? _selected;
    Box? _activeArea;
    bool _selecting;

    readonly Dictionary<string, Pic?> _pics = new(StringComparer.OrdinalIgnoreCase);
    readonly List<(LayerSlot slot, List<Part> parts)> _visuals = new();
    readonly Canvas _layerHost = new() { IsHitTestVisible = false };
    Image? _trace;

    Gesture _gesture;
    Point _start;
    double _startX, _startY, _startScale, _startRotation;
    Placement _startPlace;
    Box _gestureArea;
    bool _spaceDown;
    Point _panStart;
    double _panH, _panV;
    List<(double x1, double y1, double x2, double y2)> _guides = new();

    readonly Stack<string> _undo = new(), _redo = new();
    string _committed;
    bool _restoring;
    readonly DispatcherTimer _commitTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    bool _redrawQueued, _rebuildQueued;

    readonly ObservableCollection<AssetItem> _assets = new();
    List<AssetItem> _allAssets = new();
    Point _assetDragStart;
    AssetItem? _assetDragItem;
    Point _layerDragStart;
    LayerSlot? _layerDragItem;

    string _tool = "select"; // select, hand, zoom, rotate (AE's V, H, Z, W)

    /// <summary>A panel to pick on open (its tab name, "all" or "viewer").</summary>
    public string? StartPanel { get; init; }

    public LayoutEditorWindow(EditorState editor, string? supportDir)
    {
        WindowLook.Apply(this, "AeGap");
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        if (work.Width > 0 && Width > work.Width - 24) Width = Math.Max(MinWidth, work.Width - 24);
        if (work.Height > 0 && Height > work.Height - 24) Height = Math.Max(MinHeight, work.Height - 24);
        if (work.Width > 0 && MinWidth > work.Width) MinWidth = Math.Max(640, work.Width - 16);
        if (work.Height > 0 && MinHeight > work.Height) MinHeight = Math.Max(480, work.Height - 16);
        _editor = editor;
        _supportDir = supportDir;
        DataContext = editor;

        _openedWith = Snapshot();
        _committed = Serialize(_openedWith);
        _prefs = LoadPrefs();
        SnapToggle.IsChecked = _prefs.Snap;
        NamesToggle.IsChecked = _prefs.Names;
        if (_prefs.LayoutJson is { } json && AeLayout.FromPanelsJson(json) is { Panels.Count: > 0 } measured) _layout = measured;

        // Panels: docked like After Effects' (drag tabs to rearrange; the arrangement is remembered).
        DockArea.Register("project", () => "Project", ProjectBody);
        DockArea.Register("composition", () => _prefs.Advanced ? "Composition  Image Layout" : "Your After Effects", CompositionBody, new Size(900, 600));
        DockArea.Register("effects", () => !_prefs.Advanced
                ? (_selected != null ? "This picture  " + _selected.FileName : _panelKey != null ? "This panel  " + PanelName(_panelKey) : "Start here")
            : _selected != null ? "Effect Controls  " + _selected.FileName
            : _panelKey != null ? "Effect Controls  Panel: " + PanelName(_panelKey) : "Effect Controls", EffectControlsBody);
        DockArea.Register("panels", () => "Panels", PanelsBody, new Size(300, 420));
        DockArea.Register("audio", () => "Audio", AudioBody, new Size(300, 260));
        DockArea.Register("timeline", () => _prefs.Advanced ? "Image Layout" : "Your pictures", TimelineBody, new Size(900, 260));
        DockArea.Register("align", () => "Align", AlignBody, new Size(320, 200));
        DockArea.Register("presets", () => "Effects & Presets", PresetsBody, new Size(300, 300));
        DockArea.Register("info", () => "Info", InfoBody, new Size(280, 160));
        ApplyMode();
        // Only the More tools arrangement is remembered: the simple one always opens the same.
        DockArea.LayoutChanged += (_, _) => { if (_prefs.Advanced && !_applyingMode) { _prefs.Dock = DockArea.Save(); SavePrefs(); } };

        TargetBox.ItemsSource = LayerSlot.Targets;
        PanelList.ItemsSource = _panelEntries;
        AssetList.ItemsSource = _assets;
        Stage.Focusable = true;
        Stage.FocusVisualStyle = null;

        editor.Layers.CollectionChanged += Layers_CollectionChanged;
        foreach (var slot in editor.Layers) slot.PropertyChanged += Slot_PropertyChanged;
        editor.LayersChanged += Editor_LayersChanged;
        _commitTimer.Tick += (_, _) => { _commitTimer.Stop(); Commit(); };

        PreviewKeyDown += Window_PreviewKeyDown;
        PreviewKeyUp += Window_PreviewKeyUp;
        Loaded += async (_, _) =>
        {
            BuildBoard();
            UpdateLayoutText();
            UpdateCounts();
            _ = Dispatcher.BeginInvoke(ZoomFit, DispatcherPriority.Loaded);
            LoadAssets();
            BuildSoundRows();
            if (StartPanel is { Length: > 0 } start)
            {
                var key = start.Equals("all", StringComparison.OrdinalIgnoreCase) ? AllKey
                    : start.StartsWith("viewer", StringComparison.OrdinalIgnoreCase) || start.StartsWith("comp", StringComparison.OrdinalIgnoreCase) ? ViewerKey
                    : _layout.PanelsNamed(start).FirstOrDefault()?.Name ?? start;
                RefreshPanelList();
                SelectPanel(key);
                DockArea.Activate("panels");
            }
            else if (_editor.Layers.Count > 0) Select(_editor.Layers[0]);
            // The preview is your After Effects as it is right now, every time the editor opens.
            if (AeInstallation.IsAeRunning()) await ReadLayoutAsync(quiet: true);
        };
        // Live feedback: the main window sends the layers to AE and reports back here.
        Action<string, bool> liveSent = (message, ok) => Status((ok ? "● " : "") + message, error: !ok);
        Loaded += (_, _) => { if (Owner is MainWindow main) main.LiveLayersSent += liveSent; };
        Closed += (_, _) => { if (Owner is MainWindow main) main.LiveLayersSent -= liveSent; };
        Closed += (_, _) =>
        {
            _commitTimer.Stop();
            _soundPlayer?.Stop();
            _soundPlayer?.Dispose();
            _soundPlayer = null;
            editor.Layers.CollectionChanged -= Layers_CollectionChanged;
            foreach (var slot in editor.Layers) slot.PropertyChanged -= Slot_PropertyChanged;
            editor.LayersChanged -= Editor_LayersChanged;
            if (_prefs.Advanced) _prefs.Dock = DockArea.Save();
            SavePrefs();
        };
    }

    bool _applyingMode;

    /// <summary>
    /// Simple (the default): the preview, the picture's settings and the list of pictures, with one button to add a
    /// picture. More tools: the After Effects-style editor with its menus, tools and every panel.
    /// </summary>
    void ApplyMode()
    {
        var advanced = _prefs.Advanced;
        _applyingMode = true;
        try
        {
            AdvancedToggle.IsChecked = advanced;
            var more = advanced ? Visibility.Visible : Visibility.Collapsed;
            var simple = advanced ? Visibility.Collapsed : Visibility.Visible;
            MenuBar.Visibility = more;
            AdvancedTools.Visibility = more;
            AdvancedLinks.Visibility = more;
            EmptyAdvanced.Visibility = more;
            SimpleTools.Visibility = simple;
            RefreshWorkspaceButton.Visibility = simple;
            EmptySimple.Visibility = simple;
            if (!advanced) ToolSelect.IsChecked = true;
            if (advanced && _prefs.Dock?.Root != null) DockArea.Load(_prefs.Dock);
            else DockArea.SetLayout(Workspace(advanced ? "standard" : "simple"));
            DockArea.RefreshTitles();
        }
        finally { _applyingMode = false; }
    }

    void AdvancedToggle_Click(object sender, RoutedEventArgs e)
    {
        _prefs.Advanced = AdvancedToggle.IsChecked == true;
        ApplyMode();
        SavePrefs();
        UpdateLayoutText();
        Status(_prefs.Advanced
            ? "More tools: menus, tools and every panel, like After Effects. Drag a panel's tab to rearrange it."
            : "Simple view. Tick More tools for the sticker library, alignment, panel colors and sounds.");
    }

    // ================================================================ prefs

    static string PrefsPath => IOPath.Combine(AppPaths.DataDir, "layout-editor.json");

    static Prefs LoadPrefs()
    {
        try { return File.Exists(PrefsPath) ? JsonSerializer.Deserialize<Prefs>(File.ReadAllText(PrefsPath)) ?? new Prefs() : new Prefs(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new Prefs(); }
    }

    void SavePrefs()
    {
        _prefs.Snap = SnapToggle.IsChecked == true;
        _prefs.Names = NamesToggle.IsChecked == true;
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(PrefsPath, JsonSerializer.Serialize(_prefs));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ================================================================ images

    static BitmapImage LoadBitmap(string path, int width)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.UriSource = new Uri(path);
        if (width > 0) b.DecodePixelWidth = width;
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        b.EndInit();
        b.Freeze();
        return b;
    }

    Pic? GetPic(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (_pics.TryGetValue(path, out var cached)) return cached;
        Pic? pic = null;
        try
        {
            if (File.Exists(path) && MediaFiles.Still(path) is { } still) // a video shows its poster frame
            {
                var frame = BitmapDecoder.Create(new Uri(still), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
                int w = frame.PixelWidth, h = frame.PixelHeight;
                var preview = LoadBitmap(still, Math.Min(w, 1800));
                var small = new FormatConvertedBitmap(LoadBitmap(still, Math.Min(w, 160)), PixelFormats.Bgra32, null, 0);
                int aw = small.PixelWidth, ah = small.PixelHeight;
                var pixels = new byte[aw * ah * 4];
                small.CopyPixels(pixels, aw * 4, 0);
                var alpha = new byte[aw * ah];
                var hasAlpha = false;
                for (var i = 0; i < alpha.Length; i++)
                {
                    alpha[i] = pixels[i * 4 + 3];
                    if (alpha[i] < 250) hasAlpha = true;
                }
                var brush = new ImageBrush(preview);
                brush.Freeze();
                pic = new Pic
                {
                    Source = preview, Brush = brush, W = w, H = h, Alpha = alpha, AW = aw, AH = ah, HasAlpha = hasAlpha,
                    Format = IOPath.GetExtension(path).TrimStart('.').ToUpperInvariant(),
                };
            }
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException or InvalidOperationException or FileFormatException or COMException) { }
        _pics[path] = pic;
        return pic;
    }

    static bool IsImageFile(string path) => ImageExtensions.Contains(IOPath.GetExtension(path).ToLowerInvariant());

    // ================================================================ board

    (Color frame, Color panel, Color accent) Colors()
    {
        static Color Parse(string hex, Color fallback)
        {
            try { return (Color)ColorConverter.ConvertFromString(hex); }
            catch (FormatException) { return fallback; }
        }
        var frame = Color.FromRgb(0x1D, 0x1D, 0x1D);
        var panel = Color.FromRgb(0x32, 0x32, 0x32);
        var accent = Color.FromRgb(0x99, 0x99, 0xFF);
        if (_editor.ChangeInterface && _editor.UseFullPalette && _editor.PaletteSlots.Count >= 6)
        {
            frame = Parse(_editor.PaletteSlots[0].Hex, frame);
            panel = Parse(_editor.PaletteSlots[1].Hex, panel);
            accent = Parse(_editor.PaletteSlots[5].Hex, accent);
        }
        return (frame, panel, accent);
    }

    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    static Rectangle RectAt(Box b, Brush fill, Brush? stroke = null, double thickness = 0)
    {
        var r = new Rectangle { Width = Math.Max(0, b.W), Height = Math.Max(0, b.H), Fill = fill, Stroke = stroke, StrokeThickness = thickness, IsHitTestVisible = false };
        Canvas.SetLeft(r, b.X);
        Canvas.SetTop(r, b.Y);
        return r;
    }

    /// <summary>Draws the workspace (window, panels, viewer, comp) and all layers.</summary>
    void BuildBoard()
    {
        Board.Children.Clear();
        var w = _layout.Window;
        Board.Width = Overlay.Width = _layerHost.Width = w.W;
        Board.Height = Overlay.Height = _layerHost.Height = w.H;
        var (frame, panel, _) = Colors();

        Board.Children.Add(RectAt(w, new SolidColorBrush(frame)));
        foreach (var p in _layout.Panels)
        {
            // The tab row above the content area, then the content.
            Board.Children.Add(RectAt(new Box(p.Bounds.X - 3, p.Bounds.Y - 26, p.Bounds.W + 6, p.Bounds.H + 29), new SolidColorBrush(Mix(frame, panel, 0.35))));
            Board.Children.Add(RectAt(p.Bounds, new SolidColorBrush(panel)));
        }
        Board.Children.Add(RectAt(_layout.Viewer, new SolidColorBrush(Mix(panel, Colors_Black, 0.25))));
        if (_trace != null)
        {
            _trace.Width = w.W;
            _trace.Height = w.H;
            Board.Children.Add(_trace);
        }

        Board.Children.Add(_layerHost);
        RebuildLayers();

        // The comp sits over the viewer's layers (footage is never covered by them).
        var v = _layout.Viewer;
        var compH = v.H * 0.6;
        var compW = Math.Min(v.W * 0.62, compH * 16 / 9);
        compH = compW * 9 / 16;
        var comp = new Box(v.CenterX - compW / 2, v.CenterY - compH / 2, compW, compH);
        Board.Children.Add(RectAt(comp, new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0E)), new SolidColorBrush(Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF)), 1.5));
        var compLabel = new TextBlock
        {
            Text = "Your comp\n(footage is never covered)", FontSize = Math.Max(14, compH * 0.06), TextAlignment = TextAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)), IsHitTestVisible = false, Width = compW,
        };
        Canvas.SetLeft(compLabel, comp.X);
        Canvas.SetTop(compLabel, comp.CenterY - compLabel.FontSize * 1.3);
        Board.Children.Add(compLabel);

        DrawOverlay();
    }

    static readonly Color Colors_Black = Color.FromRgb(0, 0, 0);

    Geometry ClipFor(IReadOnlyList<Box> boxes)
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var b in boxes) group.Children.Add(new RectangleGeometry(new Rect(b.X, b.Y, b.W, b.H)));
        group.Freeze();
        return group;
    }

    void RebuildLayers()
    {
        _layerHost.Children.Clear();
        _visuals.Clear();
        foreach (var slot in _editor.Layers.Reverse()) // bottom first, like AE
        {
            var parts = new List<Part>();
            if (!slot.Hidden && GetPic(slot.Path) is { } pic)
            {
                var windowWide = slot.Target is ImageLayer.Window or "" or null;
                var shared = windowWide ? ClipFor(_layout.VisibleFor(slot.Target ?? "", slot.Panel)) : null;
                foreach (var area in _layout.AreasFor(slot.Target ?? "", slot.Panel))
                {
                    var host = new Canvas { Width = _layout.Window.W, Height = _layout.Window.H, Clip = shared ?? ClipFor(new[] { area }), IsHitTestVisible = false };
                    var holder = new Grid { RenderTransformOrigin = new Point(0.5, 0.5) };
                    var img = new Image { Source = pic.Source, Stretch = Stretch.Fill };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    var dimmer = new Rectangle { Fill = Brushes.Black, OpacityMask = pic.Brush };
                    holder.Children.Add(img);
                    holder.Children.Add(dimmer);
                    host.Children.Add(holder);
                    _layerHost.Children.Add(host);
                    parts.Add(new Part { Holder = holder, Img = img, Dimmer = dimmer, Area = area });
                }
            }
            _visuals.Add((slot, parts));
            PositionLayer(slot, parts);
        }
    }

    void PositionLayer(LayerSlot slot, List<Part> parts)
    {
        if (GetPic(slot.Path) is not { } pic) return;
        foreach (var part in parts)
        {
            var p = AeLayout.Place(part.Area, pic.W, pic.H, slot.X, slot.Y, slot.Scale, slot.Rotation);
            part.Holder.Width = p.Width;
            part.Holder.Height = p.Height;
            Canvas.SetLeft(part.Holder, p.CenterX - p.Width / 2);
            Canvas.SetTop(part.Holder, p.CenterY - p.Height / 2);
            part.Holder.RenderTransform = new RotateTransform(p.Rotation);
            part.Holder.Opacity = slot.Opacity;
            // The native blur is in pixels of a 1920-wide image, so it scales with the image's shown width.
            part.Img.Effect = slot.Blur > 0.05
                ? new BlurEffect { Radius = slot.Blur * p.Width / 1920, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance }
                : null;
            part.Dimmer.Opacity = slot.Dim;
            part.Dimmer.Visibility = slot.Dim > 0.005 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    void QueueRedraw(bool rebuild)
    {
        _rebuildQueued |= rebuild;
        if (_redrawQueued) return;
        _redrawQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _redrawQueued = false;
            if (_rebuildQueued) RebuildLayers();
            else foreach (var (slot, parts) in _visuals) PositionLayer(slot, parts);
            _rebuildQueued = false;
            DrawOverlay();
            UpdateInspectorInfo();
            UpdateCounts();
            RefreshPanelList();
            if (_panelKey != null && _selected == null) UpdatePanelInspector();
        }, DispatcherPriority.Render);
    }

    // ================================================================ overlay (selection, handles, guides)

    double Px => 1 / _zoom; // one screen pixel in board units

    static Point[] Corners(Placement p)
    {
        var a = p.Rotation * Math.PI / 180;
        var (c, s) = (Math.Cos(a), Math.Sin(a));
        Point At(double x, double y) => new(p.CenterX + x * c - y * s, p.CenterY + x * s + y * c);
        var (w, h) = (p.Width / 2, p.Height / 2);
        return new[] { At(-w, -h), At(w, -h), At(w, h), At(-w, h) };
    }

    Point RotationHandle(Placement p)
    {
        var a = p.Rotation * Math.PI / 180;
        var d = p.Height / 2 + 30 * Px;
        return new Point(p.CenterX + d * Math.Sin(a), p.CenterY - d * Math.Cos(a));
    }

    Box? ActiveArea(LayerSlot slot)
    {
        var areas = _layout.AreasFor(slot.Target ?? "", slot.Panel);
        if (areas.Count == 0) return null;
        if (_activeArea is { } active && areas.Contains(active)) return active;
        return areas[0];
    }

    void DrawOverlay()
    {
        Overlay.Children.Clear();
        var accent = new SolidColorBrush(_selected != null ? LabelBrushConverter.For(_selected.Target) : Colors().accent);
        var t = Px;

        // Panel names on their tab rows, the same size on screen at any zoom.
        if (NamesToggle.IsChecked == true)
            foreach (var panel in _layout.Panels)
            {
                var label = new TextBlock
                {
                    Text = panel.Name, FontSize = 11.5 * t, Foreground = new SolidColorBrush(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF)), IsHitTestVisible = false,
                    MaxWidth = Math.Max(20, panel.Bounds.W - 12), TextTrimming = TextTrimming.CharacterEllipsis,
                    Background = new SolidColorBrush(Color.FromArgb(0x90, 0, 0, 0)), Padding = new Thickness(4 * t, 1 * t, 4 * t, 1 * t),
                };
                Canvas.SetLeft(label, panel.Bounds.X + 4);
                Canvas.SetTop(label, panel.Bounds.Y - Math.Min(24, 18 * t) - 2);
                Overlay.Children.Add(label);
            }

        foreach (var (x1, y1, x2, y2) in _guides)
            Overlay.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = new SolidColorBrush(GuideColor), StrokeThickness = t });

        if (_panelKey != null && _selected == null)
        {
            var peach = new SolidColorBrush(LabelBrushConverter.For(ImageLayer.OnePanel));
            foreach (var pa in PanelAreas(_panelKey))
            {
                var outline = RectAt(pa, Brushes.Transparent, peach, 3 * t);
                outline.StrokeDashArray = new DoubleCollection { 5, 3 };
                Overlay.Children.Add(outline);
            }
        }

        if (_selected is not { } slot || GetPic(slot.Path) is not { } pic) return;
        var areas = _layout.AreasFor(slot.Target ?? "", slot.Panel);
        foreach (var a in areas)
            Overlay.Children.Add(RectAt(a, Brushes.Transparent, new SolidColorBrush(Color.FromArgb(0x80, accent.Color.R, accent.Color.G, accent.Color.B)), 1.5 * t));
        if (ActiveArea(slot) is not { } area) return;
        var dashed = RectAt(area, Brushes.Transparent, accent, 2 * t);
        dashed.StrokeDashArray = new DoubleCollection { 4, 3 };
        Overlay.Children.Add(dashed);

        var p = AeLayout.Place(area, pic.W, pic.H, slot.X, slot.Y, slot.Scale, slot.Rotation);
        var corners = Corners(p);
        Overlay.Children.Add(new Polygon { Points = new PointCollection(corners), Stroke = accent, StrokeThickness = 1.5 * t, IsHitTestVisible = false });
        if (slot.Locked) return;

        // Rotation handle on a stem above the top edge.
        var top = new Point((corners[0].X + corners[1].X) / 2, (corners[0].Y + corners[1].Y) / 2);
        var rh = RotationHandle(p);
        Overlay.Children.Add(new Line { X1 = top.X, Y1 = top.Y, X2 = rh.X, Y2 = rh.Y, Stroke = accent, StrokeThickness = 1.5 * t });
        var knob = new Ellipse { Width = 12 * t, Height = 12 * t, Fill = Brushes.White, Stroke = accent, StrokeThickness = 2 * t };
        Canvas.SetLeft(knob, rh.X - 6 * t);
        Canvas.SetTop(knob, rh.Y - 6 * t);
        Overlay.Children.Add(knob);
        foreach (var c in corners)
        {
            var h = new Rectangle { Width = 10 * t, Height = 10 * t, Fill = Brushes.White, Stroke = accent, StrokeThickness = 2 * t };
            Canvas.SetLeft(h, c.X - 5 * t);
            Canvas.SetTop(h, c.Y - 5 * t);
            Overlay.Children.Add(h);
        }
        // Center mark.
        Overlay.Children.Add(new Line { X1 = p.CenterX - 6 * t, Y1 = p.CenterY, X2 = p.CenterX + 6 * t, Y2 = p.CenterY, Stroke = accent, StrokeThickness = 1.5 * t });
        Overlay.Children.Add(new Line { X1 = p.CenterX, Y1 = p.CenterY - 6 * t, X2 = p.CenterX, Y2 = p.CenterY + 6 * t, Stroke = accent, StrokeThickness = 1.5 * t });
    }

    // ================================================================ selection + inspector

    void Select(LayerSlot? slot, Box? area = null)
    {
        _selected = slot;
        _activeArea = area;
        if (slot != null) _panelKey = null;
        if (!_selecting)
        {
            _selecting = true;
            LayerList.SelectedItem = slot;
            if (slot != null) LayerList.ScrollIntoView(slot);
            _selecting = false;
        }
        Inspector.DataContext = slot;
        ShowInspectorState();
        PanelBox.ItemsSource = _layout.DrawablePanels.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        UpdateInspectorInfo();
        DrawOverlay();
        DockArea.RefreshTitles();
    }

    void LayerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_selecting) return;
        _selecting = true;
        Select(LayerList.SelectedItem as LayerSlot);
        _selecting = false;
    }

    void UpdateInspectorInfo()
    {
        if (_selected is not { } slot) { InfoSelected.Text = "No layer selected."; return; }
        var pic = GetPic(slot.Path);
        ImageInfo.Text = pic == null
            ? (File.Exists(slot.Path) ? "This file can't be read as an image." : "File not found: " + slot.Path)
            : $"{pic.Format} · {pic.W:0} × {pic.H:0} px{(pic.HasAlpha ? " · transparent" : "")}";

        var areas = _layout.AreasFor(slot.Target ?? "", slot.Panel);
        TargetHint.Text = (slot.Target ?? "") switch
        {
            ImageLayer.Viewer => "Around the comp in the Composition viewer. The comp itself is never covered.",
            ImageLayer.EachPanel => $"Fitted into each panel separately ({areas.Count} panels in this layout).",
            ImageLayer.OnePanel when string.IsNullOrWhiteSpace(slot.Panel) => "Type or pick the panel's tab name.",
            ImageLayer.OnePanel when areas.Count == 0 => $"No panel in this layout has a tab containing \"{slot.Panel}\". It will still show in AE if such a panel is open. Read the layout from AE to check.",
            ImageLayer.OnePanel => areas.Count == 1 ? $"In the {slot.Panel} panel." : $"In the {areas.Count} panels whose tab contains \"{slot.Panel}\".",
            _ => "One picture across the whole window: each panel and the viewer show their own part of it.",
        };
        if (ActiveArea(slot) is { } posArea)
        {
            PosXHot.Factor = posArea.W;
            PosYHot.Factor = posArea.H;
        }
        if (pic != null && ActiveArea(slot) is { } area)
        {
            var p = AeLayout.Place(area, pic.W, pic.H, slot.X, slot.Y, slot.Scale, slot.Rotation);
            var zoom = p.Width / pic.W;
            PlacedInfo.Text = $"Shows at {p.Width:0} × {p.Height:0} px ({zoom * 100:0}% of its pixels{(zoom > 1.6 ? ", may look soft" : "")}).";
            var b = p.Bounds;
            InfoSelected.Text = $"{slot.FileName}\nW: {p.Width:0}   H: {p.Height:0}\nLeft: {b.X:0}   Top: {b.Y:0}\nRotation: {slot.Rotation:0.#}°   Opacity: {slot.Opacity * 100:0}%\n{slot.TargetText}";
        }
        else { PlacedInfo.Text = ""; InfoSelected.Text = ""; }
    }

    void UpdateCounts() =>
        LayerCount.Text = $"{_editor.Layers.Count} / {InterfaceTintService.MaxLayers}";

    void UpdateLayoutText() =>
        LayoutText.Text = _layout.Measured
            ? (_prefs.Advanced ? $"Your layout · {_layout.Window.W:0}×{_layout.Window.H:0} · {_layout.Panels.Count} panels" : "Your After Effects workspace")
            : _prefs.Advanced ? "Standard layout. Read yours from AE to match it exactly."
            : "A standard workspace, not yours yet: open After Effects with a theme applied, then press Match my After Effects.";

    void Status(string text, bool error = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(error ? "Danger" : "Muted");
    }

    // ================================================================ change tracking + undo

    void Layers_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null) foreach (LayerSlot s in e.NewItems) { s.PropertyChanged -= Slot_PropertyChanged; s.PropertyChanged += Slot_PropertyChanged; }
        if (e.Action == NotifyCollectionChangedAction.Reset)
            foreach (var s in _editor.Layers) { s.PropertyChanged -= Slot_PropertyChanged; s.PropertyChanged += Slot_PropertyChanged; }
        if (_selected != null && !_editor.Layers.Contains(_selected)) Select(null);
        QueueRedraw(rebuild: true);
    }

    void Slot_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var structural = e.PropertyName is nameof(LayerSlot.Path) or nameof(LayerSlot.Target) or nameof(LayerSlot.Panel) or nameof(LayerSlot.Hidden);
        if (e.PropertyName is nameof(LayerSlot.Thumbnail) or nameof(LayerSlot.FileName) or nameof(LayerSlot.TargetText) or nameof(LayerSlot.Visible)) return;
        QueueRedraw(structural);
    }

    void Editor_LayersChanged(object? sender, EventArgs e)
    {
        if (_restoring) return;
        if (!_editor.ChangeBackgrounds) _editor.ChangeBackgrounds = true;
        _commitTimer.Stop();
        _commitTimer.Start();
    }

    List<ImageLayer> Snapshot() => _editor.Layers.Select(l => l.ToLayer()).ToList();
    static string Serialize(List<ImageLayer> layers) => JsonSerializer.Serialize(layers);

    void Commit()
    {
        var now = Serialize(Snapshot());
        if (now == _committed) return;
        _undo.Push(_committed);
        _redo.Clear();
        _committed = now;
    }

    void Restore(string json)
    {
        var index = _selected != null ? _editor.Layers.IndexOf(_selected) : -1;
        _restoring = true;
        try { _editor.ReplaceLayers(JsonSerializer.Deserialize<List<ImageLayer>>(json) ?? new List<ImageLayer>()); }
        finally { _restoring = false; }
        _committed = json;
        Select(index >= 0 && _editor.Layers.Count > 0 ? _editor.Layers[Math.Min(index, _editor.Layers.Count - 1)] : null);
        QueueRedraw(rebuild: true);
    }

    void Undo()
    {
        _commitTimer.Stop();
        Commit();
        if (_undo.Count == 0) { Status("Nothing to undo."); return; }
        _redo.Push(_committed);
        Restore(_undo.Pop());
        Status("Undone.");
    }

    void Redo()
    {
        _commitTimer.Stop();
        Commit();
        if (_redo.Count == 0) { Status("Nothing to redo."); return; }
        var target = _redo.Pop();
        _undo.Push(_committed);
        Restore(target);
        Status("Redone.");
    }

    void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    void Revert_Click(object sender, RoutedEventArgs e)
    {
        _commitTimer.Stop();
        Commit();
        var before = _committed;
        Restore(Serialize(_openedWith));
        if (before != _committed) { _undo.Push(before); _redo.Clear(); }
        Status("Back to the layers you opened the editor with. Ctrl+Z brings your changes back.");
    }

    void Done_Click(object sender, RoutedEventArgs e) => Close();

    // ================================================================ zoom + view

    void SetZoom(double zoom, Point? anchorInViewport = null)
    {
        zoom = Math.Clamp(zoom, 0.08, 4);
        var anchor = anchorInViewport ?? new Point(Scroller.ViewportWidth / 2, Scroller.ViewportHeight / 2);
        // The board point under the anchor stays put.
        var bx = (Scroller.HorizontalOffset + anchor.X - Stage.Margin.Left) / _zoom;
        var by = (Scroller.VerticalOffset + anchor.Y - Stage.Margin.Top) / _zoom;
        _zoom = zoom;
        Zoom.ScaleX = Zoom.ScaleY = zoom;
        ZoomText.Text = $"{zoom * 100:0}%";
        Scroller.UpdateLayout();
        Scroller.ScrollToHorizontalOffset(bx * zoom + Stage.Margin.Left - anchor.X);
        Scroller.ScrollToVerticalOffset(by * zoom + Stage.Margin.Top - anchor.Y);
        DrawOverlay();
    }

    void ZoomFit()
    {
        var w = Math.Max(100, Scroller.ActualWidth - Stage.Margin.Left - Stage.Margin.Right - 20);
        var h = Math.Max(100, Scroller.ActualHeight - Stage.Margin.Top - Stage.Margin.Bottom - 20);
        SetZoom(Math.Min(w / _layout.Window.W, h / _layout.Window.H));
        Scroller.ScrollToHorizontalOffset(0);
        Scroller.ScrollToVerticalOffset(0);
    }

    void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom * 1.25);
    void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom / 1.25);
    void ZoomFit_Click(object sender, RoutedEventArgs e) => ZoomFit();
    void Zoom100_Click(object sender, RoutedEventArgs e) => SetZoom(1);
    void Scroller_SizeChanged(object sender, SizeChangedEventArgs e) { if (e.PreviousSize.Width < 10) ZoomFit(); }

    void Scroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        e.Handled = true;
        SetZoom(_zoom * (e.Delta > 0 ? 1.15 : 1 / 1.15), e.GetPosition(Scroller));
    }

    void ViewOption_Click(object sender, RoutedEventArgs e)
    {
        SavePrefs();
        BuildBoard();
    }

    // ================================================================ read layout / trace screenshot

    async void ReadLayout_Click(object sender, RoutedEventArgs e) => await ReadLayoutAsync(quiet: false);

    async Task ReadLayoutAsync(bool quiet)
    {
        if (_supportDir == null || !AeInstallation.IsAeRunning())
        {
            if (!quiet) Status("Open After Effects first, then read its layout.", error: true);
            return;
        }
        Status("Reading your panel layout from After Effects…");
        string? json;
        try { json = await InterfaceTintService.ReadPanelLayoutAsync(_supportDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Status(quiet ? "" : "Couldn't read After Effects' layout: " + ex.Message, error: !quiet);
            return;
        }
        if (json != null && AeLayout.FromPanelsJson(json) is { Panels.Count: > 0 } layout)
        {
            _layout = layout;
            _prefs.LayoutJson = json;
            SavePrefs();
            if (TraceToggle.IsChecked == true) _trace = CaptureAe();
            BuildBoard();
            ZoomFit();
            UpdateLayoutText();
            UpdateInspectorInfo();
            Status($"Layout read from After Effects: {layout.Panels.Count} panels. The canvas now matches your workspace.");
        }
        else if (!quiet)
            Status("After Effects didn't answer. The theme's interface library must be loaded (apply a theme with interface colors), and AE must not be showing a dialog.", error: true);
        else Status(_layout.Measured ? "" : "Showing a standard workspace: After Effects didn't say where your panels are yet."); // never left on "Reading…"
    }

    void Trace_Click(object sender, RoutedEventArgs e)
    {
        if (TraceToggle.IsChecked == true)
        {
            _trace = CaptureAe();
            if (_trace == null)
            {
                TraceToggle.IsChecked = false;
                Status("Couldn't capture After Effects. Is it open (and not minimized)?", error: true);
                return;
            }
            TraceOpacity.Visibility = Visibility.Visible;
            if (!_layout.Measured) Status("Tip: read the layout from AE too, so the panels line up with the screenshot.");
        }
        else
        {
            _trace = null;
            TraceOpacity.Visibility = Visibility.Collapsed;
        }
        BuildBoard();
    }

    void TraceOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_trace != null) _trace.Opacity = e.NewValue;
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);

    /// <summary>A screenshot of the After Effects window only (PrintWindow), cropped to the layout's area.</summary>
    Image? CaptureAe()
    {
        var procs = Process.GetProcessesByName("AfterFX");
        var hwnd = IntPtr.Zero;
        try
        {
            foreach (var p in procs)
                if (hwnd == IntPtr.Zero && p.MainWindowHandle != IntPtr.Zero) hwnd = p.MainWindowHandle;
        }
        finally { foreach (var p in procs) p.Dispose(); }
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return null;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w < 200 || h < 200) return null;
        var screen = GetDC(IntPtr.Zero);
        var dc = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(dc, bitmap);
        try
        {
            if (!PrintWindow(hwnd, dc, 2)) return null;
            SelectObject(dc, old);
            BitmapSource shot = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var crop = new Int32Rect((int)_layout.OriginX, (int)_layout.OriginY,
                Math.Min((int)_layout.Window.W, w - (int)_layout.OriginX), Math.Min((int)_layout.Window.H, h - (int)_layout.OriginY));
            if (crop.Width > 0 && crop.Height > 0) shot = new CroppedBitmap(shot, crop);
            shot.Freeze();
            return new Image { Source = shot, Stretch = Stretch.Fill, Opacity = TraceOpacity.Value, IsHitTestVisible = false };
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(dc);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // ================================================================ canvas mouse

    (LayerSlot slot, Box area)? HitLayer(Point p, LayerSlot? below = null)
    {
        var skipping = below != null;
        foreach (var slot in _editor.Layers) // top first
        {
            if (skipping) { if (slot == below) skipping = false; continue; }
            if (slot.Hidden || slot.Locked || GetPic(slot.Path) is not { } pic) continue;
            if (!_layout.VisibleFor(slot.Target ?? "", slot.Panel).Any(v => v.Contains(p.X, p.Y))) continue;
            foreach (var area in _layout.AreasFor(slot.Target ?? "", slot.Panel))
            {
                if (slot.Target != ImageLayer.Window && !area.Contains(p.X, p.Y)) continue;
                var placed = AeLayout.Place(area, pic.W, pic.H, slot.X, slot.Y, slot.Scale, slot.Rotation);
                var (u, v) = placed.ToImage(p.X, p.Y);
                if (u < 0 || u > 1 || v < 0 || v > 1) continue;
                if (pic.HasAlpha && pic.AlphaAt(u, v) < 24) continue; // clicks on transparent pixels go through
                return (slot, area);
            }
        }
        return null;
    }

    static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    void Stage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(Stage);
        var p = e.GetPosition(Board);
        if (_spaceDown || _tool == "hand") { StartPan(e); return; }
        if (_tool == "zoom")
        {
            var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            SetZoom(alt ? _zoom / 1.5 : _zoom * 1.5, e.GetPosition(Scroller));
            e.Handled = true;
            return;
        }

        _gesture = Gesture.None;
        if (_tool == "rotate")
        {
            // The Rotation tool turns the layer under the pointer (or the selected one) about its center.
            var under = HitLayer(p);
            if (under is { } u) Select(u.slot, u.area);
            if (_selected is { Locked: false } r && GetPic(r.Path) is { } rp && ActiveArea(r) is { } ra)
            {
                _gesture = Gesture.Rotate;
                BeginGesture(r, ra, AeLayout.Place(ra, rp.W, rp.H, r.X, r.Y, r.Scale, r.Rotation), p);
                Stage.CaptureMouse();
            }
            e.Handled = true;
            return;
        }
        if (_selected is { Locked: false } sel && GetPic(sel.Path) is { } pic && ActiveArea(sel) is { } area)
        {
            var placed = AeLayout.Place(area, pic.W, pic.H, sel.X, sel.Y, sel.Scale, sel.Rotation);
            if (Distance(p, RotationHandle(placed)) <= 10 * Px) _gesture = Gesture.Rotate;
            else if (Corners(placed).Any(c => Distance(p, c) <= 9 * Px)) _gesture = Gesture.Scale;
            if (_gesture != Gesture.None) BeginGesture(sel, area, placed, p);
        }

        if (_gesture == Gesture.None && PanelTabAt(p) is { } tabKey)
        {
            SelectPanel(tabKey);
            e.Handled = true;
            return;
        }

        if (_gesture == Gesture.None)
        {
            var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            var hit = alt && _selected != null ? HitLayer(p, below: _selected) ?? HitLayer(p) : HitLayer(p);
            if (hit is { } h)
            {
                Select(h.slot, h.area);
                if (GetPic(h.slot.Path) is { } hp)
                {
                    _gesture = Gesture.Move;
                    BeginGesture(h.slot, h.area, AeLayout.Place(h.area, hp.W, hp.H, h.slot.X, h.slot.Y, h.slot.Scale, h.slot.Rotation), p);
                }
            }
            else
            {
                // An empty spot of a panel selects the panel, to style it.
                var (target, panelName, _) = _layout.HitArea(p.X, p.Y);
                if (target == ImageLayer.Viewer) SelectPanel(ViewerKey);
                else if (target == ImageLayer.OnePanel && panelName != null) SelectPanel(panelName);
                else Select(null);
            }
        }
        if (_gesture != Gesture.None) Stage.CaptureMouse();
        e.Handled = true;
    }

    void BeginGesture(LayerSlot slot, Box area, Placement placed, Point p)
    {
        _start = p;
        _startX = slot.X;
        _startY = slot.Y;
        _startScale = slot.Scale;
        _startRotation = slot.Rotation;
        _startPlace = placed;
        _gestureArea = area;
        _activeArea = area;
    }

    void Stage_AnyMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle) StartPan(e);
    }

    void StartPan(MouseButtonEventArgs e)
    {
        _gesture = Gesture.Pan;
        _panStart = e.GetPosition(Scroller);
        _panH = Scroller.HorizontalOffset;
        _panV = Scroller.VerticalOffset;
        Stage.CaptureMouse();
        Stage.Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Board);
        var (target, panel, _) = _layout.HitArea(p.X, p.Y);
        var areaName = target == ImageLayer.Viewer ? "Composition viewer" : target == ImageLayer.OnePanel ? panel : "Window";
        CursorText.Text = $"X: {p.X:0}   Y: {p.Y:0}    " + areaName;
        InfoPosition.Text = $"X: {p.X:0}    Y: {p.Y:0}";
        InfoArea.Text = "Over: " + areaName;
        InfoUnder.Text = _gesture == Gesture.None && HitLayer(p) is { } under ? "Layer: " + under.slot.FileName : "";

        if (_gesture == Gesture.Pan)
        {
            var s = e.GetPosition(Scroller);
            Scroller.ScrollToHorizontalOffset(_panH - (s.X - _panStart.X));
            Scroller.ScrollToVerticalOffset(_panV - (s.Y - _panStart.Y));
            return;
        }
        if (_gesture == Gesture.None || _selected is not { } slot)
        {
            UpdateHoverCursor(p);
            return;
        }

        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var noSnap = (Keyboard.Modifiers & ModifierKeys.Alt) != 0 || SnapToggle.IsChecked != true;
        var area = _gestureArea;
        var c = new Point(_startPlace.CenterX, _startPlace.CenterY);
        _guides.Clear();

        switch (_gesture)
        {
            case Gesture.Move:
            {
                var dx = p.X - _start.X;
                var dy = p.Y - _start.Y;
                if (shift) { if (Math.Abs(dx) > Math.Abs(dy)) dy = 0; else dx = 0; }
                var cx = _startPlace.CenterX + dx;
                var cy = _startPlace.CenterY + dy;
                if (!noSnap)
                {
                    var b = _startPlace.Bounds;
                    var threshold = 8 * Px;
                    cx += Snap(cx, new[] { b.X - _startPlace.CenterX, 0, b.Right - _startPlace.CenterX }, new[] { area.X, area.CenterX, area.Right }, threshold, out var gx);
                    cy += Snap(cy, new[] { b.Y - _startPlace.CenterY, 0, b.Bottom - _startPlace.CenterY }, new[] { area.Y, area.CenterY, area.Bottom }, threshold, out var gy);
                    if (gx is { } lineX) _guides.Add((lineX, area.Y, lineX, area.Bottom));
                    if (gy is { } lineY) _guides.Add((area.X, lineY, area.Right, lineY));
                }
                slot.X = (cx - area.X) / area.W;
                slot.Y = (cy - area.Y) / area.H;
                break;
            }
            case Gesture.Scale:
            {
                var d0 = Math.Max(1, Distance(_start, c));
                var scale = _startScale * Distance(p, c) / d0;
                if (shift) scale = Math.Round(scale / 0.05) * 0.05;
                else if (!noSnap && Math.Abs(scale - 1) < 0.02) { scale = 1; _guides.Add((area.X, area.CenterY, area.Right, area.CenterY)); }
                slot.Scale = Math.Max(0.02, scale);
                Status($"Size {slot.Scale * 100:0.#}%" + (Math.Abs(slot.Scale - 1) < 0.001 ? " (just covers its area)" : ""));
                break;
            }
            case Gesture.Rotate:
            {
                var a0 = Math.Atan2(_start.Y - c.Y, _start.X - c.X);
                var a1 = Math.Atan2(p.Y - c.Y, p.X - c.X);
                var rotation = _startRotation + (a1 - a0) * 180 / Math.PI;
                rotation = ((rotation + 180) % 360 + 360) % 360 - 180;
                if (shift) rotation = Math.Round(rotation / 15) * 15;
                else if (!noSnap) foreach (var stop in new[] { -180.0, -90, 0, 90, 180 }) if (Math.Abs(rotation - stop) < 2) rotation = stop;
                slot.Rotation = rotation;
                Status($"Rotation {slot.Rotation:0.#}°");
                break;
            }
        }
        DrawOverlay();
    }

    /// <summary>The shift that brings the nearest image line (center + offset) onto an area line, if close enough.</summary>
    static double Snap(double center, double[] offsets, double[] lines, double threshold, out double? guide)
    {
        guide = null;
        var best = threshold;
        var shift = 0.0;
        foreach (var o in offsets)
            foreach (var line in lines)
            {
                var d = line - (center + o);
                if (Math.Abs(d) < best) { best = Math.Abs(d); shift = d; guide = line; }
            }
        return shift;
    }

    void UpdateHoverCursor(Point p)
    {
        if (_spaceDown || _tool == "hand") { Stage.Cursor = Cursors.Hand; return; }
        if (_tool == "zoom") { Stage.Cursor = Cursors.Cross; return; }
        if (_tool == "rotate") { Stage.Cursor = HitLayer(p) != null || _selected != null ? Cursors.Cross : Cursors.Arrow; return; }
        if (_selected is { Locked: false } sel && GetPic(sel.Path) is { } pic && ActiveArea(sel) is { } area)
        {
            var placed = AeLayout.Place(area, pic.W, pic.H, sel.X, sel.Y, sel.Scale, sel.Rotation);
            if (Distance(p, RotationHandle(placed)) <= 10 * Px) { Stage.Cursor = Cursors.Cross; return; }
            if (Corners(placed).Any(c => Distance(p, c) <= 9 * Px)) { Stage.Cursor = Cursors.SizeNWSE; return; }
        }
        Stage.Cursor = HitLayer(p) != null ? Cursors.SizeAll : Cursors.Arrow;
    }

    void Stage_MouseUp(object sender, MouseButtonEventArgs e) => EndGesture();
    void Stage_AnyMouseUp(object sender, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Middle) EndGesture(); }

    void EndGesture()
    {
        if (_gesture == Gesture.None) return;
        _gesture = Gesture.None;
        _guides.Clear();
        Stage.ReleaseMouseCapture();
        Stage.Cursor = _spaceDown || _tool == "hand" ? Cursors.Hand : Cursors.Arrow;
        DrawOverlay();
        UpdateInspectorInfo();
    }

    void Stage_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_gesture == Gesture.None) CursorText.Text = "";
    }

    // ================================================================ keyboard

    bool TypingInField => Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is ComboBox { IsEditable: true };

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (TypingInField) return;

        // After Effects' shortcuts.
        if (ctrl && e.Key == Key.Z) { if (shift) Redo(); else Undo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Y) { Redo(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.D) { Duplicate(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.I) { AddImage_Click(this, new RoutedEventArgs()); e.Handled = true; return; }
        if (ctrl && e.Key == Key.W) { Close(); e.Handled = true; return; }
        if (ctrl && (e.Key == Key.OemPlus || e.Key == Key.Add)) { SetZoom(_zoom * 1.25); e.Handled = true; return; }
        if (ctrl && (e.Key == Key.OemMinus || e.Key == Key.Subtract)) { SetZoom(_zoom / 1.25); e.Handled = true; return; }

        switch (e.Key)
        {
            case Key.Space:
                if (!_spaceDown) { _spaceDown = true; Stage.Cursor = Cursors.Hand; }
                e.Handled = true;
                return;
            case Key.V when !ctrl: ToolSelect.IsChecked = true; e.Handled = true; return;
            case Key.H when !ctrl: ToolHand.IsChecked = true; e.Handled = true; return;
            case Key.Z when !ctrl: ToolZoom.IsChecked = true; e.Handled = true; return;
            case Key.W when !ctrl: ToolRotate.IsChecked = true; e.Handled = true; return;
            case Key.OemPeriod: SetZoom(_zoom * 1.25); e.Handled = true; return;
            case Key.OemComma: SetZoom(_zoom / 1.25); e.Handled = true; return;
            case Key.OemQuestion: if (shift) ZoomFit(); else SetZoom(1); e.Handled = true; return;
            case Key.Escape: _panelKey = null; Select(null); e.Handled = true; return;
            case Key.Oem3: DockArea.ToggleMaximize(); e.Handled = true; return;
        }
        if (_selected is not { } slot) return;
        switch (e.Key)
        {
            case Key.Delete: case Key.Back: Delete(); e.Handled = true; break;
            case Key.OemCloseBrackets when ctrl: _editor.MoveLayer(slot, -1); e.Handled = true; break;
            case Key.OemOpenBrackets when ctrl: _editor.MoveLayer(slot, +1); e.Handled = true; break;
            case Key.L when ctrl: slot.Locked = !slot.Locked; e.Handled = true; break;
            case Key.F when ctrl && (Keyboard.Modifiers & ModifierKeys.Alt) != 0: FitInside_Click(this, new RoutedEventArgs()); e.Handled = true; break;
            case Key.Left: case Key.Right: case Key.Up: case Key.Down:
                if (slot.Locked || ActiveArea(slot) is not { } area) break;
                var step = shift ? 10 : 1;
                if (e.Key == Key.Left) slot.X -= step / area.W;
                if (e.Key == Key.Right) slot.X += step / area.W;
                if (e.Key == Key.Up) slot.Y -= step / area.H;
                if (e.Key == Key.Down) slot.Y += step / area.H;
                e.Handled = true;
                break;
        }
    }

    void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && _spaceDown)
        {
            _spaceDown = false;
            if (_gesture != Gesture.Pan) Stage.Cursor = Cursors.Arrow;
        }
    }

    // ================================================================ adding images

    /// <summary>
    /// Adds an image where it's dropped: on the viewer it goes around the comp, on a panel it stays in that
    /// panel, anywhere else (or with <paramref name="windowWide"/>) it spans the window as a wallpaper.
    /// Stickers start at a natural size (never blown up past their pixels).
    /// </summary>
    LayerSlot? AddImage(string path, Point? at, bool windowWide)
    {
        if (_editor.Layers.Count >= InterfaceTintService.MaxLayers)
        {
            Status($"After Effects shows up to {InterfaceTintService.MaxLayers} images. Delete or merge one first.", error: true);
            return null;
        }
        if (GetPic(path) is not { } pic)
        {
            Status("Couldn't read " + IOPath.GetFileName(path) + " as an image.", error: true);
            return null;
        }
        var (target, panel, area) = at is { } p ? _layout.HitArea(p.X, p.Y) : (ImageLayer.Viewer, (string?)null, _layout.Viewer);
        ImageLayer layer;
        if (windowWide || target == ImageLayer.Window)
        {
            layer = new ImageLayer { Path = path, Target = ImageLayer.Window, Opacity = 0.45, Blur = 12, Dim = 0.2 };
            area = _layout.Window;
        }
        else
        {
            var k = AeLayout.CoverScale(area, pic.W, pic.H);
            var width = Math.Min(pic.W, area.W * (target == ImageLayer.Viewer ? 0.28 : 0.6));
            var scale = width / (pic.W * k);
            if (pic.H * k * scale > area.H * 0.85) scale = area.H * 0.85 / (pic.H * k);
            layer = new ImageLayer
            {
                Path = path, Target = target, Panel = panel, Opacity = 1, Scale = Math.Max(0.02, scale),
                X = at is { } q ? (q.X - area.X) / area.W : 0.5,
                Y = at is { } r ? (r.Y - area.Y) / area.H : 0.5,
            };
        }
        var slot = _editor.AddLayer(layer);
        Select(slot, area);
        Status($"Added {IOPath.GetFileName(path)} · {slot.TargetText}.");
        return slot;
    }

    void AddImage_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add images", Multiselect = true,
            Filter = MediaFiles.DialogFilter,
        };
        if (dialog.ShowDialog(this) != true) return;
        var windowWide = _editor.Layers.Count == 0 && dialog.FileNames.Length == 1;
        foreach (var file in dialog.FileNames) AddImage(file, null, windowWide);
    }

    void Replace_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        if (ChooseImage("Replace image") is not { } path) return;
        _selected.Path = path;
        DockArea.RefreshTitles(); // the panel's title carries the picture's file name
        Status($"Replaced with {IOPath.GetFileName(path)}.");
    }

    void ShowFile_Click(object sender, RoutedEventArgs e)
    {
        if (_selected?.Path is { Length: > 0 } path && File.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    void Duplicate()
    {
        if (_selected is not { } slot) return;
        if (_editor.Layers.Count >= InterfaceTintService.MaxLayers) { Status($"Up to {InterfaceTintService.MaxLayers} images.", error: true); return; }
        var copy = slot.ToLayer();
        copy.Locked = false;
        if (ActiveArea(slot) is { } area) { copy.X += 24 / area.W; copy.Y += 24 / area.H; }
        var created = _editor.InsertLayer(_editor.Layers.IndexOf(slot), copy);
        Select(created, _activeArea);
    }

    void Delete()
    {
        if (_selected is not { } slot) return;
        var index = _editor.Layers.IndexOf(slot);
        _editor.RemoveLayer(slot);
        Select(_editor.Layers.Count > 0 ? _editor.Layers[Math.Clamp(index, 0, _editor.Layers.Count - 1)] : null);
    }

    void Duplicate_Click(object sender, RoutedEventArgs e) => Duplicate();
    void Delete_Click(object sender, RoutedEventArgs e) => Delete();
    void LayerUp_Click(object sender, RoutedEventArgs e) { if (_selected != null) _editor.MoveLayer(_selected, -1); }
    void LayerDown_Click(object sender, RoutedEventArgs e) { if (_selected != null) _editor.MoveLayer(_selected, +1); }

    // ================================================================ align / size / presets

    void Align_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } slot || GetPic(slot.Path) is not { } pic || ActiveArea(slot) is not { } area || (sender as Button)?.Tag is not string tag) return;
        var hv = tag.Split(',');
        var h = double.Parse(hv[0], CultureInfo.InvariantCulture);
        var v = double.Parse(hv[1], CultureInfo.InvariantCulture);
        AlignTo(slot, pic, area, h, v);
    }

    double MarginPx => double.TryParse(MarginBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var m) && double.IsFinite(m) ? Math.Clamp(m, 0, 2000) : 24;

    void AlignTo(LayerSlot slot, Pic pic, Box area, double h, double v)
    {
        var placed = AeLayout.Place(area, pic.W, pic.H, slot.X, slot.Y, slot.Scale, slot.Rotation);
        var (x, y) = AeLayout.Align(area, placed, h, v);
        var m = MarginPx;
        if (h <= 0) x += m / area.W; else if (h >= 1) x -= m / area.W;
        if (v <= 0) y += m / area.H; else if (v >= 1) y -= m / area.H;
        slot.X = x;
        slot.Y = y;
    }

    void Fill_Click(object sender, RoutedEventArgs e) { if (_selected != null) { _selected.Scale = 1; _selected.X = 0.5; _selected.Y = 0.5; } }

    void FitInside_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } s && GetPic(s.Path) is { } pic && ActiveArea(s) is { } area) { s.Rotation = 0; s.Scale = AeLayout.FitScale(area, pic.W, pic.H); s.X = 0.5; s.Y = 0.5; }
    }

    void ActualPixels_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is { } s && GetPic(s.Path) is { } pic && ActiveArea(s) is { } area) s.Scale = AeLayout.PixelScale(area, pic.W, pic.H);
    }

    void Straighten_Click(object sender, RoutedEventArgs e) { if (_selected != null) _selected.Rotation = 0; }

    void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { } s || GetPic(s.Path) is not { } pic || (sender as Button)?.Tag is not string preset) return;
        switch (preset)
        {
            case "wallpaper":
                s.Target = ImageLayer.Window; s.X = 0.5; s.Y = 0.5; s.Scale = 1; s.Rotation = 0; s.Opacity = 0.45; s.Blur = 14; s.Dim = 0.25;
                break;
            case "viewer":
                s.Target = ImageLayer.Viewer; s.X = 0.5; s.Y = 0.5; s.Scale = 1; s.Rotation = 0; s.Opacity = 0.85; s.Blur = 0; s.Dim = 0;
                break;
            case "sticker":
            {
                s.Target = ImageLayer.Viewer; s.Rotation = 0; s.Opacity = 1; s.Blur = 0; s.Dim = 0;
                var area = _layout.Viewer;
                s.Scale = Math.Min(area.H * 0.24 / (pic.H * AeLayout.CoverScale(area, pic.W, pic.H)), AeLayout.PixelScale(area, pic.W, pic.H) * 1.5);
                AlignTo(s, pic, area, 1, 1);
                break;
            }
            case "character":
            {
                s.Target = ImageLayer.Viewer; s.Rotation = 0; s.Opacity = 1; s.Blur = 0; s.Dim = 0;
                var area = _layout.Viewer;
                s.Scale = area.H * 0.9 / (pic.H * AeLayout.CoverScale(area, pic.W, pic.H));
                AlignTo(s, pic, area, 0, 1);
                break;
            }
            case "badge":
            {
                var panel = _layout.PanelsNamed(s.Panel).FirstOrDefault() ?? _layout.DrawablePanels.FirstOrDefault(p => p.Name.Contains("Project", StringComparison.OrdinalIgnoreCase)) ?? _layout.DrawablePanels.FirstOrDefault();
                if (panel == null) break;
                s.Target = ImageLayer.OnePanel; s.Panel = panel.Name; s.Rotation = 0; s.Opacity = 1; s.Blur = 0; s.Dim = 0;
                var area = panel.Bounds;
                var width = Math.Min(140, pic.W * 1.6);
                s.Scale = width / (pic.W * AeLayout.CoverScale(area, pic.W, pic.H));
                _activeArea = area;
                AlignTo(s, pic, area, 0.5, 1);
                break;
            }
            case "texture":
                s.Target = ImageLayer.EachPanel; s.X = 0.5; s.Y = 0.5; s.Scale = 1; s.Rotation = 0; s.Opacity = 0.18; s.Blur = 0; s.Dim = 0;
                break;
        }
        Status($"Placed as {((Button)sender).Content}.");
    }

    // ================================================================ drag & drop onto the canvas

    void Stage_DragOver(object sender, DragEventArgs e)
    {
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        e.Effects = files != null && files.Any(IsImageFile) ? DragDropEffects.Copy : DragDropEffects.None;
        if (files != null)
        {
            var p = e.GetPosition(Board);
            var windowWide = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
            var (target, panel, area) = _layout.HitArea(p.X, p.Y);
            _guides.Clear();
            var a = windowWide ? _layout.Window : area;
            _guides.AddRange(new[] { (a.X, a.Y, a.Right, a.Y), (a.Right, a.Y, a.Right, a.Bottom), (a.Right, a.Bottom, a.X, a.Bottom), (a.X, a.Bottom, a.X, a.Y) });
            Status(windowWide || target == ImageLayer.Window ? "Drop: across the whole window (wallpaper)"
                : target == ImageLayer.Viewer ? "Drop: around the comp in the viewer (Ctrl: whole window)"
                : $"Drop: in the {panel} panel (Ctrl: whole window)");
            DrawOverlay();
        }
        e.Handled = true;
    }

    void Stage_Drop(object sender, DragEventArgs e)
    {
        _guides.Clear();
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        var p = e.GetPosition(Board);
        var windowWide = (e.KeyStates & DragDropKeyStates.ControlKey) != 0;
        var offset = 0.0;
        foreach (var file in files.Where(IsImageFile))
        {
            AddImage(file, new Point(p.X + offset, p.Y + offset), windowWide);
            offset += 30;
        }
        DrawOverlay();
    }

    // ================================================================ layer list reordering

    void LayerList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _layerDragItem = null;
        if (e.OriginalSource is DependencyObject d && FindAncestor<ToggleButton>(d) == null && FindAncestor<ListBoxItem>(d) is { DataContext: LayerSlot slot })
        {
            _layerDragItem = slot;
            _layerDragStart = e.GetPosition(LayerList);
        }
    }

    void LayerList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_layerDragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        if (Distance(e.GetPosition(LayerList), _layerDragStart) < 6) return;
        var item = _layerDragItem;
        _layerDragItem = null;
        DragDrop.DoDragDrop(LayerList, new DataObject(typeof(LayerSlot), item), DragDropEffects.Move);
    }

    void LayerList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(LayerSlot)) is LayerSlot moving)
        {
            var target = e.OriginalSource is DependencyObject d && FindAncestor<ListBoxItem>(d) is { DataContext: LayerSlot over } ? _editor.Layers.IndexOf(over) : _editor.Layers.Count - 1;
            var from = _editor.Layers.IndexOf(moving);
            if (from >= 0 && target >= 0 && target != from) _editor.MoveLayer(moving, target - from);
            Select(moving);
        }
        else if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            foreach (var file in files.Where(IsImageFile)) AddImage(file, null, false);
    }

    static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    // ================================================================ assets

    void AssetFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Folder of images to place", InitialDirectory = _prefs.AssetFolder ?? "" };
        if (dialog.ShowDialog(this) != true) return;
        _prefs.AssetFolder = dialog.FolderName;
        SavePrefs();
        LoadAssets();
    }

    void LoadAssets()
    {
        var folder = _prefs.AssetFolder;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            AssetFolderText.Text = "Choose a folder of images (stickers, cut-outs, wallpapers)";
            return;
        }
        AssetFolderText.Text = folder;
        AssetFolderText.ToolTip = folder;
        Task.Run(() =>
        {
            var list = new List<AssetItem>();
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (!IsImageFile(file)) continue;
                    long bytes = 0;
                    try { bytes = new FileInfo(file).Length; } catch (IOException) { }
                    list.Add(new AssetItem { Path = file, Bytes = bytes, Folder = IOPath.GetRelativePath(folder, IOPath.GetDirectoryName(file) ?? folder) });
                    if (list.Count >= 4000) break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return list;
        }).ContinueWith(t =>
        {
            _allAssets = t.Result;
            FilterAssets();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void FilterAssets()
    {
        var words = AssetSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _assets.Clear();
        foreach (var a in _allAssets.Where(a => words.All(w => a.Path.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(300))
            _assets.Add(a);
        AssetFolderText.Text = $"{_allAssets.Count} items · {_prefs.AssetFolder}";
        AssetFolderText.ToolTip = _prefs.AssetFolder;
    }

    void AssetSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterAssets();

    void AssetList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _assetDragItem = (e.OriginalSource as DependencyObject) is { } d && FindAncestor<ListBoxItem>(d) is { DataContext: AssetItem item } ? item : null;
        _assetDragStart = e.GetPosition(AssetList);
    }

    void AssetList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_assetDragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        if (Distance(e.GetPosition(AssetList), _assetDragStart) < 6) return;
        var item = _assetDragItem;
        _assetDragItem = null;
        DragDrop.DoDragDrop(AssetList, new DataObject(DataFormats.FileDrop, new[] { item.Path }), DragDropEffects.Copy);
        _guides.Clear();
        DrawOverlay();
    }

    void AssetList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (AssetList.SelectedItem is AssetItem item) AddImage(item.Path, null, false);
    }

    /// <summary>The Project panel's preview: the picked item, its size and type, like AE.</summary>
    void AssetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AssetList.SelectedItem is not AssetItem item)
        {
            AssetPreview.Source = null;
            AssetPreviewName.Text = "No item selected";
            AssetPreviewInfo.Text = "";
            return;
        }
        AssetPreviewName.Text = item.Name;
        try
        {
            var frame = BitmapDecoder.Create(new Uri(item.Path), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            AssetPreviewInfo.Text = $"{frame.PixelWidth} x {frame.PixelHeight} (1.00)\n{item.Type} · {item.SizeText}\n{item.Folder}";
            AssetPreview.Source = LoadBitmap(item.Path, Math.Min(frame.PixelWidth, 200));
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or ArgumentException or InvalidOperationException or FileFormatException or COMException)
        {
            AssetPreviewInfo.Text = "Can't be read as an image.";
            AssetPreview.Source = null;
        }
    }

    void AssetRefresh_Click(object sender, RoutedEventArgs e) => LoadAssets();

    // ================================================================ tools, menus

    void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if ((sender as RadioButton)?.Tag is not string tool) return;
        _tool = tool;
        if (Stage != null) Stage.Cursor = tool == "hand" ? Cursors.Hand : tool == "zoom" ? Cursors.Cross : Cursors.Arrow;
        if (StatusText != null)
            Status(tool switch
            {
                "hand" => "Hand Tool: drag to move around the composition.",
                "zoom" => "Zoom Tool: click to zoom in, Alt+click to zoom out.",
                "rotate" => "Rotation Tool: drag a layer to turn it about its center. Shift snaps to 15°.",
                _ => "Selection Tool: drag to move, corners to scale, the round handle to rotate.",
            });
    }

    void ZoomMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ZoomMenuButton, Placement = PlacementMode.Top };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Fit", ZoomFit);
        Add("Fit up to 100%", () => { ZoomFit(); if (_zoom > 1) SetZoom(1); });
        menu.Items.Add(new Separator());
        foreach (var z in new[] { 0.125, 0.25, 0.333, 0.5, 1, 2, 4 })
            Add($"{z * 100:0.#}%", () => SetZoom(z));
        menu.IsOpen = true;
    }

    void Deselect_Click(object sender, RoutedEventArgs e) { _panelKey = null; Select(null); }

    // ================================================================ panels: each panel's own background and stickers

    public sealed class PanelEntry
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public required string Summary { get; init; }
        public required Brush Swatch { get; init; }
    }

    const string AllKey = "@all", ViewerKey = "@viewer";
    readonly ObservableCollection<PanelEntry> _panelEntries = new();
    string? _panelKey;
    string _fillA = "#2A2440", _fillB = "#141220";
    int _fillAngle;
    bool _panelUiUpdating;

    string PanelName(string key) => key switch { AllKey => "All Panels", ViewerKey => "Composition Viewer", _ => key };

    // The Timeline is always offered: it exists in every workspace, even if the measured layout missed it.
    IEnumerable<string> PanelKeysInLayout() =>
        new[] { AllKey, ViewerKey }.Concat(_layout.DrawablePanels.Select(p => p.Name).Append("Timeline").Append("Render Queue").Distinct(StringComparer.OrdinalIgnoreCase));

    IReadOnlyList<Box> PanelAreas(string key) => key switch
    {
        AllKey => _layout.DrawablePanels.Select(p => p.Bounds).ToList(),
        ViewerKey => new[] { _layout.Viewer },
        _ => _layout.PanelsNamed(key).Select(p => p.Bounds).DefaultIfEmpty(key == "Render Queue" ? _layout.PanelsNamed("Timeline").FirstOrDefault()?.Bounds ?? default : default)
            .Where(b => b.W > 0).ToList(),
    };

    Box AreaOf(string key) => PanelAreas(key).FirstOrDefault() is { W: > 0 } b ? b : new Box(0, 0, 400, 300);

    static bool InPanel(LayerSlot l, string key) => key switch
    {
        AllKey => l.Target == ImageLayer.EachPanel,
        ViewerKey => l.Target == ImageLayer.Viewer,
        _ => l.Target == ImageLayer.OnePanel && string.Equals(l.Panel, key, StringComparison.OrdinalIgnoreCase),
    };

    LayerSlot? BackgroundOf(string key) => _editor.Layers.FirstOrDefault(l => l.IsPanelBackground && InPanel(l, key));

    /// <summary>The panel whose tab strip (above its content) is at a point: clicking it selects the panel.</summary>
    string? PanelTabAt(Point p)
    {
        var panel = _layout.Panels.FirstOrDefault(pp => p.X >= pp.Bounds.X - 3 && p.X <= pp.Bounds.Right + 3 && p.Y >= pp.Bounds.Y - 26 && p.Y < pp.Bounds.Y);
        if (panel == null) return null;
        return panel.Name.StartsWith(AeLayout.CompositionPanel, StringComparison.OrdinalIgnoreCase) ? ViewerKey : panel.Name;
    }

    void ShowInspectorState()
    {
        Inspector.Visibility = _selected != null ? Visibility.Visible : Visibility.Collapsed;
        PanelInspector.Visibility = _selected == null && _panelKey != null ? Visibility.Visible : Visibility.Collapsed;
        EmptyInspector.Visibility = _selected == null && _panelKey == null ? Visibility.Visible : Visibility.Collapsed;
        DockArea.RefreshTitles();
    }

    void SelectPanel(string? key)
    {
        _panelKey = null;
        Select(null);
        _panelKey = key;
        ShowInspectorState();
        if (key != null) { UpdatePanelInspector(); DockArea.Activate("effects"); }
        SyncPanelListSelection();
        DrawOverlay();
    }

    void SyncPanelListSelection()
    {
        _panelUiUpdating = true;
        PanelList.SelectedItem = _panelEntries.FirstOrDefault(e => e.Key == _panelKey);
        _panelUiUpdating = false;
    }

    void PanelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_panelUiUpdating || PanelList.SelectedItem is not PanelEntry entry || entry.Key == _panelKey) return;
        SelectPanel(entry.Key);
    }

    static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch (FormatException) { return Colors_Black; }
    }

    Brush SwatchFor(LayerSlot? bg)
    {
        if (bg == null) return new SolidColorBrush(Color.FromRgb(0x32, 0x32, 0x32));
        if (PanelFills.Parse(bg.Path) is { } f)
        {
            if (f.a == f.b) return new SolidColorBrush(ParseColor(f.a));
            var rad = f.angle * Math.PI / 180;
            var (dx, dy) = (Math.Sin(rad) / 2, Math.Cos(rad) / 2);
            return new LinearGradientBrush(ParseColor(f.a), ParseColor(f.b), new Point(0.5 - dx, 0.5 - dy), new Point(0.5 + dx, 0.5 + dy));
        }
        return bg.Thumbnail is { } thumb ? new ImageBrush(thumb) { Stretch = Stretch.UniformToFill } : new SolidColorBrush(Color.FromRgb(0x50, 0x50, 0x50));
    }

    string SummaryFor(string key)
    {
        var bg = BackgroundOf(key);
        var stickers = _editor.Layers.Count(l => !l.IsPanelBackground && InPanel(l, key));
        var look = bg == null ? "Default"
            : PanelFills.Parse(bg.Path) is { } f ? (f.a == f.b ? "Color " + f.a : "Gradient") + $" · {bg.Opacity * 100:0}%"
            : "Image · " + bg.FileName;
        if (bg?.Hidden == true) look += " (hidden)";
        return stickers == 0 ? look : $"{look} · {stickers} sticker{(stickers == 1 ? "" : "s")}";
    }

    void RefreshPanelList()
    {
        var entries = PanelKeysInLayout().Select(k => new PanelEntry { Key = k, Name = PanelName(k), Summary = SummaryFor(k), Swatch = SwatchFor(BackgroundOf(k)) }).ToList();
        if (entries.Count == _panelEntries.Count && entries.Zip(_panelEntries).All(p => p.First.Key == p.Second.Key && p.First.Summary == p.Second.Summary)) return;
        _panelUiUpdating = true;
        _panelEntries.Clear();
        foreach (var entry in entries) _panelEntries.Add(entry);
        PanelList.SelectedItem = _panelEntries.FirstOrDefault(e => e.Key == _panelKey);
        _panelUiUpdating = false;
    }

    static string BackgroundKind(LayerSlot? bg) => bg == null ? "none" : PanelFills.Parse(bg.Path) is { } f ? (f.a == f.b ? "color" : "gradient") : "image";

    void UpdatePanelInspector()
    {
        if (_panelKey is not { } key) return;
        _panelUiUpdating = true;
        try
        {
            PanelTitleRun.Text = PanelName(key);
            var area = AreaOf(key);
            PanelInfo.Text = key switch
            {
                AllKey => "A background for every panel at once. Panels with their own background show theirs on top.",
                ViewerKey => $"Around the comp in the Composition viewer · {area.W:0} × {area.H:0} px. The comp itself is never covered.",
                "Timeline" => $"{area.W:0} × {area.H:0} px. Styles every Timeline, whatever comp is open: After Effects names its tab after the comp, so it's found by its track area instead.",
                "Render Queue" => $"{area.W:0} × {area.H:0} px. Shows while the Render Queue tab is in front (it usually shares the Timeline's place).",
                _ => $"{area.W:0} × {area.H:0} px. Shows whenever \"{key}\" is the front tab of a panel.",
            };
            var bg = BackgroundOf(key);
            var kind = BackgroundKind(bg);
            if (PanelFills.Parse(bg?.Path) is { } f) { _fillA = f.a; _fillB = f.b; _fillAngle = f.angle; }
            BgNone.IsChecked = kind == "none";
            BgColor.IsChecked = kind == "color";
            BgGradient.IsChecked = kind == "gradient";
            BgImage.IsChecked = kind == "image";

            BgColors.Visibility = kind is "color" or "gradient" or "none" ? Visibility.Visible : Visibility.Collapsed;
            GradientRows.Visibility = kind == "gradient" ? Visibility.Visible : Visibility.Collapsed;
            ColorALabel.Text = kind == "gradient" ? "From" : "Color";
            ColorAButton.Background = new SolidColorBrush(ParseColor(_fillA));
            ColorAText.Text = _fillA;
            ColorBButton.Background = new SolidColorBrush(ParseColor(_fillB));
            ColorBText.Text = _fillB;
            AngleBox.SelectedItem = AngleBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _fillAngle.ToString(CultureInfo.InvariantCulture)) ?? AngleBox.Items[0];
            BgImageRow.Visibility = kind == "image" ? Visibility.Visible : Visibility.Collapsed;
            BgImageName.Text = kind == "image" ? bg!.FileName : "";
            BgLook.Visibility = bg != null ? Visibility.Visible : Visibility.Collapsed;
            BgLook.DataContext = bg;
            var imageLook = kind == "image" ? Visibility.Visible : Visibility.Collapsed;
            BlurLabel.Visibility = BlurHot.Visibility = DimLabel.Visibility = DimHot.Visibility = imageLook;

            if (PanelSwatches.Children.Count == 0) BuildSwatches();
            var stickers = _editor.Layers.Where(l => !l.IsPanelBackground && InPanel(l, key)).ToList();
            PanelStickerList.ItemsSource = stickers;
            PanelNoStickers.Visibility = stickers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _panelUiUpdating = false; }
    }

    void BuildSwatches()
    {
        var colors = new List<string>();
        if (_editor.PaletteSlots.Count >= 6) colors.AddRange(_editor.PaletteSlots.Select(s => s.Hex));
        colors.AddRange(new[] { "#1D1D1D", "#232323", "#2A2440", "#14213D", "#1E3A34", "#3A1E2E", "#3D2A14", "#0B1721", "#39C5BB", "#FF9AD5", "#7FC8FF", "#FFD166" });
        foreach (var hex in colors.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var swatch = new Button { Width = 22, Height = 16, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(0), Background = new SolidColorBrush(ParseColor(hex)), ToolTip = hex };
            var color = hex;
            swatch.Click += (_, _) =>
            {
                _fillA = color;
                ApplyBackground(BgGradient.IsChecked == true ? "gradient" : "color");
            };
            PanelSwatches.Children.Add(swatch);
        }
    }

    void BgKind_Checked(object sender, RoutedEventArgs e)
    {
        if (_panelUiUpdating || _panelKey == null || (sender as RadioButton)?.Tag is not string kind) return;
        ApplyBackground(kind);
    }

    string? ChooseImage(string title)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = MediaFiles.DialogFilter };
        if (_prefs.AssetFolder is { } folder && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) != true) return null;
        var path = dialog.FileName;
        if (MediaFiles.IsAnimated(path) && !MediaFiles.Sendable(path))
        {
            Status("That loop is too big (up to 300 MB; a few seconds is plenty).", error: true);
            return null;
        }
        if (GetPic(path) == null)
        {
            Status($"Couldn't read {IOPath.GetFileName(path)} as an image or loop.", error: true);
            return null;
        }
        return path;
    }

    /// <summary>Gives the selected panel a background of a kind (none, color, gradient, image), creating or updating its background layer.</summary>
    void ApplyBackground(string kind, string? imagePath = null)
    {
        if (_panelKey is not { } key) return;
        var bg = BackgroundOf(key);
        if (kind == "none")
        {
            if (bg != null) _editor.RemoveLayer(bg);
            Status($"{PanelName(key)}: back to After Effects' own color.");
            UpdatePanelInspector();
            return;
        }
        string path;
        if (kind == "image")
        {
            path = imagePath ?? (bg != null && PanelFills.Parse(bg.Path) == null ? bg.Path : ChooseImage($"Background for {PanelName(key)}") ?? "");
            if (path.Length == 0) { UpdatePanelInspector(); return; }
        }
        else
        {
            var area = AreaOf(key);
            path = PanelFills.Make(_fillA, kind == "color" ? _fillA : _fillB, kind == "color" ? 0 : _fillAngle, area.W, area.H);
        }

        if (bg == null)
        {
            if (_editor.Layers.Count >= InterfaceTintService.MaxLayers)
            {
                Status($"After Effects shows up to {InterfaceTintService.MaxLayers} images. Delete one first.", error: true);
                UpdatePanelInspector();
                return;
            }
            var layer = new ImageLayer
            {
                Path = path, Role = PanelFills.BackgroundRole, X = 0.5, Y = 0.5, Scale = 1, Opacity = kind == "image" ? 0.6 : 0.85,
                Target = key == AllKey ? ImageLayer.EachPanel : key == ViewerKey ? ImageLayer.Viewer : ImageLayer.OnePanel,
                Panel = key is AllKey or ViewerKey ? null : key,
            };
            // Backgrounds go under everything; a panel's own background sits above the all-panels one.
            var all = BackgroundOf(AllKey);
            var index = key == AllKey || all == null ? _editor.Layers.Count : _editor.Layers.IndexOf(all);
            _editor.InsertLayer(index, layer);
        }
        else
        {
            var wasFill = PanelFills.Parse(bg.Path) != null;
            bg.Path = path;
            if (kind != "image" || wasFill) { bg.X = 0.5; bg.Y = 0.5; bg.Scale = 1; bg.Rotation = 0; }
            if (kind != "image") { bg.Blur = 0; bg.Dim = 0; }
            bg.Hidden = false;
        }
        Status($"{PanelName(key)}: {(kind == "image" ? "image background" : kind == "gradient" ? $"gradient {_fillA} → {_fillB}" : "color " + _fillA)}.");
        UpdatePanelInspector();
    }

    void ColorA_Click(object sender, RoutedEventArgs e) => ColorPickerWindow.Open(this, ColorAButton, _fillA, hex =>
    {
        _fillA = hex;
        ApplyBackground(BgGradient.IsChecked == true ? "gradient" : "color");
    });

    void ColorB_Click(object sender, RoutedEventArgs e) => ColorPickerWindow.Open(this, ColorBButton, _fillB, hex =>
    {
        _fillB = hex;
        ApplyBackground("gradient");
    });

    void SwapColors_Click(object sender, RoutedEventArgs e)
    {
        (_fillA, _fillB) = (_fillB, _fillA);
        ApplyBackground("gradient");
    }

    void AngleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_panelUiUpdating || AngleBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _fillAngle = int.Parse(tag, CultureInfo.InvariantCulture);
        if (BgGradient.IsChecked == true) ApplyBackground("gradient");
    }

    void BgChooseImage_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey != null && ChooseImage($"Background for {PanelName(_panelKey)}") is { } path) ApplyBackground("image", path);
    }

    void PanelBgFill_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey != null && BackgroundOf(_panelKey) is { } bg) { bg.Scale = 1; bg.X = 0.5; bg.Y = 0.5; bg.Rotation = 0; }
    }

    void PanelBgFit_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey != null && BackgroundOf(_panelKey) is { } bg && GetPic(bg.Path) is { } pic)
        {
            var area = AreaOf(_panelKey);
            bg.Scale = AeLayout.FitScale(area, pic.W, pic.H); bg.X = 0.5; bg.Y = 0.5; bg.Rotation = 0;
        }
    }

    void PanelSticker_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LayerSlot slot) Select(slot);
    }

    void PanelAddSticker_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey is not { } key || ChooseImage($"Sticker for {PanelName(key)}") is not { } path || GetPic(path) is not { } pic) return;
        if (key == AllKey)
        {
            if (_editor.Layers.Count >= InterfaceTintService.MaxLayers) { Status($"Up to {InterfaceTintService.MaxLayers} images.", error: true); return; }
            var area = AreaOf(key);
            var scale = Math.Min(120, pic.W) / (pic.W * AeLayout.CoverScale(area, pic.W, pic.H));
            var slot = _editor.AddLayer(new ImageLayer { Path = path, Target = ImageLayer.EachPanel, Opacity = 1, Scale = scale });
            AlignTo(slot, pic, area, 1, 1);
            Select(slot, area);
            return;
        }
        var a = AreaOf(key);
        AddImage(path, new Point(a.Right - Math.Min(90, a.W / 4), a.Bottom - Math.Min(70, a.H / 4)), false);
    }

    void PanelCopyToAll_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey is not { } key || BackgroundOf(key) is not { } bg) { Status("Give this panel a background first.", error: true); return; }
        var source = bg.ToLayer();
        var kind = BackgroundKind(bg);
        _panelKey = AllKey;
        if (kind == "image") ApplyBackground("image", source.Path);
        else ApplyBackground(kind);
        if (BackgroundOf(AllKey) is { } all) { all.Opacity = source.Opacity; all.Blur = source.Blur; all.Dim = source.Dim; }
        SelectPanel(AllKey);
        Status("Every panel now has this background. Panels with their own background keep theirs.");
    }

    void PanelClear_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey is not { } key) return;
        foreach (var layer in _editor.Layers.Where(l => InPanel(l, key)).ToList())
            _editor.RemoveLayer(layer);
        Status($"{PanelName(key)} cleared.");
        UpdatePanelInspector();
    }

    void PanelSelectBg_Click(object sender, RoutedEventArgs e)
    {
        if (_panelKey != null && BackgroundOf(_panelKey) is { } bg) Select(bg, AreaOf(_panelKey));
        else Status("This panel has no background yet.", error: true);
    }

    // ================================================================ audio: every sound After Effects plays

    public sealed record SoundChoice(string Value, string Name);
    bool _soundUiUpdating;
    readonly Dictionary<string, ComboBox> _soundBoxes = new();

    /// <summary>The choices for a sound: AE's own, the built-ins that suit it first, a chosen file, a custom file.</summary>
    internal static List<SoundChoice> SoundChoices(RenderSounds.Slot slot, string current)
    {
        var list = new List<SoundChoice> { new("", "After Effects default") };
        list.AddRange(RenderSounds.BuiltIns.OrderBy(b => b.Kind != slot.Kind).Select(b => new SoundChoice(RenderSounds.BuiltInPrefix + b.Id, b.Name)));
        if (current.Length > 0 && !current.StartsWith(RenderSounds.BuiltInPrefix, StringComparison.Ordinal))
            list.Add(new SoundChoice(current, "File: " + IOPath.GetFileName(current)));
        list.Add(new SoundChoice("custom", "Custom WAV file…"));
        return list;
    }

    /// <summary>Builds the Audio panel's rows: one per sound, each a picker and a play button.</summary>
    void BuildSoundRows()
    {
        SoundRows.Children.Clear();
        _soundBoxes.Clear();
        foreach (var slot in RenderSounds.Slots)
        {
            var title = new TextBlock { Text = slot.Name, Foreground = (Brush)FindResource("AeBright"), Margin = new Thickness(0, 12, 0, 1) };
            var note = new TextBlock { Text = slot.Description, FontSize = 11, Foreground = (Brush)FindResource("AeFaint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            var play = new Button { Content = "▶", Width = 30, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Play it", Tag = slot };
            play.Click += (_, _) => PlaySound(slot);
            DockPanel.SetDock(play, Dock.Right);
            var box = new ComboBox { SelectedValuePath = "Value", DisplayMemberPath = "Name", Tag = slot };
            box.SelectionChanged += SoundBox_SelectionChanged;
            _soundBoxes[slot.Id] = box;
            var row = new DockPanel();
            row.Children.Add(play);
            row.Children.Add(box);
            SoundRows.Children.Add(title);
            SoundRows.Children.Add(note);
            SoundRows.Children.Add(row);
        }
        RefreshSoundUi();
    }

    void RefreshSoundUi()
    {
        _soundUiUpdating = true;
        foreach (var slot in RenderSounds.Slots)
        {
            if (!_soundBoxes.TryGetValue(slot.Id, out var box)) continue;
            var current = _editor.SoundFor(slot.Id);
            box.ItemsSource = SoundChoices(slot, current);
            box.SelectedValue = current;
        }
        _soundUiUpdating = false;
    }

    void SoundBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_soundUiUpdating || sender is not ComboBox { Tag: RenderSounds.Slot slot } box || box.SelectedValue is not string value) return;
        if (value == "custom")
        {
            var dialog = new OpenFileDialog { Title = "Sound for " + slot.Name, Filter = "WAV sounds|*.wav|All files|*.*" };
            if (dialog.ShowDialog(this) != true) { RefreshSoundUi(); return; }
            if (!RenderSounds.IsWav(dialog.FileName))
            {
                Status($"{IOPath.GetFileName(dialog.FileName)} isn't a WAV file. After Effects plays WAV sounds only.", error: true);
                RefreshSoundUi();
                return;
            }
            value = dialog.FileName;
        }
        _editor.SetSound(slot.Id, value);
        RefreshSoundUi();
        _ = ApplySoundsLiveAsync(slot);
        PlaySound(slot);
    }

    System.Media.SoundPlayer? _soundPlayer;

    /// <summary>Puts the chosen sounds into After Effects now (they're files AE reads each time it plays them).</summary>
    async Task ApplySoundsLiveAsync(RenderSounds.Slot? changed = null)
    {
        if (!_editor.LiveInAe || _supportDir == null)
        {
            Status("Sounds are saved with the theme and go into After Effects when you apply it.");
            return;
        }
        var error = await RenderSounds.ApplyAsync(_supportDir, _editor.Sounds);
        Status(error ?? (changed != null
            ? $"● {changed.Name} set in After Effects: {RenderSounds.Describe(_editor.SoundFor(changed.Id))}."
            : "● After Effects' own sounds are back."), error: error != null);
    }

    void PlaySound(RenderSounds.Slot slot)
    {
        var path = RenderSounds.PreviewPath(_supportDir, _editor.SoundFor(slot.Id), slot);
        if (path == null || !File.Exists(path)) { Status("There's no sound file to play.", error: true); return; }
        if (!RenderSounds.IsWav(path)) { Status($"Can't play {System.IO.Path.GetFileName(path)}: it isn't a WAV sound file.", error: true); return; }
        try
        {
            _soundPlayer?.Stop();
            _soundPlayer?.Dispose();
            _soundPlayer = new System.Media.SoundPlayer(path);
            _soundPlayer.Play();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status($"Couldn't play {System.IO.Path.GetFileName(path)}: Windows can't read it as a sound.", error: true); }
    }

    void RestoreSounds_Click(object sender, RoutedEventArgs e)
    {
        foreach (var slot in RenderSounds.Slots) _editor.SetSound(slot.Id, null);
        RefreshSoundUi();
        _ = ApplySoundsLiveAsync();
    }

    // ================================================================ docking: workspaces and the Window menu

    static DockGroup G(double size, params string[] panels) => new() { Size = size, Panels = panels.ToList() };

    /// <summary>The built-in workspaces, like After Effects' Standard and its smaller arrangements.</summary>
    static DockNode Workspace(string name) => name switch
    {
        // Simple: the preview, what's selected beside it, the list of pictures under it. Nothing else.
        "simple" => new DockSplit
        {
            Horizontal = false,
            Children = { new DockSplit { Horizontal = true, Size = 3.4, Children = { G(3.4, "composition"), G(1, "effects") } }, G(1, "timeline") },
        },
        "minimal" => new DockSplit
        {
            Horizontal = false,
            Children = { new DockSplit { Horizontal = true, Size = 3, Children = { G(3, "composition"), G(1, "effects", "panels", "align") } }, G(1.1, "timeline") },
        },
        "canvas" => new DockSplit
        {
            Horizontal = true,
            Children =
            {
                G(4, "composition"),
                new DockSplit { Horizontal = false, Size = 1.3, Children = { G(1.3, "effects"), G(1, "timeline"), G(0.9, "project", "panels", "presets", "align", "info", "audio") } },
            },
        },
        _ => new DockSplit
        {
            Horizontal = false,
            Children =
            {
                new DockSplit
                {
                    Horizontal = true, Size = 2.6,
                    Children = { G(1, "project", "panels", "presets"), G(2.7, "composition"), new DockSplit { Horizontal = false, Size = 1.15, Children = { G(1.8, "effects"), G(1, "info", "align", "audio") } } },
                },
                G(1, "timeline"),
            },
        },
    };

    static readonly (string id, string name)[] PanelNames =
    {
        ("align", "Align"), ("audio", "Audio"), ("composition", "Composition"), ("effects", "Effect Controls"), ("presets", "Effects & Presets"),
        ("info", "Info"), ("panels", "Panels"), ("project", "Project"), ("timeline", "Timeline"),
    };

    void Workspace_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string name) return;
        DockArea.SetLayout(Workspace(name));
        Status($"Workspace: {((sender as Button)?.Content ?? name)}. Drag any panel's tab to rearrange it.");
    }

    void WindowMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != WindowMenu) return;
        WindowMenu.Items.Clear();
        var workspaces = new MenuItem { Header = "Workspace" };
        foreach (var (tag, name) in new[] { ("standard", "Standard"), ("minimal", "Minimal"), ("canvas", "Big Canvas") })
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) => DockArea.SetLayout(Workspace(tag));
            workspaces.Items.Add(item);
        }
        WindowMenu.Items.Add(workspaces);
        var reset = new MenuItem { Header = "Reset \"Standard\" Workspace" };
        reset.Click += (_, _) => DockArea.SetLayout(Workspace("standard"));
        WindowMenu.Items.Add(reset);
        var maximize = new MenuItem { Header = DockArea.IsMaximized ? "Restore Panel Size" : "Maximize Panel", InputGestureText = "`" };
        maximize.Click += (_, _) => DockArea.ToggleMaximize();
        WindowMenu.Items.Add(maximize);
        WindowMenu.Items.Add(new Separator());
        foreach (var (id, name) in PanelNames)
        {
            var item = new MenuItem { Header = name, IsChecked = DockArea.IsOpen(id) };
            item.Click += (_, _) => DockArea.TogglePanel(id);
            WindowMenu.Items.Add(item);
        }
    }

    void PresetSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = PresetSearch.Text.Trim();
        foreach (var child in PresetList.Children.OfType<Button>())
            child.Visibility = q.Length == 0 || (child.Content as string ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
    }
    void ToggleHidden_Click(object sender, RoutedEventArgs e) { if (_selected != null) _selected.Hidden = !_selected.Hidden; }
    void ToggleLock_Click(object sender, RoutedEventArgs e) { if (_selected != null) _selected.Locked = !_selected.Locked; }

    void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.ResetPlacement();
        Status("Transform reset: centered, 100%, no rotation.");
    }
}
