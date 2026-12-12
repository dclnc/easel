using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Easel.Core;

/// <summary>Pixel operations used by the tools: flood fill, masked fills, rect copies.</summary>
public static unsafe class SurfaceOps
{
    private static readonly ulong[] BitMaskToBytes1 = BuildBitMaskTable(1);
    private static readonly ulong[] BitMaskToBytes255 = BuildBitMaskTable(255);

    private static ulong[] BuildBitMaskTable(byte val)
    {
        var t = new ulong[256];
        for (int b = 0; b < 256; b++)
        {
            ulong u = 0;
            for (int k = 0; k < 8; k++)
                if ((b & (1 << k)) != 0) u |= (ulong)val << (k * 8);
            t[b] = u;
        }
        return t;
    }

    private struct FillSpan
    {
        public int Y, X1, X2, Dy;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public FillSpan(int y, int x1, int x2, int dy) { Y = y; X1 = x1; X2 = x2; Dy = dy; }
    }

    /// <summary>
    /// Flood-select pixels similar to the one at (sx, sy). Colours are compared un-premultiplied,
    /// per channel. Returns a 0/1 map of the surface.
    /// </summary>
    public static byte[] Flood(Surface s, int sx, int sy, int tol, bool contiguous)
    {
        int w = s.Width, h = s.Height;
        var mask = new byte[(long)w * h];
        if ((uint)sx >= (uint)w || (uint)sy >= (uint)h) return mask;
        FloodCore(s, sx, sy, tol, contiguous, mask, w, h, 0, 0, 1, out _);
        return mask;
    }

    /// <summary>
    /// Flood-select directly into a 0/255 <see cref="Mask"/> of size (<paramref name="docW"/>, <paramref name="docH"/>),
    /// where <paramref name="s"/> sits at (<paramref name="offsetX"/>, <paramref name="offsetY"/>) in document coordinates.
    /// Seed (<paramref name="sx"/>, <paramref name="sy"/>) is in document coordinates.
    /// </summary>
    public static Mask FloodMask(Surface s, int sx, int sy, int tol, bool contiguous, out RectI bounds,
        int offsetX = 0, int offsetY = 0, int docW = 0, int docH = 0)
    {
        int w = docW > 0 ? docW : s.Width;
        int h = docH > 0 ? docH : s.Height;
        var m = new Mask(w, h, clear: true);
        if ((uint)sx >= (uint)w || (uint)sy >= (uint)h)
        {
            bounds = RectI.Empty;
            return m;
        }
        FloodCore(s, sx, sy, tol, contiguous, m.Data, w, h, offsetX, offsetY, 255, out bounds);
        return m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchPixel(uint p, uint p0, int r0, int g0, int b0, int a0, int tol)
    {
        if (p == p0) return true;
        uint pa = p >> 24;
        if (tol == 0 && pa == 255 && a0 == 255) return false;
        int a = (int)pa;
        if (Math.Abs(a - a0) > tol) return false;
        int r, g, b;
        if (pa == 255) { r = (int)((p >> 16) & 255); g = (int)((p >> 8) & 255); b = (int)(p & 255); }
        else if (pa == 0) { r = g = b = 0; }
        else Px.Unpack(p, out r, out g, out b, out a);
        return Math.Abs(r - r0) <= tol && Math.Abs(g - g0) <= tol && Math.Abs(b - b0) <= tol;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FloodCore(Surface s, int sx, int sy, int tol, bool contiguous,
        byte[] mask, int w, int h, int offsetX, int offsetY, byte fillVal, out RectI bounds)
    {
        int sw = s.Width, sh = s.Height;
        bool aligned = offsetX == 0 && offsetY == 0 && w == sw && h == sh;
        uint* px = s.Ptr;
        uint p0 = aligned ? px[(long)sy * sw + sx] : s.GetPixel(sx - offsetX, sy - offsetY);
        Px.Unpack(p0, out int r0, out int g0, out int b0, out int a0);
        uint straightP0 = ((uint)a0 << 24) | ((uint)r0 << 16) | ((uint)g0 << 8) | (uint)b0;
        bool opaqueCanMatch = (255 - a0) <= tol;
        bool zeroMatches = a0 <= tol && r0 <= tol && g0 <= tol && b0 <= tol;

        if (!contiguous)
        {
            FloodNonContiguous(px, sw, sh, aligned, offsetX, offsetY, mask, w, h,
                p0, straightP0, r0, g0, b0, a0, tol, opaqueCanMatch, zeroMatches, fillVal, out bounds);
            return;
        }

        FloodContiguous(px, sw, sh, aligned, offsetX, offsetY, sx, sy, mask, w, h,
            p0, straightP0, r0, g0, b0, a0, tol, opaqueCanMatch, zeroMatches, fillVal, out bounds);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FloodNonContiguous(
        uint* px, int sw, int sh, bool aligned, int ox, int oy,
        byte[] mask, int w, int h,
        uint p0, uint straightP0, int r0, int g0, int b0, int a0, int tol,
        bool opaqueCanMatch, bool zeroMatches, byte fillVal, out RectI bounds)
    {
        var lut = fillVal == 255 ? BitMaskToBytes255 : BitMaskToBytes1;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        object gate = new();

        fixed (byte* mBase = mask)
        fixed (ulong* lutPtr = lut)
        {
            byte* mb = mBase;
            ulong* lp = lutPtr;

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void ProcessBand(int y0, int y1)
            {
                int lMinX = w, lMinY = h, lMaxX = -1, lMaxY = -1;
                var vP0 = Vector256.Create(p0);
                var vStraightP0 = Vector256.Create(straightP0).AsByte();
                var vTol = Vector256.Create((byte)Math.Min(tol, 255));
                var alphaFF = Vector256.Create(0xFF000000u);
                var allFFu = Vector256.Create(0xFFFFFFFFu);
                var zero = Vector256<byte>.Zero;
                var zeroU = Vector256<uint>.Zero;

                for (int y = y0; y < y1; y++)
                {
                    byte* mr = mb + (long)y * w;
                    int sy = y - oy;
                    if (!aligned && ((uint)sy >= (uint)sh))
                    {
                        if (zeroMatches)
                        {
                            new Span<byte>(mr, w).Fill(fillVal);
                            lMinX = 0; lMaxX = w - 1;
                            if (y < lMinY) lMinY = y;
                            if (y > lMaxY) lMaxY = y;
                        }
                        continue;
                    }

                    int xStart = aligned ? 0 : Math.Clamp(ox, 0, w);
                    int xEnd = aligned ? w : Math.Clamp(ox + sw, 0, w);
                    if (!aligned && zeroMatches)
                    {
                        if (xStart > 0)
                        {
                            new Span<byte>(mr, xStart).Fill(fillVal);
                            lMinX = 0;
                            if (xStart - 1 > lMaxX) lMaxX = xStart - 1;
                            if (y < lMinY) lMinY = y;
                            if (y > lMaxY) lMaxY = y;
                        }
                        if (xEnd < w)
                        {
                            new Span<byte>(mr + xEnd, w - xEnd).Fill(fillVal);
                            if (xEnd < lMinX) lMinX = xEnd;
                            lMaxX = w - 1;
                            if (y < lMinY) lMinY = y;
                            if (y > lMaxY) lMaxY = y;
                        }
                    }

                    uint* row = px + (long)sy * sw - ox;
                    int x = xStart;
                    int rowFirst = -1, rowLast = -1;

                    if (Avx2.IsSupported)
                    {
                        for (; x <= xEnd - 8; x += 8)
                        {
                            var v = Vector256.Load(row + x);
                            uint bits;
                            if (tol == 0 && a0 == 255)
                            {
                                bits = (uint)Avx.MoveMask(Avx2.CompareEqual(v, vP0).AsSingle());
                            }
                            else if (tol == 0 && a0 == 0)
                            {
                                bits = (uint)Avx.MoveMask(Avx2.CompareEqual(Avx2.And(v, alphaFF), zeroU).AsSingle());
                            }
                            else if (Avx2.TestC(v, alphaFF))
                            {
                                if (!opaqueCanMatch) continue;
                                var vb = v.AsByte();
                                var absDiff = Avx2.Or(Avx2.SubtractSaturate(vb, vStraightP0), Avx2.SubtractSaturate(vStraightP0, vb));
                                var within = Avx2.CompareEqual(Avx2.SubtractSaturate(absDiff, vTol), zero);
                                var pxMatch = Avx2.CompareEqual(within.AsUInt32(), allFFu);
                                bits = (uint)Avx.MoveMask(pxMatch.AsSingle());
                            }
                            else if (Avx2.TestZ(v, alphaFF))
                            {
                                if (!zeroMatches) continue;
                                bits = 0xFFu;
                            }
                            else
                            {
                                bits = 0;
                                for (int k = 0; k < 8; k++)
                                    if (MatchPixel(row[x + k], p0, r0, g0, b0, a0, tol)) bits |= 1u << k;
                            }

                            if (bits != 0)
                            {
                                *(ulong*)(mr + x) = lp[bits];
                                if (rowFirst < 0) rowFirst = x + BitOperations.TrailingZeroCount(bits);
                                rowLast = x + 31 - BitOperations.LeadingZeroCount(bits);
                            }
                        }
                    }

                    for (; x < xEnd; x++)
                    {
                        if (MatchPixel(row[x], p0, r0, g0, b0, a0, tol))
                        {
                            mr[x] = fillVal;
                            if (rowFirst < 0) rowFirst = x;
                            rowLast = x;
                        }
                    }

                    if (rowFirst >= 0)
                    {
                        if (rowFirst < lMinX) lMinX = rowFirst;
                        if (rowLast > lMaxX) lMaxX = rowLast;
                        if (y < lMinY) lMinY = y;
                        if (y > lMaxY) lMaxY = y;
                    }
                }

                if (lMaxX >= 0)
                {
                    lock (gate)
                    {
                        if (lMinX < minX) minX = lMinX;
                        if (lMaxX > maxX) maxX = lMaxX;
                        if (lMinY < minY) minY = lMinY;
                        if (lMaxY > maxY) maxY = lMaxY;
                    }
                }
            }

            if ((long)w * h < 1 << 17) ProcessBand(0, h);
            else
            {
                int bands = Math.Clamp(h / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    (int)((long)h * bi / bands),
                    (int)((long)h * (bi + 1) / bands)));
            }
        }

        bounds = maxX >= 0 ? new RectI(minX, minY, maxX - minX + 1, maxY - minY + 1) : RectI.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FloodContiguous(
        uint* px, int sw, int sh, bool aligned, int ox, int oy, int sx, int sy,
        byte[] mask, int w, int h,
        uint p0, uint straightP0, int r0, int g0, int b0, int a0, int tol,
        bool opaqueCanMatch, bool zeroMatches, byte fillVal, out RectI bounds)
    {
        var stackArr = ArrayPool<FillSpan>.Shared.Rent(4096);
        int sp = 0;

        void Push(int y, int x1, int x2, int dy)
        {
            if (sp == stackArr.Length)
            {
                var bigger = ArrayPool<FillSpan>.Shared.Rent(stackArr.Length * 2);
                Array.Copy(stackArr, bigger, sp);
                ArrayPool<FillSpan>.Shared.Return(stackArr);
                stackArr = bigger;
            }
            stackArr[sp++] = new FillSpan(y, x1, x2, dy);
        }

        int minX = sx, maxX = sx, minY = sy, maxY = sy;

        var vP0 = Vector256.Create(p0);
        var vStraightP0 = Vector256.Create(straightP0).AsByte();
        var vTol = Vector256.Create((byte)Math.Min(tol, 255));
        var alphaFF = Vector256.Create(0xFF000000u);
        var allFFu = Vector256.Create(0xFFFFFFFFu);
        var zero = Vector256<byte>.Zero;
        var zeroU = Vector256<uint>.Zero;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        uint MatchMask8(uint* rowPtr)
        {
            var v = Vector256.Load(rowPtr);
            if (tol == 0 && a0 == 255)
                return (uint)Avx.MoveMask(Avx2.CompareEqual(v, vP0).AsSingle());
            if (tol == 0 && a0 == 0)
                return (uint)Avx.MoveMask(Avx2.CompareEqual(Avx2.And(v, alphaFF), zeroU).AsSingle());
            if (Avx2.TestC(v, alphaFF))
            {
                if (!opaqueCanMatch) return 0u;
                var vb = v.AsByte();
                var absDiff = Avx2.Or(Avx2.SubtractSaturate(vb, vStraightP0), Avx2.SubtractSaturate(vStraightP0, vb));
                var within = Avx2.CompareEqual(Avx2.SubtractSaturate(absDiff, vTol), zero);
                return (uint)Avx.MoveMask(Avx2.CompareEqual(within.AsUInt32(), allFFu).AsSingle());
            }
            if (Avx2.TestZ(v, alphaFF)) return zeroMatches ? 0xFFu : 0u;
            uint bits = 0;
            for (int k = 0; k < 8; k++)
                if (MatchPixel(rowPtr[k], p0, r0, g0, b0, a0, tol)) bits |= 1u << k;
            return bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool MatchAt(int x, int y)
        {
            if (aligned) return MatchPixel(px[(long)y * sw + x], p0, r0, g0, b0, a0, tol);
            int lx = x - ox, ly = y - oy;
            if ((uint)lx >= (uint)sw || (uint)ly >= (uint)sh) return zeroMatches;
            return MatchPixel(px[(long)ly * sw + lx], p0, r0, g0, b0, a0, tol);
        }

        int ScanLeft(byte* mr, int x, int y)
        {
            if (aligned && Avx2.IsSupported)
            {
                uint* row = px + (long)y * sw;
                while (x >= 8 && *(ulong*)(mr + x - 8) == 0)
                {
                    uint bits = MatchMask8(row + x - 8);
                    if (bits == 0xFFu) { x -= 8; continue; }
                    uint inv = ~bits & 0xFFu;
                    return x - 8 + 32 - BitOperations.LeadingZeroCount(inv);
                }
                while (x > 0 && mr[x - 1] == 0 && MatchPixel(row[x - 1], p0, r0, g0, b0, a0, tol)) x--;
                return x;
            }
            while (x > 0 && mr[x - 1] == 0 && MatchAt(x - 1, y)) x--;
            return x;
        }

        int ScanRight(byte* mr, int x, int y)
        {
            if (aligned && Avx2.IsSupported)
            {
                uint* row = px + (long)y * sw;
                int limit = w - 8;
                while (x + 1 <= limit && *(ulong*)(mr + x + 1) == 0)
                {
                    uint bits = MatchMask8(row + x + 1);
                    if (bits == 0xFFu) { x += 8; continue; }
                    uint inv = ~bits & 0xFFu;
                    return x + BitOperations.TrailingZeroCount(inv);
                }
                while (x + 1 < w && mr[x + 1] == 0 && MatchPixel(row[x + 1], p0, r0, g0, b0, a0, tol)) x++;
                return x;
            }
            while (x + 1 < w && mr[x + 1] == 0 && MatchAt(x + 1, y)) x++;
            return x;
        }

        try
        {
            fixed (byte* m = mask)
            {
                // Seed row first
                byte* seedRow = m + (long)sy * w;
                int sl = ScanLeft(seedRow, sx, sy);
                int sr = ScanRight(seedRow, sx, sy);
                new Span<byte>(seedRow + sl, sr - sl + 1).Fill(fillVal);
                minX = sl; maxX = sr; minY = sy; maxY = sy;

                if (sy + 1 < h) Push(sy + 1, sl, sr, 1);
                if (sy - 1 >= 0) Push(sy - 1, sl, sr, -1);

                while (sp > 0)
                {
                    var span = stackArr[--sp];
                    int y = span.Y, x1 = span.X1, x2 = span.X2, dy = span.Dy;
                    byte* mr = m + (long)y * w;
                    int x = x1;

                    // First run starting at x1 may extend left past x1
                    if (mr[x] == 0 && MatchAt(x, y))
                    {
                        int l = ScanLeft(mr, x, y);
                        int r = ScanRight(mr, x, y);
                        new Span<byte>(mr + l, r - l + 1).Fill(fillVal);
                        if (l < minX) minX = l;
                        if (r > maxX) maxX = r;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;

                        int ny = y + dy;
                        if ((uint)ny < (uint)h) Push(ny, l, r, dy);
                        int py = y - dy;
                        if ((uint)py < (uint)h)
                        {
                            if (l < x1) Push(py, l, x1 - 1, -dy);
                            if (r > x2) Push(py, x2 + 1, r, -dy);
                        }
                        x = r + 2;
                    }
                    else
                    {
                        x++;
                    }

                    // Subsequent runs inside (x1 .. x2] cannot extend left
                    while (x <= x2)
                    {
                        while (x <= x2 && (mr[x] != 0 || !MatchAt(x, y))) x++;
                        if (x > x2) break;
                        int l = x;
                        int r = ScanRight(mr, x, y);
                        new Span<byte>(mr + l, r - l + 1).Fill(fillVal);
                        if (l < minX) minX = l;
                        if (r > maxX) maxX = r;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;

                        int ny = y + dy;
                        if ((uint)ny < (uint)h) Push(ny, l, r, dy);
                        if (r > x2)
                        {
                            int py = y - dy;
                            if ((uint)py < (uint)h) Push(py, x2 + 1, r, -dy);
                        }
                        x = r + 2;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<FillSpan>.Shared.Return(stackArr);
        }

        bounds = new RectI(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    /// <summary>
    /// Paint a flat colour over the surface (source-over), with coverage taken from a mask whose
    /// pixel (x - mx, y - my) corresponds to surface pixel (x, y). A null mask means full coverage
    /// of the given rect. Only pixels inside <paramref name="area"/> (surface space) are touched.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void FillMasked(this Surface s, Mask? mask, int mx, int my, Rgb color, double opacity, RectI area)
    {
        uint op = (uint)Math.Round(Math.Clamp(opacity, 0, 1) * 255);
        if (op == 0) return;

        var r = area.Intersect(s.Bounds);
        if (mask != null) r = r.Intersect(new RectI(mx, my, mask.Width, mask.Height));
        if (r.IsEmpty) return;

        bool wasOpaque = s.IsOpaque(false);
        uint cr = color.R, cg = color.G, cb = color.B;
        uint solid = color.Premul();

        if (mask == null)
        {
            if (op == 255)
            {
                s.Fill(r, solid);
                return;
            }
            if (!wasOpaque) s.InvalidateOpacity();
            uint srcPremul = Px.Pack((int)cr, (int)cg, (int)cb, (int)op);
            uint ia = 255 - op;

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void FillFlatBand(int y0, int y1)
            {
                var vSrc = Vector256.Create(srcPremul).AsByte();
                var vIa = Vector256.Create((ushort)ia);
                for (int y = y0; y < y1; y++)
                {
                    uint* d = s.Row(y) + r.X;
                    int x = 0, w = r.W;
                    if (Avx2.IsSupported)
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            byte* dp = (byte*)(d + x);
                            var scaled = Px.Scale8(Vector256.Load(dp), vIa);
                            Vector256.Store(Avx2.AddSaturate(vSrc, scaled), dp);
                        }
                    }
                    for (; x < w; x++) d[x] = OverPremul(d[x], srcPremul, ia);
                }
            }

            if (r.Area < 1 << 17) FillFlatBand(r.Y, r.Bottom);
            else
            {
                int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => FillFlatBand(
                    r.Y + (int)((long)r.H * bi / bands),
                    r.Y + (int)((long)r.H * (bi + 1) / bands)));
            }
            return;
        }

        if (!wasOpaque) s.InvalidateOpacity();
        int mw = mask.Width;
        fixed (byte* mbase = mask.Data)
        {
            byte* mb = mbase;
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void FillMaskBand(int y0, int y1)
            {
                var all255 = Vector256.Create((byte)255);
                var zero = Vector256<byte>.Zero;
                var vSolid = Vector256.Create(solid).AsByte();
                var vOp = Vector256.Create((ushort)op);

                for (int y = y0; y < y1; y++)
                {
                    uint* d = s.Row(y) + r.X;
                    byte* m = mb + (long)(y - my) * mw + (r.X - mx);
                    int x = 0, w = r.W;

                    if (Avx2.IsSupported)
                    {
                        for (; x <= w - 32; x += 32)
                        {
                            var mv = Vector256.Load(m + x);
                            if (Avx2.TestZ(mv, mv)) continue;
                            byte* dp = (byte*)(d + x);
                            if (op == 255 && Avx2.TestC(mv, all255))
                            {
                                Vector256.Store(vSolid, dp);
                                Vector256.Store(vSolid, dp + 32);
                                Vector256.Store(vSolid, dp + 64);
                                Vector256.Store(vSolid, dp + 96);
                                continue;
                            }
                            Vector256<byte> av;
                            if (op == 255) av = mv;
                            else
                            {
                                var lo = Px.Mul255(Avx2.UnpackLow(mv, zero).AsUInt16(), vOp);
                                var hi = Px.Mul255(Avx2.UnpackHigh(mv, zero).AsUInt16(), vOp);
                                av = Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
                            }
                            var inv = Avx2.Subtract(all255, av);
                            var aLo = av.GetLower();
                            var aHi = av.GetUpper();
                            var iLo = inv.GetLower();
                            var iHi = inv.GetUpper();

                            Vector256.Store(Avx2.AddSaturate(Px.Scale8(vSolid, aLo), Px.Scale8(Vector256.Load(dp), iLo)), dp);
                            Vector256.Store(Avx2.AddSaturate(Px.Scale8(vSolid, Sse2.ShiftRightLogical128BitLane(aLo, 8)), Px.Scale8(Vector256.Load(dp + 32), Sse2.ShiftRightLogical128BitLane(iLo, 8))), dp + 32);
                            Vector256.Store(Avx2.AddSaturate(Px.Scale8(vSolid, aHi), Px.Scale8(Vector256.Load(dp + 64), iHi)), dp + 64);
                            Vector256.Store(Avx2.AddSaturate(Px.Scale8(vSolid, Sse2.ShiftRightLogical128BitLane(aHi, 8)), Px.Scale8(Vector256.Load(dp + 96), Sse2.ShiftRightLogical128BitLane(iHi, 8))), dp + 96);
                        }
                    }

                    for (; x < w; x++)
                    {
                        uint a = m[x];
                        if (a == 0) continue;
                        if (op != 255) a = Px.Mul255(a, op);
                        d[x] = a == 255 ? solid : Over(d[x], cr, cg, cb, a);
                    }
                }
            }

            if (r.Area < 1 << 17) FillMaskBand(r.Y, r.Bottom);
            else
            {
                int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => FillMaskBand(
                    r.Y + (int)((long)r.H * bi / bands),
                    r.Y + (int)((long)r.H * (bi + 1) / bands)));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint OverPremul(uint dst, uint srcPremul, uint ia)
    {
        uint ds = Px.Scale(dst, ia);
        uint b0 = Math.Min(255u, (srcPremul & 255u) + (ds & 255u));
        uint b1 = Math.Min(255u, ((srcPremul >> 8) & 255u) + ((ds >> 8) & 255u));
        uint b2 = Math.Min(255u, ((srcPremul >> 16) & 255u) + ((ds >> 16) & 255u));
        uint b3 = Math.Min(255u, (srcPremul >> 24) + (ds >> 24));
        return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
    }

    /// <summary>Source-over of a straight colour with alpha a onto a premultiplied pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Over(uint dst, uint r, uint g, uint b, uint a)
    {
        uint ia = 255 - a;
        uint oa = a + Px.Mul255(dst >> 24, ia);
        uint or = Px.Mul255(r, a) + Px.Mul255((dst >> 16) & 255, ia);
        uint og = Px.Mul255(g, a) + Px.Mul255((dst >> 8) & 255, ia);
        uint ob = Px.Mul255(b, a) + Px.Mul255(dst & 255, ia);
        return (oa << 24) | (Math.Min(or, oa) << 16) | (Math.Min(og, oa) << 8) | Math.Min(ob, oa);
    }

    /// <summary>dst = src × mask inside a rect; all three share document coordinates and size.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void CopyMasked(Surface src, Surface dst, Mask mask, RectI rect)
    {
        var r = rect.Intersect(src.Bounds).Intersect(dst.Bounds).Intersect(new RectI(0, 0, mask.Width, mask.Height));
        if (r.IsEmpty) return;
        dst.InvalidateOpacity();
        int mw = mask.Width;
        fixed (byte* mbase = mask.Data)
        {
            byte* mp = mbase;
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void ProcessBand(int y0, int y1)
            {
                var all255 = Vector256.Create((byte)255);
                var zero = Vector256<byte>.Zero;
                for (int y = y0; y < y1; y++)
                {
                    uint* s = src.Row(y) + r.X, d = dst.Row(y) + r.X;
                    byte* m = mp + (long)y * mw + r.X;
                    int x = 0, w = r.W;
                    if (Avx2.IsSupported)
                    {
                        for (; x <= w - 32; x += 32)
                        {
                            var mv = Vector256.Load(m + x);
                            byte* dp = (byte*)(d + x);
                            if (Avx2.TestZ(mv, mv))
                            {
                                Vector256.Store(zero, dp);
                                Vector256.Store(zero, dp + 32);
                                Vector256.Store(zero, dp + 64);
                                Vector256.Store(zero, dp + 96);
                                continue;
                            }
                            byte* sp = (byte*)(s + x);
                            if (Avx2.TestC(mv, all255))
                            {
                                Vector256.Store(Vector256.Load(sp), dp);
                                Vector256.Store(Vector256.Load(sp + 32), dp + 32);
                                Vector256.Store(Vector256.Load(sp + 64), dp + 64);
                                Vector256.Store(Vector256.Load(sp + 96), dp + 96);
                                continue;
                            }
                            var lo = mv.GetLower();
                            var hi = mv.GetUpper();
                            Vector256.Store(Px.Scale8(Vector256.Load(sp), lo), dp);
                            Vector256.Store(Px.Scale8(Vector256.Load(sp + 32), Sse2.ShiftRightLogical128BitLane(lo, 8)), dp + 32);
                            Vector256.Store(Px.Scale8(Vector256.Load(sp + 64), hi), dp + 64);
                            Vector256.Store(Px.Scale8(Vector256.Load(sp + 96), Sse2.ShiftRightLogical128BitLane(hi, 8)), dp + 96);
                        }
                    }
                    for (; x < w; x++)
                    {
                        uint a = m[x], p = s[x];
                        d[x] = a == 255 || p == 0 ? p : a == 0 ? 0 : Px.Scale(p, a);
                    }
                }
            }

            if (r.Area < 1 << 18) ProcessBand(r.Y, r.Bottom);
            else
            {
                int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    r.Y + (int)((long)r.H * bi / bands),
                    r.Y + (int)((long)r.H * (bi + 1) / bands)));
            }
        }
    }

    /// <summary>
    /// Clone-stamp dab: source-over onto dst at (px, py) of the src pixels at (px + ox, py + oy),
    /// each scaled by the tip's alpha. Pixels outside either surface are skipped.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void StampClone(Surface dst, Surface src, Surface tip, int px, int py, int ox, int oy)
    {
        int ty0 = Math.Max(0, Math.Max(-py, -(py + oy)));
        int ty1 = Math.Min(tip.Height, Math.Min(dst.Height - py, src.Height - (py + oy)));
        int tx0 = Math.Max(0, Math.Max(-px, -(px + ox)));
        int tx1 = Math.Min(tip.Width, Math.Min(dst.Width - px, src.Width - (px + ox)));
        if (ty0 >= ty1 || tx0 >= tx1) return;

        if (!dst.IsOpaque(false)) dst.InvalidateOpacity();
        int len = tx1 - tx0;
        int rows = ty1 - ty0;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void ProcessBand(int yStart, int yEnd)
        {
            var alphaMask = Vector256.Create(0xFF000000u);
            var v255 = Vector256.Create((ushort)255);
            var shufALo = Vector256.Create(
                (byte)3, 0x80, 3, 0x80, 3, 0x80, 3, 0x80, 7, 0x80, 7, 0x80, 7, 0x80, 7, 0x80,
                3, 0x80, 3, 0x80, 3, 0x80, 3, 0x80, 7, 0x80, 7, 0x80, 7, 0x80, 7, 0x80);
            var shufAHi = Vector256.Create(
                (byte)11, 0x80, 11, 0x80, 11, 0x80, 11, 0x80, 15, 0x80, 15, 0x80, 15, 0x80, 15, 0x80,
                11, 0x80, 11, 0x80, 11, 0x80, 11, 0x80, 15, 0x80, 15, 0x80, 15, 0x80, 15, 0x80);

            for (int ty = yStart; ty < yEnd; ty++)
            {
                uint* t = tip.Row(ty) + tx0;
                uint* d = dst.Row(py + ty) + (px + tx0);
                uint* s = src.Row(py + ty + oy) + (px + tx0 + ox);
                int i = 0;

                if (Avx2.IsSupported)
                {
                    for (; i <= len - 8; i += 8)
                    {
                        var vt = Vector256.Load(t + i);
                        if (Avx2.TestZ(vt, alphaMask)) continue;
                        var vs = Vector256.Load(s + i);
                        if (Avx2.TestZ(vs, vs)) continue;

                        Vector256<byte> spb;
                        if (Avx2.TestC(vt, alphaMask))
                        {
                            spb = vs.AsByte();
                        }
                        else
                        {
                            var taLo = Avx2.Shuffle(vt.AsByte(), shufALo).AsUInt16();
                            var taHi = Avx2.Shuffle(vt.AsByte(), shufAHi).AsUInt16();
                            spb = Px.Scale8(vs.AsByte(), taLo, taHi);
                        }

                        var spu = spb.AsUInt32();
                        if (Avx2.TestC(spu, alphaMask))
                        {
                            Vector256.Store(spu, d + i);
                            continue;
                        }
                        var iaLo = Avx2.Subtract(v255, Avx2.Shuffle(spb, shufALo).AsUInt16());
                        var iaHi = Avx2.Subtract(v255, Avx2.Shuffle(spb, shufAHi).AsUInt16());
                        var dpScaled = Px.Scale8(Vector256.Load((byte*)(d + i)), iaLo, iaHi);
                        Vector256.Store(Avx2.AddSaturate(spb, dpScaled), (byte*)(d + i));
                    }
                }

                for (; i < len; i++)
                {
                    uint ta = t[i] >> 24;
                    if (ta == 0) continue;
                    uint sp = s[i];
                    if (sp == 0) continue;
                    if (ta != 255) sp = Px.Scale(sp, ta);
                    uint sa = sp >> 24;
                    if (sa == 255) { d[i] = sp; continue; }
                    uint dp = d[i], ia = 255 - sa;
                    d[i] = sp + Px.Scale(dp, ia);
                }
            }
        }

        if ((long)rows * len < 65536) ProcessBand(ty0, ty1);
        else
        {
            int bands = Math.Clamp(rows / 16, 1, Environment.ProcessorCount);
            Parallel.For(0, bands, bi => ProcessBand(
                ty0 + (int)((long)rows * bi / bands),
                ty0 + (int)((long)rows * (bi + 1) / bands)));
        }
    }
}
