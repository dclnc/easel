using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SkiaSharp;

namespace Easel.Core;

/// <summary>
/// A raster of premultiplied BGRA pixels (0xAARRGGBB per uint, i.e. Skia's native N32 on Windows).
///
/// The pixels live in a pinned managed array, so the garbage collector owns the memory (history
/// snapshots can share surfaces freely) while native code can still address it directly.
///
/// Copy-on-write rule: once a surface is referenced by a layer that has been committed to
/// history it must never be written to again. Edits always build a fresh surface.
/// </summary>
public sealed unsafe class Surface
{
    /// <summary>Shared immutable 1×1 transparent surface.</summary>
    public static readonly Surface Empty = CreateEmpty();

    private static Surface CreateEmpty()
    {
        var s = new Surface(1, 1, clear: true);
        s._opaque = 2;
        return s;
    }

    public readonly int Width;
    public readonly int Height;
    public readonly uint[] Pixels;
    private readonly uint* _ptr;

    /// <summary>Cached layer-panel thumbnail (owned by the UI layer).</summary>
    internal object? ThumbCache;
    internal long ThumbKey;

    public Surface(int width, int height, bool clear = true)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        long n = (long)Width * Height;
        if (n > int.MaxValue / 4) throw new InvalidOperationException($"Image is too large ({Width} × {Height}).");
        long bytes = n * 4;
        if (clear && bytes >= 4 << 20)
        {
            Pixels = GC.AllocateUninitializedArray<uint>((int)n, pinned: true);
            _ptr = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Pixels));
            ParallelZero((byte*)_ptr, bytes);
        }
        else
        {
            Pixels = clear
                ? GC.AllocateArray<uint>((int)n, pinned: true)
                : GC.AllocateUninitializedArray<uint>((int)n, pinned: true);
            _ptr = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Pixels));
        }
    }

    public uint* Ptr => _ptr;
    public int Stride => Width * 4;
    public long ByteSize => (long)Width * Height * 4;
    public RectI Bounds => new(0, 0, Width, Height);
    public SKImageInfo Info => new(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint* Row(int y) => _ptr + (long)y * Width;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint GetPixel(int x, int y) =>
        (uint)x < (uint)Width && (uint)y < (uint)Height ? _ptr[(long)y * Width + x] : 0u;

    /* ---------- Skia interop ---------- */

    /// <summary>Wraps the pixels (no copy). Dispose it before the pixels change.</summary>
    public SKImage ToImage(bool opaqueHint = false) => SKImage.FromPixels(
        opaqueHint && _opaque == 1 ? new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Opaque) : Info,
        (IntPtr)_ptr, Stride);

    /* ---------- opacity knowledge (lets the compositor skip hidden layers and blend faster) ---------- */

    private int _opaque; // 0 = unknown, 1 = every pixel has alpha 255, 2 = not

    public void MarkOpaque(bool opaque) => _opaque = opaque ? 1 : 2;
    public void InvalidateOpacity() => _opaque = 0;

    /// <summary>
    /// True when every pixel is known to be fully opaque. The answer is cached, which is only
    /// sound because committed surfaces are immutable. With checkNow = false an unknown surface
    /// reports false rather than paying for a scan.
    /// </summary>
    public bool IsOpaque(bool checkNow) => IsOpaque(checkNow, parallel: true);

    public bool IsOpaque(bool checkNow, bool parallel)
    {
        if (_opaque == 0 && checkNow) _opaque = ScanOpaque(parallel) ? 1 : 2;
        return _opaque == 1;
    }

    /// <summary>True when at least one pixel has non-zero alpha. O(1) for known-opaque surfaces.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool HasVisiblePixel()
    {
        if (_opaque == 1) return true;
        int n = Width * Height;
        uint* p = _ptr;
        if ((p[0] | p[n - 1] | p[n >> 1]) >= 0x01000000u) return true;
        if (n < 1 << 17) return ChunkHasVisible(p, n);
        int chunks = Math.Clamp(n >> 16, 1, Environment.ProcessorCount * 2);
        bool found = false;
        Parallel.For(0, chunks, (ci, state) =>
        {
            int start = (int)((long)n * ci / chunks);
            int end = (int)((long)n * (ci + 1) / chunks);
            if (ChunkHasVisible(p + start, end - start, state))
            {
                Volatile.Write(ref found, true);
                state.Stop();
            }
        });
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ChunkHasVisible(uint* p, int len, ParallelLoopState? state = null)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            var alphaMask = Vector256.Create(0xFF000000u);
            while (i <= len - 32)
            {
                if (state != null && state.IsStopped) return false;
                int blockEnd = Math.Min(len - 31, i + 4096);
                for (; i < blockEnd; i += 32)
                {
                    var v = Vector256.Load(p + i) | Vector256.Load(p + i + 8)
                          | Vector256.Load(p + i + 16) | Vector256.Load(p + i + 24);
                    if (!Avx2.TestZ(v, alphaMask)) return true;
                }
            }
            for (; i <= len - 8; i += 8)
                if (!Avx2.TestZ(Vector256.Load(p + i), alphaMask)) return true;
        }
        for (; i < len; i++) if (p[i] >= 0x01000000u) return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool ScanOpaque(bool parallel = true)
    {
        int n = Width * Height;
        uint* p = _ptr;
        if ((p[0] & p[n - 1] & p[n >> 1]) < 0xFF000000u) return false;
        if (!parallel || n < 1 << 17) return ChunkIsOpaque(p, n);

        int chunks = Math.Clamp(n >> 16, 1, Environment.ProcessorCount * 2);
        bool opaque = true;
        Parallel.For(0, chunks, (ci, state) =>
        {
            int start = (int)((long)n * ci / chunks);
            int end = (int)((long)n * (ci + 1) / chunks);
            if (!ChunkIsOpaque(p + start, end - start, state))
            {
                Volatile.Write(ref opaque, false);
                state.Stop();
            }
        });
        return opaque;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ChunkIsOpaque(uint* p, int len, ParallelLoopState? state = null)
    {
        int i = 0;
        if (Avx2.IsSupported)
        {
            var alphaMask = Vector256.Create(0xFF000000u);
            while (i <= len - 32)
            {
                if (state != null && state.IsStopped) return true;
                int blockEnd = Math.Min(len - 31, i + 4096);
                for (; i < blockEnd; i += 32)
                {
                    var v = Vector256.Load(p + i) & Vector256.Load(p + i + 8)
                          & Vector256.Load(p + i + 16) & Vector256.Load(p + i + 24);
                    if (!Avx2.TestC(v, alphaMask)) return false;
                }
            }
            for (; i <= len - 8; i += 8)
                if (!Avx2.TestC(Vector256.Load(p + i), alphaMask)) return false;
        }
        else if (Vector.IsHardwareAccelerated)
        {
            int vc = Vector<uint>.Count;
            var accV = new Vector<uint>(0xFFFFFFFFu);
            for (; i <= len - vc; i += vc) accV &= Unsafe.ReadUnaligned<Vector<uint>>(p + i);
            uint acc = 0xFFFFFFFFu;
            for (int k = 0; k < vc; k++) acc &= accV[k];
            if (acc < 0xFF000000u) return false;
        }
        for (; i < len; i++) if (p[i] < 0xFF000000u) return false;
        return true;
    }

    /// <summary>A Skia surface that draws straight into this raster.</summary>
    public SKSurface OpenCanvas()
    {
        _opaque = 0;
        return SKSurface.Create(Info, (IntPtr)_ptr, Stride);
    }

    /// <summary>A Skia surface over rows [y0, y1) only; the canvas is translated so document coordinates still apply.</summary>
    public SKSurface OpenBand(int y0, int y1)
    {
        _opaque = 0;
        var info = new SKImageInfo(Width, y1 - y0, SKColorType.Bgra8888, SKAlphaType.Premul);
        var s = SKSurface.Create(info, (IntPtr)Row(y0), Stride);
        s.Canvas.Translate(0, -y0);
        return s;
    }

    /// <summary>Draw this surface onto a canvas at (x, y).</summary>
    public void DrawTo(SKCanvas canvas, float x, float y, SKPaint? paint = null)
    {
        using var img = ToImage(opaqueHint: true);
        canvas.DrawImage(img, x, y, SKSamplingOptions.Default, paint);
    }

    /* ---------- low-level memory helpers ---------- */

    private static void ParallelZero(byte* dst, long bytes)
    {
        int bands = Math.Clamp((int)(bytes >> 20), 1, Math.Min(8, Environment.ProcessorCount));
        bool nt = Avx.IsSupported && bytes >= 4 << 20;
        Parallel.For(0, bands, i =>
        {
            long s = (bytes * i / bands) & ~63L;
            long e = i == bands - 1 ? bytes : (bytes * (i + 1) / bands) & ~63L;
            if (e <= s) return;
            if (nt) FillNonTemporal(dst + s, e - s, Vector256<byte>.Zero);
            else new Span<byte>(dst + s, (int)(e - s)).Clear();
        });
    }

    private static void ParallelFill32(uint* dst, long count, uint value)
    {
        long bytes = count * 4;
        int bands = Math.Clamp((int)(bytes >> 20), 1, Math.Min(8, Environment.ProcessorCount));
        bool nt = Avx.IsSupported && bytes >= 4 << 20;
        var v = Vector256.Create(value).AsByte();
        Parallel.For(0, bands, i =>
        {
            long s = (count * i / bands) & ~15L;
            long e = i == bands - 1 ? count : (count * (i + 1) / bands) & ~15L;
            if (e <= s) return;
            if (nt) FillNonTemporal((byte*)(dst + s), (e - s) * 4, v);
            else new Span<uint>(dst + s, (int)(e - s)).Fill(value);
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FillNonTemporal(byte* dst, long bytes, Vector256<byte> val)
    {
        long i = 0;
        nuint mis = (nuint)dst & 31;
        if (mis != 0)
        {
            long head = Math.Min(bytes, (long)(32 - mis));
            uint u = val.AsUInt32().GetElement(0);
            if (head >= 4 && ((nuint)dst & 3) == 0)
            {
                for (; i <= head - 4; i += 4) *(uint*)(dst + i) = u;
            }
            for (; i < head; i++) dst[i] = val.GetElement((int)(i & 3));
        }
        long end128 = bytes - 127;
        for (; i < end128; i += 128)
        {
            Avx.StoreAlignedNonTemporal(dst + i, val);
            Avx.StoreAlignedNonTemporal(dst + i + 32, val);
            Avx.StoreAlignedNonTemporal(dst + i + 64, val);
            Avx.StoreAlignedNonTemporal(dst + i + 96, val);
        }
        long end32 = bytes - 31;
        for (; i < end32; i += 32) Avx.StoreAlignedNonTemporal(dst + i, val);
        if (i < bytes)
        {
            uint u = val.AsUInt32().GetElement(0);
            if (((nuint)(dst + i) & 3) == 0)
            {
                for (; i <= bytes - 4; i += 4) *(uint*)(dst + i) = u;
            }
            for (; i < bytes; i++) dst[i] = val.GetElement((int)(i & 3));
        }
        Sse2.MemoryFence();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void CopyNonTemporal(byte* src, byte* dst, long bytes)
    {
        long i = 0;
        nuint mis = (nuint)dst & 31;
        if (mis != 0)
        {
            long head = Math.Min(bytes, (long)(32 - mis));
            Buffer.MemoryCopy(src, dst, head, head);
            i = head;
        }
        long end128 = bytes - 127;
        for (; i < end128; i += 128)
        {
            var v0 = Vector256.Load(src + i);
            var v1 = Vector256.Load(src + i + 32);
            var v2 = Vector256.Load(src + i + 64);
            var v3 = Vector256.Load(src + i + 96);
            Avx.StoreAlignedNonTemporal(dst + i, v0);
            Avx.StoreAlignedNonTemporal(dst + i + 32, v1);
            Avx.StoreAlignedNonTemporal(dst + i + 64, v2);
            Avx.StoreAlignedNonTemporal(dst + i + 96, v3);
        }
        long end32 = bytes - 31;
        for (; i < end32; i += 32) Avx.StoreAlignedNonTemporal(dst + i, Vector256.Load(src + i));
        if (i < bytes) Buffer.MemoryCopy(src + i, dst + i, bytes - i, bytes - i);
        Sse2.MemoryFence();
    }

    private static void ParallelCopy(byte* src, byte* dst, long bytes)
    {
        if (bytes < 1 << 20)
        {
            Buffer.MemoryCopy(src, dst, bytes, bytes);
            return;
        }
        int bands = Math.Clamp((int)(bytes >> 20), 1, Environment.ProcessorCount);
        bool nt = Avx.IsSupported && bytes >= 4 << 20;
        Parallel.For(0, bands, i =>
        {
            long s = (bytes * i / bands) & ~63L;
            long e = i == bands - 1 ? bytes : (bytes * (i + 1) / bands) & ~63L;
            if (e <= s) return;
            if (nt) CopyNonTemporal(src + s, dst + s, e - s);
            else Buffer.MemoryCopy(src + s, dst + s, e - s, e - s);
        });
    }

    /* ---------- basic operations ---------- */

    public void Clear()
    {
        _opaque = 2;
        long bytes = ByteSize;
        if (bytes >= 1 << 20) ParallelZero((byte*)_ptr, bytes);
        else new Span<uint>(_ptr, Width * Height).Clear();
    }

    public void Clear(RectI r)
    {
        r = r.Intersect(Bounds);
        if (r.IsEmpty) return;
        _opaque = 2;
        if (r.W == Width)
        {
            long bytes = (long)r.W * r.H * 4;
            if (bytes >= 1 << 20) ParallelZero((byte*)Row(r.Y), bytes);
            else new Span<uint>(Row(r.Y), r.W * r.H).Clear();
            return;
        }
        if (r.Area * 4 >= 1 << 20)
        {
            int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
            Parallel.For(0, bands, bi =>
            {
                int y0 = r.Y + (int)((long)r.H * bi / bands);
                int y1 = r.Y + (int)((long)r.H * (bi + 1) / bands);
                for (int y = y0; y < y1; y++) new Span<uint>(Row(y) + r.X, r.W).Clear();
            });
            return;
        }
        for (int y = r.Y; y < r.Bottom; y++) new Span<uint>(Row(y) + r.X, r.W).Clear();
    }

    public void Fill(uint premulColor)
    {
        _opaque = (premulColor >> 24) == 255 ? 1 : 2;
        long count = (long)Width * Height;
        if (count * 4 >= 1 << 20) ParallelFill32(_ptr, count, premulColor);
        else new Span<uint>(_ptr, (int)count).Fill(premulColor);
    }

    public void Fill(RectI r, uint premulColor)
    {
        r = r.Intersect(Bounds);
        if (r.IsEmpty) return;
        _opaque = (premulColor >> 24) == 255 ? (r == Bounds || _opaque == 1 ? 1 : 0) : 2;
        if (r.W == Width)
        {
            long count = (long)r.W * r.H;
            if (count * 4 >= 1 << 20) ParallelFill32(Row(r.Y), count, premulColor);
            else new Span<uint>(Row(r.Y), (int)count).Fill(premulColor);
            return;
        }
        if (r.Area * 4 >= 1 << 20)
        {
            int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
            Parallel.For(0, bands, bi =>
            {
                int y0 = r.Y + (int)((long)r.H * bi / bands);
                int y1 = r.Y + (int)((long)r.H * (bi + 1) / bands);
                for (int y = y0; y < y1; y++) new Span<uint>(Row(y) + r.X, r.W).Fill(premulColor);
            });
            return;
        }
        for (int y = r.Y; y < r.Bottom; y++) new Span<uint>(Row(y) + r.X, r.W).Fill(premulColor);
    }

    public Surface Clone()
    {
        var c = new Surface(Width, Height, clear: false) { _opaque = _opaque };
        ParallelCopy((byte*)_ptr, (byte*)c._ptr, ByteSize);
        return c;
    }

    /// <summary>Copy (replace, not blend) the overlapping part of <paramref name="src"/> placed at (dx, dy).</summary>
    public void CopyFrom(Surface src, int dx, int dy)
    {
        var r = new RectI(dx, dy, src.Width, src.Height).Intersect(Bounds);
        if (r.IsEmpty) return;
        if (r == Bounds) _opaque = src._opaque;
        else if (_opaque == 1 && src._opaque == 1) _opaque = 1;
        else _opaque = 0;

        if (dx == 0 && src.Width == Width && r.W == Width)
        {
            long total = (long)r.H * Width * 4;
            ParallelCopy((byte*)src.Row(r.Y - dy), (byte*)Row(r.Y), total);
            return;
        }

        long bytes = (long)r.W * 4;
        if (r.Area * 4 >= 1 << 20)
        {
            int bands = Math.Clamp(r.H / 16, 1, Environment.ProcessorCount);
            Parallel.For(0, bands, bi =>
            {
                int y0 = r.Y + (int)((long)r.H * bi / bands);
                int y1 = r.Y + (int)((long)r.H * (bi + 1) / bands);
                for (int y = y0; y < y1; y++)
                    Buffer.MemoryCopy(src.Row(y - dy) + (r.X - dx), Row(y) + r.X, bytes, bytes);
            });
        }
        else
        {
            for (int y = r.Y; y < r.Bottom; y++)
                Buffer.MemoryCopy(src.Row(y - dy) + (r.X - dx), Row(y) + r.X, bytes, bytes);
        }
    }

    /// <summary>A new w×h surface holding the region starting at (x, y); areas outside this surface stay transparent.</summary>
    public Surface Crop(int x, int y, int w, int h)
    {
        var c = new Surface(w, h, clear: !new RectI(0, 0, Width, Height).Contains(new RectI(x, y, w, h)));
        c.CopyFrom(this, -x, -y);
        return c;
    }

    /// <summary>Bounding box of the non-transparent pixels, or null when the surface is empty.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public RectI? ContentBounds()
    {
        if (_opaque == 1) return Bounds;
        int w = Width, h = Height;

        int minY = 0;
        while (minY < h && !ChunkHasVisible(Row(minY), w)) minY++;
        if (minY == h) return null;
        int maxY = h - 1;
        while (maxY > minY && !ChunkHasVisible(Row(maxY), w)) maxY--;

        int minX = FindFirstVisible(Row(minY), 0, w);
        int maxX = FindLastVisible(Row(minY), minX, w);
        if (maxY != minY)
        {
            uint* pr = Row(maxY);
            if (minX > 0)
            {
                int l = FindFirstVisible(pr, 0, minX);
                if (l < minX) minX = l;
            }
            if (maxX < w - 1)
            {
                int r = FindLastVisible(pr, maxX + 1, w);
                if (r > maxX) maxX = r;
            }
        }

        int midH = maxY - minY - 1;
        if (midH > 0 && (minX > 0 || maxX < w - 1))
        {
            if ((long)midH * w < 1 << 17)
            {
                for (int y = minY + 1; y < maxY; y++)
                {
                    uint* p = Row(y);
                    if (minX > 0)
                    {
                        int l = FindFirstVisible(p, 0, minX);
                        if (l < minX) minX = l;
                    }
                    if (maxX < w - 1)
                    {
                        int r = FindLastVisible(p, maxX + 1, w);
                        if (r > maxX) maxX = r;
                    }
                    if (minX == 0 && maxX == w - 1) break;
                }
            }
            else
            {
                int bands = Math.Clamp(midH / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi =>
                {
                    int y0 = minY + 1 + (int)((long)midH * bi / bands);
                    int y1 = minY + 1 + (int)((long)midH * (bi + 1) / bands);
                    for (int y = y0; y < y1; y++)
                    {
                        int curMin = Volatile.Read(ref minX);
                        int curMax = Volatile.Read(ref maxX);
                        if (curMin == 0 && curMax == w - 1) return;
                        uint* p = Row(y);
                        if (curMin > 0)
                        {
                            int l = FindFirstVisible(p, 0, curMin);
                            if (l < curMin)
                            {
                                int prev;
                                do { prev = Volatile.Read(ref minX); if (l >= prev) break; }
                                while (Interlocked.CompareExchange(ref minX, l, prev) != prev);
                            }
                        }
                        if (curMax < w - 1)
                        {
                            int r = FindLastVisible(p, curMax + 1, w);
                            if (r > curMax)
                            {
                                int prev;
                                do { prev = Volatile.Read(ref maxX); if (r <= prev) break; }
                                while (Interlocked.CompareExchange(ref maxX, r, prev) != prev);
                            }
                        }
                    }
                });
            }
        }

        return new RectI(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FindFirstVisible(uint* p, int start, int end)
    {
        int x = start;
        if (Avx2.IsSupported)
        {
            var alphaMask = Vector256.Create(0xFF000000u);
            var zero = Vector256<uint>.Zero;
            for (; x <= end - 8; x += 8)
            {
                var v = Vector256.Load(p + x);
                if (!Avx2.TestZ(v, alphaMask))
                {
                    var isZero = Avx2.CompareEqual(Avx2.And(v, alphaMask), zero);
                    uint mask = (uint)(~Avx.MoveMask(isZero.AsSingle()) & 0xFF);
                    return x + BitOperations.TrailingZeroCount(mask);
                }
            }
        }
        for (; x < end; x++) if (p[x] >= 0x01000000u) return x;
        return end;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int FindLastVisible(uint* p, int start, int end)
    {
        int x = end - 8;
        if (Avx2.IsSupported)
        {
            var alphaMask = Vector256.Create(0xFF000000u);
            var zero = Vector256<uint>.Zero;
            for (; x >= start; x -= 8)
            {
                var v = Vector256.Load(p + x);
                if (!Avx2.TestZ(v, alphaMask))
                {
                    var isZero = Avx2.CompareEqual(Avx2.And(v, alphaMask), zero);
                    uint mask = (uint)(~Avx.MoveMask(isZero.AsSingle()) & 0xFF);
                    return x + 31 - BitOperations.LeadingZeroCount(mask);
                }
            }
        }
        for (int i = Math.Min(end - 1, x + 7); i >= start; i--) if (p[i] >= 0x01000000u) return i;
        return -1;
    }

    /* ---------- masking ---------- */

    /// <summary>
    /// Keep only what the mask covers (canvas "destination-in"). The mask's origin sits at (mx, my)
    /// in this surface's coordinates; everything outside the mask becomes transparent.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void MaskIn(Mask mask, int mx, int my)
    {
        var mr = new RectI(mx, my, mask.Width, mask.Height).Intersect(Bounds);
        if (mr.IsEmpty) { Clear(); return; }
        _opaque = 0;
        int w = Width, h = Height, mw = mask.Width;
        if (mr.Y > 0) Clear(new RectI(0, 0, w, mr.Y));
        if (mr.Bottom < h) Clear(new RectI(0, mr.Bottom, w, h - mr.Bottom));
        fixed (byte* mbase = mask.Data)
        {
            byte* mb = mbase;
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void ProcessBand(int y0, int y1)
            {
                var all255 = Vector256.Create((byte)255);
                var zero = Vector256<byte>.Zero;
                for (int y = y0; y < y1; y++)
                {
                    uint* p = Row(y);
                    if (mr.X > 0) new Span<uint>(p, mr.X).Clear();
                    if (mr.Right < w) new Span<uint>(p + mr.Right, w - mr.Right).Clear();
                    uint* d = p + mr.X;
                    byte* m = mb + (long)(y - my) * mw + (mr.X - mx);
                    int i = 0, len = mr.W;
                    if (Avx2.IsSupported)
                    {
                        for (; i <= len - 32; i += 32)
                        {
                            var mv = Vector256.Load(m + i);
                            if (Avx2.TestC(mv, all255)) continue;
                            byte* dp = (byte*)(d + i);
                            if (Avx2.TestZ(mv, mv))
                            {
                                Vector256.Store(zero, dp);
                                Vector256.Store(zero, dp + 32);
                                Vector256.Store(zero, dp + 64);
                                Vector256.Store(zero, dp + 96);
                                continue;
                            }
                            var lo = mv.GetLower();
                            var hi = mv.GetUpper();
                            Vector256.Store(Px.Scale8(Vector256.Load(dp), lo), dp);
                            Vector256.Store(Px.Scale8(Vector256.Load(dp + 32), Sse2.ShiftRightLogical128BitLane(lo, 8)), dp + 32);
                            Vector256.Store(Px.Scale8(Vector256.Load(dp + 64), hi), dp + 64);
                            Vector256.Store(Px.Scale8(Vector256.Load(dp + 96), Sse2.ShiftRightLogical128BitLane(hi, 8)), dp + 96);
                        }
                    }
                    for (; i < len; i++)
                    {
                        uint a = m[i];
                        if (a == 255) continue;
                        d[i] = a == 0 ? 0u : Px.Scale(d[i], a);
                    }
                }
            }

            if ((long)mr.H * w < 1 << 17) ProcessBand(mr.Y, mr.Bottom);
            else
            {
                int bands = Math.Clamp(mr.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    mr.Y + (int)((long)mr.H * bi / bands),
                    mr.Y + (int)((long)mr.H * (bi + 1) / bands)));
            }
        }
    }

    /// <summary>Erase what the mask covers (canvas "destination-out").</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void MaskOut(Mask mask, int mx, int my)
    {
        var mr = new RectI(mx, my, mask.Width, mask.Height).Intersect(Bounds);
        if (mr.IsEmpty) return;
        _opaque = 0;
        int mw = mask.Width;
        fixed (byte* mbase = mask.Data)
        {
            byte* mb = mbase;
            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void ProcessBand(int y0, int y1)
            {
                var all255 = Vector256.Create((byte)255);
                var zero = Vector256<byte>.Zero;
                for (int y = y0; y < y1; y++)
                {
                    uint* d = Row(y) + mr.X;
                    byte* m = mb + (long)(y - my) * mw + (mr.X - mx);
                    int i = 0, len = mr.W;
                    if (Avx2.IsSupported)
                    {
                        for (; i <= len - 32; i += 32)
                        {
                            var mv = Vector256.Load(m + i);
                            if (Avx2.TestZ(mv, mv)) continue;
                            byte* dp = (byte*)(d + i);
                            if (Avx2.TestC(mv, all255))
                            {
                                Vector256.Store(zero, dp);
                                Vector256.Store(zero, dp + 32);
                                Vector256.Store(zero, dp + 64);
                                Vector256.Store(zero, dp + 96);
                                continue;
                            }
                            var inv = Avx2.Subtract(all255, mv);
                            var lo = inv.GetLower();
                            var hi = inv.GetUpper();
                            Vector256.Store(Px.Scale8(Vector256.Load(dp), lo), dp);
                            Vector256.Store(Px.Scale8(Vector256.Load(dp + 32), Sse2.ShiftRightLogical128BitLane(lo, 8)), dp + 32);
                            Vector256.Store(Px.Scale8(Vector256.Load(dp + 64), hi), dp + 64);
                            Vector256.Store(Px.Scale8(Vector256.Load(dp + 96), Sse2.ShiftRightLogical128BitLane(hi, 8)), dp + 96);
                        }
                    }
                    for (; i < len; i++)
                    {
                        uint a = m[i];
                        if (a == 0) continue;
                        d[i] = a == 255 ? 0u : Px.Scale(d[i], 255 - a);
                    }
                }
            }

            if (mr.Area < 1 << 17) ProcessBand(mr.Y, mr.Bottom);
            else
            {
                int bands = Math.Clamp(mr.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    mr.Y + (int)((long)mr.H * bi / bands),
                    mr.Y + (int)((long)mr.H * (bi + 1) / bands)));
            }
        }
    }

    /// <summary>
    /// Single-pass masked blend of <c>this</c> (filtered) and <paramref name="orig"/> using
    /// <paramref name="sel"/> placed at (<paramref name="mx"/>, <paramref name="my"/>) over
    /// <paramref name="region"/>. Bit-exact to <c>MaskIn + orig.MaskOut + AddFrom</c>.
    /// </summary>
    public void BlendMasked(Surface orig, Mask sel, int mx, int my) => BlendMasked(orig, sel, mx, my, Bounds);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void BlendMasked(Surface orig, Mask sel, int mx, int my, RectI region)
    {
        if (orig.Width != Width || orig.Height != Height) throw new ArgumentException("Size mismatch");
        region = region.Intersect(Bounds);
        if (region.IsEmpty) return;
        _opaque = (_opaque == 1 && orig._opaque == 1) ? 1 : 0;

        var mr = new RectI(mx, my, sel.Width, sel.Height).Intersect(region);
        int mw = sel.Width;

        void CopyRows(int y0, int y1, int x0, int count)
        {
            if (count <= 0 || y1 <= y0) return;
            long bytes = (long)count * 4;
            if (x0 == 0 && count == Width)
            {
                ParallelCopy((byte*)orig.Row(y0), (byte*)Row(y0), (long)(y1 - y0) * bytes);
                return;
            }
            for (int y = y0; y < y1; y++)
                Buffer.MemoryCopy(orig.Row(y) + x0, Row(y) + x0, bytes, bytes);
        }

        if (mr.IsEmpty)
        {
            CopyRows(region.Y, region.Bottom, region.X, region.W);
            return;
        }

        if (mr.Y > region.Y) CopyRows(region.Y, mr.Y, region.X, region.W);
        if (mr.Bottom < region.Bottom) CopyRows(mr.Bottom, region.Bottom, region.X, region.W);

        fixed (byte* mbase = sel.Data)
        {
            byte* mb = mbase;
            int leftW = mr.X - region.X;
            int rightW = region.Right - mr.Right;
            long leftBytes = (long)leftW * 4;
            long rightBytes = (long)rightW * 4;

            [MethodImpl(MethodImplOptions.AggressiveOptimization)]
            void ProcessBand(int y0, int y1)
            {
                var all255 = Vector256.Create((byte)255);
                for (int y = y0; y < y1; y++)
                {
                    uint* dr = Row(y);
                    uint* orow = orig.Row(y);
                    if (leftW > 0) Buffer.MemoryCopy(orow + region.X, dr + region.X, leftBytes, leftBytes);
                    if (rightW > 0) Buffer.MemoryCopy(orow + mr.Right, dr + mr.Right, rightBytes, rightBytes);

                    uint* d = dr + mr.X;
                    uint* o = orow + mr.X;
                    byte* m = mb + (long)(y - my) * mw + (mr.X - mx);
                    int i = 0, len = mr.W;
                    if (Avx2.IsSupported)
                    {
                        for (; i <= len - 32; i += 32)
                        {
                            var mv = Vector256.Load(m + i);
                            if (Avx2.TestC(mv, all255)) continue;
                            byte* dp = (byte*)(d + i);
                            byte* op = (byte*)(o + i);
                            if (Avx2.TestZ(mv, mv))
                            {
                                Vector256.Store(Vector256.Load(op), dp);
                                Vector256.Store(Vector256.Load(op + 32), dp + 32);
                                Vector256.Store(Vector256.Load(op + 64), dp + 64);
                                Vector256.Store(Vector256.Load(op + 96), dp + 96);
                                continue;
                            }
                            var inv = Avx2.Subtract(all255, mv);
                            var mLo = mv.GetLower();
                            var mHi = mv.GetUpper();
                            var iLo = inv.GetLower();
                            var iHi = inv.GetUpper();

                            var f0 = Px.Scale8(Vector256.Load(dp), mLo);
                            var o0 = Px.Scale8(Vector256.Load(op), iLo);
                            Vector256.Store(Avx2.AddSaturate(f0, o0), dp);

                            var f1 = Px.Scale8(Vector256.Load(dp + 32), Sse2.ShiftRightLogical128BitLane(mLo, 8));
                            var o1 = Px.Scale8(Vector256.Load(op + 32), Sse2.ShiftRightLogical128BitLane(iLo, 8));
                            Vector256.Store(Avx2.AddSaturate(f1, o1), dp + 32);

                            var f2 = Px.Scale8(Vector256.Load(dp + 64), mHi);
                            var o2 = Px.Scale8(Vector256.Load(op + 64), iHi);
                            Vector256.Store(Avx2.AddSaturate(f2, o2), dp + 64);

                            var f3 = Px.Scale8(Vector256.Load(dp + 96), Sse2.ShiftRightLogical128BitLane(mHi, 8));
                            var o3 = Px.Scale8(Vector256.Load(op + 96), Sse2.ShiftRightLogical128BitLane(iHi, 8));
                            Vector256.Store(Avx2.AddSaturate(f3, o3), dp + 96);
                        }
                    }
                    for (; i < len; i++)
                    {
                        uint a = m[i];
                        if (a == 255) continue;
                        if (a == 0) { d[i] = o[i]; continue; }
                        uint fs = Px.Scale(d[i], a);
                        uint os = Px.Scale(o[i], 255 - a);
                        uint b0 = Math.Min(255u, (fs & 255u) + (os & 255u));
                        uint b1 = Math.Min(255u, ((fs >> 8) & 255u) + ((os >> 8) & 255u));
                        uint b2 = Math.Min(255u, ((fs >> 16) & 255u) + ((os >> 16) & 255u));
                        uint b3 = Math.Min(255u, (fs >> 24) + (os >> 24));
                        d[i] = b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
                    }
                }
            }

            if ((long)mr.H * region.W < 1 << 17) ProcessBand(mr.Y, mr.Bottom);
            else
            {
                int bands = Math.Clamp(mr.H / 16, 1, Environment.ProcessorCount);
                Parallel.For(0, bands, bi => ProcessBand(
                    mr.Y + (int)((long)mr.H * bi / bands),
                    mr.Y + (int)((long)mr.H * (bi + 1) / bands)));
            }
        }
    }

    /// <summary>Per-pixel saturating add of another surface of the same size (canvas "lighter").</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void AddFrom(Surface other)
    {
        if (other.Width != Width || other.Height != Height) throw new ArgumentException("Size mismatch");
        _opaque = 0;
        long totalBytes = ByteSize;
        byte* dBase = (byte*)_ptr, sBase = (byte*)other._ptr;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static void AddChunk(byte* d, byte* s, int len)
        {
            int i = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                for (; i <= len - 32; i += 32)
                    Vector256.Store(Vector256.AddSaturate(Vector256.Load(d + i), Vector256.Load(s + i)), d + i);
            }
            if (Vector128.IsHardwareAccelerated)
            {
                for (; i <= len - 16; i += 16)
                    Vector128.Store(Vector128.AddSaturate(Vector128.Load(d + i), Vector128.Load(s + i)), d + i);
            }
            for (; i < len; i++) { int v = d[i] + s[i]; d[i] = (byte)(v > 255 ? 255 : v); }
        }

        if (totalBytes < 1 << 19)
        {
            AddChunk(dBase, sBase, (int)totalBytes);
            return;
        }
        int chunks = Math.Clamp((int)(totalBytes >> 18), 1, Environment.ProcessorCount * 2);
        Parallel.For(0, chunks, ci =>
        {
            long s = (totalBytes * ci / chunks) & ~31L;
            long e = ci == chunks - 1 ? totalBytes : (totalBytes * (ci + 1) / chunks) & ~31L;
            if (e > s) AddChunk(dBase + s, sBase + s, (int)(e - s));
        });
    }
}
