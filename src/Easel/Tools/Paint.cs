using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Easel.Core;
using SkiaSharp;

namespace Easel.Tools;

public sealed class StrokeOptions
{
    public double Size = 20, Hardness = 80, Opacity = 1;
    public Rgb Color;
    public bool Erase;
    /// <summary>Clone stamp: source pixels and the offset from brush to source.</summary>
    public Surface? CloneSrc;
    public int CloneOx, CloneOy;
    /// <summary>When true, CloneSrc is the live document composite; snapshot tiles lazily before they are invalidated.</summary>
    internal bool CloneLiveComp;
}

/// <summary>
/// One brush stroke. Dabs are stamped into a sparse 256×256 tiled stroke buffer backed by a
/// bounded tile pool, shown live through the layer's Render hook, and merged into the layer
/// when the stroke ends. Brush/eraser dabs use analytical AVX2 radial-falloff stamping
/// (exact subpixel + pen pressure, zero Skia P/Invoke per dab).
/// </summary>
public sealed unsafe class PaintStroke
{
    private const int TileSize = 256;
    private const int TileShift = 8;
    private const int MaxPooledTiles = 64;

    private static readonly ConcurrentBag<Surface> TilePool = new();

    private static Surface RentTile()
    {
        if (TilePool.TryTake(out var s)) { s.Clear(); return s; }
        return new Surface(TileSize, TileSize, clear: true);
    }

    private static void ReturnTile(Surface? s)
    {
        if (s != null && TilePool.Count < MaxPooledTiles) TilePool.Add(s);
    }

    private readonly Doc _doc;
    private readonly Layer _layer;
    private readonly StrokeOptions _o;
    private readonly int _txCount, _tyCount;
    private readonly Surface?[] _tiles;
    /* With a selection, _tiles stays unmasked and _maskedTiles holds the clipped copy; masking
     * in place would re-apply soft selection edges on every overlapping dab. */
    private readonly Surface?[]? _maskedTiles;
    private readonly SKImage?[] _tileImages;
    private readonly Surface?[]? _cloneSnaps;
    private readonly SKImage _layerImage;
    private readonly double _spacing;
    private readonly uint _solidColor;
    private readonly byte _alpha;
    private readonly SKBlendMode _blend;
    private (double X, double Y, double Pr)? _last;
    private double _carry;
    private (double X0, double Y0, double X1, double Y1)? _dirty;
    private RectI _total;

    public PaintStroke(Doc doc, Layer layer, StrokeOptions o)
    {
        _doc = doc;
        _layer = layer;
        _o = o;
        _txCount = (doc.Width + TileSize - 1) >> TileShift;
        _tyCount = (doc.Height + TileSize - 1) >> TileShift;
        int tileCount = _txCount * _tyCount;
        _tiles = new Surface?[tileCount];
        _maskedTiles = doc.Selection != null ? new Surface?[tileCount] : null;
        _tileImages = new SKImage?[tileCount];
        if (o.CloneLiveComp && o.CloneSrc != null)
            _cloneSnaps = new Surface?[tileCount];
        _spacing = Math.Max(0.5, o.Size * 0.1);
        _solidColor = (o.CloneSrc != null ? Rgb.White : o.Color).Premul();
        _alpha = (byte)Math.Round(Math.Clamp(o.Opacity, 0, 1) * 255);
        _blend = o.Erase ? SKBlendMode.DstOut : SKBlendMode.SrcOver;
        _layerImage = layer.Canvas.ToImage(opaqueHint: true);

        layer.Render = c =>
        {
            c.DrawImage(_layerImage, layer.X, layer.Y, SKSamplingOptions.Default);
            var cb = c.LocalClipBounds;
            int tx0 = Math.Max(0, (int)Math.Floor(cb.Left) >> TileShift);
            int ty0 = Math.Max(0, (int)Math.Floor(cb.Top) >> TileShift);
            int tx1 = Math.Min(_txCount - 1, ((int)Math.Ceiling(cb.Right) - 1) >> TileShift);
            int ty1 = Math.Min(_tyCount - 1, ((int)Math.Ceiling(cb.Bottom) - 1) >> TileShift);
            if (tx0 > tx1 || ty0 > ty1) return;
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(_alpha), BlendMode = _blend };
            for (int ty = ty0; ty <= ty1; ty++)
            {
                int rowOff = ty * _txCount;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    var img = _tileImages[rowOff + tx];
                    if (img != null) c.DrawImage(img, tx << TileShift, ty << TileShift, SKSamplingOptions.Default, paint);
                }
            }
        };
    }

    private Surface GetOrCreateTile(int idx)
    {
        var t = _tiles[idx];
        if (t == null)
        {
            t = RentTile();
            _tiles[idx] = t;
            if (_maskedTiles == null) _tileImages[idx] = t.ToImage();
        }
        return t;
    }

    private void Stamp(double x, double y, double pr)
    {
        double size = _o.CloneSrc != null ? _o.Size : Math.Max(1.0, _o.Size * pr);
        double r = size * 0.5;
        double pad = _o.Hardness >= 100 ? r + 1.0 : r + 0.5;
        if (_o.Size <= 1.5 && pr >= 0.99 && _o.CloneSrc == null)
        {
            int px = (int)Math.Floor(x), py = (int)Math.Floor(y);
            if ((uint)px < (uint)_doc.Width && (uint)py < (uint)_doc.Height)
            {
                int idx = (py >> TileShift) * _txCount + (px >> TileShift);
                var tile = GetOrCreateTile(idx);
                tile.Row(py & (TileSize - 1))[px & (TileSize - 1)] = _solidColor;
                ExpandDirty(px, py, px + 1, py + 1);
            }
            return;
        }

        int bx0 = Math.Max(0, (int)Math.Floor(x - pad));
        int by0 = Math.Max(0, (int)Math.Floor(y - pad));
        int bx1 = Math.Min(_doc.Width, (int)Math.Ceiling(x + pad));
        int by1 = Math.Min(_doc.Height, (int)Math.Ceiling(y + pad));
        if (bx0 >= bx1 || by0 >= by1) return;

        int tx0 = bx0 >> TileShift, ty0 = by0 >> TileShift;
        int tx1 = (bx1 - 1) >> TileShift, ty1 = (by1 - 1) >> TileShift;

        float cx = (float)x, cy = (float)y;
        float rf = (float)r;
        bool hard = _o.Hardness >= 100;
        float rOuter = hard ? rf + 0.5f : rf;
        float rInner = hard ? Math.Max(0f, rf - 0.5f) : rf * (float)Math.Clamp(_o.Hardness / 100.0, 0, 0.99);
        float invFeather = rOuter > rInner ? 1f / (rOuter - rInner) : 1e6f;
        float rOuter2 = rOuter * rOuter;
        float rInner2 = rInner * rInner;

        if (_o.CloneSrc != null)
        {
            StampCloneAnalytical(bx0, by0, bx1, by1, tx0, ty0, tx1, ty1, cx, cy, rOuter, rOuter2, rInner2, invFeather);
        }
        else
        {
            uint solid = _solidColor;
            int cr = _o.Color.R, cg = _o.Color.G, cb = _o.Color.B;
            bool avx2 = Avx2.IsSupported;
            for (int ty = ty0; ty <= ty1; ty++)
            {
                int tileY = ty << TileShift;
                int ly0 = Math.Max(by0, tileY) - tileY;
                int ly1 = Math.Min(by1, tileY + TileSize) - tileY;
                int rowIdx = ty * _txCount;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int tileX = tx << TileShift;
                    int lx0 = Math.Max(bx0, tileX) - tileX;
                    int lx1 = Math.Min(bx1, tileX + TileSize) - tileX;
                    var tile = GetOrCreateTile(rowIdx + tx);
                    StampSolidTile(tile, tileX, tileY, lx0, ly0, lx1, ly1, cx, cy, rOuter, rOuter2, rInner2, invFeather, solid, cr, cg, cb, avx2);
                }
            }
        }
        ExpandDirty(bx0, by0, bx1, by1);
    }

    private void ExpandDirty(double x0, double y0, double x1, double y1)
    {
        _dirty = _dirty is { } d
            ? (Math.Min(d.X0, x0), Math.Min(d.Y0, y0), Math.Max(d.X1, x1), Math.Max(d.Y1, y1))
            : (x0, y0, x1, y1);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void StampSolidTile(
        Surface tile, int tileX, int tileY, int lx0, int ly0, int lx1, int ly1,
        float cx, float cy, float rOuter, float rOuter2, float rInner2, float invFeather,
        uint solid, int cr, int cg, int cb, bool avx2)
    {
        var vOffsets = Vector256.Create(0.5f, 1.5f, 2.5f, 3.5f, 4.5f, 5.5f, 6.5f, 7.5f);
        var vCx = Vector256.Create(cx);
        var vROuter = Vector256.Create(rOuter);
        var vROuter2 = Vector256.Create(rOuter2);
        var vRInner2 = Vector256.Create(rInner2);
        var vInvF = Vector256.Create(invFeather);
        var vZero = Vector256<float>.Zero;
        var vOne = Vector256.Create(1f);
        var v255 = Vector256.Create(255f);
        var vHalf = Vector256.Create(0.5f);
        var vSolid = Vector256.Create(solid);
        int* ap = stackalloc int[8];

        for (int ly = ly0; ly < ly1; ly++)
        {
            float dy = (tileY + ly) + 0.5f - cy;
            float dy2 = dy * dy;
            if (dy2 >= rOuter2) continue;
            uint* row = tile.Row(ly);
            int lx = lx0;
            if (avx2 && lx1 - lx >= 8)
            {
                var vDy2 = Vector256.Create(dy2);
                for (; lx <= lx1 - 8; lx += 8)
                {
                    var vDx = Avx.Subtract(Avx.Add(Vector256.Create((float)(tileX + lx)), vOffsets), vCx);
                    var vD2 = Avx.Add(Avx.Multiply(vDx, vDx), vDy2);
                    var inOuter = Avx.CompareLessThan(vD2, vROuter2);
                    int outerMask = Avx.MoveMask(inOuter);
                    if (outerMask == 0) continue;

                    var inInner = Avx.CompareLessThanOrEqual(vD2, vRInner2);
                    if (Avx.MoveMask(inInner) == 0xFF)
                    {
                        Vector256.Store(vSolid, row + lx);
                        continue;
                    }

                    var dist = Avx.Sqrt(vD2);
                    var cov = Avx.Min(vOne, Avx.Max(vZero, Avx.Multiply(Avx.Subtract(vROuter, dist), vInvF)));
                    var aInt = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(cov, v255), vHalf));
                    Vector256.Store(aInt, ap);
                    for (int k = 0; k < 8; k++)
                    {
                        uint a = (uint)ap[k];
                        if (a == 0) continue;
                        if (a >= 255) { row[lx + k] = solid; continue; }
                        uint oldA = row[lx + k] >> 24;
                        uint newA = a + Px.Mul255(oldA, 255 - a);
                        row[lx + k] = newA >= 255 ? solid : Px.Pack(cr, cg, cb, (int)newA);
                    }
                }
            }
            for (; lx < lx1; lx++)
            {
                float dx = (tileX + lx) + 0.5f - cx;
                float d2 = dx * dx + dy2;
                if (d2 >= rOuter2) continue;
                if (d2 <= rInner2) { row[lx] = solid; continue; }
                float cov = (rOuter - MathF.Sqrt(d2)) * invFeather;
                uint a = (uint)(Math.Clamp(cov, 0f, 1f) * 255f + 0.5f);
                if (a == 0) continue;
                if (a >= 255) { row[lx] = solid; continue; }
                uint oldA = row[lx] >> 24;
                uint newA = a + Px.Mul255(oldA, 255 - a);
                row[lx] = newA >= 255 ? solid : Px.Pack(cr, cg, cb, (int)newA);
            }
        }
    }

    private void StampCloneAnalytical(
        int bx0, int by0, int bx1, int by1, int tx0, int ty0, int tx1, int ty1,
        float cx, float cy, float rOuter, float rOuter2, float rInner2, float invFeather)
    {
        var src = _o.CloneSrc!;
        int sw = src.Width, sh = src.Height;
        int ox = _o.CloneOx, oy = _o.CloneOy;

        for (int ty = ty0; ty <= ty1; ty++)
        {
            int tileY = ty << TileShift;
            int yStart = Math.Max(by0, tileY);
            int yEnd = Math.Min(by1, tileY + TileSize);
            // Hoist Y source-bounds clamping out of inner loop.
            yStart = Math.Max(yStart, -oy);
            yEnd = Math.Min(yEnd, sh - oy);
            if (yStart >= yEnd) continue;
            int rowIdx = ty * _txCount;
            for (int tx = tx0; tx <= tx1; tx++)
            {
                int tileX = tx << TileShift;
                int xStart = Math.Max(bx0, tileX);
                int xEnd = Math.Min(bx1, tileX + TileSize);
                xStart = Math.Max(xStart, -ox);
                xEnd = Math.Min(xEnd, sw - ox);
                if (xStart >= xEnd) continue;

                var tile = GetOrCreateTile(rowIdx + tx);
                for (int dy = yStart; dy < yEnd; dy++)
                {
                    float fdy = dy + 0.5f - cy;
                    float dy2 = fdy * fdy;
                    if (dy2 >= rOuter2) continue;
                    int sy = dy + oy;
                    uint* dstRow = tile.Row(dy - tileY);
                    uint* srcRow = src.Row(sy);
                    for (int dx = xStart; dx < xEnd; dx++)
                    {
                        float fdx = dx + 0.5f - cx;
                        float d2 = fdx * fdx + dy2;
                        if (d2 >= rOuter2) continue;
                        uint ta = d2 <= rInner2 ? 255u : (uint)(Math.Clamp((rOuter - MathF.Sqrt(d2)) * invFeather, 0f, 1f) * 255f + 0.5f);
                        if (ta == 0) continue;
                        int sx = dx + ox;
                        uint sp;
                        if (_cloneSnaps != null)
                        {
                            int sidx = (sy >> TileShift) * _txCount + (sx >> TileShift);
                            var snap = _cloneSnaps[sidx];
                            sp = snap != null ? snap.Row(sy & (TileSize - 1))[sx & (TileSize - 1)] : srcRow[sx];
                        }
                        else sp = srcRow[sx];
                        if (sp == 0) continue;
                        if (ta != 255) sp = Px.Scale(sp, ta);
                        uint sa = sp >> 24;
                        int lx = dx - tileX;
                        if (sa == 255) { dstRow[lx] = sp; continue; }
                        uint dp = dstRow[lx];
                        dstRow[lx] = sp + Px.Scale(dp, 255 - sa);
                    }
                }
            }
        }
    }

    public void LineTo(double x, double y, double pr = 1)
    {
        if (_last is not { } l)
        {
            Stamp(x, y, pr);
            _last = (x, y, pr);
            Flush();
            return;
        }
        double dx = x - l.X, dy = y - l.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist <= 0) return;
        double d0 = _spacing - _carry;
        while (d0 <= dist)
        {
            double t = d0 / dist;
            Stamp(l.X + dx * t, l.Y + dy * t, l.Pr + (pr - l.Pr) * t);
            d0 += _spacing;
        }
        _carry = Math.Max(0, dist - (d0 - _spacing));
        _last = (x, y, pr);
        Flush();
    }

    /// <summary>Refresh selection-clipped tiles for the freshly painted area and mark it for recompositing.</summary>
    private void Flush()
    {
        if (_dirty is not { } r) return;
        _dirty = null;
        var rect = RectI.Outset(r.X0 - 1, r.Y0 - 1, r.X1 + 1, r.Y1 + 1).Intersect(_doc.Bounds);
        if (rect.IsEmpty) return;

        int tx0 = rect.X >> TileShift, ty0 = rect.Y >> TileShift;
        int tx1 = (rect.Right - 1) >> TileShift, ty1 = (rect.Bottom - 1) >> TileShift;

        // If sampling all layers, snapshot any composite tile about to be overwritten before invalidating it.
        if (_cloneSnaps != null && _o.CloneSrc != null)
        {
            var src = _o.CloneSrc;
            for (int ty = ty0; ty <= ty1; ty++)
            {
                int rowOff = ty * _txCount;
                int tileY = ty << TileShift;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int idx = rowOff + tx;
                    if (_cloneSnaps[idx] != null) continue;
                    var snap = RentTile();
                    snap.CopyFrom(src, -(tx << TileShift), -tileY);
                    _cloneSnaps[idx] = snap;
                }
            }
        }

        if (_maskedTiles != null && _doc.Selection is { } sel)
        {
            fixed (byte* mp = sel.Data)
            {
                int mw = sel.Width;
                for (int ty = ty0; ty <= ty1; ty++)
                {
                    int tileY = ty << TileShift;
                    int y0 = Math.Max(rect.Y, tileY) - tileY;
                    int y1 = Math.Min(rect.Bottom, tileY + TileSize) - tileY;
                    int rowOff = ty * _txCount;
                    for (int tx = tx0; tx <= tx1; tx++)
                    {
                        int idx = rowOff + tx;
                        var srcTile = _tiles[idx];
                        if (srcTile == null) continue;
                        var dstTile = _maskedTiles[idx];
                        if (dstTile == null)
                        {
                            dstTile = RentTile();
                            _maskedTiles[idx] = dstTile;
                            _tileImages[idx] = dstTile.ToImage();
                        }
                        int tileX = tx << TileShift;
                        int x0 = Math.Max(rect.X, tileX) - tileX;
                        int x1 = Math.Min(rect.Right, tileX + TileSize) - tileX;
                        for (int ly = y0; ly < y1; ly++)
                        {
                            uint* s = srcTile.Row(ly) + x0;
                            uint* d = dstTile.Row(ly) + x0;
                            byte* m = mp + (long)(tileY + ly) * mw + (tileX + x0);
                            int len = x1 - x0;
                            for (int i = 0; i < len; i++)
                            {
                                uint a = m[i], p = s[i];
                                d[i] = a == 255 || p == 0 ? p : a == 0 ? 0 : Px.Scale(p, a);
                            }
                        }
                    }
                }
            }
        }

        _total = _total.IsEmpty ? rect : _total.Union(rect);
        _doc.Invalidate(rect);
    }

    public void Finish(string label)
    {
        var l = _layer;
        l.Render = null;
        if (_total.IsEmpty)
        {
            DisposeResources();
            return;
        }
        if (l.IsText) l.Rasterize();
        var target = _o.Erase
            ? l.Mutable()
            : l.CoverRect(_total.X, _total.Y, _total.Right, _total.Bottom);

        var paintRect = _total.Intersect(l.Rect);
        if (!paintRect.IsEmpty)
        {
            int tx0 = paintRect.X >> TileShift, ty0 = paintRect.Y >> TileShift;
            int tx1 = (paintRect.Right - 1) >> TileShift, ty1 = (paintRect.Bottom - 1) >> TileShift;
            int lx = l.X, ly = l.Y;
            var imgs = _tileImages;
            byte alpha = _alpha;
            var blend = _blend;

            void BlendBand(int y0, int y1)
            {
                using var sk = target.OpenBand(y0 - ly, y1 - ly);
                var c = sk.Canvas;
                c.Translate(-lx, -ly);
                c.ClipRect(new SKRect(paintRect.X, y0, paintRect.Right, y1));
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha), BlendMode = blend };
                int bty0 = y0 >> TileShift, bty1 = (y1 - 1) >> TileShift;
                for (int ty = bty0; ty <= bty1; ty++)
                {
                    int rowOff = ty * _txCount;
                    for (int tx = tx0; tx <= tx1; tx++)
                    {
                        var img = imgs[rowOff + tx];
                        if (img != null) c.DrawImage(img, tx << TileShift, ty << TileShift, SKSamplingOptions.Default, paint);
                    }
                }
            }

            if (paintRect.Area >= (1 << 16) && paintRect.H >= 32)
            {
                const int StripH = 32;
                int strips = (paintRect.H + StripH - 1) / StripH;
                Parallel.For(0, strips, s =>
                {
                    int y0 = paintRect.Y + s * StripH;
                    int y1 = Math.Min(paintRect.Bottom, y0 + StripH);
                    BlendBand(y0, y1);
                });
            }
            else
            {
                BlendBand(paintRect.Y, paintRect.Bottom);
            }
        }

        DisposeResources();
        // Live preview already composited _comp (or _dirty still holds any uncomposited flush rect).
        _doc.Commit(label, dirty: RectI.Empty);
    }

    public void Cancel()
    {
        _layer.Render = null;
        DisposeResources();
        if (!_total.IsEmpty) _doc.Invalidate(_total);
    }

    private void DisposeResources()
    {
        _layerImage.Dispose();
        for (int i = 0; i < _tileImages.Length; i++)
        {
            _tileImages[i]?.Dispose();
            _tileImages[i] = null;
        }
        GC.KeepAlive(_layer.Canvas);
        for (int i = 0; i < _tiles.Length; i++)
        {
            if (_tiles[i] != null) { ReturnTile(_tiles[i]); _tiles[i] = null; }
            if (_maskedTiles != null && _maskedTiles[i] != null) { ReturnTile(_maskedTiles[i]); _maskedTiles[i] = null; }
            if (_cloneSnaps != null && _cloneSnaps[i] != null) { ReturnTile(_cloneSnaps[i]); _cloneSnaps[i] = null; }
        }
    }
}

public abstract class PaintTool : Tool
{
    protected PaintStroke? Stroke;
    private (double X, double Y, int DocId, int Rev)? _lastPt;

    public override bool BrushCursor => true;
    protected abstract string Label { get; }
    protected abstract PaintStroke? MakeStroke(MainWindow app, Layer l, Mods m, Pt p);

    protected static Opt[] BrushOpts() =>
    [
        Opt.Range("size", "Size", 1, 500, 20, "px"),
        Opt.Range("hardness", "Hardness", 0, 100, 80, "%"),
        Opt.Range("opacity", "Opacity", 1, 100, 100, "%"),
    ];

    public bool Painting => Stroke != null;

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        var l = ToolUtil.RequireLayer(app, paint: true);
        if (l == null) return;
        Stroke = MakeStroke(app, l, m, p);
        if (Stroke == null) return;
        var d = app.Doc!;
        if (m.Shift && _lastPt is { } lp && lp.DocId == d.Id && lp.Rev == d.GeomRev) Stroke.LineTo(lp.X, lp.Y, 1);
        Stroke.LineTo(p.X, p.Y, p.Pressure);
    }

    public override void Move(Pt p, Mods m, MainWindow app) => Stroke?.LineTo(p.X, p.Y, p.Pressure);

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        if (Stroke == null) return;
        _lastPt = (p.X, p.Y, app.Doc!.Id, app.Doc!.GeomRev);
        var s = Stroke;
        Stroke = null;
        s.Finish(Label);
    }

    public override void Cancel(MainWindow app)
    {
        Stroke?.Cancel();
        Stroke = null;
    }
}

public sealed class BrushTool : PaintTool
{
    public BrushTool() => Options = BrushOpts();
    public override string Id => "brush";
    public override string Name => "Brush";
    public override string Hotkey => "B";
    protected override string Label => "Brush";
    public override string Hint => "Paint with the foreground colour. Shift+click draws a straight line. [ and ] change the size. Pen pressure supported.";

    protected override PaintStroke MakeStroke(MainWindow app, Layer l, Mods m, Pt p) =>
        new(app.Doc!, l, new StrokeOptions { Size = N("size"), Hardness = N("hardness"), Opacity = N("opacity") / 100, Color = app.Fg });
}

public sealed class EraserTool : PaintTool
{
    public EraserTool() => Options = BrushOpts();
    public override string Id => "eraser";
    public override string Name => "Eraser";
    public override string Hotkey => "E";
    protected override string Label => "Eraser";
    public override string Hint => "Erase to transparency. Shift+click erases a straight line. [ and ] change the size.";

    protected override PaintStroke MakeStroke(MainWindow app, Layer l, Mods m, Pt p) =>
        new(app.Doc!, l, new StrokeOptions { Size = N("size"), Hardness = N("hardness"), Opacity = N("opacity") / 100, Color = Rgb.Black, Erase = true });
}

public sealed class CloneTool : PaintTool
{
    private (double X, double Y, int DocId, int Rev)? _source;
    private (int X, int Y)? _offset;

    public CloneTool() => Options = [.. BrushOpts(), Opt.Check("aligned", "Aligned", true), Opt.Check("sampleAll", "Sample all layers", false)];

    public override string Id => "clone";
    public override string Name => "Clone Stamp";
    public override string Hotkey => "S";
    protected override string Label => "Clone Stamp";
    public override string Hint => "Alt+click to set the source point, then paint to copy pixels from there.";

    private bool SourceValid(MainWindow app) => _source is { } s && app.Doc != null && s.DocId == app.Doc.Id && s.Rev == app.Doc.GeomRev;

    public override bool HasOverlay(MainWindow app) => (Stroke != null && app.Hover != null && _offset != null) || (Stroke == null && SourceValid(app));

    protected override PaintStroke? MakeStroke(MainWindow app, Layer l, Mods m, Pt p)
    {
        var d = app.Doc!;
        if (m.Alt)
        {
            _source = (p.X, p.Y, d.Id, d.GeomRev);
            _offset = null;
            app.Toast("Clone source set");
            return null;
        }
        if (!SourceValid(app))
        {
            _source = null;
            app.Toast("Alt+click to set a clone source first.");
            return null;
        }
        if (_offset == null || !B("aligned"))
            _offset = ((int)Math.Round(_source!.Value.X - p.X), (int)Math.Round(_source.Value.Y - p.Y));

        bool sampleAll = B("sampleAll");
        Surface src;
        int ox, oy;
        if (sampleAll)
        {
            src = d.Composite();
            ox = _offset.Value.X;
            oy = _offset.Value.Y;
        }
        else
        {
            // Read l.Canvas directly without allocating a 48 MB DocCanvas copy!
            src = l.Canvas;
            ox = _offset.Value.X - l.X;
            oy = _offset.Value.Y - l.Y;
        }
        return new PaintStroke(d, l, new StrokeOptions
        {
            Size = N("size"), Hardness = N("hardness"), Opacity = N("opacity") / 100, Color = Rgb.White,
            CloneSrc = src, CloneOx = ox, CloneOy = oy, CloneLiveComp = sampleAll,
        });
    }

    public override void Overlay(SKCanvas c, MainWindow app)
    {
        (double X, double Y)? q = null;
        if (Stroke != null && app.Hover is { } h && _offset is { } o) q = (h.X + o.X, h.Y + o.Y);
        else if (Stroke == null && SourceValid(app)) q = (_source!.Value.X, _source.Value.Y);
        if (q == null) return;
        var s = app.ToScreen(q.Value.X, q.Value.Y);
        float k = (float)(8 * app.Ui);
        ToolUtil.HaloLine(c, new SKPoint(s.X - k, s.Y), new SKPoint(s.X + k, s.Y), app.Ui);
        ToolUtil.HaloLine(c, new SKPoint(s.X, s.Y - k), new SKPoint(s.X, s.Y + k), app.Ui);
    }
}

public sealed class BucketTool : Tool
{
    public BucketTool() => Options =
    [
        Opt.Range("tolerance", "Tolerance", 0, 255, 32),
        Opt.Range("opacity", "Opacity", 1, 100, 100, "%"),
        Opt.Check("contiguous", "Contiguous", true),
        Opt.Check("sampleAll", "Sample all layers", false),
    ];

    public override string Id => "bucket";
    public override string Name => "Paint Bucket";
    public override string Hotkey => "G";
    public override string Hint => "Click to fill similar colours with the foreground colour.";

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        var d = app.Doc!;
        var l = ToolUtil.RequireLayer(app, paint: true);
        if (l == null) return;
        int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
        if (x < 0 || y < 0 || x >= d.Width || y >= d.Height) return;
        bool sampleAll = B("sampleAll");
        Mask fill = sampleAll
            ? SurfaceOps.FloodMask(d.Composite(), x, y, (int)N("tolerance"), B("contiguous"), out var bounds, 0, 0, d.Width, d.Height)
            : SurfaceOps.FloodMask(l.Canvas, x, y, (int)N("tolerance"), B("contiguous"), out bounds, l.X, l.Y, d.Width, d.Height);
        if (bounds.IsEmpty) return;

        if (d.Selection is { } sel && d.SelInfo is { } si)
        {
            var clip = bounds.Intersect(si.CoverBounds);
            if (clip.IsEmpty) return;
            int w = d.Width;
            byte[] dst = fill.Data, selData = sel.Data;
            int minX = clip.Right, minY = clip.Bottom, maxX = -1, maxY = -1;
            for (int rowY = clip.Y; rowY < clip.Bottom; rowY++)
            {
                int o = rowY * w;
                int rMin = clip.Right, rMax = -1;
                for (int i = clip.X; i < clip.Right; i++)
                {
                    byte v = dst[o + i] != 0 ? selData[o + i] : (byte)0;
                    dst[o + i] = v;
                    if (v != 0) { if (i < rMin) rMin = i; rMax = i; }
                }
                if (rMax >= 0)
                {
                    if (rMin < minX) minX = rMin;
                    if (rMax > maxX) maxX = rMax;
                    if (rowY < minY) minY = rowY;
                    if (rowY > maxY) maxY = rowY;
                }
            }
            if (maxX < 0) return;
            bounds = new RectI(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        if (l.IsText) l.Rasterize();
        var target = l.CoverRect(bounds.X, bounds.Y, bounds.Right, bounds.Bottom);
        target.FillMasked(fill, -l.X, -l.Y, app.Fg, N("opacity") / 100, bounds.Offset(-l.X, -l.Y));
        d.Commit("Paint Bucket", dirty: bounds);
    }
}

public sealed unsafe class GradientTool : Tool
{
    private sealed class State
    {
        public Pt A, B;
        public required Layer Layer;
        public required SKImage LayerImage;
        public Surface? Image;
        public SKImage? GradImage;
        public RectI Roi;
        public byte Alpha;
    }

    private State? _s;
    private Surface? _buffer;

    public GradientTool() => Options =
    [
        Opt.Select("type", "Type", "linear", ("linear", "Linear"), ("radial", "Radial")),
        Opt.Select("colors", "Colours", "fgbg", ("fgbg", "Foreground → Background"), ("fgtr", "Foreground → Transparent")),
        Opt.Check("reverse", "Reverse", false),
        Opt.Range("opacity", "Opacity", 1, 100, 100, "%"),
    ];

    public override string Id => "gradient";
    public override string Name => "Gradient";
    public override string Hotkey => "G";
    public override string Hint => "Drag to draw a gradient from the foreground to the background colour. Shift snaps to 45°.";

    public override bool HasOverlay(MainWindow app) => _s != null;

    private static double Dist(Pt a, Pt b) => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        var d = app.Doc!;
        var l = ToolUtil.RequireLayer(app, paint: true);
        if (l == null) return;
        var roi = d.SelInfo?.CoverBounds.Intersect(d.Bounds) ?? d.Bounds;
        var s = _s = new State
        {
            A = p, B = p, Layer = l,
            LayerImage = l.Canvas.ToImage(opaqueHint: true),
            Roi = roi,
            Alpha = (byte)Math.Round(N("opacity") / 100 * 255),
        };
        l.Render = c =>
        {
            c.DrawImage(s.LayerImage, l.X, l.Y, SKSamplingOptions.Default);
            if (s.GradImage == null) return;
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(s.Alpha) };
            c.DrawImage(s.GradImage, s.Roi.X, s.Roi.Y, SKSamplingOptions.Default, paint);
        };
    }

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        if (_s is not { } s) return;
        s.B = m.Shift ? ToolUtil.Constrain(s.A, p, angles: true) : p;
        if (Dist(s.A, s.B) < 1 || s.Roi.IsEmpty)
        {
            s.Image = null;
            s.GradImage?.Dispose();
            s.GradImage = null;
        }
        else
        {
            var img = RenderGradient(app, s.A, s.B, s.Roi);
            if (!ReferenceEquals(s.Image, img))
            {
                s.GradImage?.Dispose();
                s.Image = img;
                s.GradImage = img.ToImage(opaqueHint: true);
            }
        }
        app.Doc!.Invalidate(s.Roi);
    }

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        var s = _s;
        _s = null;
        if (s == null) return;
        var d = app.Doc!;
        var l = s.Layer;
        l.Render = null;
        if (Dist(s.A, s.B) < 1 || s.Roi.IsEmpty)
        {
            DisposeState(s);
            _buffer = null;
            d.Invalidate(s.Roi);
            return;
        }
        // Reuse the already-rendered s.Image instead of re-rendering all pixels!
        var g = s.Image ?? RenderGradient(app, s.A, s.B, s.Roi);
        var gradImg = s.GradImage ?? g.ToImage(opaqueHint: true);
        var roi = s.Roi;
        if (l.IsText) l.Rasterize();
        var target = l.CoverRect(roi.X, roi.Y, roi.Right, roi.Bottom);
        int lx = l.X, ly = l.Y;
        byte alpha = s.Alpha;
        var paintRect = roi.Intersect(l.Rect);
        if (!paintRect.IsEmpty)
        {
            void BlendBand(int y0, int y1)
            {
                using var sk = target.OpenBand(y0 - ly, y1 - ly);
                var c = sk.Canvas;
                c.Translate(-lx, -ly);
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
                c.DrawImage(gradImg, roi.X, roi.Y, SKSamplingOptions.Default, paint);
            }
            if (paintRect.Area >= (1 << 16) && paintRect.H >= 32)
            {
                const int StripH = 32;
                int strips = (paintRect.H + StripH - 1) / StripH;
                Parallel.For(0, strips, idx =>
                {
                    int y0 = paintRect.Y + idx * StripH;
                    int y1 = Math.Min(paintRect.Bottom, y0 + StripH);
                    BlendBand(y0, y1);
                });
            }
            else BlendBand(paintRect.Y, paintRect.Bottom);
        }

        if (!ReferenceEquals(gradImg, s.GradImage)) gradImg.Dispose();
        DisposeState(s);
        _buffer = null; // don't keep a large buffer alive between drags
        d.Commit("Gradient", dirty: RectI.Empty);
    }

    private static void DisposeState(State s)
    {
        s.GradImage?.Dispose();
        s.LayerImage.Dispose();
        GC.KeepAlive(s.Layer.Canvas);
        if (s.Image != null) GC.KeepAlive(s.Image);
    }

    /// <summary>Direct parallel AVX2 linear/radial gradient fused with selection masking, scoped to ROI.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Surface RenderGradient(MainWindow app, Pt a, Pt b, RectI roi)
    {
        var d = app.Doc!;
        if (_buffer == null || _buffer.Width != roi.W || _buffer.Height != roi.H)
            _buffer = new Surface(roi.W, roi.H, clear: false);
        var buf = _buffer;

        bool fgtr = S("colors") == "fgtr";
        Rgb ca = app.Fg, cb = fgtr ? app.Fg : app.Bg;
        float r0 = ca.R, g0 = ca.G, b0 = ca.B, a0 = 255f;
        float r1 = cb.R, g1 = cb.G, b1 = cb.B, a1 = fgtr ? 0f : 255f;
        if (B("reverse")) (r0, g0, b0, a0, r1, g1, b1, a1) = (r1, g1, b1, a1, r0, g0, b0, a0);
        float dr = r1 - r0, dg = g1 - g0, db = b1 - b0, da = a1 - a0;

        bool radial = S("type") == "radial";
        float ax = (float)a.X, ay = (float)a.Y;
        float dx = (float)(b.X - a.X), dy = (float)(b.Y - a.Y);
        float len2 = dx * dx + dy * dy;
        float invLen2 = len2 > 1e-8f ? 1f / len2 : 0f;
        float invRad = len2 > 1e-8f ? 1f / MathF.Sqrt(len2) : 0f;
        float stepX = dx * invLen2;

        var sel = d.Selection;
        bool opaqueOut = !fgtr && sel == null;
        int mw = sel?.Width ?? 0;
        byte[]? selData = sel?.Data;
        bool avx2 = Avx2.IsSupported;

        const int StripH = 16;
        int strips = (roi.H + StripH - 1) / StripH;
        Parallel.For(0, strips, si =>
        {
            int ly0 = si * StripH, ly1 = Math.Min(roi.H, ly0 + StripH);
            var vOff = Vector256.Create(0.5f, 1.5f, 2.5f, 3.5f, 4.5f, 5.5f, 6.5f, 7.5f);
            var vZero = Vector256<float>.Zero;
            var vOne = Vector256.Create(1f);
            var vHalf = Vector256.Create(0.5f);
            var vR0 = Vector256.Create(r0);
            var vG0 = Vector256.Create(g0);
            var vB0 = Vector256.Create(b0);
            var vA0 = Vector256.Create(a0);
            var vDr = Vector256.Create(dr);
            var vDg = Vector256.Create(dg);
            var vDb = Vector256.Create(db);
            var vDa = Vector256.Create(da);
            var vInv255 = Vector256.Create(1f / 255f);
            var vStepX = Vector256.Create(stepX);
            var vAx = Vector256.Create(ax);
            var vInvRad = Vector256.Create(invRad);
            var vAlphaFF = Vector256.Create(unchecked((int)0xFF000000));

            fixed (byte* mp = selData)
            {
                for (int ly = ly0; ly < ly1; ly++)
                {
                    int docY = roi.Y + ly;
                    float py = docY + 0.5f - ay;
                    float baseT = py * dy * invLen2;
                    float py2 = py * py;
                    uint* dst = buf.Row(ly);
                    byte* mRow = mp != null ? mp + (long)docY * mw + roi.X : null;

                    int lx = 0;
                    if (avx2 && roi.W >= 8)
                    {
                        var vPy2 = Vector256.Create(py2);
                        for (; lx <= roi.W - 8; lx += 8)
                        {
                            var vPx = Avx.Subtract(Avx.Add(Vector256.Create((float)(roi.X + lx)), vOff), vAx);
                            Vector256<float> t = radial
                                ? Avx.Multiply(Avx.Sqrt(Avx.Add(Avx.Multiply(vPx, vPx), vPy2)), vInvRad)
                                : Avx.Add(Vector256.Create(baseT), Avx.Multiply(vPx, vStepX));
                            t = Avx.Min(vOne, Avx.Max(vZero, t));

                            var vr = Avx.Add(vR0, Avx.Multiply(vDr, t));
                            var vg = Avx.Add(vG0, Avx.Multiply(vDg, t));
                            var vb = Avx.Add(vB0, Avx.Multiply(vDb, t));

                            if (opaqueOut)
                            {
                                var ir = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(vr, vHalf));
                                var ig = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(vg, vHalf));
                                var ib = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(vb, vHalf));
                                var px = Avx2.Or(vAlphaFF, Avx2.Or(Avx2.ShiftLeftLogical(ir, 16), Avx2.Or(Avx2.ShiftLeftLogical(ig, 8), ib)));
                                Vector256.Store(px.AsUInt32(), dst + lx);
                            }
                            else
                            {
                                var va = Avx.Add(vA0, Avx.Multiply(vDa, t));
                                if (mRow != null)
                                {
                                    var mBytes = Vector128.CreateScalarUnsafe(*(ulong*)(mRow + lx)).AsByte();
                                    var mInt = Avx2.ConvertToVector256Int32(mBytes);
                                    va = Avx.Multiply(Avx.Multiply(va, Avx.ConvertToVector256Single(mInt)), vInv255);
                                }
                                var scale = Avx.Multiply(va, vInv255);
                                var ia = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(va, vHalf));
                                var ir = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(vr, scale), vHalf));
                                var ig = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(vg, scale), vHalf));
                                var ib = Avx.ConvertToVector256Int32WithTruncation(Avx.Add(Avx.Multiply(vb, scale), vHalf));
                                var px = Avx2.Or(Avx2.ShiftLeftLogical(ia, 24),
                                    Avx2.Or(Avx2.ShiftLeftLogical(ir, 16), Avx2.Or(Avx2.ShiftLeftLogical(ig, 8), ib)));
                                Vector256.Store(px.AsUInt32(), dst + lx);
                            }
                        }
                    }

                    for (; lx < roi.W; lx++)
                    {
                        float px = (roi.X + lx) + 0.5f - ax;
                        float t = radial
                            ? MathF.Sqrt(px * px + py2) * invRad
                            : baseT + px * stepX;
                        t = Math.Clamp(t, 0f, 1f);
                        float cr = r0 + dr * t, cg = g0 + dg * t, cb2 = b0 + db * t, ca2 = a0 + da * t;
                        if (mRow != null) ca2 *= mRow[lx] * (1f / 255f);
                        int ia = (int)(ca2 + 0.5f);
                        dst[lx] = Px.Pack((int)(cr + 0.5f), (int)(cg + 0.5f), (int)(cb2 + 0.5f), ia);
                    }
                }
            }
        });

        buf.MarkOpaque(opaqueOut);
        return buf;
    }

    public override void Overlay(SKCanvas c, MainWindow app)
    {
        if (_s is not { } s) return;
        SKPoint a = app.ToScreen(s.A.X, s.A.Y), b = app.ToScreen(s.B.X, s.B.Y);
        ToolUtil.HaloLine(c, a, b, app.Ui);
        using var paint = new SKPaint { IsAntialias = true };
        DrawHandle(c, a, paint, (float)app.Ui);
        DrawHandle(c, b, paint, (float)app.Ui);
    }

    private static void DrawHandle(SKCanvas c, SKPoint q, SKPaint paint, float u)
    {
        paint.Style = SKPaintStyle.Fill;
        paint.Color = SKColors.White;
        c.DrawCircle(q, 4 * u, paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = u;
        paint.Color = SKColors.Black;
        c.DrawCircle(q, 4 * u, paint);
    }

    public override void Cancel(MainWindow app)
    {
        if (_s == null) return;
        var s = _s;
        _s = null;
        s.Layer.Render = null;
        DisposeState(s);
        _buffer = null;
        app.Doc?.Invalidate(s.Roi);
    }
}
