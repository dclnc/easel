using System.Windows.Input;
using Easel.Core;
using SkiaSharp;

namespace Easel.Tools;

public sealed class MoveTool : Tool
{
    private sealed class State
    {
        public Pt Start;
        public required Layer Layer;
        public int Ox, Oy, Dx, Dy;
        public int Fx, Fy;
        public bool SelectionMode;
        public Surface? Float, Base;
        public SKImage? FloatImg, BaseImg;
    }

    private State? _s;

    public MoveTool() => Options =
    [
        Opt.Check("autoSelect", "Auto-select layer", false),
        Opt.Sep(),
        Opt.Button("Free Transform", app => app.Run("freeTransform")),
    ];

    public override string Id => "move";
    public override string Name => "Move";
    public override string Hotkey => "V";
    public override Cursor Cursor => Cursors.SizeAll;
    public override string Hint => "Drag to move the layer — or the selected pixels if there is a selection. Arrow keys nudge. Ctrl+drag auto-selects.";

    private static void BlendSurfaceParallel(Surface target, int lx, int ly, Surface src, int sx, int sy)
    {
        var hit = new RectI(sx, sy, src.Width, src.Height).Intersect(new RectI(lx, ly, target.Width, target.Height));
        if (hit.IsEmpty) return;
        using var img = src.ToImage();
        try
        {
            if (hit.Area >= (1 << 16) && hit.H >= 32)
            {
                const int StripH = 32;
                int strips = (hit.H + StripH - 1) / StripH;
                Parallel.For(0, strips, i =>
                {
                    int y0 = hit.Y + i * StripH, y1 = Math.Min(hit.Bottom, y0 + StripH);
                    using var sk = target.OpenBand(y0 - ly, y1 - ly);
                    sk.Canvas.Translate(-lx, -ly);
                    sk.Canvas.DrawImage(img, sx, sy, SKSamplingOptions.Default);
                });
            }
            else
            {
                using var sk = target.OpenBand(hit.Y - ly, hit.Bottom - ly);
                sk.Canvas.Translate(-lx, -ly);
                sk.Canvas.DrawImage(img, sx, sy, SKSamplingOptions.Default);
            }
        }
        finally { GC.KeepAlive(src); }
    }

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        var d = app.Doc!;
        var l = d.ActiveLayer;
        if (B("autoSelect") || m.Ctrl)
        {
            var hit = ToolUtil.PickLayer(d, p);
            if (hit != null && hit != l) { d.ActiveIndex = d.Layers.IndexOf(hit); l = hit; app.UpdateUI(); }
        }
        if (l == null) return;
        if (d.Selection != null && !l.Visible)
        {
            app.Toast("The active layer is hidden.");
            return;
        }
        var s = _s = new State { Start = p, Layer = l, Ox = l.X, Oy = l.Y };
        if (d.Selection != null && d.SelInfo != null)
        {
            s.SelectionMode = true;
            // Lift ONLY the selected pixels overlapping this layer (not a 48 MB DocCanvas!).
            var b = d.SelInfo.CoverBounds.Intersect(l.Rect);
            if (!b.IsEmpty)
            {
                var fl = l.Canvas.Crop(b.X - l.X, b.Y - l.Y, b.W, b.H);
                fl.MaskIn(d.Selection, -b.X, -b.Y);
                var bs = l.Canvas.Clone();
                bs.MaskOut(d.Selection, -l.X, -l.Y);
                s.Float = fl;
                s.Base = bs;
                s.Fx = b.X;
                s.Fy = b.Y;
                s.BaseImg = bs.ToImage(opaqueHint: true);
                s.FloatImg = fl.ToImage();
                l.Render = c =>
                {
                    c.DrawImage(s.BaseImg!, l.X, l.Y, SKSamplingOptions.Default);
                    c.DrawImage(s.FloatImg!, s.Fx + s.Dx, s.Fy + s.Dy, SKSamplingOptions.Default);
                };
            }
        }
    }

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        if (_s is not { } s) return;
        int dx = (int)Math.Round(p.X - s.Start.X), dy = (int)Math.Round(p.Y - s.Start.Y);
        if (m.Shift) { if (Math.Abs(dx) > Math.Abs(dy)) dy = 0; else dx = 0; }
        if (dx == s.Dx && dy == s.Dy) return;
        int oldDx = s.Dx, oldDy = s.Dy;
        s.Dx = dx;
        s.Dy = dy;
        var d = app.Doc!;
        if (s.SelectionMode)
        {
            app.SelOffset = new PointD(dx, dy);
            if (s.Float != null)
            {
                d.Invalidate(new RectI(s.Fx + oldDx, s.Fy + oldDy, s.Float.Width, s.Float.Height));
                d.Invalidate(new RectI(s.Fx + dx, s.Fy + dy, s.Float.Width, s.Float.Height));
            }
        }
        else
        {
            // Only where the layer was and where it is now needs recompositing.
            d.Invalidate(s.Layer.Rect);
            s.Layer.X = s.Ox + dx;
            s.Layer.Y = s.Oy + dy;
            d.Invalidate(s.Layer.Rect);
        }
        app.SetInfo($"Δx: {dx}  Δy: {dy}");
    }

    private static void DisposeFloat(State s)
    {
        s.BaseImg?.Dispose();
        s.FloatImg?.Dispose();
        if (s.Base != null) GC.KeepAlive(s.Base);
        if (s.Float != null) GC.KeepAlive(s.Float);
    }

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        var s = _s;
        _s = null;
        if (s == null) return;
        var d = app.Doc!;
        var l = s.Layer;
        if (s.SelectionMode)
        {
            l.Render = null;
            app.SelOffset = null;
            if (s.Dx != 0 || s.Dy != 0)
            {
                if (s.Float != null)
                {
                    if (l.IsText) l.Rasterize();
                    l.Canvas = s.Base!;
                    var target = l.CoverRect(s.Fx + s.Dx, s.Fy + s.Dy, s.Fx + s.Dx + s.Float.Width, s.Fy + s.Dy + s.Float.Height);
                    BlendSurfaceParallel(target, l.X, l.Y, s.Float, s.Fx + s.Dx, s.Fy + s.Dy);
                }
                var shifted = d.Selection!.Translate(s.Dx, s.Dy, d.Width, d.Height);
                if (ToolUtil.TryShiftSelInfo(d.SelInfo, s.Dx, s.Dy, d.Bounds) is { } shiftedInfo)
                    d.SetSelection(shifted, shiftedInfo);
                else
                    d.SetSelection(shifted);
                DisposeFloat(s);
                d.Commit("Move Selection", dirty: RectI.Empty);
            }
            else
            {
                DisposeFloat(s);
            }
        }
        else if (s.Dx != 0 || s.Dy != 0)
        {
            d.Commit("Move", dirty: RectI.Empty);
        }
    }

    public override void Cancel(MainWindow app)
    {
        var s = _s;
        _s = null;
        if (s == null) return;
        var d = app.Doc;
        s.Layer.Render = null;
        if (s.SelectionMode)
        {
            if (s.Float != null && (s.Dx != 0 || s.Dy != 0))
            {
                d?.Invalidate(new RectI(s.Fx, s.Fy, s.Float.Width, s.Float.Height));
                d?.Invalidate(new RectI(s.Fx + s.Dx, s.Fy + s.Dy, s.Float.Width, s.Float.Height));
            }
            DisposeFloat(s);
        }
        else if (s.Dx != 0 || s.Dy != 0)
        {
            d?.Invalidate(s.Layer.Rect);
            s.Layer.X = s.Ox;
            s.Layer.Y = s.Oy;
            d?.Invalidate(s.Layer.Rect);
        }
        app.SelOffset = null;
    }

    public override bool Key(Key key, Mods m, MainWindow app)
    {
        (int X, int Y)? dir = key switch
        {
            System.Windows.Input.Key.Left => (-1, 0),
            System.Windows.Input.Key.Right => (1, 0),
            System.Windows.Input.Key.Up => (0, -1),
            System.Windows.Input.Key.Down => (0, 1),
            _ => null,
        };
        var d = app.Doc;
        var l = d?.ActiveLayer;
        if (dir == null || d == null || l == null || m.Ctrl || m.Alt) return false;
        if (_s != null) return true; // mid-drag: ignore rather than commit a half-dragged state
        int step = m.Shift ? 10 : 1;
        int dx = dir.Value.X * step, dy = dir.Value.Y * step;
        RectI dirty = RectI.Empty;
        if (d.Selection != null && d.SelInfo != null)
        {
            // Like dragging: move only the selected pixels overlapping l.Rect, and shift the selection.
            if (!l.Visible) return true;
            var b = d.SelInfo.CoverBounds.Intersect(l.Rect);
            if (!b.IsEmpty)
            {
                var fl = l.Canvas.Crop(b.X - l.X, b.Y - l.Y, b.W, b.H);
                fl.MaskIn(d.Selection, -b.X, -b.Y);
                if (l.IsText) l.Rasterize();
                l.Mutable().MaskOut(d.Selection, -l.X, -l.Y);
                var target = l.CoverRect(b.X + dx, b.Y + dy, b.Right + dx, b.Bottom + dy);
                BlendSurfaceParallel(target, l.X, l.Y, fl, b.X + dx, b.Y + dy);
                dirty = b.Union(b.Offset(dx, dy));
            }
            var shifted = d.Selection.Translate(dx, dy, d.Width, d.Height);
            if (ToolUtil.TryShiftSelInfo(d.SelInfo, dx, dy, d.Bounds) is { } shiftedInfo)
                d.SetSelection(shifted, shiftedInfo);
            else
                d.SetSelection(shifted);
        }
        else
        {
            var oldRect = l.Rect;
            l.X += dx;
            l.Y += dy;
            if (l.Visible) dirty = oldRect.Union(l.Rect);
        }
        // Coalesce consecutive nudges of one layer so holding a key can't flush the undo history.
        // Never fold a nudge into the saved state, or "unsaved changes" would be lost track of.
        if (d.HistoryIndex > 0 && d.HistoryIndex == d.History.Count - 1)
        {
            var top = d.History[d.HistoryIndex];
            if (top.Label == "Nudge" && top.NudgeLayer == l.Id && top.Id != d.SavedSnapshotId)
            {
                d.History.RemoveAt(d.HistoryIndex);
                d.HistoryIndex--;
            }
        }
        d.Commit("Nudge", dirty: dirty);
        d.History[d.HistoryIndex].NudgeLayer = l.Id;
        return true;
    }
}

public sealed class CropTool : Tool
{
    private RectI? _rect;
    private (bool Moving, Pt Start, RectI Orig)? _drag;
    private int _lastW = -1, _lastH = -1;

    public CropTool() => Options =
    [
        Opt.Button("Apply", app => Apply(app), primary: true),
        Opt.Button("Cancel", app => Cancel(app)),
    ];

    public override string Id => "crop";
    public override string Name => "Crop";
    public override string Hotkey => "C";
    public override string Hint => "Drag to set the crop area, drag inside it to move it. Enter applies, Esc cancels.";

    public override bool HasOverlay(MainWindow app) => _rect != null;

    public override void Activate(MainWindow app) => _rect = null;
    public override void Deactivate(MainWindow app) { _rect = null; _drag = null; }

    private static RectI ClampRect(double x, double y, double w, double h, Doc d)
    {
        int x0 = Math.Clamp((int)Math.Round(x), 0, d.Width), y0 = Math.Clamp((int)Math.Round(y), 0, d.Height);
        int x1 = Math.Clamp((int)Math.Round(x + w), 0, d.Width), y1 = Math.Clamp((int)Math.Round(y + h), 0, d.Height);
        return new RectI(x0, y0, x1 - x0, y1 - y0);
    }

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        _lastW = _lastH = -1;
        if (_rect is { } r && p.X >= r.X && p.Y >= r.Y && p.X <= r.Right && p.Y <= r.Bottom)
            _drag = (true, p, r);
        else
        {
            _drag = (false, p, default);
            _rect = new RectI((int)Math.Round(p.X), (int)Math.Round(p.Y), 0, 0);
        }
    }

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        if (_drag is not { } g) return;
        var d = app.Doc!;
        if (!g.Moving)
        {
            var b = m.Shift ? ToolUtil.Constrain(g.Start, p) : p;
            var n = ToolUtil.NormRect(g.Start, b);
            _rect = ClampRect(n.X, n.Y, n.W, n.H, d);
        }
        else
        {
            var o = g.Orig;
            _rect = new RectI(
                Math.Clamp((int)Math.Round(o.X + p.X - g.Start.X), 0, Math.Max(0, d.Width - o.W)),
                Math.Clamp((int)Math.Round(o.Y + p.Y - g.Start.Y), 0, Math.Max(0, d.Height - o.H)),
                o.W, o.H);
        }
        var cur = _rect.Value;
        if (cur.W != _lastW || cur.H != _lastH)
        {
            _lastW = cur.W;
            _lastH = cur.H;
            app.SetInfo($"W: {cur.W}  H: {cur.H}");
        }
    }

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        _drag = null;
        if (_rect is { } r && (r.W < 2 || r.H < 2)) _rect = null;
    }

    public override bool Key(Key key, Mods m, MainWindow app)
    {
        if (key == System.Windows.Input.Key.Enter) { Apply(app); return true; }
        if (key == System.Windows.Input.Key.Escape && _rect != null) { Cancel(app); return true; }
        return false;
    }

    public void Apply(MainWindow app)
    {
        var d = app.Doc;
        if (_drag != null) return; // still dragging the rect out
        if (_rect is not { } r || d == null) { app.Toast("Drag on the image to choose a crop area first."); return; }
        _rect = null;
        // The document may have been resized or rotated since the rect was drawn.
        r = ClampRect(r.X, r.Y, r.W, r.H, d);
        if (r.W < 1 || r.H < 1) { app.RequestRender(); return; }
        d.CropTo(r.X, r.Y, r.W, r.H);
        d.Commit("Crop");
        app.FitView(true);
    }

    public override void Cancel(MainWindow app)
    {
        _rect = null;
        _drag = null;
        app.RequestRender();
    }

    public override void Overlay(SKCanvas c, MainWindow app)
    {
        if (_rect is not { } r) return;
        var d = app.Doc!;
        double z = d.View.Zoom;
        SKPoint a = app.ToScreen(0, 0), b = app.ToScreen(r.X, r.Y);
        float w = (float)(r.W * z), h = (float)(r.H * z), dw = (float)(d.Width * z), dh = (float)(d.Height * z);
        using var paint = new SKPaint { Color = new SKColor(0, 0, 0, 140), Style = SKPaintStyle.Fill };
        // Shade everything outside the crop rect: four bands around it.
        c.DrawRect(SKRect.Create(a.X, a.Y, dw, b.Y - a.Y), paint);
        c.DrawRect(SKRect.Create(a.X, b.Y + h, dw, a.Y + dh - (b.Y + h)), paint);
        c.DrawRect(SKRect.Create(a.X, b.Y, b.X - a.X, h), paint);
        c.DrawRect(SKRect.Create(b.X + w, b.Y, a.X + dw - (b.X + w), h), paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = (float)Math.Max(1, Math.Round(app.Ui));
        paint.Color = new SKColor(255, 255, 255, 128);
        for (int i = 1; i < 3; i++)
        {
            c.DrawLine(b.X + w * i / 3, b.Y, b.X + w * i / 3, b.Y + h, paint);
            c.DrawLine(b.X, b.Y + h * i / 3, b.X + w, b.Y + h * i / 3, paint);
        }
        paint.Color = SKColors.White;
        c.DrawRect(SKRect.Create(MathF.Round(b.X) + 0.5f, MathF.Round(b.Y) + 0.5f, MathF.Round(w), MathF.Round(h)), paint);
    }
}
