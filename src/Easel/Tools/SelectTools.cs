using System.Windows.Input;
using Easel.Core;
using SkiaSharp;

namespace Easel.Tools;

/// <summary>Rectangular and elliptical marquee selection.</summary>
public sealed class MarqueeTool : Tool
{
    private readonly bool _ellipse;
    private (Pt A, Pt B, SelMode Mode, bool ShiftAtStart)? _s;
    private int _lastW = -1, _lastH = -1;

    public MarqueeTool(bool ellipse)
    {
        _ellipse = ellipse;
        Options = [ToolUtil.SelModeOpt()];
    }

    public override string Id => _ellipse ? "ellipse" : "marquee";
    public override string Name => _ellipse ? "Ellipse Select" : "Rectangle Select";
    public override string Hotkey => "M";
    public override string Hint => "Drag to select. Shift = add, Alt = subtract, Shift+Alt = intersect. Hold Shift while dragging for a square/circle. Click to deselect.";

    public override bool HasOverlay(MainWindow app) => _s != null;

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        _s = (p, p, ToolUtil.SelModeFor(m, this), m.Shift);
        _lastW = _lastH = -1;
    }

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        if (_s is not { } s) return;
        _s = s with { B = m.Shift && !s.ShiftAtStart ? ToolUtil.Constrain(s.A, p) : p };
        var r = Rect();
        if (r.W != _lastW || r.H != _lastH)
        {
            _lastW = r.W;
            _lastH = r.H;
            app.SetInfo($"W: {r.W}  H: {r.H}");
        }
    }

    private RectI Rect()
    {
        var s = _s!.Value;
        var r = ToolUtil.NormRect(s.A, s.B);
        int x = (int)Math.Round(r.X), y = (int)Math.Round(r.Y);
        return new RectI(x, y, (int)Math.Round(r.X + r.W) - x, (int)Math.Round(r.Y + r.H) - y);
    }

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        if (_s is not { } s) return;
        var r = Rect();
        _s = null;
        var d = app.Doc!;
        if (r.W < 1 || r.H < 1)
        {
            if (s.Mode == SelMode.Replace && d.Selection != null) { d.SetSelection(null); d.Commit("Deselect", dirty: RectI.Empty); }
            return;
        }
        if (!_ellipse && s.Mode == SelMode.Replace)
        {
            var cr = r.Intersect(d.Bounds);
            if (cr.IsEmpty) d.SetSelection(null);
            else d.SetSelection(Mask.FromRect(d.Width, d.Height, cr), ToolUtil.RectSelInfo(cr));
            d.Commit("Rectangular Select", dirty: RectI.Empty);
            return;
        }
        Mask shape = _ellipse
            ? ToolUtil.ShapeMask(d, new SKRect(r.X, r.Y, r.Right, r.Bottom), (c, paint) => c.DrawOval(new SKRect(r.X, r.Y, r.Right, r.Bottom), paint))
            : Mask.FromRect(d.Width, d.Height, r);
        d.SetSelection(Mask.Combine(d.Selection, shape, s.Mode));
        d.Commit(_ellipse ? "Elliptical Select" : "Rectangular Select", dirty: RectI.Empty);
    }

    public override void Overlay(SKCanvas c, MainWindow app)
    {
        if (_s == null) return;
        var r = Rect();
        var a = app.ToScreen(r.X, r.Y);
        double z = app.Doc!.View.Zoom;
        float x = MathF.Round(a.X) + 0.5f, y = MathF.Round(a.Y) + 0.5f;
        var rect = new SKRect(x, y, x + (float)Math.Round(r.W * z), y + (float)Math.Round(r.H * z));
        ToolUtil.StrokeAnts(c, app.Ui, paint =>
        {
            if (_ellipse) c.DrawOval(rect, paint); else c.DrawRect(rect, paint);
        });
    }

    public override void Cancel(MainWindow app) => _s = null;
}

public sealed class LassoTool : Tool
{
    private List<Pt>? _pts;
    private SelMode _mode;
    private SKPoint[] _screenBuf = [];

    public LassoTool() => Options = [ToolUtil.SelModeOpt()];

    public override string Id => "lasso";
    public override string Name => "Lasso";
    public override string Hotkey => "L";
    public override string Hint => "Drag a freehand outline. Shift = add, Alt = subtract.";

    public override bool HasOverlay(MainWindow app) => _pts != null && _pts.Count >= 2;

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        _pts = [p];
        _mode = ToolUtil.SelModeFor(m, this);
    }

    public override void Move(Pt p, Mods m, MainWindow app)
    {
        if (_pts == null) return;
        var last = _pts[^1];
        double dx = p.X - last.X, dy = p.Y - last.Y;
        double minD = 2.0 / app.Doc!.View.Zoom;
        if (dx * dx + dy * dy >= minD * minD) _pts.Add(p);
    }

    public override void Up(Pt p, Mods m, MainWindow app)
    {
        var pts = _pts;
        _pts = null;
        if (pts == null) return;
        var d = app.Doc!;
        if (pts.Count < 3)
        {
            if (_mode == SelMode.Replace && d.Selection != null) { d.SetSelection(null); d.Commit("Deselect", dirty: RectI.Empty); }
            return;
        }
        var skPts = new SKPoint[pts.Count];
        for (int i = 0; i < pts.Count; i++) skPts[i] = new SKPoint((float)pts[i].X, (float)pts[i].Y);
        using var path = ToolUtil.Polygon(skPts, close: true);
        var shape = ToolUtil.ShapeMask(d, path.Bounds, (c, paint) => c.DrawPath(path, paint));
        d.SetSelection(Mask.Combine(d.Selection, shape, _mode));
        d.Commit("Lasso", dirty: RectI.Empty);
    }

    public override void Overlay(SKCanvas c, MainWindow app)
    {
        if (_pts == null || _pts.Count < 2) return;
        int n = _pts.Count;
        if (_screenBuf.Length < n) _screenBuf = new SKPoint[Math.Max(64, n * 2)];
        var v = app.Doc!.View;
        double vx = v.X, vy = v.Y, vz = v.Zoom;
        for (int i = 0; i < n; i++)
        {
            var q = _pts[i];
            _screenBuf[i] = new SKPoint((float)(vx + q.X * vz), (float)(vy + q.Y * vz));
        }
        var span = _screenBuf.AsSpan(0, n);
        using var pb = new SKPathBuilder();
        pb.MoveTo(span[0]);
        for (int i = 1; i < n; i++) pb.LineTo(span[i]);
        using var path = pb.Detach();
        ToolUtil.StrokeAnts(c, app.Ui, paint => c.DrawPath(path, paint));
    }

    public override void Cancel(MainWindow app) => _pts = null;
}

public sealed class WandTool : Tool
{
    public WandTool() => Options =
    [
        ToolUtil.SelModeOpt(),
        Opt.Range("tolerance", "Tolerance", 0, 255, 32),
        Opt.Check("contiguous", "Contiguous", true),
        Opt.Check("sampleAll", "Sample all layers", false),
    ];

    public override string Id => "wand";
    public override string Name => "Magic Wand";
    public override string Hotkey => "W";
    public override string Hint => "Click to select similar colours. Shift = add, Alt = subtract.";

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        var d = app.Doc!;
        int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
        if (x < 0 || y < 0 || x >= d.Width || y >= d.Height || d.ActiveLayer is not { } l) return;
        bool sampleAll = B("sampleAll");
        Mask mask = sampleAll
            ? SurfaceOps.FloodMask(d.Composite(), x, y, (int)N("tolerance"), B("contiguous"), out _, 0, 0, d.Width, d.Height)
            : SurfaceOps.FloodMask(l.Canvas, x, y, (int)N("tolerance"), B("contiguous"), out _, l.X, l.Y, d.Width, d.Height);
        d.SetSelection(Mask.Combine(d.Selection, mask, ToolUtil.SelModeFor(m, this)));
        d.Commit("Magic Wand", dirty: RectI.Empty);
    }
}

public sealed class EyedropperTool : Tool
{
    public EyedropperTool() => Options = [Opt.Check("sampleAll", "Sample all layers", true)];

    public override string Id => "eyedropper";
    public override string Name => "Eyedropper";
    public override string Hotkey => "I";
    public override string Hint => "Click to pick the foreground colour. Alt+click picks the background colour.";

    public override void Down(Pt p, Mods m, MainWindow app) => Pick(p, m, app);
    public override void Move(Pt p, Mods m, MainWindow app) => Pick(p, m, app);

    private void Pick(Pt p, Mods m, MainWindow app)
    {
        if (app.PickColor(p, B("sampleAll")) is not { } c) return;
        if (m.Alt) app.Bg = c; else app.Fg = c;
        app.UpdateColors();
    }
}

public sealed class HandTool : Tool
{
    public HandTool() => Options =
    [
        Opt.Button("Fit Screen", app => app.Run("fitScreen")),
        Opt.Button("100%", app => app.Run("actualPixels")),
    ];

    public override string Id => "hand";
    public override string Name => "Hand";
    public override string Hotkey => "H";
    public override Cursor Cursor => Cursors.Hand;
    public override string Hint => "Drag to pan. Hold Space with any tool to pan temporarily.";
}

public sealed class ZoomTool : Tool
{
    public ZoomTool() => Options =
    [
        Opt.Button("Fit Screen", app => app.Run("fitScreen")),
        Opt.Button("100%", app => app.Run("actualPixels")),
    ];

    public override string Id => "zoom";
    public override string Name => "Zoom";
    public override string Hotkey => "Z";
    public override string Hint => "Click to zoom in, Alt+click to zoom out. The mouse wheel also zooms.";

    public override void Down(Pt p, Mods m, MainWindow app) => app.ZoomStep(m.Alt ? -1 : 1, p.Sx, p.Sy);
}

public sealed class TextTool : Tool
{
    private bool _fontsLoaded;

    public TextTool()
    {
        Options =
        [
            Opt.Select("font", "Font", "Arial", ("Arial", "Arial")),
            Opt.Range("size", "Size", 4, 400, 48, "px"),
            Opt.Check("bold", "Bold", false),
            Opt.Check("italic", "Italic", false),
        ];
    }

    /// <summary>Listing every installed font takes a while, so it waits until the tool is first used rather than slowing startup.</summary>
    public override void Activate(MainWindow app)
    {
        if (_fontsLoaded) return;
        _fontsLoaded = true;
        var fonts = TextRenderer.InstalledFonts();
        var font = Find("font")!;
        font.Choices = fonts.Select(f => (f, f)).ToArray();
        if (!fonts.Contains(font.Str) && fonts.Length > 0) font.Str = fonts[0];
    }

    public override string Id => "text";
    public override string Name => "Text";
    public override string Hotkey => "T";
    public override Cursor Cursor => Cursors.IBeam;
    public override string Hint => "Click to add text, or click an existing text layer to edit it.";

    public override void Down(Pt p, Mods m, MainWindow app)
    {
        var d = app.Doc!;
        Layer? hit = null;
        for (int i = d.Layers.Count - 1; i >= 0 && hit == null; i--)
        {
            var l = d.Layers[i];
            if (l.IsText && l.Visible && l.ContainsPoint(p.X, p.Y)) hit = l;
        }
        // The dialog is modal; open it once this pointer event has been fully handled.
        app.Dispatcher.BeginInvoke(() => app.ShowTextDialog(hit, p));
    }
}
