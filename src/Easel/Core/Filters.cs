using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace Easel.Core;

public sealed class FilterParam
{
    public required string Id;
    public required string Label;
    public double Min, Max, Step = 1, Value;
    public bool IsCheck;
    public string Unit = "";
}

/// <summary>Parameter values for one filter run. Checkboxes are stored as 0 / 1.</summary>
public sealed class FilterValues : Dictionary<string, double>, IEquatable<FilterValues>
{
    public bool Flag(string id) => this[id] != 0;

    public bool Equals(FilterValues? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Count != other.Count) return false;
        foreach (var kv in this)
            if (!other.TryGetValue(kv.Key, out double v) || v != kv.Value) return false;
        return true;
    }

    public string Signature()
    {
        int n = Count;
        if (n == 0) return "";
        if (n == 1)
        {
            foreach (var kv in this)
                return string.Create(CultureInfo.InvariantCulture, $"{kv.Key}={kv.Value:R}");
        }

        string[] keys = new string[n];
        int idx = 0;
        foreach (var k in Keys) keys[idx++] = k;
        // Insertion sort (typically 2-5 keys) — zero LINQ allocations.
        for (int i = 1; i < n; i++)
        {
            string cur = keys[i];
            int j = i - 1;
            while (j >= 0 && string.CompareOrdinal(keys[j], cur) > 0)
            {
                keys[j + 1] = keys[j];
                j--;
            }
            keys[j + 1] = cur;
        }

        var sb = new StringBuilder(n * 16);
        for (int i = 0; i < n; i++)
        {
            if (i > 0) sb.Append('|');
            string k = keys[i];
            sb.Append(k).Append('=').Append(this[k].ToString("R", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public FilterValues Copy()
    {
        var c = new FilterValues();
        foreach (var kv in this) c[kv.Key] = kv.Value;
        return c;
    }
}

public sealed class FilterDef
{
    public required string Key;
    public required string Title;
    /// <summary>"adjust" (Image › Adjustments) or "filter" (Filter menu).</summary>
    public required string Group;
    public FilterParam[] Params = [];
    /// <summary>The filter spreads pixels, so it should run on a copy grown to cover the document.</summary>
    public bool Expand;
    /// <summary>Optional fast check for neutral/no-op parameter values.</summary>
    public Func<FilterValues, bool>? IsIdentity;
    /// <summary>Returns a new surface; never modifies the source.</summary>
    public required Func<Surface, FilterValues, Surface> Apply;

    public FilterValues Defaults()
    {
        var v = new FilterValues();
        foreach (var p in Params) v[p.Id] = p.Value;
        return v;
    }
}

/// <summary>
/// Pixel adjustments and filters. All work on premultiplied BGRA and run in parallel over coarse
/// row bands with AVX2 SIMD fast paths. Every alpha-preserving filter propagates Surface._opaque.
/// </summary>
public static unsafe class Filters
{
    public static readonly FilterDef[] All = Build();
    public static readonly Dictionary<string, FilterDef> ByKey = All.ToDictionary(f => f.Key);

    private static int RowChunk(int h) => Math.Max(16, h / (Environment.ProcessorCount * 4));

    /* ---------- LUT building blocks ---------- */

    private static byte[] MakeLut(Func<int, double> fn)
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++) lut[i] = (byte)Px.Clamp8(fn(i));
        return lut;
    }

    private static bool IsIdentityLut(byte[] lut)
    {
        for (int i = 0; i < 256; i++)
            if (lut[i] != i) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface LutApply(Surface src, byte[] lr, byte[]? lg = null, byte[]? lb = null)
    {
        lg ??= lr;
        lb ??= lr;
        if (IsIdentityLut(lr) && (ReferenceEquals(lg, lr) || IsIdentityLut(lg)) && (ReferenceEquals(lb, lr) || IsIdentityLut(lb)))
            return src.Clone();

        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        fixed (byte* prFixed = lr, pgFixed = lg, pbFixed = lb)
        {
            byte* pr = prFixed, pg = pgFixed, pb = pbFixed;
            uint* sBase = src.Ptr, dBase = dst.Ptr;

            Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
            {
                if (opaque)
                {
                    for (int y = range.Item1; y < range.Item2; y++)
                    {
                        uint* s = sBase + (long)y * w;
                        uint* d = dBase + (long)y * w;
                        int x = 0;
                        for (; x <= w - 4; x += 4)
                        {
                            uint p0 = s[x], p1 = s[x + 1], p2 = s[x + 2], p3 = s[x + 3];
                            d[x]     = 0xFF000000u | ((uint)pr[(p0 >> 16) & 255] << 16) | ((uint)pg[(p0 >> 8) & 255] << 8) | pb[p0 & 255];
                            d[x + 1] = 0xFF000000u | ((uint)pr[(p1 >> 16) & 255] << 16) | ((uint)pg[(p1 >> 8) & 255] << 8) | pb[p1 & 255];
                            d[x + 2] = 0xFF000000u | ((uint)pr[(p2 >> 16) & 255] << 16) | ((uint)pg[(p2 >> 8) & 255] << 8) | pb[p2 & 255];
                            d[x + 3] = 0xFF000000u | ((uint)pr[(p3 >> 16) & 255] << 16) | ((uint)pg[(p3 >> 8) & 255] << 8) | pb[p3 & 255];
                        }
                        for (; x < w; x++)
                        {
                            uint p = s[x];
                            d[x] = 0xFF000000u | ((uint)pr[(p >> 16) & 255] << 16) | ((uint)pg[(p >> 8) & 255] << 8) | pb[p & 255];
                        }
                    }
                }
                else
                {
                    for (int y = range.Item1; y < range.Item2; y++)
                    {
                        uint* s = sBase + (long)y * w;
                        uint* d = dBase + (long)y * w;
                        for (int x = 0; x < w; x++)
                        {
                            uint p = s[x];
                            uint a = p >> 24;
                            if (a == 255)
                                d[x] = 0xFF000000u | ((uint)pr[(p >> 16) & 255] << 16) | ((uint)pg[(p >> 8) & 255] << 8) | pb[p & 255];
                            else if (a == 0)
                                d[x] = 0;
                            else
                            {
                                Px.Unpack(p, out int r, out int g, out int b, out int al);
                                d[x] = Px.Pack(pr[r], pg[g], pb[b], al);
                            }
                        }
                    }
                }
            });
        }
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    /* ---------- Direct AVX2 Invert & Brightness/Contrast ---------- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface Invert(Surface src)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;
        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool avx2 = Avx2.IsSupported;
            if (opaque)
            {
                var xorMask = Vector256.Create(0x00FFFFFFu);
                for (int y = range.Item1; y < range.Item2; y++)
                {
                    uint* s = sBase + (long)y * w;
                    uint* d = dBase + (long)y * w;
                    int x = 0;
                    if (avx2)
                    {
                        for (; x <= w - 16; x += 16)
                        {
                            Avx.Store(d + x, Avx2.Xor(Avx.LoadVector256(s + x), xorMask));
                            Avx.Store(d + x + 8, Avx2.Xor(Avx.LoadVector256(s + x + 8), xorMask));
                        }
                        for (; x <= w - 8; x += 8)
                            Avx.Store(d + x, Avx2.Xor(Avx.LoadVector256(s + x), xorMask));
                    }
                    for (; x < w; x++) d[x] = s[x] ^ 0x00FFFFFFu;
                }
            }
            else
            {
                // Premultiplied invert: (a, a-r, a-g, a-b) — exact for a==0, a==255, and 0<a<255!
                var shufA = Vector256.Create(
                    (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
                    3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
                var alphaMask = Vector256.Create(0xFF000000u).AsByte();
                for (int y = range.Item1; y < range.Item2; y++)
                {
                    uint* s = sBase + (long)y * w;
                    uint* d = dBase + (long)y * w;
                    int x = 0;
                    if (avx2)
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            var v = Avx.LoadVector256((byte*)(s + x));
                            var aRep = Avx2.Shuffle(v, shufA);
                            var inv = Avx2.Subtract(aRep, v);
                            Avx.Store((byte*)(d + x), Avx2.Or(inv, Avx2.And(v, alphaMask)));
                        }
                    }
                    for (; x < w; x++)
                    {
                        uint p = s[x], a = p >> 24;
                        if (a == 255) d[x] = p ^ 0x00FFFFFFu;
                        else if (a == 0) d[x] = 0;
                        else d[x] = (a << 24) | ((a - ((p >> 16) & 255)) << 16) | ((a - ((p >> 8) & 255)) << 8) | (a - (p & 255));
                    }
                }
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface BrightnessContrast(Surface src, double brightness, double contrast)
    {
        if (brightness == 0 && contrast == 0) return src.Clone();

        double c = contrast * 2.55;
        double f = 259.0 * (c + 255.0) / (255.0 * (259.0 - c));
        double bias = 128.0 * (1.0 - f) + brightness;

        if (!Avx2.IsSupported || !Fma.IsSupported)
            return LutApply(src, MakeLut(v => f * (v - 128.0) + 128.0 + brightness));

        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        byte[]? lutArr = opaque ? null : MakeLut(v => f * (v - 128.0) + 128.0 + brightness);
        float ff = (float)f, fb = (float)bias;
        uint* sBase = src.Ptr, dBase = dst.Ptr;

        fixed (byte* lutFixed = lutArr)
        {
            byte* lut = lutFixed;
            Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
            {
                var vf = Vector256.Create(ff);
                var vBias = Vector256.Create(fb);
                var alphaMask = Vector256.Create(0xFF000000u).AsByte();
                var perm = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);

                for (int y = range.Item1; y < range.Item2; y++)
                {
                    uint* s = sBase + (long)y * w;
                    uint* d = dBase + (long)y * w;
                    int x = 0;
                    for (; x <= w - 8; x += 8)
                    {
                        byte* sb = (byte*)(s + x);
                        if (opaque || Avx2.TestC(Avx.LoadVector256(sb), alphaMask))
                        {
                            var v0 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb)), vf, vBias));
                            var v1 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb + 8)), vf, vBias));
                            var v2 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb + 16)), vf, vBias));
                            var v3 = Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb + 24)), vf, vBias));
                            var packed = Avx2.PermuteVar8x32(Avx2.PackUnsignedSaturate(Avx2.PackSignedSaturate(v0, v1), Avx2.PackSignedSaturate(v2, v3)).AsInt32(), perm).AsByte();
                            Avx.Store((byte*)(d + x), Avx2.Or(packed, alphaMask));
                        }
                        else
                        {
                            for (int k = 0; k < 8; k++)
                            {
                                uint p = s[x + k], a = p >> 24;
                                if (a == 255)
                                    d[x + k] = 0xFF000000u | ((uint)lut[(p >> 16) & 255] << 16) | ((uint)lut[(p >> 8) & 255] << 8) | lut[p & 255];
                                else if (a == 0)
                                    d[x + k] = 0;
                                else
                                {
                                    Px.Unpack(p, out int r, out int g, out int b, out int al);
                                    d[x + k] = Px.Pack(lut[r], lut[g], lut[b], al);
                                }
                            }
                        }
                    }
                    for (; x < w; x++)
                    {
                        uint p = s[x], a = p >> 24;
                        if (a == 255)
                        {
                            int r = Px.Clamp8(f * ((p >> 16) & 255) + bias);
                            int g = Px.Clamp8(f * ((p >> 8) & 255) + bias);
                            int b = Px.Clamp8(f * (p & 255) + bias);
                            d[x] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                        }
                        else if (a == 0) d[x] = 0;
                        else
                        {
                            Px.Unpack(p, out int r, out int g, out int b, out int al);
                            d[x] = Px.Pack(lut![r], lut[g], lut[b], al);
                        }
                    }
                }
            });
        }
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    /* ---------- Hue / Saturation (511-entry Colorize LUT + Branchless AVX2 Tent HSL) ---------- */

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Hue2Rgb(double p, double q, double t)
    {
        if (t < 0) t += 1;
        if (t > 1) t -= 1;
        if (t < 1.0 / 6) return p + (q - p) * 6 * t;
        if (t < 1.0 / 2) return q;
        if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
        return p;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Hsl2Rgb(double h, double s, double l, out double r, out double g, out double b)
    {
        if (s == 0) { r = g = b = l * 255; return; }
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        r = Hue2Rgb(p, q, h + 1.0 / 3) * 255;
        g = Hue2Rgb(p, q, h) * 255;
        b = Hue2Rgb(p, q, h - 1.0 / 3) * 255;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface HueSaturation(Surface src, double hue, double saturation, double lightness, bool colorize)
    {
        double sat = saturation / 100.0;
        double li = lightness / 100.0;

        if (!colorize && hue == 0 && sat == 0 && li == 0)
            return src.Clone();

        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;

        if (colorize)
        {
            // Output RGB depends only on max(r,g,b) + min(r,g,b) in [0..510].
            double ch = ((hue + 360.0) % 360.0) / 360.0;
            double cs = Math.Clamp(0.5 + sat / 2.0, 0.0, 1.0);
            var lut = new uint[511];
            for (int mm = 0; mm <= 510; mm++)
            {
                double l = mm / 510.0;
                l = li > 0 ? l + (1.0 - l) * li : l * (1.0 + li);
                Hsl2Rgb(ch, cs, l, out double rr, out double gg, out double bb);
                lut[mm] = 0xFF000000u | ((uint)Px.Clamp8(rr) << 16) | ((uint)Px.Clamp8(gg) << 8) | (uint)Px.Clamp8(bb);
            }

            fixed (uint* lpFixed = lut)
            {
                uint* lp = lpFixed;
                Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
                {
                    if (opaque)
                    {
                        for (int y = range.Item1; y < range.Item2; y++)
                        {
                            uint* s = sBase + (long)y * w;
                            uint* d = dBase + (long)y * w;
                            for (int x = 0; x < w; x++)
                            {
                                uint p = s[x];
                                int r = (int)((p >> 16) & 255), g = (int)((p >> 8) & 255), b = (int)(p & 255);
                                int mx = r > g ? (r > b ? r : b) : (g > b ? g : b);
                                int mn = r < g ? (r < b ? r : b) : (g < b ? g : b);
                                d[x] = lp[mx + mn];
                            }
                        }
                    }
                    else
                    {
                        for (int y = range.Item1; y < range.Item2; y++)
                        {
                            uint* s = sBase + (long)y * w;
                            uint* d = dBase + (long)y * w;
                            for (int x = 0; x < w; x++)
                            {
                                uint p = s[x], a = p >> 24;
                                if (a == 0) { d[x] = 0; continue; }
                                if (a == 255)
                                {
                                    int r = (int)((p >> 16) & 255), g = (int)((p >> 8) & 255), b = (int)(p & 255);
                                    int mx = r > g ? (r > b ? r : b) : (g > b ? g : b);
                                    int mn = r < g ? (r < b ? r : b) : (g < b ? g : b);
                                    d[x] = lp[mx + mn];
                                }
                                else
                                {
                                    Px.Unpack(p, out int r, out int g, out int b, out int al);
                                    int mx = r > g ? (r > b ? r : b) : (g > b ? g : b);
                                    int mn = r < g ? (r < b ? r : b) : (g < b ? g : b);
                                    uint c = lp[mx + mn];
                                    d[x] = Px.Pack((int)((c >> 16) & 255), (int)((c >> 8) & 255), (int)(c & 255), al);
                                }
                            }
                        }
                    }
                });
            }
            GC.KeepAlive(src);
            GC.KeepAlive(dst);
            return dst;
        }

        // Branchless AVX2 Vector256<float> tent HSL (hue in [0, 6), zero fmod, zero branches).
        float hs6 = (float)(hue / 60.0);
        while (hs6 < 0f) hs6 += 6f;
        while (hs6 >= 6f) hs6 -= 6f;
        float sMul = sat > 0 ? (float)(1.0 - sat) : (float)(1.0 + sat);
        float sAdd = sat > 0 ? (float)sat : 0f;
        float lMul = li > 0 ? (float)(1.0 - li) : (float)(1.0 + li);
        float lAdd = li > 0 ? (float)li : 0f;

        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool simd = Avx2.IsSupported && Fma.IsSupported;
            var maskFF = Vector256.Create(0xFFu);
            var alphaFF = Vector256.Create(0xFF000000u);
            var alphaFFBytes = alphaFF.AsByte();
            var zero = Vector256<float>.Zero;
            var one = Vector256.Create(1f);
            var two = Vector256.Create(2f);
            var three = Vector256.Create(3f);
            var four = Vector256.Create(4f);
            var six = Vector256.Create(6f);
            var half = Vector256.Create(0.5f);
            var v255 = Vector256.Create(255f);
            var v510 = Vector256.Create(510f);
            var vInv510 = Vector256.Create(1f / 510f);
            var eps = Vector256.Create(1e-10f);
            var absMask = Vector256.Create(0x7FFFFFFF).AsSingle();
            var vHs6 = Vector256.Create(hs6);
            var vSMul = Vector256.Create(sMul);
            var vSAdd = Vector256.Create(sAdd);
            var vLMul = Vector256.Create(lMul);
            var vLAdd = Vector256.Create(lAdd);
            var iZero = Vector256<int>.Zero;
            var i255 = Vector256.Create(255);
            var negOne = Vector256.Create(-1f);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                int x = 0;

                if (simd && opaque)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        var px = Avx.LoadVector256(s + x);
                        var b = Avx.ConvertToVector256Single(Avx2.And(px, maskFF).AsInt32());
                        var g = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 8), maskFF).AsInt32());
                        var r = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 16), maskFF).AsInt32());

                        var mx = Avx.Max(r, Avx.Max(g, b));
                        var mn = Avx.Min(r, Avx.Min(g, b));
                        var diff = Avx.Subtract(mx, mn);
                        var sum = Avx.Add(mx, mn);
                        var l = Avx.Multiply(sum, vInv510);

                        var hasC = Avx.CompareGreaterThan(diff, zero);
                        var denom = Avx.Max(Avx.Min(sum, Avx.Subtract(v510, sum)), eps);
                        var satV = Avx.And(hasC, Avx.Divide(diff, denom));

                        var invD = Avx.Divide(one, Avx.Max(diff, eps));
                        var hB = Fma.MultiplyAdd(Avx.Subtract(r, g), invD, four);
                        var hG = Fma.MultiplyAdd(Avx.Subtract(b, r), invD, two);
                        var hR = Fma.MultiplyAdd(Avx.Subtract(g, b), invD, Avx.And(Avx.CompareLessThan(g, b), six));

                        var isR = Avx.CompareEqual(mx, r);
                        var isG = Avx.CompareEqual(mx, g);
                        var h6 = Avx.BlendVariable(Avx.BlendVariable(hB, hG, isG), hR, isR);
                        h6 = Avx.And(hasC, h6);

                        h6 = Avx.Add(h6, vHs6);
                        h6 = Avx.Subtract(h6, Avx.And(Avx.CompareGreaterThanOrEqual(h6, six), six));

                        satV = Fma.MultiplyAdd(satV, vSMul, vSAdd);
                        l = Fma.MultiplyAdd(l, vLMul, vLAdd);

                        var abs2l = Avx.And(Fma.MultiplyAdd(two, l, negOne), absMask);
                        var c = Avx.Multiply(Avx.Subtract(one, abs2l), satV);
                        var m = Fma.MultiplyAddNegated(half, c, l);
                        var c255 = Avx.Multiply(c, v255);
                        var m255 = Avx.Multiply(m, v255);

                        var tr = Avx.Min(Avx.Max(Avx.Subtract(Avx.And(Avx.Subtract(h6, three), absMask), one), zero), one);
                        var tg = Avx.Min(Avx.Max(Avx.Subtract(two, Avx.And(Avx.Subtract(h6, two), absMask)), zero), one);
                        var tb = Avx.Min(Avx.Max(Avx.Subtract(two, Avx.And(Avx.Subtract(h6, four), absMask)), zero), one);

                        var ri = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(c255, tr, m255)), iZero), i255);
                        var gi = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(c255, tg, m255)), iZero), i255);
                        var bi = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(c255, tb, m255)), iZero), i255);

                        var outPx = Avx2.Or(alphaFF, Avx2.Or(Avx2.ShiftLeftLogical(ri.AsUInt32(), 16),
                                    Avx2.Or(Avx2.ShiftLeftLogical(gi.AsUInt32(), 8), bi.AsUInt32())));
                        Avx.Store(d + x, outPx);
                    }
                }
                else if (simd)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        var px = Avx.LoadVector256(s + x);
                        if (Avx2.TestC(px.AsByte(), alphaFFBytes))
                        {
                            var b = Avx.ConvertToVector256Single(Avx2.And(px, maskFF).AsInt32());
                            var g = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 8), maskFF).AsInt32());
                            var r = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 16), maskFF).AsInt32());

                            var mx = Avx.Max(r, Avx.Max(g, b));
                            var mn = Avx.Min(r, Avx.Min(g, b));
                            var diff = Avx.Subtract(mx, mn);
                            var sum = Avx.Add(mx, mn);
                            var l = Avx.Multiply(sum, vInv510);

                            var hasC = Avx.CompareGreaterThan(diff, zero);
                            var denom = Avx.Max(Avx.Min(sum, Avx.Subtract(v510, sum)), eps);
                            var satV = Avx.And(hasC, Avx.Divide(diff, denom));

                            var invD = Avx.Divide(one, Avx.Max(diff, eps));
                            var hB = Fma.MultiplyAdd(Avx.Subtract(r, g), invD, four);
                            var hG = Fma.MultiplyAdd(Avx.Subtract(b, r), invD, two);
                            var hR = Fma.MultiplyAdd(Avx.Subtract(g, b), invD, Avx.And(Avx.CompareLessThan(g, b), six));

                            var isR = Avx.CompareEqual(mx, r);
                            var isG = Avx.CompareEqual(mx, g);
                            var h6 = Avx.BlendVariable(Avx.BlendVariable(hB, hG, isG), hR, isR);
                            h6 = Avx.And(hasC, h6);

                            h6 = Avx.Add(h6, vHs6);
                            h6 = Avx.Subtract(h6, Avx.And(Avx.CompareGreaterThanOrEqual(h6, six), six));

                            satV = Fma.MultiplyAdd(satV, vSMul, vSAdd);
                            l = Fma.MultiplyAdd(l, vLMul, vLAdd);

                            var abs2l = Avx.And(Fma.MultiplyAdd(two, l, negOne), absMask);
                            var c = Avx.Multiply(Avx.Subtract(one, abs2l), satV);
                            var m = Fma.MultiplyAddNegated(half, c, l);
                            var c255 = Avx.Multiply(c, v255);
                            var m255 = Avx.Multiply(m, v255);

                            var tr = Avx.Min(Avx.Max(Avx.Subtract(Avx.And(Avx.Subtract(h6, three), absMask), one), zero), one);
                            var tg = Avx.Min(Avx.Max(Avx.Subtract(two, Avx.And(Avx.Subtract(h6, two), absMask)), zero), one);
                            var tb = Avx.Min(Avx.Max(Avx.Subtract(two, Avx.And(Avx.Subtract(h6, four), absMask)), zero), one);

                            var ri = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(c255, tr, m255)), iZero), i255);
                            var gi = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(c255, tg, m255)), iZero), i255);
                            var bi = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(c255, tb, m255)), iZero), i255);

                            var outPx = Avx2.Or(alphaFF, Avx2.Or(Avx2.ShiftLeftLogical(ri.AsUInt32(), 16),
                                        Avx2.Or(Avx2.ShiftLeftLogical(gi.AsUInt32(), 8), bi.AsUInt32())));
                            Avx.Store(d + x, outPx);
                        }
                        else
                        {
                            for (int k = 0; k < 8; k++)
                                d[x + k] = HueSatScalar(s[x + k], hs6, sMul, sAdd, lMul, lAdd);
                        }
                    }
                }

                for (; x < w; x++)
                    d[x] = HueSatScalar(s[x], hs6, sMul, sAdd, lMul, lAdd);
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint HueSatScalar(uint p, float hs6, float sMul, float sAdd, float lMul, float lAdd)
    {
        if (p < 0x01000000u) return 0;
        Px.Unpack(p, out int ri, out int gi, out int bi, out int a);
        float r = ri, g = gi, b = bi;
        float mx = MathF.Max(r, MathF.Max(g, b));
        float mn = MathF.Min(r, MathF.Min(g, b));
        float d = mx - mn;
        float sum = mx + mn;
        float l = sum * (1f / 510f);
        float s = 0f, h6 = 0f;
        if (d > 0f)
        {
            float denom = MathF.Min(sum, 510f - sum);
            s = d / denom;
            if (mx == r) h6 = (g - b) / d + (g < b ? 6f : 0f);
            else if (mx == g) h6 = (b - r) / d + 2f;
            else h6 = (r - g) / d + 4f;
        }
        h6 += hs6;
        if (h6 >= 6f) h6 -= 6f;
        s = s * sMul + sAdd;
        l = l * lMul + lAdd;

        float c = (1f - MathF.Abs(2f * l - 1f)) * s;
        float m = l - 0.5f * c;
        float c255 = c * 255f, m255 = m * 255f;
        float tr = Math.Clamp(MathF.Abs(h6 - 3f) - 1f, 0f, 1f);
        float tg = Math.Clamp(2f - MathF.Abs(h6 - 2f), 0f, 1f);
        float tb = Math.Clamp(2f - MathF.Abs(h6 - 4f), 0f, 1f);

        int or = Px.Clamp8((int)MathF.Round(c255 * tr + m255));
        int og = Px.Clamp8((int)MathF.Round(c255 * tg + m255));
        int ob = Px.Clamp8((int)MathF.Round(c255 * tb + m255));
        return Px.Pack(or, og, ob, a);
    }

    /* ---------- Premultiplied Fixed-Point AVX2: Desaturate, Sepia, Threshold, Vibrance ---------- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface Desaturate(Surface src)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;
        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool avx2 = Avx2.IsSupported;
            // Sum of weights: 3736 + 19234 + 9798 = 32768 (Q15 exact; works directly on premul!).
            var weights = Vector256.Create(
                (short)3736, 19234, 9798, 0, 3736, 19234, 9798, 0,
                3736, 19234, 9798, 0, 3736, 19234, 9798, 0);
            var vRound = Vector256.Create(16384);
            var alphaMask = Vector256.Create(0xFF000000u);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                int x = 0;
                if (avx2)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        var px = Avx.LoadVector256(s + x);
                        var w0 = Avx2.ConvertToVector256Int16((byte*)(s + x));
                        var w1 = Avx2.ConvertToVector256Int16((byte*)(s + x + 4));
                        var m0 = Avx2.MultiplyAddAdjacent(w0, weights);
                        var m1 = Avx2.MultiplyAddAdjacent(w1, weights);
                        var sum = Avx2.Permute4x64(Avx2.HorizontalAdd(m0, m1).AsInt64(), 0xD8).AsInt32();
                        var luma = Avx2.ShiftRightLogical(Avx2.Add(sum, vRound).AsUInt32(), 15);
                        var rgb = Avx2.Or(luma, Avx2.Or(Avx2.ShiftLeftLogical(luma, 8), Avx2.ShiftLeftLogical(luma, 16)));
                        Avx.Store(d + x, Avx2.Or(Avx2.And(px, alphaMask), rgb));
                    }
                }
                for (; x < w; x++)
                {
                    uint p = s[x];
                    uint luma = ((p & 255) * 3736u + ((p >> 8) & 255) * 19234u + ((p >> 16) & 255) * 9798u + 16384u) >> 15;
                    d[x] = (p & 0xFF000000u) | (luma << 16) | (luma << 8) | luma;
                }
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface Sepia(Surface src)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;
        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool avx2 = Avx2.IsSupported;
            // Q14 linear matrix applied directly to premultiplied channels, clamped to [0, a].
            var wR = Vector256.Create((short)3097, 12599, 6439, 0, 3097, 12599, 6439, 0, 3097, 12599, 6439, 0, 3097, 12599, 6439, 0);
            var wG = Vector256.Create((short)2753, 11239, 5718, 0, 2753, 11239, 5718, 0, 2753, 11239, 5718, 0, 2753, 11239, 5718, 0);
            var wB = Vector256.Create((short)2146, 8749, 4456, 0, 2146, 8749, 4456, 0, 2146, 8749, 4456, 0, 2146, 8749, 4456, 0);
            var vRound = Vector256.Create(8192);
            var alphaMask = Vector256.Create(0xFF000000u);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                int x = 0;
                if (avx2)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        var px = Avx.LoadVector256(s + x);
                        var alpha = Avx2.ShiftRightLogical(px, 24).AsInt32();
                        var p0 = Avx2.ConvertToVector256Int16((byte*)(s + x));
                        var p1 = Avx2.ConvertToVector256Int16((byte*)(s + x + 4));

                        var r = Avx2.Min(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, wR), Avx2.MultiplyAddAdjacent(p1, wR)).AsInt64(), 0xD8).AsInt32(), vRound), 14), alpha).AsUInt32();
                        var g = Avx2.Min(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, wG), Avx2.MultiplyAddAdjacent(p1, wG)).AsInt64(), 0xD8).AsInt32(), vRound), 14), alpha).AsUInt32();
                        var b = Avx2.Min(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, wB), Avx2.MultiplyAddAdjacent(p1, wB)).AsInt64(), 0xD8).AsInt32(), vRound), 14), alpha).AsUInt32();

                        Avx.Store(d + x, Avx2.Or(Avx2.And(px, alphaMask), Avx2.Or(Avx2.ShiftLeftLogical(r, 16), Avx2.Or(Avx2.ShiftLeftLogical(g, 8), b))));
                    }
                }
                for (; x < w; x++)
                {
                    uint p = s[x];
                    uint a = p >> 24, r0 = (p >> 16) & 255, g0 = (p >> 8) & 255, b0 = p & 255;
                    uint r = Math.Min(a, (r0 * 6439u + g0 * 12599u + b0 * 3097u + 8192u) >> 14);
                    uint g = Math.Min(a, (r0 * 5718u + g0 * 11239u + b0 * 2753u + 8192u) >> 14);
                    uint b = Math.Min(a, (r0 * 4456u + g0 * 8749u + b0 * 2146u + 8192u) >> 14);
                    d[x] = (a << 24) | (r << 16) | (g << 8) | b;
                }
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface Threshold(Surface src, double level)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        // Exact premultiplied inequality: (1868*b + 9617*g + 4899*r) * 255 >= a * round(level * 16384).
        int levelQ14 = (int)Math.Round(level * 16384.0);
        uint* sBase = src.Ptr, dBase = dst.Ptr;

        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool avx2 = Avx2.IsSupported;
            var weights = Vector256.Create(
                (short)1868, 9617, 4899, 0, 1868, 9617, 4899, 0,
                1868, 9617, 4899, 0, 1868, 9617, 4899, 0);
            var v255 = Vector256.Create(255);
            var vLevelQ14 = Vector256.Create(levelQ14);
            var vNeg1 = Vector256.Create(-1);
            var alphaMask = Vector256.Create(0xFF000000u);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                int x = 0;
                if (avx2)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        var px = Avx.LoadVector256(s + x);
                        var alpha = Avx2.ShiftRightLogical(px, 24);
                        var p0 = Avx2.ConvertToVector256Int16((byte*)(s + x));
                        var p1 = Avx2.ConvertToVector256Int16((byte*)(s + x + 4));
                        var luma = Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, weights), Avx2.MultiplyAddAdjacent(p1, weights)).AsInt64(), 0xD8).AsInt32();
                        var lhs = Avx2.MultiplyLow(luma, v255);
                        var rhs = Avx2.MultiplyLow(alpha.AsInt32(), vLevelQ14);
                        var ge = Avx2.CompareGreaterThan(Avx2.Subtract(lhs, rhs), vNeg1).AsUInt32();
                        var aRgb = Avx2.Or(alpha, Avx2.Or(Avx2.ShiftLeftLogical(alpha, 8), Avx2.ShiftLeftLogical(alpha, 16)));
                        Avx.Store(d + x, Avx2.Or(Avx2.And(px, alphaMask), Avx2.And(aRgb, ge)));
                    }
                }
                for (; x < w; x++)
                {
                    uint p = s[x];
                    uint a = p >> 24;
                    if (a == 0) { d[x] = 0; continue; }
                    int lhs = (int)((p & 255) * 1868u + ((p >> 8) & 255) * 9617u + ((p >> 16) & 255) * 4899u) * 255;
                    int rhs = (int)a * levelQ14;
                    d[x] = lhs >= rhs ? (a << 24) | (a << 16) | (a << 8) | a : (a << 24);
                }
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface Vibrance(Surface src, double amount)
    {
        double amt = amount / 100.0;
        if (amt == 0) return src.Clone();

        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;

        if (amt < 0)
        {
            // Negative vibrance is a constant linear 3x3 matrix with non-negative weights summing to 1 -> exact premul AVX2!
            short qOff = (short)Math.Round((-amt / 3.0) * 16384.0);
            short qDiag = (short)(16384 - 2 * qOff);

            Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
            {
                bool avx2 = Avx2.IsSupported;
                var wR = Vector256.Create(qOff, qOff, qDiag, (short)0, qOff, qOff, qDiag, 0, qOff, qOff, qDiag, 0, qOff, qOff, qDiag, 0);
                var wG = Vector256.Create(qOff, qDiag, qOff, (short)0, qOff, qDiag, qOff, 0, qOff, qDiag, qOff, 0, qOff, qDiag, qOff, 0);
                var wB = Vector256.Create(qDiag, qOff, qOff, (short)0, qDiag, qOff, qOff, 0, qDiag, qOff, qOff, 0, qDiag, qOff, qOff, 0);
                var vRound = Vector256.Create(8192);
                var alphaMask = Vector256.Create(0xFF000000u);

                for (int y = range.Item1; y < range.Item2; y++)
                {
                    uint* s = sBase + (long)y * w;
                    uint* d = dBase + (long)y * w;
                    int x = 0;
                    if (avx2)
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            var px = Avx.LoadVector256(s + x);
                            var alpha = Avx2.ShiftRightLogical(px, 24).AsInt32();
                            var p0 = Avx2.ConvertToVector256Int16((byte*)(s + x));
                            var p1 = Avx2.ConvertToVector256Int16((byte*)(s + x + 4));

                            var r = Avx2.Min(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, wR), Avx2.MultiplyAddAdjacent(p1, wR)).AsInt64(), 0xD8).AsInt32(), vRound), 14), alpha).AsUInt32();
                            var g = Avx2.Min(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, wG), Avx2.MultiplyAddAdjacent(p1, wG)).AsInt64(), 0xD8).AsInt32(), vRound), 14), alpha).AsUInt32();
                            var b = Avx2.Min(Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Permute4x64(Avx2.HorizontalAdd(Avx2.MultiplyAddAdjacent(p0, wB), Avx2.MultiplyAddAdjacent(p1, wB)).AsInt64(), 0xD8).AsInt32(), vRound), 14), alpha).AsUInt32();

                            Avx.Store(d + x, Avx2.Or(Avx2.And(px, alphaMask), Avx2.Or(Avx2.ShiftLeftLogical(r, 16), Avx2.Or(Avx2.ShiftLeftLogical(g, 8), b))));
                        }
                    }
                    for (; x < w; x++)
                    {
                        uint p = s[x];
                        uint a = p >> 24, r0 = (p >> 16) & 255, g0 = (p >> 8) & 255, b0 = p & 255;
                        uint r = Math.Min(a, (r0 * (uint)qDiag + (g0 + b0) * (uint)qOff + 8192u) >> 14);
                        uint g = Math.Min(a, (g0 * (uint)qDiag + (r0 + b0) * (uint)qOff + 8192u) >> 14);
                        uint b = Math.Min(a, (b0 * (uint)qDiag + (r0 + g0) * (uint)qOff + 8192u) >> 14);
                        d[x] = (a << 24) | (r << 16) | (g << 8) | b;
                    }
                }
            });
            GC.KeepAlive(src);
            GC.KeepAlive(dst);
            return dst;
        }

        // Positive vibrance: AVX2 Vector256<float> FMA + opaque fast path.
        float amt15 = (float)(amt * 1.5);
        float slope = -amt15 / 255f;
        float intercept = 1f + amt15;

        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool simd = Avx2.IsSupported && Fma.IsSupported;
            var maskFF = Vector256.Create(0xFFu);
            var alphaFF = Vector256.Create(0xFF000000u);
            var alphaFFBytes = alphaFF.AsByte();
            var vThird = Vector256.Create(1f / 3f);
            var vSlope = Vector256.Create(slope);
            var vIntercept = Vector256.Create(intercept);
            var iZero = Vector256<int>.Zero;
            var i255 = Vector256.Create(255);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                int x = 0;
                if (simd)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        var px = Avx.LoadVector256(s + x);
                        if (opaque || Avx2.TestC(px.AsByte(), alphaFFBytes))
                        {
                            var b = Avx.ConvertToVector256Single(Avx2.And(px, maskFF).AsInt32());
                            var g = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 8), maskFF).AsInt32());
                            var r = Avx.ConvertToVector256Single(Avx2.And(Avx2.ShiftRightLogical(px, 16), maskFF).AsInt32());
                            var mx = Avx.Max(r, Avx.Max(g, b));
                            var mn = Avx.Min(r, Avx.Min(g, b));
                            var avg = Avx.Multiply(Avx.Add(r, Avx.Add(g, b)), vThird);
                            var scale = Fma.MultiplyAdd(Avx.Subtract(mx, mn), vSlope, vIntercept);
                            var ri = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.Subtract(r, avg), scale, avg)), iZero), i255);
                            var gi = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.Subtract(g, avg), scale, avg)), iZero), i255);
                            var bi = Avx2.Min(Avx2.Max(Avx.ConvertToVector256Int32(Fma.MultiplyAdd(Avx.Subtract(b, avg), scale, avg)), iZero), i255);
                            Avx.Store(d + x, Avx2.Or(alphaFF, Avx2.Or(Avx2.ShiftLeftLogical(ri.AsUInt32(), 16), Avx2.Or(Avx2.ShiftLeftLogical(gi.AsUInt32(), 8), bi.AsUInt32()))));
                        }
                        else
                        {
                            for (int k = 0; k < 8; k++)
                                d[x + k] = VibrancePosScalar(s[x + k], slope, intercept);
                        }
                    }
                }
                for (; x < w; x++)
                    d[x] = VibrancePosScalar(s[x], slope, intercept);
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VibrancePosScalar(uint p, float slope, float intercept)
    {
        if (p < 0x01000000u) return 0;
        Px.Unpack(p, out int r, out int g, out int b, out int a);
        int mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
        float avg = (r + g + b) * (1f / 3f);
        float sc = (mx - mn) * slope + intercept;
        return Px.Pack(
            Px.Clamp8((int)MathF.Round(avg + (r - avg) * sc)),
            Px.Clamp8((int)MathF.Round(avg + (g - avg) * sc)),
            Px.Clamp8((int)MathF.Round(avg + (b - avg) * sc)), a);
    }

    /* ---------- Add Noise: 8-lane AVX2 xorshift32 + vpmulhrsw + vpaddw/vpackuswb ---------- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface AddNoise(Surface src, double amount, bool mono)
    {
        double amt = amount * 2.55 * 2.0;
        short halfScale = (short)Math.Clamp(Math.Round(amt * 0.5), 0, 32767);
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        uint seedBase = (uint)Environment.TickCount ^ 0x9E3779B9u;
        uint* sBase = src.Ptr, dBase = dst.Ptr;

        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool avx2 = Avx2.IsSupported;
            var vScale = Vector256.Create(halfScale);
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            var clearAlpha16 = Vector256.Create(
                (short)-1, -1, -1, 0, -1, -1, -1, 0,
                -1, -1, -1, 0, -1, -1, -1, 0);
            // Mono shuffle: replicates 16-bit noise lane i into B, G, R and zeroes A (high bit set -> 0).
            var shufMonoLo = Vector256.Create(
                (byte)0, 1, 0, 1, 0, 1, 0x80, 0x80,
                2, 3, 2, 3, 2, 3, 0x80, 0x80,
                4, 5, 4, 5, 4, 5, 0x80, 0x80,
                6, 7, 6, 7, 6, 7, 0x80, 0x80);
            var shufMonoHi = Vector256.Create(
                (byte)8, 9, 8, 9, 8, 9, 0x80, 0x80,
                10, 11, 10, 11, 10, 11, 0x80, 0x80,
                12, 13, 12, 13, 12, 13, 0x80, 0x80,
                14, 15, 14, 15, 14, 15, 0x80, 0x80);
            short* ns = stackalloc short[8];
            short* n0s = stackalloc short[16];
            short* n1s = stackalloc short[16];

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                uint baseRng = ((uint)y * 2654435761u) ^ seedBase;
                if (baseRng == 0) baseRng = 1;

                int x = 0;
                if (avx2)
                {
                    var state = Vector256.Create(
                        baseRng ^ 0x13579BDFu, baseRng ^ 0x2468ACE1u, baseRng ^ 0x369CF25Bu, baseRng ^ 0x48BF17D3u,
                        baseRng ^ 0x5AD24967u, baseRng ^ 0x6CE57B1Fu, baseRng ^ 0x7DF8AC35u, baseRng ^ 0x8E1BD499u);
                    // Ensure no lane is zero.
                    state = Avx2.Or(state, Vector256.Create(1u));

                    if (mono && opaque)
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 13));
                            state = Avx2.Xor(state, Avx2.ShiftRightLogical(state, 17));
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 5));

                            byte* sb = (byte*)(s + x);
                            var n16 = Avx2.MultiplyHighRoundScale(state.AsInt16(), vScale);
                            var nLow = Avx2.Permute2x128(n16, n16, 0x00).AsByte();
                            var nLo = Avx2.Shuffle(nLow, shufMonoLo).AsInt16();
                            var nHi = Avx2.Shuffle(nLow, shufMonoHi).AsInt16();

                            var p0 = Avx2.Add(Avx2.ConvertToVector256Int16(sb), nLo);
                            var p1 = Avx2.Add(Avx2.ConvertToVector256Int16(sb + 16), nHi);
                            var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p0, p1).AsInt64(), 0xD8).AsByte();
                            Avx.Store((byte*)(d + x), Avx2.Or(packed, alphaMask));
                        }
                    }
                    else if (mono)
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 13));
                            state = Avx2.Xor(state, Avx2.ShiftRightLogical(state, 17));
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 5));

                            byte* sb = (byte*)(s + x);
                            var n16 = Avx2.MultiplyHighRoundScale(state.AsInt16(), vScale);
                            if (Avx2.TestC(Avx.LoadVector256(sb), alphaMask))
                            {
                                var nLow = Avx2.Permute2x128(n16, n16, 0x00).AsByte();
                                var nLo = Avx2.Shuffle(nLow, shufMonoLo).AsInt16();
                                var nHi = Avx2.Shuffle(nLow, shufMonoHi).AsInt16();

                                var p0 = Avx2.Add(Avx2.ConvertToVector256Int16(sb), nLo);
                                var p1 = Avx2.Add(Avx2.ConvertToVector256Int16(sb + 16), nHi);
                                var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p0, p1).AsInt64(), 0xD8).AsByte();
                                Avx.Store((byte*)(d + x), Avx2.Or(packed, alphaMask));
                            }
                            else
                            {
                                Sse2.Store(ns, n16.GetLower());
                                for (int k = 0; k < 8; k++)
                                {
                                    uint p = s[x + k];
                                    if (p < 0x01000000u) { d[x + k] = 0; continue; }
                                    Px.Unpack(p, out int r, out int g, out int b, out int a);
                                    int n = ns[k];
                                    d[x + k] = Px.Pack(Px.Clamp8(r + n), Px.Clamp8(g + n), Px.Clamp8(b + n), a);
                                }
                            }
                        }
                    }
                    else if (opaque)
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 13));
                            state = Avx2.Xor(state, Avx2.ShiftRightLogical(state, 17));
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 5));
                            var r0 = state;
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 13));
                            state = Avx2.Xor(state, Avx2.ShiftRightLogical(state, 17));
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 5));
                            var r1 = state;

                            byte* sb = (byte*)(s + x);
                            var n0 = Avx2.And(Avx2.MultiplyHighRoundScale(r0.AsInt16(), vScale), clearAlpha16);
                            var n1 = Avx2.And(Avx2.MultiplyHighRoundScale(r1.AsInt16(), vScale), clearAlpha16);
                            var p0 = Avx2.Add(Avx2.ConvertToVector256Int16(sb), n0);
                            var p1 = Avx2.Add(Avx2.ConvertToVector256Int16(sb + 16), n1);
                            var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p0, p1).AsInt64(), 0xD8).AsByte();
                            Avx.Store((byte*)(d + x), Avx2.Or(packed, alphaMask));
                        }
                    }
                    else
                    {
                        for (; x <= w - 8; x += 8)
                        {
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 13));
                            state = Avx2.Xor(state, Avx2.ShiftRightLogical(state, 17));
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 5));
                            var r0 = state;
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 13));
                            state = Avx2.Xor(state, Avx2.ShiftRightLogical(state, 17));
                            state = Avx2.Xor(state, Avx2.ShiftLeftLogical(state, 5));
                            var r1 = state;

                            byte* sb = (byte*)(s + x);
                            if (Avx2.TestC(Avx.LoadVector256(sb), alphaMask))
                            {
                                var n0 = Avx2.And(Avx2.MultiplyHighRoundScale(r0.AsInt16(), vScale), clearAlpha16);
                                var n1 = Avx2.And(Avx2.MultiplyHighRoundScale(r1.AsInt16(), vScale), clearAlpha16);
                                var p0 = Avx2.Add(Avx2.ConvertToVector256Int16(sb), n0);
                                var p1 = Avx2.Add(Avx2.ConvertToVector256Int16(sb + 16), n1);
                                var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p0, p1).AsInt64(), 0xD8).AsByte();
                                Avx.Store((byte*)(d + x), Avx2.Or(packed, alphaMask));
                            }
                            else
                            {
                                Avx.Store(n0s, Avx2.MultiplyHighRoundScale(r0.AsInt16(), vScale));
                                Avx.Store(n1s, Avx2.MultiplyHighRoundScale(r1.AsInt16(), vScale));
                                for (int k = 0; k < 8; k++)
                                {
                                    uint p = s[x + k];
                                    if (p < 0x01000000u) { d[x + k] = 0; continue; }
                                    Px.Unpack(p, out int r, out int g, out int b, out int a);
                                    short* np = k < 4 ? n0s + k * 4 : n1s + (k - 4) * 4;
                                    d[x + k] = Px.Pack(Px.Clamp8(r + np[2]), Px.Clamp8(g + np[1]), Px.Clamp8(b + np[0]), a);
                                }
                            }
                        }
                    }
                }

                // Scalar tail.
                uint rng = baseRng;
                for (; x < w; x++)
                {
                    uint p = s[x];
                    if (p < 0x01000000u) { d[x] = 0; continue; }
                    Px.Unpack(p, out int r, out int g, out int b, out int a);
                    if (mono)
                    {
                        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                        int n = (((short)rng * halfScale) + 16384) >> 15;
                        d[x] = Px.Pack(Px.Clamp8(r + n), Px.Clamp8(g + n), Px.Clamp8(b + n), a);
                    }
                    else
                    {
                        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                        int nb = (((short)rng * halfScale) + 16384) >> 15;
                        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                        int ng = (((short)rng * halfScale) + 16384) >> 15;
                        rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                        int nr = (((short)rng * halfScale) + 16384) >> 15;
                        d[x] = Px.Pack(Px.Clamp8(r + nr), Px.Clamp8(g + ng), Px.Clamp8(b + nb), a);
                    }
                }
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    /* ---------- Unsharp Mask (fused <= 2.5; in-place AVX2 FMA > 2.5) ---------- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static Surface UnsharpMask(Surface src, double amount, double radius, double threshold, CancellationToken ct = default)
    {
        if (amount == 0 || !(radius >= 0.1)) return src.Clone();
        if (radius <= 2.5) return Blur.GaussianUnsharp(src, radius, amount, threshold, ct);

        // Reuse blurred surface in-place as dst (eliminates 48 MB POH Surface allocation!).
        var blurred = Blur.Gaussian(src, radius, ct);
        ct.ThrowIfCancellationRequested();
        bool opaque = src.IsOpaque(true);
        if (opaque) blurred.MarkOpaque(true);

        int w = src.Width, h = src.Height;
        float kAmt = (float)(amount / 100.0);
        float threshF = (float)threshold;
        bool hasThresh = threshold > 0;
        uint* sBase = src.Ptr, bBase = blurred.Ptr;

        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), new ParallelOptions { CancellationToken = ct }, range =>
        {
            bool simd = Avx2.IsSupported && Fma.IsSupported;
            var vk = Vector256.Create(kAmt);
            var vThresh = Vector256.Create(threshF);
            var absMask = Vector256.Create(0x7FFFFFFF).AsSingle();
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            var perm = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* bl = bBase + (long)y * w;
                int x = 0;

                if (simd)
                {
                    for (; x <= w - 8; x += 8)
                    {
                        byte* sb = (byte*)(s + x);
                        byte* bb = (byte*)(bl + x);
                        if (opaque || Avx2.TestC(Avx2.And(Avx.LoadVector256(sb), Avx.LoadVector256(bb)), alphaMask))
                        {
                            var s0 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb));
                            var s1 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb + 8));
                            var s2 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb + 16));
                            var s3 = Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sb + 24));

                            var d0 = Avx.Subtract(s0, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(bb)));
                            var d1 = Avx.Subtract(s1, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(bb + 8)));
                            var d2 = Avx.Subtract(s2, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(bb + 16)));
                            var d3 = Avx.Subtract(s3, Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(bb + 24)));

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
                            Avx.Store(bb, Avx2.Or(packed, alphaMask));
                        }
                        else
                        {
                            for (int k = 0; k < 8; k++)
                                bl[x + k] = UnsharpScalar(s[x + k], bl[x + k], kAmt, threshF);
                        }
                    }
                }
                for (; x < w; x++)
                    bl[x] = UnsharpScalar(s[x], bl[x], kAmt, threshF);
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(blurred);
        return blurred;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint UnsharpScalar(uint sp, uint blp, float kAmt, float threshold)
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

    /* ---------- Pixelate (row-major L1 accumulator + exact reciprocal + row copy) ---------- */

    private static Surface Pixelate(Surface src, int size) => Pixelate(src, size, 0, 0);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static Surface Pixelate(Surface src, int size, int ox, int oy)
    {
        int s = Math.Max(1, size);
        if (s <= 1) return src.Clone();

        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        int firstW = s - (((ox % s) + s) % s);
        int firstH = s - (((oy % s) + s) % s);
        int cellCols = 1 + (Math.Max(0, w - firstW) + s - 1) / s;
        int cellRows = 1 + (Math.Max(0, h - firstH) + s - 1) / s;

        uint* sBase = src.Ptr, dBase = dst.Ptr;
        long rowBytes = (long)w * sizeof(uint);

        Parallel.For(0, cellRows,
            () => ArrayPool<uint>.Shared.Rent(cellCols * 4),
            (cy, _, accArr) =>
            {
                int by = cy == 0 ? 0 : firstH + (cy - 1) * s;
                int ey = cy == 0 ? Math.Min(firstH, h) : Math.Min(by + s, h);
                int cellH = ey - by;

                fixed (uint* acc = accArr)
                {
                    new Span<uint>(acc, cellCols * 4).Clear();
                    bool avx2 = Avx2.IsSupported;

                    // Sweep cell-row row-major for sequential L1/hardware-prefetch reads.
                    for (int y = by; y < ey; y++)
                    {
                        uint* row = sBase + (long)y * w;
                        int bx = 0;
                        for (int cx = 0; cx < cellCols; cx++)
                        {
                            int cw = cx == 0 ? Math.Min(firstW, w) : Math.Min(s, w - bx);
                            int ex = bx + cw;
                            uint* a = acc + cx * 4;
                            uint sb = a[0], sg = a[1], sr = a[2], sa = a[3];

                            int x = bx;
                            if (avx2 && cw >= 8)
                            {
                                var vSum = Vector256<int>.Zero;
                                for (; x <= ex - 2; x += 2)
                                    vSum = Avx2.Add(vSum, Avx2.ConvertToVector256Int32((byte*)(row + x)));
                                var sum4 = Sse2.Add(vSum.GetLower(), vSum.GetUpper());
                                sb += (uint)sum4.GetElement(0);
                                sg += (uint)sum4.GetElement(1);
                                sr += (uint)sum4.GetElement(2);
                                sa += (uint)sum4.GetElement(3);
                            }
                            for (; x < ex; x++)
                            {
                                uint v = row[x];
                                sb += v & 255;
                                sg += (v >> 8) & 255;
                                sr += (v >> 16) & 255;
                                sa += v >> 24;
                            }
                            a[0] = sb; a[1] = sg; a[2] = sr; a[3] = sa;
                            bx = ex;
                        }
                    }

                    // Precompute bit-exact 40-bit reciprocal for full interior cells (n < 65536).
                    uint fullN = (uint)(cellH * s);
                    uint fullHalf = fullN >> 1;
                    bool useRecip = fullN < 65536;
                    ulong fullM = useRecip ? ((1UL << 40) + fullN - 1) / fullN : 0;

                    uint* dstRowBy = dBase + (long)by * w;
                    int fx = 0;
                    for (int cx = 0; cx < cellCols; cx++)
                    {
                        int cw = cx == 0 ? Math.Min(firstW, w) : Math.Min(s, w - fx);
                        uint* a = acc + cx * 4;
                        uint alpha, r, g, b;

                        if (cw == s && useRecip)
                        {
                            alpha = (uint)(((a[3] + fullHalf) * fullM) >> 40);
                            r = Math.Min(alpha, (uint)(((a[2] + fullHalf) * fullM) >> 40));
                            g = Math.Min(alpha, (uint)(((a[1] + fullHalf) * fullM) >> 40));
                            b = Math.Min(alpha, (uint)(((a[0] + fullHalf) * fullM) >> 40));
                        }
                        else
                        {
                            ulong n = (ulong)(cellH * cw), half = n >> 1;
                            alpha = (uint)((a[3] + half) / n);
                            r = Math.Min(alpha, (uint)((a[2] + half) / n));
                            g = Math.Min(alpha, (uint)((a[1] + half) / n));
                            b = Math.Min(alpha, (uint)((a[0] + half) / n));
                        }

                        uint outp = (alpha << 24) | (r << 16) | (g << 8) | b;
                        new Span<uint>(dstRowBy + fx, cw).Fill(outp);
                        fx += cw;
                    }

                    // Copy completed first row of the band to rows by+1..ey-1.
                    for (int y = by + 1; y < ey; y++)
                        Buffer.MemoryCopy(dstRowBy, dBase + (long)y * w, rowBytes, rowBytes);
                }
                return accArr;
            },
            accArr => ArrayPool<uint>.Shared.Return(accArr));

        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    /* ---------- Vignette (inner-circle MemoryCopy + AVX2 vsqrtps outer wings) ---------- */

    private static Surface Vignette(Surface src, double amount, double size)
    {
        double cx = src.Width / 2.0, cy = src.Height / 2.0;
        return Vignette(src, amount, size, cx, cy, Math.Sqrt(cx * cx + cy * cy), 0, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static Surface Vignette(Surface src, double amount, double size, double cx, double cy, double maxD, int ox, int oy)
    {
        if (amount == 0) return src.Clone();

        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        if (src.IsOpaque(false)) dst.MarkOpaque(true);

        double inner = size / 100.0 * 0.9;
        double amt = amount / 100.0;
        double innerR = inner * maxD;
        double innerR2 = innerR * innerR;
        float invMaxD = (float)(1.0 / maxD);
        float invRange = (float)(1.0 / (1.0 - inner + 1e-6));
        float scale = invMaxD * invRange;
        float bias = (float)(-inner * invRange);
        float negAmt = (float)(-amt);

        uint* sBase = src.Ptr, dBase = dst.Ptr;

        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
        {
            bool simd = Avx2.IsSupported && Fma.IsSupported;
            var ramp = Vector256.Create(0f, 1f, 2f, 3f, 4f, 5f, 6f, 7f);
            var vScale = Vector256.Create(scale);
            var vBias = Vector256.Create(bias);
            var vNegAmt = Vector256.Create(negAmt);
            var zero = Vector256<float>.Zero;
            var one = Vector256.Create(1f);
            var vNeg2 = Vector256.Create(-2f);
            var v3 = Vector256.Create(3f);
            var v256f = Vector256.Create(256f);
            var vHalf = Vector256.Create(0.5f);
            var v128u16 = Vector256.Create((ushort)128);
            var v256u16 = Vector256.Create((ushort)256);
            var shufKLo = Vector256.Create(
                (byte)0, 1, 0, 1, 0, 1, 0x80, 0x80,
                2, 3, 2, 3, 2, 3, 0x80, 0x80,
                4, 5, 4, 5, 4, 5, 0x80, 0x80,
                6, 7, 6, 7, 6, 7, 0x80, 0x80);
            var shufKHi = Vector256.Create(
                (byte)8, 9, 8, 9, 8, 9, 0x80, 0x80,
                10, 11, 10, 11, 10, 11, 0x80, 0x80,
                12, 13, 12, 13, 12, 13, 0x80, 0x80,
                14, 15, 14, 15, 14, 15, 0x80, 0x80);

            for (int y = range.Item1; y < range.Item2; y++)
            {
                uint* s = sBase + (long)y * w;
                uint* d = dBase + (long)y * w;
                double dy = (y + oy) - cy;
                double dy2 = dy * dy;

                // Untouched inner circle chord: k == 1.0 -> pure Buffer.MemoryCopy!
                int xL = w, xR = w;
                if (dy2 < innerR2)
                {
                    double span = Math.Sqrt(innerR2 - dy2);
                    xL = Math.Clamp((int)Math.Ceiling(cx - span - ox), 0, w);
                    xR = Math.Clamp((int)Math.Floor(cx + span - ox) + 1, xL, w);
                    if (xR > xL)
                    {
                        long copyBytes = (long)(xR - xL) * sizeof(uint);
                        Buffer.MemoryCopy(s + xL, d + xL, copyBytes, copyBytes);
                    }
                }

                // Process left wing [0, xL) and right wing [xR, w).
                float dy2f = (float)dy2;
                var vDy2 = Vector256.Create(dy2f);
                VignetteSpan(s, d, 0, xL, ox - cx, dy2f, scale, bias, negAmt, simd,
                    vDy2, ramp, vScale, vBias, vNegAmt, zero, one, vNeg2, v3, v256f, vHalf, v128u16, v256u16, shufKLo, shufKHi);
                VignetteSpan(s, d, xR, w, ox - cx, dy2f, scale, bias, negAmt, simd,
                    vDy2, ramp, vScale, vBias, vNegAmt, zero, one, vNeg2, v3, v256f, vHalf, v128u16, v256u16, shufKLo, shufKHi);
            }
        });
        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void VignetteSpan(uint* s, uint* d, int x0, int x1, double xOff, float dy2f,
        float scale, float bias, float negAmt, bool simd,
        Vector256<float> vDy2, Vector256<float> ramp, Vector256<float> vScale, Vector256<float> vBias,
        Vector256<float> vNegAmt, Vector256<float> zero, Vector256<float> one, Vector256<float> vNeg2,
        Vector256<float> v3, Vector256<float> v256f, Vector256<float> vHalf,
        Vector256<ushort> v128u16, Vector256<ushort> v256u16, Vector256<byte> shufKLo, Vector256<byte> shufKHi)
    {
        int x = x0;
        if (simd)
        {
            for (; x <= x1 - 8; x += 8)
            {
                var dx = Avx.Add(ramp, Vector256.Create((float)(x + xOff)));
                var dist = Avx.Sqrt(Fma.MultiplyAdd(dx, dx, vDy2));
                var f = Avx.Min(Avx.Max(Fma.MultiplyAdd(dist, vScale, vBias), zero), one);
                f = Avx.Multiply(Avx.Multiply(f, f), Fma.MultiplyAdd(vNeg2, f, v3));
                var k = Fma.MultiplyAdd(vNegAmt, f, one);

                // Fixed-point Q8 [0..256]: (c * kQ8 + 128) >> 8 is exact at k=0 and k=1, never overflows ushort (255*256+128=65408).
                var kQ8 = Avx.ConvertToVector256Int32WithTruncation(Fma.MultiplyAdd(k, v256f, vHalf));
                var k16 = Sse2.PackSignedSaturate(kQ8.GetLower(), kQ8.GetUpper());
                var kDup = Avx2.Permute2x128(Vector256.Create(k16, k16), Vector256.Create(k16, k16), 0x00).AsByte();
                // Broadcast k_i to B,G,R and blend 256 into alpha lane (0x88 -> lanes 3,7,11,15).
                var kLo = Avx2.Blend(Avx2.Shuffle(kDup, shufKLo).AsUInt16(), v256u16, 0x88);
                var kHi = Avx2.Blend(Avx2.Shuffle(kDup, shufKHi).AsUInt16(), v256u16, 0x88);

                byte* sb = (byte*)(s + x);
                var p0 = Avx2.ConvertToVector256Int16(sb).AsUInt16();
                var p1 = Avx2.ConvertToVector256Int16(sb + 16).AsUInt16();

                p0 = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(p0, kLo), v128u16), 8);
                p1 = Avx2.ShiftRightLogical(Avx2.Add(Avx2.MultiplyLow(p1, kHi), v128u16), 8);

                var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(p0.AsInt16(), p1.AsInt16()).AsInt64(), 0xD8).AsByte();
                Avx.Store((byte*)(d + x), packed);
            }
        }
        for (; x < x1; x++)
        {
            uint p = s[x];
            if (p < 0x01000000u) { d[x] = 0; continue; }
            float dx = (float)(x + xOff);
            float dist = MathF.Sqrt(dx * dx + dy2f);
            float f = Math.Clamp(dist * scale + bias, 0f, 1f);
            f = f * f * (3f - 2f * f);
            float k = 1f + negAmt * f;
            uint kQ8 = (uint)(k * 256f + 0.5f);
            uint r = (((p >> 16) & 255) * kQ8 + 128) >> 8;
            uint g = (((p >> 8) & 255) * kQ8 + 128) >> 8;
            uint b = ((p & 255) * kQ8 + 128) >> 8;
            d[x] = (p & 0xFF000000u) | (r << 16) | (g << 8) | b;
        }
    }

    /* ---------- 3x3 Convolutions: Emboss & Find Edges (Zero-Multiply AVX2 + 3-Row Ring) ---------- */

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface Emboss(Surface src)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;

        if (opaque && Avx2.IsSupported && w >= 10)
        {
            Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
            {
                var v128 = Vector256.Create((short)128);
                var alphaMask = Vector256.Create(0xFF000000u).AsByte();

                for (int y = range.Item1; y < range.Item2; y++)
                {
                    uint* r0 = sBase + (long)Math.Max(y - 1, 0) * w;
                    uint* r1 = sBase + (long)y * w;
                    uint* r2 = sBase + (long)Math.Min(y + 1, h - 1) * w;
                    uint* d = dBase + (long)y * w;

                    // x = 0 (clamped left edge).
                    d[0] = EmbossOpaqueScalar(r0[0], r0[0], r1[0], r1[1], r2[0], r2[1]);

                    int x = 1;
                    int simdEnd = w - 9; // x + 7 <= w - 2 -> r*[x + 8] in bounds!
                    for (; x <= simdEnd; x += 8)
                    {
                        var pos0 = Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r1 + x + 1)),
                                   Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r2 + x)),
                                            Avx2.ConvertToVector256Int16((byte*)(r2 + x + 1))));
                        var neg0 = Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x - 1)),
                                   Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x)),
                                            Avx2.ConvertToVector256Int16((byte*)(r1 + x - 1))));
                        var o0 = Avx2.Add(Avx2.Subtract(pos0, neg0), v128);

                        var pos1 = Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r1 + x + 5)),
                                   Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r2 + x + 4)),
                                            Avx2.ConvertToVector256Int16((byte*)(r2 + x + 5))));
                        var neg1 = Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x + 3)),
                                   Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x + 4)),
                                            Avx2.ConvertToVector256Int16((byte*)(r1 + x + 3))));
                        var o1 = Avx2.Add(Avx2.Subtract(pos1, neg1), v128);

                        var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(o0, o1).AsInt64(), 0xD8).AsByte();
                        Avx.Store((byte*)(d + x), Avx2.Or(packed, alphaMask));
                    }

                    for (; x < w - 1; x++)
                        d[x] = EmbossOpaqueScalar(r0[x - 1], r0[x], r1[x - 1], r1[x + 1], r2[x], r2[x + 1]);

                    // x = w - 1 (clamped right edge).
                    d[w - 1] = EmbossOpaqueScalar(r0[w - 2], r0[w - 1], r1[w - 2], r1[w - 1], r2[w - 1], r2[w - 1]);
                }
            });
            GC.KeepAlive(src);
            GC.KeepAlive(dst);
            return dst;
        }

        // Non-opaque (or tiny width): 3-row rolling ring buffer -> 1 ToStraight per row instead of 3!
        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)),
            () => (a: ArrayPool<uint>.Shared.Rent(w), b: ArrayPool<uint>.Shared.Rent(w), c: ArrayPool<uint>.Shared.Rent(w)),
            (range, _, bufs) =>
            {
                fixed (uint* pa = bufs.a, pb = bufs.b, pc = bufs.c)
                {
                    uint* r0 = pa, r1 = pb, r2 = pc;
                    int y0 = range.Item1, y1 = range.Item2;
                    ToStraightRow(sBase + (long)Math.Max(y0 - 1, 0) * w, r0, w);
                    ToStraightRow(sBase + (long)y0 * w, r1, w);
                    ToStraightRow(sBase + (long)Math.Min(y0 + 1, h - 1) * w, r2, w);

                    for (int y = y0; ; y++)
                    {
                        uint* d = dBase + (long)y * w;
                        for (int x = 0; x < w; x++)
                        {
                            uint c = r1[x];
                            if (c < 0x01000000u) { d[x] = 0; continue; }
                            int xl = x > 0 ? x - 1 : 0;
                            int xr = x + 1 < w ? x + 1 : w - 1;
                            uint n0 = r0[xl] < 0x01000000u ? c : r0[xl];
                            uint n1 = r0[x]  < 0x01000000u ? c : r0[x];
                            uint n3 = r1[xl] < 0x01000000u ? c : r1[xl];
                            uint n5 = r1[xr] < 0x01000000u ? c : r1[xr];
                            uint n7 = r2[x]  < 0x01000000u ? c : r2[x];
                            uint n8 = r2[xr] < 0x01000000u ? c : r2[xr];

                            int r = Px.Clamp8((int)((n5 >> 16) & 255) + (int)((n7 >> 16) & 255) + (int)((n8 >> 16) & 255)
                                            - (int)((n0 >> 16) & 255) - (int)((n1 >> 16) & 255) - (int)((n3 >> 16) & 255) + 128);
                            int g = Px.Clamp8((int)((n5 >> 8) & 255) + (int)((n7 >> 8) & 255) + (int)((n8 >> 8) & 255)
                                            - (int)((n0 >> 8) & 255) - (int)((n1 >> 8) & 255) - (int)((n3 >> 8) & 255) + 128);
                            int b = Px.Clamp8((int)(n5 & 255) + (int)(n7 & 255) + (int)(n8 & 255)
                                            - (int)(n0 & 255) - (int)(n1 & 255) - (int)(n3 & 255) + 128);
                            d[x] = Px.Pack(r, g, b, (int)(c >> 24));
                        }
                        if (y + 1 >= y1) break;
                        uint* tmp = r0; r0 = r1; r1 = r2; r2 = tmp;
                        ToStraightRow(sBase + (long)Math.Min(y + 2, h - 1) * w, r2, w);
                    }
                }
                return bufs;
            },
            bufs =>
            {
                ArrayPool<uint>.Shared.Return(bufs.a);
                ArrayPool<uint>.Shared.Return(bufs.b);
                ArrayPool<uint>.Shared.Return(bufs.c);
            });

        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint EmbossOpaqueScalar(uint n0, uint n1, uint n3, uint n5, uint n7, uint n8)
    {
        int r = Px.Clamp8((int)((n5 >> 16) & 255) + (int)((n7 >> 16) & 255) + (int)((n8 >> 16) & 255)
                        - (int)((n0 >> 16) & 255) - (int)((n1 >> 16) & 255) - (int)((n3 >> 16) & 255) + 128);
        int g = Px.Clamp8((int)((n5 >> 8) & 255) + (int)((n7 >> 8) & 255) + (int)((n8 >> 8) & 255)
                        - (int)((n0 >> 8) & 255) - (int)((n1 >> 8) & 255) - (int)((n3 >> 8) & 255) + 128);
        int b = Px.Clamp8((int)(n5 & 255) + (int)(n7 & 255) + (int)(n8 & 255)
                        - (int)(n0 & 255) - (int)(n1 & 255) - (int)(n3 & 255) + 128);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Surface FindEdges(Surface src)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(w, h, clear: false);
        bool opaque = src.IsOpaque(true);
        if (opaque) dst.MarkOpaque(true);

        uint* sBase = src.Ptr, dBase = dst.Ptr;

        if (opaque && Avx2.IsSupported && w >= 10)
        {
            Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)), range =>
            {
                var xorAll = Vector256.Create(0xFFFFFFFFu).AsByte();

                for (int y = range.Item1; y < range.Item2; y++)
                {
                    uint* r0 = sBase + (long)Math.Max(y - 1, 0) * w;
                    uint* r1 = sBase + (long)y * w;
                    uint* r2 = sBase + (long)Math.Min(y + 1, h - 1) * w;
                    uint* d = dBase + (long)y * w;

                    d[0] = FindEdgesOpaqueScalar(r1[0], r0[0], r0[0], r0[1], r1[0], r1[1], r2[0], r2[0], r2[1]);

                    int x = 1;
                    int simdEnd = w - 9;
                    for (; x <= simdEnd; x += 8)
                    {
                        var c0 = Avx2.ConvertToVector256Int16((byte*)(r1 + x));
                        var n0 = Avx2.Add(
                            Avx2.Add(Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x - 1)), Avx2.ConvertToVector256Int16((byte*)(r0 + x))),
                                     Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x + 1)), Avx2.ConvertToVector256Int16((byte*)(r1 + x - 1)))),
                            Avx2.Add(Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r1 + x + 1)), Avx2.ConvertToVector256Int16((byte*)(r2 + x - 1))),
                                     Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r2 + x)), Avx2.ConvertToVector256Int16((byte*)(r2 + x + 1)))));
                        var o0 = Avx2.Subtract(Avx2.ShiftLeftLogical(c0, 3), n0);

                        var c1 = Avx2.ConvertToVector256Int16((byte*)(r1 + x + 4));
                        var n1 = Avx2.Add(
                            Avx2.Add(Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x + 3)), Avx2.ConvertToVector256Int16((byte*)(r0 + x + 4))),
                                     Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r0 + x + 5)), Avx2.ConvertToVector256Int16((byte*)(r1 + x + 3)))),
                            Avx2.Add(Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r1 + x + 5)), Avx2.ConvertToVector256Int16((byte*)(r2 + x + 3))),
                                     Avx2.Add(Avx2.ConvertToVector256Int16((byte*)(r2 + x + 4)), Avx2.ConvertToVector256Int16((byte*)(r2 + x + 5)))));
                        var o1 = Avx2.Subtract(Avx2.ShiftLeftLogical(c1, 3), n1);

                        // Alpha lane of o0/o1 is 8*255 - 8*255 = 0; XOR with 0xFFFFFFFF inverts RGB and sets alpha = 255!
                        var packed = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(o0, o1).AsInt64(), 0xD8).AsByte();
                        Avx.Store((byte*)(d + x), Avx2.Xor(packed, xorAll));
                    }

                    for (; x < w - 1; x++)
                        d[x] = FindEdgesOpaqueScalar(r1[x], r0[x - 1], r0[x], r0[x + 1], r1[x - 1], r1[x + 1], r2[x - 1], r2[x], r2[x + 1]);

                    d[w - 1] = FindEdgesOpaqueScalar(r1[w - 1], r0[w - 2], r0[w - 1], r0[w - 1], r1[w - 2], r1[w - 1], r2[w - 2], r2[w - 1], r2[w - 1]);
                }
            });
            GC.KeepAlive(src);
            GC.KeepAlive(dst);
            return dst;
        }

        // Non-opaque: 3-row rolling ring buffer (1 ToStraight per row).
        Parallel.ForEach(Partitioner.Create(0, h, RowChunk(h)),
            () => (a: ArrayPool<uint>.Shared.Rent(w), b: ArrayPool<uint>.Shared.Rent(w), c: ArrayPool<uint>.Shared.Rent(w)),
            (range, _, bufs) =>
            {
                fixed (uint* pa = bufs.a, pb = bufs.b, pc = bufs.c)
                {
                    uint* r0 = pa, r1 = pb, r2 = pc;
                    int y0 = range.Item1, y1 = range.Item2;
                    ToStraightRow(sBase + (long)Math.Max(y0 - 1, 0) * w, r0, w);
                    ToStraightRow(sBase + (long)y0 * w, r1, w);
                    ToStraightRow(sBase + (long)Math.Min(y0 + 1, h - 1) * w, r2, w);

                    for (int y = y0; ; y++)
                    {
                        uint* d = dBase + (long)y * w;
                        for (int x = 0; x < w; x++)
                        {
                            uint c = r1[x];
                            if (c < 0x01000000u) { d[x] = 0; continue; }
                            int xl = x > 0 ? x - 1 : 0;
                            int xr = x + 1 < w ? x + 1 : w - 1;
                            uint n0 = r0[xl] < 0x01000000u ? c : r0[xl];
                            uint n1 = r0[x]  < 0x01000000u ? c : r0[x];
                            uint n2 = r0[xr] < 0x01000000u ? c : r0[xr];
                            uint n3 = r1[xl] < 0x01000000u ? c : r1[xl];
                            uint n5 = r1[xr] < 0x01000000u ? c : r1[xr];
                            uint n6 = r2[xl] < 0x01000000u ? c : r2[xl];
                            uint n7 = r2[x]  < 0x01000000u ? c : r2[x];
                            uint n8 = r2[xr] < 0x01000000u ? c : r2[xr];

                            int r = 255 - Px.Clamp8(8 * (int)((c >> 16) & 255)
                                - (int)((n0 >> 16) & 255) - (int)((n1 >> 16) & 255) - (int)((n2 >> 16) & 255)
                                - (int)((n3 >> 16) & 255) - (int)((n5 >> 16) & 255)
                                - (int)((n6 >> 16) & 255) - (int)((n7 >> 16) & 255) - (int)((n8 >> 16) & 255));
                            int g = 255 - Px.Clamp8(8 * (int)((c >> 8) & 255)
                                - (int)((n0 >> 8) & 255) - (int)((n1 >> 8) & 255) - (int)((n2 >> 8) & 255)
                                - (int)((n3 >> 8) & 255) - (int)((n5 >> 8) & 255)
                                - (int)((n6 >> 8) & 255) - (int)((n7 >> 8) & 255) - (int)((n8 >> 8) & 255));
                            int b = 255 - Px.Clamp8(8 * (int)(c & 255)
                                - (int)(n0 & 255) - (int)(n1 & 255) - (int)(n2 & 255)
                                - (int)(n3 & 255) - (int)(n5 & 255)
                                - (int)(n6 & 255) - (int)(n7 & 255) - (int)(n8 & 255));
                            d[x] = Px.Pack(r, g, b, (int)(c >> 24));
                        }
                        if (y + 1 >= y1) break;
                        uint* tmp = r0; r0 = r1; r1 = r2; r2 = tmp;
                        ToStraightRow(sBase + (long)Math.Min(y + 2, h - 1) * w, r2, w);
                    }
                }
                return bufs;
            },
            bufs =>
            {
                ArrayPool<uint>.Shared.Return(bufs.a);
                ArrayPool<uint>.Shared.Return(bufs.b);
                ArrayPool<uint>.Shared.Return(bufs.c);
            });

        GC.KeepAlive(src);
        GC.KeepAlive(dst);
        return dst;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FindEdgesOpaqueScalar(uint c, uint n0, uint n1, uint n2, uint n3, uint n5, uint n6, uint n7, uint n8)
    {
        int r = 255 - Px.Clamp8(8 * (int)((c >> 16) & 255)
            - (int)((n0 >> 16) & 255) - (int)((n1 >> 16) & 255) - (int)((n2 >> 16) & 255)
            - (int)((n3 >> 16) & 255) - (int)((n5 >> 16) & 255)
            - (int)((n6 >> 16) & 255) - (int)((n7 >> 16) & 255) - (int)((n8 >> 16) & 255));
        int g = 255 - Px.Clamp8(8 * (int)((c >> 8) & 255)
            - (int)((n0 >> 8) & 255) - (int)((n1 >> 8) & 255) - (int)((n2 >> 8) & 255)
            - (int)((n3 >> 8) & 255) - (int)((n5 >> 8) & 255)
            - (int)((n6 >> 8) & 255) - (int)((n7 >> 8) & 255) - (int)((n8 >> 8) & 255));
        int b = 255 - Px.Clamp8(8 * (int)(c & 255)
            - (int)(n0 & 255) - (int)(n1 & 255) - (int)(n2 & 255)
            - (int)(n3 & 255) - (int)(n5 & 255)
            - (int)(n6 & 255) - (int)(n7 & 255) - (int)(n8 & 255));
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ToStraightRow(uint* s, uint* d, int w)
    {
        for (int x = 0; x < w; x++)
        {
            uint p = s[x];
            d[x] = p >= 0xFF000000u ? p : p < 0x01000000u ? 0u : Px.ToStraight(p);
        }
    }

    /* ---------- registry ---------- */

    private static FilterParam P(string id, string label, double min, double max, double value, double step = 1, string unit = "") =>
        new() { Id = id, Label = label, Min = min, Max = max, Value = value, Step = step, Unit = unit };

    private static FilterParam Check(string id, string label, bool value) =>
        new() { Id = id, Label = label, IsCheck = true, Value = value ? 1 : 0, Min = 0, Max = 1 };

    private static FilterDef[] Build() =>
    [
        /* ----- Adjustments (Image › Adjustments) ----- */
        new()
        {
            Key = "brightnessContrast", Title = "Brightness / Contrast", Group = "adjust",
            Params = [P("brightness", "Brightness", -150, 150, 0), P("contrast", "Contrast", -100, 100, 0)],
            IsIdentity = p => p["brightness"] == 0 && p["contrast"] == 0,
            Apply = (img, p) => BrightnessContrast(img, p["brightness"], p["contrast"]),
        },
        new()
        {
            Key = "levels", Title = "Levels", Group = "adjust",
            Params =
            [
                P("inBlack", "Input black", 0, 253, 0), P("gamma", "Gamma", 0.1, 5, 1, 0.01), P("inWhite", "Input white", 2, 255, 255),
                P("outBlack", "Output black", 0, 255, 0), P("outWhite", "Output white", 0, 255, 255),
            ],
            IsIdentity = p => p["inBlack"] == 0 && p["inWhite"] == 255 && p["gamma"] == 1 && p["outBlack"] == 0 && p["outWhite"] == 255,
            Apply = (img, p) =>
            {
                double inB = p["inBlack"], inW = p["inWhite"], gamma = p["gamma"], outB = p["outBlack"], outW = p["outWhite"];
                if (inB == 0 && inW == 255 && gamma == 1 && outB == 0 && outW == 255) return img.Clone();
                double range = Math.Max(1, inW - inB);
                return LutApply(img, MakeLut(v =>
                {
                    double t = Math.Clamp((v - inB) / range, 0, 1);
                    t = Math.Pow(t, 1 / gamma);
                    return outB + t * (outW - outB);
                }));
            },
        },
        new()
        {
            Key = "exposure", Title = "Exposure", Group = "adjust",
            Params = [P("exposure", "Exposure (EV)", -5, 5, 0, 0.05), P("offset", "Offset", -0.5, 0.5, 0, 0.005), P("gamma", "Gamma", 0.1, 3, 1, 0.01)],
            IsIdentity = p => p["exposure"] == 0 && p["offset"] == 0 && p["gamma"] == 1,
            Apply = (img, p) =>
            {
                double ev = p["exposure"], off = p["offset"], gamma = p["gamma"];
                if (ev == 0 && off == 0 && gamma == 1) return img.Clone();
                double m = Math.Pow(2, ev);
                return LutApply(img, MakeLut(v =>
                {
                    double lin = Math.Pow(v / 255.0, 2.2) * m + off;
                    return Math.Pow(Math.Clamp(lin, 0, 1), 1 / (2.2 * gamma)) * 255;
                }));
            },
        },
        new()
        {
            Key = "hueSaturation", Title = "Hue / Saturation", Group = "adjust",
            Params = [P("hue", "Hue", -180, 180, 0), P("saturation", "Saturation", -100, 100, 0), P("lightness", "Lightness", -100, 100, 0), Check("colorize", "Colorize", false)],
            IsIdentity = p => !p.Flag("colorize") && p["hue"] == 0 && p["saturation"] == 0 && p["lightness"] == 0,
            Apply = (img, p) => HueSaturation(img, p["hue"], p["saturation"], p["lightness"], p.Flag("colorize")),
        },
        new()
        {
            Key = "vibrance", Title = "Vibrance", Group = "adjust",
            Params = [P("amount", "Vibrance", -100, 100, 30)],
            IsIdentity = p => p["amount"] == 0,
            Apply = (img, p) => Vibrance(img, p["amount"]),
        },
        new()
        {
            Key = "colorBalance", Title = "Color Balance", Group = "adjust",
            Params = [P("cr", "Cyan ↔ Red", -100, 100, 0), P("mg", "Magenta ↔ Green", -100, 100, 0), P("yb", "Yellow ↔ Blue", -100, 100, 0)],
            IsIdentity = p => p["cr"] == 0 && p["mg"] == 0 && p["yb"] == 0,
            Apply = (img, p) =>
            {
                double cr = p["cr"], mg = p["mg"], yb = p["yb"];
                if (cr == 0 && mg == 0 && yb == 0) return img.Clone();
                return LutApply(img,
                    MakeLut(v => v + cr * (1 - Math.Abs(v - 128) / 160.0)),
                    MakeLut(v => v + mg * (1 - Math.Abs(v - 128) / 160.0)),
                    MakeLut(v => v + yb * (1 - Math.Abs(v - 128) / 160.0)));
            },
        },
        new() { Key = "invert", Title = "Invert", Group = "adjust", Apply = (img, _) => Invert(img) },
        new() { Key = "desaturate", Title = "Desaturate", Group = "adjust", Apply = (img, _) => Desaturate(img) },
        new() { Key = "sepia", Title = "Sepia", Group = "adjust", Apply = (img, _) => Sepia(img) },
        new()
        {
            Key = "threshold", Title = "Threshold", Group = "adjust",
            Params = [P("level", "Level", 1, 255, 128)],
            Apply = (img, p) => Threshold(img, p["level"]),
        },
        new()
        {
            Key = "posterize", Title = "Posterize", Group = "adjust",
            Params = [P("levels", "Levels", 2, 32, 4)],
            Apply = (img, p) =>
            {
                double n = p["levels"] - 1;
                return LutApply(img, MakeLut(v => Math.Round(v / 255.0 * n) * (255 / n)));
            },
        },

        /* ----- Filters (Filter menu) ----- */
        new()
        {
            Key = "gaussianBlur", Title = "Gaussian Blur", Group = "filter", Expand = true,
            Params = [P("radius", "Radius", 0.1, 100, 4, 0.1, "px")],
            IsIdentity = p => p["radius"] < 0.1,
            Apply = (img, p) => Blur.Gaussian(img, p["radius"]),
        },
        new()
        {
            Key = "unsharpMask", Title = "Unsharp Mask", Group = "filter",
            Params = [P("amount", "Amount", 1, 500, 100, 1, "%"), P("radius", "Radius", 0.1, 50, 1.5, 0.1, "px"), P("threshold", "Threshold", 0, 255, 0)],
            IsIdentity = p => p["amount"] == 0 || p["radius"] < 0.1,
            Apply = (img, p) => UnsharpMask(img, p["amount"], p["radius"], p["threshold"]),
        },
        new() { Key = "sharpen", Title = "Sharpen", Group = "filter", Apply = (img, _) => UnsharpMask(img, 60, 1, 0) },
        new()
        {
            Key = "addNoise", Title = "Add Noise", Group = "filter",
            Params = [P("amount", "Amount", 1, 100, 12, 1, "%"), Check("mono", "Monochromatic", true)],
            Apply = (img, p) => AddNoise(img, p["amount"], p.Flag("mono")),
        },
        new()
        {
            Key = "pixelate", Title = "Pixelate", Group = "filter",
            Params = [P("size", "Cell size", 2, 200, 10, 1, "px")],
            IsIdentity = p => p["size"] <= 1,
            Apply = (img, p) => Pixelate(img, (int)Math.Round(p["size"])),
        },
        new()
        {
            Key = "vignette", Title = "Vignette", Group = "filter",
            Params = [P("amount", "Amount", 0, 100, 50, 1, "%"), P("size", "Size", 0, 100, 50, 1, "%")],
            IsIdentity = p => p["amount"] == 0,
            Apply = (img, p) => Vignette(img, p["amount"], p["size"]),
        },
        new() { Key = "emboss", Title = "Emboss", Group = "filter", Apply = (img, _) => Emboss(img) },
        new() { Key = "findEdges", Title = "Find Edges", Group = "filter", Apply = (img, _) => FindEdges(img) },
    ];
}
