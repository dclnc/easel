using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Easel.Core;

/// <summary>
/// Gaussian blur for premultiplied surfaces and selection masks.
///
/// Small radii (sigma &lt;= 2.5) run a fused 2D-tiled AVX2/FMA true Gaussian kernel with an
/// L1-resident float ring buffer and zero intermediate full-image buffer. Large radii use three
/// box passes computed with exact signed int32 running sums (sigma &lt;= 101) — multi-row AVX2
/// horizontal pass and 64-byte-aligned 2D-tiled fused 3-stage sliding-ring-buffer AVX2 vertical
/// pass — with pooled temporary storage. Edges repeat the outermost pixel once.
/// </summary>
public static unsafe class Blur
{
    private const double SmallKernelMaxSigma = 2.5;

    /// <summary>Blur a premultiplied BGRA surface. Returns a new surface.</summary>
    public static Surface Gaussian(Surface src, double sigma, CancellationToken ct = default)
    {
        if (!(sigma >= 0.1)) return src.Clone();
        ct.ThrowIfCancellationRequested();
        int w = src.Width, h = src.Height, stride = w * 4;
        var dst = new Surface(w, h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        if (sigma <= SmallKernelMaxSigma)
        {
            FusedGaussianKernel((byte*)src.Ptr, stride, (byte*)dst.Ptr, stride, w, h, 4, sigma, ct);
        }
        else
        {
            byte[] tmpArr = ArrayPool<byte>.Shared.Rent(w * h * 4);
            try
            {
                fixed (byte* t = tmpArr)
                    RunBox((byte*)src.Ptr, stride, t, (byte*)dst.Ptr, stride, w, h, 4, sigma, ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tmpArr);
            }
        }
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    /// <summary>
    /// Fused small-radius Gaussian blur + unsharp mask (sigma &lt;= 2.5). Computes the unsharp combine
    /// directly while blurred floats are in YMM registers, eliminating the 48 MB blurred Surface.
    /// </summary>
    internal static Surface GaussianUnsharp(Surface src, double sigma, double amount, double threshold, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(false);
        if (opaque) dst.MarkOpaque(true);

        FusedGaussianUnsharp((byte*)src.Ptr, (byte*)dst.Ptr, w, h, sigma, (float)(amount / 100.0), (float)threshold, opaque, ct);
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    /// <summary>Blur a mask. Returns a new mask.</summary>
    public static Mask Gaussian(Mask src, double sigma, CancellationToken ct = default)
    {
        var dst = new Mask(src.Width, src.Height, clear: false);
        if (!(sigma >= 0.1)) { src.Data.CopyTo(dst.Data, 0); return dst; }
        ct.ThrowIfCancellationRequested();

        int w = src.Width, h = src.Height;
        if (!FindMaskBounds(src.Data, w, h, ct, out int minX, out int minY, out int maxX, out int maxY))
        {
            Array.Clear(dst.Data);
            return dst;
        }

        int pad;
        if (sigma <= SmallKernelMaxSigma)
        {
            pad = Math.Max(1, (int)Math.Ceiling(sigma * 3)) + 1;
        }
        else
        {
            int* radii = stackalloc int[3];
            ComputeBoxRadii(sigma, radii, out _, out int R, out _);
            pad = R + 1;
        }

        int x0 = Math.Max(0, minX - pad);
        int y0 = Math.Max(0, minY - pad);
        int x1 = Math.Min(w, maxX + 1 + pad);
        int y1 = Math.Min(h, maxY + 1 + pad);
        int rw = x1 - x0, rh = y1 - y0;

        // Zero everything outside the padded non-zero ROI.
        if (y0 > 0) Array.Clear(dst.Data, 0, y0 * w);
        if (y1 < h) Array.Clear(dst.Data, y1 * w, (h - y1) * w);
        if (x0 > 0 || x1 < w)
        {
            byte[] dd = dst.Data;
            int rightW = w - x1;
            if (rh >= 256)
            {
                var po = new ParallelOptions { CancellationToken = ct };
                Parallel.ForEach(Partitioner.Create(y0, y1), po, range =>
                {
                    for (int y = range.Item1; y < range.Item2; y++)
                    {
                        int row = y * w;
                        if (x0 > 0) Array.Clear(dd, row, x0);
                        if (rightW > 0) Array.Clear(dd, row + x1, rightW);
                    }
                });
            }
            else
            {
                for (int y = y0; y < y1; y++)
                {
                    int row = y * w;
                    if (x0 > 0) Array.Clear(dd, row, x0);
                    if (rightW > 0) Array.Clear(dd, row + x1, rightW);
                }
            }
        }

        if (sigma <= SmallKernelMaxSigma)
        {
            fixed (byte* s = src.Data, d = dst.Data)
                FusedGaussianKernel(s + (long)y0 * w + x0, w, d + (long)y0 * w + x0, w, rw, rh, 1, sigma, ct);
        }
        else
        {
            byte[] tmpArr = ArrayPool<byte>.Shared.Rent(rw * rh);
            try
            {
                fixed (byte* s = src.Data, t = tmpArr, d = dst.Data)
                    RunBox(s + (long)y0 * w + x0, w, t, d + (long)y0 * w + x0, w, rw, rh, 1, sigma, ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tmpArr);
            }
        }
        return dst;
    }

    /// <summary>Box sizes whose successive application approximates a Gaussian of the given sigma.</summary>
    internal static int[] BoxesForGauss(double sigma, int n)
    {
        double wIdeal = Math.Sqrt(12 * sigma * sigma / n + 1);
        int wl = (int)Math.Floor(wIdeal);
        if ((wl & 1) == 0) wl--;
        int wu = wl + 2;
        double mIdeal = (12 * sigma * sigma - n * wl * wl - 4 * n * wl - 3 * n) / (-4.0 * wl - 4);
        int m = (int)Math.Round(mIdeal);
        var sizes = new int[n];
        for (int i = 0; i < n; i++) sizes[i] = i < m ? wl : wu;
        return sizes;
    }

    private static void ComputeBoxRadii(double sigma, int* radii, out int count, out int totalR, out double product)
    {
        double wIdeal = Math.Sqrt(12.0 * sigma * sigma / 3.0 + 1.0);
        int wl = (int)Math.Floor(wIdeal);
        if ((wl & 1) == 0) wl--;
        int wu = wl + 2;
        double mIdeal = (12.0 * sigma * sigma - 3.0 * wl * wl - 12.0 * wl - 9.0) / (-4.0 * wl - 4.0);
        int m = (int)Math.Round(mIdeal);
        count = 0;
        totalR = 0;
        product = 255.0;
        for (int i = 0; i < 3; i++)
        {
            int r = ((i < m ? wl : wu) - 1) >> 1;
            if (r >= 1)
            {
                radii[count++] = r;
                totalR += r;
                product *= 2 * r + 1;
            }
        }
    }

    /// <summary>
    /// Half-kernel k[0..r] where k[0] is the center tap and k[j] is the symmetric tap at +-j.
    /// Center tap is set to 1 - 2*sum(k[1..r]) so flat images have MaxDiff == 0.
    /// </summary>
    private static float[] GaussHalfKernel(double sigma)
    {
        int r = Math.Max(1, (int)Math.Ceiling(sigma * 3));
        var kd = new double[r + 1];
        double sum = 1.0;
        kd[0] = 1.0;
        double inv2s2 = -1.0 / (2.0 * sigma * sigma);
        for (int j = 1; j <= r; j++)
        {
            double v = Math.Exp(j * j * inv2s2);
            kd[j] = v;
            sum += 2.0 * v;
        }
        var k = new float[r + 1];
        double sideSum = 0;
        for (int j = 1; j <= r; j++)
        {
            float f = (float)(kd[j] / sum);
            k[j] = f;
            sideSum += f;
        }
        k[0] = (float)(1.0 - 2.0 * sideSum);
        return k;
    }

    /* ========================================================================
     *  Mask non-zero ROI scan (AVX2)
     * ======================================================================== */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool FindMaskBounds(byte[] data, int w, int h, CancellationToken ct,
        out int minX, out int minY, out int maxX, out int maxY)
    {
        int gMinX = w, gMinY = h, gMaxX = -1, gMaxY = -1;
        object gate = new();
        int chunk = Math.Max(32, h / (Environment.ProcessorCount * 2));
        var po = new ParallelOptions { CancellationToken = ct };

        fixed (byte* basePtr = data)
        {
            byte* pBase = basePtr;
            if ((long)w * h < (1 << 16))
            {
                ScanMaskRows(pBase, w, 0, h, ref gMinX, ref gMinY, ref gMaxX, ref gMaxY);
            }
            else
            {
                Parallel.ForEach(Partitioner.Create(0, h, chunk), po,
                    () => (minX: w, minY: h, maxX: -1, maxY: -1),
                    (range, _, acc) =>
                    {
                        ScanMaskRows(pBase, w, range.Item1, range.Item2, ref acc.minX, ref acc.minY, ref acc.maxX, ref acc.maxY);
                        return acc;
                    },
                    acc =>
                    {
                        if (acc.maxX < 0) return;
                        lock (gate)
                        {
                            if (acc.minX < gMinX) gMinX = acc.minX;
                            if (acc.maxX > gMaxX) gMaxX = acc.maxX;
                            if (acc.minY < gMinY) gMinY = acc.minY;
                            if (acc.maxY > gMaxY) gMaxY = acc.maxY;
                        }
                    });
            }
        }

        minX = gMinX; minY = gMinY; maxX = gMaxX; maxY = gMaxY;
        return maxX >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ScanMaskRows(byte* pBase, int w, int y0, int y1,
        ref int minX, ref int minY, ref int maxX, ref int maxY)
    {
        bool avx2 = Avx2.IsSupported;
        var zero = Vector256<byte>.Zero;
        for (int y = y0; y < y1; y++)
        {
            byte* row = pBase + (long)y * w;
            int l = 0;
            if (avx2)
            {
                while (l <= w - 32 && Avx2.MoveMask(Avx2.CompareEqual(Avx.LoadVector256(row + l), zero)) == -1)
                    l += 32;
            }
            while (l <= w - 8 && *(ulong*)(row + l) == 0) l += 8;
            while (l < w && row[l] == 0) l++;
            if (l == w) continue;

            int r = w - 1;
            if (avx2)
            {
                while (r - 31 > l && Avx2.MoveMask(Avx2.CompareEqual(Avx.LoadVector256(row + r - 31), zero)) == -1)
                    r -= 32;
            }
            while (r - 7 > l && *(ulong*)(row + r - 7) == 0) r -= 8;
            while (row[r] == 0) r--;

            if (l < minX) minX = l;
            if (r > maxX) maxX = r;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
    }

    /* ========================================================================
     *  Small-radius path (sigma <= 2.5): Fused 2D-tiled H+V AVX2/FMA kernel
     * ======================================================================== */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FusedGaussianKernel(byte* src, int srcStride, byte* dst, int dstStride,
        int w, int h, int bpp, double sigma, CancellationToken ct)
    {
        float[] kernel = GaussHalfKernel(sigma);
        int r = kernel.Length - 1;
        int taps = 2 * r + 1;
        // Choose 64B-aligned tile width so ring buffer stays L1d-resident (~14-22 KB).
        int tilePx = bpp == 4 ? (r <= 5 ? 128 : 64) : (r <= 5 ? 512 : 256);
        int maxTileFloats = tilePx * bpp;
        int tmpRowFloats = (tilePx + 2 * r) * bpp;
        int ringFloats = taps * maxTileFloats;

        int numBands = Math.Max(1, Math.Min(h, Environment.ProcessorCount * 2));
        int bandH = (h + numBands - 1) / numBands;
        int actualBands = (h + bandH - 1) / bandH;

        var po = new ParallelOptions { CancellationToken = ct };
        fixed (float* kpFixed = kernel)
        {
            float* kp = kpFixed;
            if ((long)w * h * bpp < (1 << 16) || actualBands == 1)
            {
                float[] scratch = ArrayPool<float>.Shared.Rent(ringFloats + tmpRowFloats);
                try
                {
                    fixed (float* sp = scratch)
                        RunFusedKernelBand(src, srcStride, dst, dstStride, w, h, bpp, 0, h, tilePx, r, taps, kp, sp, sp + ringFloats);
                }
                finally { ArrayPool<float>.Shared.Return(scratch); }
            }
            else
            {
                Parallel.For(0, actualBands, po,
                    () => ArrayPool<float>.Shared.Rent(ringFloats + tmpRowFloats),
                    (bi, _, scratch) =>
                    {
                        int y0 = bi * bandH;
                        int y1 = Math.Min(y0 + bandH, h);
                        fixed (float* sp = scratch)
                            RunFusedKernelBand(src, srcStride, dst, dstStride, w, h, bpp, y0, y1, tilePx, r, taps, kp, sp, sp + ringFloats);
                        return scratch;
                    },
                    scratch => ArrayPool<float>.Shared.Return(scratch));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RunFusedKernelBand(byte* src, int srcStride, byte* dst, int dstStride,
        int w, int h, int bpp, int y0, int y1, int tilePx, int r, int taps, float* kp, float* ring, float* tmpRow)
    {
        float** rowPtrs = stackalloc float*[taps * 2];
        int hMax = h - 1;

        for (int tx0 = 0; tx0 < w; tx0 += tilePx)
        {
            int tx1 = Math.Min(tx0 + tilePx, w);
            int tw = tx1 - tx0;
            int tileFloats = tw * bpp;

            for (int s = 0; s < taps; s++)
            {
                float* p = ring + (long)s * tileFloats;
                rowPtrs[s] = p;
                rowPtrs[s + taps] = p;
            }

            // Prime ring with rows [y0 - r .. y0 + r].
            for (int s = 0; s < taps; s++)
            {
                int sy = Math.Clamp(y0 - r + s, 0, hMax);
                BlurRowTileToFloat(src + (long)sy * srcStride, w, bpp, tx0, tx1, r, kp, tmpRow, rowPtrs[s]);
            }

            int centerSlot = r;
            int writeSlot = 0;
            for (int y = y0; ; y++)
            {
                BlurColTileToByte(rowPtrs, centerSlot, r, taps, kp, dst + (long)y * dstStride + (long)tx0 * bpp, tileFloats);
                if (y + 1 >= y1) break;
                int nextSy = Math.Min(y + 1 + r, hMax);
                BlurRowTileToFloat(src + (long)nextSy * srcStride, w, bpp, tx0, tx1, r, kp, tmpRow, rowPtrs[writeSlot]);
                if (++writeSlot == taps) writeSlot = 0;
                if (++centerSlot == taps) centerSlot = 0;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FusedGaussianUnsharp(byte* src, byte* dst, int w, int h,
        double sigma, float kAmt, float threshold, bool opaque, CancellationToken ct)
    {
        float[] kernel = GaussHalfKernel(sigma);
        int r = kernel.Length - 1;
        int taps = 2 * r + 1;
        int tilePx = r <= 5 ? 128 : 64;
        int maxTileFloats = tilePx * 4;
        int tmpRowFloats = (tilePx + 2 * r) * 4;
        int ringFloats = taps * maxTileFloats;

        int numBands = Math.Max(1, Math.Min(h, Environment.ProcessorCount * 2));
        int bandH = (h + numBands - 1) / numBands;
        int actualBands = (h + bandH - 1) / bandH;
        int stride = w * 4;

        var po = new ParallelOptions { CancellationToken = ct };
        fixed (float* kpFixed = kernel)
        {
            float* kp = kpFixed;
            if ((long)w * h * 4 < (1 << 16) || actualBands == 1)
            {
                float[] scratch = ArrayPool<float>.Shared.Rent(ringFloats + tmpRowFloats);
                try
                {
                    fixed (float* sp = scratch)
                        RunFusedUnsharpBand(src, dst, stride, w, h, 0, h, tilePx, r, taps, kp, sp, sp + ringFloats, kAmt, threshold, opaque);
                }
                finally { ArrayPool<float>.Shared.Return(scratch); }
            }
            else
            {
                Parallel.For(0, actualBands, po,
                    () => ArrayPool<float>.Shared.Rent(ringFloats + tmpRowFloats),
                    (bi, _, scratch) =>
                    {
                        int y0 = bi * bandH;
                        int y1 = Math.Min(y0 + bandH, h);
                        fixed (float* sp = scratch)
                            RunFusedUnsharpBand(src, dst, stride, w, h, y0, y1, tilePx, r, taps, kp, sp, sp + ringFloats, kAmt, threshold, opaque);
                        return scratch;
                    },
                    scratch => ArrayPool<float>.Shared.Return(scratch));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RunFusedUnsharpBand(byte* src, byte* dst, int stride,
        int w, int h, int y0, int y1, int tilePx, int r, int taps, float* kp,
        float* ring, float* tmpRow, float kAmt, float threshold, bool opaque)
    {
        float** rowPtrs = stackalloc float*[taps * 2];
        int hMax = h - 1;

        for (int tx0 = 0; tx0 < w; tx0 += tilePx)
        {
            int tx1 = Math.Min(tx0 + tilePx, w);
            int tw = tx1 - tx0;
            int tileFloats = tw * 4;

            for (int s = 0; s < taps; s++)
            {
                float* p = ring + (long)s * tileFloats;
                rowPtrs[s] = p;
                rowPtrs[s + taps] = p;
            }

            for (int s = 0; s < taps; s++)
            {
                int sy = Math.Clamp(y0 - r + s, 0, hMax);
                BlurRowTileToFloat(src + (long)sy * stride, w, 4, tx0, tx1, r, kp, tmpRow, rowPtrs[s]);
            }

            int centerSlot = r;
            int writeSlot = 0;
            for (int y = y0; ; y++)
            {
                long off = (long)y * stride + (long)tx0 * 4;
                BlurColTileUnsharp(rowPtrs, centerSlot, r, taps, kp, src + off, dst + off, tileFloats, kAmt, threshold, opaque);
                if (y + 1 >= y1) break;
                int nextSy = Math.Min(y + 1 + r, hMax);
                BlurRowTileToFloat(src + (long)nextSy * stride, w, 4, tx0, tx1, r, kp, tmpRow, rowPtrs[writeSlot]);
                if (++writeSlot == taps) writeSlot = 0;
                if (++centerSlot == taps) centerSlot = 0;
            }
        }
    }

    /// <summary>Converts one tile of src row (+ r halo each side, clamped) to float and applies symmetric H-kernel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurRowTileToFloat(byte* srcRow, int w, int bpp, int tx0, int tx1, int r, float* kp, float* tmpRow, float* dstRow)
    {
        int tw = tx1 - tx0;
        int tileFloats = tw * bpp;

        // Convert [tx0 - r .. tx1 + r) with edge repeat into tmpRow.
        if (tx0 >= r && tx1 + r <= w)
        {
            BytesToFloat(srcRow + (long)(tx0 - r) * bpp, tmpRow, (tw + 2 * r) * bpp);
        }
        else
        {
            int srcStart = Math.Max(0, tx0 - r);
            int srcEnd = Math.Min(w, tx1 + r);
            int leftPad = r - (tx0 - srcStart);
            int rightPad = (tx1 + r) - srcEnd;
            int copyCount = srcEnd - srcStart;

            BytesToFloat(srcRow + (long)srcStart * bpp, tmpRow + leftPad * bpp, copyCount * bpp);

            if (leftPad > 0)
            {
                float* first = tmpRow + leftPad * bpp;
                if (bpp == 4)
                {
                    var v = Vector128.Load(first);
                    for (int k = 0; k < leftPad; k++) Vector128.Store(v, tmpRow + k * 4);
                }
                else
                {
                    float f = first[0];
                    for (int k = 0; k < leftPad; k++) tmpRow[k] = f;
                }
            }
            if (rightPad > 0)
            {
                float* last = tmpRow + (leftPad + copyCount - 1) * bpp;
                float* dstPad = last + bpp;
                if (bpp == 4)
                {
                    var v = Vector128.Load(last);
                    for (int k = 0; k < rightPad; k++) Vector128.Store(v, dstPad + k * 4);
                }
                else
                {
                    float f = last[0];
                    for (int k = 0; k < rightPad; k++) dstPad[k] = f;
                }
            }
        }

        // Symmetric FMA horizontal convolution directly into dstRow (zero acc array, zero Clear).
        float* mid = tmpRow + r * bpp;
        int i = 0;
        if (Avx.IsSupported && Fma.IsSupported)
        {
            var k0 = Vector256.Create(kp[0]);
            for (; i <= tileFloats - 16; i += 16)
            {
                var acc0 = Avx.Multiply(Avx.LoadVector256(mid + i), k0);
                var acc1 = Avx.Multiply(Avx.LoadVector256(mid + i + 8), k0);
                for (int j = 1; j <= r; j++)
                {
                    int off = j * bpp;
                    var kj = Vector256.Create(kp[j]);
                    var s0 = Avx.Add(Avx.LoadVector256(mid + i - off), Avx.LoadVector256(mid + i + off));
                    var s1 = Avx.Add(Avx.LoadVector256(mid + i + 8 - off), Avx.LoadVector256(mid + i + 8 + off));
                    acc0 = Fma.MultiplyAdd(s0, kj, acc0);
                    acc1 = Fma.MultiplyAdd(s1, kj, acc1);
                }
                Avx.Store(dstRow + i, acc0);
                Avx.Store(dstRow + i + 8, acc1);
            }
            for (; i <= tileFloats - 8; i += 8)
            {
                var acc = Avx.Multiply(Avx.LoadVector256(mid + i), k0);
                for (int j = 1; j <= r; j++)
                {
                    int off = j * bpp;
                    var s = Avx.Add(Avx.LoadVector256(mid + i - off), Avx.LoadVector256(mid + i + off));
                    acc = Fma.MultiplyAdd(s, Vector256.Create(kp[j]), acc);
                }
                Avx.Store(dstRow + i, acc);
            }
        }
        float k0s = kp[0];
        for (; i < tileFloats; i++)
        {
            float acc = mid[i] * k0s;
            for (int j = 1; j <= r; j++)
            {
                int off = j * bpp;
                acc += (mid[i - off] + mid[i + off]) * kp[j];
            }
            dstRow[i] = acc;
        }
    }

    /// <summary>Applies symmetric V-kernel over ring rows and packs floats directly to output bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurColTileToByte(float** rowPtrs, int centerSlot, int r, int taps, float* kp, byte* dstRow, int tileFloats)
    {
        float* pc = rowPtrs[centerSlot];
        int i = 0;

        if (Avx2.IsSupported && Fma.IsSupported)
        {
            var k0 = Vector256.Create(kp[0]);
            var perm = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
            for (; i <= tileFloats - 32; i += 32)
            {
                var a0 = Avx.Multiply(Avx.LoadVector256(pc + i), k0);
                var a1 = Avx.Multiply(Avx.LoadVector256(pc + i + 8), k0);
                var a2 = Avx.Multiply(Avx.LoadVector256(pc + i + 16), k0);
                var a3 = Avx.Multiply(Avx.LoadVector256(pc + i + 24), k0);

                for (int j = 1; j <= r; j++)
                {
                    float* pm = rowPtrs[centerSlot + taps - j];
                    float* pp = rowPtrs[centerSlot + j];
                    var kj = Vector256.Create(kp[j]);
                    a0 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i), Avx.LoadVector256(pp + i)), kj, a0);
                    a1 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i + 8), Avx.LoadVector256(pp + i + 8)), kj, a1);
                    a2 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i + 16), Avx.LoadVector256(pp + i + 16)), kj, a2);
                    a3 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i + 24), Avx.LoadVector256(pp + i + 24)), kj, a3);
                }

                var i0 = Avx.ConvertToVector256Int32(a0);
                var i1 = Avx.ConvertToVector256Int32(a1);
                var i2 = Avx.ConvertToVector256Int32(a2);
                var i3 = Avx.ConvertToVector256Int32(a3);
                var s01 = Avx2.PackSignedSaturate(i0, i1);
                var s23 = Avx2.PackSignedSaturate(i2, i3);
                var b = Avx2.PackUnsignedSaturate(s01, s23);
                Avx.Store(dstRow + i, Avx2.PermuteVar8x32(b.AsInt32(), perm).AsByte());
            }
            for (; i <= tileFloats - 8; i += 8)
            {
                var a0 = Avx.Multiply(Avx.LoadVector256(pc + i), k0);
                for (int j = 1; j <= r; j++)
                {
                    float* pm = rowPtrs[centerSlot + taps - j];
                    float* pp = rowPtrs[centerSlot + j];
                    a0 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i), Avx.LoadVector256(pp + i)), Vector256.Create(kp[j]), a0);
                }
                var iv = Avx.ConvertToVector256Int32(a0);
                var p16 = Sse2.PackSignedSaturate(iv.GetLower(), iv.GetUpper());
                var p8 = Sse2.PackUnsignedSaturate(p16, p16);
                *(ulong*)(dstRow + i) = p8.AsUInt64().GetElement(0);
            }
        }

        float k0s = kp[0];
        for (; i < tileFloats; i++)
        {
            float acc = pc[i] * k0s;
            for (int j = 1; j <= r; j++)
                acc += (rowPtrs[centerSlot + taps - j][i] + rowPtrs[centerSlot + j][i]) * kp[j];
            int v = (int)MathF.Round(acc);
            dstRow[i] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
        }
    }

    /// <summary>Fused symmetric V-kernel + unsharp combine directly from YMM blurred floats.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurColTileUnsharp(float** rowPtrs, int centerSlot, int r, int taps, float* kp,
        byte* srcRow, byte* dstRow, int tileFloats, float kAmt, float threshold, bool opaque)
    {
        float* pc = rowPtrs[centerSlot];
        int i = 0;

        if (Avx2.IsSupported && Fma.IsSupported)
        {
            var k0 = Vector256.Create(kp[0]);
            var vk = Vector256.Create(kAmt);
            var vThresh = Vector256.Create(threshold);
            var absMask = Vector256.Create(0x7FFFFFFF).AsSingle();
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            var perm = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
            bool hasThresh = threshold > 0f;
            uint* blTmp = stackalloc uint[8];

            for (; i <= tileFloats - 32; i += 32)
            {
                var a0 = Avx.Multiply(Avx.LoadVector256(pc + i), k0);
                var a1 = Avx.Multiply(Avx.LoadVector256(pc + i + 8), k0);
                var a2 = Avx.Multiply(Avx.LoadVector256(pc + i + 16), k0);
                var a3 = Avx.Multiply(Avx.LoadVector256(pc + i + 24), k0);

                for (int j = 1; j <= r; j++)
                {
                    float* pm = rowPtrs[centerSlot + taps - j];
                    float* pp = rowPtrs[centerSlot + j];
                    var kj = Vector256.Create(kp[j]);
                    a0 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i), Avx.LoadVector256(pp + i)), kj, a0);
                    a1 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i + 8), Avx.LoadVector256(pp + i + 8)), kj, a1);
                    a2 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i + 16), Avx.LoadVector256(pp + i + 16)), kj, a2);
                    a3 = Fma.MultiplyAdd(Avx.Add(Avx.LoadVector256(pm + i + 24), Avx.LoadVector256(pp + i + 24)), kj, a3);
                }

                var srcBytes = Avx.LoadVector256(srcRow + i);
                bool chunkOpaque = opaque;
                Vector256<byte> blBytes = default;
                if (!chunkOpaque)
                {
                    var bi0 = Avx.ConvertToVector256Int32(a0);
                    var bi1 = Avx.ConvertToVector256Int32(a1);
                    var bi2 = Avx.ConvertToVector256Int32(a2);
                    var bi3 = Avx.ConvertToVector256Int32(a3);
                    blBytes = Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(bi0, bi1), Avx2.PackSignedSaturate(bi2, bi3)).AsInt32(), perm).AsByte();
                    chunkOpaque = Avx2.TestC(Avx2.And(srcBytes, blBytes), alphaMask);
                }

                if (chunkOpaque)
                {
                    var s0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(srcRow + i));
                    var s1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(srcRow + i + 8));
                    var s2 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(srcRow + i + 16));
                    var s3 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(srcRow + i + 24));

                    var d0 = Avx.Subtract(s0, Avx.RoundToNearestInteger(a0));
                    var d1 = Avx.Subtract(s1, Avx.RoundToNearestInteger(a1));
                    var d2 = Avx.Subtract(s2, Avx.RoundToNearestInteger(a2));
                    var d3 = Avx.Subtract(s3, Avx.RoundToNearestInteger(a3));

                    if (hasThresh)
                    {
                        d0 = Avx.And(d0, Avx.CompareGreaterThanOrEqual(Avx.And(d0, absMask), vThresh));
                        d1 = Avx.And(d1, Avx.CompareGreaterThanOrEqual(Avx.And(d1, absMask), vThresh));
                        d2 = Avx.And(d2, Avx.CompareGreaterThanOrEqual(Avx.And(d2, absMask), vThresh));
                        d3 = Avx.And(d3, Avx.CompareGreaterThanOrEqual(Avx.And(d3, absMask), vThresh));
                    }

                    var o0 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(d0, vk, s0));
                    var o1 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(d1, vk, s1));
                    var o2 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(d2, vk, s2));
                    var o3 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(d3, vk, s3));
                    var packed = Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(o0, o1), Avx2.PackSignedSaturate(o2, o3)).AsInt32(), perm).AsByte();
                    Avx.Store(dstRow + i, Avx2.Or(packed, alphaMask));
                }
                else
                {
                    Avx.Store((byte*)blTmp, blBytes);
                    uint* sp = (uint*)(srcRow + i);
                    uint* dp = (uint*)(dstRow + i);
                    for (int p = 0; p < 8; p++)
                        dp[p] = UnsharpPixelScalar(sp[p], blTmp[p], kAmt, threshold);
                }
            }
        }

        // Scalar tail (4 bytes = 1 pixel at a time).
        float k0s = kp[0];
        for (; i < tileFloats; i += 4)
        {
            float ab = pc[i] * k0s, ag = pc[i + 1] * k0s, ar = pc[i + 2] * k0s, aa = pc[i + 3] * k0s;
            for (int j = 1; j <= r; j++)
            {
                float* pm = rowPtrs[centerSlot + taps - j];
                float* pp = rowPtrs[centerSlot + j];
                float kj = kp[j];
                ab += (pm[i] + pp[i]) * kj;
                ag += (pm[i + 1] + pp[i + 1]) * kj;
                ar += (pm[i + 2] + pp[i + 2]) * kj;
                aa += (pm[i + 3] + pp[i + 3]) * kj;
            }
            uint bl = ((uint)Px.Clamp8((int)MathF.Round(aa)) << 24)
                    | ((uint)Px.Clamp8((int)MathF.Round(ar)) << 16)
                    | ((uint)Px.Clamp8((int)MathF.Round(ag)) << 8)
                    | (uint)Px.Clamp8((int)MathF.Round(ab));
            *(uint*)(dstRow + i) = UnsharpPixelScalar(*(uint*)(srcRow + i), bl, kAmt, threshold);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UnsharpPixelScalar(uint sp, uint blp, float kAmt, float threshold)
    {
        if (sp < 0x01000000u) return 0;
        Px.Unpack(sp, out int r, out int g, out int b, out int a);
        Px.Unpack(blp, out int br, out int bg, out int bb, out _);
        int dr = r - br, dg = g - bg, db = b - bb;
        if (Math.Abs(dr) >= threshold) r = Px.Clamp8((int)MathF.Round(r + dr * kAmt));
        if (Math.Abs(dg) >= threshold) g = Px.Clamp8((int)MathF.Round(g + dg * kAmt));
        if (Math.Abs(db) >= threshold) b = Px.Clamp8((int)MathF.Round(b + db * kAmt));
        return Px.Pack(r, g, b, a);
    }

    /* ========================================================================
     *  Large-radius path (sigma > 2.5): Exact 3-box blur (signed int32 AVX2)
     * ======================================================================== */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RunBox(byte* src, int srcStride, byte* tmp, byte* dst, int dstStride,
        int w, int h, int bpp, double sigma, CancellationToken ct)
    {
        int* radii = stackalloc int[3];
        ComputeBoxRadii(sigma, radii, out int nRadii, out int R, out double product);
        if (nRadii == 0)
        {
            long rowBytes = (long)w * bpp;
            for (int y = 0; y < h; y++)
                Buffer.MemoryCopy(src + (long)y * srcStride, dst + (long)y * dstStride, rowBytes, rowBytes);
            return;
        }

        // Signed int32 path handles all sigma <= ~101.8 (entire UI range 0.1..100) with vcvtdq2ps.
        if (nRadii == 3 && product <= int.MaxValue)
        {
            int r0 = radii[0], r1 = radii[1], r2 = radii[2];
            float inv = 1f / ((float)(2 * r0 + 1) * (2 * r1 + 1) * (2 * r2 + 1));
            int tmpStride = w * bpp;

            if (bpp == 4)
                BoxHorizontalBgra(src, srcStride, tmp, tmpStride, w, h, r0, r1, r2, inv, ct);
            else
                BoxHorizontalMask(src, srcStride, tmp, tmpStride, w, h, r0, r1, r2, inv, ct);

            BoxVerticalTiled(tmp, tmpStride, dst, dstStride, w * bpp, h, r0, r1, r2, inv, ct);
            return;
        }

        RunBoxLargeFallback(src, srcStride, tmp, dst, dstStride, w, h, bpp, radii, nRadii, R, product, ct);
    }

    /* ---- Horizontal BGRA: 2 rows simultaneously in Vector256<int>, fused Widen + clamp-free Pass 2/3 + fused Normalize ---- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxHorizontalBgra(byte* src, int srcStride, byte* tmp, int tmpStride,
        int w, int h, int r0, int r1, int r2, float inv, CancellationToken ct)
    {
        int n1 = w + 2 * (r1 + r2);
        int n2 = w + 2 * r2;
        int bufInts = (n1 + n2) * 8;
        int chunk = Math.Max(16, (h / (Environment.ProcessorCount * 4)) & ~1);
        if (chunk < 2) chunk = 2;
        var po = new ParallelOptions { CancellationToken = ct };

        if ((long)w * h < (1 << 14))
        {
            int[] scratch = ArrayPool<int>.Shared.Rent(bufInts);
            try
            {
                fixed (int* sp = scratch)
                    BoxHorizontalBgraChunk(src, srcStride, tmp, tmpStride, w, 0, h, r0, r1, r2, inv, sp, sp + n1 * 8);
            }
            finally { ArrayPool<int>.Shared.Return(scratch); }
        }
        else
        {
            Parallel.ForEach(Partitioner.Create(0, h, chunk), po,
                () => ArrayPool<int>.Shared.Rent(bufInts),
                (range, _, scratch) =>
                {
                    fixed (int* sp = scratch)
                        BoxHorizontalBgraChunk(src, srcStride, tmp, tmpStride, w, range.Item1, range.Item2, r0, r1, r2, inv, sp, sp + n1 * 8);
                    return scratch;
                },
                scratch => ArrayPool<int>.Shared.Return(scratch));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxHorizontalBgraChunk(byte* src, int srcStride, byte* tmp, int tmpStride,
        int w, int y0, int y1, int r0, int r1, int r2, float inv, int* bufA, int* bufB)
    {
        int n2 = w + 2 * r2;
        int xStart = -(r1 + r2);
        int xEnd = w + (r1 + r2);
        int wLast = w - 1;
        int safeStart = Math.Max(xStart, r0);
        int safeEnd = Math.Min(xEnd, w - r0 - 1);
        if (safeEnd < safeStart) safeEnd = safeStart;
        int d1 = 2 * r1 + 1;
        int d2 = 2 * r2 + 1;

        int y = y0;
        if (Avx2.IsSupported)
        {
            var vInv = Vector256.Create(inv);
            var vHalf = Vector256.Create(0.5f);
            bool fma = Fma.IsSupported;

            for (; y + 1 < y1; y += 2)
            {
                uint* s0 = (uint*)(src + (long)y * srcStride);
                uint* s1 = (uint*)(src + (long)(y + 1) * srcStride);
                uint* o0 = (uint*)(tmp + (long)y * tmpStride);
                uint* o1 = (uint*)(tmp + (long)(y + 1) * tmpStride);

                // Pass 1: fused Widen + edge repeat -> bufA[0..n1-1] (8 ints per step = 2 rows).
                var v = Vector256<int>.Zero;
                for (int k = -r0; k <= r0; k++)
                {
                    int cx = Math.Clamp(xStart + k, 0, wLast);
                    ulong twoPx = (ulong)s0[cx] | ((ulong)s1[cx] << 32);
                    v = Avx2.Add(v, Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(twoPx).AsByte()));
                }

                int idx = 0;
                int x = xStart;
                int headEnd = Math.Min(safeStart, xEnd);
                for (; x < headEnd; x++, idx++)
                {
                    Avx.Store(bufA + (long)idx * 8, v);
                    int ax = Math.Clamp(x + r0 + 1, 0, wLast);
                    int sx = Math.Clamp(x - r0, 0, wLast);
                    ulong aPx = (ulong)s0[ax] | ((ulong)s1[ax] << 32);
                    ulong bPx = (ulong)s0[sx] | ((ulong)s1[sx] << 32);
                    v = Avx2.Add(v, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(aPx).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(bPx).AsByte())));
                }

                if (x < safeEnd)
                {
                    uint* a0 = s0 + (x + r0 + 1), a1 = s1 + (x + r0 + 1);
                    uint* b0 = s0 + (x - r0), b1 = s1 + (x - r0);
                    int* o = bufA + (long)idx * 8;
                    int count = safeEnd - x;
                    idx += count;
                    x = safeEnd;
                    for (int c = 0; c < count; c++, a0++, a1++, b0++, b1++, o += 8)
                    {
                        Avx.Store(o, v);
                        ulong aPx = (ulong)(*a0) | ((ulong)(*a1) << 32);
                        ulong bPx = (ulong)(*b0) | ((ulong)(*b1) << 32);
                        v = Avx2.Add(v, Avx2.Subtract(
                            Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(aPx).AsByte()),
                            Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(bPx).AsByte())));
                    }
                }

                for (; x < xEnd; x++, idx++)
                {
                    Avx.Store(bufA + (long)idx * 8, v);
                    int ax = Math.Clamp(x + r0 + 1, 0, wLast);
                    int sx = Math.Clamp(x - r0, 0, wLast);
                    ulong aPx = (ulong)s0[ax] | ((ulong)s1[ax] << 32);
                    ulong bPx = (ulong)s0[sx] | ((ulong)s1[sx] << 32);
                    v = Avx2.Add(v, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(aPx).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(bPx).AsByte())));
                }

                // Pass 2: 100% clamp-free sequential stream bufA -> bufB[0..n2-1].
                v = Vector256<int>.Zero;
                for (int u = 0; u < d1; u++) v = Avx2.Add(v, Avx.LoadVector256(bufA + (long)u * 8));
                int* pAdd = bufA + (long)d1 * 8;
                int* pSub = bufA;
                int* pOut = bufB;
                for (int i = 0; i < n2 - 1; i++, pAdd += 8, pSub += 8, pOut += 8)
                {
                    Avx.Store(pOut, v);
                    v = Avx2.Add(v, Avx2.Subtract(Avx.LoadVector256(pAdd), Avx.LoadVector256(pSub)));
                }
                Avx.Store(pOut, v);

                // Pass 3: 100% clamp-free sequential stream bufB -> fused Normalize -> byte* o0, o1.
                v = Vector256<int>.Zero;
                for (int u = 0; u < d2; u++) v = Avx2.Add(v, Avx.LoadVector256(bufB + (long)u * 8));
                pAdd = bufB + (long)d2 * 8;
                pSub = bufB;
                for (int i = 0; i < w; i++, pAdd += 8, pSub += 8)
                {
                    EmitTwoBgraPixels(o0, o1, i, v, vInv, vHalf, fma);
                    if (i + 1 < w)
                        v = Avx2.Add(v, Avx2.Subtract(Avx.LoadVector256(pAdd), Avx.LoadVector256(pSub)));
                }
            }
        }

        // Remaining single row (or non-AVX2 fallback).
        for (; y < y1; y++)
            BoxHorizontalBgraSingleRow(src + (long)y * srcStride, tmp + (long)y * tmpStride, w, r0, r1, r2, inv, bufA, bufB);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitTwoBgraPixels(uint* o0, uint* o1, int x, Vector256<int> a3,
        Vector256<float> vInv, Vector256<float> vHalf, bool fma)
    {
        var vf = Avx.ConvertToVector256Single(a3);
        var scaled = fma ? Fma.MultiplyAdd(vf, vInv, vHalf) : Avx.Add(Avx.Multiply(vf, vInv), vHalf);
        var i32 = Avx.ConvertToVector256Int32WithTruncation(scaled);
        var p16 = Sse2.PackSignedSaturate(i32.GetLower(), i32.GetUpper());
        var p8 = Sse2.PackUnsignedSaturate(p16, p16).AsUInt32();
        o0[x] = p8.GetElement(0);
        o1[x] = p8.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxHorizontalBgraSingleRow(byte* s, byte* t, int w, int r0, int r1, int r2, float inv, int* bufA, int* bufB)
    {
        int n2 = w + 2 * r2;
        int xStart = -(r1 + r2);
        int xEnd = w + (r1 + r2);
        int wLast = w - 1;
        int d1 = 2 * r1 + 1;
        int d2 = 2 * r2 + 1;

        var v = Vector128<int>.Zero;
        for (int k = -r0; k <= r0; k++)
        {
            byte* p = s + Math.Clamp(xStart + k, 0, wLast) * 4;
            v += Vector128.Create((int)p[0], p[1], p[2], p[3]);
        }
        int idx = 0;
        for (int x = xStart; x < xEnd; x++, idx++)
        {
            Vector128.Store(v, bufA + (long)idx * 4);
            byte* pa = s + Math.Clamp(x + r0 + 1, 0, wLast) * 4;
            byte* pb = s + Math.Clamp(x - r0, 0, wLast) * 4;
            v += Vector128.Create((int)pa[0], pa[1], pa[2], pa[3]) - Vector128.Create((int)pb[0], pb[1], pb[2], pb[3]);
        }

        v = Vector128<int>.Zero;
        for (int u = 0; u < d1; u++) v += Vector128.Load(bufA + (long)u * 4);
        for (int i = 0; i < n2; i++)
        {
            Vector128.Store(v, bufB + (long)i * 4);
            if (i + 1 < n2) v += Vector128.Load(bufA + (long)(i + d1) * 4) - Vector128.Load(bufA + (long)i * 4);
        }

        v = Vector128<int>.Zero;
        for (int u = 0; u < d2; u++) v += Vector128.Load(bufB + (long)u * 4);
        var vInv = Vector128.Create(inv);
        var vHalf = Vector128.Create(0.5f);
        for (int i = 0; i < w; i++)
        {
            var i32 = Vector128.ConvertToInt32(Vector128.ConvertToSingle(v) * vInv + vHalf);
            byte* o = t + i * 4;
            o[0] = (byte)i32.GetElement(0);
            o[1] = (byte)i32.GetElement(1);
            o[2] = (byte)i32.GetElement(2);
            o[3] = (byte)i32.GetElement(3);
            if (i + 1 < w) v += Vector128.Load(bufB + (long)(i + d2) * 4) - Vector128.Load(bufB + (long)i * 4);
        }
    }

    /* ---- Horizontal Mask: fused 3-stage sliding ring buffer, 8 rows in Vector256<int> (L1-resident!) ---- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxHorizontalMask(byte* src, int srcStride, byte* tmp, int tmpStride,
        int w, int h, int r0, int r1, int r2, float inv, CancellationToken ct)
    {
        int len1 = (int)BitOperations.RoundUpToPowerOf2((uint)(2 * r1 + 2));
        int len2 = (int)BitOperations.RoundUpToPowerOf2((uint)(2 * r2 + 2));
        int ringInts = (len1 + len2) * 8;
        int chunk = Math.Max(32, (h / (Environment.ProcessorCount * 4)) & ~7);
        if (chunk < 8) chunk = 8;
        var po = new ParallelOptions { CancellationToken = ct };

        if ((long)w * h < (1 << 16))
        {
            int[] scratch = ArrayPool<int>.Shared.Rent(ringInts);
            try
            {
                fixed (int* sp = scratch)
                    BoxHorizontalMaskChunk(src, srcStride, tmp, tmpStride, w, 0, h, r0, r1, r2, inv, sp, len1 - 1, sp + len1 * 8, len2 - 1);
            }
            finally { ArrayPool<int>.Shared.Return(scratch); }
        }
        else
        {
            Parallel.ForEach(Partitioner.Create(0, h, chunk), po,
                () => ArrayPool<int>.Shared.Rent(ringInts),
                (range, _, scratch) =>
                {
                    fixed (int* sp = scratch)
                        BoxHorizontalMaskChunk(src, srcStride, tmp, tmpStride, w, range.Item1, range.Item2, r0, r1, r2, inv, sp, len1 - 1, sp + len1 * 8, len2 - 1);
                    return scratch;
                },
                scratch => ArrayPool<int>.Shared.Return(scratch));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxHorizontalMaskChunk(byte* src, int srcStride, byte* tmp, int tmpStride,
        int w, int y0, int y1, int r0, int r1, int r2, float inv,
        int* ring1, int mask1, int* ring2, int mask2)
    {
        int wMax = w - 1;
        int R = r0 + r1 + r2;
        int subOff = r1 + r2 - r0 - 1;
        int safeX0 = Math.Max(1, -subOff);
        int safeX1 = Math.Min(w, w - R);
        if (safeX1 < safeX0) safeX1 = safeX0;

        int y = y0;
        if (Avx2.IsSupported)
        {
            var vInv = Vector256.Create(inv);
            var vHalf = Vector256.Create(0.5f);
            bool fma = Fma.IsSupported;

            for (; y + 7 < y1; y += 8)
            {
                byte* s0 = src + (long)y * srcStride;
                byte* s1 = s0 + srcStride; byte* s2 = s1 + srcStride; byte* s3 = s2 + srcStride;
                byte* s4 = s3 + srcStride; byte* s5 = s4 + srcStride; byte* s6 = s5 + srcStride; byte* s7 = s6 + srcStride;

                byte* t0 = tmp + (long)y * tmpStride;
                byte* t1p = t0 + tmpStride; byte* t2p = t1p + tmpStride; byte* t3 = t2p + tmpStride;
                byte* t4 = t3 + tmpStride; byte* t5 = t4 + tmpStride; byte* t6 = t5 + tmpStride; byte* t7 = t6 + tmpStride;

                var a1 = Vector256<int>.Zero;
                int t1 = -r1 - r2;
                for (int k = -r0; k <= r0; k++)
                {
                    int cx = Math.Clamp(t1 + k, 0, wMax);
                    ulong b8 = (ulong)s0[cx] | ((ulong)s1[cx] << 8) | ((ulong)s2[cx] << 16) | ((ulong)s3[cx] << 24)
                             | ((ulong)s4[cx] << 32) | ((ulong)s5[cx] << 40) | ((ulong)s6[cx] << 48) | ((ulong)s7[cx] << 56);
                    a1 = Avx2.Add(a1, Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(b8).AsByte()));
                }
                Avx.Store(ring1 + (t1 & mask1) * 8, a1);

                int t1End = r1 - r2;
                for (t1++; t1 <= t1End; t1++)
                {
                    int ax = Math.Clamp(t1 + r0, 0, wMax), sx = Math.Clamp(t1 - r0 - 1, 0, wMax);
                    ulong a8 = (ulong)s0[ax] | ((ulong)s1[ax] << 8) | ((ulong)s2[ax] << 16) | ((ulong)s3[ax] << 24)
                             | ((ulong)s4[ax] << 32) | ((ulong)s5[ax] << 40) | ((ulong)s6[ax] << 48) | ((ulong)s7[ax] << 56);
                    ulong b8 = (ulong)s0[sx] | ((ulong)s1[sx] << 8) | ((ulong)s2[sx] << 16) | ((ulong)s3[sx] << 24)
                             | ((ulong)s4[sx] << 32) | ((ulong)s5[sx] << 40) | ((ulong)s6[sx] << 48) | ((ulong)s7[sx] << 56);
                    a1 = Avx2.Add(a1, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(a8).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(b8).AsByte())));
                    Avx.Store(ring1 + (t1 & mask1) * 8, a1);
                }

                var a2 = Vector256<int>.Zero;
                int t2 = -r2;
                for (int k = -r1; k <= r1; k++)
                    a2 = Avx2.Add(a2, Avx.LoadVector256(ring1 + ((t2 + k) & mask1) * 8));
                Avx.Store(ring2 + (t2 & mask2) * 8, a2);

                int t2End = r2;
                for (t2++; t2 <= t2End; t2++)
                {
                    int curT1 = t2 + r1;
                    int ax = Math.Clamp(curT1 + r0, 0, wMax), sx = Math.Clamp(curT1 - r0 - 1, 0, wMax);
                    ulong a8 = (ulong)s0[ax] | ((ulong)s1[ax] << 8) | ((ulong)s2[ax] << 16) | ((ulong)s3[ax] << 24)
                             | ((ulong)s4[ax] << 32) | ((ulong)s5[ax] << 40) | ((ulong)s6[ax] << 48) | ((ulong)s7[ax] << 56);
                    ulong b8 = (ulong)s0[sx] | ((ulong)s1[sx] << 8) | ((ulong)s2[sx] << 16) | ((ulong)s3[sx] << 24)
                             | ((ulong)s4[sx] << 32) | ((ulong)s5[sx] << 40) | ((ulong)s6[sx] << 48) | ((ulong)s7[sx] << 56);
                    a1 = Avx2.Add(a1, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(a8).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(b8).AsByte())));
                    a2 = Avx2.Add(a2, Avx2.Subtract(a1, Avx.LoadVector256(ring1 + ((t2 - r1 - 1) & mask1) * 8)));
                    Avx.Store(ring1 + (curT1 & mask1) * 8, a1);
                    Avx.Store(ring2 + (t2 & mask2) * 8, a2);
                }

                var a3 = Vector256<int>.Zero;
                for (int k = -r2; k <= r2; k++)
                    a3 = Avx2.Add(a3, Avx.LoadVector256(ring2 + (k & mask2) * 8));

                EmitEightMaskBytes(t0, t1p, t2p, t3, t4, t5, t6, t7, 0, a3, vInv, vHalf, fma);

                int headEnd = Math.Min(safeX0, w);
                for (int x = 1; x < headEnd; x++)
                {
                    int curT2 = x + r2, curT1 = curT2 + r1;
                    int ax = Math.Clamp(x + R, 0, wMax), sx = Math.Clamp(x + subOff, 0, wMax);
                    ulong a8 = (ulong)s0[ax] | ((ulong)s1[ax] << 8) | ((ulong)s2[ax] << 16) | ((ulong)s3[ax] << 24)
                             | ((ulong)s4[ax] << 32) | ((ulong)s5[ax] << 40) | ((ulong)s6[ax] << 48) | ((ulong)s7[ax] << 56);
                    ulong b8 = (ulong)s0[sx] | ((ulong)s1[sx] << 8) | ((ulong)s2[sx] << 16) | ((ulong)s3[sx] << 24)
                             | ((ulong)s4[sx] << 32) | ((ulong)s5[sx] << 40) | ((ulong)s6[sx] << 48) | ((ulong)s7[sx] << 56);
                    a1 = Avx2.Add(a1, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(a8).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(b8).AsByte())));
                    a2 = Avx2.Add(a2, Avx2.Subtract(a1, Avx.LoadVector256(ring1 + ((curT2 - r1 - 1) & mask1) * 8)));
                    Avx.Store(ring1 + (curT1 & mask1) * 8, a1);
                    a3 = Avx2.Add(a3, Avx2.Subtract(a2, Avx.LoadVector256(ring2 + ((x - r2 - 1) & mask2) * 8)));
                    Avx.Store(ring2 + (curT2 & mask2) * 8, a2);
                    EmitEightMaskBytes(t0, t1p, t2p, t3, t4, t5, t6, t7, x, a3, vInv, vHalf, fma);
                }

                for (int x = safeX0; x < safeX1; x++)
                {
                    int curT2 = x + r2, curT1 = curT2 + r1;
                    int ax = x + R, sx = x + subOff;
                    ulong a8 = (ulong)s0[ax] | ((ulong)s1[ax] << 8) | ((ulong)s2[ax] << 16) | ((ulong)s3[ax] << 24)
                             | ((ulong)s4[ax] << 32) | ((ulong)s5[ax] << 40) | ((ulong)s6[ax] << 48) | ((ulong)s7[ax] << 56);
                    ulong b8 = (ulong)s0[sx] | ((ulong)s1[sx] << 8) | ((ulong)s2[sx] << 16) | ((ulong)s3[sx] << 24)
                             | ((ulong)s4[sx] << 32) | ((ulong)s5[sx] << 40) | ((ulong)s6[sx] << 48) | ((ulong)s7[sx] << 56);
                    a1 = Avx2.Add(a1, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(a8).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(b8).AsByte())));
                    a2 = Avx2.Add(a2, Avx2.Subtract(a1, Avx.LoadVector256(ring1 + ((curT2 - r1 - 1) & mask1) * 8)));
                    Avx.Store(ring1 + (curT1 & mask1) * 8, a1);
                    a3 = Avx2.Add(a3, Avx2.Subtract(a2, Avx.LoadVector256(ring2 + ((x - r2 - 1) & mask2) * 8)));
                    Avx.Store(ring2 + (curT2 & mask2) * 8, a2);
                    EmitEightMaskBytes(t0, t1p, t2p, t3, t4, t5, t6, t7, x, a3, vInv, vHalf, fma);
                }

                for (int x = Math.Max(safeX1, 1); x < w; x++)
                {
                    int curT2 = x + r2, curT1 = curT2 + r1;
                    int ax = Math.Clamp(x + R, 0, wMax), sx = Math.Clamp(x + subOff, 0, wMax);
                    ulong a8 = (ulong)s0[ax] | ((ulong)s1[ax] << 8) | ((ulong)s2[ax] << 16) | ((ulong)s3[ax] << 24)
                             | ((ulong)s4[ax] << 32) | ((ulong)s5[ax] << 40) | ((ulong)s6[ax] << 48) | ((ulong)s7[ax] << 56);
                    ulong b8 = (ulong)s0[sx] | ((ulong)s1[sx] << 8) | ((ulong)s2[sx] << 16) | ((ulong)s3[sx] << 24)
                             | ((ulong)s4[sx] << 32) | ((ulong)s5[sx] << 40) | ((ulong)s6[sx] << 48) | ((ulong)s7[sx] << 56);
                    a1 = Avx2.Add(a1, Avx2.Subtract(
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(a8).AsByte()),
                        Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(b8).AsByte())));
                    a2 = Avx2.Add(a2, Avx2.Subtract(a1, Avx.LoadVector256(ring1 + ((curT2 - r1 - 1) & mask1) * 8)));
                    Avx.Store(ring1 + (curT1 & mask1) * 8, a1);
                    a3 = Avx2.Add(a3, Avx2.Subtract(a2, Avx.LoadVector256(ring2 + ((x - r2 - 1) & mask2) * 8)));
                    Avx.Store(ring2 + (curT2 & mask2) * 8, a2);
                    EmitEightMaskBytes(t0, t1p, t2p, t3, t4, t5, t6, t7, x, a3, vInv, vHalf, fma);
                }
            }
        }

        // Remainder < 8 rows (L1 ring scalar with clamp-free interior).
        for (; y < y1; y++)
        {
            byte* s = src + (long)y * srcStride;
            byte* t = tmp + (long)y * tmpStride;
            int a1 = 0, t1 = -r1 - r2;
            for (int k = -r0; k <= r0; k++) a1 += s[Math.Clamp(t1 + k, 0, wMax)];
            ring1[t1 & mask1] = a1;
            int t1End = r1 - r2;
            for (t1++; t1 <= t1End; t1++)
            {
                a1 += s[Math.Clamp(t1 + r0, 0, wMax)] - s[Math.Clamp(t1 - r0 - 1, 0, wMax)];
                ring1[t1 & mask1] = a1;
            }
            int a2 = 0, t2 = -r2;
            for (int k = -r1; k <= r1; k++) a2 += ring1[(t2 + k) & mask1];
            ring2[t2 & mask2] = a2;
            int t2End = r2;
            for (t2++; t2 <= t2End; t2++)
            {
                int curT1 = t2 + r1;
                a1 += s[Math.Clamp(curT1 + r0, 0, wMax)] - s[Math.Clamp(curT1 - r0 - 1, 0, wMax)];
                a2 += a1 - ring1[(t2 - r1 - 1) & mask1];
                ring1[curT1 & mask1] = a1;
                ring2[t2 & mask2] = a2;
            }
            int a3 = 0;
            for (int k = -r2; k <= r2; k++) a3 += ring2[k & mask2];
            t[0] = (byte)(a3 * inv + 0.5f);

            int headEnd = Math.Min(safeX0, w);
            for (int x = 1; x < headEnd; x++)
            {
                int curT2 = x + r2, curT1 = curT2 + r1;
                a1 += s[Math.Clamp(x + R, 0, wMax)] - s[Math.Clamp(x + subOff, 0, wMax)];
                a2 += a1 - ring1[(curT2 - r1 - 1) & mask1];
                ring1[curT1 & mask1] = a1;
                a3 += a2 - ring2[(x - r2 - 1) & mask2];
                ring2[curT2 & mask2] = a2;
                t[x] = (byte)(a3 * inv + 0.5f);
            }
            for (int x = safeX0; x < safeX1; x++)
            {
                int curT2 = x + r2, curT1 = curT2 + r1;
                a1 += s[x + R] - s[x + subOff];
                a2 += a1 - ring1[(curT2 - r1 - 1) & mask1];
                ring1[curT1 & mask1] = a1;
                a3 += a2 - ring2[(x - r2 - 1) & mask2];
                ring2[curT2 & mask2] = a2;
                t[x] = (byte)(a3 * inv + 0.5f);
            }
            for (int x = Math.Max(safeX1, 1); x < w; x++)
            {
                int curT2 = x + r2, curT1 = curT2 + r1;
                a1 += s[Math.Clamp(x + R, 0, wMax)] - s[Math.Clamp(x + subOff, 0, wMax)];
                a2 += a1 - ring1[(curT2 - r1 - 1) & mask1];
                ring1[curT1 & mask1] = a1;
                a3 += a2 - ring2[(x - r2 - 1) & mask2];
                ring2[curT2 & mask2] = a2;
                t[x] = (byte)(a3 * inv + 0.5f);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitEightMaskBytes(byte* t0, byte* t1, byte* t2, byte* t3, byte* t4, byte* t5, byte* t6, byte* t7,
        int x, Vector256<int> a3, Vector256<float> vInv, Vector256<float> vHalf, bool fma)
    {
        var vf = Avx.ConvertToVector256Single(a3);
        var scaled = fma ? Fma.MultiplyAdd(vf, vInv, vHalf) : Avx.Add(Avx.Multiply(vf, vInv), vHalf);
        var i32 = Avx.ConvertToVector256Int32WithTruncation(scaled);
        var p16 = Sse2.PackSignedSaturate(i32.GetLower(), i32.GetUpper());
        ulong out8 = Sse2.PackUnsignedSaturate(p16, p16).AsUInt64().GetElement(0);
        t0[x] = (byte)out8; t1[x] = (byte)(out8 >> 8); t2[x] = (byte)(out8 >> 16); t3[x] = (byte)(out8 >> 24);
        t4[x] = (byte)(out8 >> 32); t5[x] = (byte)(out8 >> 40); t6[x] = (byte)(out8 >> 48); t7[x] = (byte)(out8 >> 56);
    }

    /* ---- Vertical: 64-byte-aligned 2D-tiled fused 3-stage sliding-ring-buffer AVX2 ---- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxVerticalTiled(byte* tmp, int tmpStride, byte* dst, int dstStride,
        int rowBytes, int h, int r0, int r1, int r2, float inv, CancellationToken ct)
    {
        const int StripBytes = 64; // 16 BGRA pixels or 64 Mask pixels = 1 exact cache line (0 false sharing!)
        int colStrips = (rowBytes + StripBytes - 1) / StripBytes;
        int R = r0 + r1 + r2;

        // 2D tiling: limit row span per tile to stay within STLB while keeping halo small.
        int targetBandH = Math.Max(512, 8 * R);
        int rowBands = Math.Max(1, (h + targetBandH - 1) / targetBandH);
        int bandH = (h + rowBands - 1) / rowBands;
        int totalTiles = rowBands * colStrips;

        int len1 = (int)BitOperations.RoundUpToPowerOf2((uint)(2 * r1 + 2));
        int len2 = (int)BitOperations.RoundUpToPowerOf2((uint)(2 * r2 + 2));
        int ringInts = (len1 + len2) * StripBytes;

        var po = new ParallelOptions { CancellationToken = ct };

        if ((long)rowBytes * h < (1 << 16) || totalTiles == 1)
        {
            int[] scratch = ArrayPool<int>.Shared.Rent(ringInts);
            try
            {
                fixed (int* sp = scratch)
                {
                    int* ring1 = sp;
                    int* ring2 = sp + len1 * StripBytes;
                    for (int rb = 0; rb < rowBands; rb++)
                    {
                        int y0 = rb * bandH, y1 = Math.Min(y0 + bandH, h);
                        for (int cs = 0; cs < colStrips; cs++)
                        {
                            int col0 = cs * StripBytes;
                            int ch = Math.Min(StripBytes, rowBytes - col0);
                            if (ch == StripBytes && Avx2.IsSupported)
                                BoxVerticalTile64Avx2(tmp + col0, tmpStride, dst + col0, dstStride, h, y0, y1, r0, r1, r2, inv, ring1, len1 - 1, ring2, len2 - 1);
                            else
                                BoxVerticalTileTail(tmp + col0, tmpStride, dst + col0, dstStride, ch, h, y0, y1, r0, r1, r2, inv, ring1, len1 - 1, ring2, len2 - 1);
                        }
                    }
                }
            }
            finally { ArrayPool<int>.Shared.Return(scratch); }
            return;
        }

        Parallel.For(0, totalTiles, po,
            () => ArrayPool<int>.Shared.Rent(ringInts),
            (ti, _, scratch) =>
            {
                int rb = ti / colStrips;
                int cs = ti - rb * colStrips;
                int y0 = rb * bandH;
                int y1 = Math.Min(y0 + bandH, h);
                int col0 = cs * StripBytes;
                int ch = Math.Min(StripBytes, rowBytes - col0);
                fixed (int* sp = scratch)
                {
                    int* ring1 = sp;
                    int* ring2 = sp + len1 * StripBytes;
                    if (ch == StripBytes && Avx2.IsSupported)
                        BoxVerticalTile64Avx2(tmp + col0, tmpStride, dst + col0, dstStride, h, y0, y1, r0, r1, r2, inv, ring1, len1 - 1, ring2, len2 - 1);
                    else
                        BoxVerticalTileTail(tmp + col0, tmpStride, dst + col0, dstStride, ch, h, y0, y1, r0, r1, r2, inv, ring1, len1 - 1, ring2, len2 - 1);
                }
                return scratch;
            },
            scratch => ArrayPool<int>.Shared.Return(scratch));
    }

    /// <summary>
    /// Fused 3-stage vertical sliding-ring-buffer AVX2 blur over a 64-byte-wide (1 cache line) column strip.
    /// Processes two 32-byte halves sequentially so ALL 12 Vector256&lt;int&gt; accumulators (acc1/acc2/acc3 × 4)
    /// stay pinned in YMM registers across the entire row band with zero spills!
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxVerticalTile64Avx2(byte* tmp, int tmpStride, byte* dst, int dstStride,
        int h, int y0, int y1, int r0, int r1, int r2, float inv,
        int* ring1, int mask1, int* ring2, int mask2)
    {
        // Two 32-byte halves of the 64-byte cache line: zero false sharing across strips,
        // and each 32-byte half fits all 12 accumulators (acc1[0..3], acc2[0..3], acc3[0..3]) in YMM registers!
        BoxVerticalTile32Avx2(tmp, tmpStride, dst, dstStride, h, y0, y1, r0, r1, r2, inv, ring1, mask1, ring2, mask2);
        BoxVerticalTile32Avx2(tmp + 32, tmpStride, dst + 32, dstStride, h, y0, y1, r0, r1, r2, inv, ring1, mask1, ring2, mask2);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxVerticalTile32Avx2(byte* tmp, int tmpStride, byte* dst, int dstStride,
        int h, int y0, int y1, int r0, int r1, int r2, float inv,
        int* ring1, int mask1, int* ring2, int mask2)
    {
        int hMax = h - 1;
        int R = r0 + r1 + r2;

        // 1. Seed Stage 1 at t1 = y0 - r1 - r2.
        var a10 = Vector256<int>.Zero;
        var a11 = Vector256<int>.Zero;
        var a12 = Vector256<int>.Zero;
        var a13 = Vector256<int>.Zero;

        int t1 = y0 - r1 - r2;
        for (int k = -r0; k <= r0; k++)
        {
            byte* p = tmp + (long)Math.Clamp(t1 + k, 0, hMax) * tmpStride;
            a10 = Avx2.Add(a10, Avx2.ConvertToVector256Int32(p));
            a11 = Avx2.Add(a11, Avx2.ConvertToVector256Int32(p + 8));
            a12 = Avx2.Add(a12, Avx2.ConvertToVector256Int32(p + 16));
            a13 = Avx2.Add(a13, Avx2.ConvertToVector256Int32(p + 24));
        }
        int* r1p = ring1 + (t1 & mask1) * 32;
        Avx.Store(r1p, a10); Avx.Store(r1p + 8, a11); Avx.Store(r1p + 16, a12); Avx.Store(r1p + 24, a13);

        // Advance Stage 1 by 2*r1 steps so ring1 holds [y0 - r2 - r1 .. y0 - r2 + r1].
        int t1End = y0 - r2 + r1;
        for (t1++; t1 <= t1End; t1++)
        {
            byte* pa = tmp + (long)Math.Clamp(t1 + r0, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(t1 - r0 - 1, 0, hMax) * tmpStride;
            a10 = Avx2.Add(a10, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa), Avx2.ConvertToVector256Int32(ps)));
            a11 = Avx2.Add(a11, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 8), Avx2.ConvertToVector256Int32(ps + 8)));
            a12 = Avx2.Add(a12, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 16), Avx2.ConvertToVector256Int32(ps + 16)));
            a13 = Avx2.Add(a13, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 24), Avx2.ConvertToVector256Int32(ps + 24)));
            r1p = ring1 + (t1 & mask1) * 32;
            Avx.Store(r1p, a10); Avx.Store(r1p + 8, a11); Avx.Store(r1p + 16, a12); Avx.Store(r1p + 24, a13);
        }

        // 2. Seed Stage 2 at t2 = y0 - r2.
        var a20 = Vector256<int>.Zero;
        var a21 = Vector256<int>.Zero;
        var a22 = Vector256<int>.Zero;
        var a23 = Vector256<int>.Zero;

        int t2 = y0 - r2;
        for (int k = -r1; k <= r1; k++)
        {
            int* rp = ring1 + ((t2 + k) & mask1) * 32;
            a20 = Avx2.Add(a20, Avx.LoadVector256(rp));
            a21 = Avx2.Add(a21, Avx.LoadVector256(rp + 8));
            a22 = Avx2.Add(a22, Avx.LoadVector256(rp + 16));
            a23 = Avx2.Add(a23, Avx.LoadVector256(rp + 24));
        }
        int* r2p = ring2 + (t2 & mask2) * 32;
        Avx.Store(r2p, a20); Avx.Store(r2p + 8, a21); Avx.Store(r2p + 16, a22); Avx.Store(r2p + 24, a23);

        // Advance Stage 2 by 2*r2 steps so ring2 holds [y0 - r2 .. y0 + r2].
        int t2End = y0 + r2;
        for (t2++; t2 <= t2End; t2++)
        {
            int curT1 = t2 + r1;
            byte* pa = tmp + (long)Math.Clamp(curT1 + r0, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(curT1 - r0 - 1, 0, hMax) * tmpStride;
            a10 = Avx2.Add(a10, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa), Avx2.ConvertToVector256Int32(ps)));
            a11 = Avx2.Add(a11, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 8), Avx2.ConvertToVector256Int32(ps + 8)));
            a12 = Avx2.Add(a12, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 16), Avx2.ConvertToVector256Int32(ps + 16)));
            a13 = Avx2.Add(a13, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 24), Avx2.ConvertToVector256Int32(ps + 24)));

            int* r1Sub = ring1 + ((t2 - r1 - 1) & mask1) * 32;
            a20 = Avx2.Add(a20, Avx2.Subtract(a10, Avx.LoadVector256(r1Sub)));
            a21 = Avx2.Add(a21, Avx2.Subtract(a11, Avx.LoadVector256(r1Sub + 8)));
            a22 = Avx2.Add(a22, Avx2.Subtract(a12, Avx.LoadVector256(r1Sub + 16)));
            a23 = Avx2.Add(a23, Avx2.Subtract(a13, Avx.LoadVector256(r1Sub + 24)));

            r1p = ring1 + (curT1 & mask1) * 32;
            Avx.Store(r1p, a10); Avx.Store(r1p + 8, a11); Avx.Store(r1p + 16, a12); Avx.Store(r1p + 24, a13);

            r2p = ring2 + (t2 & mask2) * 32;
            Avx.Store(r2p, a20); Avx.Store(r2p + 8, a21); Avx.Store(r2p + 16, a22); Avx.Store(r2p + 24, a23);
        }

        // 3. Seed Stage 3 at y = y0 and emit first row.
        var a30 = Vector256<int>.Zero;
        var a31 = Vector256<int>.Zero;
        var a32 = Vector256<int>.Zero;
        var a33 = Vector256<int>.Zero;
        for (int k = -r2; k <= r2; k++)
        {
            int* rp = ring2 + ((y0 + k) & mask2) * 32;
            a30 = Avx2.Add(a30, Avx.LoadVector256(rp));
            a31 = Avx2.Add(a31, Avx.LoadVector256(rp + 8));
            a32 = Avx2.Add(a32, Avx.LoadVector256(rp + 16));
            a33 = Avx2.Add(a33, Avx.LoadVector256(rp + 24));
        }

        var vInv = Vector256.Create(inv);
        var vHalf = Vector256.Create(0.5f);
        var perm = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);
        bool fma = Fma.IsSupported;

        StoreNormalized32Avx2(dst + (long)y0 * dstStride, a30, a31, a32, a33, vInv, vHalf, perm, fma);

        // 4. Steady-state loop for y = y0 + 1 .. y1 - 1 split into clamped head, clamp-free interior, clamped tail.
        int subOff = r1 + r2 - r0 - 1;
        int safeY0 = Math.Max(y0 + 1, -subOff);
        int safeY1 = Math.Min(y1, h - R);
        if (safeY1 < safeY0) safeY1 = safeY0;

        int headEnd = Math.Min(safeY0, y1);
        for (int y = y0 + 1; y < headEnd; y++)
        {
            int curT2 = y + r2;
            int curT1 = curT2 + r1;
            byte* pa = tmp + (long)Math.Clamp(y + R, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(y + subOff, 0, hMax) * tmpStride;

            a10 = Avx2.Add(a10, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa), Avx2.ConvertToVector256Int32(ps)));
            a11 = Avx2.Add(a11, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 8), Avx2.ConvertToVector256Int32(ps + 8)));
            a12 = Avx2.Add(a12, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 16), Avx2.ConvertToVector256Int32(ps + 16)));
            a13 = Avx2.Add(a13, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 24), Avx2.ConvertToVector256Int32(ps + 24)));

            int* r1Sub = ring1 + ((curT2 - r1 - 1) & mask1) * 32;
            a20 = Avx2.Add(a20, Avx2.Subtract(a10, Avx.LoadVector256(r1Sub)));
            a21 = Avx2.Add(a21, Avx2.Subtract(a11, Avx.LoadVector256(r1Sub + 8)));
            a22 = Avx2.Add(a22, Avx2.Subtract(a12, Avx.LoadVector256(r1Sub + 16)));
            a23 = Avx2.Add(a23, Avx2.Subtract(a13, Avx.LoadVector256(r1Sub + 24)));

            r1p = ring1 + (curT1 & mask1) * 32;
            Avx.Store(r1p, a10); Avx.Store(r1p + 8, a11); Avx.Store(r1p + 16, a12); Avx.Store(r1p + 24, a13);

            int* r2Sub = ring2 + ((y - r2 - 1) & mask2) * 32;
            a30 = Avx2.Add(a30, Avx2.Subtract(a20, Avx.LoadVector256(r2Sub)));
            a31 = Avx2.Add(a31, Avx2.Subtract(a21, Avx.LoadVector256(r2Sub + 8)));
            a32 = Avx2.Add(a32, Avx2.Subtract(a22, Avx.LoadVector256(r2Sub + 16)));
            a33 = Avx2.Add(a33, Avx2.Subtract(a23, Avx.LoadVector256(r2Sub + 24)));

            r2p = ring2 + (curT2 & mask2) * 32;
            Avx.Store(r2p, a20); Avx.Store(r2p + 8, a21); Avx.Store(r2p + 16, a22); Avx.Store(r2p + 24, a23);

            StoreNormalized32Avx2(dst + (long)y * dstStride, a30, a31, a32, a33, vInv, vHalf, perm, fma);
        }

        // Clamp-free hot interior!
        if (safeY0 < safeY1)
        {
            byte* pa = tmp + (long)(safeY0 + R) * tmpStride;
            byte* ps = tmp + (long)(safeY0 + subOff) * tmpStride;
            byte* dp = dst + (long)safeY0 * dstStride;
            for (int y = safeY0; y < safeY1; y++, pa += tmpStride, ps += tmpStride, dp += dstStride)
            {
                int curT2 = y + r2;
                int curT1 = curT2 + r1;

                a10 = Avx2.Add(a10, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa), Avx2.ConvertToVector256Int32(ps)));
                a11 = Avx2.Add(a11, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 8), Avx2.ConvertToVector256Int32(ps + 8)));
                a12 = Avx2.Add(a12, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 16), Avx2.ConvertToVector256Int32(ps + 16)));
                a13 = Avx2.Add(a13, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 24), Avx2.ConvertToVector256Int32(ps + 24)));

                int* r1Sub = ring1 + ((curT2 - r1 - 1) & mask1) * 32;
                a20 = Avx2.Add(a20, Avx2.Subtract(a10, Avx.LoadVector256(r1Sub)));
                a21 = Avx2.Add(a21, Avx2.Subtract(a11, Avx.LoadVector256(r1Sub + 8)));
                a22 = Avx2.Add(a22, Avx2.Subtract(a12, Avx.LoadVector256(r1Sub + 16)));
                a23 = Avx2.Add(a23, Avx2.Subtract(a13, Avx.LoadVector256(r1Sub + 24)));

                r1p = ring1 + (curT1 & mask1) * 32;
                Avx.Store(r1p, a10); Avx.Store(r1p + 8, a11); Avx.Store(r1p + 16, a12); Avx.Store(r1p + 24, a13);

                int* r2Sub = ring2 + ((y - r2 - 1) & mask2) * 32;
                a30 = Avx2.Add(a30, Avx2.Subtract(a20, Avx.LoadVector256(r2Sub)));
                a31 = Avx2.Add(a31, Avx2.Subtract(a21, Avx.LoadVector256(r2Sub + 8)));
                a32 = Avx2.Add(a32, Avx2.Subtract(a22, Avx.LoadVector256(r2Sub + 16)));
                a33 = Avx2.Add(a33, Avx2.Subtract(a23, Avx.LoadVector256(r2Sub + 24)));

                r2p = ring2 + (curT2 & mask2) * 32;
                Avx.Store(r2p, a20); Avx.Store(r2p + 8, a21); Avx.Store(r2p + 16, a22); Avx.Store(r2p + 24, a23);

                StoreNormalized32Avx2(dp, a30, a31, a32, a33, vInv, vHalf, perm, fma);
            }
        }

        for (int y = Math.Max(safeY1, y0 + 1); y < y1; y++)
        {
            int curT2 = y + r2;
            int curT1 = curT2 + r1;
            byte* pa = tmp + (long)Math.Clamp(y + R, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(y + subOff, 0, hMax) * tmpStride;

            a10 = Avx2.Add(a10, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa), Avx2.ConvertToVector256Int32(ps)));
            a11 = Avx2.Add(a11, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 8), Avx2.ConvertToVector256Int32(ps + 8)));
            a12 = Avx2.Add(a12, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 16), Avx2.ConvertToVector256Int32(ps + 16)));
            a13 = Avx2.Add(a13, Avx2.Subtract(Avx2.ConvertToVector256Int32(pa + 24), Avx2.ConvertToVector256Int32(ps + 24)));

            int* r1Sub = ring1 + ((curT2 - r1 - 1) & mask1) * 32;
            a20 = Avx2.Add(a20, Avx2.Subtract(a10, Avx.LoadVector256(r1Sub)));
            a21 = Avx2.Add(a21, Avx2.Subtract(a11, Avx.LoadVector256(r1Sub + 8)));
            a22 = Avx2.Add(a22, Avx2.Subtract(a12, Avx.LoadVector256(r1Sub + 16)));
            a23 = Avx2.Add(a23, Avx2.Subtract(a13, Avx.LoadVector256(r1Sub + 24)));

            r1p = ring1 + (curT1 & mask1) * 32;
            Avx.Store(r1p, a10); Avx.Store(r1p + 8, a11); Avx.Store(r1p + 16, a12); Avx.Store(r1p + 24, a13);

            int* r2Sub = ring2 + ((y - r2 - 1) & mask2) * 32;
            a30 = Avx2.Add(a30, Avx2.Subtract(a20, Avx.LoadVector256(r2Sub)));
            a31 = Avx2.Add(a31, Avx2.Subtract(a21, Avx.LoadVector256(r2Sub + 8)));
            a32 = Avx2.Add(a32, Avx2.Subtract(a22, Avx.LoadVector256(r2Sub + 16)));
            a33 = Avx2.Add(a33, Avx2.Subtract(a23, Avx.LoadVector256(r2Sub + 24)));

            r2p = ring2 + (curT2 & mask2) * 32;
            Avx.Store(r2p, a20); Avx.Store(r2p + 8, a21); Avx.Store(r2p + 16, a22); Avx.Store(r2p + 24, a23);

            StoreNormalized32Avx2(dst + (long)y * dstStride, a30, a31, a32, a33, vInv, vHalf, perm, fma);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreNormalized32Avx2(byte* dp,
        Vector256<int> a0, Vector256<int> a1, Vector256<int> a2, Vector256<int> a3,
        Vector256<float> vInv, Vector256<float> vHalf, Vector256<int> perm, bool fma)
    {
        Vector256<float> f0 = Avx.ConvertToVector256Single(a0);
        Vector256<float> f1 = Avx.ConvertToVector256Single(a1);
        Vector256<float> f2 = Avx.ConvertToVector256Single(a2);
        Vector256<float> f3 = Avx.ConvertToVector256Single(a3);
        if (fma)
        {
            f0 = Fma.MultiplyAdd(f0, vInv, vHalf);
            f1 = Fma.MultiplyAdd(f1, vInv, vHalf);
            f2 = Fma.MultiplyAdd(f2, vInv, vHalf);
            f3 = Fma.MultiplyAdd(f3, vInv, vHalf);
        }
        else
        {
            f0 = Avx.Add(Avx.Multiply(f0, vInv), vHalf);
            f1 = Avx.Add(Avx.Multiply(f1, vInv), vHalf);
            f2 = Avx.Add(Avx.Multiply(f2, vInv), vHalf);
            f3 = Avx.Add(Avx.Multiply(f3, vInv), vHalf);
        }
        var i0 = Avx.ConvertToVector256Int32WithTruncation(f0);
        var i1 = Avx.ConvertToVector256Int32WithTruncation(f1);
        var i2 = Avx.ConvertToVector256Int32WithTruncation(f2);
        var i3 = Avx.ConvertToVector256Int32WithTruncation(f3);
        var s01 = Avx2.PackSignedSaturate(i0, i1);
        var s23 = Avx2.PackSignedSaturate(i2, i3);
        var b = Avx2.PackUnsignedSaturate(s01, s23);
        Avx.Store(dp, Avx2.PermuteVar8x32(b.AsInt32(), perm).AsByte());
    }

    /// <summary>Tail vertical strip (&lt; 64 bytes, or non-AVX2 fallback) with identical fused 3-stage ring.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxVerticalTileTail(byte* tmp, int tmpStride, byte* dst, int dstStride,
        int ch, int h, int y0, int y1, int r0, int r1, int r2, float inv,
        int* ring1, int mask1, int* ring2, int mask2)
    {
        int hMax = h - 1;
        int R = r0 + r1 + r2;
        int* a1 = stackalloc int[64];
        int* a2 = stackalloc int[64];
        int* a3 = stackalloc int[64];
        for (int c = 0; c < ch; c++) { a1[c] = 0; a2[c] = 0; a3[c] = 0; }

        int t1 = y0 - r1 - r2;
        for (int k = -r0; k <= r0; k++)
        {
            byte* p = tmp + (long)Math.Clamp(t1 + k, 0, hMax) * tmpStride;
            for (int c = 0; c < ch; c++) a1[c] += p[c];
        }
        int* r1p = ring1 + (t1 & mask1) * 64;
        for (int c = 0; c < ch; c++) r1p[c] = a1[c];

        int t1End = y0 - r2 + r1;
        for (t1++; t1 <= t1End; t1++)
        {
            byte* pa = tmp + (long)Math.Clamp(t1 + r0, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(t1 - r0 - 1, 0, hMax) * tmpStride;
            r1p = ring1 + (t1 & mask1) * 64;
            for (int c = 0; c < ch; c++)
            {
                int v = a1[c] + (pa[c] - ps[c]);
                a1[c] = v;
                r1p[c] = v;
            }
        }

        int t2 = y0 - r2;
        for (int k = -r1; k <= r1; k++)
        {
            int* rp = ring1 + ((t2 + k) & mask1) * 64;
            for (int c = 0; c < ch; c++) a2[c] += rp[c];
        }
        int* r2p = ring2 + (t2 & mask2) * 64;
        for (int c = 0; c < ch; c++) r2p[c] = a2[c];

        int t2End = y0 + r2;
        for (t2++; t2 <= t2End; t2++)
        {
            int curT1 = t2 + r1;
            byte* pa = tmp + (long)Math.Clamp(curT1 + r0, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(curT1 - r0 - 1, 0, hMax) * tmpStride;
            int* r1Sub = ring1 + ((t2 - r1 - 1) & mask1) * 64;
            r1p = ring1 + (curT1 & mask1) * 64;
            r2p = ring2 + (t2 & mask2) * 64;
            for (int c = 0; c < ch; c++)
            {
                int v1 = a1[c] + (pa[c] - ps[c]);
                int v2 = a2[c] + (v1 - r1Sub[c]);
                a1[c] = v1; r1p[c] = v1;
                a2[c] = v2; r2p[c] = v2;
            }
        }

        for (int k = -r2; k <= r2; k++)
        {
            int* rp = ring2 + ((y0 + k) & mask2) * 64;
            for (int c = 0; c < ch; c++) a3[c] += rp[c];
        }
        byte* d0 = dst + (long)y0 * dstStride;
        for (int c = 0; c < ch; c++) d0[c] = (byte)(a3[c] * inv + 0.5f);

        int subOff = r1 + r2 - r0 - 1;
        for (int y = y0 + 1; y < y1; y++)
        {
            int curT2 = y + r2;
            int curT1 = curT2 + r1;
            byte* pa = tmp + (long)Math.Clamp(y + R, 0, hMax) * tmpStride;
            byte* ps = tmp + (long)Math.Clamp(y + subOff, 0, hMax) * tmpStride;
            int* r1Sub = ring1 + ((curT2 - r1 - 1) & mask1) * 64;
            int* r2Sub = ring2 + ((y - r2 - 1) & mask2) * 64;
            r1p = ring1 + (curT1 & mask1) * 64;
            r2p = ring2 + (curT2 & mask2) * 64;
            byte* dp = dst + (long)y * dstStride;
            for (int c = 0; c < ch; c++)
            {
                int v1 = a1[c] + (pa[c] - ps[c]);
                int v2 = a2[c] + (v1 - r1Sub[c]);
                int v3 = a3[c] + (v2 - r2Sub[c]);
                a1[c] = v1; r1p[c] = v1;
                a2[c] = v2; r2p[c] = v2;
                a3[c] = v3;
                dp[c] = (byte)(v3 * inv + 0.5f);
            }
        }
    }

    /* ========================================================================
     *  Huge-sigma fallback (sigma > 101 or < 3 radii): unsigned exact / per-pass float recip
     * ======================================================================== */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RunBoxLargeFallback(byte* src, int srcStride, byte* tmp, byte* dst, int dstStride,
        int w, int h, int bpp, int* radiiPtr, int nRadii, int R, double product, CancellationToken ct)
    {
        var radii = new int[nRadii];
        for (int i = 0; i < nRadii; i++) radii[i] = radiiPtr[i];
        bool exact = product <= uint.MaxValue;
        float inv = 1f;
        if (exact) foreach (int r in radii) inv /= 2 * r + 1;

        int rowLen = w * bpp, extLen = (w + 2 * R) * bpp;
        int tmpStride = rowLen;
        var po = new ParallelOptions { CancellationToken = ct };

        Parallel.ForEach(Partitioner.Create(0, h), po,
            () => (a: ArrayPool<uint>.Shared.Rent(extLen), b: ArrayPool<uint>.Shared.Rent(extLen)),
            (range, _, bufs) =>
            {
                fixed (uint* a = bufs.a, b = bufs.b)
                {
                    for (int y = range.Item1; y < range.Item2; y++)
                    {
                        byte* sp = src + (long)y * srcStride;
                        uint* mid = a + R * bpp;
                        WidenUInt(sp, mid, rowLen);
                        for (int c = 0; c < bpp; c++)
                        {
                            uint first = mid[c], last = mid[rowLen - bpp + c];
                            for (int k = 1; k <= R; k++)
                            {
                                mid[c - k * bpp] = first;
                                mid[rowLen - bpp + c + k * bpp] = last;
                            }
                        }
                        uint* res = BoxChainUInt(a, b, w + 2 * R, bpp, radii, exact);
                        NormalizeUInt(res + R * bpp, tmp + (long)y * tmpStride, rowLen, inv);
                    }
                }
                return bufs;
            },
            bufs => { ArrayPool<uint>.Shared.Return(bufs.a); ArrayPool<uint>.Shared.Return(bufs.b); });

        int eh = h + 2 * R;
        int stripPx = bpp == 1 ? 64 : 16; // 64-byte cache-line aligned
        int strips = (w + stripPx - 1) / stripPx;
        int bufLen = eh * stripPx * bpp;

        Parallel.For(0, strips, po,
            () => (a: ArrayPool<uint>.Shared.Rent(bufLen), b: ArrayPool<uint>.Shared.Rent(bufLen), acc: ArrayPool<uint>.Shared.Rent(stripPx * bpp)),
            (si, _, bufs) =>
            {
                int x0 = si * stripPx, sw = Math.Min(stripPx, w - x0), ch = sw * bpp;
                fixed (uint* a = bufs.a, b = bufs.b, acc = bufs.acc)
                {
                    for (int y = 0; y < h; y++)
                        WidenUInt(tmp + (long)y * tmpStride + (long)x0 * bpp, a + (long)(y + R) * ch, ch);
                    long rowBytes = (long)ch * sizeof(uint);
                    for (int k = 0; k < R; k++)
                    {
                        Buffer.MemoryCopy(a + (long)R * ch, a + (long)k * ch, rowBytes, rowBytes);
                        Buffer.MemoryCopy(a + (long)(R + h - 1) * ch, a + (long)(R + h + k) * ch, rowBytes, rowBytes);
                    }
                    uint* res = BoxChainUInt(a, b, eh, ch, radii, exact, acc);
                    for (int y = 0; y < h; y++)
                        NormalizeUInt(res + (long)(y + R) * ch, dst + (long)y * dstStride + (long)x0 * bpp, ch, inv);
                }
                return bufs;
            },
            bufs =>
            {
                ArrayPool<uint>.Shared.Return(bufs.a);
                ArrayPool<uint>.Shared.Return(bufs.b);
                ArrayPool<uint>.Shared.Return(bufs.acc);
            });
    }

    private static uint* BoxChainUInt(uint* a, uint* b, int n, int ch, int[] radii, bool exact, uint* scratchAcc = null)
    {
        foreach (int r in radii)
        {
            BoxSumUInt(a, b, n, ch, r, scratchAcc);
            if (!exact)
            {
                double invPass = 1.0 / (2 * r + 1);
                long total = (long)n * ch;
                for (long i = 0; i < total; i++) b[i] = (uint)(b[i] * invPass + 0.5);
            }
            uint* swap = a; a = b; b = swap;
        }
        return a;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxSumUInt(uint* src, uint* dst, int n, int ch, int r, uint* scratchAcc)
    {
        int last = n - 1;
        if (ch == 4 && Vector128.IsHardwareAccelerated)
        {
            var v = Vector128.Load(src) * (uint)(r + 1);
            for (int k = 1; k <= r; k++) v += Vector128.Load(src + (long)Math.Min(k, last) * 4);
            int safeEnd = Math.Max(r, n - r - 1);
            int i = 0;
            for (; i < Math.Min(r, n); i++)
            {
                Vector128.Store(v, dst + (long)i * 4);
                v += Vector128.Load(src + (long)Math.Min(i + r + 1, last) * 4) - Vector128.Load(src);
            }
            uint* add = src + (long)(i + r + 1) * 4, sub = src + (long)(i - r) * 4, o = dst + (long)i * 4;
            for (; i < safeEnd; i++, add += 4, sub += 4, o += 4)
            {
                Vector128.Store(v, o);
                v += Vector128.Load(add) - Vector128.Load(sub);
            }
            for (; i < n; i++)
            {
                Vector128.Store(v, dst + (long)i * 4);
                v += Vector128.Load(src + (long)Math.Min(i + r + 1, last) * 4) - Vector128.Load(src + (long)Math.Max(i - r, 0) * 4);
            }
            return;
        }
        if (ch == 1)
        {
            uint v = src[0] * (uint)(r + 1);
            for (int k = 1; k <= r; k++) v += src[Math.Min(k, last)];
            int safeEnd = Math.Max(r, n - r - 1);
            int i = 0;
            for (; i < Math.Min(r, n); i++) { dst[i] = v; v += src[Math.Min(i + r + 1, last)] - src[0]; }
            for (; i < safeEnd; i++) { dst[i] = v; v += src[i + r + 1] - src[i - r]; }
            for (; i < n; i++) { dst[i] = v; v += src[Math.Min(i + r + 1, last)] - src[Math.Max(i - r, 0)]; }
            return;
        }

        uint* acc = scratchAcc;
        for (int c = 0; c < ch; c++) acc[c] = src[c] * (uint)(r + 1);
        for (int k = 1; k <= r; k++)
        {
            uint* p = src + (long)Math.Min(k, last) * ch;
            for (int c = 0; c < ch; c++) acc[c] += p[c];
        }
        int vc = Vector<uint>.Count;
        bool simd = Vector.IsHardwareAccelerated;
        for (int i = 0; i < n; i++)
        {
            uint* o = dst + (long)i * ch;
            uint* add = src + (long)Math.Min(i + r + 1, last) * ch;
            uint* sub = src + (long)Math.Max(i - r, 0) * ch;
            int c = 0;
            if (simd)
            {
                for (; c <= ch - vc; c += vc)
                {
                    var v = Unsafe.ReadUnaligned<Vector<uint>>(acc + c);
                    Unsafe.WriteUnaligned(o + c, v);
                    v += Unsafe.ReadUnaligned<Vector<uint>>(add + c) - Unsafe.ReadUnaligned<Vector<uint>>(sub + c);
                    Unsafe.WriteUnaligned(acc + c, v);
                }
            }
            for (; c < ch; c++)
            {
                uint v = acc[c];
                o[c] = v;
                acc[c] = v + (add[c] - sub[c]);
            }
        }
    }

    /* ========================================================================
     *  Vector conversion helpers (AVX2 / AVX-512)
     * ======================================================================== */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BytesToFloat(byte* s, float* d, int n)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i <= n - 32; i += 32)
            {
                Avx.Store(d + i, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(s + i)));
                Avx.Store(d + i + 8, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(s + i + 8)));
                Avx.Store(d + i + 16, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(s + i + 16)));
                Avx.Store(d + i + 24, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(s + i + 24)));
            }
            for (; i <= n - 8; i += 8)
                Avx.Store(d + i, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(s + i)));
        }
        for (; i < n; i++) d[i] = s[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WidenUInt(byte* s, uint* d, int n)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            for (; i <= n - 16; i += 16)
            {
                Avx.Store(d + i, Avx2.ConvertToVector256Int32(s + i).AsUInt32());
                Avx.Store(d + i + 8, Avx2.ConvertToVector256Int32(s + i + 8).AsUInt32());
            }
            for (; i <= n - 8; i += 8)
                Avx.Store(d + i, Avx2.ConvertToVector256Int32(s + i).AsUInt32());
        }
        for (; i < n; i++) d[i] = s[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void NormalizeUInt(uint* s, byte* d, int n, float inv)
    {
        int i = 0;
        if (Avx512F.IsSupported)
        {
            var k = Vector512.Create(inv);
            var half = Vector512.Create(0.5f);
            for (; i <= n - 16; i += 16)
            {
                var f = Avx512F.FusedMultiplyAdd(Avx512F.ConvertToVector512Single(Vector512.Load(s + i)), k, half);
                var iv = Avx512F.ConvertToVector512Int32WithTruncation(f);
                var lo = iv.GetLower();
                var hi = iv.GetUpper();
                var p16Lo = Sse2.PackSignedSaturate(lo.GetLower(), lo.GetUpper());
                var p16Hi = Sse2.PackSignedSaturate(hi.GetLower(), hi.GetUpper());
                Sse2.Store(d + i, Sse2.PackUnsignedSaturate(p16Lo, p16Hi));
            }
        }
        if (Vector128.IsHardwareAccelerated)
        {
            var k = Vector128.Create(inv);
            var half = Vector128.Create(0.5f);
            for (; i <= n - 16; i += 16)
            {
                var a = Vector128.ConvertToInt32(Vector128.ConvertToSingle(Vector128.Load(s + i)) * k + half).AsUInt32();
                var b = Vector128.ConvertToInt32(Vector128.ConvertToSingle(Vector128.Load(s + i + 4)) * k + half).AsUInt32();
                var c = Vector128.ConvertToInt32(Vector128.ConvertToSingle(Vector128.Load(s + i + 8)) * k + half).AsUInt32();
                var e = Vector128.ConvertToInt32(Vector128.ConvertToSingle(Vector128.Load(s + i + 12)) * k + half).AsUInt32();
                Vector128.Store(Vector128.Narrow(Vector128.Narrow(a, b), Vector128.Narrow(c, e)), d + i);
            }
        }
        for (; i < n; i++) d[i] = (byte)(s[i] * inv + 0.5f);
    }
}
