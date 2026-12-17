using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AeThemeStudio.Controls;

// ---------------------------------------------------------------- the layout model

/// <summary>A node of the dock layout: a split of nodes, or a group of tabbed panels. Size is its weight in its split.</summary>
public abstract class DockNode
{
    public double Size { get; set; } = 1;
}

public sealed class DockSplit : DockNode
{
    /// <summary>True: children side by side (columns); false: stacked (rows).</summary>
    public bool Horizontal { get; set; }
    public List<DockNode> Children { get; set; } = new();
}

public sealed class DockGroup : DockNode
{
    public List<string> Panels { get; set; } = new();
    public int Active { get; set; }
}

/// <summary>The saved form of a dock layout (JSON-friendly).</summary>
public sealed class DockState
{
    public sealed class Node
    {
        public string Kind { get; set; } = "group";
        public bool Horizontal { get; set; }
        public double Size { get; set; } = 1;
        public List<Node>? Children { get; set; }
        public List<string>? Panels { get; set; }
        public int Active { get; set; }
    }

    public sealed class Float
    {
        public string Panel { get; set; } = "";
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    public Node? Root { get; set; }
    public List<Float> Floats { get; set; } = new();

    public static Node From(DockNode n) => n switch
    {
        DockSplit s => new Node { Kind = "split", Horizontal = s.Horizontal, Size = s.Size, Children = s.Children.Select(From).ToList() },
        DockGroup g => new Node { Kind = "group", Size = g.Size, Panels = g.Panels.ToList(), Active = g.Active },
        _ => throw new ArgumentException("unknown node"),
    };

    public static DockNode To(Node n) => n.Kind == "split"
        ? new DockSplit { Horizontal = n.Horizontal, Size = n.Size, Children = (n.Children ?? new()).Select(To).ToList() }
        : new DockGroup { Size = n.Size, Panels = (n.Panels ?? new()).ToList(), Active = n.Active };
}

// ---------------------------------------------------------------- the host

/// <summary>
/// Dockable panels like After Effects': panels live in tabbed groups inside resizable splits. Drag a tab onto a
/// group's middle to add it as a tab, onto a side to split, onto the window's edge to dock across it, or outside
/// the window to float it. A floating panel docks again when it's dragged over a group. ` (or double-clicking a
/// tab) maximizes the group under the pointer. Panel contents are ordinary elements, moved between groups.
/// </summary>
public sealed class DockHost : Grid
{
    sealed class PanelInfo
    {
        public required string Id { get; init; }
        public required Func<string> Title { get; init; }
        public required FrameworkElement Content { get; init; }
        public Size FloatSize { get; set; } = new(420, 360);
    }

    sealed class GroupView
    {
        public required DockGroup Group { get; init; }
        public required Border Frame { get; init; }
        public List<(string id, TextBlock title, Border tab)> Tabs { get; } = new();
    }

    record Target(DockGroup? Group, string Side, Rect Highlight);

    static readonly Brush GapBrush = Frozen(Color.FromRgb(0x12, 0x12, 0x12));
    static readonly Brush PanelBrush = Frozen(Color.FromRgb(0x23, 0x23, 0x23));
    static readonly Brush BrightBrush = Frozen(Color.FromRgb(0xEB, 0xEB, 0xEB));
    static readonly Brush DimBrush = Frozen(Color.FromRgb(0x8C, 0x8C, 0x8C));
    static readonly Brush BlueBrush = Frozen(Color.FromRgb(0x2D, 0x8C, 0xEB));
    static readonly Brush DropFill = Frozen(Color.FromArgb(0x55, 0x2D, 0x8C, 0xEB));

    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    readonly Dictionary<string, PanelInfo> _panels = new();
    readonly List<string> _order = new();
    readonly Grid _content = new();
    readonly Canvas _overlay = new() { IsHitTestVisible = false };
    readonly List<GroupView> _views = new();
    readonly Dictionary<string, FloatingPanel> _floats = new();
    DockNode? _root;
    DockGroup? _maximized, _focused;

    // tab dragging
    string? _pendingPanel;
    DockGroup? _pendingGroup;
    Point _pendingStart;
    bool _dragging;
    Border? _ghost;

    /// <summary>Raised when the arrangement changes (to save it).</summary>
    public event EventHandler? LayoutChanged;

    public DockHost()
    {
        Background = GapBrush;
        Children.Add(_content);
        Children.Add(_overlay);
        MouseMove += Host_MouseMove;
        MouseLeftButtonUp += Host_MouseUp;
        LostMouseCapture += (_, _) => { if (_dragging || _pendingPanel != null) CancelDrag(); };
        Loaded += (_, _) => Dispatcher.BeginInvoke(RestoreFloats, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    // ================================================================ panels

    public void Register(string id, Func<string> title, FrameworkElement content, Size? floatSize = null)
    {
        Detach(content);
        _panels[id] = new PanelInfo { Id = id, Title = title, Content = content, FloatSize = floatSize ?? new Size(420, 360) };
        _order.Add(id);
    }

    public bool IsOpen(string id) => _floats.ContainsKey(id) || _pendingFloats.Any(f => f.Panel == id) || (_root != null && FindGroup(_root, id) != null);

    public void TogglePanel(string id)
    {
        if (IsOpen(id)) Close(id);
        else Open(id);
    }

    /// <summary>Opens a panel as a tab in the focused group (or the largest one), and shows it.</summary>
    public void Open(string id)
    {
        if (IsOpen(id)) { Activate(id); return; }
        var target = _focused != null && _root != null && Contains(_root, _focused) ? _focused : Groups(_root).OrderByDescending(g => g.Panels.Count == 0 ? 0 : 1).FirstOrDefault();
        if (target == null)
        {
            _root = new DockGroup { Panels = { id } };
        }
        else
        {
            target.Panels.Add(id);
            target.Active = target.Panels.Count - 1;
        }
        Rebuild();
        Changed();
    }

    public void Close(string id)
    {
        if (_floats.Remove(id, out var window))
        {
            window.Detaching = true;
            window.Close();
            Detach(_panels[id].Content);
            Changed();
            return;
        }
        if (_root == null || FindGroup(_root, id) is not { } g) return;
        g.Panels.Remove(id);
        g.Active = Math.Clamp(g.Active, 0, Math.Max(0, g.Panels.Count - 1));
        if (_maximized == g && g.Panels.Count == 0) _maximized = null;
        Normalize();
        Rebuild();
        Changed();
    }

    /// <summary>Shows a panel: brings its tab to the front (or its floating window).</summary>
    public void Activate(string id)
    {
        if (_floats.TryGetValue(id, out var window)) { window.Activate(); return; }
        if (_root == null || FindGroup(_root, id) is not { } g) return;
        g.Active = g.Panels.IndexOf(id);
        _focused = g;
        Rebuild();
    }

    /// <summary>Updates tab titles (e.g. "Effect Controls" shows the selected layer).</summary>
    public void RefreshTitles()
    {
        foreach (var v in _views)
            foreach (var (id, title, _) in v.Tabs)
                title.Text = _panels[id].Title();
        foreach (var (id, window) in _floats) window.Title = _panels[id].Title();
    }

    // ================================================================ layouts

    public void SetLayout(DockNode root)
    {
        foreach (var id in _floats.Keys.ToList()) Close(id);
        _root = root;
        _maximized = null;
        // Panels that aren't registered are dropped; each panel appears once.
        var seen = new HashSet<string>();
        foreach (var g in Groups(_root))
            g.Panels = g.Panels.Where(p => _panels.ContainsKey(p) && seen.Add(p)).ToList();
        Normalize();
        Rebuild();
        Changed();
    }

    public DockState Save()
    {
        CaptureSizes();
        return new DockState
        {
            Root = _root == null ? null : DockState.From(_root),
            Floats = _floats.Select(f => new DockState.Float { Panel = f.Key, Left = f.Value.Left, Top = f.Value.Top, Width = f.Value.Width, Height = f.Value.Height })
                .Concat(_pendingFloats).ToList(),
        };
    }

    public void Load(DockState state)
    {
        SetLayout(state.Root == null ? new DockGroup() : DockState.To(state.Root));
        _pendingFloats.Clear();
        _pendingFloats.AddRange(state.Floats.Where(f => _panels.ContainsKey(f.Panel) && !IsOpen(f.Panel)));
        if (IsLoaded) RestoreFloats();
    }

    // Floating panels need their owner window to exist, so they open once the host is on screen.
    readonly List<DockState.Float> _pendingFloats = new();

    void RestoreFloats()
    {
        var pending = _pendingFloats.ToList();
        _pendingFloats.Clear();
        foreach (var f in pending.Where(f => !IsOpen(f.Panel)))
            FloatPanel(f.Panel, new Rect(f.Left, f.Top, Math.Max(200, f.Width), Math.Max(150, f.Height)));
    }

    public void ToggleMaximize(DockGroup? group = null)
    {
        if (_maximized != null) _maximized = null;
        else _maximized = group ?? GroupUnderMouse() ?? _focused;
        Rebuild();
    }

    public bool IsMaximized => _maximized != null;

    /// <summary>
    /// Docks a panel next to another, like dropping its tab there: side "center" (as a tab), "left", "right",
    /// "top" or "bottom"; with <paramref name="besidePanel"/> null the side is the window's edge.
    /// </summary>
    public void MovePanel(string id, string? besidePanel, string side)
    {
        if (!_panels.ContainsKey(id)) return;
        if (_floats.Remove(id, out var window)) { window.Detaching = true; window.Close(); Detach(_panels[id].Content); }
        var group = besidePanel != null && _root != null ? FindGroup(_root, besidePanel) : null;
        if (besidePanel != null && group == null) return;
        var source = _root != null ? FindGroup(_root, id) : null;
        if (source != null && source == group && (side == "center" || source.Panels.Count == 1)) return;
        DockPanelAt(id, new Target(group, side, Rect.Empty));
    }

    public DockGroup? GroupUnderMouse()
    {
        var p = Mouse.GetPosition(this);
        return _views.FirstOrDefault(v => BoundsOf(v.Frame).Contains(p))?.Group;
    }

    // ================================================================ building the visual tree

    void Rebuild()
    {
        CaptureSizes();
        foreach (var p in _panels.Values)
            if (!_floats.ContainsKey(p.Id)) Detach(p.Content);
        _content.Children.Clear();
        _views.Clear();
        if (_root == null) return;
        var node = _maximized != null && Contains(_root, _maximized) ? _maximized : _root;
        if (node != _maximized) _maximized = null;
        _content.Children.Add(Build(node));
    }

    UIElement Build(DockNode node) => node switch
    {
        DockSplit s => BuildSplit(s),
        DockGroup g => BuildGroup(g),
        _ => new Grid(),
    };

    UIElement BuildSplit(DockSplit split)
    {
        var grid = new Grid();
        var index = 0;
        foreach (var child in split.Children)
        {
            if (index > 0)
            {
                var splitter = new GridSplitter
                {
                    Background = GapBrush, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                    ResizeDirection = split.Horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows,
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                };
                splitter.DragCompleted += (_, _) => { CaptureSizes(); Changed(); };
                AddCell(grid, split.Horizontal, splitter, new GridLength(4), index++);
            }
            var element = Build(child);
            if (element is FrameworkElement fe) fe.Tag = child;
            AddCell(grid, split.Horizontal, element, new GridLength(Math.Max(0.02, child.Size), GridUnitType.Star), index++);
        }
        return grid;
    }

    static void AddCell(Grid grid, bool horizontal, UIElement element, GridLength length, int index)
    {
        if (horizontal)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = length, MinWidth = length.IsStar ? 120 : 0 });
            Grid.SetColumn(element, index);
        }
        else
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = length, MinHeight = length.IsStar ? 90 : 0 });
            Grid.SetRow(element, index);
        }
        grid.Children.Add(element);
    }

    /// <summary>Reads the splits' current sizes back into the model (after the user drags a divider).</summary>
    void CaptureSizes()
    {
        foreach (var grid in Descendants<Grid>(_content))
            foreach (UIElement child in grid.Children)
                if (child is FrameworkElement { Tag: DockNode node } fe && fe.IsLoaded && fe.ActualWidth > 0)
                {
                    var horizontal = grid.ColumnDefinitions.Count > 1;
                    node.Size = horizontal ? fe.ActualWidth : fe.ActualHeight;
                }
    }

    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            if (child is Border or Grid or DockPanel or Decorator)
                foreach (var d in Descendants<T>(child)) yield return d;
        }
    }

    UIElement BuildGroup(DockGroup group)
    {
        group.Active = Math.Clamp(group.Active, 0, Math.Max(0, group.Panels.Count - 1));
        var frame = new Border
        {
            Background = PanelBrush, CornerRadius = new CornerRadius(4), Margin = new Thickness(2),
            BorderThickness = new Thickness(1), BorderBrush = group == _focused ? BlueBrush : Brushes.Transparent,
        };
        var view = new GroupView { Group = group, Frame = frame };
        var dock = new DockPanel();

        // Tab row: tabs on the left, the panel menu (≡) on the right.
        var header = new DockPanel { Height = 30, Margin = new Thickness(4, 0, 6, 0), Background = Brushes.Transparent };
        var menu = new Button
        {
            Content = "≡", FontSize = 15, Foreground = DimBrush, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 0, 2, 0), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, Focusable = false,
            Template = PlainButton(),
            ToolTip = "Panel menu",
        };
        menu.Click += (_, _) => ShowPanelMenu(menu, group);
        DockPanel.SetDock(menu, Dock.Right);
        header.Children.Add(menu);
        var tabs = new StackPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i < group.Panels.Count; i++)
        {
            var id = group.Panels[i];
            var active = i == group.Active;
            var title = new TextBlock { Text = _panels[id].Title(), Foreground = active ? BrightBrush : DimBrush, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
            var tab = new Border
            {
                Child = title, Padding = new Thickness(8, 0, 8, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand,
                BorderThickness = new Thickness(0, 0, 0, 2), BorderBrush = active ? (group == _focused ? BlueBrush : DimBrush) : Brushes.Transparent,
                ToolTip = "Drag to dock elsewhere, or out of the window to float. Double-click to maximize.",
            };
            tab.MouseLeftButtonDown += (_, e) => Tab_MouseDown(group, id, e);
            tabs.Children.Add(tab);
            view.Tabs.Add((id, title, tab));
        }
        header.Children.Add(tabs);
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);

        if (group.Panels.Count > 0)
        {
            var content = _panels[group.Panels[group.Active]].Content;
            Detach(content);
            dock.Children.Add(content);
        }
        frame.Child = dock;
        frame.PreviewMouseDown += (_, _) => Focus(group);
        _views.Add(view);
        return frame;
    }

    static ControlTemplate PlainButton()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        template.VisualTree = border;
        return template;
    }

    void Focus(DockGroup group)
    {
        if (_focused == group) return;
        _focused = group;
        foreach (var v in _views)
        {
            v.Frame.BorderBrush = v.Group == group ? BlueBrush : Brushes.Transparent;
            foreach (var (id, _, tab) in v.Tabs)
                if (v.Group.Panels.IndexOf(id) == v.Group.Active)
                    tab.BorderBrush = v.Group == group ? BlueBrush : DimBrush;
        }
    }

    void ShowPanelMenu(Button anchor, DockGroup group)
    {
        if (group.Panels.Count == 0) return;
        var id = group.Panels[group.Active];
        var title = _panels[id].Title();
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add($"Close Panel", () => Close(id));
        Add($"Undock Panel", () =>
        {
            var b = BoundsOf(anchor);
            var screen = PointToScreen(new Point(b.X - 300, b.Bottom + 10));
            Float(id, screen);
        });
        Add("Close Other Panels in Group", () => { foreach (var other in group.Panels.Where(p => p != id).ToList()) Close(other); }, group.Panels.Count > 1);
        menu.Items.Add(new Separator());
        Add(_maximized != null ? "Restore Panel Size" : "Maximize Panel", () => ToggleMaximize(group));
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
        _ = title;
    }

    // ================================================================ dragging tabs

    void Tab_MouseDown(DockGroup group, string id, MouseButtonEventArgs e)
    {
        Focus(group);
        if (e.ClickCount == 2)
        {
            group.Active = group.Panels.IndexOf(id);
            ToggleMaximize(group);
            e.Handled = true;
            return;
        }
        _pendingPanel = id;
        _pendingGroup = group;
        _pendingStart = e.GetPosition(this);
        _dragging = false;
        CaptureMouse();
        e.Handled = true;
    }

    void Host_MouseMove(object sender, MouseEventArgs e)
    {
        if (_pendingPanel == null) return;
        var p = e.GetPosition(this);
        if (!_dragging)
        {
            if ((p - _pendingStart).Length < 6) return;
            _dragging = true;
            _ghost = new Border
            {
                Background = Frozen(Color.FromArgb(0xE0, 0x2B, 0x2B, 0x2B)), BorderBrush = BlueBrush, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 10, 4),
                Child = new TextBlock { Text = _panels[_pendingPanel].Title(), Foreground = BrightBrush },
            };
        }
        ShowTarget(HitTarget(p), p);
    }

    void Host_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingPanel == null) return;
        var id = _pendingPanel;
        var group = _pendingGroup;
        var dragging = _dragging;
        var p = e.GetPosition(this);
        CancelDrag();
        if (!dragging)
        {
            // A click: bring the tab to the front.
            if (group != null && group.Panels.IndexOf(id) is var i and >= 0 && i != group.Active)
            {
                group.Active = i;
                Rebuild();
                Changed();
            }
            return;
        }
        DropPanel(id, HitTarget(p), PointToScreen(p));
    }

    void CancelDrag()
    {
        _pendingPanel = null;
        _pendingGroup = null;
        _dragging = false;
        _overlay.Children.Clear();
        _ghost = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    Rect BoundsOf(FrameworkElement element)
    {
        try { return element.TransformToAncestor(this).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight)); }
        catch (InvalidOperationException) { return Rect.Empty; }
    }

    Target HitTarget(Point p)
    {
        var all = new Rect(0, 0, ActualWidth, ActualHeight);
        if (!all.Contains(p)) return new Target(null, "float", Rect.Empty);
        const double edge = 22;
        if (_maximized == null)
        {
            if (p.X < edge) return new Target(null, "left", new Rect(0, 0, all.Width * 0.25, all.Height));
            if (p.X > all.Width - edge) return new Target(null, "right", new Rect(all.Width * 0.75, 0, all.Width * 0.25, all.Height));
            if (p.Y < edge) return new Target(null, "top", new Rect(0, 0, all.Width, all.Height * 0.3));
            if (p.Y > all.Height - edge) return new Target(null, "bottom", new Rect(0, all.Height * 0.7, all.Width, all.Height * 0.3));
        }
        foreach (var v in _views)
        {
            var b = BoundsOf(v.Frame);
            if (!b.Contains(p)) continue;
            if (p.Y < b.Y + 30) return new Target(v.Group, "center", b); // over the tab row: add as a tab
            var rx = (p.X - b.X) / b.Width;
            var ry = (p.Y - b.Y) / b.Height;
            var side = Math.Min(Math.Min(rx, 1 - rx), Math.Min(ry, 1 - ry)) > 0.28 ? "center"
                : new[] { (rx, "left"), (1 - rx, "right"), (ry, "top"), (1 - ry, "bottom") }.OrderBy(t => t.Item1).First().Item2;
            var h = side switch
            {
                "left" => new Rect(b.X, b.Y, b.Width / 2, b.Height),
                "right" => new Rect(b.X + b.Width / 2, b.Y, b.Width / 2, b.Height),
                "top" => new Rect(b.X, b.Y, b.Width, b.Height / 2),
                "bottom" => new Rect(b.X, b.Y + b.Height / 2, b.Width, b.Height / 2),
                _ => b,
            };
            return new Target(v.Group, side, h);
        }
        return new Target(null, "none", Rect.Empty);
    }

    void ShowTarget(Target target, Point p)
    {
        _overlay.Children.Clear();
        if (!target.Highlight.IsEmpty)
        {
            var zone = new Border
            {
                Width = Math.Max(0, target.Highlight.Width - 4), Height = Math.Max(0, target.Highlight.Height - 4),
                Background = DropFill, BorderBrush = BlueBrush, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4),
            };
            Canvas.SetLeft(zone, target.Highlight.X + 2);
            Canvas.SetTop(zone, target.Highlight.Y + 2);
            _overlay.Children.Add(zone);
        }
        if (_ghost != null)
        {
            Canvas.SetLeft(_ghost, p.X + 12);
            Canvas.SetTop(_ghost, p.Y + 12);
            _overlay.Children.Add(_ghost);
        }
    }

    /// <summary>Docks a panel where it was dropped (a tab, a split, a window edge), or floats it.</summary>
    void DropPanel(string id, Target target, Point screen)
    {
        if (target.Side == "none") return;
        if (target.Side == "float") { Float(id, screen); return; }
        var source = _root != null ? FindGroup(_root, id) : null;
        if (source != null && source == target.Group && (target.Side == "center" || source.Panels.Count == 1)) return;
        DockPanelAt(id, target);
    }

    void DockPanelAt(string id, Target target)
    {
        if (_root != null && FindGroup(_root, id) is { } source)
        {
            source.Panels.Remove(id);
            source.Active = Math.Clamp(source.Active, 0, Math.Max(0, source.Panels.Count - 1));
        }
        var single = new DockGroup { Panels = { id } };
        if (target.Group == null)
        {
            // Window edge: a new column or row across everything.
            var horizontal = target.Side is "left" or "right";
            var old = _root ?? new DockGroup();
            old.Size = 3;
            single.Size = 1;
            _root = new DockSplit { Horizontal = horizontal, Children = target.Side is "left" or "top" ? new List<DockNode> { single, old } : new List<DockNode> { old, single } };
        }
        else if (target.Side == "center")
        {
            target.Group.Panels.Add(id);
            target.Group.Active = target.Group.Panels.Count - 1;
            single = target.Group;
        }
        else
        {
            var horizontal = target.Side is "left" or "right";
            var before = target.Side is "left" or "top";
            var parent = FindParent(_root!, target.Group);
            if (parent != null && parent.Horizontal == horizontal)
            {
                var at = parent.Children.IndexOf(target.Group);
                target.Group.Size /= 2;
                single.Size = target.Group.Size;
                parent.Children.Insert(before ? at : at + 1, single);
            }
            else
            {
                var split = new DockSplit { Horizontal = horizontal, Size = target.Group.Size };
                target.Group.Size = 1;
                single.Size = 1;
                split.Children.AddRange(before ? new DockNode[] { single, target.Group } : new DockNode[] { target.Group, single });
                if (parent == null) _root = split;
                else parent.Children[parent.Children.IndexOf(target.Group)] = split;
            }
        }
        _focused = single;
        _maximized = null;
        Normalize();
        Rebuild();
        Changed();
    }

    // ================================================================ floating panels

    void Float(string id, Point screen)
    {
        var info = _panels[id];
        var size = info.FloatSize;
        if (_root != null && FindGroup(_root, id) is { } source)
        {
            // Keep the size it had while docked.
            var view = _views.FirstOrDefault(v => v.Group == source);
            if (view != null && view.Frame.ActualWidth > 100) size = new Size(view.Frame.ActualWidth, view.Frame.ActualHeight);
            source.Panels.Remove(id);
            source.Active = Math.Clamp(source.Active, 0, Math.Max(0, source.Panels.Count - 1));
        }
        Normalize();
        Rebuild();
        var dpi = VisualTreeHelper.GetDpi(this);
        FloatPanel(id, new Rect(screen.X / dpi.DpiScaleX - 40, screen.Y / dpi.DpiScaleY - 14, size.Width, size.Height));
        Changed();
    }

    void FloatPanel(string id, Rect bounds)
    {
        var info = _panels[id];
        Detach(info.Content);
        var window = new FloatingPanel(this, id, info.Content)
        {
            Owner = Window.GetWindow(this), Left = bounds.X, Top = bounds.Y, Width = bounds.Width, Height = bounds.Height, Title = info.Title(),
        };
        _floats[id] = window;
        window.Show();
    }

    /// <summary>A floating panel is being moved: show where it would dock.</summary>
    internal void FloatMoving(string id)
    {
        var p = CursorInHost();
        var target = HitTarget(p);
        _overlay.Children.Clear();
        if (target.Side is not ("float" or "none")) ShowTarget(target, p);
    }

    /// <summary>A floating panel was let go: dock it if it's over a group or edge.</summary>
    internal void FloatDropped(string id)
    {
        _overlay.Children.Clear();
        var target = HitTarget(CursorInHost());
        if (target.Side is "float" or "none") { Changed(); return; }
        if (_floats.Remove(id, out var window))
        {
            window.Detaching = true;
            window.Close();
        }
        Detach(_panels[id].Content);
        DockPanelAt(id, target);
    }

    /// <summary>A floating panel's window was closed with its X: the panel closes (Window menu brings it back).</summary>
    internal void FloatClosed(string id)
    {
        if (_floats.Remove(id)) Changed();
    }

    /// <summary>"Dock Panel" from a floating panel's menu: back into the focused or largest group.</summary>
    internal void Redock(string id)
    {
        if (_floats.Remove(id, out var window))
        {
            window.Detaching = true;
            window.Close();
        }
        Detach(_panels[id].Content);
        Open(id);
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);

    Point CursorInHost()
    {
        GetCursorPos(out var c);
        try { return PointFromScreen(new Point(c.X, c.Y)); }
        catch (InvalidOperationException) { return new Point(-1, -1); }
    }

    // ================================================================ model helpers

    static IEnumerable<DockGroup> Groups(DockNode? node) => node switch
    {
        DockGroup g => new[] { g },
        DockSplit s => s.Children.SelectMany(Groups),
        _ => Enumerable.Empty<DockGroup>(),
    };

    static DockGroup? FindGroup(DockNode node, string id) => Groups(node).FirstOrDefault(g => g.Panels.Contains(id));

    static bool Contains(DockNode node, DockNode target) =>
        node == target || node is DockSplit s && s.Children.Any(c => Contains(c, target));

    static DockSplit? FindParent(DockNode node, DockNode target)
    {
        if (node is not DockSplit s) return null;
        if (s.Children.Contains(target)) return s;
        return s.Children.Select(c => FindParent(c, target)).FirstOrDefault(p => p != null);
    }

    /// <summary>Removes empty groups and splits with one child, and merges a split into a parent of the same direction.</summary>
    void Normalize()
    {
        DockNode? Clean(DockNode node)
        {
            if (node is DockGroup g) return g.Panels.Count > 0 ? g : null;
            var s = (DockSplit)node;
            var kids = new List<DockNode>();
            foreach (var child in s.Children)
            {
                var c = Clean(child);
                if (c == null) continue;
                if (c is DockSplit cs && cs.Horizontal == s.Horizontal)
                {
                    // Same direction: lift its children, sharing its weight.
                    var total = cs.Children.Sum(k => k.Size);
                    foreach (var k in cs.Children) { k.Size = cs.Size * k.Size / (total <= 0 ? 1 : total); kids.Add(k); }
                }
                else kids.Add(c);
            }
            if (kids.Count == 0) return null;
            if (kids.Count == 1) { kids[0].Size = s.Size; return kids[0]; }
            s.Children = kids;
            return s;
        }
        _root = _root == null ? null : Clean(_root);
        if (_focused != null && (_root == null || !Contains(_root, _focused))) _focused = null;
    }

    void Changed() => LayoutChanged?.Invoke(this, EventArgs.Empty);

    static void Detach(FrameworkElement element)
    {
        switch (element.Parent)
        {
            case Panel p: p.Children.Remove(element); break;
            case Decorator d: d.Child = null; break;
            case ContentControl c: c.Content = null; break;
        }
    }
}

/// <summary>A panel in its own window, like an undocked After Effects panel. Drag its tab row to move it; let go over a panel group to dock it.</summary>
public sealed class FloatingPanel : Window
{
    readonly DockHost _host;
    readonly string _id;
    internal bool Detaching;

    public FloatingPanel(DockHost host, string id, FrameworkElement content)
    {
        _host = host;
        _id = id;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12));
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
        BorderThickness = new Thickness(1);
        FontFamily = new FontFamily("Adobe Clean, Segoe UI");
        FontSize = 12;
        Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xC9, 0xC9));
        UseLayoutRounding = true;

        var frame = new Border { Background = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x23)), CornerRadius = new CornerRadius(4), Margin = new Thickness(2) };
        var dock = new DockPanel();
        var header = new DockPanel { Height = 30, Background = Brushes.Transparent, Margin = new Thickness(4, 0, 6, 0), Cursor = Cursors.SizeAll };
        var close = new Button { Content = "✕", Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.Gray, Padding = new Thickness(6, 0, 4, 0), Cursor = Cursors.Hand, ToolTip = "Close panel" };
        close.Click += (_, _) => Close();
        var menu = new Button { Content = "≡", FontSize = 15, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Brushes.Gray, Padding = new Thickness(6, 0, 2, 0), Cursor = Cursors.Hand, ToolTip = "Panel menu" };
        menu.Click += (_, _) =>
        {
            var cm = new ContextMenu { PlacementTarget = menu, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var dockItem = new MenuItem { Header = "Dock Panel" };
            dockItem.Click += (_, _) => _host.Redock(_id);
            var closeItem = new MenuItem { Header = "Close Panel" };
            closeItem.Click += (_, _) => Close();
            cm.Items.Add(dockItem);
            cm.Items.Add(closeItem);
            menu.ContextMenu = cm;
            cm.IsOpen = true;
        };
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(menu, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(menu);
        var title = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xEB, 0xEB, 0xEB)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Title)) { Source = this });
        header.Children.Add(title);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { _host.Redock(_id); return; }
            LocationChanged += Moving;
            try { DragMove(); }
            finally { LocationChanged -= Moving; }
            _host.FloatDropped(_id);
        };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(content);
        frame.Child = dock;
        Content = frame;
        Closed += (_, _) =>
        {
            dock.Children.Remove(content);
            if (!Detaching) _host.FloatClosed(_id);
        };
    }

    void Moving(object? sender, EventArgs e) => _host.FloatMoving(_id);
}
