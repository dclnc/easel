using System.Windows.Input;
using Easel.Core;
using SkiaSharp;

namespace Easel.Tools;

public sealed class ShapeTool : Tool
{
    private (Pt A, Pt B)? _s;
    private double _lastA = double.NaN, _lastB = double.NaN;

    public ShapeTool() => Options =
    [
        Opt.Select("shape", "Shape", "rect", ("rect", "Rectangle"), ("rounded", "Rounded rectangle"), ("ellipse", "Ellipse"), ("line", "Line"), ("arrow", "Arrow")),
        Opt.Check("fill", "Fill (FG)", true),
        Opt.Check("stroke", "Stroke (BG)", false),
        Opt.Range("width", "Stroke", 1, 100, 4, "px"),
        Opt.Range("radius", "Radius", 0, 300, 24, "px"),
    ];

    public override string Id => "shape";
    public override string Name => "Shape";
    public override string Hotkey => "U";
    public override string Hint => "Drag to draw a shape on a new layer. Shift constrains proportions / angle.";

    public override bool HasOverlay(MainWindow app) => _s != null;

    private bool IsLine => S("shape") is "line" or "arrow";

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        _s = (p, p);
        _lastA = _lastB = double.NaN;
    }

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        if (_s is not { } s) return;
        var b = m.Shift ? ToolUtil.Constrain(s.A, p, IsLine) : p;
        _s = (s.A, b);
        var r = ToolUtil.NormRect(s.A, b);
        if (IsLine)
        {
            double len = Math.Round(Math.Sqrt(r.W * r.W + r.H * r.H));
            if (len != _lastA) { _lastA = len; app.SetInfo($"Length: {len}"); }
        }
        else
        {
            double rw = Math.Round(r.W), rh = Math.Round(r.H);
            if (rw != _lastA || rh != _lastB) { _lastA = rw; _lastB = rh; app.SetInfo($"W: {rw}  H: {rh}"); }
        }
    }

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        var s = _s;
        _s = null;
        if (s is not { } g) return;
        double len = Math.Sqrt((g.B.X - g.A.X) * (g.B.X - g.A.X) + (g.B.Y - g.A.Y) * (g.B.Y - g.A.Y));
        if (len < 2) return;
        var d = app.Doc!;
        // Draw only the part of the document the shape can touch, then trim to the actual pixels,
        // so a small shape makes a small layer instead of a document-sized one.
        var n = ToolUtil.NormRect(g.A, g.B);
        double pad = Math.Max(10, N("width") * 3.5) + N("width") + 2;
        var area = RectI.Outset(n.X - pad, n.Y - pad, n.X + n.W + pad, n.Y + n.H + pad).Intersect(d.Bounds);
        if (area.IsEmpty) return;
        var surface = new Surface(area.W, area.H);
        using (var sk = surface.OpenCanvas())
        {
            sk.Canvas.Translate(-area.X, -area.Y);
            Draw(sk.Canvas, g.A, g.B, app, alpha: 255);
        }
        if (surface.ContentBounds() is not { } cb) return;
        string name = S("shape") switch { "ellipse" => "Ellipse", "line" => "Line", "arrow" => "Arrow", _ => "Rectangle" };
        var layerRect = new RectI(area.X + cb.X, area.Y + cb.Y, cb.W, cb.H);
        d.InsertLayer(new Layer
        {
            Name = d.NextLayerName(name),
            Canvas = cb == surface.Bounds ? surface : surface.Crop(cb.X, cb.Y, cb.W, cb.H),
            X = layerRect.X, Y = layerRect.Y,
        });
        d.Commit("Shape", dirty: layerRect);
    }

    private void Draw(SKCanvas c, Pt a, Pt b, MainWindow app, byte alpha)
    {
        string shape = S("shape");
        float width = (float)N("width");
        using var paint = new SKPaint { IsAntialias = true, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        if (shape is "line" or "arrow")
        {
            paint.Color = app.Fg.ToSk(alpha);
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = width;
            double ang = Math.Atan2(b.Y - a.Y, b.X - a.X);
            double head = Math.Max(10, width * 3.5);
            var end = shape == "arrow"
                ? new SKPoint((float)(b.X - Math.Cos(ang) * head * 0.6), (float)(b.Y - Math.Sin(ang) * head * 0.6))
                : new SKPoint((float)b.X, (float)b.Y);
            c.DrawLine(new SKPoint((float)a.X, (float)a.Y), end, paint);
            if (shape == "arrow")
            {
                paint.Style = SKPaintStyle.Fill;
                using var path = ToolUtil.Polygon(
                [
                    new SKPoint((float)b.X, (float)b.Y),
                    new SKPoint((float)(b.X - Math.Cos(ang - 0.45) * head), (float)(b.Y - Math.Sin(ang - 0.45) * head)),
                    new SKPoint((float)(b.X - Math.Cos(ang + 0.45) * head), (float)(b.Y - Math.Sin(ang + 0.45) * head)),
                ], close: true);
                c.DrawPath(path, paint);
            }
            return;
        }
        var r = ToolUtil.NormRect(a, b);
        var rect = new SKRect((float)r.X, (float)r.Y, (float)(r.X + r.W), (float)(r.Y + r.H));
        float radius = (float)Math.Min(N("radius"), Math.Min(r.W / 2, r.H / 2));
        void Shape()
        {
            if (shape == "ellipse") c.DrawOval(rect, paint);
            else if (shape == "rounded") c.DrawRoundRect(rect, radius, radius, paint);
            else c.DrawRect(rect, paint);
        }
        bool stroke = B("stroke");
        if (B("fill") || !stroke)
        {
            paint.Style = SKPaintStyle.Fill;
            paint.Color = app.Fg.ToSk(alpha);
            Shape();
        }
        if (stroke)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeJoin = shape == "rect" ? SKStrokeJoin.Miter : SKStrokeJoin.Round;
            paint.StrokeWidth = width;
            paint.Color = app.Bg.ToSk(alpha);
            Shape();
        }
    }

    public override void Overlay(SKCanvas c, MainWindow app)
    {
        if (_s is not { } s) return;
        var v = app.Doc!.View;
        bool needLayer = !IsLine && B("fill") && B("stroke");
        if (needLayer)
        {
            var r = ToolUtil.NormRect(s.A, s.B);
            float pad = (float)(N("width") + 4);
            var sa = app.ToScreen(r.X - pad, r.Y - pad);
            var sb = app.ToScreen(r.X + r.W + pad, r.Y + r.H + pad);
            var bounds = new SKRect(sa.X, sa.Y, sb.X, sb.Y);
            using var layerPaint = new SKPaint { Color = SKColors.White.WithAlpha(217) };
            c.SaveLayer(bounds, layerPaint);
            c.Translate((float)v.X, (float)v.Y);
            c.Scale((float)v.Zoom);
            Draw(c, s.A, s.B, app, alpha: 255);
            c.Restore();
        }
        else
        {
            c.Save();
            c.Translate((float)v.X, (float)v.Y);
            c.Scale((float)v.Zoom);
            Draw(c, s.A, s.B, app, alpha: 217);
            c.Restore();
        }
    }

    public override void Cancel(MainWindow app) => _s = null;
}

/// <summary>An in-progress free transform of the active layer (or of its selected pixels).</summary>
public sealed unsafe class TransformSession
{
    public enum HitKind { Move, Rotate, Scale }
    public readonly record struct Hit(HitKind Kind, int Hx = 0, int Hy = 0);

    private Doc _doc = null!;
    private Layer _layer = null!;
    private Surface _src = null!;
    private SKImage _srcImage = null!;
    private Surface? _base;      // the layer with the lifted pixels removed
    private SKImage? _baseImage;
    private Mask? _origSel;      // original selection (deferred _srcMask creation until Commit)
    private RectI _bounds;
    private RectI _lastDirty;
    private double _w, _h;
    private bool _hooked;

    private double _cx, _cy, _sx = 1, _sy = 1, _angle;
    public double Cx { get => _cx; set { if (_cx != value) { _cx = value; EnsureHooked(); } } }
    public double Cy { get => _cy; set { if (_cy != value) { _cy = value; EnsureHooked(); } } }
    public double Sx { get => _sx; set { if (_sx != value) { _sx = value; EnsureHooked(); } } }
    public double Sy { get => _sy; set { if (_sy != value) { _sy = value; EnsureHooked(); } } }
    public double Angle { get => _angle; set { if (_angle != value) { _angle = value; EnsureHooked(); } } }

    private (Hit Hit, Pt Start, double Cx, double Cy, double Sx, double Sy, double Angle)? _drag;

    public bool Dragging => _drag != null;
    public void EndDrag() => _drag = null;

    public static TransformSession? Create(Doc doc)
    {
        var l = doc.ActiveLayer;
        if (l == null) return null;
        var s = new TransformSession { _doc = doc, _layer = l };
        if (doc.Selection != null && doc.SelInfo != null)
        {
            // Crop directly to CoverBounds ∩ l.Rect instead of lifting a 48 MB DocCanvas!
            var overlap = doc.SelInfo.CoverBounds.Intersect(l.Rect);
            if (overlap.IsEmpty) return null;
            var lifted = l.Canvas.Crop(overlap.X - l.X, overlap.Y - l.Y, overlap.W, overlap.H);
            lifted.MaskIn(doc.Selection, -overlap.X, -overlap.Y);
            if (lifted.ContentBounds() is not { } cb) return null;
            s._src = cb == lifted.Bounds ? lifted : lifted.Crop(cb.X, cb.Y, cb.W, cb.H);
            s._bounds = cb.Offset(overlap.X, overlap.Y);
            s._origSel = doc.Selection;
            s._base = l.Canvas.Clone();
            s._base.MaskOut(doc.Selection, -l.X, -l.Y);
            s._baseImage = s._base.ToImage(opaqueHint: true);
        }
        else
        {
            if (l.Canvas.ContentBounds() is not { } b) return null;
            s._src = b == l.Canvas.Bounds ? l.Canvas : l.Canvas.Crop(b.X, b.Y, b.W, b.H);
            s._bounds = b.Offset(l.X, l.Y);
        }
        s._srcImage = s._src.ToImage(opaqueHint: true);
        s._w = s._bounds.W;
        s._h = s._bounds.H;
        s._cx = s._bounds.X + s._w / 2;
        s._cy = s._bounds.Y + s._h / 2;
        s._lastDirty = s._bounds.Inflate(2);
        // Defer installing l.Render and invalidating until the first actual transform change!
        return s;
    }

    private void EnsureHooked()
    {
        if (_hooked) return;
        _hooked = true;
        var l = _layer;
        l.Render = c =>
        {
            if (_baseImage != null) c.DrawImage(_baseImage, l.X, l.Y, SKSamplingOptions.Default);
            DrawSrc(c, _srcImage, final: false);
        };
    }

    private void DrawSrc(SKCanvas c, SKImage img, bool final)
    {
        c.Save();
        c.Translate((float)_cx, (float)_cy);
        c.RotateRadians((float)_angle);
        c.Scale((float)_sx, (float)_sy);
        double absSx = Math.Abs(_sx), absSy = Math.Abs(_sy);
        bool enlarging = absSx > 1.001 || absSy > 1.001;
        SKSamplingOptions sampling;
        if (final && enlarging)
            sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);
        else if (Math.Min(absSx, absSy) < 0.75)
            sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        else
            sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
        using var paint = new SKPaint { IsAntialias = true };
        c.DrawImage(img, (float)(-_w / 2), (float)(-_h / 2), sampling, paint);
        c.Restore();
    }

    private static (double X, double Y) ToLocal(double px, double py, double cx, double cy, double angle)
    {
        double dx = px - cx, dy = py - cy;
        double cos = Math.Cos(-angle), sin = Math.Sin(-angle);
        return (dx * cos - dy * sin, dx * sin + dy * cos);
    }

    private void ComputeCorners(Span<PointD> dst)
    {
        double hw = _w * _sx * 0.5, hh = _h * _sy * 0.5;
        double cos = Math.Cos(_angle), sin = Math.Sin(_angle);
        dst[0] = new PointD(_cx - hw * cos + hh * sin, _cy - hw * sin - hh * cos);
        dst[1] = new PointD(_cx + hw * cos + hh * sin, _cy + hw * sin - hh * cos);
        dst[2] = new PointD(_cx + hw * cos - hh * sin, _cy + hw * sin + hh * cos);
        dst[3] = new PointD(_cx - hw * cos - hh * sin, _cy - hw * sin + hh * cos);
    }

    private RectI CurrentAabb()
    {
        Span<PointD> cs = stackalloc PointD[4];
        ComputeCorners(cs);
        double minX = cs[0].X, maxX = cs[0].X, minY = cs[0].Y, maxY = cs[0].Y;
        for (int i = 1; i < 4; i++)
        {
            if (cs[i].X < minX) minX = cs[i].X;
            if (cs[i].X > maxX) maxX = cs[i].X;
            if (cs[i].Y < minY) minY = cs[i].Y;
            if (cs[i].Y > maxY) maxY = cs[i].Y;
        }
        const double BoundClamp = 10_000_000;
        int x0 = (int)Math.Clamp(Math.Floor(minX) - 2, -BoundClamp, BoundClamp);
        int y0 = (int)Math.Clamp(Math.Floor(minY) - 2, -BoundClamp, BoundClamp);
        int x1 = (int)Math.Clamp(Math.Ceiling(maxX) + 2, -BoundClamp, BoundClamp);
        int y1 = (int)Math.Clamp(Math.Ceiling(maxY) + 2, -BoundClamp, BoundClamp);
        return RectI.FromLTRB(x0, y0, Math.Max(x1, x0 + 1), Math.Max(y1, y0 + 1));
    }

    public Hit HitTest(Pt p, double zoom, double uiScale)
    {
        double tol = 7 * uiScale / zoom;
        double hw = _w * _sx * 0.5, hh = _h * _sy * 0.5;
        double cos = Math.Cos(_angle), sin = Math.Sin(_angle);
        for (int hx = -1; hx <= 1; hx++)
            for (int hy = -1; hy <= 1; hy++)
            {
                if (hx == 0 && hy == 0) continue;
                double lx = hx * hw, ly = hy * hh;
                double x = _cx + lx * cos - ly * sin;
                double y = _cy + lx * sin + ly * cos;
                if (Math.Abs(p.X - x) <= tol && Math.Abs(p.Y - y) <= tol) return new Hit(HitKind.Scale, hx, hy);
            }
        var q = ToLocal(p.X, p.Y, _cx, _cy, _angle);
        double W = Math.Abs(_w * _sx), H = Math.Abs(_h * _sy);
        if (Math.Abs(q.X) <= W / 2 && Math.Abs(q.Y) <= H / 2) return new Hit(HitKind.Move);
        return new Hit(HitKind.Rotate);
    }

    public static Cursor CursorFor(Hit h)
    {
        if (h.Kind == HitKind.Move) return Cursors.SizeAll;
        if (h.Kind == HitKind.Rotate) return Cursors.Hand;
        if (h.Hx != 0 && h.Hy != 0) return h.Hx == h.Hy ? Cursors.SizeNWSE : Cursors.SizeNESW;
        return h.Hx != 0 ? Cursors.SizeWE : Cursors.SizeNS;
    }

    public void Begin(Pt p, MainWindow app) =>
        _drag = (HitTest(p, app.Doc!.View.Zoom, app.Ui), p, _cx, _cy, _sx, _sy, _angle);

    public void DragTo(Pt p, Mods m)
    {
        if (_drag is not { } g) return;
        EnsureHooked();
        if (g.Hit.Kind == HitKind.Move)
        {
            _cx = g.Cx + p.X - g.Start.X;
            _cy = g.Cy + p.Y - g.Start.Y;
        }
        else if (g.Hit.Kind == HitKind.Rotate)
        {
            double a0 = Math.Atan2(g.Start.Y - g.Cy, g.Start.X - g.Cx);
            double a1 = Math.Atan2(p.Y - g.Cy, p.X - g.Cx);
            double ang = g.Angle + a1 - a0;
            if (m.Shift) ang = Math.Round(ang / (Math.PI / 12)) * (Math.PI / 12);
            _angle = ang;
        }
        else
        {
            int hx = g.Hit.Hx, hy = g.Hit.Hy;
            var q = ToLocal(p.X, p.Y, g.Cx, g.Cy, g.Angle);
            double W = _w * g.Sx, H = _h * g.Sy;
            double ax = -hx * W / 2, ay = -hy * H / 2;
            double nW = hx != 0 ? (q.X - ax) * hx : W;
            double nH = hy != 0 ? (q.Y - ay) * hy : H;
            if (m.Shift && hx != 0 && hy != 0)
            {
                double k = Math.Abs(nW / W) > Math.Abs(nH / H) ? nW / W : nH / H;
                nW = W * k;
                nH = H * k;
            }
            if (Math.Abs(nW) < 1) nW = nW < 0 ? -1 : 1;
            if (Math.Abs(nH) < 1) nH = nH < 0 ? -1 : 1;
            double lcx = hx != 0 ? ax + hx * nW / 2 : 0;
            double lcy = hy != 0 ? ay + hy * nH / 2 : 0;
            double cos = Math.Cos(g.Angle), sin = Math.Sin(g.Angle);
            _cx = g.Cx + lcx * cos - lcy * sin;
            _cy = g.Cy + lcx * sin + lcy * cos;
            _sx = nW / _w;
            _sy = nH / _h;
        }
        var cur = CurrentAabb();
        _doc.Invalidate(_lastDirty.Union(cur));
        _lastDirty = cur;
    }

    public string Info()
    {
        double deg = _angle * 180 / Math.PI % 360;
        return $"W: {Math.Round(_sx * 100)}%  H: {Math.Round(_sy * 100)}%  Angle: {deg:F1}°";
    }

    private bool Unchanged => _cx == _bounds.X + _w / 2 && _cy == _bounds.Y + _h / 2 && _sx == 1 && _sy == 1 && _angle == 0;

    private void DisposeImages()
    {
        _srcImage.Dispose();
        _baseImage?.Dispose();
        GC.KeepAlive(_src);
        if (_base != null) GC.KeepAlive(_base);
    }

    /// <summary>Bake the transform into the layer. Returns false if nothing changed.</summary>
    public bool Commit()
    {
        var l = _layer;
        var d = _doc;
        l.Render = null;
        if (Unchanged)
        {
            DisposeImages();
            if (_hooked) d.Invalidate(_lastDirty);
            return false;
        }

        Span<PointD> cs = stackalloc PointD[4];
        ComputeCorners(cs);
        double minX = cs[0].X, maxX = cs[0].X, minY = cs[0].Y, maxY = cs[0].Y;
        for (int i = 1; i < 4; i++)
        {
            if (cs[i].X < minX) minX = cs[i].X;
            if (cs[i].X > maxX) maxX = cs[i].X;
            if (cs[i].Y < minY) minY = cs[i].Y;
            if (cs[i].Y > maxY) maxY = cs[i].Y;
        }
        const double BoundClamp = 10_000_000;
        int x0 = (int)Math.Clamp(Math.Floor(minX), -BoundClamp, BoundClamp);
        int y0 = (int)Math.Clamp(Math.Floor(minY), -BoundClamp, BoundClamp);
        int x1 = (int)Math.Clamp(Math.Ceiling(maxX), -BoundClamp, BoundClamp);
        int y1 = (int)Math.Clamp(Math.Ceiling(maxY), -BoundClamp, BoundClamp);
        if (_base != null)
        {
            x0 = Math.Min(x0, l.X); y0 = Math.Min(y0, l.Y);
            x1 = Math.Max(x1, l.X + _base.Width); y1 = Math.Max(y1, l.Y + _base.Height);
        }
        // A wildly enlarged layer is clipped rather than allowed to exhaust memory.
        var box = RectI.FromLTRB(x0, y0, Math.Max(x1, x0 + 1), Math.Max(y1, y0 + 1));
        if (Limits.TooBig(box.W, box.H))
        {
            int m = Limits.MaxDim / 4;
            box = box.Intersect(new RectI(-m, -m, d.Width + 2 * m, d.Height + 2 * m));
            if (Limits.TooBig(box.W, box.H)) box = box.Intersect(d.Bounds);
            if (box.IsEmpty) box = new RectI(0, 0, 1, 1);
        }

        var surface = new Surface(box.W, box.H, clear: true);
        int bx = box.X, by = box.Y, lx = l.X, ly = l.Y;
        // Band-parallelize Commit() so Mitchell bicubic / large transforms use all cores!
        void RenderBand(int sy0, int sy1)
        {
            using var sk = surface.OpenBand(sy0, sy1);
            var c = sk.Canvas;
            c.Translate(-bx, -by);
            if (_baseImage != null) c.DrawImage(_baseImage, lx, ly, SKSamplingOptions.Default);
            DrawSrc(c, _srcImage, final: true);
        }
        if (box.Area >= (1 << 16) && box.H >= 32)
        {
            const int StripH = 32;
            int strips = (box.H + StripH - 1) / StripH;
            Parallel.For(0, strips, i =>
            {
                int sy0 = i * StripH, sy1 = Math.Min(box.H, sy0 + StripH);
                RenderBand(sy0, sy1);
            });
        }
        else RenderBand(0, box.H);

        var oldRect = l.Rect;
        if (l.IsText) l.Rasterize();
        l.Canvas = surface;
        l.X = box.X;
        l.Y = box.Y;

        if (_origSel != null)
        {
            var srcMaskSurf = _origSel.ToSurface(_bounds, Rgb.White);
            using var maskImg = srcMaskSurf.ToImage();
            var newMask = new Mask(d.Width, d.Height);
            bool alpha8Ok = false;
            var maskBox = box.Intersect(d.Bounds);
            if (!maskBox.IsEmpty)
            {
                fixed (byte* mp = newMask.Data)
                {
                    var testInfo = new SKImageInfo(1, 1, SKColorType.Alpha8, SKAlphaType.Premul);
                    using var probe = SKSurface.Create(testInfo, (IntPtr)mp, d.Width);
                    if (probe != null)
                    {
                        alpha8Ok = true;
                        byte* mb = mp;
                        int mw = d.Width;
                        void MaskBand(int my0, int my1)
                        {
                            var info = new SKImageInfo(maskBox.W, my1 - my0, SKColorType.Alpha8, SKAlphaType.Premul);
                            using var sk = SKSurface.Create(info, (IntPtr)(mb + (long)my0 * mw + maskBox.X), mw);
                            var c = sk.Canvas;
                            c.Translate(-maskBox.X, -my0);
                            DrawSrc(c, maskImg, final: true);
                        }
                        if (maskBox.Area >= (1 << 16) && maskBox.H >= 32)
                        {
                            const int StripH = 32;
                            int strips = (maskBox.H + StripH - 1) / StripH;
                            Parallel.For(0, strips, i =>
                            {
                                int my0 = maskBox.Y + i * StripH, my1 = Math.Min(maskBox.Bottom, my0 + StripH);
                                MaskBand(my0, my1);
                            });
                        }
                        else MaskBand(maskBox.Y, maskBox.Bottom);
                    }
                }
            }
            if (!alpha8Ok && !maskBox.IsEmpty)
            {
                var ms = new Surface(maskBox.W, maskBox.H);
                using (var sk = ms.OpenCanvas())
                {
                    sk.Canvas.Translate(-maskBox.X, -maskBox.Y);
                    DrawSrc(sk.Canvas, maskImg, final: true);
                }
                newMask = Mask.FromAlpha(ms, maskBox.X, maskBox.Y, d.Width, d.Height);
            }
            GC.KeepAlive(srcMaskSurf);
            d.SetSelection(newMask);
        }

        DisposeImages();
        d.Commit("Free Transform", dirty: oldRect.Union(_lastDirty).Union(box));
        return true;
    }

    public void Cancel()
    {
        _layer.Render = null;
        DisposeImages();
        if (_hooked) _doc.Invalidate(_lastDirty.Union(_bounds));
    }

    public void Draw(SKCanvas c, MainWindow app)
    {
        Span<PointD> cs = stackalloc PointD[4];
        ComputeCorners(cs);
        var v = app.Doc!.View;
        double vx = v.X, vy = v.Y, vz = v.Zoom;
        var loop = new SKPoint[5];
        for (int i = 0; i < 4; i++)
            loop[i] = new SKPoint((float)(vx + cs[i].X * vz), (float)(vy + cs[i].Y * vz));
        loop[4] = loop[0];

        float u = (float)app.Ui;
        var accent = new SKColor(0x2f, 0x8a, 0xe0);
        using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3 * u, Color = SKColors.Black };
        c.DrawPoints(SKPointMode.Polygon, loop, paint);
        paint.StrokeWidth = u;
        paint.Color = accent;
        c.DrawPoints(SKPointMode.Polygon, loop, paint);

        double hw = _w * _sx * 0.5, hh = _h * _sy * 0.5;
        double cos = Math.Cos(_angle), sin = Math.Sin(_angle);
        for (int hx = -1; hx <= 1; hx++)
            for (int hy = -1; hy <= 1; hy++)
            {
                if (hx == 0 && hy == 0) continue;
                double lx = hx * hw, ly = hy * hh;
                float sx = (float)(vx + (_cx + lx * cos - ly * sin) * vz);
                float sy = (float)(vy + (_cy + lx * sin + ly * cos) * vz);
                var box = SKRect.Create(MathF.Round(sx - 4 * u), MathF.Round(sy - 4 * u), MathF.Round(8 * u), MathF.Round(8 * u));
                paint.Style = SKPaintStyle.Fill;
                paint.Color = SKColors.White;
                c.DrawRect(box, paint);
                paint.Style = SKPaintStyle.Stroke;
                paint.Color = accent;
                box.Inflate(-0.5f * u, -0.5f * u);
                c.DrawRect(box, paint);
            }
        var centre = new SKPoint((float)(vx + _cx * vz), (float)(vy + _cy * vz));
        c.DrawCircle(centre, 3 * u, paint);
    }
}

public sealed class TransformTool : Tool
{
    public TransformTool() => Options =
    [
        Opt.Info("transform-info", app => app.Transform?.Info() ?? ""),
        Opt.Sep(),
        Opt.Button("Apply", app => app.ApplyTransform(), primary: true),
        Opt.Button("Cancel", app => app.CancelTransform()),
    ];

    public override string Id => "transform";
    public override string Name => "Free Transform";
    public override string Icon => "move";
    public override bool Hidden => true;
    public override Cursor Cursor => Cursors.Arrow;
    public override string Hint => "Drag a handle to scale (Shift keeps proportions), drag outside to rotate (Shift snaps 15°), drag inside to move. Enter applies, Esc cancels.";

    public override bool HasOverlay(MainWindow app) => app.Transform != null;

    public override void Down(Pt p, Mods m, MainWindow app) => app.Transform?.Begin(p, app);

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        app.Transform?.DragTo(p, m);
        app.RefreshOptionInfo();
    }

    public override void Up(Pt p, Mods m, MainWindow app) => app.Transform?.EndDrag();

    public override void Hover(Pt p, Mods m, MainWindow app)
    {
        if (app.Transform is { } t) app.SetCursor(TransformSession.CursorFor(t.HitTest(p, app.Doc!.View.Zoom, app.Ui)));
    }

    public override void Overlay(SKCanvas c, MainWindow app) => app.Transform?.Draw(c, app);

    public override bool Key(Key key, Mods m, MainWindow app)
    {
        if (key == System.Windows.Input.Key.Enter) { app.ApplyTransform(); return true; }
        if (key == System.Windows.Input.Key.Escape) { app.CancelTransform(); return true; }
        return false;
    }

    public override void Cancel(MainWindow app) => app.CancelTransform();

    public override void Deactivate(MainWindow app)
    {
        if (app.Transform != null) app.ApplyTransform(restoreTool: false);
    }
}
