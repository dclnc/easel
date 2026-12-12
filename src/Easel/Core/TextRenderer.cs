using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Easel.Core;

/// <summary>
/// Rasterises text layers with the Windows text stack (DirectWrite via WPF), which gives
/// proper shaping, font fallback and bold / italic simulation for any installed font.
/// Must be called on an STA thread.
/// </summary>
public static class TextRenderer
{
    /// <summary>Fonts offered first in pickers; the rest of the installed fonts follow.</summary>
    public static readonly string[] CommonFonts =
    [
        "Arial", "Helvetica", "Verdana", "Tahoma", "Trebuchet MS", "Segoe UI", "Georgia",
        "Times New Roman", "Garamond", "Courier New", "Consolas", "Impact", "Comic Sans MS",
    ];

    private static readonly string[] LineSeps = ["\r\n", "\n", "\r"];
    private static readonly ConcurrentDictionary<(string Font, bool Bold, bool Italic), Typeface> TypefaceCache = new();

    private static string[]? _fonts;

    /// <summary>Common fonts that are installed, followed by every other installed family.</summary>
    public static string[] InstalledFonts()
    {
        if (_fonts != null) return _fonts;
        var all = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Fonts.SystemFontFamilies)
            {
                var name = f.Source;
                if (!string.IsNullOrWhiteSpace(name) && !name.Contains('#')) all.Add(name);
            }
        }
        catch { /* font enumeration can fail on broken font caches; fall back to the common list */ }
        var list = new List<string>(CommonFonts.Length + all.Count);
        if (all.Count == 0)
        {
            list.AddRange(CommonFonts);
        }
        else
        {
            foreach (var c in CommonFonts)
                if (all.Remove(c)) list.Add(c);
            list.AddRange(all);
        }
        return _fonts = list.ToArray();
    }

    /// <summary>Map generic CSS-style family names (serif, sans-serif, monospace…) onto real Windows fonts.</summary>
    public static string MapFont(string? font) => (font ?? "").Trim().Trim('"', '\'') switch
    {
        "" or "sans-serif" => "Arial",
        "system-ui" => "Segoe UI",
        "serif" => "Times New Roman",
        "monospace" => "Consolas",
        "cursive" => "Comic Sans MS",
        "Helvetica" => "Arial",
        var f => f,
    };

    private static Typeface GetTypeface(string mappedFont, bool bold, bool italic) =>
        TypefaceCache.GetOrAdd((mappedFont, bold, italic), static k => new Typeface(
            new FontFamily(k.Font + ", Segoe UI, Arial"),
            k.Italic ? FontStyles.Italic : FontStyles.Normal,
            k.Bold ? FontWeights.Bold : FontWeights.Normal,
            FontStretches.Normal));

    public static Surface Render(TextProps t)
    {
        double size = Math.Clamp(t.Size, 1, 2000);
        string text = t.Text ?? "";
        string[] lines = text.Length == 0 ? [""] : text.Split(LineSeps, StringSplitOptions.None);
        int lh = (int)Math.Round(size * 1.25);
        int pad = (int)Math.Ceiling(size * 0.3);

        var formatted = new FormattedText?[lines.Length];
        var widths = new double[lines.Length];
        double maxW = 1;
        bool hasNonEmpty = false;

        Typeface? typeface = null;
        SolidColorBrush? brush = null;

        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            if (!hasNonEmpty)
            {
                hasNonEmpty = true;
                typeface = GetTypeface(MapFont(t.Font), t.Bold, t.Italic);
                brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(t.Color.R, t.Color.G, t.Color.B));
                brush.Freeze();
            }
            var ft = new FormattedText(lines[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface!, size, brush!, null, TextFormattingMode.Ideal, 1.0);
            formatted[i] = ft;
            widths[i] = ft.WidthIncludingTrailingWhitespace;
            if (widths[i] > maxW) maxW = widths[i];
        }

        int w = (int)Math.Ceiling(maxW) + pad * 2, h = lh * lines.Length + pad * 2;
        // Keep absurd sizes from exhausting memory; the text is simply clipped.
        w = Math.Clamp(w, 1, Limits.MaxDim);
        h = Math.Clamp(h, 1, Limits.MaxDim);
        while ((long)w * h > Limits.MaxArea) { if (w >= h) w = Math.Max(1, w / 2); else h = Math.Max(1, h / 2); }

        if (!hasNonEmpty)
        {
            var empty = new Surface(w, h, clear: true);
            empty.MarkOpaque(false);
            return empty;
        }

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            for (int i = 0; i < lines.Length; i++)
            {
                var ft = formatted[i];
                if (ft == null) continue;
                double x = pad;
                if (t.Align == "center") x = pad + (maxW - widths[i]) / 2;
                else if (t.Align == "right") x = pad + maxW - widths[i];
                // Centre each line's box in its row, which matches a "middle" text baseline.
                double y = pad + lh * i + (lh - ft.Height) / 2;
                dc.DrawText(ft, new Point(x, y));
            }
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var s = new Surface(w, h, clear: false);
        unsafe
        {
            rtb.CopyPixels(new Int32Rect(0, 0, w, h), (IntPtr)s.Ptr, checked((int)s.ByteSize), s.Stride);
            if ((s.Ptr[0] >> 24) < 255) s.MarkOpaque(false);
        }
        return s;
    }
}

/// <summary>Largest document / image the editor will create or open.</summary>
public static class Limits
{
    public const int MaxDim = 16384;
    public const long MaxArea = 100_000_000; // 100 megapixels ≈ 400 MB per full-size surface
    public static bool TooBig(long w, long h) => w > MaxDim || h > MaxDim || w * h > MaxArea;
    public static readonly string Text = $"up to {MaxDim} px per side and {MaxArea / 1_000_000} megapixels in total";
}
