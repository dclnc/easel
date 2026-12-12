using SkiaSharp;

namespace Easel.Core;

public enum BlendMode
{
    Normal, Multiply, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn,
    HardLight, SoftLight, Difference, Exclusion, Hue, Saturation, Color, Luminosity,
}

public static class BlendModes
{
    /// <summary>Mode, the CSS name used in project files, and the label shown in the UI.</summary>
    public static readonly (BlendMode Mode, string Css, string Label)[] All =
    [
        (BlendMode.Normal, "source-over", "Normal"),
        (BlendMode.Multiply, "multiply", "Multiply"),
        (BlendMode.Screen, "screen", "Screen"),
        (BlendMode.Overlay, "overlay", "Overlay"),
        (BlendMode.Darken, "darken", "Darken"),
        (BlendMode.Lighten, "lighten", "Lighten"),
        (BlendMode.ColorDodge, "color-dodge", "Color Dodge"),
        (BlendMode.ColorBurn, "color-burn", "Color Burn"),
        (BlendMode.HardLight, "hard-light", "Hard Light"),
        (BlendMode.SoftLight, "soft-light", "Soft Light"),
        (BlendMode.Difference, "difference", "Difference"),
        (BlendMode.Exclusion, "exclusion", "Exclusion"),
        (BlendMode.Hue, "hue", "Hue"),
        (BlendMode.Saturation, "saturation", "Saturation"),
        (BlendMode.Color, "color", "Color"),
        (BlendMode.Luminosity, "luminosity", "Luminosity"),
    ];

    public static string Css(BlendMode m) => All[(int)m].Css;
    public static string Label(BlendMode m) => All[(int)m].Label;

    public static BlendMode FromCss(string? css)
    {
        foreach (var e in All) if (e.Css == css) return e.Mode;
        return BlendMode.Normal;
    }

    public static SKBlendMode ToSk(BlendMode m) => m switch
    {
        BlendMode.Multiply => SKBlendMode.Multiply,
        BlendMode.Screen => SKBlendMode.Screen,
        BlendMode.Overlay => SKBlendMode.Overlay,
        BlendMode.Darken => SKBlendMode.Darken,
        BlendMode.Lighten => SKBlendMode.Lighten,
        BlendMode.ColorDodge => SKBlendMode.ColorDodge,
        BlendMode.ColorBurn => SKBlendMode.ColorBurn,
        BlendMode.HardLight => SKBlendMode.HardLight,
        BlendMode.SoftLight => SKBlendMode.SoftLight,
        BlendMode.Difference => SKBlendMode.Difference,
        BlendMode.Exclusion => SKBlendMode.Exclusion,
        BlendMode.Hue => SKBlendMode.Hue,
        BlendMode.Saturation => SKBlendMode.Saturation,
        BlendMode.Color => SKBlendMode.Color,
        BlendMode.Luminosity => SKBlendMode.Luminosity,
        _ => SKBlendMode.SrcOver,
    };
}

/// <summary>Editable text settings of a text layer. Immutable, so snapshots can share it.</summary>
public sealed record TextProps(string Text, string Font, double Size, Rgb Color, bool Bold, bool Italic, string Align);

/// <summary>
/// A layer is a surface positioned at (X, Y) in document space.
///
/// Copy-on-write rule: history snapshots share layer surfaces, so a surface must never be
/// drawn into once it might be in a snapshot. Every pixel edit goes through Mutable() /
/// CoverRect() / PrepareForPaint(), which swap in a fresh surface first.
/// </summary>
public sealed class Layer
{
    private static int _uid;

    /// <summary>Shared immutable 1×1 transparent surface for empty layers (avoids POH allocs on Snapshot/Init).</summary>
    internal static readonly Surface EmptySurface = Surface.Empty;

    public int Id = Interlocked.Increment(ref _uid);
    public string Name = "Layer";
    public Surface Canvas = EmptySurface;
    public int X, Y;
    public bool Visible = true;
    public double Opacity = 1;
    public BlendMode Blend = BlendMode.Normal;
    public TextProps? Text;

    /// <summary>
    /// Optional live-preview renderer used by tools: draws the whole layer in document space
    /// instead of the stored surface. May be called from several threads at once (each with
    /// its own canvas), so it must only read shared state.
    /// </summary>
    public Action<SKCanvas>? Render;

    public bool IsText => Text != null;
    public int Width => Canvas.Width;
    public int Height => Canvas.Height;
    public RectI Rect => new(X, Y, Canvas.Width, Canvas.Height);

    /// <summary>A copy for a history snapshot: same identity, shared (immutable) surface.</summary>
    public Layer Snapshot() => new()
    {
        Id = Id, Name = Name, Canvas = Canvas, X = X, Y = Y, Visible = Visible,
        Opacity = Opacity, Blend = Blend, Text = Text,
    };

    /// <summary>A new layer (new identity) sharing this one's pixels.</summary>
    public Layer Duplicate(string name)
    {
        var l = Snapshot();
        l.Id = Interlocked.Increment(ref _uid);
        l.Name = name;
        return l;
    }

    /// <summary>Replace the surface with a private copy that is safe to draw into.</summary>
    public Surface Mutable() => Canvas = Canvas.Clone();

    /// <summary>Grow (always copying) the surface so it covers the given document-space rect.</summary>
    public Surface CoverRect(double x0, double y0, double x1, double y1)
    {
        int rx0 = (int)Math.Floor(x0), ry0 = (int)Math.Floor(y0);
        int rx1 = (int)Math.Ceiling(x1), ry1 = (int)Math.Ceiling(y1);
        if (ReferenceEquals(Canvas, EmptySurface))
        {
            int ew = Math.Max(1, rx1 - rx0), eh = Math.Max(1, ry1 - ry0);
            Canvas = new Surface(ew, eh, clear: true);
            X = rx0;
            Y = ry0;
            return Canvas;
        }
        int lx0 = Math.Min(X, rx0);
        int ly0 = Math.Min(Y, ry0);
        int lx1 = Math.Max(X + Canvas.Width, rx1);
        int ly1 = Math.Max(Y + Canvas.Height, ry1);
        if (lx0 == X && ly0 == Y && lx1 == X + Canvas.Width && ly1 == Y + Canvas.Height)
            return Mutable();

        int nw = lx1 - lx0, nh = ly1 - ly0;
        int dx = X - lx0, dy = Y - ly0;
        int ow = Canvas.Width, oh = Canvas.Height;
        var next = new Surface(nw, nh, clear: false);
        next.CopyFrom(Canvas, dx, dy);
        // Clear only the newly added border strips instead of zeroing the entire surface.
        if (dy > 0) next.Clear(new RectI(0, 0, nw, dy));
        int bot = dy + oh;
        if (bot < nh) next.Clear(new RectI(0, bot, nw, nh - bot));
        if (dx > 0) next.Clear(new RectI(0, dy, dx, oh));
        int right = dx + ow;
        if (right < nw) next.Clear(new RectI(right, dy, nw - right, oh));
        Canvas = next;
        X = lx0;
        Y = ly0;
        return Canvas;
    }

    /// <summary>Get a fresh surface covering the whole document, ready for painting at offset (-X, -Y).</summary>
    public Surface PrepareForPaint(Doc doc)
    {
        if (IsText) Rasterize();
        return CoverRect(0, 0, doc.Width, doc.Height);
    }

    public void Rasterize() => Text = null;

    public bool ContainsPoint(double px, double py) => px >= X && py >= Y && px < X + Width && py < Y + Height;

    public int AlphaAt(double px, double py)
    {
        int lx = (int)Math.Floor(px - X), ly = (int)Math.Floor(py - Y);
        return (int)(Canvas.GetPixel(lx, ly) >> 24);
    }

    /// <summary>A fresh w×h surface showing just this layer's pixels in document space (ignoring opacity).</summary>
    public Surface DocCanvas(int w, int h)
    {
        if (ReferenceEquals(Canvas, EmptySurface)) return new Surface(w, h, clear: true);
        if (X == 0 && Y == 0 && Canvas.Width == w && Canvas.Height == h) return Canvas.Clone();
        return Canvas.Crop(-X, -Y, w, h);
    }

    /// <summary>Read-only w×h surface in document space; avoids copying when already aligned.</summary>
    internal Surface DocCanvasReadOnly(int w, int h)
    {
        if (X == 0 && Y == 0 && Canvas.Width == w && Canvas.Height == h) return Canvas;
        return DocCanvas(w, h);
    }

    /// <summary>Re-render a text layer's surface from its text properties.</summary>
    public void RenderText()
    {
        if (Text != null) Canvas = TextRenderer.Render(Text);
    }
}
