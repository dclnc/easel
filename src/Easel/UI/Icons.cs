using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Easel.UI;

/// <summary>
/// The app's 24×24 stroke icons as WPF vector shapes. Rendered directly in
/// OnRender via a lightweight FrameworkElement (zero Viewbox / Canvas / Path / Binding subtrees).
/// </summary>
public static class Icons
{
    private readonly record struct IconPart(Geometry Geo, bool Dashed, bool FadeFill);

    private static readonly Dictionary<string, string[]> Defs = new()
    {
        ["move"] = ["P:M12 3v18M3 12h18M12 3 9.5 5.5M12 3l2.5 2.5M12 21l-2.5-2.5M12 21l2.5-2.5M3 12l2.5-2.5M3 12l2.5 2.5M21 12l-2.5-2.5M21 12l-2.5 2.5"],
        ["marquee"] = ["R:4,5,16,14~"],
        ["ellipse"] = ["E:12,12,9,7~"],
        ["lasso"] = ["P:M8.5 17.4C5 16.6 3 14.4 3 11.8 3 8 7.1 5 12 5s9 3 9 6.6-3.9 6-8.6 6c-1.4 0-2.7-.2-3.9-.6", "C:8,17.6,1.6", "P:M7.4 19.1c0 1.2-.6 2.1-1.8 2.9"],
        ["wand"] = ["P:M4 20 14.5 9.5", "P:M13 8l3 3", "P:M17 2.5v3M20.5 4 18.5 6M21.5 9h-3M12.5 4l1.5 1.5"],
        ["crop"] = ["P:M6 2v14a2 2 0 0 0 2 2h14", "P:M2 6h14a2 2 0 0 1 2 2v14"],
        ["eyedropper"] = ["P:M2.5 21.5l1-4 9.3-9.3 3 3-9.3 9.3z", "P:M14 6l3-3a2.1 2.1 0 0 1 3 3l-3 3", "P:M11.5 5.5l7 7"],
        ["brush"] = ["P:M19.5 2.5l2 2-9 9.5-2.5-2.5z", "P:M9.5 12.5c-2.5-.5-4.5 1-5 3.2-.4 1.7-1 3.3-2.5 4.3 3 .8 7 .4 8.6-2.6.8-1.4.6-3.4-1.1-4.9z"],
        ["eraser"] = ["P:M7 21l-4.3-4.3a1 1 0 0 1 0-1.4l9.6-9.6a1 1 0 0 1 1.4 0l5.6 5.6a1 1 0 0 1 0 1.4L11 21", "P:M22 21H7", "P:M5 11l9 9"],
        ["clone"] = ["P:M10 3h4v5.5l4 2.5V14H6v-3l4-2.5z", "P:M5 17h14v4H5z"],
        ["bucket"] = ["P:M19 11l-8-8-8.6 8.6a2 2 0 0 0 0 2.8l5.2 5.2a2 2 0 0 0 2.8 0L19 11Z", "P:M5 2l5 5", "P:M2 13h15", "P:M22 20a2 2 0 1 1-4 0c0-1.6 1.7-2.4 2-4 .3 1.6 2 2.4 2 4Z"],
        ["gradient"] = ["R:3,4,18,16,2#"],
        ["text"] = ["P:M4 7V4h16v3", "P:M12 4v16", "P:M9 20h6"],
        ["shape"] = ["R:3,3,11,11,1", "C:15.5,15.5,5.5"],
        ["hand"] = ["P:M8 13V5.5a1.5 1.5 0 0 1 3 0V11M11 10.5V4a1.5 1.5 0 0 1 3 0v6.5M14 10.5V5.5a1.5 1.5 0 0 1 3 0V12M17 9.5a1.5 1.5 0 0 1 3 0V15a7 7 0 0 1-7 7h-1.5a6.5 6.5 0 0 1-5.2-2.6L3.3 15.2a1.5 1.5 0 0 1 2.3-1.9L8 16"],
        ["zoom"] = ["C:10.5,10.5,6.5", "P:M21 21l-5.5-5.5M10.5 7.5v6M7.5 10.5h6"],
        ["swap"] = ["P:M7 5h8a4 4 0 0 1 4 4v8", "P:M16 14l3 3 3-3", "P:M10 2l-3 3 3 3"],
        ["newLayer"] = ["R:4,4,16,16,2", "P:M12 8v8M8 12h8"],
        ["duplicate"] = ["R:8,8,13,13,2", "P:M16 8V5a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h3"],
        ["trash"] = ["P:M3 6h18M8 6V4h8v2M6 6l1 15h10l1-15"],
        ["up"] = ["P:M6 15l6-6 6 6"],
        ["down"] = ["P:M6 9l6 6 6-6"],
        ["eye"] = ["P:M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12Z", "C:12,12,3"],
        ["eyeOff"] = ["P:M3 3l18 18", "P:M10.6 5.1A10 10 0 0 1 12 5c6.4 0 10 7 10 7a17 17 0 0 1-2.7 3.6M6.6 6.6C3.8 8.4 2 12 2 12s3.6 7 10 7a9.7 9.7 0 0 0 5.4-1.6"],
        ["merge"] = ["P:M8 3v5l4 4 4-4V3", "P:M12 12v9", "P:M8 17l4 4 4-4"],
        ["close"] = ["P:M18 6 6 18M6 6l12 12"],
        ["file"] = ["P:M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z", "P:M14 2v6h6M12 12v6M9 15h6"],
        ["folder"] = ["P:M3 6a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"],
        ["image"] = ["R:3,3,18,18,2", "C:9,9,2", "P:M21 15l-5-5L5 21"],
        ["reset"] = ["R:3,3,11,11,1", "R:10,10,11,11,1"],
        ["undo"] = ["P:M9 5 3 11 9 17 M3 11 H14 Q21 11 21 19"],
        ["redo"] = ["P:M15 5 21 11 15 17 M21 11 H10 Q3 11 3 19"],
        ["minus"] = ["P:M5 12 H19"],
        ["plus"] = ["P:M5 12 H19 M12 5 V19"],
        ["fit"] = ["P:M3 9 V4 H9 M15 4 H21 V9 M21 15 V20 H15 M9 20 H3 V15", "R:7,8,10,8,1"],
    };

    private static readonly Dictionary<string, IconPart[]> Cache = [];
    private static readonly DashStyle Dash = CreateDash();
    private static readonly Brush FadeMask = CreateFadeMask();
    private static readonly ConditionalWeakTable<Brush, PenPair> PenCache = new();

    private sealed class PenPair(Pen solid, Pen dashed)
    {
        public readonly Pen Solid = solid;
        public readonly Pen Dashed = dashed;
    }

    private static DashStyle CreateDash()
    {
        var d = new DashStyle([3 / 1.7, 2.2 / 1.7 + 1], 0);
        d.Freeze();
        return d;
    }

    private static Brush CreateFadeMask()
    {
        var b = new LinearGradientBrush(Colors.White, Color.FromArgb(40, 255, 255, 255), 0);
        b.Freeze();
        return b;
    }

    private static PenPair GetPens(Brush fg)
    {
        if (PenCache.TryGetValue(fg, out var pair)) return pair;
        var solid = new Pen(fg, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var dashed = new Pen(fg, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round, DashStyle = Dash };
        if (fg.IsFrozen) { solid.Freeze(); dashed.Freeze(); }
        pair = new PenPair(solid, dashed);
        PenCache.AddOrUpdate(fg, pair);
        return pair;
    }

    private static IconPart Parse(string part)
    {
        bool dashed = part.EndsWith('~');
        bool fade = part.EndsWith('#');
        string body = part[2..].TrimEnd('~', '#');
        Geometry g;
        if (part[0] == 'P') g = Geometry.Parse(body);
        else
        {
            var n = body.Split(',').Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            g = part[0] switch
            {
                'R' => new RectangleGeometry(new Rect(n[0], n[1], n[2], n[3]), n.Length > 4 ? n[4] : 0, n.Length > 4 ? n[4] : 0),
                'C' => new EllipseGeometry(new Point(n[0], n[1]), n[2], n[2]),
                _ => new EllipseGeometry(new Point(n[0], n[1]), n[2], n[3]),
            };
        }
        g.Freeze();
        return new IconPart(g, dashed, fade);
    }

    private static IconPart[]? GetParts(string name)
    {
        if (Cache.TryGetValue(name, out var parts)) return parts;
        if (!Defs.TryGetValue(name, out var raw)) return null;
        parts = new IconPart[raw.Length];
        for (int i = 0; i < raw.Length; i++) parts[i] = Parse(raw[i]);
        Cache[name] = parts;
        return parts;
    }

    private sealed class IconElement : FrameworkElement
    {
        private IconPart[]? _parts;
        private ScaleTransform _scale;

        static IconElement()
        {
            // Re-render automatically whenever inherited TextElement.Foreground changes (e.g. button hover/checked).
            TextElement.ForegroundProperty.OverrideMetadata(typeof(IconElement),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));
        }

        public IconElement(string name, double size)
        {
            Width = size;
            Height = size;
            IsHitTestVisible = false;
            _parts = GetParts(name);
            _scale = new ScaleTransform(size / 24.0, size / 24.0);
            _scale.Freeze();
        }

        public void SetIcon(string name)
        {
            var next = GetParts(name);
            if (ReferenceEquals(_parts, next)) return;
            _parts = next;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (_parts == null) return;
            var fg = TextElement.GetForeground(this);
            if (fg == null) return;
            var pens = GetPens(fg);
            dc.PushTransform(_scale);
            for (int i = 0; i < _parts.Length; i++)
            {
                ref readonly var p = ref _parts[i];
                var pen = p.Dashed ? pens.Dashed : pens.Solid;
                if (p.FadeFill)
                {
                    dc.PushOpacityMask(FadeMask);
                    dc.DrawGeometry(fg, pen, p.Geo);
                    dc.Pop();
                }
                else
                {
                    dc.DrawGeometry(null, pen, p.Geo);
                }
            }
            dc.Pop();
        }
    }

    /// <summary>A lightweight icon element that inherits the surrounding text foreground colour.</summary>
    public static FrameworkElement Make(string name, double size = 18) => new IconElement(name, size);

    /// <summary>Swap the icon rendered by an existing element returned from <see cref="Make"/> in place.</summary>
    public static void Set(FrameworkElement el, string name)
    {
        if (el is IconElement ie) ie.SetIcon(name);
    }
}
