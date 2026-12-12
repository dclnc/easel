using System.Runtime.CompilerServices;

namespace Easel.Core;

/// <summary>Integer rectangle (x, y, width, height).</summary>
public readonly record struct RectI(int X, int Y, int W, int H)
{
    public static readonly RectI Empty = default;

    public int Right { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => X + W; }
    public int Bottom { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Y + H; }
    public bool IsEmpty { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => W <= 0 || H <= 0; }
    public long Area { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => IsEmpty ? 0 : (long)W * H; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RectI FromLTRB(int l, int t, int r, int b) => new(l, t, r - l, b - t);

    /// <summary>Smallest integer rect containing the given float edges.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RectI Outset(double l, double t, double r, double b) =>
        FromLTRB((int)Math.Floor(l), (int)Math.Floor(t), (int)Math.Ceiling(r), (int)Math.Ceiling(b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RectI Intersect(RectI o)
    {
        int l = Math.Max(X, o.X), t = Math.Max(Y, o.Y);
        int r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r > l && b > t ? new RectI(l, t, r - l, b - t) : Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RectI Union(RectI o)
    {
        if (IsEmpty) return o;
        if (o.IsEmpty) return this;
        int l = Math.Min(X, o.X), t = Math.Min(Y, o.Y);
        int r = Math.Max(Right, o.Right), b = Math.Max(Bottom, o.Bottom);
        return new RectI(l, t, r - l, b - t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RectI Inflate(int d) => new(X - d, Y - d, W + 2 * d, H + 2 * d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RectI Offset(int dx, int dy) => new(X + dx, Y + dy, W, H);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(RectI o) => o.X >= X && o.Y >= Y && o.Right <= Right && o.Bottom <= Bottom;
}

/// <summary>A point in document space (double precision).</summary>
public readonly record struct PointD(double X, double Y)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PointD operator +(PointD a, PointD b) => new(a.X + b.X, a.Y + b.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static PointD operator -(PointD a, PointD b) => new(a.X - b.X, a.Y - b.Y);

    public double LengthSquared { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => X * X + Y * Y; }
    public double Length { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Math.Sqrt(X * X + Y * Y); }
}
