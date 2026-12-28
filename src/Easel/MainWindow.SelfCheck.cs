using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Easel.Core;
using Easel.IO;
using Easel.Tools;
using Easel.UI;

namespace Easel;

/// <summary>
/// Diagnostic mode (<c>--selfcheck &lt;folder&gt;</c>): drives the real window through the editor's
/// features, writes screenshots and a pass / fail report into the folder, then exits with the
/// number of failures. It never touches the clipboard or any file outside that folder.
/// </summary>
public partial class MainWindow
{
    private sealed class Check(string dir)
    {
        public readonly string Dir = dir;
        public readonly StringBuilder Log = new();
        public int Passed, Failed, Shot;

        public void Ok(bool cond, string what)
        {
            if (cond) Passed++; else Failed++;
            Log.AppendLine((cond ? "ok    " : "FAIL  ") + what);
        }

        public void Note(string text) => Log.AppendLine("      " + text);
    }

    private static Task Idle(int ms = 120) => Task.Delay(ms);

    private void Capture(Check c, Window w, string name)
    {
        if (w.Content is not FrameworkElement root) return;
        double s = VisualTreeHelper.GetDpi(w).DpiScaleX;
        var rtb = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(root.ActualWidth * s)), Math.Max(1, (int)Math.Ceiling(root.ActualHeight * s)), 96 * s, 96 * s, PixelFormats.Pbgra32);
        // The window background is not part of its content, so paint it first.
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(w.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        rtb.Render(backdrop);
        rtb.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var f = File.Create(Path.Combine(c.Dir, $"{++c.Shot:00}-{name}.png"));
        enc.Save(f);
    }

    private Pt DocPt(double x, double y, double pressure = 1)
    {
        var v = Doc!.View;
        return new Pt(x, y, v.X + x * v.Zoom, v.Y + y * v.Zoom, pressure);
    }

    /// <summary>A pointer drag through document-space points, exactly as the mouse handlers would deliver it.</summary>
    private void SimDrag(Mods m, params (double X, double Y)[] pts)
    {
        var p = DocPt(pts[0].X, pts[0].Y);
        Hover = p;
        _dragging = true;
        Tool.Down(p, m, this);
        for (int i = 1; i < pts.Length; i++)
        {
            p = DocPt(pts[i].X, pts[i].Y);
            Hover = p;
            Tool.Move(p, m, this);
        }
        _dragging = false;
        Tool.Up(p, m, this);
        SetInfo("");
        RequestRender();
    }

    private static (int R, int G, int B, int A) PixelAt(Surface s, int x, int y)
    {
        uint p = Px.ToStraight(s.GetPixel(x, y));
        return ((int)(p >> 16) & 255, (int)(p >> 8) & 255, (int)p & 255, (int)(p >> 24));
    }

    private static bool Near((int R, int G, int B, int A) p, int r, int g, int b, int tol = 6) =>
        Math.Abs(p.R - r) <= tol && Math.Abs(p.G - g) <= tol && Math.Abs(p.B - b) <= tol;

    private static unsafe bool SamePixels(Surface a, Surface b, int tol = 0)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        for (int y = 0; y < a.Height; y++)
        {
            uint* pa = a.Row(y), pb = b.Row(y);
            for (int x = 0; x < a.Width; x++)
            {
                if (pa[x] == pb[x]) continue;
                if (tol == 0) return false;
                for (int sh = 0; sh < 32; sh += 8)
                    if (Math.Abs((int)((pa[x] >> sh) & 255) - (int)((pb[x] >> sh) & 255)) > tol) return false;
            }
        }
        return true;
    }

    private static unsafe double MeanDiff(Surface a, Surface b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return double.MaxValue;
        long sum = 0;
        for (int y = 0; y < a.Height; y++)
        {
            uint* pa = a.Row(y), pb = b.Row(y);
            for (int x = 0; x < a.Width; x++)
                for (int sh = 0; sh < 32; sh += 8) sum += Math.Abs((int)((pa[x] >> sh) & 255) - (int)((pb[x] >> sh) & 255));
        }
        return sum / (4.0 * a.Width * a.Height);
    }

    private static bool ShowsText(DependencyObject root, string text)
    {
        if (root is TextBlock t && t.Text == text) return true;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (ShowsText(VisualTreeHelper.GetChild(root, i), text)) return true;
        return false;
    }

    /// <summary>Single-line text that has less room than it needs, so it stops mid-word. Text shortened with "..." is deliberate.</summary>
    private static IEnumerable<string> CutOffText(DependencyObject root)
    {
        if (root is UIElement { IsVisible: false }) yield break;
        if (root is TextBlock { TextWrapping: TextWrapping.NoWrap, TextTrimming: TextTrimming.None } t && t.Text.Length > 0)
        {
            var full = new FormattedText(t.Text, CultureInfo.InvariantCulture, t.FlowDirection,
                new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch), t.FontSize, t.Foreground,
                null, TextOptions.GetTextFormattingMode(t), VisualTreeHelper.GetDpi(t).PixelsPerDip);
            double room = LayoutInformation.GetLayoutClip(t)?.Bounds.Width ?? t.ActualWidth;
            if (full.WidthIncludingTrailingWhitespace > room + 1) yield return t.Text;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (string s in CutOffText(VisualTreeHelper.GetChild(root, i))) yield return s;
    }

    /// <summary>Run <paramref name="open"/> (which shows a modal dialog) and operate the dialog from inside its message loop.</summary>
    private void WithDialog(Check c, string shot, Action open, Action<Dlg>? act = null, bool accept = true)
    {
        bool seen = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        int stage = 0;
        timer.Tick += (_, _) =>
        {
            var dlg = Application.Current.Windows.OfType<Dlg>().LastOrDefault(w => w.IsVisible);
            if (dlg == null) { if (++stage > 12) timer.Stop(); return; }
            if (!seen)
            {
                seen = true;
                try { act?.Invoke(dlg); }
                catch (Exception ex) { c.Ok(false, $"{shot}: dialog action threw {ex.Message}"); }
                return; // give previews a tick to finish
            }
            timer.Stop();
            // Nothing else closes the dialog, so whatever goes wrong here must be reported and must not leave it open.
            try
            {
                Capture(c, dlg, shot + "-dialog");
                Capture(c, this, shot + "-window");
                string cut = string.Join(", ", CutOffText(dlg).Select(s => $"\"{s}\""));
                c.Ok(cut.Length == 0, $"{shot}: no text is cut off{(cut.Length > 0 ? " (" + cut + ")" : "")}");
                if (accept) dlg.Accept(); else dlg.Close();
                if (dlg.IsVisible) c.Ok(false, $"{shot}: dialog did not close");
            }
            catch (Exception ex) { c.Ok(false, $"{shot}: {ex}"); }
            finally { if (dlg.IsVisible) dlg.Close(); }
        };
        timer.Start();
        open();
        timer.Stop();
        c.Ok(seen, $"{shot}: dialog opened");
    }

    internal async void RunSelfCheck(string dir)
    {
        Directory.CreateDirectory(dir);
        var c = new Check(dir);
        // The app only shows a short message for an unexpected error; here it has to count as a failure.
        Application.Current.DispatcherUnhandledException += (_, e) => c.Ok(false, "unexpected error: " + e.Exception);
        try
        {
            await SelfCheckBody(c);
        }
        catch (Exception ex)
        {
            c.Ok(false, "self-check aborted: " + ex);
        }
        c.Log.AppendLine($"\n{c.Passed} passed, {c.Failed} failed");
        File.WriteAllText(Path.Combine(dir, "report.txt"), c.Log.ToString());
        foreach (var d in Docs) d.Modified = false;
        Application.Current.Shutdown(c.Failed);
    }

    private async Task SelfCheckBody(Check c)
    {
        var none = new Mods(false, false, false);
        await Idle(400);
        c.Note($"window {ActualWidth}x{ActualHeight}, viewport {View.PixelWidth}x{View.PixelHeight} px, scale {Ui}");
        c.Ok(View.PixelWidth > 100 && View.PixelHeight > 100, "viewport has a size");
        Capture(c, this, "welcome");

        /* ----- sample document ----- */
        AddDoc(MakeSampleDoc());
        await Idle(300);
        var d = Doc!;
        c.Ok(d.Layers.Count == 3 && d.Width == 1280 && d.Height == 800, "sample document has 3 layers at 1280x800");
        c.Ok(d.View.Zoom > 0.05 && d.View.Zoom <= 1, $"fitted zoom is sensible ({d.View.Zoom:0.###})");
        c.Ok(!d.Modified, "a fresh document is not marked modified");
        Capture(c, this, "sample");
        c.Ok(ShowsText(_blendBox, "Normal"), "drop-downs show the name of the chosen item");

        int panelViewWidth = View.PixelWidth;
        int panelViewHeight = View.PixelHeight;
        var origin = (d.View.X, d.View.Y);
        double zoom = d.View.Zoom;
        ShowPanels.IsChecked = false;
        await Idle(100);
        c.Ok(!LayersList.IsVisible && !HistoryList.IsVisible && View.PixelWidth > panelViewWidth,
            "hiding the panels expands the viewport");
        CanvasOnly.IsChecked = true;
        await Idle();
        c.Ok(!ToolTray.IsVisible && !ContextBar.IsVisible && View.PixelHeight > panelViewHeight,
            "canvas-only mode hides the tools and their options");
        CanvasOnly.IsChecked = false;
        await Idle();
        c.Ok(ToolTray.IsVisible && ContextBar.IsVisible && !LayersList.IsVisible,
            "leaving canvas-only mode respects the hidden dock");
        ShowPanels.IsChecked = true;
        await Idle(100);
        c.Ok(LayersList.IsVisible && HistoryList.IsVisible && View.PixelWidth == panelViewWidth &&
            d.View.Zoom == zoom && (d.View.X, d.View.Y) == origin && !d.Modified,
            "restoring the panels preserves pan, zoom and document state");
        c.Ok(ToolOrder.All(_toolButtons.ContainsKey), "every tool has a tray button");

        /* ----- brush ----- */
        Fg = new Rgb(230, 30, 40);
        UpdateColors();
        SetTool("brush");
        Tool.Find("size")!.Num = 40;
        Tool.Find("hardness")!.Num = 100;
        d.ActiveIndex = 1;
        int h0 = d.History.Count;
        var before = d.Composite().Clone();
        SimDrag(none, (200, 300), (300, 320), (420, 300), (520, 340));
        c.Ok(d.History.Count == h0 + 1, $"brush stroke adds one history state ({d.History[^1].Label})");
        c.Ok(Near(PixelAt(d.Composite(), 300, 320), 230, 30, 40), "brush stroke paints the foreground colour");
        c.Ok(d.Modified, "painting marks the document modified");
        await Idle();
        Capture(c, this, "brush");
        Run("undo");
        c.Ok(SamePixels(d.Composite(), before), "undo restores the pixels exactly");
        Run("redo");
        c.Ok(Near(PixelAt(d.Composite(), 300, 320), 230, 30, 40), "redo brings the stroke back");

        // Soft, half-opaque stroke with pen pressure.
        Tool.Find("hardness")!.Num = 20;
        Tool.Find("opacity")!.Num = 50;
        SimDrag(none, (200, 420), (520, 430));
        var soft = PixelAt(d.Composite(), 360, 425);
        c.Ok(soft.R > 120 && !Near(soft, 230, 30, 40, 3), $"50% opacity stroke blends with what is below (got {soft.R},{soft.G},{soft.B})");
        Tool.Find("hardness")!.Num = 80;
        Tool.Find("opacity")!.Num = 100;

        /* ----- eraser ----- */
        SetTool("eraser");
        Tool.Find("size")!.Num = 30;
        Tool.Find("hardness")!.Num = 100;
        SimDrag(none, (250, 290), (250, 350));
        c.Ok(!Near(PixelAt(d.Composite(), 250, 320), 230, 30, 40), "eraser removes paint from the layer");

        /* ----- selections ----- */
        SetTool("marquee");
        SimDrag(none, (100, 100), (300, 250));
        c.Ok(d.SelInfo?.Bounds == new RectI(100, 100, 200, 150), $"marquee selects the dragged rectangle ({d.SelInfo?.Bounds})");
        Bg = new Rgb(20, 200, 120);
        UpdateColors();
        Run("fillBackground");
        c.Ok(Near(PixelAt(d.Composite(), 120, 240), 20, 200, 120), "fill covers the selection");
        c.Ok(!Near(PixelAt(d.Composite(), 310, 175), 20, 200, 120), "fill stays inside the selection");
        SetTool("ellipse");
        SimDrag(new Mods(true, false, false), (350, 100), (500, 220));
        c.Ok(d.SelInfo != null && d.SelInfo.Bounds.Right > 400 && d.SelInfo.Bounds.X == 100, "shift+ellipse adds to the selection");
        await Idle(200);
        Capture(c, this, "selection");
        Run("invertSelection");
        c.Ok(d.SelInfo?.Bounds == d.Bounds, "inverse selection spans the document");
        Run("deselect");
        c.Ok(d.Selection == null, "deselect clears the selection");
        SetTool("lasso");
        SimDrag(none, (600, 100), (760, 120), (700, 260), (610, 220));
        c.Ok(d.SelInfo != null && d.SelInfo.Bounds.W > 100, "lasso creates a selection");
        var feathered = d.Selection!.Modify("feather", 8);
        c.Ok(feathered.Analyze() != null, "feather keeps a selection");
        Run("layerViaCopy");
        c.Ok(d.Layers.Count == 4 && d.ActiveLayer!.Width < 300, $"layer via copy lifts only the selection ({d.ActiveLayer!.Width}x{d.ActiveLayer.Height})");
        Run("deselect");
        SetTool("wand");
        d.ActiveIndex = 0;
        Tool.Find("sampleAll")!.On = true;
        SimDrag(none, (1200, 20));
        c.Ok(d.SelInfo != null, "magic wand selects a region");
        Run("deselect");

        /* ----- move ----- */
        SetTool("move");
        d.ActiveIndex = d.Layers.Count - 1; // title text
        var title = d.ActiveLayer!;
        int tx = title.X, ty = title.Y;
        SimDrag(none, (100, 100), (160, 130), (220, 180));
        c.Ok(title.X == tx + 120 && title.Y == ty + 80, $"move tool drags the layer ({title.X - tx},{title.Y - ty})");
        c.Ok(title.IsText, "moving a text layer keeps it editable");
        Tool.Key(System.Windows.Input.Key.Right, none, this);
        Tool.Key(System.Windows.Input.Key.Right, none, this);
        c.Ok(title.X == tx + 122, "arrow keys nudge by one pixel");
        int hn = d.History.Count;
        Tool.Key(System.Windows.Input.Key.Right, new Mods(true, false, false), this);
        c.Ok(d.History.Count == hn && title.X == tx + 132, "repeated nudges share one history state");

        /* ----- gradient, bucket, shape, clone ----- */
        Run("newLayer");
        SetTool("gradient");
        Fg = new Rgb(255, 255, 255);
        Bg = new Rgb(0, 0, 80);
        Tool.Find("opacity")!.Num = 60;
        SimDrag(none, (0, 0), (640, 400), (1280, 800));
        c.Ok(d.ActiveLayer!.Rect == d.Bounds, "gradient fills the new layer to the document size");
        await Idle();
        Capture(c, this, "gradient");
        Run("undo");
        SetTool("shape");
        Fg = new Rgb(250, 210, 40);
        Tool.Find("shape")!.Str = "ellipse";
        int lc = d.Layers.Count;
        SimDrag(none, (800, 500), (900, 560), (1000, 650));
        c.Ok(d.Layers.Count == lc + 1, "shape tool adds a layer");
        var shape = d.ActiveLayer!;
        c.Ok(shape.Width <= 204 && shape.Height <= 154, $"shape layer is sized to the shape, not the document ({shape.Width}x{shape.Height})");
        c.Ok(Near(PixelAt(d.Composite(), 900, 575), 250, 210, 40), "shape is filled with the foreground colour");
        SetTool("bucket");
        Fg = new Rgb(40, 90, 240);
        SimDrag(none, (900, 575));
        c.Ok(Near(PixelAt(d.Composite(), 900, 575), 40, 90, 240), "bucket recolours the shape");
        c.Ok(!Near(PixelAt(d.Composite(), 1100, 700), 40, 90, 240), "bucket fill stops at the shape's edge");
        SetTool("clone");
        d.ActiveIndex = 1;
        Tool.Find("size")!.Num = 60;
        Tool.Find("sampleAll")!.On = true;
        SimDrag(new Mods(false, false, true), (900, 575));
        SimDrag(none, (300, 600), (340, 610));
        c.Ok(Near(PixelAt(d.Composite(), 310, 602), 40, 90, 240, 30), "clone stamp copies pixels from the source point");
        await Idle();
        Capture(c, this, "tools");

        /* ----- free transform ----- */
        d.ActiveIndex = d.Layers.IndexOf(shape);
        Run("freeTransform");
        c.Ok(Transform != null && Tool.Id == "transform", "free transform starts");
        if (Transform != null)
        {
            Transform.Sx = 0.5;
            Transform.Sy = 0.5;
            Transform.Angle = Math.PI / 6;
            d.Invalidate();
            RequestRender();
            await Idle(200);
            Capture(c, this, "transform");
            int w0 = shape.Width;
            ApplyTransform();
            c.Ok(Transform == null && d.ActiveLayer!.Width < w0, $"applying the transform resamples the layer ({w0} -> {d.ActiveLayer!.Width})");
            c.Ok(Tool.Id != "transform", "the previous tool comes back after a transform");
        }
        Run("freeTransform");
        Run("undo");
        c.Ok(Transform == null, "undo during a transform cancels it");

        /* ----- layer commands ----- */
        int n = d.Layers.Count;
        Run("duplicateLayer");
        c.Ok(d.Layers.Count == n + 1 && d.ActiveLayer!.Name.EndsWith(" copy"), "duplicate layer");
        Run("layerDown");
        Run("layerUp");
        Run("mergeDown");
        c.Ok(d.Layers.Count == n, "merge down");
        Run("flipLayerH");
        Run("selectLayerPixels");
        c.Ok(d.SelInfo != null, "select layer pixels");
        Run("deselect");
        var pre = d.Composite().Clone();
        Run("rotateCW");
        c.Ok(d.Width == 800 && d.Height == 1280, "rotate 90° swaps the document size");
        Run("rotateCCW");
        c.Ok(SamePixels(d.Composite(), pre), "rotating there and back is lossless");
        Run("flipCanvasH");
        Run("flipCanvasH");
        c.Ok(SamePixels(d.Composite(), pre), "flipping twice is lossless");

        /* ----- crop ----- */
        SetTool("crop");
        SimDrag(none, (40, 40), (1000, 700));
        ((CropTool)Tool).Apply(this);
        c.Ok(d.Width == 960 && d.Height == 660, $"crop tool crops the document ({d.Width}x{d.Height})");
        Run("undo");
        c.Ok(d.Width == 1280 && d.Height == 800, "undo restores the document size");
        await Idle(200);

        /* ----- filters ----- */
        d.ActiveIndex = 0;
        foreach (var f in Filters.All)
        {
            var sw = Stopwatch.StartNew();
            var top = d.History[d.HistoryIndex];
            if (f.Params.Length == 0) Run(f.Key);
            else
            {
                bool shoot = f.Key is "gaussianBlur" or "hueSaturation" or "levels";
                WithDialog(c, "filter-" + f.Key, () => Run(f.Key), dlg =>
                {
                    // Nudge the first slider so the preview has something to show.
                    if (dlg.Body.Children.OfType<RangeRow>().FirstOrDefault() is { } row)
                    {
                        var p = f.Params.First(x => !x.IsCheck);
                        row.Set(p.Value + (p.Max - p.Value) * 0.5);
                    }
                });
            }
            c.Ok(!ReferenceEquals(top, d.History[d.HistoryIndex]) && d.History[d.HistoryIndex].Label == f.Title, $"filter {f.Title} applies ({sw.ElapsedMilliseconds} ms incl. dialog)");
            Run("undo");
        }

        /* ----- dialogs ----- */
        var stuck = new Check(c.Dir) { Shot = c.Shot };
        WithDialog(stuck, "refusing", () =>
        {
            var refusing = new Dlg(this, "Refuses to close", 300);
            refusing.AddButton("Apply", () => false, primary: true);
            refusing.Run();
        });
        c.Shot = stuck.Shot;
        c.Ok(stuck.Failed == 1, "a dialog that does not close is reported instead of hanging the self-check");
        WithDialog(c, "new", () => Run("newDocument"));
        c.Ok(Docs.Count == 2 && Doc!.Width == 1280 && Doc.Height == 720, "New dialog creates a 1280x720 document");
        await Idle();
        Capture(c, this, "documents");
        Run("closeDocument");
        c.Ok(Docs.Count == 1 && Doc == d, "closing an untouched document needs no confirmation");
        WithDialog(c, "image-size", () => Run("imageSize"), dlg =>
        {
            var boxes = dlg.Body.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<TextBox>()).ToList();
            boxes[0].Text = "640";
        });
        c.Ok(d.Width == 640 && d.Height == 400, $"Image Size scales with constrained proportions ({d.Width}x{d.Height})");
        Run("undo");
        WithDialog(c, "canvas-size", () => Run("canvasSize"), dlg =>
        {
            var boxes = dlg.Body.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<TextBox>()).ToList();
            boxes[0].Text = "1400";
            boxes[1].Text = "900";
        });
        c.Ok(d.Width == 1400 && d.Height == 900, "Canvas Size grows the canvas");
        Run("undo");
        WithDialog(c, "shortcuts", () => Run("shortcuts"));
        WithDialog(c, "about", () => Run("about"));
        // JPEG shows the quality slider. Cancel, so no file is written.
        WithDialog(c, "export", ShowExportDialog, dlg =>
            dlg.Body.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<ComboBox>()).First().SelectedIndex = 1, accept: false);
        SetTool("text");
        int layersBefore = d.Layers.Count;
        WithDialog(c, "text", () => ShowTextDialog(null, DocPt(700, 300)), dlg =>
        {
            dlg.Body.Children.OfType<TextBox>().First().Text = "Hello\nEasel";
        });
        c.Ok(d.Layers.Count == layersBefore + 1 && d.ActiveLayer!.IsText && d.ActiveLayer.Name == "Hello", "text dialog adds a text layer named after its first line");
        var textLayer = d.ActiveLayer!;
        var hText = d.History[d.HistoryIndex];
        WithDialog(c, "text-edit", () => ShowTextDialog(textLayer, DocPt(700, 300)));
        c.Ok(ReferenceEquals(d.History[d.HistoryIndex], hText), "re-confirming unchanged text adds no history state");
        WithDialog(c, "colour", () => EditColor(true), dlg => { }, accept: false);

        /* ----- layers panel ----- */
        d.ActiveIndex = 1;
        _opacityRow.Set(40);
        c.Ok(Math.Abs(d.ActiveLayer!.Opacity - 0.4) < 1e-9 && d.History[^1].Label == "Opacity", "opacity slider commits one history state");
        var ho = d.History[d.HistoryIndex];
        _opacityRow.Set(40);
        c.Ok(ReferenceEquals(d.History[d.HistoryIndex], ho), "an unchanged opacity adds no history state");
        UiKit.SetValue(_blendBox, "multiply");
        c.Ok(d.ActiveLayer!.Blend == BlendMode.Multiply, "blend mode combo changes the layer");
        Run("undo");
        Run("undo");
        await Idle(250);
        Capture(c, this, "panels");

        /* ----- save / load / export ----- */
        var comp = d.Composite().Clone();
        string proj = Path.Combine(c.Dir, "roundtrip.ppee");
        ProjectFile.Save(d, proj);
        var loaded = ProjectFile.Load(proj);
        c.Ok(loaded.Layers.Count == d.Layers.Count && SamePixels(loaded.Composite(), comp), "a saved project reloads pixel-for-pixel with all layers");
        c.Ok(loaded.Layers.Any(l => l.IsText), "text layers stay editable after reloading");
        OpenPaths([proj], asLayers: false);
        c.Ok(Docs.Count == 2 && Doc!.ProjectPath == proj && !Doc.Modified, "projects open from a path");
        Run("closeDocument");
        foreach (string fmt in new[] { "png", "jpg", "webp" })
        {
            string path = Path.Combine(c.Dir, "export." + fmt);
            ImageIO.WriteAtomic(path, ImageIO.Encode(comp, fmt, 90));
            var back = ImageIO.Load(path);
            double diff = MeanDiff(back, comp);
            c.Ok(fmt == "png" ? diff == 0 : diff < 3, $"{fmt} export decodes back to the same picture (mean difference {diff:0.00} levels, {new FileInfo(path).Length / 1024} KB)");
        }
        OpenPaths([Path.Combine(c.Dir, "export.png")], asLayers: true);
        c.Ok(Doc == d && d.History[^1].Label == "Place Image", "images open as layers");
        Run("undo");

        /* ----- keyboard and menus ----- */
        void Press(System.Windows.Input.Key key) => RaiseEvent(new System.Windows.Input.KeyEventArgs(
            System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(this)!, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        System.Windows.Input.Keyboard.ClearFocus();
        Press(System.Windows.Input.Key.V);
        c.Ok(Tool.Id == "move", "V selects the Move tool");
        Press(System.Windows.Input.Key.M);
        Press(System.Windows.Input.Key.M);
        c.Ok(Tool.Id == "ellipse", "pressing M twice cycles to Ellipse Select");
        Press(System.Windows.Input.Key.B);
        double size0 = Tool.N("size");
        Press(System.Windows.Input.Key.OemCloseBrackets);
        c.Ok(Tool.Id == "brush" && Tool.N("size") > size0, "] makes the brush bigger");
        var (f0, b0) = (Fg, Bg);
        Press(System.Windows.Input.Key.X);
        c.Ok(Fg == b0 && Bg == f0, "X swaps the colours");
        Press(System.Windows.Input.Key.D);
        c.Ok(Fg == Rgb.Black && Bg == Rgb.White, "D resets the colours");
        foreach (MenuItem top in MenuBar.Items)
        {
            top.IsSubmenuOpen = true;
            await Idle(150);
            string name = (top.Header as string ?? "").Replace("_", "");
            if (top.Template.FindName("PART_Popup", top) is System.Windows.Controls.Primitives.Popup { Child: FrameworkElement body } && body.ActualHeight > 20)
            {
                var rtb = new RenderTargetBitmap((int)Math.Ceiling(body.ActualWidth * Ui), (int)Math.Ceiling(body.ActualHeight * Ui), 96 * Ui, 96 * Ui, PixelFormats.Pbgra32);
                rtb.Render(body);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(Path.Combine(c.Dir, $"{++c.Shot:00}-menu-{name}.png"))) enc.Save(fs);
                c.Ok(top.Items.OfType<MenuItem>().Any(), $"{name} menu opens with {top.Items.OfType<MenuItem>().Count()} items");
                // Windows rounds each row to whole pixels, so at 125% a row is 30.4 high, not 30.
                c.Ok(top.Items.OfType<MenuItem>().All(m => Math.Abs(m.ActualHeight - 30) < 1 / Ui), $"{name} menu items use the app style");
            }
            else c.Ok(false, $"{name} menu did not open");
            top.IsSubmenuOpen = false;
        }
        Run("deselect");
        var edit = (MenuItem)MenuBar.Items[1];
        edit.IsSubmenuOpen = true;
        await Idle(100);
        bool redoEnabled = edit.Items.OfType<MenuItem>().First(m => (string)m.Header == "Redo").IsEnabled;
        edit.IsSubmenuOpen = false;
        c.Ok(redoEnabled == d.CanRedo, "menu items are enabled to match the document state");

        /* ----- view ----- */
        Run("actualPixels");
        c.Ok(Math.Abs(d.View.Zoom - 1) < 1e-9, "100% zoom");
        for (int i = 0; i < 6; i++) Run("zoomIn");
        c.Ok(d.View.Zoom == 8, $"zoom steps follow the ladder ({d.View.Zoom})");
        SetTool("brush");
        Hover = DocPt(640, 400);
        await Idle(200);
        Capture(c, this, "zoomed-in");
        for (int i = 0; i < 40; i++) Run("zoomOut");
        c.Ok(d.View.Zoom == 0.01, "zoom stops at 1%");
        Run("fitScreen");
        Run("selectAll");
        await Idle(300);
        Capture(c, this, "final");
        Run("deselect");

        CanvasOnly.IsChecked = true;
        await Idle();
        Run("fitScreen");
        await Idle();
        Capture(c, this, "canvas-only");
        CanvasOnly.IsChecked = false;
        var normalSize = (Width, Height);
        Width = MinWidth;
        Height = MinHeight;
        await Idle();
        Run("fitScreen");
        await Idle();
        c.Ok(_toolButtons.Values.All(b => b.IsVisible && b.ActualWidth >= 28 &&
            b.TranslatePoint(new Point(b.ActualWidth, 0), ToolTray).X <= ToolTray.ActualWidth) &&
            ToolTray.DesiredSize.Height <= ViewportHost.ActualHeight, "all tools and colours fit the minimum window");
        c.Ok(OptionScroll.ScrollableWidth == 0, "brush controls fit without scrolling at minimum width");
        Capture(c, this, "compact");
        (Width, Height) = normalSize;
        await Idle();
        Run("fitScreen");

        /* ----- performance on a large document ----- */
        var big = Core.Doc.Create(6000, 4000, "Large", Rgb.White);
        AddDoc(big);
        Run("newLayer");
        await Idle(300);
        SetTool("brush");
        Tool.Find("size")!.Num = 60;
        Fg = new Rgb(10, 10, 10);
        var frame = Stopwatch.StartNew();
        View.RenderFrame();
        c.Note($"24 MP document: first frame {frame.Elapsed.TotalMilliseconds:0.0} ms at {big.View.Zoom:P0}");
        var pd = DocPt(1000, 1000);
        _dragging = true;
        Tool.Down(pd, none, this);
        var sw2 = Stopwatch.StartNew();
        double worst = 0;
        const int steps = 120;
        for (int i = 1; i <= steps; i++)
        {
            var t0 = sw2.Elapsed.TotalMilliseconds;
            Tool.Move(DocPt(1000 + i * 30, 1000 + Math.Sin(i / 9.0) * 600 + i * 10), none, this);
            View.RenderFrame();
            worst = Math.Max(worst, sw2.Elapsed.TotalMilliseconds - t0);
        }
        double avg = sw2.Elapsed.TotalMilliseconds / steps;
        _dragging = false;
        var up = Stopwatch.StartNew();
        Tool.Up(DocPt(1000 + steps * 30, 2000), none, this);
        c.Note($"24 MP brush stroke: {avg:0.00} ms per pointer move incl. repaint (worst {worst:0.0} ms), commit {up.Elapsed.TotalMilliseconds:0.0} ms");
        c.Ok(avg < 16, $"painting keeps up with a 60 Hz display ({avg:0.00} ms per move)");
        foreach (double z in new[] { 0.1, 0.25, 1, 4, 16 })
        {
            ZoomAt(z);
            var s1 = Stopwatch.StartNew();
            for (int i = 0; i < 10; i++) { big.View.X -= 3; View.RenderFrame(); }
            c.Note($"24 MP pan at {z:P0}: {s1.Elapsed.TotalMilliseconds / 10:0.00} ms per frame");
        }
        var undoT = Stopwatch.StartNew();
        Run("undo");
        View.RenderFrame();
        c.Note($"24 MP undo + repaint: {undoT.Elapsed.TotalMilliseconds:0.0} ms");
        c.Note($"managed memory {GC.GetTotalMemory(false) / 1048576} MB, working set {Process.GetCurrentProcess().WorkingSet64 / 1048576} MB");
        big.Modified = false;
        CloseDoc(big);
        c.Ok(Docs.Count == 1, "large document closes");
    }
}
