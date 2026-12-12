using System.Windows.Input;
using Easel.Core;
using SkiaSharp;

namespace Easel.Tools;

/// <summary>A pointer position: document coordinates, viewport (device-pixel) coordinates and pen pressure.</summary>
public readonly record struct Pt(double X, double Y, double Sx, double Sy, double Pressure = 1);

public readonly record struct Mods(bool Shift, bool Ctrl, bool Alt);

public enum OptKind { Range, Check, Select, Segmented, Button, Info, Sep }

/// <summary>One control in a tool's options bar; it also holds the current value.</summary>
public sealed class Opt
{
    public OptKind Kind;
    public string Id = "", Label = "", Unit = "", Title = "";
    public double Min, Max, Num;
    public bool On;
    public string Str = "";
    public (string Value, string Label)[] Choices = [];
    public Action<MainWindow>? Action;
    public bool Primary;
    public Func<MainWindow, string>? Text;

    public static Opt Range(string id, string label, double min, double max, double value, string unit = "") =>
        new() { Kind = OptKind.Range, Id = id, Label = label, Min = min, Max = max, Num = value, Unit = unit };
    public static Opt Check(string id, string label, bool value) => new() { Kind = OptKind.Check, Id = id, Label = label, On = value };
    public static Opt Select(string id, string label, string value, params (string, string)[] choices) =>
        new() { Kind = OptKind.Select, Id = id, Label = label, Str = value, Choices = choices };
    public static Opt Segmented(string id, string value, string title, params (string, string)[] choices) =>
        new() { Kind = OptKind.Segmented, Id = id, Str = value, Title = title, Choices = choices };
    public static Opt Button(string label, Action<MainWindow> action, bool primary = false) =>
        new() { Kind = OptKind.Button, Label = label, Action = action, Primary = primary };
    public static Opt Info(string id, Func<MainWindow, string> text) => new() { Kind = OptKind.Info, Id = id, Text = text };
    public static Opt Sep() => new() { Kind = OptKind.Sep };
}

public abstract class Tool
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public virtual string Hotkey => "";
    public virtual string Icon => Id;
    public virtual string Hint => "";
    public virtual Cursor Cursor => Cursors.Cross;
    /// <summary>Show a circle the size of the brush under the pointer.</summary>
    public virtual bool BrushCursor => false;
    /// <summary>Not shown in the toolbar (free transform).</summary>
    public virtual bool Hidden => false;

    public Opt[] Options = [];

    public Opt? Find(string id)
    {
        var opts = Options;
        for (int i = 0; i < opts.Length; i++)
            if (opts[i].Id == id) return opts[i];
        return null;
    }
    public double N(string id) => Find(id)?.Num ?? 0;
    public bool B(string id) => Find(id)?.On ?? false;
    public string S(string id) => Find(id)?.Str ?? "";

    public virtual void Down(Pt p, Mods m, MainWindow app) { }
    public virtual void Move(Pt p, Mods m, MainWindow app) { }
    public virtual void Up(Pt p, Mods m, MainWindow app) { }
    public virtual void Hover(Pt p, Mods m, MainWindow app) { }
    /// <summary>True when this tool currently has a viewport overlay to draw.</summary>
    public virtual bool HasOverlay(MainWindow app) => false;
    /// <summary>Draw tool feedback over the viewport, in device pixels.</summary>
    public virtual void Overlay(SKCanvas c, MainWindow app) { }
    /// <summary>Returns true when the key was handled.</summary>
    public virtual bool Key(Key key, Mods m, MainWindow app) => false;
    public virtual void Cancel(MainWindow app) { }
    public virtual void Activate(MainWindow app) { }
    public virtual void Deactivate(MainWindow app) => Cancel(app);
}

public static class ToolUtil
{
    public static readonly (string, string)[] SelModes = [("replace", "New"), ("add", "Add"), ("subtract", "Subtract"), ("intersect", "Intersect")];

    public static Opt SelModeOpt() =>
        Opt.Segmented("mode", "replace", "Selection mode (or hold Shift = add, Alt = subtract)", SelModes);

    public static SelMode SelModeFor(Mods m, Tool t)
    {
        if (m.Shift && m.Alt) return SelMode.Intersect;
        if (m.Shift) return SelMode.Add;
        if (m.Alt) return SelMode.Subtract;
        return t.S("mode") switch { "add" => SelMode.Add, "subtract" => SelMode.Subtract, "intersect" => SelMode.Intersect, _ => SelMode.Replace };
    }

    public static (double X, double Y, double W, double H) NormRect(Pt a, Pt b) =>
        (Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));

    /// <summary>Constrain b relative to a: a square box, or 45° steps for lines.</summary>
    public static Pt Constrain(Pt a, Pt b, bool angles = false)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        if (angles)
        {
            double ang = Math.Round(Math.Atan2(dy, dx) / (Math.PI / 4)) * (Math.PI / 4);
            double len = Math.Sqrt(dx * dx + dy * dy);
            return b with { X = a.X + Math.Cos(ang) * len, Y = a.Y + Math.Sin(ang) * len };
        }
        double m = Math.Max(Math.Abs(dx), Math.Abs(dy));
        return b with { X = a.X + (dx < 0 ? -m : m), Y = a.Y + (dy < 0 ? -m : m) };
    }

    /// <summary>The active layer, or null (with a hint) if it cannot be painted on.</summary>
    public static Layer? RequireLayer(MainWindow app, bool paint = false)
    {
        var l = app.Doc?.ActiveLayer;
        if (l == null) return null;
        if (paint && !l.Visible)
        {
            app.Toast("The active layer is hidden — show it before painting.");
            return null;
        }
        return l;
    }

    public static Layer? PickLayer(Doc d, Pt p)
    {
        for (int i = d.Layers.Count - 1; i >= 0; i--)
        {
            var l = d.Layers[i];
            if (l.Visible && l.AlphaAt(p.X, p.Y) > 10) return l;
        }
        return null;
    }

    /// <summary>Dashed black / white outline for in-progress selections.</summary>
    public static void StrokeAnts(SKCanvas c, double scale, Action<SKPaint> draw)
    {
        using var paint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = (float)Math.Max(1, Math.Round(scale)), Color = SKColors.Black, IsAntialias = true };
        draw(paint);
        paint.Color = SKColors.White;
        float dash = (float)(4 * scale);
        using var effect = SKPathEffect.CreateDash([dash, dash], 0);
        paint.PathEffect = effect;
        draw(paint);
    }

    /// <summary>A line with a dark halo so it reads on any background.</summary>
    public static void HaloLine(SKCanvas c, SKPoint a, SKPoint b, double scale, SKColor? color = null)
    {
        using var paint = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = (float)(3 * scale), Color = SKColors.Black.WithAlpha(160), IsAntialias = true };
        c.DrawLine(a, b, paint);
        paint.StrokeWidth = (float)scale;
        paint.Color = color ?? SKColors.White;
        c.DrawLine(a, b, paint);
    }

    /// <summary>Rasterise an antialiased filled shape into a document-sized selection mask.</summary>
    public static unsafe Mask ShapeMask(Doc d, SKRect bounds, Action<SKCanvas, SKPaint> fill)
    {
        var r = RectI.Outset(bounds.Left - 1, bounds.Top - 1, bounds.Right + 1, bounds.Bottom + 1).Intersect(d.Bounds);
        var mask = new Mask(d.Width, d.Height);
        if (r.IsEmpty) return mask;
        fixed (byte* mp = mask.Data)
        {
            var info = new SKImageInfo(r.W, r.H, SKColorType.Alpha8, SKAlphaType.Premul);
            byte* dst = mp + (long)r.Y * d.Width + r.X;
            using var sk = SKSurface.Create(info, (IntPtr)dst, d.Width);
            if (sk != null)
            {
                sk.Canvas.Translate(-r.X, -r.Y);
                using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill };
                fill(sk.Canvas, paint);
                return mask;
            }
        }
        var s = new Surface(r.W, r.H);
        using (var sk = s.OpenCanvas())
        {
            sk.Canvas.Translate(-r.X, -r.Y);
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill };
            fill(sk.Canvas, paint);
        }
        return Mask.FromAlpha(s, r.X, r.Y, d.Width, d.Height);
    }

    public static SKPath Polygon(IReadOnlyList<SKPoint> pts, bool close)
    {
        using var b = new SKPathBuilder();
        if (pts.Count > 0)
        {
            b.MoveTo(pts[0]);
            for (int i = 1; i < pts.Count; i++) b.LineTo(pts[i]);
            if (close) b.Close();
        }
        return b.Detach();
    }

    /// <summary>Analytical 4-segment SelInfo for an axis-aligned rectangle (O(1) vs 4.8 ms Mask.Analyze).</summary>
    public static SelInfo RectSelInfo(RectI r) => Mask.SelInfoFromRect(r);

    /// <summary>Shift a SelInfo by (dx, dy) in O(Segs) when the shifted selection stays inside doc bounds.</summary>
    public static SelInfo? TryShiftSelInfo(SelInfo? info, int dx, int dy, RectI docBounds)
    {
        if (info == null) return null;
        var nb = info.Bounds.Offset(dx, dy);
        var nc = info.CoverBounds.Offset(dx, dy);
        if (!docBounds.Contains(nc) || !docBounds.Contains(nb)) return null;
        var src = info.Segs;
        var dst = new int[src.Length];
        for (int i = 0; i + 3 < src.Length; i += 4)
        {
            dst[i] = src[i] + dx;
            dst[i + 1] = src[i + 1] + dy;
            dst[i + 2] = src[i + 2] + dx;
            dst[i + 3] = src[i + 3] + dy;
        }
        return new SelInfo { Bounds = nb, CoverBounds = nc, Segs = dst };
    }
}
