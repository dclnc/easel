using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Easel.Core;
using Easel.Tools;
using SkiaSharp;

namespace Easel;

/// <summary>Viewport: frame rendering, pan / zoom, pointer and keyboard input.</summary>
public partial class MainWindow
{
    public static readonly double[] ZoomSteps =
        [0.01, 0.02, 0.03, 0.05, 0.0833, 0.125, 0.1667, 0.25, 0.3333, 0.5, 0.6667, 1, 1.5, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64];

    private bool _spaceDown, _dragging, _renderQueued, _viewReady, _antsOnlyTick;
    private (double Sx, double Sy, double Vx, double Vy)? _panning;
    private int _antsPhase;
    private readonly DispatcherTimer _antsTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly List<Pt> _pts = new(8);

    // Backing-buffer state for surgical dirty-rect blits, scroll-blit panning, and ants-only ticks.
    private int _lastBmpVer = -1, _lastDocId = -1, _lastDrX, _lastDrY, _lastCompRev = -1;
    private double _lastZoom;
    private bool _lastHadOverlay;
    private RectI _lastCursorRect, _lastAntsRect;
    private SelInfo? _lastAntsInfo;
    private double _lastAntsOx, _lastAntsOy;

    // Cached integer cursor coordinates so mouse moves don't reformat unchanged status text.
    private int _lastCurX = int.MinValue, _lastCurY = int.MinValue;

    // Value-type shortcut lookup tables (0 string allocations per keypress).
    private Dictionary<(Key Key, Mods Mods), string>? _shortcutMap;
    private Dictionary<Key, string[]>? _toolKeyMap;

    private unsafe void InitView()
    {
        View.PaintDirty = PaintFrame;
        View.PixelSizeChanged += () =>
        {
            if (!_viewReady && View.PixelWidth > 1)
            {
                // Documents opened before the first layout pass were fitted to a 1-pixel viewport.
                _viewReady = true;
                foreach (var d in Docs) FitDoc(d, true);
                UpdateStatus();
            }
            RequestRender();
        };
        View.MouseDown += OnViewMouseDown;
        View.MouseMove += OnViewMouseMove;
        View.MouseUp += OnViewMouseUp;
        View.MouseWheel += OnViewWheel;
        View.MouseLeave += (_, _) =>
        {
            if (!_dragging && Hover != null)
            {
                Hover = null;
                if (!_lastCursorRect.IsEmpty || Tool.HasOverlay(this)) RequestRender();
            }
        };
        View.LostMouseCapture += (_, _) =>
        {
            // Capture taken away mid-drag (a dialog opened, the window lost focus): abandon the drag.
            if (_dragging) { CancelTool(); SetInfo(""); RequestRender(); }
            if (_panning != null) { _panning = null; UpdateCursor(); }
        };
        StateChanged += (_, _) => SyncAntsTimer();
        _antsTimer.Tick += (_, _) =>
        {
            if (Doc?.SelInfo == null || WindowState == WindowState.Minimized) { _antsTimer.Stop(); return; }
            _antsPhase = (_antsPhase + 1) % 8;
            if (!_renderQueued) _antsOnlyTick = true;
            QueueRender();
        };
    }

    internal void SyncAntsTimer()
    {
        bool need = Doc?.SelInfo != null && WindowState != WindowState.Minimized;
        if (need) { if (!_antsTimer.IsEnabled) _antsTimer.Start(); }
        else { if (_antsTimer.IsEnabled) _antsTimer.Stop(); }
    }

    /* ---------- rendering ---------- */

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>Schedule one frame; any number of requests before the next display refresh cost a single render.</summary>
    public void RequestRender()
    {
        _antsOnlyTick = false;
        QueueRender();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnRendering;
        _renderQueued = false;
        try { View.RenderFrame(); }
        catch (Exception ex)
        {
            // A broken preview hook must not kill the render loop: drop it and report.
            if (Doc != null) foreach (var l in Doc.Layers) l.Render = null;
            ReportError(ex);
        }
        finally { _antsOnlyTick = false; }
    }

    private bool BrushCursorVisible(out double radius, out SKPoint center, out RectI rect, int w, int h)
    {
        if (Tool.BrushCursor && Hover != null && _panning == null && !_spaceDown && Doc != null)
        {
            var v = Doc.View;
            radius = Tool.N("size") / 2 * v.Zoom;
            if (radius > 3 * Ui)
            {
                center = ToScreen(Hover.Value.X, Hover.Value.Y);
                int pad = (int)Math.Ceiling(radius + 2 * Ui + 2);
                rect = RectI.FromLTRB(
                    (int)Math.Floor(center.X) - pad,
                    (int)Math.Floor(center.Y) - pad,
                    (int)Math.Ceiling(center.X) + pad,
                    (int)Math.Ceiling(center.Y) + pad).Intersect(new RectI(0, 0, w, h));
                return !rect.IsEmpty;
            }
        }
        radius = 0;
        center = default;
        rect = RectI.Empty;
        return false;
    }

    private unsafe void DrawBrushCursorOnly(uint* frame, int stride, RectI rect, SKPoint center, double r)
    {
        var info = new SKImageInfo(rect.W, rect.H, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var sk = SKSurface.Create(info, (IntPtr)(frame + (long)rect.Y * stride + rect.X), stride * 4);
        var c = sk.Canvas;
        c.Translate(-rect.X, -rect.Y);
        DrawBrushCursor(c, center, r);
    }

    private void DrawBrushCursor(SKCanvas c, SKPoint center, double r)
    {
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = (float)(1.5 * Ui), Color = new SKColor(0, 0, 0, 180) };
        c.DrawCircle(center, (float)r, paint);
        paint.StrokeWidth = (float)(0.75 * Ui);
        paint.Color = new SKColor(255, 255, 255, 230);
        c.DrawCircle(center, (float)r, paint);
    }

    private static Int32Rect ToInt32Rect(RectI r) => new(r.X, r.Y, r.W, r.H);

    private unsafe void PaintFrame(uint* frame, int stride, int w, int h, Action<Int32Rect> addDirty)
    {
        var d = Doc;
        int bmpVer = View.BitmapVersion;
        if (d == null)
        {
            if (_lastDocId != -1 || _lastBmpVer != bmpVer)
            {
                for (int y = 0; y < h; y++) new Span<uint>(frame + (long)y * stride, w).Fill(ViewBlit.Background);
                addDirty(new Int32Rect(0, 0, w, h));
                _lastDocId = -1;
                _lastBmpVer = bmpVer;
                _lastHadOverlay = false;
                _lastCursorRect = RectI.Empty;
                _lastAntsInfo = null;
                _lastAntsRect = RectI.Empty;
            }
            return;
        }

        SyncAntsTimer();

        var v = d.View;
        var dr = ViewBlit.DocRect(d);
        var selInfo = d.SelInfo;
        var selOff = SelOffset ?? default;
        double antsOx = v.X + selOff.X * v.Zoom;
        double antsOy = v.Y + selOff.Y * v.Zoom;
        var newAntsRect = selInfo != null ? ViewBlit.AntsScreenRect(selInfo, v.Zoom, antsOx, antsOy, w, h) : RectI.Empty;

        bool hasOverlay = Tool.HasOverlay(this);
        bool drawBrush = BrushCursorVisible(out double brushR, out var brushCenter, out var newCursorRect, w, h);

        bool sameBacking = _lastBmpVer == bmpVer && _lastDocId == d.Id && _lastZoom == v.Zoom;
        bool samePos = sameBacking && _lastDrX == dr.X && _lastDrY == dr.Y;
        bool antsUnchanged = ReferenceEquals(selInfo, _lastAntsInfo) &&
            (selInfo == null || (_lastAntsOx == antsOx && _lastAntsOy == antsOy));

        // Fast path 1: ants-only timer tick — redraw ONLY ant pixels without ViewBlit.Draw!
        if (_antsOnlyTick && samePos && !d.IsDirty && d.ViewDirty.IsEmpty && d.CompRev == _lastCompRev &&
            selInfo != null && antsUnchanged && !_lastHadOverlay && !hasOverlay &&
            newCursorRect == _lastCursorRect &&
            (_lastCursorRect.IsEmpty || _lastCursorRect.Intersect(newAntsRect).IsEmpty))
        {
            if (!newAntsRect.IsEmpty)
            {
                ViewBlit.DrawAnts(frame, stride, w, h, selInfo, v.Zoom, antsOx, antsOy, _antsPhase);
                addDirty(ToInt32Rect(newAntsRect));
            }
            return;
        }

        // Fast path 2: integer screen-space scroll-blit on panning when no overlays/ants/cursor are baked in.
        if (sameBacking && !samePos && !d.IsDirty && d.ViewDirty.IsEmpty && d.CompRev == _lastCompRev &&
            !_lastHadOverlay && !hasOverlay && _lastCursorRect.IsEmpty && !drawBrush &&
            selInfo == null && _lastAntsInfo == null)
        {
            int dx = dr.X - _lastDrX, dy = dr.Y - _lastDrY;
            if (Math.Abs(dx) < w && Math.Abs(dy) < h)
            {
                int dstX0 = Math.Max(0, dx), dstX1 = Math.Min(w, w + dx);
                int dstY0 = Math.Max(0, dy), dstY1 = Math.Min(h, h + dy);
                int copyW = dstX1 - dstX0;
                if (copyW > 0 && dstY1 > dstY0)
                {
                    int srcX0 = dstX0 - dx;
                    long bytes = (long)copyW * 4;
                    if (dy <= 0)
                    {
                        for (int ny = dstY0; ny < dstY1; ny++)
                            Buffer.MemoryCopy(frame + (long)(ny - dy) * stride + srcX0, frame + (long)ny * stride + dstX0, bytes, bytes);
                    }
                    else
                    {
                        for (int ny = dstY1 - 1; ny >= dstY0; ny--)
                            Buffer.MemoryCopy(frame + (long)(ny - dy) * stride + srcX0, frame + (long)ny * stride + dstX0, bytes, bytes);
                    }
                }
                if (dy > 0) ViewBlit.Draw(frame, stride, w, h, d, new RectI(0, 0, w, dy));
                else if (dy < 0) ViewBlit.Draw(frame, stride, w, h, d, new RectI(0, h + dy, w, -dy));
                if (dx > 0 && dstY1 > dstY0) ViewBlit.Draw(frame, stride, w, h, d, new RectI(0, dstY0, dx, dstY1 - dstY0));
                else if (dx < 0 && dstY1 > dstY0) ViewBlit.Draw(frame, stride, w, h, d, new RectI(w + dx, dstY0, -dx, dstY1 - dstY0));

                addDirty(new Int32Rect(0, 0, w, h));
                _lastDrX = dr.X;
                _lastDrY = dr.Y;
                return;
            }
        }

        // Fast path 3: surgical dirty-rect blit (e.g. brush dabs, brush cursor hover).
        bool revValid = d.CompRev == _lastCompRev || !d.ViewDirty.IsEmpty;
        if (samePos && revValid && !_lastHadOverlay && !hasOverlay)
        {
            var dirty = RectI.Empty;
            if (!d.ViewDirty.IsEmpty)
            {
                int sx0 = (int)Math.Floor(dr.X + d.ViewDirty.X * v.Zoom) - 2;
                int sy0 = (int)Math.Floor(dr.Y + d.ViewDirty.Y * v.Zoom) - 2;
                int sx1 = (int)Math.Ceiling(dr.X + d.ViewDirty.Right * v.Zoom) + 2;
                int sy1 = (int)Math.Ceiling(dr.Y + d.ViewDirty.Bottom * v.Zoom) + 2;
                dirty = dirty.Union(RectI.FromLTRB(sx0, sy0, sx1, sy1));
            }
            if (newCursorRect != _lastCursorRect || !d.ViewDirty.IsEmpty)
            {
                dirty = dirty.Union(_lastCursorRect).Union(newCursorRect);
            }
            if (!antsUnchanged)
            {
                dirty = dirty.Union(_lastAntsRect).Union(newAntsRect);
            }
            dirty = dirty.Intersect(new RectI(0, 0, w, h));

            if (dirty.IsEmpty && !d.IsDirty && antsUnchanged)
            {
                d.ViewDirty = RectI.Empty;
                return;
            }

            if (!dirty.IsEmpty && dirty.Area < (long)w * h / 2)
            {
                ViewBlit.Draw(frame, stride, w, h, d, dirty);
                d.ViewDirty = RectI.Empty;
                if (selInfo != null && (!antsUnchanged || !newAntsRect.Intersect(dirty).IsEmpty))
                    ViewBlit.DrawAnts(frame, stride, w, h, selInfo, v.Zoom, antsOx, antsOy, _antsPhase);
                if (drawBrush)
                    DrawBrushCursorOnly(frame, stride, newCursorRect, brushCenter, brushR);

                addDirty(ToInt32Rect(dirty));
                _lastCompRev = d.CompRev;
                _lastCursorRect = newCursorRect;
                _lastAntsInfo = selInfo;
                _lastAntsOx = antsOx;
                _lastAntsOy = antsOy;
                _lastAntsRect = newAntsRect;
                return;
            }
        }

        // Full frame render.
        ViewBlit.Draw(frame, stride, w, h, d, null);
        d.ViewDirty = RectI.Empty;
        if (selInfo != null)
            ViewBlit.DrawAnts(frame, stride, w, h, selInfo, v.Zoom, antsOx, antsOy, _antsPhase);

        if (hasOverlay)
        {
            using var sk = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul), (IntPtr)frame, stride * 4);
            var c = sk.Canvas;
            Tool.Overlay(c, this);
            if (drawBrush) DrawBrushCursor(c, brushCenter, brushR);
        }
        else if (drawBrush)
        {
            DrawBrushCursorOnly(frame, stride, newCursorRect, brushCenter, brushR);
        }

        addDirty(new Int32Rect(0, 0, w, h));
        _lastBmpVer = bmpVer;
        _lastDocId = d.Id;
        _lastZoom = v.Zoom;
        _lastDrX = dr.X;
        _lastDrY = dr.Y;
        _lastCompRev = d.CompRev;
        _lastHadOverlay = hasOverlay;
        _lastCursorRect = newCursorRect;
        _lastAntsInfo = selInfo;
        _lastAntsOx = antsOx;
        _lastAntsOy = antsOy;
        _lastAntsRect = newAntsRect;
    }

    /* ---------- view transform ---------- */

    public SKPoint ToScreen(double x, double y)
    {
        var v = Doc!.View;
        return new SKPoint((float)(v.X + x * v.Zoom), (float)(v.Y + y * v.Zoom));
    }

    private void FitDoc(Core.Doc d, bool initial)
    {
        double vw = View.PixelWidth, vh = View.PixelHeight, margin = 48 * Ui;
        double z = Math.Min((vw - margin) / d.Width, (vh - margin) / d.Height);
        if (initial) z = Math.Min(z, 1);
        z = Math.Clamp(z, 0.01, 64);
        d.View.Zoom = z;
        d.View.X = Math.Round((vw - d.Width * z) / 2);
        d.View.Y = Math.Round((vh - d.Height * z) / 2);
    }

    public void FitView(bool initial = false)
    {
        if (Doc == null) return;
        FitDoc(Doc, initial);
        UpdateStatus();
        RequestRender();
    }

    public void ZoomAt(double z, double? sx = null, double? sy = null)
    {
        var d = Doc;
        if (d == null) return;
        var v = d.View;
        z = Math.Clamp(z, 0.01, 64);
        double cx = sx ?? View.PixelWidth / 2.0, cy = sy ?? View.PixelHeight / 2.0;
        double dx = (cx - v.X) / v.Zoom, dy = (cy - v.Y) / v.Zoom;
        v.Zoom = z;
        v.X = Math.Round(cx - dx * z);
        v.Y = Math.Round(cy - dy * z);
        UpdateStatus();
        RequestRender();
    }

    public void ZoomStep(int dir, double? sx = null, double? sy = null)
    {
        if (Doc == null) return;
        double z = Doc.View.Zoom;
        if (dir > 0)
        {
            double lim = z * 1.001;
            for (int i = 0; i < ZoomSteps.Length; i++)
                if (ZoomSteps[i] > lim) { ZoomAt(ZoomSteps[i], sx, sy); return; }
        }
        else
        {
            double lim = z / 1.001;
            for (int i = ZoomSteps.Length - 1; i >= 0; i--)
                if (ZoomSteps[i] < lim) { ZoomAt(ZoomSteps[i], sx, sy); return; }
        }
    }

    /* ---------- pointer ---------- */

    private static Mods CurrentMods()
    {
        var m = Keyboard.Modifiers;
        return new Mods((m & ModifierKeys.Shift) != 0, (m & ModifierKeys.Control) != 0, (m & ModifierKeys.Alt) != 0);
    }

    private Pt MakePoint(Point pos, double pressure = 1)
    {
        double sx = pos.X * Ui, sy = pos.Y * Ui;
        var v = Doc!.View;
        return new Pt((sx - v.X) / v.Zoom, (sy - v.Y) / v.Zoom, sx, sy, pressure);
    }

    /// <summary>
    /// The points this event carries. A pen reports every packet since the last event, with
    /// pressure, so fast strokes stay smooth; the mouse reports one point at full pressure.
    /// Reuses a scratch list to avoid per-event heap allocations.
    /// </summary>
    private List<Pt> EventPoints(MouseEventArgs e)
    {
        _pts.Clear();
        try
        {
            if (e.StylusDevice is { } sd && sd.TabletDevice?.Type == TabletDeviceType.Stylus)
            {
                foreach (var sp in sd.GetStylusPoints(View))
                    _pts.Add(MakePoint(new Point(sp.X, sp.Y), sp.PressureFactor > 0 ? sp.PressureFactor : 0.5));
            }
        }
        catch (InvalidOperationException) { _pts.Clear(); }
        if (_pts.Count == 0) _pts.Add(MakePoint(e.GetPosition(View)));
        return _pts;
    }

    private void UpdateCursorPos(Pt p)
    {
        int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
        if (x == _lastCurX && y == _lastCurY) return;
        _lastCurX = x;
        _lastCurY = y;
        StatusPos.Text = $"{x}, {y}";
    }

    private void OnViewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Doc == null) return;
        FocusView();
        var pts = EventPoints(e);
        var p = pts[^1];
        var v = Doc.View;
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && (_spaceDown || Tool is HandTool)))
        {
            if (_dragging) return;
            View.CaptureMouse();
            _panning = (p.Sx, p.Sy, v.X, v.Y);
            UpdateCursor();
            if (!_lastCursorRect.IsEmpty) RequestRender();
            e.Handled = true;
            return;
        }
        if (e.ChangedButton != MouseButton.Left || _dragging || _panning != null) return;
        View.CaptureMouse();
        _dragging = true;
        Hover = p;
        Tool.Down(p, CurrentMods(), this);
        RequestRender();
    }

    private void OnViewMouseMove(object sender, MouseEventArgs e)
    {
        if (Doc == null) return;
        if (!_dragging)
        {
            // Hover or pan: bypass stylus packet query and list allocation completely.
            var p = MakePoint(e.GetPosition(View));
            if (_panning is { } pan)
            {
                var v = Doc.View;
                v.X = pan.Vx + p.Sx - pan.Sx;
                v.Y = pan.Vy + p.Sy - pan.Sy;
                RequestRender();
                return;
            }
            Hover = p;
            UpdateCursorPos(p);
            Tool.Hover(p, CurrentMods(), this);
            if (Tool.BrushCursor && (Tool.N("size") / 2 * Doc.View.Zoom > 3 * Ui || !_lastCursorRect.IsEmpty))
                RequestRender();
            return;
        }

        var pts = EventPoints(e);
        var last = pts[^1];
        Hover = last;
        UpdateCursorPos(last);
        var mods = CurrentMods();
        for (int i = 0; i < pts.Count; i++) Tool.Move(pts[i], mods, this);
        if (Doc.IsDirty || !Doc.ViewDirty.IsEmpty || Tool.HasOverlay(this) || !_lastCursorRect.IsEmpty)
            RequestRender();
    }

    private void OnViewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning != null)
        {
            if (e.ChangedButton is MouseButton.Left or MouseButton.Middle)
            {
                _panning = null;
                View.ReleaseMouseCapture();
                UpdateCursor();
                if (Tool.BrushCursor && Hover != null && Doc != null && Tool.N("size") / 2 * Doc.View.Zoom > 3 * Ui)
                    RequestRender();
            }
            return;
        }
        if (!_dragging || Doc == null || e.ChangedButton != MouseButton.Left) return;
        _dragging = false;
        var p = MakePoint(e.GetPosition(View));
        View.ReleaseMouseCapture();
        Tool.Up(p, CurrentMods(), this);
        SetInfo("");
        RequestRender();
    }

    private void OnViewWheel(object sender, MouseWheelEventArgs e)
    {
        if (Doc == null) return;
        e.Handled = true;
        var pos = e.GetPosition(View);
        var v = Doc.View;
        var mods = CurrentMods();
        if (mods.Shift && !mods.Ctrl)
        {
            v.X += e.Delta * Ui * 0.8;
            RequestRender();
        }
        else if (mods.Alt && !mods.Ctrl)
        {
            v.Y += e.Delta * Ui * 0.8;
            RequestRender();
        }
        else ZoomAt(v.Zoom * Math.Exp(e.Delta / 120.0 * 0.18), pos.X * Ui, pos.Y * Ui);
    }

    /* ---------- keyboard ---------- */

    private static bool IsTyping()
    {
        var f = Keyboard.FocusedElement;
        return f is TextBoxBase or ComboBox or ComboBoxItem or MenuItem or Menu;
    }

    private void EnsureShortcutMaps()
    {
        if (_shortcutMap != null) return;
        _shortcutMap = new Dictionary<(Key, Mods), string>(ShortcutList.Length + 16);
        foreach (var (combo, cmd) in ShortcutList)
        {
            bool ctrl = false, alt = false, shift = false;
            string rest = combo;
            while (true)
            {
                if (rest.StartsWith("ctrl+", StringComparison.Ordinal)) { ctrl = true; rest = rest[5..]; }
                else if (rest.StartsWith("alt+", StringComparison.Ordinal)) { alt = true; rest = rest[4..]; }
                else if (rest.StartsWith("shift+", StringComparison.Ordinal)) { shift = true; rest = rest[6..]; }
                else break;
            }
            var mods = new Mods(shift, ctrl, alt);
            foreach (var k in KeysForName(rest)) _shortcutMap[(k, mods)] = cmd;
        }
        _toolKeyMap = new Dictionary<Key, string[]>(_toolKeys.Count);
        foreach (var (name, group) in _toolKeys)
            foreach (var k in KeysForName(name)) _toolKeyMap[k] = group;
    }

    private static IEnumerable<Key> KeysForName(string name)
    {
        if (name.Length == 1)
        {
            char ch = name[0];
            if (ch is >= 'a' and <= 'z') { yield return Key.A + (ch - 'a'); yield break; }
            if (ch is >= '0' and <= '9') { yield return Key.D0 + (ch - '0'); yield return Key.NumPad0 + (ch - '0'); yield break; }
            if (ch == '=') { yield return Key.OemPlus; yield return Key.Add; yield break; }
            if (ch == '-') { yield return Key.OemMinus; yield return Key.Subtract; yield break; }
            if (ch == '[') { yield return Key.OemOpenBrackets; yield break; }
            if (ch == ']') { yield return Key.OemCloseBrackets; yield break; }
        }
        switch (name)
        {
            case "delete": yield return Key.Delete; break;
            case "backspace": yield return Key.Back; break;
            case "f1": yield return Key.F1; break;
            case "tab": yield return Key.Tab; break;
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape && Keyboard.FocusedElement is MenuItem)
        {
            // Esc closes the open menu but would leave the menu bar holding the keyboard, so shortcuts
            // stay dead until a second Esc. Once the menu has closed, hand the keyboard back to the canvas.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (MenuBar.IsKeyboardFocusWithin && !MenuBar.Items.OfType<MenuItem>().Any(m => m.IsSubmenuOpen)) FocusView();
            });
        }
        if (e.Handled || IsTyping()) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            // Modifier changes can alter what a drag would do (constraints), so repaint when relevant.
            if (_dragging && Tool.HasOverlay(this)) RequestRender();
            return;
        }
        var mods = CurrentMods();
        if (key == Key.Space && !mods.Alt && !mods.Ctrl)
        {
            e.Handled = true;
            if (!e.IsRepeat && !_spaceDown && !_dragging)
            {
                _spaceDown = true;
                UpdateCursor();
                if (!_lastCursorRect.IsEmpty) RequestRender();
            }
            return;
        }
        if (Doc != null && Tool.Key(key, mods, this)) { e.Handled = true; RequestRender(); return; }
        if (key == Key.Escape && _dragging)
        {
            // Abandon the drag in progress (a half-drawn marquee, stroke, gradient…).
            e.Handled = true;
            CancelTool();
            View.ReleaseMouseCapture();
            SetInfo("");
            RequestRender();
            return;
        }
        EnsureShortcutMaps();
        if (_shortcutMap!.TryGetValue((key, mods), out var cmd))
        {
            e.Handled = true;
            Run(cmd);
            return;
        }
        if (!mods.Ctrl && !mods.Alt && !mods.Shift && _toolKeyMap!.TryGetValue(key, out var group))
        {
            e.Handled = true;
            int i = Array.IndexOf(group, Tool.Id);
            SetTool(group[(i + 1) % group.Length]);
        }
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        Key key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.Space && _spaceDown)
        {
            _spaceDown = false;
            UpdateCursor();
            if (Tool.BrushCursor && Hover != null && Doc != null && Tool.N("size") / 2 * Doc.View.Zoom > 3 * Ui)
                RequestRender();
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_spaceDown) { _spaceDown = false; UpdateCursor(); }
    }
}
