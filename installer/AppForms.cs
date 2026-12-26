// Colours, fonts, dark title bar and switch rows for small Windows Forms apps.
// Written for C# 5 so it also compiles with the csc.exe that ships with Windows.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class AppForms
{
    public static readonly Color Bg = ColorTranslator.FromHtml("#18181A");
    public static readonly Color Raised = ColorTranslator.FromHtml("#222225");
    public static readonly Color Control = ColorTranslator.FromHtml("#2C2C30");
    public static readonly Color Selected = ColorTranslator.FromHtml("#3B3B40");
    public static readonly Color Line = ColorTranslator.FromHtml("#2B2B2E");
    public static readonly Color Track = ColorTranslator.FromHtml("#6B6B72");
    public static readonly Color Text = ColorTranslator.FromHtml("#E8E8EA");
    public static readonly Color Muted = ColorTranslator.FromHtml("#A0A0A7");
    public static readonly Color Accent = ColorTranslator.FromHtml("#F0903F");
    public static readonly Color OnAccent = ColorTranslator.FromHtml("#1C1006");
    public static readonly Color Danger = ColorTranslator.FromHtml("#F2666A");
    public static readonly Color Success = ColorTranslator.FromHtml("#5BB98C");
    public static readonly Color Warning = ColorTranslator.FromHtml("#EDBD4A");

    /// <summary>Display scaling: 1 at 100%, 1.5 at 150%. Only right if the app manifest says it is DPI aware.</summary>
    public static float Scale = ReadScale();

    static float ReadScale()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
    }

    /// <summary>Scales a size from the design to real pixels.</summary>
    public static int Px(float n) { return (int)Math.Round(n * Scale); }

    /// <summary>The app-style font: 13 for text and 18 semibold for the main title or switch.</summary>
    public static Font Font(float size = 13, bool semibold = false)
    {
        string[] names = semibold
            ? new[] { "Segoe UI Variable Text Semibold", "Segoe UI Semibold" }
            : new[] { "Segoe UI Variable Text", "Segoe UI" }; // Windows 10 has no Variable font
        foreach (string name in names)
        {
            var font = new Font(name, size * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
            if (font.Name == name) return font;
            font.Dispose();
        }
        return new Font(SystemFonts.MessageBoxFont.FontFamily, size * Scale, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    /// <summary>Makes the standard title bar match the window. Call from OnHandleCreated.</summary>
    public static void DarkTitleBar(Form form)
    {
        int dark = 1, background = ColorTranslator.ToWin32(Bg);
        DwmSetWindowAttribute(form.Handle, 20, ref dark, 4);
        DwmSetWindowAttribute(form.Handle, 35, ref background, 4); // Windows 11 only; ignored on Windows 10
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static Color Lerp(Color a, Color b, float t)
    {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }
}

/// <summary>
/// An on/off setting: label on the left, switch on the right, and the whole row is clickable.
/// It is a real CheckBox, so keyboard, focus and screen readers work as usual. Use Checked and CheckedChanged.
/// If turning it on can fail, set AutoCheck to false, handle Click, and set Checked to what really happened.
/// </summary>
class SwitchRow : CheckBox
{
    readonly Timer anim = new Timer { Interval = 10 };
    readonly Stopwatch clock = new Stopwatch();
    float shown; // the knob's position, 0 off to 1 on
    bool hover;

    public SwitchRow()
    {
        AutoSize = false;
        Font = AppForms.Font();
        Size = new Size(AppForms.Px(316), AppForms.Px(48));
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        anim.Tick += delegate { Step(); };
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        if (Visible && SystemInformation.IsMenuAnimationEnabled) { clock.Restart(); anim.Start(); }
        else { anim.Stop(); shown = Checked ? 1 : 0; Invalidate(); }
        base.OnCheckedChanged(e);
    }

    void Step()
    {
        float target = Checked ? 1 : 0, step = clock.ElapsedMilliseconds / 120f;
        clock.Restart();
        shown = shown < target ? Math.Min(target, shown + step) : Math.Max(target, shown - step);
        if (shown == target) anim.Stop();
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; base.OnMouseLeave(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        float s = AppForms.Scale, pad = 12 * s, w = 36 * s, h = 20 * s;
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(AppForms.Bg);
        Color back = hover && Enabled ? AppForms.Raised : AppForms.Bg;
        if (back != AppForms.Bg)
            using (var path = AppForms.RoundRect(ClientRectangle, 8 * s))
            using (var brush = new SolidBrush(back)) g.FillPath(brush, path);

        TextRenderer.DrawText(g, Text, Font, Rectangle.Round(new RectangleF(pad, 0, Width - 3 * pad - w, Height)),
            Enabled ? AppForms.Text : AppForms.Muted, back,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        var r = new RectangleF(Width - pad - w, (Height - h) / 2, w, h);
        Color track = AppForms.Lerp(AppForms.Track, AppForms.Accent, shown), knob = AppForms.Lerp(AppForms.Text, AppForms.OnAccent, shown);
        if (!Enabled) { track = AppForms.Lerp(track, back, 0.6f); knob = AppForms.Lerp(knob, back, 0.6f); }
        using (var path = AppForms.RoundRect(r, h / 2))
        using (var brush = new SolidBrush(track)) g.FillPath(brush, path);
        using (var brush = new SolidBrush(knob)) g.FillEllipse(brush, r.X + (3 + 16 * shown) * s, r.Y + 3 * s, 14 * s, 14 * s);

        if (Focused && ShowFocusCues)
            using (var path = AppForms.RoundRect(new RectangleF(s, s, Width - 2 * s, Height - 2 * s), 8 * s))
            using (var pen = new Pen(AppForms.Accent, 2 * s)) g.DrawPath(pen, path);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) anim.Dispose();
        base.Dispose(disposing);
    }
}
