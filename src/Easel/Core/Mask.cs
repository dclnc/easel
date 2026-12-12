using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Easel.Core;

public enum SelMode { Replace, Add, Subtract, Intersect }

public enum FlipKind { Cw, Ccw, R180, FlipH, FlipV }

/// <summary>Outline (for marching ants) and bounds of a selection.</summary>
public sealed class SelInfo
{
    /// <summary>Bounding box of pixels at least 50% selected (matches the marching-ants outline).</summary>
    public RectI Bounds;
    /// <summary>Bounding box of all pixels with any non-zero selection coverage (includes feathered halos).</summary>
    public RectI CoverBounds;
    /// <summary>Axis-aligned edge segments as (x0, y0, x1, y1) quadruples in document space.</summary>
    public int[] Segs = [];
}

/// <summary>
/// A selection: one coverage byte per document pixel (255 = fully selected). Like surfaces,
/// masks are immutable once stored on a document; every operation returns a new mask.
/// </summary>
public sealed unsafe class Mask
{
    public readonly int Width;
    public readonly int Height;
    public readonly byte[] Data;

    public Mask(int width, int height, bool clear = true)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        long n = (long)Width * Height;
        Data = clear ? new byte[n] : GC.AllocateUninitializedArray<byte>((int)n);
    }

    internal Mask(int w, int h, byte[] data)
    {
        Width = Math.Max(1, w);
        Height = Math.Max(1, h);
        Data = data;
    }

    public long ByteSize => (long)Width * Height;

    /// <summary>Analytical O(1) outline and bounds for an axis-aligned rectangular selection.</summary>
    public static SelInfo SelInfoFromRect(RectI r)
    {
        if (r.IsEmpty) return new SelInfo { Bounds = RectI.Empty, CoverBounds = RectI.Empty, Segs = [] };
        int x0 = r.X, y0 = r.Y, x1 = r.Right, y1 = r.Bottom;
        return new SelInfo
        {
            Bounds = r,
            CoverBounds = r,
            Segs = [x0, y0, x1, y0, x0, y1, x1, y1, x0, y0, x0, y1, x1, y0, x1, y1],
        };
    }

    private static void ParallelFillBytes(byte[] data, int offset, int length, byte value)
    {
        if (length < 1 << 20)
        {
            data.AsSpan(offset, length).Fill(value);
            return;
        }
        int bands = Math.Clamp(length >> 20, 1, Math.Min(8, Environment.ProcessorCount));
        Parallel.For(0, bands, i =>
        {
            int s = (int)((long)length * i / bands) & ~63;
            int e = i == bands - 1 ? length : (int)((long)length * (i + 1) / bands) & ~63;
            if (e > s) data.AsSpan(offset + s, e - s).Fill(value);
        });
    }

    public static Mask All(int w, int h)
    {
        var m = new Mask(w, h, clear: false);
        ParallelFillBytes(m.Data, 0, m.Data.Length, 255);
        return m;
    }

    public static Mask FromRect(int w, int h, RectI r)
    {
        int mw = Math.Max(1, w), mh = Math.Max(1, h);
        r = r.Intersect(new RectI(0, 0, mw, mh));
        if (r.IsEmpty) return new Mask(mw, mh, clear: true);
        if (r.X == 0 && r.Y == 0 && r.W == mw && r.H == mh) return All(mw, mh);

        var m = new Mask(mw, mh, clear: false);
        var dst = m.Data;
        if (r.Y > 0) ParallelFillBytes(dst, 0, r.Y * mw, 0);
        if (r.Bottom < mh) ParallelFillBytes(dst, r.Bottom * mw, (mh - r.Bottom) * mw, 0);

        void FillRows(int y0, int y1)
        {
            for (int y = y0; y < y1; y++)
            {
                int o = y * mw;
                if (r.X > 0) dst.AsSpan(o, r.X).Clear();
                dst.AsSpan(o + r.X, r.W).Fill(255);
                if (r.Right < mw) dst.AsSpan(o + r.Right, mw - r.Right).Clear();
            }
        }

        if ((long)r.H * mw < 1 << 20) FillRows(r.Y, r.Bottom);
        else
        {
            int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
            Parallel.For(0, bands, bi => FillRows(
                r.Y + (int)((long)r.H * bi / bands),
                r.Y + (int)((long)r.H * (bi + 1) / bands)));
        }
        return m;
    }

    /// <summary>Alpha channel of a surface placed at (sx, sy) in a w×h document.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Mask FromAlpha(Surface s, int sx, int sy, int w, int h)
    {
        int mw = Math.Max(1, w), mh = Math.Max(1, h);
        var r = new RectI(sx, sy, s.Width, s.Height).Intersect(new RectI(0, 0, mw, mh));
        if (r.IsEmpty) return new Mask(mw, mh, clear: true);
        if (s.IsOpaque(false)) return FromRect(mw, mh, r);

        bool full = r.X == 0 && r.Y == 0 && r.W == mw && r.H == mh;
        var m = new Mask(mw, mh, clear: false);
        if (!full)
        {
            if (r.Y > 0) ParallelFillBytes(m.Data, 0, r.Y * mw, 0);
            if (r.Bottom < mh) ParallelFillBytes(m.Data, r.Bottom * mw, (mh - r.Bottom) * mw, 0);
        }

        fixed (byte* dbase = m.Data)
        {
            byte* db = dbase;
            void ProcessBand(int y0, int y1)
            {
                var perm = Vector256.Create(0u, 4u, 1u, 5u, 2u, 6u, 3u, 7u);
                for (int y = y0; y < y1; y++)
                {
                    byte* row = db + (long)y * mw;
                    if (r.X > 0) new Span<byte>(row, r.X).Clear();
                    if (r.Right < mw) new Span<byte>(row + r.Right, mw - r.Right).Clear();

                    uint* p = s.Row(y - sy) + (r.X - sx);
                    byte* d = row + r.X;
                    int i = 0, len = r.W;
                    if (Avx2.IsSupported)
                    {
                        for (; i <= len - 32; i += 32)
                        {
                            var a0 = Avx2.ShiftRightLogical(Vector256.Load(p + i), 24).AsInt32();
                            var a1 = Avx2.ShiftRightLogical(Vector256.Load(p + i + 8), 24).AsInt32();
                            var a2 = Avx2.ShiftRightLogical(Vector256.Load(p + i + 16), 24).AsInt32();
                            var a3 = Avx2.ShiftRightLogical(Vector256.Load(p + i + 24), 24).AsInt32();
                            var p01 = Avx2.PackSignedSaturate(a0, a1);
                            var p23 = Avx2.PackSignedSaturate(a2, a3);
                            var bytes = Avx2.PackUnsignedSaturate(p01, p23);
                            Vector256.Store(Avx2.PermuteVar8x32(bytes.AsUInt32(), perm).AsByte(), d + i);
                        }
                    }
                    for (; i < len; i++) d[i] = (byte)(p[i] >> 24);
                }
            }

            if (r.Area < 1 << 17) ProcessBand(r.Y, r.Bottom);
            else
            {
                int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    r.Y + (int)((long)r.H * bi / bands),
                    r.Y + (int)((long)r.H * (bi + 1) / bands)));
            }
        }
        return m;
    }

    /// <summary>Turn a 0/1 map (as produced by flood fill) into a new 0/255 mask.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Mask FromBinary(byte[] bin, int w, int h)
    {
        var m = new Mask(w, h, clear: false);
        BinarizeTo255(bin, m.Data, m.Data.Length);
        return m;
    }

    /// <summary>Turn a 0/1 map into a 0/255 mask in place (zero allocation).</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Mask FromBinaryInPlace(byte[] bin, int w, int h)
    {
        BinarizeTo255(bin, bin, Math.Max(1, w) * Math.Max(1, h));
        return new Mask(w, h, bin);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BinarizeTo255(byte[] src, byte[] dst, int total)
    {
        fixed (byte* sBase = src, dBase = dst)
        {
            byte* sb = sBase, db = dBase;
            void ProcessChunk(int start, int end)
            {
                int i = start;
                if (Avx2.IsSupported)
                {
                    var zero = Vector256<byte>.Zero;
                    var allFF = Vector256.Create((byte)255);
                    for (; i <= end - 32; i += 32)
                    {
                        var eq0 = Avx2.CompareEqual(Vector256.Load(sb + i), zero);
                        Vector256.Store(Avx2.Xor(eq0, allFF), db + i);
                    }
                }
                for (; i < end; i++) db[i] = (byte)(sb[i] != 0 ? 255 : 0);
            }

            if (total < 1 << 18) ProcessChunk(0, total);
            else
            {
                int chunks = Math.Clamp(total >> 18, 1, Environment.ProcessorCount * 2);
                Parallel.For(0, chunks, ci =>
                {
                    int s = (int)((long)total * ci / chunks) & ~63;
                    int e = ci == chunks - 1 ? total : (int)((long)total * (ci + 1) / chunks) & ~63;
                    if (e > s) ProcessChunk(s, e);
                });
            }
        }
    }

    /// <summary>Combine an existing selection with a new shape. Returns null when nothing is left by definition.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Mask? Combine(Mask? old, Mask shape, SelMode mode)
    {
        if (mode == SelMode.Replace) return shape;
        // Subtracting from / intersecting with nothing leaves nothing.
        if (old == null) return mode == SelMode.Add ? shape : null;
        var m = new Mask(old.Width, old.Height, clear: false);
        int total = m.Data.Length;

        fixed (byte* aBase = old.Data, bBase = shape.Data, dBase = m.Data)
        {
            byte* ab = aBase, bb = bBase, db = dBase;
            switch (mode)
            {
                case SelMode.Add:
                {
                    void Run(int start, int end)
                    {
                        int i = start;
                        if (Avx2.IsSupported)
                        {
                            var zero = Vector256<byte>.Zero;
                            var v255 = Vector256.Create((ushort)255);
                            for (; i <= end - 32; i += 32)
                            {
                                var va = Vector256.Load(ab + i);
                                var vb = Vector256.Load(bb + i);
                                var tLo = Avx2.UnpackLow(va, zero).AsUInt16();
                                var tHi = Avx2.UnpackHigh(va, zero).AsUInt16();
                                var sLo = Avx2.UnpackLow(vb, zero).AsUInt16();
                                var sHi = Avx2.UnpackHigh(vb, zero).AsUInt16();
                                var rLo = Avx2.Add(sLo, Px.Mul255(tLo, Avx2.Subtract(v255, sLo)));
                                var rHi = Avx2.Add(sHi, Px.Mul255(tHi, Avx2.Subtract(v255, sHi)));
                                Vector256.Store(Avx2.PackUnsignedSaturate(rLo.AsInt16(), rHi.AsInt16()), db + i);
                            }
                        }
                        for (; i < end; i++) { uint s = bb[i], t = ab[i]; db[i] = (byte)(s + Px.Mul255(t, 255 - s)); }
                    }
                    DispatchFlat(total, Run);
                    break;
                }
                case SelMode.Subtract:
                {
                    void Run(int start, int end)
                    {
                        int i = start;
                        if (Avx2.IsSupported)
                        {
                            var zero = Vector256<byte>.Zero;
                            var v255 = Vector256.Create((ushort)255);
                            for (; i <= end - 32; i += 32)
                            {
                                var va = Vector256.Load(ab + i);
                                var vb = Vector256.Load(bb + i);
                                var tLo = Avx2.UnpackLow(va, zero).AsUInt16();
                                var tHi = Avx2.UnpackHigh(va, zero).AsUInt16();
                                var sLo = Avx2.UnpackLow(vb, zero).AsUInt16();
                                var sHi = Avx2.UnpackHigh(vb, zero).AsUInt16();
                                var rLo = Px.Mul255(tLo, Avx2.Subtract(v255, sLo));
                                var rHi = Px.Mul255(tHi, Avx2.Subtract(v255, sHi));
                                Vector256.Store(Avx2.PackUnsignedSaturate(rLo.AsInt16(), rHi.AsInt16()), db + i);
                            }
                        }
                        for (; i < end; i++) db[i] = (byte)Px.Mul255(ab[i], 255u - bb[i]);
                    }
                    DispatchFlat(total, Run);
                    break;
                }
                default:
                {
                    void Run(int start, int end)
                    {
                        int i = start;
                        if (Avx2.IsSupported)
                        {
                            var zero = Vector256<byte>.Zero;
                            for (; i <= end - 32; i += 32)
                            {
                                var va = Vector256.Load(ab + i);
                                var vb = Vector256.Load(bb + i);
                                var rLo = Px.Mul255(Avx2.UnpackLow(va, zero).AsUInt16(), Avx2.UnpackLow(vb, zero).AsUInt16());
                                var rHi = Px.Mul255(Avx2.UnpackHigh(va, zero).AsUInt16(), Avx2.UnpackHigh(vb, zero).AsUInt16());
                                Vector256.Store(Avx2.PackUnsignedSaturate(rLo.AsInt16(), rHi.AsInt16()), db + i);
                            }
                        }
                        for (; i < end; i++) db[i] = (byte)Px.Mul255(ab[i], bb[i]);
                    }
                    DispatchFlat(total, Run);
                    break;
                }
            }
        }
        return m;
    }

    private static void DispatchFlat(int total, Action<int, int> run)
    {
        if (total < 1 << 18) { run(0, total); return; }
        int chunks = Math.Clamp(total >> 18, 1, Environment.ProcessorCount * 2);
        Parallel.For(0, chunks, ci =>
        {
            int s = (int)((long)total * ci / chunks) & ~63;
            int e = ci == chunks - 1 ? total : (int)((long)total * (ci + 1) / chunks) & ~63;
            if (e > s) run(s, e);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Mask Invert(Mask? sel, int w, int h)
    {
        if (sel == null) return All(w, h);
        var m = new Mask(w, h, clear: false);
        int total = m.Data.Length;
        fixed (byte* aBase = sel.Data, dBase = m.Data)
        {
            byte* ab = aBase, db = dBase;
            DispatchFlat(total, (start, end) =>
            {
                int i = start;
                if (Avx2.IsSupported)
                {
                    var allFF = Vector256.Create((byte)255);
                    for (; i <= end - 32; i += 32)
                        Vector256.Store(Avx2.Xor(Vector256.Load(ab + i), allFF), db + i);
                }
                for (; i < end; i++) db[i] = (byte)(255 - ab[i]);
            });
        }
        return m;
    }

    /// <summary>This mask shifted by (dx, dy) inside a (possibly different-sized) w×h document.</summary>
    public Mask Translate(int dx, int dy, int w, int h)
    {
        int mw = Math.Max(1, w), mh = Math.Max(1, h);
        var r = new RectI(dx, dy, Width, Height).Intersect(new RectI(0, 0, mw, mh));
        if (r.IsEmpty) return new Mask(mw, mh, clear: true);
        bool full = r.X == 0 && r.Y == 0 && r.W == mw && r.H == mh;
        var m = new Mask(mw, mh, clear: false);
        if (!full)
        {
            if (r.Y > 0) ParallelFillBytes(m.Data, 0, r.Y * mw, 0);
            if (r.Bottom < mh) ParallelFillBytes(m.Data, r.Bottom * mw, (mh - r.Bottom) * mw, 0);
        }

        int sw = Width;
        if (dx == 0 && sw == mw && r.W == mw)
        {
            int len = r.H * mw;
            int srcOff = (r.Y - dy) * sw;
            int dstOff = r.Y * mw;
            if (len < 1 << 20) Data.AsSpan(srcOff, len).CopyTo(m.Data.AsSpan(dstOff, len));
            else
            {
                int bands = Math.Clamp(len >> 20, 1, Math.Min(8, Environment.ProcessorCount));
                Parallel.For(0, bands, i =>
                {
                    int s = (int)((long)len * i / bands) & ~63;
                    int e = i == bands - 1 ? len : (int)((long)len * (i + 1) / bands) & ~63;
                    if (e > s) Data.AsSpan(srcOff + s, e - s).CopyTo(m.Data.AsSpan(dstOff + s, e - s));
                });
            }
            return m;
        }

        void CopyBand(int y0, int y1)
        {
            for (int y = y0; y < y1; y++)
            {
                int o = y * mw;
                if (r.X > 0) m.Data.AsSpan(o, r.X).Clear();
                Data.AsSpan((y - dy) * sw + (r.X - dx), r.W).CopyTo(m.Data.AsSpan(o + r.X, r.W));
                if (r.Right < mw) m.Data.AsSpan(o + r.Right, mw - r.Right).Clear();
            }
        }

        if ((long)r.H * mw < 1 << 20) CopyBand(r.Y, r.Bottom);
        else
        {
            int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
            Parallel.For(0, bands, bi => CopyBand(
                r.Y + (int)((long)r.H * bi / bands),
                r.Y + (int)((long)r.H * (bi + 1) / bands)));
        }
        return m;
    }

    /// <summary>A w×h piece of this mask starting at (x, y).</summary>
    public Mask Crop(int x, int y, int w, int h) => Translate(-x, -y, w, h);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Mask Transform(FlipKind kind)
    {
        int w = Width, h = Height;
        bool swap = kind is FlipKind.Cw or FlipKind.Ccw;
        var m = new Mask(swap ? h : w, swap ? w : h, clear: false);
        int ow = m.Width, oh = m.Height;
        bool parallel = (long)w * h >= 1 << 17;

        fixed (byte* sBase = Data, dBase = m.Data)
        {
            byte* sb = sBase, db = dBase;
            switch (kind)
            {
                case FlipKind.Cw:
                {
                    const int Tile = 64;
                    int tileRows = (oh + Tile - 1) / Tile;
                    void DoTileRow(int tr)
                    {
                        int dy0 = tr * Tile, dyEnd = Math.Min(oh, dy0 + Tile);
                        for (int dx0 = 0; dx0 < ow; dx0 += Tile)
                        {
                            int dxEnd = Math.Min(ow, dx0 + Tile);
                            int dy = dy0;
                            if (Sse2.IsSupported)
                            {
                                for (; dy <= dyEnd - 8; dy += 8)
                                {
                                    int dx = dx0;
                                    for (; dx <= dxEnd - 8; dx += 8)
                                    {
                                        var r0 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 1 - dx) * w + dy)).AsByte();
                                        var r1 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 2 - dx) * w + dy)).AsByte();
                                        var r2 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 3 - dx) * w + dy)).AsByte();
                                        var r3 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 4 - dx) * w + dy)).AsByte();
                                        var r4 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 5 - dx) * w + dy)).AsByte();
                                        var r5 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 6 - dx) * w + dy)).AsByte();
                                        var r6 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 7 - dx) * w + dy)).AsByte();
                                        var r7 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(h - 8 - dx) * w + dy)).AsByte();
                                        Transpose8x8Bytes(r0, r1, r2, r3, r4, r5, r6, r7, out var c0, out var c1, out var c2, out var c3);
                                        *(ulong*)(db + (long)dy * ow + dx) = c0.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 1) * ow + dx) = c0.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 2) * ow + dx) = c1.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 3) * ow + dx) = c1.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 4) * ow + dx) = c2.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 5) * ow + dx) = c2.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 6) * ow + dx) = c3.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 7) * ow + dx) = c3.GetElement(1);
                                    }
                                    for (; dx < dxEnd; dx++)
                                    {
                                        byte* sr = sb + (long)(h - 1 - dx) * w + dy;
                                        for (int k = 0; k < 8; k++) db[(long)(dy + k) * ow + dx] = sr[k];
                                    }
                                }
                            }
                            for (; dy < dyEnd; dy++)
                            {
                                byte* dr = db + (long)dy * ow;
                                for (int dx = dx0; dx < dxEnd; dx++) dr[dx] = sb[(long)(h - 1 - dx) * w + dy];
                            }
                        }
                    }
                    if (!parallel) { for (int tr = 0; tr < tileRows; tr++) DoTileRow(tr); }
                    else Parallel.For(0, tileRows, DoTileRow);
                    break;
                }
                case FlipKind.Ccw:
                {
                    const int Tile = 64;
                    int tileRows = (oh + Tile - 1) / Tile;
                    void DoTileRow(int tr)
                    {
                        int dy0 = tr * Tile, dyEnd = Math.Min(oh, dy0 + Tile);
                        for (int dx0 = 0; dx0 < ow; dx0 += Tile)
                        {
                            int dxEnd = Math.Min(ow, dx0 + Tile);
                            int dy = dy0;
                            if (Sse2.IsSupported)
                            {
                                for (; dy <= dyEnd - 8; dy += 8)
                                {
                                    int sx = w - 8 - dy;
                                    int dx = dx0;
                                    for (; dx <= dxEnd - 8; dx += 8)
                                    {
                                        var r0 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)dx * w + sx)).AsByte();
                                        var r1 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 1) * w + sx)).AsByte();
                                        var r2 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 2) * w + sx)).AsByte();
                                        var r3 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 3) * w + sx)).AsByte();
                                        var r4 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 4) * w + sx)).AsByte();
                                        var r5 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 5) * w + sx)).AsByte();
                                        var r6 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 6) * w + sx)).AsByte();
                                        var r7 = Vector128.CreateScalarUnsafe(*(ulong*)(sb + (long)(dx + 7) * w + sx)).AsByte();
                                        Transpose8x8Bytes(r0, r1, r2, r3, r4, r5, r6, r7, out var c0, out var c1, out var c2, out var c3);
                                        *(ulong*)(db + (long)dy * ow + dx) = c3.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 1) * ow + dx) = c3.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 2) * ow + dx) = c2.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 3) * ow + dx) = c2.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 4) * ow + dx) = c1.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 5) * ow + dx) = c1.GetElement(0);
                                        *(ulong*)(db + (long)(dy + 6) * ow + dx) = c0.GetElement(1);
                                        *(ulong*)(db + (long)(dy + 7) * ow + dx) = c0.GetElement(0);
                                    }
                                    for (; dx < dxEnd; dx++)
                                    {
                                        byte* sr = sb + (long)dx * w + sx;
                                        for (int k = 0; k < 8; k++) db[(long)(dy + k) * ow + dx] = sr[7 - k];
                                    }
                                }
                            }
                            for (; dy < dyEnd; dy++)
                            {
                                byte* dr = db + (long)dy * ow;
                                int sx = w - 1 - dy;
                                for (int dx = dx0; dx < dxEnd; dx++) dr[dx] = sb[(long)dx * w + sx];
                            }
                        }
                    }
                    if (!parallel) { for (int tr = 0; tr < tileRows; tr++) DoTileRow(tr); }
                    else Parallel.For(0, tileRows, DoTileRow);
                    break;
                }
                case FlipKind.R180:
                case FlipKind.FlipH:
                {
                    bool flipY = kind == FlipKind.R180;
                    void ProcessBand(int y0, int y1)
                    {
                        var rev = Vector256.Create(
                            (byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0,
                            15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0);
                        for (int dy = y0; dy < y1; dy++)
                        {
                            byte* sr = sb + (long)(flipY ? h - 1 - dy : dy) * w;
                            byte* dr = db + (long)dy * ow;
                            int dx = 0;
                            if (Avx2.IsSupported)
                            {
                                for (; dx <= ow - 32; dx += 32)
                                {
                                    var v = Avx2.Shuffle(Vector256.Load(sr + w - dx - 32), rev);
                                    Vector256.Store(Avx2.Permute2x128(v, v, 0x01), dr + dx);
                                }
                            }
                            for (; dx < ow; dx++) dr[dx] = sr[w - 1 - dx];
                        }
                    }
                    if (!parallel) ProcessBand(0, oh);
                    else
                    {
                        int bands = Math.Clamp(oh / 16, 1, Environment.ProcessorCount);
                        Parallel.For(0, bands, bi => ProcessBand(
                            (int)((long)oh * bi / bands),
                            (int)((long)oh * (bi + 1) / bands)));
                    }
                    break;
                }
                default: // FlipV
                {
                    void ProcessBand(int y0, int y1)
                    {
                        for (int dy = y0; dy < y1; dy++)
                            Buffer.MemoryCopy(sb + (long)(h - 1 - dy) * w, db + (long)dy * ow, w, w);
                    }
                    if (!parallel) ProcessBand(0, oh);
                    else
                    {
                        int bands = Math.Clamp(oh / 16, 1, Environment.ProcessorCount);
                        Parallel.For(0, bands, bi => ProcessBand(
                            (int)((long)oh * bi / bands),
                            (int)((long)oh * (bi + 1) / bands)));
                    }
                    break;
                }
            }
        }
        return m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose8x8Bytes(
        Vector128<byte> r0, Vector128<byte> r1, Vector128<byte> r2, Vector128<byte> r3,
        Vector128<byte> r4, Vector128<byte> r5, Vector128<byte> r6, Vector128<byte> r7,
        out Vector128<ulong> c0, out Vector128<ulong> c1, out Vector128<ulong> c2, out Vector128<ulong> c3)
    {
        var a0 = Sse2.UnpackLow(r0, r1).AsUInt16();
        var a1 = Sse2.UnpackLow(r2, r3).AsUInt16();
        var a2 = Sse2.UnpackLow(r4, r5).AsUInt16();
        var a3 = Sse2.UnpackLow(r6, r7).AsUInt16();

        var b0 = Sse2.UnpackLow(a0, a1).AsUInt32();
        var b1 = Sse2.UnpackHigh(a0, a1).AsUInt32();
        var b2 = Sse2.UnpackLow(a2, a3).AsUInt32();
        var b3 = Sse2.UnpackHigh(a2, a3).AsUInt32();

        c0 = Sse2.UnpackLow(b0, b2).AsUInt64();
        c1 = Sse2.UnpackHigh(b0, b2).AsUInt64();
        c2 = Sse2.UnpackLow(b1, b3).AsUInt64();
        c3 = Sse2.UnpackHigh(b1, b3).AsUInt64();
    }

    /// <summary>Bilinear resize.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Mask Scale(int nw, int nh)
    {
        var m = new Mask(nw, nh, clear: false);
        nw = m.Width;
        nh = m.Height;
        int w = Width, h = Height;
        if (nw == w && nh == h)
        {
            Data.AsSpan().CopyTo(m.Data);
            return m;
        }

        const int Shift = 11;
        const int One = 1 << Shift;
        const int Half1 = One >> 1;
        const int Half2 = 1 << (2 * Shift - 1);

        var x0Arr = ArrayPool<int>.Shared.Rent(nw);
        var x1Arr = ArrayPool<int>.Shared.Rent(nw);
        var wxArr = ArrayPool<ushort>.Shared.Rent(nw);
        try
        {
            double fx = (double)w / nw, fy = (double)h / nh;
            for (int x = 0; x < nw; x++)
            {
                double sx = Math.Clamp((x + 0.5) * fx - 0.5, 0, w - 1);
                int ix = (int)sx;
                x0Arr[x] = ix;
                x1Arr[x] = Math.Min(w - 1, ix + 1);
                wxArr[x] = (ushort)Math.Round((sx - ix) * One);
            }

            fixed (byte* sBase = Data, dBase = m.Data)
            fixed (int* pX0 = x0Arr, pX1 = x1Arr)
            fixed (ushort* pWx = wxArr)
            {
                byte* sb = sBase, db = dBase;
                int* x0p = pX0, x1p = pX1;
                ushort* wxp = pWx;

                void ProcessBand(int y0Band, int y1Band)
                {
                    for (int y = y0Band; y < y1Band; y++)
                    {
                        double sy = Math.Clamp((y + 0.5) * fy - 0.5, 0, h - 1);
                        int y0 = (int)sy, y1 = Math.Min(h - 1, y0 + 1);
                        int wy = (int)Math.Round((sy - y0) * One);
                        byte* r0 = sb + (long)y0 * w;
                        byte* r1 = sb + (long)y1 * w;
                        byte* d = db + (long)y * nw;

                        if (wy == 0)
                        {
                            for (int x = 0; x < nw; x++)
                            {
                                int wx = wxp[x], a = r0[x0p[x]], b = r0[x1p[x]];
                                d[x] = (byte)((a * (One - wx) + b * wx + Half1) >> Shift);
                            }
                        }
                        else if (wy == One)
                        {
                            for (int x = 0; x < nw; x++)
                            {
                                int wx = wxp[x], a = r1[x0p[x]], b = r1[x1p[x]];
                                d[x] = (byte)((a * (One - wx) + b * wx + Half1) >> Shift);
                            }
                        }
                        else
                        {
                            int iwy = One - wy;
                            for (int x = 0; x < nw; x++)
                            {
                                int ix0 = x0p[x], ix1 = x1p[x], wx = wxp[x], iwx = One - wx;
                                int top = r0[ix0] * iwx + r0[ix1] * wx;
                                int bot = r1[ix0] * iwx + r1[ix1] * wx;
                                d[x] = (byte)((top * iwy + bot * wy + Half2) >> (2 * Shift));
                            }
                        }
                    }
                }

                if ((long)nw * nh < 1 << 17) ProcessBand(0, nh);
                else
                {
                    int bands = Math.Clamp(nh / 16, 1, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => ProcessBand(
                        (int)((long)nh * bi / bands),
                        (int)((long)nh * (bi + 1) / bands)));
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(x0Arr);
            ArrayPool<int>.Shared.Return(x1Arr);
            ArrayPool<ushort>.Shared.Return(wxArr);
        }
        return m;
    }

    /// <summary>A surface the size of <paramref name="r"/> holding <paramref name="color"/> wherever this mask covers that region.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Surface ToSurface(RectI r, Rgb color)
    {
        var c = r.Intersect(new RectI(0, 0, Width, Height));
        bool full = c == r;
        var s = new Surface(r.W, r.H, clear: !full);
        if (c.IsEmpty) return s;

        uint* lut = stackalloc uint[256];
        int cr = color.R, cg = color.G, cb = color.B;
        for (int a = 0; a < 256; a++) lut[a] = Px.Pack(cr, cg, cb, a);

        int mw = Width;
        fixed (byte* mBase = Data)
        {
            byte* mb = mBase;
            uint* lp = lut;
            void ProcessBand(int y0, int y1)
            {
                for (int y = y0; y < y1; y++)
                {
                    uint* p = s.Row(y - r.Y) + (c.X - r.X);
                    byte* m = mb + (long)y * mw + c.X;
                    int i = 0, len = c.W;
                    for (; i <= len - 4; i += 4)
                    {
                        p[i] = lp[m[i]];
                        p[i + 1] = lp[m[i + 1]];
                        p[i + 2] = lp[m[i + 2]];
                        p[i + 3] = lp[m[i + 3]];
                    }
                    for (; i < len; i++) p[i] = lp[m[i]];
                }
            }

            if (c.Area < 1 << 17) ProcessBand(c.Y, c.Bottom);
            else
            {
                int bands = Math.Clamp(c.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    c.Y + (int)((long)c.H * bi / bands),
                    c.Y + (int)((long)c.H * (bi + 1) / bands)));
            }
        }
        return s;
    }

    /// <summary>Feather (blur), or expand / contract by an exact number of pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Mask Modify(string kind, double radius)
    {
        int w = Width, h = Height;
        var canvas = new RectI(0, 0, w, h);

        if (kind == "feather")
        {
            double sigma = radius / 2;
            if (!(sigma >= 0.1))
            {
                var copy = new Mask(w, h, clear: false);
                Data.AsSpan().CopyTo(copy.Data);
                return copy;
            }
            ComputeBounds(out _, out var cover);
            if (cover.IsEmpty) return new Mask(w, h, clear: true);

            int boxR = 0;
            if (sigma >= 1.5)
            {
                var boxes = Blur.BoxesForGauss(sigma, 3);
                for (int i = 0; i < boxes.Length; i++) boxR += Math.Max(0, (boxes[i] - 1) >> 1);
            }
            int kernR = sigma <= 2.5 ? Math.Max(1, (int)Math.Ceiling(sigma * 3)) : 0;
            int pad = Math.Max(boxR, kernR) + 1;

            var roi = cover.Inflate(pad).Intersect(canvas);
            if (roi.Area >= (long)w * h * 85 / 100) return Blur.Gaussian(this, sigma);

            var sub = Crop(roi.X, roi.Y, roi.W, roi.H);
            var blurred = Blur.Gaussian(sub, sigma);
            return blurred.Translate(roi.X, roi.Y, w, h);
        }

        int maxDim = Math.Max(w, h);
        int r = (int)Math.Clamp(Math.Round(radius), 1, maxDim);
        bool expand = kind == "expand";

        ComputeBounds(out var bounds, out _);
        if (bounds.IsEmpty) return new Mask(w, h, clear: true);

        // CRITICAL: for contract, input ROI MUST include unselected pixels within distance r
        // around Bounds (clamped to canvas) so non-canvas edges erode inward while canvas edges do not.
        RectI inRoi = bounds.Inflate(r).Intersect(canvas);
        RectI outRoi = expand ? inRoi : bounds;

        int rw = inRoi.W, rh = inRoi.H;
        // 256-bit (32-byte) aligned row stride for AVX2 vertical van Herk bitwise-OR
        int strideBytes = ((rw + 255) >> 8) << 5;
        int nWords = (rw + 63) >> 6;
        int strideWords = strideBytes >> 3;
        int numChunks = strideBytes >> 5;
        int totalBitBytes = rh * strideBytes;

        byte[] hBits = ArrayPool<byte>.Shared.Rent(totalBitBytes);
        var m = new Mask(w, h, clear: false);

        try
        {
            // Clear margins outside outRoi (zero double writes)
            if (outRoi.Y > 0) ParallelFillBytes(m.Data, 0, outRoi.Y * w, 0);
            if (outRoi.Bottom < h) ParallelFillBytes(m.Data, outRoi.Bottom * w, (h - outRoi.Bottom) * w, 0);

            fixed (byte* sBase = Data, hbBase = hBits, dBase = m.Data)
            {
                byte* sb = sBase, hb = hbBase, db = dBase;

                if ((long)rw * rh < 1 << 17)
                {
                    ModifyHorizBand(sb, w, hb, strideBytes, inRoi, nWords, strideWords, r, expand, 0, rh);
                }
                else
                {
                    int bands = Math.Clamp(rh / 16, 1, Environment.ProcessorCount);
                    Parallel.For(0, bands, bi => ModifyHorizBand(
                        sb, w, hb, strideBytes, inRoi, nWords, strideWords, r, expand,
                        (int)((long)rh * bi / bands),
                        (int)((long)rh * (bi + 1) / bands)));
                }

                // Clear left/right margins of outRoi rows
                if (outRoi.X > 0 || outRoi.Right < w)
                {
                    if ((long)outRoi.H * (outRoi.X + (w - outRoi.Right)) < 1 << 19)
                    {
                        ClearSideMarginsBand(db, w, outRoi.X, outRoi.Right, outRoi.Y, outRoi.Bottom);
                    }
                    else
                    {
                        int bands = Math.Clamp(outRoi.H / 16, 1, Environment.ProcessorCount);
                        Parallel.For(0, bands, bi => ClearSideMarginsBand(
                            db, w, outRoi.X, outRoi.Right,
                            outRoi.Y + (int)((long)outRoi.H * bi / bands),
                            outRoi.Y + (int)((long)outRoi.H * (bi + 1) / bands)));
                    }
                }

                // Step B: Vertical van Herk / Gil-Werman AVX2 bitwise-OR + 1-bit -> 0/255 expand
                int winL = 2 * r + 1;
                int outRy0 = outRoi.Y - inRoi.Y;
                int outRy1 = outRoi.Bottom - inRoi.Y;
                int outRx0 = outRoi.X - inRoi.X;
                int outRx1 = outRoi.Right - inRoi.X;

                int firstChunk = outRx0 >> 8;
                int lastChunk = (outRx1 - 1) >> 8;
                int activeChunks = lastChunk - firstChunk + 1;

                if (activeChunks <= 1 || (long)outRoi.W * outRoi.H < 1 << 17)
                {
                    for (int ci = firstChunk; ci <= lastChunk; ci++)
                        ModifyVertChunk(hb, strideBytes, db, w, inRoi, rh, r, winL, expand, outRy0, outRy1, outRx0, outRx1, ci);
                }
                else
                {
                    Parallel.For(firstChunk, lastChunk + 1, ci =>
                        ModifyVertChunk(hb, strideBytes, db, w, inRoi, rh, r, winL, expand, outRy0, outRy1, outRx0, outRx1, ci));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(hBits);
        }
        return m;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ClearSideMarginsBand(byte* db, int w, int rx, int rRight, int y0, int y1)
    {
        int rightLen = w - rRight;
        for (int y = y0; y < y1; y++)
        {
            byte* dr = db + (long)y * w;
            if (rx > 0) new Span<byte>(dr, rx).Clear();
            if (rightLen > 0) new Span<byte>(dr + rRight, rightLen).Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ModifyHorizBand(
        byte* sb, int w, byte* hb, int strideBytes, RectI inRoi,
        int nWords, int strideWords, int r, bool expand, int y0, int y1)
    {
        ulong[]? rented = nWords > 256 ? ArrayPool<ulong>.Shared.Rent(nWords * 2) : null;
        ulong* stackBuf = stackalloc ulong[nWords > 256 ? 1 : nWords * 2];
        try
        {
            fixed (ulong* rentedPtr = rented)
            {
                ulong* rowIn = rented != null ? rentedPtr : stackBuf;
                ulong* fwd = rowIn + nWords;
                int rw = inRoi.W;
                int tailBits = rw & 63;
                ulong tailMask = tailBits == 0 ? ~0UL : ((1UL << tailBits) - 1UL);

                for (int ry = y0; ry < y1; ry++)
                {
                    byte* sr = sb + (long)(inRoi.Y + ry) * w + inRoi.X;
                    int x = 0, wi = 0;
                    if (Avx2.IsSupported)
                    {
                        for (; x <= rw - 64; x += 64, wi++)
                        {
                            uint lo32 = (uint)Avx2.MoveMask(Vector256.Load(sr + x));
                            uint hi32 = (uint)Avx2.MoveMask(Vector256.Load(sr + x + 32));
                            ulong word = lo32 | ((ulong)hi32 << 32);
                            rowIn[wi] = expand ? word : ~word;
                        }
                    }
                    for (; wi < nWords; wi++, x += 64)
                    {
                        ulong word = 0;
                        int lim = Math.Min(64, rw - x);
                        for (int b = 0; b < lim; b++)
                            if ((sr[x + b] >= 128) == expand) word |= 1UL << b;
                        rowIn[wi] = word;
                    }
                    if (tailBits != 0) rowIn[nWords - 1] &= tailMask;

                    // Forward smear by r
                    int rem = 0;
                    for (int i = 0; i < nWords; i++)
                    {
                        ulong b = rowIn[i];
                        if (b == 0)
                        {
                            if (rem == 0) { fwd[i] = 0; }
                            else if (rem >= 64) { fwd[i] = ~0UL; rem -= 64; }
                            else { fwd[i] = (1UL << rem) - 1UL; rem = 0; }
                        }
                        else if (b == ~0UL)
                        {
                            fwd[i] = ~0UL;
                            rem = r;
                        }
                        else
                        {
                            ulong f = rem >= 64 ? ~0UL : (rem > 0 ? (1UL << rem) - 1UL : 0UL);
                            rem = Math.Max(0, rem - 64);
                            if (r >= 64)
                            {
                                int lo = BitOperations.TrailingZeroCount(b);
                                int hi = 63 - BitOperations.LeadingZeroCount(b);
                                f |= ~0UL << lo;
                                int carry = r - (63 - hi);
                                if (carry > rem) rem = carry;
                            }
                            else
                            {
                                ulong s = b;
                                int d = r, shift = 1;
                                while (d > 0)
                                {
                                    if (shift <= d) { s |= s << shift; d -= shift; shift <<= 1; }
                                    else { s |= s << d; break; }
                                }
                                f |= s;
                                int hi = 63 - BitOperations.LeadingZeroCount(b);
                                int carry = r - (63 - hi);
                                if (carry > rem) rem = carry;
                            }
                            fwd[i] = f;
                        }
                    }

                    // Backward smear by r and store to hBits
                    ulong* dstWords = (ulong*)(hb + (long)ry * strideBytes);
                    rem = 0;
                    for (int i = nWords - 1; i >= 0; i--)
                    {
                        ulong b = rowIn[i];
                        ulong bw;
                        if (b == 0)
                        {
                            if (rem == 0) { bw = 0; }
                            else if (rem >= 64) { bw = ~0UL; rem -= 64; }
                            else { bw = ~0UL << (64 - rem); rem = 0; }
                        }
                        else if (b == ~0UL)
                        {
                            bw = ~0UL;
                            rem = r;
                        }
                        else
                        {
                            bw = rem >= 64 ? ~0UL : (rem > 0 ? (~0UL << (64 - rem)) : 0UL);
                            rem = Math.Max(0, rem - 64);
                            if (r >= 64)
                            {
                                int hi = 63 - BitOperations.LeadingZeroCount(b);
                                int lo = BitOperations.TrailingZeroCount(b);
                                bw |= ~0UL >> (63 - hi);
                                int carry = r - lo;
                                if (carry > rem) rem = carry;
                            }
                            else
                            {
                                ulong s = b;
                                int d = r, shift = 1;
                                while (d > 0)
                                {
                                    if (shift <= d) { s |= s >> shift; d -= shift; shift <<= 1; }
                                    else { s |= s >> d; break; }
                                }
                                bw |= s;
                                int lo = BitOperations.TrailingZeroCount(b);
                                int carry = r - lo;
                                if (carry > rem) rem = carry;
                            }
                        }
                        dstWords[i] = fwd[i] | bw;
                    }
                    for (int i = nWords; i < strideWords; i++) dstWords[i] = 0;
                }
            }
        }
        finally
        {
            if (rented != null) ArrayPool<ulong>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ModifyVertChunk(
        byte* hb, int strideBytes, byte* db, int w, RectI inRoi,
        int rh, int r, int winL, bool expand,
        int outRy0, int outRy1, int outRx0, int outRx1, int ci)
    {
        int chunkCol0 = ci << 8;
        int chunkCol1 = chunkCol0 + 256;
        int writeRx0 = Math.Max(chunkCol0, outRx0);
        int writeRx1 = Math.Min(chunkCol1, outRx1);
        if (writeRx0 >= writeRx1) return;
        bool fullChunk = writeRx0 == chunkCol0 && writeRx1 == chunkCol1;
        int byteOff = ci << 5;

        byte[] prefArr = ArrayPool<byte>.Shared.Rent(rh * 32);
        byte[] suffArr = ArrayPool<byte>.Shared.Rent(rh * 32);
        byte* tmp256 = stackalloc byte[256];
        uint* words8 = stackalloc uint[8];
        try
        {
            fixed (byte* pref = prefArr, suff = suffArr)
            {
                for (int bStart = 0; bStart < rh; bStart += winL)
                {
                    int bEnd = Math.Min(rh, bStart + winL);
                    var acc = Vector256.Load(hb + (long)bStart * strideBytes + byteOff);
                    Vector256.Store(acc, pref + (long)bStart * 32);
                    for (int ry = bStart + 1; ry < bEnd; ry++)
                    {
                        acc |= Vector256.Load(hb + (long)ry * strideBytes + byteOff);
                        Vector256.Store(acc, pref + (long)ry * 32);
                    }

                    acc = Vector256.Load(hb + (long)(bEnd - 1) * strideBytes + byteOff);
                    Vector256.Store(acc, suff + (long)(bEnd - 1) * 32);
                    for (int ry = bEnd - 2; ry >= bStart; ry--)
                    {
                        acc |= Vector256.Load(hb + (long)ry * strideBytes + byteOff);
                        Vector256.Store(acc, suff + (long)ry * 32);
                    }
                }

                var allFF = Vector256.Create((byte)255);
                var zero = Vector256<byte>.Zero;
                var shuf = Vector256.Create(
                    (byte)0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1,
                    2, 2, 2, 2, 2, 2, 2, 2, 3, 3, 3, 3, 3, 3, 3, 3);
                var bitMask = Vector256.Create(
                    (byte)1, 2, 4, 8, 16, 32, 64, 128, 1, 2, 4, 8, 16, 32, 64, 128,
                    1, 2, 4, 8, 16, 32, 64, 128, 1, 2, 4, 8, 16, 32, 64, 128);

                int docX = inRoi.X + writeRx0;
                int sliceOff = writeRx0 - chunkCol0;
                int sliceLen = writeRx1 - writeRx0;

                for (int ry = outRy0; ry < outRy1; ry++)
                {
                    Vector256<byte> v;
                    if (ry <= r)
                    {
                        int hi = Math.Min(rh - 1, ry + r);
                        v = Vector256.Load(pref + (long)hi * 32);
                    }
                    else
                    {
                        int lo = ry - r;
                        int hi = Math.Min(rh - 1, ry + r);
                        if (lo / winL == hi / winL)
                            v = Vector256.Load(suff + (long)lo * 32);
                        else
                            v = Vector256.Load(suff + (long)lo * 32) | Vector256.Load(pref + (long)hi * 32);
                    }
                    if (!expand) v = Avx2.IsSupported ? Avx2.Xor(v, allFF) : ~v;

                    byte* dst = db + (long)(inRoi.Y + ry) * w + docX;
                    if (fullChunk && Avx2.IsSupported)
                    {
                        if (Avx2.TestZ(v, v))
                        {
                            Vector256.Store(zero, dst);
                            Vector256.Store(zero, dst + 32);
                            Vector256.Store(zero, dst + 64);
                            Vector256.Store(zero, dst + 96);
                            Vector256.Store(zero, dst + 128);
                            Vector256.Store(zero, dst + 160);
                            Vector256.Store(zero, dst + 192);
                            Vector256.Store(zero, dst + 224);
                        }
                        else if (Avx2.TestC(v, allFF))
                        {
                            Vector256.Store(allFF, dst);
                            Vector256.Store(allFF, dst + 32);
                            Vector256.Store(allFF, dst + 64);
                            Vector256.Store(allFF, dst + 96);
                            Vector256.Store(allFF, dst + 128);
                            Vector256.Store(allFF, dst + 160);
                            Vector256.Store(allFF, dst + 192);
                            Vector256.Store(allFF, dst + 224);
                        }
                        else
                        {
                            Vector256.Store(v.AsUInt32(), words8);
                            for (int u = 0; u < 8; u++)
                            {
                                uint word = words8[u];
                                byte* d32 = dst + (u << 5);
                                if (word == 0) Vector256.Store(zero, d32);
                                else if (word == 0xFFFFFFFFu) Vector256.Store(allFF, d32);
                                else
                                {
                                    var wv = Vector256.Create(word).AsByte();
                                    Vector256.Store(Avx2.CompareEqual(Avx2.And(Avx2.Shuffle(wv, shuf), bitMask), bitMask), d32);
                                }
                            }
                        }
                    }
                    else
                    {
                        if (Avx2.IsSupported)
                        {
                            if (Avx2.TestZ(v, v)) { new Span<byte>(dst, sliceLen).Clear(); continue; }
                            if (Avx2.TestC(v, allFF)) { new Span<byte>(dst, sliceLen).Fill(255); continue; }
                            Vector256.Store(v.AsUInt32(), words8);
                            for (int u = 0; u < 8; u++)
                            {
                                uint word = words8[u];
                                byte* d32 = tmp256 + (u << 5);
                                if (word == 0) Vector256.Store(zero, d32);
                                else if (word == 0xFFFFFFFFu) Vector256.Store(allFF, d32);
                                else
                                {
                                    var wv = Vector256.Create(word).AsByte();
                                    Vector256.Store(Avx2.CompareEqual(Avx2.And(Avx2.Shuffle(wv, shuf), bitMask), bitMask), d32);
                                }
                            }
                        }
                        else
                        {
                            for (int b = 0; b < 32; b++)
                            {
                                byte bv = v.GetElement(b);
                                for (int bit = 0; bit < 8; bit++)
                                    tmp256[(b << 3) + bit] = (byte)(((bv >> bit) & 1) != 0 ? 255 : 0);
                            }
                        }
                        Buffer.MemoryCopy(tmp256 + sliceOff, dst, sliceLen, sliceLen);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(prefArr);
            ArrayPool<byte>.Shared.Return(suffArr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ComputeBounds(out RectI bounds, out RectI coverBounds)
    {
        int w = Width, h = Height;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        int nzMinX = w, nzMinY = h, nzMaxX = -1, nzMaxY = -1;
        object gate = new();

        fixed (byte* dBase = Data)
        {
            byte* db = dBase;
            if ((long)w * h < 1 << 17)
            {
                ScanBoundsBand(db, w, 0, h, ref minX, ref minY, ref maxX, ref maxY, ref nzMinX, ref nzMinY, ref nzMaxX, ref nzMaxY, gate);
            }
            else
            {
                int bands = Math.Clamp(h / 16, 1, Environment.ProcessorCount);
                var bRes = new (int minX, int minY, int maxX, int maxY, int nzMinX, int nzMinY, int nzMaxX, int nzMaxY)[bands];
                Parallel.For(0, bands, bi =>
                {
                    bRes[bi] = ScanBoundsBandRet(db, w, (int)((long)h * bi / bands), (int)((long)h * (bi + 1) / bands));
                });
                for (int bi = 0; bi < bands; bi++)
                {
                    var s = bRes[bi];
                    if (s.nzMaxX >= 0)
                    {
                        if (s.nzMinX < nzMinX) nzMinX = s.nzMinX;
                        if (s.nzMaxX > nzMaxX) nzMaxX = s.nzMaxX;
                        if (s.nzMinY < nzMinY) nzMinY = s.nzMinY;
                        if (s.nzMaxY > nzMaxY) nzMaxY = s.nzMaxY;
                        if (s.maxX >= 0)
                        {
                            if (s.minX < minX) minX = s.minX;
                            if (s.maxX > maxX) maxX = s.maxX;
                            if (s.minY < minY) minY = s.minY;
                            if (s.maxY > maxY) maxY = s.maxY;
                        }
                    }
                }
            }
        }

        bounds = maxX >= 0 ? new RectI(minX, minY, maxX - minX + 1, maxY - minY + 1) : RectI.Empty;
        coverBounds = nzMaxX >= 0 ? new RectI(nzMinX, nzMinY, nzMaxX - nzMinX + 1, nzMaxY - nzMinY + 1) : RectI.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ScanBoundsBand(byte* db, int w, int y0, int y1,
        ref int minX, ref int minY, ref int maxX, ref int maxY,
        ref int nzMinX, ref int nzMinY, ref int nzMaxX, ref int nzMaxY, object _)
    {
        var s = ScanBoundsBandRet(db, w, y0, y1);
        minX = s.minX; minY = s.minY; maxX = s.maxX; maxY = s.maxY;
        nzMinX = s.nzMinX; nzMinY = s.nzMinY; nzMaxX = s.nzMaxX; nzMaxY = s.nzMaxY;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (int minX, int minY, int maxX, int maxY, int nzMinX, int nzMinY, int nzMaxX, int nzMaxY)
        ScanBoundsBandRet(byte* db, int w, int y0, int y1)
    {
        int lMinX = w, lMinY = int.MaxValue, lMaxX = -1, lMaxY = -1;
        int lNzMinX = w, lNzMinY = int.MaxValue, lNzMaxX = -1, lNzMaxY = -1;
        var zero = Vector256<byte>.Zero;

        for (int y = y0; y < y1; y++)
        {
            byte* p = db + (long)y * w;
            int nzl = 0;
            if (Avx2.IsSupported)
            {
                while (nzl <= w - 32)
                {
                    var v = Vector256.Load(p + nzl);
                    if (!Avx2.TestZ(v, v))
                    {
                        uint nzMask = (uint)~Avx2.MoveMask(Avx2.CompareEqual(v, zero));
                        nzl += BitOperations.TrailingZeroCount(nzMask);
                        goto foundNzl;
                    }
                    nzl += 32;
                }
            }
            while (nzl + 8 <= w && *(ulong*)(p + nzl) == 0) nzl += 8;
            while (nzl < w && p[nzl] == 0) nzl++;
            if (nzl == w) continue;

        foundNzl:
            int nzr = w - 1;
            if (Avx2.IsSupported)
            {
                int x = w - 32;
                while (x > nzl)
                {
                    var v = Vector256.Load(p + x);
                    if (!Avx2.TestZ(v, v))
                    {
                        uint nzMask = (uint)~Avx2.MoveMask(Avx2.CompareEqual(v, zero));
                        nzr = x + 31 - BitOperations.LeadingZeroCount(nzMask);
                        goto foundNzr;
                    }
                    x -= 32;
                }
                nzr = Math.Min(w - 1, x + 31);
            }
            while (nzr - 7 > nzl && *(ulong*)(p + nzr - 7) == 0) nzr -= 8;
            while (p[nzr] == 0) nzr--;

        foundNzr:
            if (nzl < lNzMinX) lNzMinX = nzl;
            if (nzr > lNzMaxX) lNzMaxX = nzr;
            if (y < lNzMinY) lNzMinY = y;
            if (y > lNzMaxY) lNzMaxY = y;

            int l = nzl;
            if (Avx2.IsSupported)
            {
                int lim = nzr + 1 - 32;
                while (l <= lim)
                {
                    uint m = (uint)Avx2.MoveMask(Vector256.Load(p + l));
                    if (m != 0)
                    {
                        l += BitOperations.TrailingZeroCount(m);
                        goto foundL;
                    }
                    l += 32;
                }
            }
            while (l + 8 <= nzr + 1 && (*(ulong*)(p + l) & 0x8080808080808080UL) == 0) l += 8;
            while (l <= nzr && p[l] < 128) l++;
            if (l > nzr) continue;

        foundL:
            int r = nzr;
            if (Avx2.IsSupported)
            {
                int x = nzr + 1 - 32;
                while (x > l)
                {
                    uint m = (uint)Avx2.MoveMask(Vector256.Load(p + x));
                    if (m != 0)
                    {
                        r = x + 31 - BitOperations.LeadingZeroCount(m);
                        goto foundR;
                    }
                    x -= 32;
                }
                r = Math.Min(nzr, x + 31);
            }
            while (r - 7 > l && (*(ulong*)(p + r - 7) & 0x8080808080808080UL) == 0) r -= 8;
            while (p[r] < 128) r--;

        foundR:
            if (l < lMinX) lMinX = l;
            if (r > lMaxX) lMaxX = r;
            if (y < lMinY) lMinY = y;
            if (y > lMaxY) lMaxY = y;
        }
        return (lMinX, lMinY, lMaxX, lMaxY, lNzMinX, lNzMinY, lNzMaxX, lNzMaxY);
    }

    private sealed class EdgeBandResult
    {
        public readonly List<int> Segs = new(128);
        public readonly List<(int Col, int YEnd)> IncomingEnds = new(16);
        public readonly List<(int Col, int YStart)> OutgoingStarts = new(16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LoadMaskBits(byte* row, int x, int len)
    {
        if (len == 32 && Avx2.IsSupported) return (uint)Avx2.MoveMask(Vector256.Load(row + x));
        uint bits = 0;
        for (int k = 0; k < len; k++)
            if (row[x + k] >= 128) bits |= 1u << k;
        return bits;
    }

    /// <summary>Compute the outline and bounds; null when nothing is at least half selected.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public SelInfo? Analyze()
    {
        ComputeBounds(out var bounds, out var coverBounds);
        if (bounds.IsEmpty) return null;

        int w = Width;
        int minX = bounds.X, minY = bounds.Y, maxX = bounds.Right - 1, maxY = bounds.Bottom - 1;
        int bw = bounds.W, bh = bounds.H;
        int cols = bw + 1;

        int bands = (long)bw * bh < 1 << 17 ? 1 : Math.Clamp(bh / 32, 1, Environment.ProcessorCount);
        var results = new EdgeBandResult[bands];
        for (int i = 0; i < bands; i++) results[i] = new EdgeBandResult();

        fixed (byte* dBase = Data)
        {
            byte* db = dBase;
            if (bands == 1)
                AnalyzeEdgeBand(db, w, minX, minY, maxX, maxY, bw, bh, cols, bands, 0, results[0]);
            else
                Parallel.For(0, bands, bi => AnalyzeEdgeBand(db, w, minX, minY, maxX, maxY, bw, bh, cols, bands, bi, results[bi]));
        }

        // Stitch open vertical runs across band boundaries
        List<int>? stitched = null;
        if (bands > 1)
        {
            stitched = new List<int>(64);
            int[] openStart = ArrayPool<int>.Shared.Rent(cols);
            try
            {
                for (int bi = 0; bi < bands; bi++)
                {
                    var inc = results[bi].IncomingEnds;
                    for (int i = 0; i < inc.Count; i++)
                    {
                        var (col, yEnd) = inc[i];
                        stitched.Add(minX + col);
                        stitched.Add(openStart[col]);
                        stitched.Add(minX + col);
                        stitched.Add(yEnd);
                    }
                    var outg = results[bi].OutgoingStarts;
                    for (int i = 0; i < outg.Count; i++)
                    {
                        var (col, yStart) = outg[i];
                        openStart[col] = yStart;
                    }
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(openStart);
            }
        }

        int totalInts = stitched?.Count ?? 0;
        for (int bi = 0; bi < bands; bi++) totalInts += results[bi].Segs.Count;
        var allSegs = new int[totalInts];
        int offset = 0;
        for (int bi = 0; bi < bands; bi++)
        {
            var s = results[bi].Segs;
            s.CopyTo(allSegs, offset);
            offset += s.Count;
        }
        stitched?.CopyTo(allSegs, offset);

        return new SelInfo
        {
            Bounds = bounds,
            CoverBounds = coverBounds,
            Segs = allSegs,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AnalyzeEdgeBand(
        byte* db, int w, int minX, int minY, int maxX, int maxY, int bw, int bh, int cols,
        int bands, int bi, EdgeBandResult res)
    {
        int by0 = minY + (int)((long)bh * bi / bands);
        int by1 = minY + (int)((long)bh * (bi + 1) / bands);
        bool isLast = bi == bands - 1;
        int yEndLoop = isLast ? maxY + 1 : by1 - 1;

        var segs = res.Segs;
        var incoming = res.IncomingEnds;

        int[] runArr = ArrayPool<int>.Shared.Rent(cols);
        try
        {
            // -1 = open before band start (by0 - 1), -2 = closed, >= 0 = started at y inside this band
            Array.Fill(runArr, -1, 0, cols);

            for (int y = by0; y <= yEndLoop; y++)
            {
                byte* rowA = y - 1 >= minY ? db + (long)(y - 1) * w + minX : null;
                byte* rowB = y <= maxY ? db + (long)y * w + minX : null;

                int hStart = -1;
                uint carryPrev = 0, carryCur = 0;

                int x = 0;
                while (x < bw)
                {
                    int len = Math.Min(32, bw - x);
                    uint prevBits = rowA != null ? LoadMaskBits(rowA, x, len) : 0u;
                    uint curBits = rowB != null ? LoadMaskBits(rowB, x, len) : 0u;

                    // 1. Horizontal edges between row y-1 and row y
                    uint hMask = prevBits ^ curBits;
                    if (len == 32 && ((hMask == 0 && hStart < 0) || (hMask == 0xFFFFFFFFu && hStart >= 0)))
                    {
                        // Fast skip 32 pixels
                    }
                    else
                    {
                        if (hStart >= 0)
                        {
                            uint zeros = ~hMask;
                            int firstZero = zeros == 0 ? 32 : BitOperations.TrailingZeroCount(zeros);
                            if (firstZero >= len)
                            {
                                hMask = 0;
                            }
                            else
                            {
                                segs.Add(minX + hStart); segs.Add(y); segs.Add(minX + x + firstZero); segs.Add(y);
                                hStart = -1;
                                hMask &= ~((1u << firstZero) - 1u);
                            }
                        }
                        while (hMask != 0)
                        {
                            int s = BitOperations.TrailingZeroCount(hMask);
                            uint inv = ~(hMask >> s);
                            int runLen = inv == 0 ? (32 - s) : BitOperations.TrailingZeroCount(inv);
                            if (s + runLen >= len)
                            {
                                hStart = x + s;
                                break;
                            }
                            segs.Add(minX + x + s); segs.Add(y); segs.Add(minX + x + s + runLen); segs.Add(y);
                            hMask &= ~((1u << (s + runLen)) - 1u);
                        }
                    }

                    // 2. Vertical edge transitions between row y-1 and row y
                    uint lenMask = len == 32 ? 0xFFFFFFFFu : ((1u << len) - 1u);
                    uint prevV = (prevBits ^ ((prevBits << 1) | carryPrev)) & lenMask;
                    uint curV = (curBits ^ ((curBits << 1) | carryCur)) & lenMask;
                    carryPrev = (prevBits >> (len - 1)) & 1u;
                    carryCur = (curBits >> (len - 1)) & 1u;

                    uint changed = prevV ^ curV;
                    while (changed != 0)
                    {
                        int k = BitOperations.TrailingZeroCount(changed);
                        changed &= changed - 1;
                        int col = x + k;
                        if (((curV >> k) & 1u) != 0)
                        {
                            runArr[col] = y;
                        }
                        else
                        {
                            int ys = runArr[col];
                            if (ys >= 0) { segs.Add(minX + col); segs.Add(ys); segs.Add(minX + col); segs.Add(y); }
                            else if (ys == -1) incoming.Add((col, y));
                            runArr[col] = -2;
                        }
                    }

                    x += len;
                }

                if (hStart >= 0)
                {
                    segs.Add(minX + hStart); segs.Add(y); segs.Add(maxX + 1); segs.Add(y);
                }

                // Rightmost vertical edge column (col == bw)
                if (carryPrev != carryCur)
                {
                    if (carryCur != 0)
                    {
                        runArr[bw] = y;
                    }
                    else
                    {
                        int ys = runArr[bw];
                        if (ys >= 0) { segs.Add(minX + bw); segs.Add(ys); segs.Add(minX + bw); segs.Add(y); }
                        else if (ys == -1) incoming.Add((bw, y));
                        runArr[bw] = -2;
                    }
                }
            }

            if (!isLast)
            {
                var outgoing = res.OutgoingStarts;
                for (int c = 0; c < cols; c++)
                {
                    int ys = runArr[c];
                    if (ys >= 0) outgoing.Add((c, ys));
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(runArr);
        }
    }
}
