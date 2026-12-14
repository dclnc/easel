using System.Buffers;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Easel.Core;
using Easel.UI;

namespace Easel;

/// <summary>Layers and history panels.</summary>
public partial class MainWindow
{
    private const int ThumbW = 44, ThumbH = 32;
    private const string LayerDragFormat = "EaselLayerId";

    private static readonly FontFamily GeorgiaFont = new("Georgia");
    private static readonly Brush RowActiveBrush = UiKit.Brush("EditorSelection");
    private static readonly SolidColorBrush RowHoverBrush = CreateFrozenBrush(Color.FromArgb(0x18, 0xff, 0xff, 0xff));
    private static readonly BitmapSource EmptyThumbBmp = CreateEmptyThumb();

    private readonly record struct ThumbKey(int X, int Y, int DocW, int DocH);
    private sealed class ThumbEntry(ThumbKey key, ImageSource img)
    {
        public ThumbKey Key = key;
        public ImageSource Image = img;
    }
    private static readonly ConditionalWeakTable<Surface, ThumbEntry> ThumbCache = new();

    private ComboBox _blendBox = null!;
    private RangeRow _opacityRow = null!;
    private bool _syncingPanel;
    private Point? _layerPress;
    private readonly List<LayerRowSlot> _layerSlots = [];
    private readonly List<HistoryRowSlot> _historySlots = [];
    private int _lastHistoryDocId = -1, _lastHistoryIndex = -1, _lastHistoryCount = -1;

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static BitmapSource CreateEmptyThumb()
    {
        var px = new uint[1];
        var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, px, 4);
        bmp.Freeze();
        return bmp;
    }

    private sealed class LayerRowSlot
    {
        public required Border Root;
        public required Button EyeBtn;
        public required FrameworkElement EyeIcon;
        public required Border ThumbOuter;
        public required Image ThumbImg;
        public required TextBlock NameBlock;
        public required Border TextBadge;
        public Core.Doc? Doc;
        public Layer? Layer;
        public bool IsActive;
        public bool WasVisible = true;
        public Surface? LastSurface;
        public ThumbKey LastThumbKey;
        public int ThumbGen;
    }

    private sealed class HistoryRowSlot
    {
        public required Border Marker;
        public required Border Root;
        public required TextBlock Label;
        public Core.Doc? Doc;
        public int Index;
        public bool IsCurrent;
    }

    private void InitPanels()
    {
        _blendBox = UiKit.Select(BlendModes.All.Select(b => (b.Css, b.Label)).ToArray(), "source-over", css =>
        {
            if (_syncingPanel || Doc is not { } d || d.ActiveLayer is not { } l) return;
            var mode = BlendModes.FromCss(css);
            if (mode == l.Blend) return;
            FinishTransient();
            l.Blend = mode;
            d.Commit("Blend Mode", dirty: l.Visible ? l.Rect : RectI.Empty);
        });
        _blendBox.DropDownClosed += (_, _) => FocusView();
        _blendBox.Margin = new Thickness(0, 0, 0, 4);
        LayerControls.Children.Add(_blendBox);

        _opacityRow = new RangeRow("Opacity", 0, 100, 1, 100, "%");
        _opacityRow.Input += v =>
        {
            if (Doc is not { } d || d.ActiveLayer is not { } l) return;
            l.Opacity = v / 100;
            d.Invalidate(l.Render != null ? d.Bounds : l.Rect);
            RequestRender();
        };
        _opacityRow.Committed += v =>
        {
            if (Doc is not { } d || d.ActiveLayer is not { } l) return;
            double next = v / 100;
            var before = d.HistoryIndex >= 0 ? Array.Find(d.History[d.HistoryIndex].Layers, s => s.Id == l.Id) : null;
            if (Transform != null)
            {
                if (before != null) l.Opacity = before.Opacity;
                FinishTransient();
                l = d.ActiveLayer;
                if (l == null) return;
                l.Opacity = next;
                before = d.HistoryIndex >= 0 ? Array.Find(d.History[d.HistoryIndex].Layers, s => s.Id == l.Id) : null;
            }
            // Only a real change earns a history state; live preview already invalidated l.Rect.
            if (before != null && Math.Abs(before.Opacity - l.Opacity) < 1e-9) return;
            d.Commit("Opacity", dirty: RectI.Empty);
        };
        LayerControls.Children.Add(_opacityRow);

        foreach (var (icon, tip, cmd) in new[]
                 {
                     ("newLayer", "New layer", "newLayer"), ("duplicate", "Duplicate layer", "duplicateLayer"),
                     ("up", "Bring forward", "layerUp"), ("down", "Send backward", "layerDown"),
                     ("merge", "Merge down", "mergeDown"), ("trash", "Delete layer", "deleteLayer"),
                 })
        {
            string shortcut = DisplayShortcut.TryGetValue(cmd, out var combo) ? $" ({FormatShortcut(combo)})" : "";
            var b = UiKit.IconButton(icon, tip + shortcut, () => Run(cmd));
            b.Margin = new Thickness(0, 0, 2, 0);
            b.Focusable = false;
            if (cmd == "newLayer") LayerHeader.Children.Add(b);
            else LayerButtons.Children.Add(b);
        }
    }

    /* ---------- layers (incremental in-place row reuse) ---------- */

    private LayerRowSlot CreateLayerRowSlot()
    {
        var eyeIcon = Icons.Make("eye", 15);
        var eye = new Button
        {
            Content = eyeIcon, Style = UiKit.Style("IconBtn"), Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var image = new Image { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var thumb = new Border
        {
            Width = ThumbW + 2, Height = ThumbH + 2, Margin = new Thickness(4, 0, 8, 0), BorderThickness = new Thickness(1),
            Background = UiKit.Brush("Bg0"),
            Child = new Border { Background = UiKit.Brush("Checker"), Child = image, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            ToolTip = "Ctrl+click to select this layer's pixels", VerticalAlignment = VerticalAlignment.Center,
        };
        var name = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var badge = new Border
        {
            Child = new TextBlock { Text = "T", FontFamily = GeorgiaFont, FontWeight = FontWeights.Bold, FontSize = 12 },
            Padding = new Thickness(5, 1, 5, 1), Margin = new Thickness(6, 0, 4, 0), CornerRadius = new CornerRadius(3),
            Background = UiKit.Brush("Bg3"), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Text layer — edit it with the Text tool",
            Visibility = Visibility.Collapsed,
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(eye);
        Grid.SetColumn(thumb, 1);
        grid.Children.Add(thumb);
        Grid.SetColumn(name, 2);
        grid.Children.Add(name);
        Grid.SetColumn(badge, 3);
        grid.Children.Add(badge);

        var row = new Border
        {
            Child = grid, Padding = new Thickness(4, 7, 6, 7), CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 1, 0, 1),
            BorderBrush = UiKit.Brush("BorderDark"), BorderThickness = new Thickness(0, 0, 0, 1), AllowDrop = true,
        };

        var slot = new LayerRowSlot
        {
            Root = row, EyeBtn = eye, EyeIcon = eyeIcon, ThumbOuter = thumb, ThumbImg = image,
            NameBlock = name, TextBadge = badge,
        };

        eye.Click += (_, _) =>
        {
            if (slot.Doc is not { } d || slot.Layer is not { } l) return;
            FinishTransient();
            l.Visible = !l.Visible;
            d.Commit(l.Visible ? "Show Layer" : "Hide Layer", dirty: l.Rect);
        };
        row.MouseEnter += (_, _) => { if (!slot.IsActive) row.Background = RowHoverBrush; };
        row.MouseLeave += (_, _) => { if (!slot.IsActive) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonDown += (_, e) =>
        {
            if (slot.Doc is not { } d || slot.Layer is not { } l) return;
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                _layerPress = null;
                SelectLayer(d, l);
                Dispatcher.BeginInvoke(() => Run("renameLayer"));
                return;
            }
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && thumb.IsMouseOver)
            {
                e.Handled = true;
                FinishTransient();
                SelectLayerPixels(d, l);
                return;
            }
            _layerPress = e.GetPosition(this);
            SelectLayer(d, l);
        };
        row.DragOver += (_, e) => OnLayerDrag(row, e, drop: false);
        row.Drop += (_, e) => OnLayerDrag(row, e, drop: true);
        row.DragLeave += (_, _) => ClearDropIndicator(row);
        return slot;
    }

    private void RenderLayers()
    {
        var d = Doc;
        bool has = d?.ActiveLayer != null;
        _blendBox.IsEnabled = _opacityRow.IsEnabled = has;
        LayerButtons.IsEnabled = d != null;
        if (d == null)
        {
            if (_layerSlots.Count > 0) { LayersList.Children.Clear(); _layerSlots.Clear(); }
            return;
        }
        _syncingPanel = true;
        if (d.ActiveLayer is { } al)
        {
            UiKit.SetValue(_blendBox, BlendModes.Css(al.Blend));
            _opacityRow.Value = Math.Round(al.Opacity * 100);
        }
        _syncingPanel = false;

        int n = d.Layers.Count;
        if (_layerSlots.Count != n) LayerCount.Text = n.ToString();
        while (_layerSlots.Count < n)
        {
            var slot = CreateLayerRowSlot();
            _layerSlots.Add(slot);
            LayersList.Children.Add(slot.Root);
        }
        while (_layerSlots.Count > n)
        {
            int last = _layerSlots.Count - 1;
            LayersList.Children.RemoveAt(last);
            _layerSlots.RemoveAt(last);
        }

        var textBrush = UiKit.Brush("Text");
        var mutedBrush = UiKit.Brush("Muted");
        var accent2 = UiKit.Brush("Accent2");
        var borderDark = UiKit.Brush("BorderDark");
        double fit = Math.Min((double)ThumbW / d.Width, (double)ThumbH / d.Height);
        double imgW = Math.Max(1, Math.Round(d.Width * fit));
        double imgH = Math.Max(1, Math.Round(d.Height * fit));

        // Top-most layer first.
        for (int rowIdx = 0; rowIdx < n; rowIdx++)
        {
            int layerIdx = n - 1 - rowIdx;
            var l = d.Layers[layerIdx];
            var slot = _layerSlots[rowIdx];
            bool active = layerIdx == d.ActiveIndex;

            slot.Doc = d;
            slot.Layer = l;
            slot.Root.Tag = l;
            slot.IsActive = active;
            slot.Root.Background = active ? RowActiveBrush : (slot.Root.IsMouseOver ? RowHoverBrush : Brushes.Transparent);
            slot.Root.BorderBrush = Brushes.Transparent;
            slot.Root.BorderThickness = new Thickness(0, 0, 0, 1);

            if (slot.WasVisible != l.Visible)
            {
                slot.WasVisible = l.Visible;
                Icons.Set(slot.EyeIcon, l.Visible ? "eye" : "eyeOff");
                slot.EyeBtn.ToolTip = l.Visible ? "Hide layer" : "Show layer";
                slot.EyeBtn.Opacity = l.Visible ? 1 : 0.45;
            }
            else if (slot.EyeBtn.ToolTip == null)
            {
                slot.EyeBtn.ToolTip = l.Visible ? "Hide layer" : "Show layer";
                slot.EyeBtn.Opacity = l.Visible ? 1 : 0.45;
            }

            if (slot.NameBlock.Text != l.Name) slot.NameBlock.Text = l.Name;
            slot.NameBlock.Foreground = l.Visible ? textBrush : mutedBrush;
            slot.TextBadge.Visibility = l.IsText ? Visibility.Visible : Visibility.Collapsed;
            slot.ThumbOuter.BorderBrush = active ? accent2 : borderDark;
            if (slot.ThumbImg.Width != imgW) slot.ThumbImg.Width = imgW;
            if (slot.ThumbImg.Height != imgH) slot.ThumbImg.Height = imgH;

            BindThumbnail(slot, d, l);
        }
    }

    private void SelectLayer(Core.Doc d, Layer l)
    {
        int i = d.Layers.IndexOf(l);
        if (i < 0 || i == d.ActiveIndex) return;
        FinishTransient();
        i = d.Layers.IndexOf(l);
        if (i < 0) return;
        d.ActiveIndex = i;
        // Changing ActiveIndex alters zero document pixels — only update the Layers panel!
        RenderLayers();
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (_layerPress is not { } start) return;
        if (e.LeftButton != MouseButtonState.Pressed) { _layerPress = null; return; }
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(p.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _layerPress = null;
        if (Doc?.ActiveLayer is not { } l) return;
        DragDrop.DoDragDrop(LayersList, new DataObject(LayerDragFormat, l.Id), DragDropEffects.Move);
        foreach (var slot in _layerSlots) ClearDropIndicator(slot.Root);
    }

    private static void ClearDropIndicator(Border row)
    {
        row.BorderBrush = Brushes.Transparent;
        row.BorderThickness = new Thickness(0, 0, 0, 1);
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        _layerPress = null;
    }

    private void OnLayerDrag(Border row, DragEventArgs e, bool drop)
    {
        if (!e.Data.GetDataPresent(LayerDragFormat)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.Move;
        bool upper = e.GetPosition(row).Y < row.ActualHeight / 2;
        if (!drop)
        {
            // An accent line shows where the layer will land.
            row.BorderBrush = UiKit.Brush("Accent2");
            row.BorderThickness = upper ? new Thickness(0, 2, 0, 0) : new Thickness(0, 0, 0, 2);
            return;
        }
        row.BorderThickness = new Thickness(0, 0, 0, 1);
        if (Doc is not { } d || row.Tag is not Layer target) return;
        FinishTransient();
        int id = (int)e.Data.GetData(LayerDragFormat);
        int from = d.Layers.FindIndex(x => x.Id == id), t = d.Layers.IndexOf(target);
        if (from < 0 || t < 0) return;
        // Rows run top-down, so "above this row" is a higher index.
        int to = upper ? t + 1 : t;
        if (from < to) to--;
        if (to == from) return;
        var moving = d.Layers[from];
        d.Layers.RemoveAt(from);
        d.Layers.Insert(to, moving);
        d.ActiveIndex = to;
        d.Commit("Reorder Layers", dirty: moving.Visible ? moving.Rect : RectI.Empty);
    }

    /// <summary>
    /// Exact struct-keyed thumbnail with clamped layer-rect sampling and async background rendering
    /// so opening multi-layer projects or committing strokes never stalls the UI thread.
    /// </summary>
    private void BindThumbnail(LayerRowSlot slot, Core.Doc d, Layer l)
    {
        var s = l.Canvas;
        var key = new ThumbKey(l.X, l.Y, d.Width, d.Height);
        if (ReferenceEquals(slot.LastSurface, s) && slot.LastThumbKey == key && slot.ThumbImg.Source != null)
            return;

        slot.LastSurface = s;
        slot.LastThumbKey = key;

        if (ReferenceEquals(s, Layer.EmptySurface))
        {
            slot.ThumbImg.Source = EmptyThumbBmp;
            return;
        }

        if (ThumbCache.TryGetValue(s, out var cached) && cached.Key == key)
        {
            slot.ThumbImg.Source = cached.Image;
            return;
        }

        // Small layers render synchronously in <0.1 ms; large surfaces render off the UI thread.
        if (s.Width * s.Height <= 65536)
        {
            var bmp = ComputeThumbnail(s, key);
            ThumbCache.AddOrUpdate(s, new ThumbEntry(key, bmp));
            slot.ThumbImg.Source = bmp;
            return;
        }

        int gen = ++slot.ThumbGen;
        Task.Run(() =>
        {
            var bmp = ComputeThumbnail(s, key);
            ThumbCache.AddOrUpdate(s, new ThumbEntry(key, bmp));
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (slot.ThumbGen == gen && ReferenceEquals(slot.LastSurface, s) && slot.LastThumbKey == key)
                    slot.ThumbImg.Source = bmp;
            });
        });
    }

    private static unsafe BitmapSource ComputeThumbnail(Surface s, ThumbKey key)
    {
        const int ss = 2, grid = 3; // 2× for high-DPI displays, 3×3 samples per thumbnail pixel
        int dw = key.DocW, dh = key.DocH, lx = key.X, ly = key.Y, sw = s.Width, sh = s.Height;
        double scale = Math.Min((double)ThumbW * ss / dw, (double)ThumbH * ss / dh);
        int tw = Math.Max(1, (int)Math.Round(dw * scale)), th = Math.Max(1, (int)Math.Round(dh * scale));
        int len = tw * th;
        uint[] px = ArrayPool<uint>.Shared.Rent(len);
        try
        {
            px.AsSpan(0, len).Clear();
            double fx = (double)dw / tw, fy = (double)dh / th;
            // Clamp thumbnail iteration strictly to l.Rect projected into thumbnail space!
            int tx0 = Math.Clamp((int)Math.Floor(lx / fx), 0, tw);
            int ty0 = Math.Clamp((int)Math.Floor(ly / fy), 0, th);
            int tx1 = Math.Clamp((int)Math.Ceiling((lx + sw) / fx), 0, tw);
            int ty1 = Math.Clamp((int)Math.Ceiling((ly + sh) / fy), 0, th);
            const uint n = grid * grid;
            for (int y = ty0; y < ty1; y++)
            {
                int rowOff = y * tw;
                for (int x = tx0; x < tx1; x++)
                {
                    uint a = 0, r = 0, g = 0, b = 0;
                    for (int j = 0; j < grid; j++)
                    {
                        int py = (int)((y + (j + 0.5) / grid) * fy) - ly;
                        if ((uint)py >= (uint)sh) continue;
                        uint* rowPtr = s.Row(py);
                        for (int i = 0; i < grid; i++)
                        {
                            int pxl = (int)((x + (i + 0.5) / grid) * fx) - lx;
                            if ((uint)pxl >= (uint)sw) continue;
                            uint p = rowPtr[pxl];
                            a += p >> 24;
                            r += (p >> 16) & 255;
                            g += (p >> 8) & 255;
                            b += p & 255;
                        }
                    }
                    px[rowOff + x] = ((a + n / 2) / n << 24) | ((r + n / 2) / n << 16) | ((g + n / 2) / n << 8) | ((b + n / 2) / n);
                }
            }
            var bmp = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Pbgra32, null, px, tw * 4);
            bmp.Freeze();
            return bmp;
        }
        finally { ArrayPool<uint>.Shared.Return(px); }
    }

    /* ---------- history (incremental in-place row reuse) ---------- */

    private HistoryRowSlot CreateHistoryRowSlot()
    {
        var label = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var marker = new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5),
            BorderBrush = UiKit.Brush("Muted"), BorderThickness = new Thickness(1), Background = UiKit.Brush("Bg1") };
        var track = new Grid { Width = 30, Margin = new Thickness(0, 0, 6, 0) };
        track.Children.Add(new Border { Width = 1, Background = UiKit.Brush("Line") });
        track.Children.Add(marker);
        var content = new DockPanel();
        content.Children.Add(track);
        label.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(label);
        var row = new Border { Height = 32, Child = content, CornerRadius = new CornerRadius(6) };
        var slot = new HistoryRowSlot { Root = row, Label = label, Marker = marker };
        row.MouseEnter += (_, _) => { if (!slot.IsCurrent) row.Background = RowHoverBrush; };
        row.MouseLeave += (_, _) => { if (!slot.IsCurrent) row.Background = Brushes.Transparent; };
        row.MouseLeftButtonDown += (_, _) =>
        {
            if (slot.Doc is not { } d || Doc != d) return;
            CancelTool();
            if (Transform != null) CancelTransform();
            d.JumpTo(slot.Index);
        };
        return slot;
    }

    private void RenderHistory()
    {
        var d = Doc;
        if (d == null)
        {
            if (_historySlots.Count > 0) { HistoryList.Children.Clear(); _historySlots.Clear(); }
            _lastHistoryDocId = -1;
            _lastHistoryIndex = -1;
            _lastHistoryCount = -1;
            return;
        }

        int n = d.History.Count;
        while (_historySlots.Count < n)
        {
            var slot = CreateHistoryRowSlot();
            _historySlots.Add(slot);
            HistoryList.Children.Add(slot.Root);
        }
        while (_historySlots.Count > n)
        {
            int last = _historySlots.Count - 1;
            HistoryList.Children.RemoveAt(last);
            _historySlots.RemoveAt(last);
        }

        Border? current = null;
        for (int i = 0; i < n; i++)
        {
            var slot = _historySlots[i];
            bool isCurrent = i == d.HistoryIndex;
            bool future = i > d.HistoryIndex;
            slot.Doc = d;
            slot.Index = i;
            slot.IsCurrent = isCurrent;
            slot.Marker.Background = isCurrent ? UiKit.Brush("EditorHighlight") : UiKit.Brush("Bg1");
            slot.Marker.BorderBrush = isCurrent ? UiKit.Brush("EditorHighlight") : UiKit.Brush("Muted");
            string lbl = d.History[i].Label;
            if (slot.Label.Text != lbl) slot.Label.Text = lbl;
            slot.Label.Opacity = future ? 0.45 : 1;
            slot.Label.FontStyle = future ? FontStyles.Italic : FontStyles.Normal;
            slot.Root.Background = isCurrent ? RowActiveBrush : (slot.Root.IsMouseOver ? RowHoverBrush : Brushes.Transparent);
            if (isCurrent) current = slot.Root;
        }

        bool changed = d.Id != _lastHistoryDocId || d.HistoryIndex != _lastHistoryIndex || n != _lastHistoryCount;
        _lastHistoryDocId = d.Id;
        _lastHistoryIndex = d.HistoryIndex;
        _lastHistoryCount = n;
        HistoryActions.Children[0].IsEnabled = d.CanUndo;
        HistoryActions.Children[1].IsEnabled = d.CanRedo;
        if (changed && current != null)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => current.BringIntoView());
    }
}
