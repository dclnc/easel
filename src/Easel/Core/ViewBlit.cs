using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Easel.Core;

/// <summary>
/// Draws the document into the viewport's frame buffer: background, transparency checkerboard,
/// the composite scaled by the current zoom, the pixel grid and marching ants.
///
/// Zoomed-out views sample a half-size (mip) level of the composite so they are both
/// alias-free and cheap; zoomed-in views use nearest-neighbour so pixels stay crisp.
/// Rows are rendered in parallel with AVX2 SIMD and pooled per-column tables.
/// </summary>
public static unsafe class ViewBlit
{
    public const uint Background = 0xFF1E1F22;
    private const uint CheckA = 0xFFFFFFFF, CheckB = 0xFFCFCFCF;

    // 24-entry lookup table so any 8-pixel window starting at ((cx + (phase << 3)) & 15) loads in 1 vector op.
    private static readonly uint[] ChkTable =
    [
        CheckA, CheckA, CheckA, CheckA, CheckA, CheckA, CheckA, CheckA,
        CheckB, CheckB, CheckB, CheckB, CheckB, CheckB, CheckB, CheckB,
        CheckA, CheckA, CheckA, CheckA, CheckA, CheckA, CheckA, CheckA,
    ];

    private readonly record struct Run(int Sx, int Len);

    [ThreadStatic] private static int[]? t_xi0;
    [ThreadStatic] private static uint[]? t_xw;
    [ThreadStatic] private static int[]? t_gridCols;
    [ThreadStatic] private static uint[]? t_vrow;
    [ThreadStatic] private static Run[]? t_runs;

    private static T[] RentBuf<T>(ref T[]? slot, int minLen)
    {
        if (slot == null || slot.Length < minLen)
        {
            int cap = 1024;
            while (cap < minLen) cap <<= 1;
            slot = new T[cap];
        }
        return slot;
    }

    /// <summary>Screen rectangle the document occupies for a given view.</summary>
    public static RectI DocRect(Doc d)
    {
        var v = d.View;
        int x = (int)Math.Round(v.X), y = (int)Math.Round(v.Y);
        return new RectI(x, y, Math.Max(1, (int)Math.Round(d.Width * v.Zoom)), Math.Max(1, (int)Math.Round(d.Height * v.Zoom)));
    }

    /// <param name="frame">Frame buffer, opaque BGRA, <paramref name="stride"/> pixels per row.</param>
    public static void Draw(uint* frame, int stride, int vw, int vh, Doc doc) =>
        Draw(frame, stride, vw, vh, doc, null);

    /// <summary>Draw only the pixels inside <paramref name="clip"/> (or the full viewport when null).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Draw(uint* frame, int stride, int vw, int vh, Doc doc, RectI? clip)
    {
        var bounds = new RectI(0, 0, vw, vh);
        var c = clip.HasValue ? clip.Value.Intersect(bounds) : bounds;
        if (c.IsEmpty) return;

        bool fullFrame = c == bounds;
        bool useParallel = c.Area >= 65536 && c.H >= 32;
        bool nt = fullFrame && c.Area >= (1 << 20) && Avx2.IsSupported;

        double zoom = doc.View.Zoom;
        var dr = DocRect(doc);
        var vis = dr.Intersect(c);
        if (vis.IsEmpty)
        {
            // No document pixels visible in clip: fill background directly without recompositing.
            if (useParallel)
            {
                const int Chunk = 32;
                int chunks = (c.H + Chunk - 1) / Chunk;
                Parallel.For(0, chunks, ci =>
                {
                    int y0 = c.Y + ci * Chunk, y1 = Math.Min(c.Bottom, y0 + Chunk);
                    for (int y = y0; y < y1; y++)
                        FillRow(frame + (long)y * stride + c.X, c.W, Background, nt);
                    if (nt) Sse.StoreFence();
                });
            }
            else
            {
                for (int y = c.Y; y < c.Bottom; y++)
                    FillRow(frame + (long)y * stride + c.X, c.W, Background, nt);
                if (nt) Sse.StoreFence();
            }
            return;
        }

        // Pick the source level and how it maps to the screen.
        int level = 0;
        if (zoom < 1) level = Math.Min(doc.MaxMipLevel, (int)Math.Floor(Math.Log2(1 / zoom) + 1e-9));
        Surface src = doc.CompositeLevel(level);
        bool opaque = src.IsOpaque(checkNow: false);
        double scale = zoom * (1 << level);      // screen pixels per source pixel
        bool exact = Math.Abs(scale - 1) < 1e-9;
        bool nearest = zoom >= 2;
        int sw = src.Width, sh = src.Height;
        int n = vis.W;

        bool useRuns = nearest && scale >= 4;
        int[]? xi0 = null;
        uint[]? xw = null;
        Run[]? runs = null;
        int runCount = 0;
        int sxMin = 0, spanLen = 0;
        int exactSx0 = 0, exactSafeN = 0;

        if (exact)
        {
            exactSx0 = Math.Clamp((int)Math.Floor((vis.X + 0.5 - dr.X) / scale), 0, sw - 1);
            exactSafeN = Math.Min(n, sw - exactSx0);
        }
        else if (useRuns)
        {
            runs = RentBuf(ref t_runs, n);
            int curSx = Math.Clamp((int)Math.Floor((vis.X + 0.5 - dr.X) / scale), 0, sw - 1);
            int curLen = 1;
            double invScale = 1.0 / scale;
            double u = (vis.X + 1.5 - dr.X) * invScale;
            for (int i = 1; i < n; i++, u += invScale)
            {
                int sx = Math.Clamp((int)Math.Floor(u), 0, sw - 1);
                if (sx == curSx) curLen++;
                else { runs[runCount++] = new Run(curSx, curLen); curSx = sx; curLen = 1; }
            }
            runs[runCount++] = new Run(curSx, curLen);
        }
        else if (nearest)
        {
            xi0 = RentBuf(ref t_xi0, n + 8);
            double invScale = 1.0 / scale;
            double u = (vis.X + 0.5 - dr.X) * invScale;
            for (int i = 0; i < n; i++, u += invScale)
                xi0[i] = Math.Clamp((int)Math.Floor(u), 0, sw - 1);
        }
        else
        {
            xi0 = RentBuf(ref t_xi0, n + 8);
            xw = RentBuf(ref t_xw, n + 8);
            double invScale = 1.0 / scale;
            double f = (vis.X + 0.5 - dr.X) * invScale - 0.5;
            int minSx = sw - 1, maxSx = 0;
            for (int i = 0; i < n; i++, f += invScale)
            {
                int x0 = (int)Math.Floor(f);
                int idx;
                uint w;
                if (x0 < 0) { idx = 0; w = 0; }
                else if (x0 >= sw - 1) { idx = sw - 1; w = 0; }
                else { idx = x0; w = (uint)((f - x0) * 256); }
                xi0[i] = idx;
                // Pack (w << 16) | w so AVX2 ushort MultiplyLow processes both channel pairs at once.
                xw[i] = w | (w << 16);
                if (idx < minSx) minSx = idx;
                if (idx > maxSx) maxSx = idx;
            }
            sxMin = minSx;
            int sxMax = Math.Min(sw - 1, maxSx + 1);
            spanLen = sxMax - sxMin + 1;
            for (int i = 0; i < n; i++) xi0[i] -= sxMin;
            // Pad tail lanes so 8-wide gathers stay safely inside vrow.
            for (int i = n; i < n + 8; i++) { xi0[i] = 0; xw[i] = 0; }
        }

        bool grid = zoom >= 12;
        int[]? gridCols = null;
        int gridColCount = 0;
        if (grid)
        {
            gridCols = RentBuf(ref t_gridCols, n);
            if (useRuns)
            {
                int prevSx = Math.Clamp((int)Math.Floor((vis.X - 0.5 - dr.X) / scale), 0, sw - 1);
                int pos = 0;
                for (int r = 0; r < runCount; r++)
                {
                    if ((pos == 0 && vis.X == dr.X) || runs![r].Sx != prevSx)
                        gridCols[gridColCount++] = pos;
                    prevSx = runs![r].Sx;
                    pos += runs[r].Len;
                }
            }
            else
            {
                int prevSx = Math.Clamp((int)Math.Floor((vis.X - 0.5 - dr.X) / scale), 0, sw - 1);
                if (vis.X == dr.X || xi0![0] != prevSx) gridCols[gridColCount++] = 0;
                for (int i = 1; i < n; i++)
                    if (xi0![i] != xi0[i - 1]) gridCols[gridColCount++] = i;
            }
        }

        int leftBg = vis.X - c.X;
        int rightBg = c.Right - vis.Right;
        int cx0 = vis.X - dr.X;
        bool avx2 = Avx2.IsSupported;

        void RenderChunk(int yStart, int yEnd)
        {
            int lastSy = -1, lastPhase = -1;
            uint* lastRow = null;

            uint[]? vrowArr = null;
            if (!exact && (useRuns || !nearest))
                vrowArr = RentBuf(ref t_vrow, Math.Max(n, spanLen) + 16);

            fixed (uint* chkBase = ChkTable)
            fixed (int* pXi0 = xi0)
            fixed (uint* pXw = xw)
            fixed (uint* vrow = vrowArr)
            {
                for (int y = yStart; y < yEnd; y++)
                {
                    uint* row = frame + (long)y * stride;
                    if (y < vis.Y || y >= vis.Bottom)
                    {
                        FillRow(row + c.X, c.W, Background, nt);
                        continue;
                    }
                    if (leftBg > 0) FillRow(row + c.X, leftBg, Background, nt);
                    if (rightBg > 0) FillRow(row + vis.Right, rightBg, Background, nt);

                    uint* d = row + vis.X;
                    int cy = y - dr.Y;
                    int phase = (cy >> 3) & 1;
                    double v = (y + 0.5 - dr.Y) / scale;

                    if (exact)
                    {
                        int sy = Math.Clamp((int)Math.Floor(v), 0, sh - 1);
                        uint* s = src.Row(sy) + exactSx0;
                        if (opaque)
                        {
                            CopyRow(s, d, exactSafeN, nt);
                            if (exactSafeN < n) FillRow(d + exactSafeN, n - exactSafeN, s[exactSafeN - 1], nt);
                        }
                        else
                        {
                            BlitExactTranslucent(s, d, exactSafeN, cx0, phase, chkBase, avx2, nt);
                            if (exactSafeN < n)
                            {
                                uint tail = s[exactSafeN - 1];
                                for (int i = exactSafeN; i < n; i++)
                                    d[i] = tail < 0xFF000000u ? OverChecker(tail, cx0 + i, phase) : tail;
                            }
                        }
                    }
                    else if (useRuns)
                    {
                        int sy = Math.Clamp((int)Math.Floor(v), 0, sh - 1);
                        if (sy == lastSy && (opaque || phase == lastPhase))
                        {
                            CopyRow(vrow, d, n, nt);
                        }
                        else
                        {
                            uint* s = src.Row(sy);
                            int dstPos = 0;
                            if (opaque)
                            {
                                for (int r = 0; r < runCount; r++)
                                {
                                    var run = runs![r];
                                    new Span<uint>(vrow + dstPos, run.Len).Fill(s[run.Sx]);
                                    dstPos += run.Len;
                                }
                            }
                            else
                            {
                                for (int r = 0; r < runCount; r++)
                                {
                                    var run = runs![r];
                                    uint p = s[run.Sx];
                                    if (p >= 0xFF000000u)
                                        new Span<uint>(vrow + dstPos, run.Len).Fill(p);
                                    else
                                        for (int k = 0; k < run.Len; k++)
                                            vrow[dstPos + k] = OverChecker(p, cx0 + dstPos + k, phase);
                                    dstPos += run.Len;
                                }
                            }
                            CopyRow(vrow, d, n, nt);
                            lastSy = sy;
                            lastPhase = phase;
                        }
                    }
                    else if (nearest)
                    {
                        int sy = Math.Clamp((int)Math.Floor(v), 0, sh - 1);
                        if (sy == lastSy && (opaque || phase == lastPhase))
                        {
                            CopyRow(lastRow, d, n, nt);
                        }
                        else
                        {
                            uint* s = src.Row(sy);
                            if (opaque)
                            {
                                int i = 0;
                                if (avx2)
                                {
                                    for (; i <= n - 8; i += 8)
                                    {
                                        var px = Vector256.Create(
                                            s[pXi0[i]], s[pXi0[i + 1]], s[pXi0[i + 2]], s[pXi0[i + 3]],
                                            s[pXi0[i + 4]], s[pXi0[i + 5]], s[pXi0[i + 6]], s[pXi0[i + 7]]);
                                        Vector256.Store(px, d + i);
                                    }
                                }
                                for (; i < n; i++) d[i] = s[pXi0[i]];
                            }
                            else
                            {
                                int i = 0;
                                if (avx2)
                                {
                                    var alphaFF = Vector256.Create(0xFF000000u);
                                    for (; i <= n - 8; i += 8)
                                    {
                                        var px = Vector256.Create(
                                            s[pXi0[i]], s[pXi0[i + 1]], s[pXi0[i + 2]], s[pXi0[i + 3]],
                                            s[pXi0[i + 4]], s[pXi0[i + 5]], s[pXi0[i + 6]], s[pXi0[i + 7]]);
                                        if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(px, alphaFF), alphaFF).AsByte()) != -1)
                                            px = OverChecker8(px, Vector256.Load(chkBase + (((cx0 + i) + (phase << 3)) & 15)));
                                        Vector256.Store(px, d + i);
                                    }
                                }
                                for (; i < n; i++)
                                {
                                    uint p = s[pXi0[i]];
                                    if (p < 0xFF000000u) p = OverChecker(p, cx0 + i, phase);
                                    d[i] = p;
                                }
                            }
                            lastSy = sy;
                            lastPhase = phase;
                            lastRow = d;
                        }
                    }
                    else
                    {
                        // Separable vertical-first AVX2 bilinear.
                        double f = v - 0.5;
                        int y0 = (int)Math.Floor(f);
                        uint wy;
                        if (y0 < 0) { y0 = 0; wy = 0; }
                        else if (y0 >= sh - 1) { y0 = sh - 1; wy = 0; }
                        else wy = (uint)((f - y0) * 256);

                        uint* r0 = src.Row(y0) + sxMin;
                        uint* vsrc;
                        if (wy == 0)
                        {
                            if (sxMin + spanLen < sw)
                            {
                                vsrc = r0;
                            }
                            else
                            {
                                Buffer.MemoryCopy(r0, vrow, (long)spanLen * 4, (long)spanLen * 4);
                                vrow[spanLen] = vrow[spanLen - 1];
                                vsrc = vrow;
                            }
                        }
                        else
                        {
                            uint* r1 = src.Row(y0 + 1) + sxMin;
                            VerticalLerpRow(r0, r1, vrow, spanLen, wy, avx2);
                            vrow[spanLen] = vrow[spanLen - 1];
                            vsrc = vrow;
                        }

                        if (opaque)
                            HorizontalLerpOpaque(vsrc, pXi0, pXw, d, n, avx2, nt);
                        else
                            HorizontalLerpTranslucent(vsrc, pXi0, pXw, d, n, cx0, phase, chkBase, avx2);
                    }
                }

                if (nt) Sse.StoreFence();

                if (!grid) return;
                // Pixel grid: applied after the chunk so repeated rows above could be copied untouched.
                int gy0 = Math.Max(yStart, vis.Y), gy1 = Math.Min(yEnd, vis.Bottom);
                if (gy0 >= gy1) return;
                int prevSy = Math.Clamp((int)Math.Floor((gy0 - 0.5 - dr.Y) / scale), 0, sh - 1);
                for (int y = gy0; y < gy1; y++)
                {
                    uint* d = frame + (long)y * stride + vis.X;
                    int sy = Math.Clamp((int)Math.Floor((y + 0.5 - dr.Y) / scale), 0, sh - 1);
                    if (y == dr.Y || sy != prevSy)
                        GridBlendRow(d, n, avx2);
                    else
                        for (int k = 0; k < gridColCount; k++)
                        {
                            int col = gridCols![k];
                            d[col] = GridBlend(d[col]);
                        }
                    prevSy = sy;
                }
            }
        }

        if (useParallel)
        {
            const int Chunk = 32;
            int chunks = (c.H + Chunk - 1) / Chunk;
            Parallel.For(0, chunks, ci =>
            {
                int y0 = c.Y + ci * Chunk;
                int y1 = Math.Min(c.Bottom, y0 + Chunk);
                RenderChunk(y0, y1);
            });
        }
        else
        {
            RenderChunk(c.Y, c.Bottom);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRow(uint* dst, int count, uint val, bool nt)
    {
        if (!nt || count < 64)
        {
            new Span<uint>(dst, count).Fill(val);
            return;
        }
        int i = 0;
        while (i < count && (((nuint)(dst + i)) & 31) != 0) dst[i++] = val;
        var v = Vector256.Create(val);
        for (; i <= count - 8; i += 8) Avx.StoreAlignedNonTemporal(dst + i, v);
        for (; i < count; i++) dst[i] = val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRow(uint* src, uint* dst, int count, bool nt)
    {
        if (!nt || count < 64)
        {
            Buffer.MemoryCopy(src, dst, (long)count * 4, (long)count * 4);
            return;
        }
        int i = 0;
        while (i < count && (((nuint)(dst + i)) & 31) != 0) { dst[i] = src[i]; i++; }
        for (; i <= count - 8; i += 8) Avx.StoreAlignedNonTemporal(dst + i, Vector256.Load(src + i));
        for (; i < count; i++) dst[i] = src[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlitExactTranslucent(uint* s, uint* d, int n, int cx0, int phase, uint* chkBase, bool avx2, bool nt)
    {
        int i = 0;
        if (avx2 && n >= 8)
        {
            if (nt)
            {
                while (i < n && (((nuint)(d + i)) & 31) != 0)
                {
                    uint p = s[i];
                    d[i] = p < 0xFF000000u ? OverChecker(p, cx0 + i, phase) : p;
                    i++;
                }
            }
            var alphaFF = Vector256.Create(0xFF000000u);
            int pOff = phase << 3;
            for (; i <= n - 8; i += 8)
            {
                var px = Vector256.Load(s + i);
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(px, alphaFF), alphaFF).AsByte()) != -1)
                    px = OverChecker8(px, Vector256.Load(chkBase + ((cx0 + i + pOff) & 15)));
                if (nt) Avx.StoreAlignedNonTemporal(d + i, px);
                else Vector256.Store(px, d + i);
            }
        }
        for (; i < n; i++)
        {
            uint p = s[i];
            d[i] = p < 0xFF000000u ? OverChecker(p, cx0 + i, phase) : p;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void VerticalLerpRow(uint* r0, uint* r1, uint* dst, int len, uint wy, bool avx2)
    {
        int i = 0;
        if (avx2)
        {
            var mask00FF = Vector256.Create(0x00FF00FFu);
            var maskFF00 = Vector256.Create(0xFF00FF00u);
            var w = Vector256.Create((ushort)wy);
            var iw = Vector256.Create((ushort)(256 - wy));
            for (; i <= len - 8; i += 8)
            {
                var a = Vector256.Load(r0 + i);
                var b = Vector256.Load(r1 + i);
                var aRb = Avx2.And(a, mask00FF).AsUInt16();
                var bRb = Avx2.And(b, mask00FF).AsUInt16();
                var rb = Avx2.And(Avx2.ShiftRightLogical(
                    Avx2.Add(Avx2.MultiplyLow(aRb, iw), Avx2.MultiplyLow(bRb, w)), 8).AsUInt32(), mask00FF);
                var aAg = Avx2.And(Avx2.ShiftRightLogical(a, 8), mask00FF).AsUInt16();
                var bAg = Avx2.And(Avx2.ShiftRightLogical(b, 8), mask00FF).AsUInt16();
                var ag = Avx2.And(
                    Avx2.Add(Avx2.MultiplyLow(aAg, iw), Avx2.MultiplyLow(bAg, w)).AsUInt32(), maskFF00);
                Vector256.Store(Avx2.Or(rb, ag), dst + i);
            }
        }
        for (; i < len; i++) dst[i] = Lerp(r0[i], r1[i], wy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void HorizontalLerpOpaque(uint* vsrc, int* p0, uint* pw, uint* d, int n, bool avx2, bool nt)
    {
        int i = 0;
        if (avx2 && n >= 8)
        {
            if (nt)
            {
                while (i < n && (((nuint)(d + i)) & 31) != 0)
                {
                    int a = p0[i];
                    d[i] = Lerp(vsrc[a], vsrc[a + 1], pw[i] & 0xFFFFu);
                    i++;
                }
            }
            var mask00FF = Vector256.Create(0x00FF00FFu);
            var maskFF00 = Vector256.Create(0xFF00FF00u);
            var v256 = Vector256.Create((ushort)256);
            for (; i <= n - 8; i += 8)
            {
                // Load 8 adjacent (a, b) pixel pairs as 64-bit ulongs from L1-hot vsrc (avoids slow vpgatherdd!).
                var u0 = Vector256.Create(
                    *(ulong*)(vsrc + p0[i]), *(ulong*)(vsrc + p0[i + 1]),
                    *(ulong*)(vsrc + p0[i + 2]), *(ulong*)(vsrc + p0[i + 3])).AsSingle();
                var u1 = Vector256.Create(
                    *(ulong*)(vsrc + p0[i + 4]), *(ulong*)(vsrc + p0[i + 5]),
                    *(ulong*)(vsrc + p0[i + 6]), *(ulong*)(vsrc + p0[i + 7])).AsSingle();
                var vA = Avx2.Permute4x64(Avx.Shuffle(u0, u1, 0x88).AsUInt64(), 0xD8).AsUInt32();
                var vB = Avx2.Permute4x64(Avx.Shuffle(u0, u1, 0xDD).AsUInt64(), 0xD8).AsUInt32();
                var w = Vector256.Load(pw + i).AsUInt16();
                var iw = Avx2.Subtract(v256, w);
                var aRb = Avx2.And(vA, mask00FF).AsUInt16();
                var bRb = Avx2.And(vB, mask00FF).AsUInt16();
                var rb = Avx2.And(Avx2.ShiftRightLogical(
                    Avx2.Add(Avx2.MultiplyLow(aRb, iw), Avx2.MultiplyLow(bRb, w)), 8).AsUInt32(), mask00FF);
                var aAg = Avx2.And(Avx2.ShiftRightLogical(vA, 8), mask00FF).AsUInt16();
                var bAg = Avx2.And(Avx2.ShiftRightLogical(vB, 8), mask00FF).AsUInt16();
                var ag = Avx2.And(
                    Avx2.Add(Avx2.MultiplyLow(aAg, iw), Avx2.MultiplyLow(bAg, w)).AsUInt32(), maskFF00);
                var res = Avx2.Or(rb, ag);
                if (nt) Avx.StoreAlignedNonTemporal(d + i, res);
                else Vector256.Store(res, d + i);
            }
        }
        for (; i < n; i++)
        {
            int a = p0[i];
            d[i] = Lerp(vsrc[a], vsrc[a + 1], pw[i] & 0xFFFFu);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private static void HorizontalLerpTranslucent(uint* vsrc, int* p0, uint* pw, uint* d, int n, int cx0, int phase, uint* chkBase, bool avx2)
    {
        int i = 0;
        if (avx2 && n >= 8)
        {
            var mask00FF = Vector256.Create(0x00FF00FFu);
            var maskFF00 = Vector256.Create(0xFF00FF00u);
            var alphaFF = Vector256.Create(0xFF000000u);
            var v256 = Vector256.Create((ushort)256);
            int pOff = phase << 3;
            for (; i <= n - 8; i += 8)
            {
                var u0 = Vector256.Create(
                    *(ulong*)(vsrc + p0[i]), *(ulong*)(vsrc + p0[i + 1]),
                    *(ulong*)(vsrc + p0[i + 2]), *(ulong*)(vsrc + p0[i + 3])).AsSingle();
                var u1 = Vector256.Create(
                    *(ulong*)(vsrc + p0[i + 4]), *(ulong*)(vsrc + p0[i + 5]),
                    *(ulong*)(vsrc + p0[i + 6]), *(ulong*)(vsrc + p0[i + 7])).AsSingle();
                var vA = Avx2.Permute4x64(Avx.Shuffle(u0, u1, 0x88).AsUInt64(), 0xD8).AsUInt32();
                var vB = Avx2.Permute4x64(Avx.Shuffle(u0, u1, 0xDD).AsUInt64(), 0xD8).AsUInt32();
                var w = Vector256.Load(pw + i).AsUInt16();
                var iw = Avx2.Subtract(v256, w);
                var aRb = Avx2.And(vA, mask00FF).AsUInt16();
                var bRb = Avx2.And(vB, mask00FF).AsUInt16();
                var rb = Avx2.And(Avx2.ShiftRightLogical(
                    Avx2.Add(Avx2.MultiplyLow(aRb, iw), Avx2.MultiplyLow(bRb, w)), 8).AsUInt32(), mask00FF);
                var aAg = Avx2.And(Avx2.ShiftRightLogical(vA, 8), mask00FF).AsUInt16();
                var bAg = Avx2.And(Avx2.ShiftRightLogical(vB, 8), mask00FF).AsUInt16();
                var ag = Avx2.And(
                    Avx2.Add(Avx2.MultiplyLow(aAg, iw), Avx2.MultiplyLow(bAg, w)).AsUInt32(), maskFF00);
                var res = Avx2.Or(rb, ag);
                if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(res, alphaFF), alphaFF).AsByte()) != -1)
                    res = OverChecker8(res, Vector256.Load(chkBase + ((cx0 + i + pOff) & 15)));
                Vector256.Store(res, d + i);
            }
        }
        for (; i < n; i++)
        {
            int a = p0[i];
            uint p = Lerp(vsrc[a], vsrc[a + 1], pw[i] & 0xFFFFu);
            if (p < 0xFF000000u) p = OverChecker(p, cx0 + i, phase);
            d[i] = p;
        }
    }

    /// <summary>Bit-exact AVX2 OverChecker for 8 premultiplied pixels over CheckA/CheckB.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> OverChecker8(Vector256<uint> p, Vector256<uint> chk)
    {
        var v255 = Vector256.Create(255u);
        var v128 = Vector256.Create(128u);
        var alphaFF = Vector256.Create(0xFF000000u);
        var ia = Avx2.Subtract(v255, Avx2.ShiftRightLogical(p, 24));
        var c = Avx2.And(chk, v255);
        // High ushort of each uint32 lane is 0, so MultiplyLow computes c * ia exactly in low ushort.
        var t = Avx2.Add(Avx2.MultiplyLow(c.AsUInt16(), ia.AsUInt16()), v128.AsUInt16());
        var s = Avx2.ShiftRightLogical(Avx2.Add(t, Avx2.ShiftRightLogical(t, 8)), 8).AsUInt32();
        var rgb = Avx2.Or(Avx2.Or(s, Avx2.ShiftLeftLogical(s, 8)), Avx2.ShiftLeftLogical(s, 16));
        return Avx2.Or(Avx2.Add(p, rgb), alphaFF);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GridBlendRow(uint* d, int n, bool avx2)
    {
        int i = 0;
        if (avx2)
        {
            var mask00FF = Vector256.Create(0x00FF00FFu);
            var mask00FF00 = Vector256.Create(0x0000FF00u);
            var alphaFF = Vector256.Create(0xFF000000u);
            var v166 = Vector256.Create((ushort)166);
            var vAdd = Vector256.Create((ushort)(128 * 90));
            for (; i <= n - 8; i += 8)
            {
                var p = Vector256.Load(d + i);
                var rb = Avx2.And(Avx2.ShiftRightLogical(
                    Avx2.Add(Avx2.MultiplyLow(Avx2.And(p, mask00FF).AsUInt16(), v166), vAdd), 8).AsUInt32(), mask00FF);
                var g = Avx2.And(
                    Avx2.Add(Avx2.MultiplyLow(Avx2.And(Avx2.ShiftRightLogical(p, 8), mask00FF).AsUInt16(), v166), vAdd).AsUInt32(), mask00FF00);
                Vector256.Store(Avx2.Or(alphaFF, Avx2.Or(rb, g)), d + i);
            }
        }
        for (; i < n; i++) d[i] = GridBlend(d[i]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Lerp(uint a, uint b, uint w)
    {
        const uint M = 0x00FF00FF;
        uint iw = 256 - w;
        uint rb = ((a & M) * iw + (b & M) * w) >> 8 & M;
        uint ag = (((a >> 8) & M) * iw + ((b >> 8) & M) * w) & 0xFF00FF00;
        return rb | ag;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint OverChecker(uint p, int cx, int phase)
    {
        uint chk = (((cx >> 3) & 1) ^ phase) == 0 ? CheckA : CheckB;
        uint a = p >> 24;
        if (a == 0) return chk;
        return (p + Px.Scale(chk, 255 - a)) | 0xFF000000u;
    }

    /// <summary>35% mid-grey over the pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint GridBlend(uint p)
    {
        const uint M = 0x00FF00FF;
        uint rb = ((p & M) * 166 + 0x00800080u * 90) >> 8 & M;
        uint g = (((p >> 8) & 0xFF) * 166 + 128 * 90) & 0xFF00;
        return 0xFF000000u | rb | g;
    }

    /// <summary>Screen-space bounding box of the marching ants, clipped to the viewport.</summary>
    internal static RectI AntsScreenRect(SelInfo info, double zoom, double ox, double oy, int vw, int vh)
    {
        var b = info.Bounds;
        int x0 = (int)Math.Round(ox + b.X * zoom) - 1;
        int y0 = (int)Math.Round(oy + b.Y * zoom) - 1;
        int x1 = (int)Math.Round(ox + b.Right * zoom) + 2;
        int y1 = (int)Math.Round(oy + b.Bottom * zoom) + 2;
        return RectI.FromLTRB(x0, y0, x1, y1).Intersect(new RectI(0, 0, vw, vh));
    }

    /// <summary>
    /// Marching ants: one-pixel black/white dashes along the selection outline, drawn straight
    /// into the frame buffer. Only segments that reach the viewport cost anything.
    /// </summary>
    public static void DrawAnts(uint* frame, int stride, int vw, int vh, SelInfo info, double zoom, double ox, double oy, int phase)
    {
        // Early viewport-bounds cull.
        var b = info.Bounds;
        if (ox + b.Right * zoom < -1 || ox + b.X * zoom > vw + 1 ||
            oy + b.Bottom * zoom < -1 || oy + b.Y * zoom > vh + 1)
            return;

        var s = info.Segs;
        for (int i = 0; i + 3 < s.Length; i += 4)
        {
            int x0 = (int)Math.Round(ox + s[i] * zoom), y0 = (int)Math.Round(oy + s[i + 1] * zoom);
            int x1 = (int)Math.Round(ox + s[i + 2] * zoom), y1 = (int)Math.Round(oy + s[i + 3] * zoom);
            if (y0 == y1)
            {
                if (y0 < 0 || y0 >= vh) continue;
                int a = Math.Max(0, x0), bEnd = Math.Min(vw - 1, x1);
                if (bEnd < a) continue;
                uint* row = frame + (long)y0 * stride;
                for (int x = a; x <= bEnd; x++) row[x] = ((x + y0 + phase) & 4) != 0 ? 0xFFFFFFFFu : 0xFF000000u;
            }
            else
            {
                if (x0 < 0 || x0 >= vw) continue;
                int a = Math.Max(0, y0), bEnd = Math.Min(vh - 1, y1);
                if (bEnd < a) continue;
                uint* p = frame + (long)a * stride + x0;
                for (int y = a; y <= bEnd; y++, p += stride) *p = ((x0 + y + phase) & 4) != 0 ? 0xFFFFFFFFu : 0xFF000000u;
            }
        }
    }
}
