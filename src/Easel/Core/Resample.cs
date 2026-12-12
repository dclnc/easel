using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Easel.Core;

/// <summary>Half-size reduction with a 2×2 box filter (premultiplied, so edges stay clean).</summary>
public static unsafe class Mip
{
    /// <summary>Refresh <paramref name="region"/> of dst (which is half the size of src, rounded up).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Downsample(Surface src, Surface dst, RectI region)
    {
        region = region.Intersect(dst.Bounds);
        if (region.IsEmpty) return;

        if (src.IsOpaque(false))
        {
            if (region == dst.Bounds || dst.IsOpaque(false)) dst.MarkOpaque(true);
        }
        else
        {
            dst.InvalidateOpacity();
        }

        uint* sp = src.Ptr, dp = dst.Ptr;
        int sw = src.Width, sh = src.Height, dw = dst.Width;
        int rx = region.X, rEnd = region.Right;
        int safeEnd = Math.Min(rEnd, sw / 2);

        if (region.Area < 1 << 15)
        {
            DownsampleRows(sp, sw, sh, dp, dw, rx, safeEnd, rEnd, region.Y, region.Bottom);
            return;
        }

        int n = Math.Clamp(region.H / 16, 1, Environment.ProcessorCount);
        int ry = region.Y, rh = region.H;
        Parallel.For(0, n, i => DownsampleRows(
            sp, sw, sh, dp, dw, rx, safeEnd, rEnd,
            ry + (int)((long)rh * i / n),
            ry + (int)((long)rh * (i + 1) / n)));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DownsampleRows(uint* sp, int sw, int sh, uint* dp, int dw, int rx, int safeEnd, int end, int y0, int y1)
    {
        const uint M = 0x00FF00FF;
        var vTwo = Vector256.Create((short)2);
        int vecEnd = safeEnd - 7;

        for (int y = y0; y < y1; y++)
        {
            uint* a = sp + (long)Math.Min(2 * y, sh - 1) * sw;
            uint* b = sp + (long)Math.Min(2 * y + 1, sh - 1) * sw;
            uint* d = dp + (long)y * dw;
            int x = rx;

            if (Avx2.IsSupported)
            {
                for (; x < vecEnd; x += 8)
                {
                    int sx = x << 1;
                    var va0 = Vector256.Load(a + sx).AsSingle();
                    var va1 = Vector256.Load(a + sx + 8).AsSingle();
                    var vb0 = Vector256.Load(b + sx).AsSingle();
                    var vb1 = Vector256.Load(b + sx + 8).AsSingle();

                    var aEven = Avx.Shuffle(va0, va1, 0x88).AsByte();
                    var aOdd = Avx.Shuffle(va0, va1, 0xDD).AsByte();
                    var bEven = Avx.Shuffle(vb0, vb1, 0x88).AsByte();
                    var bOdd = Avx.Shuffle(vb0, vb1, 0xDD).AsByte();

                    var sumLo = Avx2.Add(
                        Avx2.Add(Avx2.ConvertToVector256Int16(aEven.GetLower()), Avx2.ConvertToVector256Int16(aOdd.GetLower())),
                        Avx2.Add(Avx2.ConvertToVector256Int16(bEven.GetLower()), Avx2.ConvertToVector256Int16(bOdd.GetLower())));
                    sumLo = Avx2.ShiftRightLogical(Avx2.Add(sumLo, vTwo), 2);

                    var sumHi = Avx2.Add(
                        Avx2.Add(Avx2.ConvertToVector256Int16(aEven.GetUpper()), Avx2.ConvertToVector256Int16(aOdd.GetUpper())),
                        Avx2.Add(Avx2.ConvertToVector256Int16(bEven.GetUpper()), Avx2.ConvertToVector256Int16(bOdd.GetUpper())));
                    sumHi = Avx2.ShiftRightLogical(Avx2.Add(sumHi, vTwo), 2);

                    // vpackuswb lane interleaving cancels vshufps layout -> linear [out0..out7]
                    Vector256.Store(Avx2.PackUnsignedSaturate(sumLo, sumHi).AsUInt32(), d + x);
                }
            }

            for (; x < safeEnd; x++)
            {
                int sx = x << 1;
                uint p0 = a[sx], p1 = a[sx + 1], p2 = b[sx], p3 = b[sx + 1];
                uint rb = ((p0 & M) + (p1 & M) + (p2 & M) + (p3 & M) + 0x00020002) >> 2 & M;
                uint ag = (((p0 >> 8) & M) + ((p1 >> 8) & M) + ((p2 >> 8) & M) + ((p3 >> 8) & M) + 0x00020002) << 6 & 0xFF00FF00;
                d[x] = rb | ag;
            }
            for (; x < end; x++)
            {
                int x0 = Math.Min(2 * x, sw - 1);
                uint p0 = a[x0], p2 = b[x0];
                uint rb = ((p0 & M) + (p2 & M) + 0x00010001) >> 1 & M;
                uint ag = (((p0 >> 8) & M) + ((p2 >> 8) & M) + 0x00010001) << 7 & 0xFF00FF00;
                d[x] = rb | ag;
            }
        }
    }

    public static Surface Half(Surface src)
    {
        var dst = new Surface((src.Width + 1) / 2, (src.Height + 1) / 2, clear: false);
        Downsample(src, dst, dst.Bounds);
        return dst;
    }
}

public static unsafe class Resample
{
    private const int WShift = 14;
    private const int WOne = 1 << WShift;         // 16384
    private const int HShift = 9;                 // Q14 -> Q5 intermediate
    private const int HRound = 1 << (HShift - 1); // 256
    private const int VShift = 19;                // Q5 * Q14 = Q19 -> Q0
    private const int VRound = 1 << (VShift - 1); // 262144

    /// <summary>High-quality resize: box-reduce by powers of two, then bilinear (down) or Mitchell bicubic (up).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Surface Scale(Surface src, int w, int h)
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        if (w == src.Width && h == src.Height) return src.Clone();
        var cur = src;
        while (cur.Width >= 2 * w && cur.Height >= 2 * h && cur.Width > 1 && cur.Height > 1) cur = Mip.Half(cur);
        if (cur.Width == w && cur.Height == h) return cur;

        var dst = new Surface(w, h, clear: false);
        bool opaque = cur.IsOpaque(false);
        if (opaque) dst.MarkOpaque(true);

        bool up = w > cur.Width || h > cur.Height;
        if (up) ScaleMitchell(cur, dst, opaque);
        else ScaleBilinear(cur, dst, opaque);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double MitchellWeight(double t)
    {
        double x = Math.Abs(t);
        if (x < 1.0) return ((21.0 * x - 36.0) * x * x + 16.0) / 18.0;
        if (x < 2.0) return (((-7.0 * x + 36.0) * x - 60.0) * x + 32.0) / 18.0;
        return 0.0;
    }

    private struct Tap4
    {
        public int BaseIdx;
        public int W01; // (ushort)W0 | (W1 << 16)
        public int W23; // (ushort)W2 | (W3 << 16)
        public short W0, W1, W2, W3;
    }

    private static void BuildMitchellTaps(int srcLen, int dstLen, Tap4[] taps, out int interiorStart, out int interiorEnd)
    {
        double scale = (double)srcLen / dstLen;
        interiorStart = dstLen;
        interiorEnd = 0;
        for (int i = 0; i < dstLen; i++)
        {
            double pos = (i + 0.5) * scale - 0.5;
            int b = (int)Math.Floor(pos);
            double f = pos - b;
            short w0 = (short)Math.Round(MitchellWeight(1.0 + f) * WOne);
            short w1 = (short)Math.Round(MitchellWeight(f) * WOne);
            short w2 = (short)Math.Round(MitchellWeight(1.0 - f) * WOne);
            short w3 = (short)(WOne - (w0 + w1 + w2));
            taps[i] = new Tap4
            {
                BaseIdx = b - 1,
                W01 = (ushort)w0 | (w1 << 16),
                W23 = (ushort)w2 | (w3 << 16),
                W0 = w0,
                W1 = w1,
                W2 = w2,
                W3 = w3,
            };
            if (b - 1 >= 0 && b + 2 < srcLen)
            {
                if (i < interiorStart) interiorStart = i;
                interiorEnd = i + 1;
            }
        }
        if (interiorStart > interiorEnd) { interiorStart = 0; interiorEnd = 0; }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ScaleMitchell(Surface src, Surface dst, bool opaque)
    {
        int sw = src.Width, sh = src.Height, dw = dst.Width, dh = dst.Height;
        var xTaps = ArrayPool<Tap4>.Shared.Rent(dw);
        var yTaps = ArrayPool<Tap4>.Shared.Rent(dh);
        try
        {
            BuildMitchellTaps(sw, dw, xTaps, out int xInt0, out int xInt1);
            BuildMitchellTaps(sh, dh, yTaps, out _, out _);

            uint* sp = src.Ptr, dp = dst.Ptr;
            bool nt = Avx.IsSupported && (long)dw * dh >= 1 << 20;

            fixed (Tap4* xt = xTaps, yt = yTaps)
            {
                Tap4* xtPtr = xt, ytPtr = yt;
                if ((long)dw * dh < 1 << 16)
                {
                    MitchellBand(sp, sw, sh, dp, dw, xtPtr, ytPtr, xInt0, xInt1, 0, dh, opaque, nt);
                }
                else
                {
                    int bands = Math.Clamp(dh / 16, 1, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => MitchellBand(
                        sp, sw, sh, dp, dw, xtPtr, ytPtr, xInt0, xInt1,
                        (int)((long)dh * bi / bands),
                        (int)((long)dh * (bi + 1) / bands),
                        opaque, nt));
                }
            }
        }
        finally
        {
            ArrayPool<Tap4>.Shared.Return(xTaps);
            ArrayPool<Tap4>.Shared.Return(yTaps);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MitchellBand(
        uint* sp, int sw, int sh, uint* dp, int dw,
        Tap4* xt, Tap4* yt, int xInt0, int xInt1,
        int yStart, int yEnd, bool opaque, bool nt)
    {
        int rowShorts = (dw + 7) & ~7;
        int rowStride = rowShorts * 4;
        short[] ringArr = ArrayPool<short>.Shared.Rent(4 * rowStride);
        int* ringRowIdx = stackalloc int[4];
        ringRowIdx[0] = ringRowIdx[1] = ringRowIdx[2] = ringRowIdx[3] = int.MinValue;

        try
        {
            fixed (short* ring = ringArr)
            {
                var shufAlpha = Vector256.Create(
                    (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                    3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
                var vVRound = Vector256.Create(VRound);

                for (int y = yStart; y < yEnd; y++)
                {
                    Tap4 ty = yt[y];
                    int sy0 = Math.Clamp(ty.BaseIdx, 0, sh - 1);
                    int sy1 = Math.Clamp(ty.BaseIdx + 1, 0, sh - 1);
                    int sy2 = Math.Clamp(ty.BaseIdx + 2, 0, sh - 1);
                    int sy3 = Math.Clamp(ty.BaseIdx + 3, 0, sh - 1);

                    int sl0 = sy0 & 3, sl1 = sy1 & 3, sl2 = sy2 & 3, sl3 = sy3 & 3;
                    short* r0 = ring + sl0 * rowStride;
                    if (ringRowIdx[sl0] != sy0) { HorizMitchellRow(sp + (long)sy0 * sw, sw, dw, xt, xInt0, xInt1, r0); ringRowIdx[sl0] = sy0; }
                    short* r1 = ring + sl1 * rowStride;
                    if (ringRowIdx[sl1] != sy1) { HorizMitchellRow(sp + (long)sy1 * sw, sw, dw, xt, xInt0, xInt1, r1); ringRowIdx[sl1] = sy1; }
                    short* r2 = ring + sl2 * rowStride;
                    if (ringRowIdx[sl2] != sy2) { HorizMitchellRow(sp + (long)sy2 * sw, sw, dw, xt, xInt0, xInt1, r2); ringRowIdx[sl2] = sy2; }
                    short* r3 = ring + sl3 * rowStride;
                    if (ringRowIdx[sl3] != sy3) { HorizMitchellRow(sp + (long)sy3 * sw, sw, dw, xt, xInt0, xInt1, r3); ringRowIdx[sl3] = sy3; }

                    uint* drow = dp + (long)y * dw;
                    int x = 0;

                    if (Avx2.IsSupported)
                    {
                        var vWy01 = Vector256.Create(ty.W01).AsInt16();
                        var vWy23 = Vector256.Create(ty.W23).AsInt16();
                        int w0 = ty.W0, w1 = ty.W1, w2 = ty.W2, w3 = ty.W3;

                        // Align to 32 bytes if using NT stores
                        if (nt)
                        {
                            while (x < dw && (((nuint)(drow + x) & 31) != 0))
                            {
                                int o = x * 4;
                                int cb = ClampByte((r0[o] * w0 + r1[o] * w1 + r2[o] * w2 + r3[o] * w3 + VRound) >> VShift);
                                int cg = ClampByte((r0[o + 1] * w0 + r1[o + 1] * w1 + r2[o + 1] * w2 + r3[o + 1] * w3 + VRound) >> VShift);
                                int cr = ClampByte((r0[o + 2] * w0 + r1[o + 2] * w1 + r2[o + 2] * w2 + r3[o + 2] * w3 + VRound) >> VShift);
                                int ca = ClampByte((r0[o + 3] * w0 + r1[o + 3] * w1 + r2[o + 3] * w2 + r3[o + 3] * w3 + VRound) >> VShift);
                                if (!opaque) { if (cb > ca) cb = ca; if (cg > ca) cg = ca; if (cr > ca) cr = ca; }
                                drow[x] = ((uint)ca << 24) | ((uint)cr << 16) | ((uint)cg << 8) | (uint)cb;
                                x++;
                            }
                        }

                        if (nt)
                        {
                            for (; x <= dw - 8; x += 8)
                            {
                                var px8 = VertMitchell8(r0 + x * 4, r1 + x * 4, r2 + x * 4, r3 + x * 4, vWy01, vWy23, vVRound, shufAlpha, opaque);
                                Avx.StoreAlignedNonTemporal(drow + x, px8);
                            }
                        }
                        else
                        {
                            for (; x <= dw - 8; x += 8)
                            {
                                var px8 = VertMitchell8(r0 + x * 4, r1 + x * 4, r2 + x * 4, r3 + x * 4, vWy01, vWy23, vVRound, shufAlpha, opaque);
                                Vector256.Store(px8, drow + x);
                            }
                        }
                    }

                    int sw0 = ty.W0, sw1 = ty.W1, sw2 = ty.W2, sw3 = ty.W3;
                    for (; x < dw; x++)
                    {
                        int o = x * 4;
                        int cb = ClampByte((r0[o] * sw0 + r1[o] * sw1 + r2[o] * sw2 + r3[o] * sw3 + VRound) >> VShift);
                        int cg = ClampByte((r0[o + 1] * sw0 + r1[o + 1] * sw1 + r2[o + 1] * sw2 + r3[o + 1] * sw3 + VRound) >> VShift);
                        int cr = ClampByte((r0[o + 2] * sw0 + r1[o + 2] * sw1 + r2[o + 2] * sw2 + r3[o + 2] * sw3 + VRound) >> VShift);
                        int ca = ClampByte((r0[o + 3] * sw0 + r1[o + 3] * sw1 + r2[o + 3] * sw2 + r3[o + 3] * sw3 + VRound) >> VShift);
                        if (!opaque) { if (cb > ca) cb = ca; if (cg > ca) cg = ca; if (cr > ca) cr = ca; }
                        drow[x] = ((uint)ca << 24) | ((uint)cr << 16) | ((uint)cg << 8) | (uint)cb;
                    }
                }

                if (nt) Sse2.MemoryFence();
            }
        }
        finally
        {
            ArrayPool<short>.Shared.Return(ringArr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> VertMitchell8(
        short* r0, short* r1, short* r2, short* r3,
        Vector256<short> vWy01, Vector256<short> vWy23, Vector256<int> vVRound,
        Vector256<byte> shufAlpha, bool opaque)
    {
        var a0 = Vector256.Load(r0);
        var a1 = Vector256.Load(r1);
        var a2 = Vector256.Load(r2);
        var a3 = Vector256.Load(r3);

        var accLo0 = Avx2.Add(
            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a0, a1), vWy01),
            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a2, a3), vWy23));
        var accHi0 = Avx2.Add(
            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a0, a1), vWy01),
            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a2, a3), vWy23));
        var s0 = Avx2.PackSignedSaturate(
            Avx2.ShiftRightArithmetic(Avx2.Add(accLo0, vVRound), VShift),
            Avx2.ShiftRightArithmetic(Avx2.Add(accHi0, vVRound), VShift));

        var b0 = Vector256.Load(r0 + 16);
        var b1 = Vector256.Load(r1 + 16);
        var b2 = Vector256.Load(r2 + 16);
        var b3 = Vector256.Load(r3 + 16);

        var accLo1 = Avx2.Add(
            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(b0, b1), vWy01),
            Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(b2, b3), vWy23));
        var accHi1 = Avx2.Add(
            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(b0, b1), vWy01),
            Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(b2, b3), vWy23));
        var s1 = Avx2.PackSignedSaturate(
            Avx2.ShiftRightArithmetic(Avx2.Add(accLo1, vVRound), VShift),
            Avx2.ShiftRightArithmetic(Avx2.Add(accHi1, vVRound), VShift));

        var px8 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(s0, s1).AsUInt64(), 0xD8).AsByte();
        if (!opaque) px8 = Avx2.Min(px8, Avx2.Shuffle(px8, shufAlpha));
        return px8.AsUInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HorizMitchellRow(uint* srow, int sw, int dw, Tap4* xt, int xInt0, int xInt1, short* outRow)
    {
        for (int x = 0; x < xInt0; x++)
            HorizMitchellScalar(srow, sw, xt[x], outRow + x * 4);

        int x0 = xInt0;
        if (Avx2.IsSupported)
        {
            var shuf01 = Vector256.Create(
                (byte)0, 0x80, 4, 0x80, 1, 0x80, 5, 0x80, 2, 0x80, 6, 0x80, 3, 0x80, 7, 0x80,
                0, 0x80, 4, 0x80, 1, 0x80, 5, 0x80, 2, 0x80, 6, 0x80, 3, 0x80, 7, 0x80);
            var shuf23 = Vector256.Create(
                (byte)8, 0x80, 12, 0x80, 9, 0x80, 13, 0x80, 10, 0x80, 14, 0x80, 11, 0x80, 15, 0x80,
                8, 0x80, 12, 0x80, 9, 0x80, 13, 0x80, 10, 0x80, 14, 0x80, 11, 0x80, 15, 0x80);
            var vHRound = Vector256.Create(HRound);

            int xLim = xInt1 - 1;
            for (; x0 < xLim; x0 += 2)
            {
                Tap4* tA = xt + x0;
                Tap4* tB = tA + 1;
                var pAB = Vector256.Create(
                    Vector128.Load((byte*)(srow + tA->BaseIdx)),
                    Vector128.Load((byte*)(srow + tB->BaseIdx)));

                var c01 = Avx2.Shuffle(pAB, shuf01).AsInt16();
                var c23 = Avx2.Shuffle(pAB, shuf23).AsInt16();
                var w01 = Vector256.Create(Vector128.Create(tA->W01), Vector128.Create(tB->W01)).AsInt16();
                var w23 = Vector256.Create(Vector128.Create(tA->W23), Vector128.Create(tB->W23)).AsInt16();

                var sum = Avx2.Add(Avx2.MultiplyAddAdjacent(c01, w01), Avx2.MultiplyAddAdjacent(c23, w23));
                var q5 = Avx2.ShiftRightArithmetic(Avx2.Add(sum, vHRound), HShift);
                var packed = Avx2.PackSignedSaturate(q5, q5).AsUInt64();
                *(ulong*)(outRow + x0 * 4) = packed.GetElement(0);
                *(ulong*)(outRow + (x0 + 1) * 4) = packed.GetElement(2);
            }
        }
        for (; x0 < xInt1; x0++)
            HorizMitchellScalar(srow, sw, xt[x0], outRow + x0 * 4);

        for (int x = xInt1; x < dw; x++)
            HorizMitchellScalar(srow, sw, xt[x], outRow + x * 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HorizMitchellScalar(uint* srow, int sw, Tap4 t, short* dst)
    {
        int i0 = Math.Clamp(t.BaseIdx, 0, sw - 1);
        int i1 = Math.Clamp(t.BaseIdx + 1, 0, sw - 1);
        int i2 = Math.Clamp(t.BaseIdx + 2, 0, sw - 1);
        int i3 = Math.Clamp(t.BaseIdx + 3, 0, sw - 1);
        uint p0 = srow[i0], p1 = srow[i1], p2 = srow[i2], p3 = srow[i3];
        int w0 = t.W0, w1 = t.W1, w2 = t.W2, w3 = t.W3;
        dst[0] = (short)(((int)(p0 & 255) * w0 + (int)(p1 & 255) * w1 + (int)(p2 & 255) * w2 + (int)(p3 & 255) * w3 + HRound) >> HShift);
        dst[1] = (short)(((int)((p0 >> 8) & 255) * w0 + (int)((p1 >> 8) & 255) * w1 + (int)((p2 >> 8) & 255) * w2 + (int)((p3 >> 8) & 255) * w3 + HRound) >> HShift);
        dst[2] = (short)(((int)((p0 >> 16) & 255) * w0 + (int)((p1 >> 16) & 255) * w1 + (int)((p2 >> 16) & 255) * w2 + (int)((p3 >> 16) & 255) * w3 + HRound) >> HShift);
        dst[3] = (short)(((int)(p0 >> 24) * w0 + (int)(p1 >> 24) * w1 + (int)(p2 >> 24) * w2 + (int)(p3 >> 24) * w3 + HRound) >> HShift);
    }

    private struct Tap2
    {
        public int I0, I1;
        public int W01;
        public short W0, W1;
    }

    private static void BuildBilinearTaps(int srcLen, int dstLen, Tap2[] taps, out int interiorEnd)
    {
        double scale = (double)srcLen / dstLen;
        interiorEnd = 0;
        for (int i = 0; i < dstLen; i++)
        {
            double pos = Math.Clamp((i + 0.5) * scale - 0.5, 0.0, srcLen - 1);
            int i0 = (int)pos;
            int i1 = Math.Min(srcLen - 1, i0 + 1);
            short w1 = (short)Math.Round((pos - i0) * WOne);
            short w0 = (short)(WOne - w1);
            taps[i] = new Tap2 { I0 = i0, I1 = i1, W01 = (ushort)w0 | (w1 << 16), W0 = w0, W1 = w1 };
            if (i1 == i0 + 1) interiorEnd = i + 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ScaleBilinear(Surface src, Surface dst, bool opaque)
    {
        int sw = src.Width, sh = src.Height, dw = dst.Width, dh = dst.Height;
        var xTaps = ArrayPool<Tap2>.Shared.Rent(dw);
        var yTaps = ArrayPool<Tap2>.Shared.Rent(dh);
        try
        {
            BuildBilinearTaps(sw, dw, xTaps, out int xContigEnd);
            BuildBilinearTaps(sh, dh, yTaps, out _);

            uint* sp = src.Ptr, dp = dst.Ptr;
            fixed (Tap2* xt = xTaps, yt = yTaps)
            {
                Tap2* xtPtr = xt, ytPtr = yt;
                if ((long)dw * dh < 1 << 16)
                {
                    BilinearBand(sp, sw, dp, dw, xtPtr, ytPtr, xContigEnd, 0, dh);
                }
                else
                {
                    int bands = Math.Clamp(dh / 16, 1, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => BilinearBand(
                        sp, sw, dp, dw, xtPtr, ytPtr, xContigEnd,
                        (int)((long)dh * bi / bands),
                        (int)((long)dh * (bi + 1) / bands)));
                }
            }
        }
        finally
        {
            ArrayPool<Tap2>.Shared.Return(xTaps);
            ArrayPool<Tap2>.Shared.Return(yTaps);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BilinearBand(
        uint* sp, int sw, uint* dp, int dw,
        Tap2* xt, Tap2* yt, int xContigEnd, int yStart, int yEnd)
    {
        int rowShorts = (dw + 7) & ~7;
        int rowStride = rowShorts * 4;
        short[] ringArr = ArrayPool<short>.Shared.Rent(2 * rowStride);
        int* ringRowIdx = stackalloc int[2];
        ringRowIdx[0] = ringRowIdx[1] = int.MinValue;

        try
        {
            fixed (short* ring = ringArr)
            {
                var vVRound = Vector256.Create(VRound);

                for (int y = yStart; y < yEnd; y++)
                {
                    Tap2 ty = yt[y];
                    int sl0 = ty.I0 & 1, sl1 = ty.I1 & 1;
                    short* r0 = ring + sl0 * rowStride;
                    if (ringRowIdx[sl0] != ty.I0) { HorizBilinearRow(sp + (long)ty.I0 * sw, dw, xt, xContigEnd, r0); ringRowIdx[sl0] = ty.I0; }
                    short* r1 = ring + sl1 * rowStride;
                    if (ringRowIdx[sl1] != ty.I1) { HorizBilinearRow(sp + (long)ty.I1 * sw, dw, xt, xContigEnd, r1); ringRowIdx[sl1] = ty.I1; }

                    uint* drow = dp + (long)y * dw;
                    int x = 0;

                    if (Avx2.IsSupported)
                    {
                        var vWy01 = Vector256.Create(ty.W01).AsInt16();

                        for (; x <= dw - 8; x += 8)
                        {
                            int off0 = x * 4;
                            int off1 = off0 + 16;

                            var a0 = Vector256.Load(r0 + off0);
                            var a1 = Vector256.Load(r1 + off0);
                            var accLo0 = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(a0, a1), vWy01);
                            var accHi0 = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(a0, a1), vWy01);
                            var s0 = Avx2.PackSignedSaturate(
                                Avx2.ShiftRightArithmetic(Avx2.Add(accLo0, vVRound), VShift),
                                Avx2.ShiftRightArithmetic(Avx2.Add(accHi0, vVRound), VShift));

                            var b0 = Vector256.Load(r0 + off1);
                            var b1 = Vector256.Load(r1 + off1);
                            var accLo1 = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(b0, b1), vWy01);
                            var accHi1 = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(b0, b1), vWy01);
                            var s1 = Avx2.PackSignedSaturate(
                                Avx2.ShiftRightArithmetic(Avx2.Add(accLo1, vVRound), VShift),
                                Avx2.ShiftRightArithmetic(Avx2.Add(accHi1, vVRound), VShift));

                            var px8 = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(s0, s1).AsUInt64(), 0xD8).AsUInt32();
                            Vector256.Store(px8, drow + x);
                        }
                    }

                    int w0 = ty.W0, w1 = ty.W1;
                    for (; x < dw; x++)
                    {
                        int o = x * 4;
                        int cb = ClampByte((r0[o] * w0 + r1[o] * w1 + VRound) >> VShift);
                        int cg = ClampByte((r0[o + 1] * w0 + r1[o + 1] * w1 + VRound) >> VShift);
                        int cr = ClampByte((r0[o + 2] * w0 + r1[o + 2] * w1 + VRound) >> VShift);
                        int ca = ClampByte((r0[o + 3] * w0 + r1[o + 3] * w1 + VRound) >> VShift);
                        drow[x] = ((uint)ca << 24) | ((uint)cr << 16) | ((uint)cg << 8) | (uint)cb;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<short>.Shared.Return(ringArr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void HorizBilinearRow(uint* srow, int dw, Tap2* xt, int xContigEnd, short* outRow)
    {
        int x = 0;
        if (Avx2.IsSupported)
        {
            var shuf01 = Vector256.Create(
                (byte)0, 0x80, 4, 0x80, 1, 0x80, 5, 0x80, 2, 0x80, 6, 0x80, 3, 0x80, 7, 0x80,
                0, 0x80, 4, 0x80, 1, 0x80, 5, 0x80, 2, 0x80, 6, 0x80, 3, 0x80, 7, 0x80);
            var vHRound = Vector256.Create(HRound);

            int xLim = xContigEnd - 1;
            for (; x < xLim; x += 2)
            {
                Tap2* tA = xt + x;
                Tap2* tB = tA + 1;
                var pAB = Vector256.Create(
                    Vector128.CreateScalarUnsafe(*(ulong*)(srow + tA->I0)).AsByte(),
                    Vector128.CreateScalarUnsafe(*(ulong*)(srow + tB->I0)).AsByte());

                var c01 = Avx2.Shuffle(pAB, shuf01).AsInt16();
                var w01 = Vector256.Create(Vector128.Create(tA->W01), Vector128.Create(tB->W01)).AsInt16();

                var sum = Avx2.MultiplyAddAdjacent(c01, w01);
                var q5 = Avx2.ShiftRightArithmetic(Avx2.Add(sum, vHRound), HShift);
                var packed = Avx2.PackSignedSaturate(q5, q5).AsUInt64();
                *(ulong*)(outRow + x * 4) = packed.GetElement(0);
                *(ulong*)(outRow + (x + 1) * 4) = packed.GetElement(2);
            }
        }
        for (; x < dw; x++)
        {
            Tap2 t = xt[x];
            uint p0 = srow[t.I0], p1 = srow[t.I1];
            int w0 = t.W0, w1 = t.W1;
            short* o = outRow + x * 4;
            o[0] = (short)(((int)(p0 & 255) * w0 + (int)(p1 & 255) * w1 + HRound) >> HShift);
            o[1] = (short)(((int)((p0 >> 8) & 255) * w0 + (int)((p1 >> 8) & 255) * w1 + HRound) >> HShift);
            o[2] = (short)(((int)((p0 >> 16) & 255) * w0 + (int)((p1 >> 16) & 255) * w1 + HRound) >> HShift);
            o[3] = (short)(((int)(p0 >> 24) * w0 + (int)(p1 >> 24) * w1 + HRound) >> HShift);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampByte(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    /// <summary>Rotate by a multiple of 90° or mirror.</summary>
    public static Surface Transform(Surface src, FlipKind kind) => Transform(src, kind, parallel: true);

    /// <summary>Rotate by a multiple of 90° or mirror, with optional parallelism control.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Surface Transform(Surface src, FlipKind kind, bool parallel)
    {
        int w = src.Width, h = src.Height;
        bool swap = kind is FlipKind.Cw or FlipKind.Ccw;
        var dst = new Surface(swap ? h : w, swap ? w : h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        uint* sp = src.Ptr, dp = dst.Ptr;
        int ow = dst.Width, oh = dst.Height;
        bool runParallel = parallel && (long)w * h >= 1 << 16;

        switch (kind)
        {
            case FlipKind.Cw:
            {
                const int Tile = 64;
                int tileRows = (oh + Tile - 1) / Tile;
                if (!runParallel) TransformCwBand(sp, w, h, dp, ow, oh, 0, tileRows);
                else
                {
                    int bands = Math.Min(tileRows, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => TransformCwBand(
                        sp, w, h, dp, ow, oh,
                        tileRows * bi / bands,
                        tileRows * (bi + 1) / bands));
                }
                break;
            }
            case FlipKind.Ccw:
            {
                const int Tile = 64;
                int tileRows = (oh + Tile - 1) / Tile;
                if (!runParallel) TransformCcwBand(sp, w, h, dp, ow, oh, 0, tileRows);
                else
                {
                    int bands = Math.Min(tileRows, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => TransformCcwBand(
                        sp, w, h, dp, ow, oh,
                        tileRows * bi / bands,
                        tileRows * (bi + 1) / bands));
                }
                break;
            }
            case FlipKind.R180:
            case FlipKind.FlipH:
            {
                bool flipY = kind == FlipKind.R180;
                if (!runParallel) TransformFlipHBand(sp, w, h, dp, ow, flipY, 0, oh);
                else
                {
                    int bands = Math.Clamp(oh / 16, 1, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => TransformFlipHBand(
                        sp, w, h, dp, ow, flipY,
                        (int)((long)oh * bi / bands),
                        (int)((long)oh * (bi + 1) / bands)));
                }
                break;
            }
            default: // FlipV
            {
                if (!runParallel) TransformFlipVBand(sp, w, h, dp, 0, oh);
                else
                {
                    int bands = Math.Clamp(oh / 16, 1, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => TransformFlipVBand(
                        sp, w, h, dp,
                        (int)((long)oh * bi / bands),
                        (int)((long)oh * (bi + 1) / bands)));
                }
                break;
            }
        }
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransformCwBand(uint* sp, int w, int h, uint* dp, int ow, int oh, int tr0, int tr1)
    {
        const int Tile = 64;
        for (int tr = tr0; tr < tr1; tr++)
        {
            int dy0 = tr * Tile, dyEnd = Math.Min(oh, dy0 + Tile);
            for (int dx0 = 0; dx0 < ow; dx0 += Tile)
            {
                int dxEnd = Math.Min(ow, dx0 + Tile);
                int dy = dy0;
                if (Avx2.IsSupported)
                {
                    for (; dy <= dyEnd - 8; dy += 8)
                    {
                        uint* d0 = dp + (long)dy * ow;
                        uint* d1 = d0 + ow;
                        uint* d2 = d1 + ow;
                        uint* d3 = d2 + ow;
                        uint* d4 = d3 + ow;
                        uint* d5 = d4 + ow;
                        uint* d6 = d5 + ow;
                        uint* d7 = d6 + ow;
                        int dx = dx0;
                        for (; dx <= dxEnd - 8; dx += 8)
                        {
                            uint* s0 = sp + (long)(h - 1 - dx) * w + dy;
                            var r0 = Vector256.Load(s0).AsSingle();
                            var r1 = Vector256.Load(s0 - w).AsSingle();
                            var r2 = Vector256.Load(s0 - 2L * w).AsSingle();
                            var r3 = Vector256.Load(s0 - 3L * w).AsSingle();
                            var r4 = Vector256.Load(s0 - 4L * w).AsSingle();
                            var r5 = Vector256.Load(s0 - 5L * w).AsSingle();
                            var r6 = Vector256.Load(s0 - 6L * w).AsSingle();
                            var r7 = Vector256.Load(s0 - 7L * w).AsSingle();

                            Transpose8x8(r0, r1, r2, r3, r4, r5, r6, r7,
                                out var c0, out var c1, out var c2, out var c3,
                                out var c4, out var c5, out var c6, out var c7);

                            Vector256.Store(c0.AsUInt32(), d0 + dx);
                            Vector256.Store(c1.AsUInt32(), d1 + dx);
                            Vector256.Store(c2.AsUInt32(), d2 + dx);
                            Vector256.Store(c3.AsUInt32(), d3 + dx);
                            Vector256.Store(c4.AsUInt32(), d4 + dx);
                            Vector256.Store(c5.AsUInt32(), d5 + dx);
                            Vector256.Store(c6.AsUInt32(), d6 + dx);
                            Vector256.Store(c7.AsUInt32(), d7 + dx);
                        }
                        for (; dx < dxEnd; dx++)
                        {
                            uint* sr = sp + (long)(h - 1 - dx) * w + dy;
                            d0[dx] = sr[0]; d1[dx] = sr[1]; d2[dx] = sr[2]; d3[dx] = sr[3];
                            d4[dx] = sr[4]; d5[dx] = sr[5]; d6[dx] = sr[6]; d7[dx] = sr[7];
                        }
                    }
                }
                for (; dy < dyEnd; dy++)
                {
                    uint* dr = dp + (long)dy * ow;
                    for (int dx = dx0; dx < dxEnd; dx++) dr[dx] = sp[(long)(h - 1 - dx) * w + dy];
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransformCcwBand(uint* sp, int w, int h, uint* dp, int ow, int oh, int tr0, int tr1)
    {
        const int Tile = 64;
        for (int tr = tr0; tr < tr1; tr++)
        {
            int dy0 = tr * Tile, dyEnd = Math.Min(oh, dy0 + Tile);
            for (int dx0 = 0; dx0 < ow; dx0 += Tile)
            {
                int dxEnd = Math.Min(ow, dx0 + Tile);
                int dy = dy0;
                if (Avx2.IsSupported)
                {
                    for (; dy <= dyEnd - 8; dy += 8)
                    {
                        uint* d0 = dp + (long)dy * ow;
                        uint* d1 = d0 + ow;
                        uint* d2 = d1 + ow;
                        uint* d3 = d2 + ow;
                        uint* d4 = d3 + ow;
                        uint* d5 = d4 + ow;
                        uint* d6 = d5 + ow;
                        uint* d7 = d6 + ow;
                        int sx = w - 8 - dy;
                        int dx = dx0;
                        for (; dx <= dxEnd - 8; dx += 8)
                        {
                            uint* s0 = sp + (long)dx * w + sx;
                            var r0 = Vector256.Load(s0).AsSingle();
                            var r1 = Vector256.Load(s0 + w).AsSingle();
                            var r2 = Vector256.Load(s0 + 2L * w).AsSingle();
                            var r3 = Vector256.Load(s0 + 3L * w).AsSingle();
                            var r4 = Vector256.Load(s0 + 4L * w).AsSingle();
                            var r5 = Vector256.Load(s0 + 5L * w).AsSingle();
                            var r6 = Vector256.Load(s0 + 6L * w).AsSingle();
                            var r7 = Vector256.Load(s0 + 7L * w).AsSingle();

                            Transpose8x8(r0, r1, r2, r3, r4, r5, r6, r7,
                                out var c0, out var c1, out var c2, out var c3,
                                out var c4, out var c5, out var c6, out var c7);

                            Vector256.Store(c7.AsUInt32(), d0 + dx);
                            Vector256.Store(c6.AsUInt32(), d1 + dx);
                            Vector256.Store(c5.AsUInt32(), d2 + dx);
                            Vector256.Store(c4.AsUInt32(), d3 + dx);
                            Vector256.Store(c3.AsUInt32(), d4 + dx);
                            Vector256.Store(c2.AsUInt32(), d5 + dx);
                            Vector256.Store(c1.AsUInt32(), d6 + dx);
                            Vector256.Store(c0.AsUInt32(), d7 + dx);
                        }
                        for (; dx < dxEnd; dx++)
                        {
                            uint* sr = sp + (long)dx * w + sx;
                            d0[dx] = sr[7]; d1[dx] = sr[6]; d2[dx] = sr[5]; d3[dx] = sr[4];
                            d4[dx] = sr[3]; d5[dx] = sr[2]; d6[dx] = sr[1]; d7[dx] = sr[0];
                        }
                    }
                }
                for (; dy < dyEnd; dy++)
                {
                    uint* dr = dp + (long)dy * ow;
                    int sx = w - 1 - dy;
                    for (int dx = dx0; dx < dxEnd; dx++) dr[dx] = sp[(long)dx * w + sx];
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransformFlipHBand(uint* sp, int w, int h, uint* dp, int ow, bool flipY, int y0, int y1)
    {
        var rev = Vector256.Create(7u, 6u, 5u, 4u, 3u, 2u, 1u, 0u);
        for (int dy = y0; dy < y1; dy++)
        {
            uint* sr = sp + (long)(flipY ? h - 1 - dy : dy) * w;
            uint* dr = dp + (long)dy * ow;
            int dx = 0;
            if (Avx2.IsSupported)
            {
                for (; dx <= ow - 8; dx += 8)
                    Vector256.Store(Avx2.PermuteVar8x32(Vector256.Load(sr + w - dx - 8), rev), dr + dx);
            }
            for (; dx < ow; dx++) dr[dx] = sr[w - 1 - dx];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransformFlipVBand(uint* sp, int w, int h, uint* dp, int y0, int y1)
    {
        long rowBytes = (long)w * 4;
        for (int dy = y0; dy < y1; dy++)
            Buffer.MemoryCopy(sp + (long)(h - 1 - dy) * w, dp + (long)dy * w, rowBytes, rowBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8(
        Vector256<float> r0, Vector256<float> r1, Vector256<float> r2, Vector256<float> r3,
        Vector256<float> r4, Vector256<float> r5, Vector256<float> r6, Vector256<float> r7,
        out Vector256<float> c0, out Vector256<float> c1, out Vector256<float> c2, out Vector256<float> c3,
        out Vector256<float> c4, out Vector256<float> c5, out Vector256<float> c6, out Vector256<float> c7)
    {
        var t0 = Avx.UnpackLow(r0, r1);
        var t1 = Avx.UnpackHigh(r0, r1);
        var t2 = Avx.UnpackLow(r2, r3);
        var t3 = Avx.UnpackHigh(r2, r3);
        var t4 = Avx.UnpackLow(r4, r5);
        var t5 = Avx.UnpackHigh(r4, r5);
        var t6 = Avx.UnpackLow(r6, r7);
        var t7 = Avx.UnpackHigh(r6, r7);

        var s0 = Avx.Shuffle(t0, t2, 0x44);
        var s1 = Avx.Shuffle(t0, t2, 0xEE);
        var s2 = Avx.Shuffle(t1, t3, 0x44);
        var s3 = Avx.Shuffle(t1, t3, 0xEE);
        var s4 = Avx.Shuffle(t4, t6, 0x44);
        var s5 = Avx.Shuffle(t4, t6, 0xEE);
        var s6 = Avx.Shuffle(t5, t7, 0x44);
        var s7 = Avx.Shuffle(t5, t7, 0xEE);

        c0 = Avx.Permute2x128(s0, s4, 0x20);
        c1 = Avx.Permute2x128(s1, s5, 0x20);
        c2 = Avx.Permute2x128(s2, s6, 0x20);
        c3 = Avx.Permute2x128(s3, s7, 0x20);
        c4 = Avx.Permute2x128(s0, s4, 0x31);
        c5 = Avx.Permute2x128(s1, s5, 0x31);
        c6 = Avx.Permute2x128(s2, s6, 0x31);
        c7 = Avx.Permute2x128(s3, s7, 0x31);
    }
}
