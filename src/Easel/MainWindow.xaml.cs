using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Easel.Core;
using Easel.IO;
using Easel.Tools;
using Easel.UI;

namespace Easel;

/// <summary>The editor: open documents, the active tool, colours, and the window chrome around them.</summary>
public partial class MainWindow : Window
{
    public static readonly string[] ToolOrder =
        ["move", "marquee", "ellipse", "lasso", "wand", "crop", "eyedropper", "brush", "eraser", "clone", "bucket", "gradient", "text", "shape", "hand", "zoom"];

    private const long MaxInactiveCacheBytes = 192L << 20;
    private const int MaxCachedInactiveDocs = 2;

    public readonly List<Doc> Docs = [];
    public Doc? Doc { get; private set; }
    public Tool Tool { get; private set; } = null!;
    public TransformSession? Transform;
    public Rgb Fg = Rgb.Black, Bg = Rgb.White;
    /// <summary>Offset of the selection outline while its pixels are being dragged.</summary>
    public PointD? SelOffset;
    public Pt? Hover;
    /// <summary>Device pixels per layout unit; overlay sizes are multiplied by it.</summary>
    public double Ui => View.Scale;

    private readonly Dictionary<string, Tool> _tools = [];
    private readonly Dictionary<string, ToggleButton> _toolButtons = [];
    private readonly List<(Opt Opt, TextBlock Block)> _infoBlocks = [];
    private readonly List<Doc> _docMru = [];
    private readonly List<TabSlot> _tabSlots = [];
    private readonly SolidColorBrush _fgBrush = new(Colors.Black);
    private readonly SolidColorBrush _bgBrush = new(Colors.White);
    private Rgb _lastFg = new(1, 1, 1), _lastBg = new(1, 1, 1);
    private RangeRow? _sizeRow;
    private string? _prevToolId;
    private bool _dragHasFiles;
    private bool _lastDropOverViewport;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };

    private sealed class TabSlot
    {
        public required Border Root;
        public required TextBlock Label;
        public Doc? Doc;
    }

    public sealed class PreloadedFile
    {
        public required string Path;
        public Doc? Project;
        public Surface? Image;
        public string? Error;
    }

    public MainWindow()
    {
        InitializeComponent();
        Native.DarkTitleBar(this);
        WelcomeTitle.Text = AppInfo.Name;
        FgSwatch.Background = _fgBrush;
        BgSwatch.Background = _bgBrush;
        foreach (Tool t in new Tool[]
                 {
                     new MoveTool(), new MarqueeTool(false), new MarqueeTool(true), new LassoTool(), new WandTool(), new CropTool(),
                     new EyedropperTool(), new BrushTool(), new EraserTool(), new CloneTool(), new BucketTool(), new GradientTool(),
                     new TextTool(), new ShapeTool(), new HandTool(), new ZoomTool(), new TransformTool(),
                 })
            _tools[t.Id] = t;

        InitCommands();
        BuildMenus();
        BuildStudioActions();
        BuildToolbar();
        InitPanels();
        InitView();
        BuildWelcome();
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBox.Visibility = Visibility.Collapsed; };
        SetTool("brush");
        UpdateColors();
        UpdateUI();
    }

    /* ---------- documents ---------- */

    private void OnDocSizeChanged(Doc d)
    {
        if (d == Doc) FitView(true);
        else FitDoc(d, true);
    }

    private void AttachDoc(Doc doc)
    {
        doc.Changed += OnDocChanged;
        doc.SizeChanged += OnDocSizeChanged;
        Docs.Add(doc);
        FitDoc(doc, true);
    }

    public void AddDoc(Doc doc)
    {
        AttachDoc(doc);
        SetActiveDoc(doc);
    }

    private void TrimInactiveDocCaches(Doc? active)
    {
        if (active != null)
        {
            _docMru.Remove(active);
            _docMru.Add(active);
        }
        int kept = 0;
        long bytes = 0;
        for (int i = _docMru.Count - 1; i >= 0; i--)
        {
            var d = _docMru[i];
            if (d == active) continue;
            long cb = d.CacheBytes;
            if (cb == 0) continue;
            if (kept >= MaxCachedInactiveDocs || bytes + cb > MaxInactiveCacheBytes)
            {
                d.ReleaseCaches();
            }
            else
            {
                kept++;
                bytes += cb;
            }
        }
    }

    public void SetActiveDoc(Doc? doc)
    {
        CancelTool();
        if (Transform != null) CancelTransform();
        Doc = doc;
        Hover = null;
        _lastCurX = _lastCurY = int.MinValue;
        TrimInactiveDocCaches(doc);
        SyncAntsTimer();
        UpdateUI();
        RequestRender();
    }

    public void CloseDoc(Doc? doc = null)
    {
        doc ??= Doc;
        if (doc == null) return;
        if (doc.Modified && !Dlg.Confirm(this, "Close", $"“{doc.Name}” has unsaved changes. Close it anyway?", "Close")) return;
        int i = Docs.IndexOf(doc);
        if (i < 0) return;
        if (Doc == doc) { CancelTool(); if (Transform != null) CancelTransform(); }
        doc.Changed -= OnDocChanged;
        doc.SizeChanged -= OnDocSizeChanged;
        Docs.RemoveAt(i);
        _docMru.Remove(doc);
        doc.ReleaseCaches();
        if (Doc == doc) SetActiveDoc(Docs.Count > 0 ? Docs[Math.Min(i, Docs.Count - 1)] : null);
        else UpdateTitleAndTabs();
    }

    private void OnDocChanged(Doc doc)
    {
        if (doc != Doc) { RenderTabs(); return; }
        SyncAntsTimer();
        UpdateUI();
        RequestRender();
    }

    internal void UpdateTitleAndTabs()
    {
        RenderTabs();
        UpdateWorkspace();
        Title = Doc == null ? AppInfo.Name : $"{Doc.Name}{(Doc.Modified ? " •" : "")} — {AppInfo.Name}";
    }

    public void UpdateUI()
    {
        RenderTabs();
        RenderLayers();
        RenderHistory();
        UpdateStatus();
        UpdateWorkspace();
        Title = Doc == null ? AppInfo.Name : $"{Doc.Name}{(Doc.Modified ? " •" : "")} — {AppInfo.Name}";
    }

    private void UpdateWorkspace()
    {
        Welcome.Visibility = Doc == null ? Visibility.Visible : Visibility.Collapsed;
        // Keep the viewport measured behind the start screen for the first document fit.
        Workspace.Visibility = Doc == null ? Visibility.Hidden : Visibility.Visible;
        FileActions.Visibility = Doc == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildStudioActions()
    {
        void SetCanvasMode(object sender, RoutedEventArgs e)
        {
            bool focused = CanvasOnly.IsChecked == true;
            ContextBar.Visibility = ToolTray.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;
            ShowPanels.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;
            FocusView();
        }
        CanvasOnly.Checked += SetCanvasMode;
        CanvasOnly.Unchecked += SetCanvasMode;

        Button ActionIcon(string icon, string title, string command)
        {
            string tip = DisplayShortcut.TryGetValue(command, out var key) ? $"{title} ({FormatShortcut(key)})" : title;
            var b = UiKit.IconButton(icon, tip, () => Run(command), 17);
            System.Windows.Automation.AutomationProperties.SetName(b, title);
            return b;
        }

        FileActions.Children.Insert(0, ActionIcon("file", "New image", "newDocument"));
        FileActions.Children.Insert(1, ActionIcon("folder", "Open", "open"));
        var export = UiKit.Button("Export…", () => Run("exportAs"), "BtnSmall");
        export.Focusable = false;
        export.Margin = new Thickness(8, 1, 4, 1);
        export.ToolTip = "Export an image (Ctrl+Shift+S)";
        FileActions.Children.Insert(2, export);
        HistoryActions.Children.Add(ActionIcon("undo", "Undo", "undo"));
        HistoryActions.Children.Add(ActionIcon("redo", "Redo", "redo"));
        ZoomActions.Children.Insert(0, ActionIcon("minus", "Zoom out", "zoomOut"));
        ZoomActions.Children.Add(ActionIcon("plus", "Zoom in", "zoomIn"));
        ZoomActions.Children.Add(ActionIcon("fit", "Fit image", "fitScreen"));

        TabStrip.PreviewMouseWheel += (_, e) =>
        {
            TabStrip.ScrollToHorizontalOffset(TabStrip.HorizontalOffset - e.Delta);
            e.Handled = true;
        };
    }

    private TabSlot CreateTabSlot()
    {
        var slot = new TabSlot
        {
            Label = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis,
            },
            Root = null!,
        };
        var close = UiKit.IconButton("close", "Close", () => { if (slot.Doc != null) CloseDoc(slot.Doc); }, 10);
        close.Margin = new Thickness(8, 0, 0, 0);
        close.Padding = new Thickness(4);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(Icons.Make("image", 15));
        slot.Label.Margin = new Thickness(8, 0, 0, 0);
        row.Children.Add(slot.Label);
        row.Children.Add(close);
        var tab = new Border { Child = row, Padding = new Thickness(12, 0, 6, 0), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 4, 0) };
        tab.MouseDown += (_, e) =>
        {
            if (slot.Doc is not { } d) return;
            if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; CloseDoc(d); }
            else if (e.ChangedButton == MouseButton.Left && d != Doc) SetActiveDoc(d);
        };
        slot.Root = tab;
        return slot;
    }

    private void RenderTabs()
    {
        int n = Docs.Count;
        while (_tabSlots.Count < n)
        {
            var slot = CreateTabSlot();
            _tabSlots.Add(slot);
            Tabs.Children.Add(slot.Root);
        }
        while (_tabSlots.Count > n)
        {
            int last = _tabSlots.Count - 1;
            Tabs.Children.RemoveAt(last);
            _tabSlots.RemoveAt(last);
        }
        var textBrush = UiKit.Brush("Text");
        var mutedBrush = UiKit.Brush("Muted");
        var selected = UiKit.Brush("Bg3");

        for (int i = 0; i < n; i++)
        {
            var d = Docs[i];
            var slot = _tabSlots[i];
            bool active = d == Doc;
            slot.Doc = d;
            string title = d.Modified ? d.Name + " •" : d.Name;
            if (slot.Label.Text != title) slot.Label.Text = title;
            slot.Label.Foreground = active ? textBrush : mutedBrush;
            if (active && slot.Root.Background != selected)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => slot.Root.BringIntoView());
            slot.Root.Background = active ? selected : Brushes.Transparent;
            slot.Root.ToolTip = $"{d.Name} — {d.Width} × {d.Height}{(d.ProjectPath != null ? "\n" + d.ProjectPath : "")}";
        }
    }

    /* ---------- tools ---------- */

    public Tool GetTool(string id) => _tools[id];

    private void BuildToolbar()
    {
        void Group(string name, params string[] ids)
        {
            var group = new StackPanel { Margin = new Thickness(6, 0, 6, 0) };
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var id in ids)
            {
                var t = _tools[id];
                var b = new ToggleButton
                {
                    Content = Icons.Make(t.Icon, 20), ToolTip = $"{t.Name} ({t.Hotkey})",
                    Style = UiKit.Style("StudioTool"),
                };
                ToolTipService.SetInitialShowDelay(b, 220);
                System.Windows.Automation.AutomationProperties.SetName(b, t.Name);
                b.Click += (_, _) => { SetTool(id); b.IsChecked = Tool == t; };
                _toolButtons[id] = b;
                tools.Children.Add(b);
            }
            group.Children.Add(tools);
            group.Children.Add(new TextBlock
            {
                Text = name, HorizontalAlignment = HorizontalAlignment.Center, FontSize = 11,
                Foreground = UiKit.Brush("StudioMuted"), Margin = new Thickness(0, 1, 0, 1),
            });
            ToolBar.Children.Add(group);
            ToolBar.Children.Add(new Border { Width = 1, Background = UiKit.Brush("Line"), Margin = new Thickness(0, 4, 0, 4) });
        }

        Group("Arrange", "move", "crop");
        Group("Select", "marquee", "ellipse", "lasso", "wand");
        Group("Paint", "eyedropper", "brush", "eraser", "clone", "bucket", "gradient");
        Group("Create", "text", "shape");
        Group("View", "hand", "zoom");

        // Keep every target reachable even with the dock open at the minimum window width.
        ViewportHost.SizeChanged += (_, e) =>
        {
            // Keep the same document point under the viewport centre when the chrome moves.
            if (e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0)
            {
                double dx = Math.Floor(e.NewSize.Width * Ui / 2) - Math.Floor(e.PreviousSize.Width * Ui / 2);
                double dy = Math.Floor(e.NewSize.Height * Ui / 2) - Math.Floor(e.PreviousSize.Height * Ui / 2);
                foreach (var d in Docs)
                {
                    d.View.X += dx;
                    d.View.Y += dy;
                }
            }
            if (!e.WidthChanged) return;
            SizeOptionTracks();
            double width = Math.Clamp(Math.Floor((e.NewSize.Width - 164) / _toolButtons.Count), 28, 40);
            foreach (var button in _toolButtons.Values) button.Width = width;
        };
        FgSwatch.MouseLeftButtonUp += (_, _) => EditColor(true);
        BgSwatch.MouseLeftButtonUp += (_, _) => EditColor(false);
        ColorButtons.Children.Add(UiKit.IconButton("swap", "Swap colours (X)", () => Run("swapColors"), 13));
        ColorButtons.Children.Add(UiKit.IconButton("reset", "Reset to black / white (D)", () => Run("resetColors"), 13));
    }

    public void SetTool(string id)
    {
        if (!_tools.TryGetValue(id, out var t)) return;
        if (Tool == t) return;
        var prev = Tool;
        bool hadVisual = prev != null && (prev.BrushCursor || prev.HasOverlay(this));
        if (prev != null) prev.Deactivate(this);
        // Any drag in progress belonged to the old tool.
        _dragging = false;
        SelOffset = null;
        Tool = t;
        t.Activate(this);
        foreach (var (key, b) in _toolButtons) b.IsChecked = key == id;
        BuildOptions();
        UpdateCursor();
        UpdateStatus();
        if (hadVisual || t.BrushCursor || t.HasOverlay(this) || !_lastCursorRect.IsEmpty)
            RequestRender();
    }

    public void CancelTool()
    {
        Tool?.Cancel(this);
        _dragging = false;
        SelOffset = null;
    }

    /// <summary>Commit or cancel any modal tool state (free transform, a half-finished drag) before a command runs.</summary>
    public void FinishTransient(string? cmd = null)
    {
        if (Transform != null)
        {
            // End a handle drag without throwing away the whole transform session.
            Transform.EndDrag();
            _dragging = false;
            if (cmd is "undo" or "redo") CancelTransform();
            else ApplyTransform();
        }
        else if (_dragging) CancelTool();
    }

    public void StartTransform()
    {
        var d = Doc;
        var l = d?.ActiveLayer;
        if (d == null || l == null || Transform != null) return;
        if (!l.Visible) { Toast("The active layer is hidden."); return; }
        var s = TransformSession.Create(d);
        if (s == null) { Toast("Nothing to transform — the layer or selection is empty."); return; }
        Transform = s;
        _prevToolId = Tool.Id;
        SetTool("transform");
    }

    public void ApplyTransform(bool restoreTool = true)
    {
        var s = Transform;
        if (s == null) return;
        Transform = null;
        s.Commit();
        if (restoreTool) SetTool(_prevToolId ?? "move");
    }

    public void CancelTransform()
    {
        var s = Transform;
        if (s == null) return;
        Transform = null;
        s.Cancel();
        SetTool(_prevToolId ?? "move");
    }

    private void AdjustBrushSize(int dir)
    {
        if (Tool.Find("size") is not { Kind: OptKind.Range } o) return;
        double s = o.Num;
        double step = s < 10 ? 1 : s < 50 ? 5 : s < 100 ? 10 : 25;
        double next = Math.Clamp(s + dir * step, o.Min, o.Max);
        if (next == s) return;
        o.Num = next;
        if (_sizeRow != null) _sizeRow.Value = next;
        else BuildOptions();
        if (Tool.BrushCursor && Hover != null) RequestRender();
    }

    /* ---------- options bar ---------- */

    private void SizeOptionTracks()
    {
        // Budget for three labelled ranges on paint tools. Longer tool forms can still scroll.
        double track = Math.Clamp(Math.Floor((ViewportHost.ActualWidth - 528) / 3), 44, 96);
        foreach (var child in OptionsBar.Children)
            if (child is RangeRow range) range.SetCompactWidth(track);
    }

    private void BuildOptions()
    {
        ActiveTool.Children.Clear();
        OptionsBar.Children.Clear();
        OptionScroll.ScrollToLeftEnd();
        _infoBlocks.Clear();
        _sizeRow = null;
        var t = Tool;
        var head = ActiveTool;
        head.Children.Add(new Border
        {
            Child = Icons.Make(t.Icon, 19), Background = UiKit.Brush("EditorSelection"),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(6),
        });
        head.Children.Add(new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        if (t.Options.Length == 0)
        {
            var hint = UiKit.Label(t.Hint);
            hint.Foreground = UiKit.Brush("StudioMuted");
            OptionsBar.Children.Add(hint);
        }

        foreach (var o in t.Options)
        {
            FrameworkElement? node = null;
            switch (o.Kind)
            {
                case OptKind.Range:
                {
                    var r = new RangeRow(o.Label, o.Min, o.Max, 1, o.Num, o.Unit, compact: true);
                    bool affectsCursor = t.BrushCursor && o.Id == "size";
                    if (o.Id == "size") _sizeRow = r;
                    r.Input += v => { o.Num = v; if (affectsCursor && Hover != null) RequestRender(); };
                    node = r;
                    break;
                }
                case OptKind.Check:
                    node = UiKit.Check(o.Label, o.On, v => o.On = v);
                    node.Margin = new Thickness(0, 0, 14, 0);
                    break;
                case OptKind.Select:
                {
                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
                    if (o.Label.Length > 0)
                    {
                        var l = UiKit.Label(o.Label);
                        l.Margin = new Thickness(0, 0, 7, 0);
                        sp.Children.Add(l);
                    }
                    var cb = UiKit.Select(o.Choices, o.Str, v => { o.Str = v; });
                    cb.MinWidth = 110;
                    cb.MaxWidth = 230;
                    cb.DropDownClosed += (_, _) => FocusView();
                    sp.Children.Add(cb);
                    node = sp;
                    break;
                }
                case OptKind.Segmented:
                {
                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0), ToolTip = o.Title.Length > 0 ? o.Title : null };
                    foreach (var (value, label) in o.Choices)
                    {
                        var b = new ToggleButton { Content = label, IsChecked = o.Str == value, Style = UiKit.Style("SegBtn") };
                        b.Click += (_, _) =>
                        {
                            o.Str = value;
                            foreach (ToggleButton x in sp.Children) x.IsChecked = x == b;
                        };
                        sp.Children.Add(b);
                    }
                    node = sp;
                    break;
                }
                case OptKind.Button:
                {
                    var b = UiKit.Button(o.Label, () => { o.Action?.Invoke(this); FocusView(); }, o.Primary ? "BtnSmallPrimary" : "BtnSmall");
                    b.Margin = new Thickness(0, 0, 8, 0);
                    b.Focusable = false;
                    node = b;
                    break;
                }
                case OptKind.Info:
                {
                    var tb = new TextBlock { Text = o.Text?.Invoke(this) ?? "", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0), MinWidth = 210 };
                    _infoBlocks.Add((o, tb));
                    node = tb;
                    break;
                }
                case OptKind.Sep:
                    node = new Border { Width = 1, Height = 20, Background = UiKit.Brush("Line"), Margin = new Thickness(0, 0, 14, 0) };
                    break;
            }
            if (node != null)
            {
                node.VerticalAlignment = VerticalAlignment.Center;
                OptionsBar.Children.Add(node);
            }
        }
        SizeOptionTracks();
    }

    /// <summary>Refresh read-only text in the options bar (the transform read-out).</summary>
    public void RefreshOptionInfo()
    {
        foreach (var (o, block) in _infoBlocks) block.Text = o.Text?.Invoke(this) ?? "";
    }

    private void FocusView()
    {
        if (!View.IsKeyboardFocused) View.Focus();
    }

    /* ---------- colours ---------- */

    private void EditColor(bool foreground)
    {
        Rgb original = foreground ? Fg : Bg;
        var dlg = new ColorDialog(this, foreground ? "Foreground Colour" : "Background Colour", original);
        void Apply(Rgb c)
        {
            if (foreground) Fg = c; else Bg = c;
            UpdateColors();
        }
        dlg.Changed = Apply;
        dlg.Cancelled = () => Apply(original);
        dlg.Run();
    }

    public void UpdateColors()
    {
        if (Fg != _lastFg)
        {
            _lastFg = Fg;
            _fgBrush.Color = Color.FromRgb(Fg.R, Fg.G, Fg.B);
            FgSwatch.ToolTip = $"Foreground colour {Fg.Hex}";
        }
        if (Bg != _lastBg)
        {
            _lastBg = Bg;
            _bgBrush.Color = Color.FromRgb(Bg.R, Bg.G, Bg.B);
            BgSwatch.ToolTip = $"Background colour {Bg.Hex}";
        }
    }

    /* ---------- status bar, toasts, cursor ---------- */

    private void UpdateStatus(Pt? p = null)
    {
        var d = Doc;
        string hint = Tool?.Hint ?? "";
        if (StatusHint.Text != hint) StatusHint.Text = hint;
        string size = d != null ? $"{d.Width} × {d.Height} px" : "";
        if (StatusSize.Text != size) StatusSize.Text = size;
        string zoom = d != null ? $"{Math.Round(d.View.Zoom * 1000) / 10}%" : "";
        if (StatusZoom.Text != zoom) StatusZoom.Text = zoom;
        if (p is { } q) UpdateCursorPos(q);
        else if (d == null && StatusPos.Text.Length > 0) { StatusPos.Text = ""; _lastCurX = _lastCurY = int.MinValue; }
    }

    public void SetInfo(string text)
    {
        if (StatusInfo.Text != text) StatusInfo.Text = text;
    }

    public void Toast(string message)
    {
        ToastText.Text = message;
        ToastBox.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void ReportError(Exception ex)
    {
        if (ex is OperationCanceledException) return;
        string msg = ex is OutOfMemoryException
            ? "Not enough memory for that. Try a smaller image or close other documents."
            : "Something went wrong: " + ex.Message;
        Toast(msg);
    }

    public void SetCursor(Cursor c)
    {
        if (!ReferenceEquals(View.Cursor, c)) View.Cursor = c;
    }

    private void UpdateCursor()
    {
        if (_panning != null) SetCursor(Cursors.ScrollAll);
        else if (_spaceDown) SetCursor(Cursors.Hand);
        else SetCursor(Tool?.Cursor ?? Cursors.Arrow);
    }

    /* ---------- welcome screen, drag and drop, closing ---------- */

    private void BuildWelcome()
    {
        void AddAction(string icon, string label, string shortcut, string command)
        {
            var row = new DockPanel { Width = 286 };
            var keys = UiKit.Label(shortcut);
            keys.Foreground = UiKit.Brush("StudioMuted");
            DockPanel.SetDock(keys, Dock.Right);
            row.Children.Add(keys);
            row.Children.Add(Icons.Make(icon, 20));
            row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(14, 0, 0, 0), FontSize = 15 });
            var button = new Button
            {
                Content = row, Style = UiKit.Style("Btn"), Background = UiKit.Brush("Bg1"),
                Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 8),
            };
            button.Click += (_, _) => Run(command);
            WelcomeButtons.Children.Add(button);
        }
        AddAction("folder", "Open image or project", "Ctrl+O", "open");
        AddAction("file", "New image", "Ctrl+N", "newDocument");
        SampleButton.Click += (_, _) => { AddDoc(MakeSampleDoc()); FocusView(); };
    }

    private static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    private bool OverViewport(DragEventArgs e)
    {
        var p = e.GetPosition(ViewportHost);
        return p.X >= 0 && p.Y >= 0 && p.X < ViewportHost.ActualWidth && p.Y < ViewportHost.ActualHeight;
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        _dragHasFiles = HasFiles(e);
        _lastDropOverViewport = false;
        base.OnDragEnter(e);
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        if (!_dragHasFiles)
        {
            // Layer rows handle their own drags; nothing else in the window accepts them.
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        // Dropping on the canvas adds layers; anywhere else (or with no document) opens new documents.
        bool over = Doc != null && OverViewport(e);
        if (DropHint.Visibility != Visibility.Visible || over != _lastDropOverViewport)
        {
            _lastDropOverViewport = over;
            DropText.Text = over ? "Drop to add as layers" : "Drop to open";
            DropHint.Visibility = Visibility.Visible;
        }
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        _dragHasFiles = false;
        base.OnDragLeave(e);
    }

    protected override void OnDrop(DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        _dragHasFiles = false;
        if (!HasFiles(e)) { base.OnDrop(e); return; }
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        bool asLayers = Doc != null && OverViewport(e);
        // Let the drag source (Explorer) go before any dialog or long decode.
        Dispatcher.BeginInvoke(() =>
        {
            Activate();
            OpenPaths(files, asLayers);
        });
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        int unsaved = Docs.Count(d => d.Modified);
        if (unsaved > 0)
        {
            string what = unsaved == 1 ? $"“{Docs.First(d => d.Modified).Name}” has unsaved changes." : $"{unsaved} documents have unsaved changes.";
            if (!Dlg.Confirm(this, $"Quit {AppInfo.Name}", what + " Quit anyway?", "Quit")) e.Cancel = true;
        }
        base.OnClosing(e);
    }

    /* ---------- opening files ---------- */

    /// <summary>Decode one or more files off the UI thread (used for cold-start preload and multi-file drops).</summary>
    public static PreloadedFile[] PreloadFiles(IReadOnlyList<string> paths)
    {
        var results = new PreloadedFile[paths.Count];
        void LoadOne(int i)
        {
            string path = paths[i];
            string file = Path.GetFileName(path);
            try
            {
                if (ImageIO.IsProject(path))
                    results[i] = new PreloadedFile { Path = path, Project = ProjectFile.Load(path) };
                else if (!ImageIO.IsImage(path))
                    results[i] = new PreloadedFile { Path = path, Error = $"Unsupported file: {file}" };
                else
                    results[i] = new PreloadedFile { Path = path, Image = ImageIO.Load(path) };
            }
            catch (Exception ex)
            {
                results[i] = new PreloadedFile { Path = path, Error = $"Could not open {file}: {(ex is OutOfMemoryException ? "not enough memory" : ex.Message)}" };
            }
        }
        if (paths.Count > 1)
            Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, LoadOne);
        else if (paths.Count == 1)
            LoadOne(0);
        return results;
    }

    internal async void ApplyPreloadedFiles(Task<PreloadedFile[]> preloadTask, bool asLayers)
    {
        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var items = await preloadTask;
            CommitLoadedFiles(items, asLayers);
        }
        finally { Mouse.OverrideCursor = old; }
    }

    /// <summary>Open files as new documents, or add images as layers to the current one.</summary>
    public void OpenPaths(IEnumerable<string> paths, bool asLayers)
    {
        var list = paths as IReadOnlyList<string> ?? paths.ToArray();
        if (list.Count == 0) return;

        // Filter out already-open project files before decoding.
        var toLoad = new List<string>(list.Count);
        Doc? activateExisting = null;
        foreach (string path in list)
        {
            if (ImageIO.IsProject(path))
            {
                var existing = Docs.FirstOrDefault(d => d.ProjectPath != null && string.Equals(Path.GetFullPath(d.ProjectPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
                if (existing != null) { activateExisting = existing; continue; }
            }
            toLoad.Add(path);
        }

        if (toLoad.Count == 0)
        {
            if (activateExisting != null) SetActiveDoc(activateExisting);
            return;
        }

        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var loaded = PreloadFiles(toLoad);
            CommitLoadedFiles(loaded, asLayers, activateExisting);
        }
        finally { Mouse.OverrideCursor = old; }
    }

    private void CommitLoadedFiles(PreloadedFile[] items, bool asLayers, Doc? fallbackActivate = null)
    {
        Doc? lastAddedDoc = fallbackActivate;
        int placedLayers = 0;
        RectI placedDirty = RectI.Empty;
        Core.Doc? layerTarget = asLayers ? Doc : null;

        foreach (var item in items)
        {
            if (item.Error != null) { Toast(item.Error); continue; }
            if (item.Project != null)
            {
                AttachDoc(item.Project);
                lastAddedDoc = item.Project;
            }
            else if (item.Image != null)
            {
                string file = Path.GetFileName(item.Path);
                if (layerTarget != null)
                {
                    if (placedLayers == 0) FinishTransient();
                    int x = (int)Math.Round((layerTarget.Width - item.Image.Width) / 2.0);
                    int y = (int)Math.Round((layerTarget.Height - item.Image.Height) / 2.0);
                    var layer = new Layer { Name = ImageIO.BaseName(file), Canvas = item.Image, X = x, Y = y };
                    layerTarget.InsertLayer(layer);
                    placedDirty = placedDirty.Union(layer.Rect);
                    placedLayers++;
                }
                else
                {
                    var doc = Core.Doc.FromSurface(item.Image, ImageIO.BaseName(file));
                    AttachDoc(doc);
                    lastAddedDoc = doc;
                }
            }
        }

        if (placedLayers > 0 && layerTarget != null)
        {
            layerTarget.Commit(placedLayers == 1 ? "Place Image" : "Place Images", dirty: placedDirty);
        }
        if (lastAddedDoc != null && lastAddedDoc != Doc)
        {
            SetActiveDoc(lastAddedDoc);
        }
    }
}
