using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Easel.Core;

/// <summary>Pixel arithmetic for premultiplied BGRA (0xAARRGGBB).</summary>
public static class Px
{
    /// <summary>Fixed-point reciprocals: unpremultiplied = (premul * Recip[a] + 0x8000) >> 16.</summary>
    private static readonly uint[] Recip = BuildRecip();

    private static uint[] BuildRecip()
    {
        var t = new uint[256];
        for (int a = 1; a < 256; a++) t[a] = (uint)((255 * 65536 + a / 2) / a);
        return t;
    }

    /// <summary>round(v * a / 255) for v, a in 0..255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Mul255(uint v, uint a)
    {
        uint t = v * a + 128;
        return (t + (t >> 8)) >> 8;
    }

    /// <summary>Bit-exact AVX2 Mul255 for 16 ushort lanes with values in 0..255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<ushort> Mul255(Vector256<ushort> v, Vector256<ushort> a)
    {
        var t = Avx2.Add(Avx2.MultiplyLow(v, a), Vector256.Create((ushort)128));
        return Avx2.ShiftRightLogical(Avx2.Add(t, Avx2.ShiftRightLogical(t, 8)), 8);
    }

    /// <summary>
    /// Expand 8 alpha bytes [a0..a7] (in the low 64 bits of <paramref name="alphas8"/>) into
    /// two 16-lane ushort vectors matching Avx2.UnpackLow / Avx2.UnpackHigh of 8 BGRA pixels.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ExpandAlpha8(Vector128<byte> alphas8, out Vector256<ushort> aLo, out Vector256<ushort> aHi)
    {
        var v = Avx2.ConvertToVector256Int32(alphas8).AsByte();
        var shufLo = Vector256.Create(
            (byte)0, 0x80, 0, 0x80, 0, 0x80, 0, 0x80, 4, 0x80, 4, 0x80, 4, 0x80, 4, 0x80,
            0, 0x80, 0, 0x80, 0, 0x80, 0, 0x80, 4, 0x80, 4, 0x80, 4, 0x80, 4, 0x80);
        var shufHi = Vector256.Create(
            (byte)8, 0x80, 8, 0x80, 8, 0x80, 8, 0x80, 12, 0x80, 12, 0x80, 12, 0x80, 12, 0x80,
            8, 0x80, 8, 0x80, 8, 0x80, 8, 0x80, 12, 0x80, 12, 0x80, 12, 0x80, 12, 0x80);
        aLo = Avx2.Shuffle(v, shufLo).AsUInt16();
        aHi = Avx2.Shuffle(v, shufHi).AsUInt16();
    }

    /// <summary>Scale 8 premultiplied BGRA pixels by pre-expanded per-pixel alphas (matching UnpackLow/UnpackHigh).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<byte> Scale8(Vector256<byte> px, Vector256<ushort> aLo, Vector256<ushort> aHi)
    {
        var zero = Vector256<byte>.Zero;
        var lo = Mul255(Avx2.UnpackLow(px, zero).AsUInt16(), aLo);
        var hi = Mul255(Avx2.UnpackHigh(px, zero).AsUInt16(), aHi);
        return Avx2.PackUnsignedSaturate(lo.AsInt16(), hi.AsInt16());
    }

    /// <summary>Scale 8 premultiplied BGRA pixels by a uniform alpha vector (all 16 ushort lanes = alpha).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<byte> Scale8(Vector256<byte> px, Vector256<ushort> alpha) => Scale8(px, alpha, alpha);

    /// <summary>Scale 8 premultiplied BGRA pixels by 8 alpha bytes in the low 64 bits of <paramref name="alphas8"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<byte> Scale8(Vector256<byte> px, Vector128<byte> alphas8)
    {
        ExpandAlpha8(alphas8, out var aLo, out var aHi);
        return Scale8(px, aLo, aHi);
    }

    /// <summary>Scale all four channels of a premultiplied pixel by a/255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Scale(uint p, uint a)
    {
        uint rb = (p & 0x00FF00FF) * a + 0x00800080;
        rb = ((rb + ((rb >> 8) & 0x00FF00FF)) >> 8) & 0x00FF00FF;
        uint ag = ((p >> 8) & 0x00FF00FF) * a + 0x00800080;
        ag = (ag + ((ag >> 8) & 0x00FF00FF)) & 0xFF00FF00;
        return rb | ag;
    }

    /// <summary>Premultiply straight r, g, b (0..255) by alpha.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Pack(int r, int g, int b, int a)
    {
        if (a == 255) return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
        if (a == 0) return 0;
        uint ua = (uint)a;
        uint rb = (((uint)r << 16) | (uint)b) * ua + 0x00800080u;
        rb = ((rb + ((rb >> 8) & 0x00FF00FFu)) >> 8) & 0x00FF00FFu;
        return (ua << 24) | rb | (Mul255((uint)g, ua) << 8);
    }

    /// <summary>Unpremultiply into straight r, g, b. Alpha 0 yields black.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Unpack(uint p, out int r, out int g, out int b, out int a)
    {
        a = (int)(p >> 24);
        if (a == 255)
        {
            r = (int)((p >> 16) & 255); g = (int)((p >> 8) & 255); b = (int)(p & 255);
        }
        else if (a == 0)
        {
            r = g = b = 0;
        }
        else
        {
            uint k = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Recip), (nint)(uint)a);
            r = Math.Min(255, (int)((((p >> 16) & 255) * k + 0x8000) >> 16));
            g = Math.Min(255, (int)((((p >> 8) & 255) * k + 0x8000) >> 16));
            b = Math.Min(255, (int)(((p & 255) * k + 0x8000) >> 16));
        }
    }

    /// <summary>Straight (non-premultiplied) 0xAARRGGBB of a premultiplied pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToStraight(uint p)
    {
        uint a = p >> 24;
        if (a == 255) return p;
        if (a == 0) return 0;
        uint k = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Recip), (nint)a);
        uint r = Math.Min(255u, (((p >> 16) & 255u) * k + 0x8000u) >> 16);
        uint g = Math.Min(255u, (((p >> 8) & 255u) * k + 0x8000u) >> 16);
        uint b = Math.Min(255u, ((p & 255u) * k + 0x8000u) >> 16);
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    /// <summary>Clamp to 0..255 and round to the nearest byte value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clamp8(double v) => v <= 0 ? 0 : v >= 255 ? 255 : (int)Math.Round(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clamp8(float v) => v <= 0 ? 0 : v >= 255 ? 255 : (int)(v + 0.5f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Clamp8(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
}

/// <summary>An opaque sRGB colour.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static readonly Rgb Black = new(0, 0, 0);
    public static readonly Rgb White = new(255, 255, 255);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Premul(int alpha = 255) => Px.Pack(R, G, B, alpha);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SkiaSharp.SKColor ToSk(byte alpha = 255) => new(R, G, B, alpha);
    public string Hex => $"#{R:x2}{G:x2}{B:x2}";

    public static Rgb Parse(string? hex, Rgb fallback = default) => TryParse(hex, out var value) ? value : fallback;

    public static bool TryParse(string? hex, out Rgb value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        ReadOnlySpan<char> h = hex.AsSpan().Trim();
        while (h.Length > 0 && h[0] == '#') h = h[1..];
        if (h.Length == 3)
        {
            Span<char> buf = stackalloc char[6];
            buf[0] = buf[1] = h[0];
            buf[2] = buf[3] = h[1];
            buf[4] = buf[5] = h[2];
            if (!uint.TryParse(buf, System.Globalization.NumberStyles.HexNumber, null, out uint n3)) return false;
            value = new Rgb((byte)(n3 >> 16), (byte)(n3 >> 8), (byte)n3);
            return true;
        }
        if (h.Length != 6 || !uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out uint n)) return false;
        value = new Rgb((byte)(n >> 16), (byte)(n >> 8), (byte)n);
        return true;
    }
}
