using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows.Controls;
using Easel.Core;
using Easel.Tools;
using Easel.UI;
using SkiaSharp;

namespace Easel;

/// <summary>Commands, keyboard shortcuts and the menu bar.</summary>
public partial class MainWindow
{
    /// <summary>
    /// Keyboard shortcut → command. The first combination listed for a command is the one shown
    /// in menus. The Ctrl+Alt variants of Ctrl+N/T/W are kept as alternatives.
    /// </summary>
    private static readonly (string Combo, string Command)[] ShortcutList =
    [
        ("ctrl+n", "newDocument"), ("ctrl+alt+n", "newDocument"),
        ("ctrl+o", "open"),
        ("ctrl+shift+o", "openAsLayer"),
        ("ctrl+s", "saveProject"),
        ("ctrl+alt+s", "saveProjectAs"),
        ("ctrl+shift+s", "exportAs"),
        ("ctrl+alt+shift+s", "quickExport"),
        ("ctrl+w", "closeDocument"), ("ctrl+alt+w", "closeDocument"),
        ("ctrl+tab", "nextDocument"), ("ctrl+shift+tab", "previousDocument"),
        ("ctrl+z", "undo"),
        ("ctrl+shift+z", "redo"), ("ctrl+y", "redo"),
        ("ctrl+x", "cut"),
        ("ctrl+c", "copy"),
        ("ctrl+shift+c", "copyMerged"),
        ("ctrl+v", "paste"),
        ("delete", "clear"), ("backspace", "clear"),
        ("alt+backspace", "fillForeground"), ("alt+delete", "fillForeground"),
        ("ctrl+backspace", "fillBackground"), ("ctrl+delete", "fillBackground"),
        ("ctrl+t", "freeTransform"), ("ctrl+alt+t", "freeTransform"),
        ("ctrl+a", "selectAll"),
        ("ctrl+d", "deselect"),
        ("ctrl+shift+i", "invertSelection"),
        ("ctrl+alt+i", "imageSize"),
        ("ctrl+alt+c", "canvasSize"),
        ("ctrl+shift+n", "newLayer"), ("ctrl+alt+shift+n", "newLayer"),
        ("ctrl+j", "layerViaCopy"),
        ("ctrl+shift+j", "layerViaCut"),
        ("ctrl+e", "mergeDown"),
        ("ctrl+shift+e", "mergeVisible"),
        ("ctrl+]", "layerUp"),
        ("ctrl+[", "layerDown"),
        ("ctrl+l", "levels"),
        ("ctrl+u", "hueSaturation"),
        ("ctrl+i", "invert"),
        ("ctrl+shift+u", "desaturate"),
        ("ctrl+=", "zoomIn"), ("ctrl+shift+=", "zoomIn"),
        ("ctrl+-", "zoomOut"),
        ("ctrl+0", "fitScreen"),
        ("ctrl+1", "actualPixels"),
        ("x", "swapColors"),
        ("d", "resetColors"),
        ("[", "brushSmaller"),
        ("]", "brushBigger"),
        ("f1", "shortcuts"),
    ];

    private static readonly Dictionary<string, string> DisplayShortcut =
        ShortcutList.GroupBy(s => s.Command).ToDictionary(g => g.Key, g => g.First().Combo);
    private static readonly HashSet<string> ViewCommands =
        ["zoomIn", "zoomOut", "fitScreen", "actualPixels", "swapColors", "resetColors", "brushSmaller", "brushBigger", "shortcuts", "about"];
    private static readonly HashSet<string> NoDocCommands =
        ["newDocument", "open", "paste", "shortcuts", "about", "swapColors", "resetColors", "exit"];

    private readonly Dictionary<string, Action> _commands = [];
    private readonly Dictionary<string, string> _commandLabels = [];
    private readonly Dictionary<string, string[]> _toolKeys = [];
    private Func<bool>? _hasDocFn;

    public static string FormatShortcut(string combo) => string.Join("+", combo.Split('+').Select(p => p switch
    {
        "ctrl" => "Ctrl", "alt" => "Alt", "shift" => "Shift", "delete" => "Del", "backspace" => "Backspace", "tab" => "Tab",
        "=" => "=", _ => p.ToUpperInvariant(),
    }));

    private void InitCommands()
    {
        foreach (var g in ToolOrder.GroupBy(id => _tools[id].Hotkey.ToLowerInvariant())) _toolKeys[g.Key] = g.ToArray();

        void Cmd(string name, Action a) => _commands[name] = a;
        void DocCmd(string name, Action<Core.Doc, Layer?> a) => _commands[name] = () =>
        {
            if (Doc is not { } d) { Toast("Open or create an image first."); return; }
            a(d, d.ActiveLayer);
        };

        Cmd("newDocument", ShowNewDialog);
        Cmd("open", () => ShowOpenDialog(false));
        DocCmd("openAsLayer", (_, _) => ShowOpenDialog(true));
        DocCmd("saveProject", (d, _) => SaveProject(d, saveAs: false));
        DocCmd("saveProjectAs", (d, _) => SaveProject(d, saveAs: true));
        DocCmd("exportAs", (_, _) => ShowExportDialog());
        DocCmd("quickExport", (d, _) => ExportImage(d, "png", 100));
        DocCmd("closeDocument", (d, _) => CloseDoc(d));
        Cmd("exit", Close);
        DocCmd("nextDocument", (d, _) => { if (Docs.Count > 1) SetActiveDoc(Docs[(Docs.IndexOf(d) + 1) % Docs.Count]); });
        DocCmd("previousDocument", (d, _) => { if (Docs.Count > 1) SetActiveDoc(Docs[(Docs.IndexOf(d) + Docs.Count - 1) % Docs.Count]); });

        DocCmd("undo", (d, _) => { CancelTool(); d.Undo(); });
        DocCmd("redo", (d, _) => { CancelTool(); d.Redo(); });
        DocCmd("cut", (_, _) => { if (Copy(false)) ClearPixels("Cut", canvasOnly: true); });
        DocCmd("copy", (_, _) => Copy(false));
        DocCmd("copyMerged", (_, _) => Copy(true));
        Cmd("paste", Paste);
        DocCmd("clear", (_, _) => ClearPixels("Clear"));
        DocCmd("fillForeground", (_, _) => FillPixels(Fg, "Fill"));
        DocCmd("fillBackground", (_, _) => FillPixels(Bg, "Fill"));
        DocCmd("freeTransform", (_, _) => StartTransform());
        DocCmd("flipLayerH", (d, l) => FlipLayer(d, l, FlipKind.FlipH));
        DocCmd("flipLayerV", (d, l) => FlipLayer(d, l, FlipKind.FlipV));

        DocCmd("selectAll", (d, _) =>
        {
            d.SetSelection(Mask.All(d.Width, d.Height), ToolUtil.RectSelInfo(d.Bounds));
            d.Commit("Select All", dirty: RectI.Empty);
        });
        DocCmd("deselect", (d, _) =>
        {
            if (d.Selection == null) return;
            d.SetSelection(null);
            d.Commit("Deselect", dirty: RectI.Empty);
        });
        DocCmd("invertSelection", (d, _) =>
        {
            d.SetSelection(Mask.Invert(d.Selection, d.Width, d.Height));
            d.Commit("Inverse Selection", dirty: RectI.Empty);
        });
        DocCmd("selectLayerPixels", (d, l) => { if (l != null) SelectLayerPixels(d, l); });
        DocCmd("featherSelection", (d, _) => ModifySelection(d, "feather", "Feather Selection", "Feather radius"));
        DocCmd("expandSelection", (d, _) => ModifySelection(d, "expand", "Expand Selection", "Expand by"));
        DocCmd("contractSelection", (d, _) => ModifySelection(d, "contract", "Contract Selection", "Contract by"));

        DocCmd("imageSize", (_, _) => ShowImageSizeDialog());
        DocCmd("canvasSize", (_, _) => ShowCanvasSizeDialog());
        DocCmd("rotateCW", (d, _) => TransformDoc(d, FlipKind.Cw, "Rotate 90° CW"));
        DocCmd("rotateCCW", (d, _) => TransformDoc(d, FlipKind.Ccw, "Rotate 90° CCW"));
        DocCmd("rotate180", (d, _) => TransformDoc(d, FlipKind.R180, "Rotate 180°"));
        DocCmd("flipCanvasH", (d, _) => TransformDoc(d, FlipKind.FlipH, "Flip Canvas Horizontal"));
        DocCmd("flipCanvasV", (d, _) => TransformDoc(d, FlipKind.FlipV, "Flip Canvas Vertical"));
        DocCmd("cropToSelection", (d, _) =>
        {
            if (d.SelInfo == null) { Toast("Make a selection first."); return; }
            var b = d.SelInfo.Bounds;
            d.CropTo(b.X, b.Y, b.W, b.H);
            d.Commit("Crop");
            FitView(true);
        });
        DocCmd("trim", (d, _) =>
        {
            if (d.Composite().ContentBounds() is not { } b) { Toast("The image is completely transparent."); return; }
            if (b == d.Bounds) { Toast("Nothing to trim."); return; }
            d.CropTo(b.X, b.Y, b.W, b.H);
            d.Commit("Trim");
            FitView(true);
        });

        DocCmd("newLayer", (d, _) =>
        {
            // Starts empty and grows as it is painted on, instead of allocating a full document of transparent pixels.
            d.InsertLayer(new Layer { Name = d.NextLayerName() });
            d.Commit("New Layer", dirty: RectI.Empty);
        });
        DocCmd("duplicateLayer", (d, l) =>
        {
            if (l == null) return;
            d.InsertLayer(l.Duplicate(l.Name + " copy"));
            d.Commit("Duplicate Layer", dirty: l.Visible ? l.Rect : RectI.Empty);
        });
        DocCmd("deleteLayer", (d, l) =>
        {
            if (l == null) return;
            if (d.Layers.Count == 1) { Toast("A document needs at least one layer."); return; }
            RectI dirty = l.Visible ? l.Rect : RectI.Empty;
            d.Layers.RemoveAt(d.ActiveIndex);
            d.ActiveIndex = Math.Max(0, d.ActiveIndex - 1);
            d.Commit("Delete Layer", dirty: dirty);
        });
        DocCmd("renameLayer", (d, l) => { if (l != null) ShowRenameDialog(d, l); });
        DocCmd("layerViaCopy", (d, _) => LayerFromSelection(d, cut: false));
        DocCmd("layerViaCut", (d, _) => LayerFromSelection(d, cut: true));
        DocCmd("layerUp", (d, _) => MoveLayer(d, 1));
        DocCmd("layerDown", (d, _) => MoveLayer(d, -1));
        DocCmd("mergeDown", MergeDown);
        DocCmd("mergeVisible", (d, _) =>
        {
            var vis = d.Layers.Where(l => l.Visible).ToList();
            if (vis.Count < 2) { Toast("Need at least two visible layers."); return; }
            var top = vis[^1];
            // Zero-copy handoff of the already-computed composite!
            var merged = new Layer { Name = top.Name, Canvas = d.DetachComposite() };
            d.Layers = d.Layers.Where(l => !l.Visible || l == top).Select(l => l == top ? merged : l).ToList();
            d.ActiveIndex = d.Layers.IndexOf(merged);
            d.Commit("Merge Visible", dirty: RectI.Empty);
        });
        DocCmd("flatten", (d, _) =>
        {
            // Zero-copy handoff of the already-computed composite!
            d.Layers = [new Layer { Name = "Background", Canvas = d.DetachComposite() }];
            d.ActiveIndex = 0;
            d.Commit("Flatten Image", dirty: RectI.Empty);
        });
        DocCmd("rasterizeLayer", (d, l) =>
        {
            if (l?.IsText != true) return;
            l.Rasterize();
            d.Commit("Rasterize Text", dirty: RectI.Empty);
        });

        DocCmd("zoomIn", (_, _) => ZoomStep(1));
        DocCmd("zoomOut", (_, _) => ZoomStep(-1));
        DocCmd("fitScreen", (_, _) => FitView(false));
        DocCmd("actualPixels", (_, _) => ZoomAt(1));
        Cmd("swapColors", () => { (Fg, Bg) = (Bg, Fg); UpdateColors(); });
        Cmd("resetColors", () => { Fg = Rgb.Black; Bg = Rgb.White; UpdateColors(); });
        Cmd("brushSmaller", () => AdjustBrushSize(-1));
        Cmd("brushBigger", () => AdjustBrushSize(1));
        Cmd("shortcuts", ShowShortcutsDialog);
        Cmd("about", ShowAboutDialog);

        foreach (var f in Filters.All) DocCmd(f.Key, (_, _) => RunFilter(f.Key));
    }

    public void Run(string name)
    {
        if (!_commands.TryGetValue(name, out var fn)) return;
        try
        {
            if (!ViewCommands.Contains(name)) FinishTransient(name);
            fn();
        }
        catch (Exception ex) { ReportError(ex); }
    }

    /* ---------- menus ---------- */

    private MenuItem Mi(string cmd, string label, Func<bool>? enabled = null)
    {
        _commandLabels[cmd] = label.Replace("…", "");
        _hasDocFn ??= () => Doc != null;
        var item = new MenuItem
        {
            Header = label,
            InputGestureText = DisplayShortcut.TryGetValue(cmd, out var combo) ? FormatShortcut(combo) : "",
            Tag = enabled ?? (NoDocCommands.Contains(cmd) ? null : _hasDocFn),
        };
        item.Click += (_, _) => Run(cmd);
        return item;
    }

    private static MenuItem Sub(string label, Func<bool>? enabled, params object[] items)
    {
        var m = new MenuItem { Header = label, Tag = enabled };
        foreach (var it in items) m.Items.Add(it);
        m.SubmenuOpened += (_, e) => { if (ReferenceEquals(e.OriginalSource, m)) RefreshEnabled(m); };
        return m;
    }

    private static void RefreshEnabled(MenuItem menu)
    {
        foreach (var it in menu.Items)
            if (it is MenuItem mi && mi.Tag is Func<bool> f) mi.IsEnabled = f();
    }

    private object[] FilterItems(string group) =>
        Filters.All.Where(f => f.Group == group).Select(f => (object)Mi(f.Key, f.Title + (f.Params.Length > 0 ? "…" : ""))).ToArray();

    private void BuildMenus()
    {
        _hasDocFn ??= () => Doc != null;
        Func<bool> hasDoc = _hasDocFn;
        Func<bool> hasSel = () => Doc?.Selection != null;
        static Separator Sep() => new();

        MenuBar.Items.Add(Sub("_File", null,
            Mi("newDocument", "New…"), Mi("open", "Open…"), Mi("openAsLayer", "Open as Layer…"), Sep(),
            Mi("saveProject", "Save Project"), Mi("saveProjectAs", "Save Project As…"), Mi("exportAs", "Export As…"), Mi("quickExport", "Quick Export as PNG…"), Sep(),
            Mi("closeDocument", "Close"), Mi("exit", "Exit")));
        MenuBar.Items.Add(Sub("_Edit", null,
            Mi("undo", "Undo", () => Doc?.CanUndo == true), Mi("redo", "Redo", () => Doc?.CanRedo == true), Sep(),
            Mi("cut", "Cut"), Mi("copy", "Copy"), Mi("copyMerged", "Copy Merged"), Mi("paste", "Paste"), Mi("clear", "Clear"), Sep(),
            Mi("fillForeground", "Fill with Foreground"), Mi("fillBackground", "Fill with Background"), Sep(),
            Mi("freeTransform", "Free Transform"),
            Sub("Transform", hasDoc, Mi("flipLayerH", "Flip Layer Horizontal"), Mi("flipLayerV", "Flip Layer Vertical"))));
        MenuBar.Items.Add(Sub("_Image", null,
            Sub("Adjustments", hasDoc, FilterItems("adjust")), Sep(),
            Mi("imageSize", "Image Size…"), Mi("canvasSize", "Canvas Size…"), Sep(),
            Mi("rotateCW", "Rotate 90° Clockwise"), Mi("rotateCCW", "Rotate 90° Counter-clockwise"), Mi("rotate180", "Rotate 180°"),
            Mi("flipCanvasH", "Flip Canvas Horizontal"), Mi("flipCanvasV", "Flip Canvas Vertical"), Sep(),
            Mi("cropToSelection", "Crop to Selection", hasSel), Mi("trim", "Trim Transparent Pixels")));
        MenuBar.Items.Add(Sub("_Layer", null,
            Mi("newLayer", "New Layer"), Mi("duplicateLayer", "Duplicate Layer"), Mi("deleteLayer", "Delete Layer"), Mi("renameLayer", "Rename Layer…"), Sep(),
            Mi("layerViaCopy", "New Layer via Copy"), Mi("layerViaCut", "New Layer via Cut"), Sep(),
            Mi("layerUp", "Bring Forward"), Mi("layerDown", "Send Backward"), Sep(),
            Mi("mergeDown", "Merge Down"), Mi("mergeVisible", "Merge Visible"), Mi("flatten", "Flatten Image"), Sep(),
            Mi("rasterizeLayer", "Rasterize Text", () => Doc?.ActiveLayer?.IsText == true)));
        MenuBar.Items.Add(Sub("_Select", null,
            Mi("selectAll", "All"), Mi("deselect", "Deselect", hasSel), Mi("invertSelection", "Inverse"), Mi("selectLayerPixels", "Layer Pixels"), Sep(),
            Sub("Modify", hasSel, Mi("featherSelection", "Feather…"), Mi("expandSelection", "Expand…"), Mi("contractSelection", "Contract…"))));
        MenuBar.Items.Add(Sub("Fil_ter", null, FilterItems("filter")));
        MenuBar.Items.Add(Sub("_View", null,
            Mi("zoomIn", "Zoom In"), Mi("zoomOut", "Zoom Out"), Mi("fitScreen", "Fit the Area"), Mi("actualPixels", "Pixel to Pixel (100%)")));
        MenuBar.Items.Add(Sub("_Help", null, Mi("shortcuts", "Keyboard Shortcuts"), Mi("about", $"About {AppInfo.Name}")));
        foreach (MenuItem top in MenuBar.Items) top.Style = UiKit.Style("MenuTopItem");
    }

    /* ---------- layer and document commands ---------- */

    private void SelectLayerPixels(Core.Doc d, Layer l)
    {
        if (l.Canvas.IsOpaque(checkNow: false))
        {
            var inter = l.Rect.Intersect(d.Bounds);
            if (inter.IsEmpty) d.SetSelection(null);
            else d.SetSelection(Mask.FromRect(d.Width, d.Height, inter), ToolUtil.RectSelInfo(inter));
        }
        else
        {
            d.SetSelection(Mask.FromAlpha(l.Canvas, l.X, l.Y, d.Width, d.Height));
        }
        d.Commit("Select Layer Pixels", dirty: RectI.Empty);
    }

    private void TransformDoc(Core.Doc d, FlipKind kind, string label)
    {
        d.TransformAll(kind);
        d.Commit(label);
        FitView(true);
    }

    private static void FlipLayer(Core.Doc d, Layer? l, FlipKind kind)
    {
        if (l == null) return;
        if (l.IsText) l.Rasterize();
        l.Canvas = Resample.Transform(l.Canvas, kind);
        d.Commit(kind == FlipKind.FlipH ? "Flip Layer Horizontal" : "Flip Layer Vertical", dirty: l.Visible ? l.Rect : RectI.Empty);
    }

    private static void MoveLayer(Core.Doc d, int dir)
    {
        int i = d.ActiveIndex, j = i + dir;
        if (j < 0 || j >= d.Layers.Count) return;
        Layer a = d.Layers[i], b = d.Layers[j];
        (d.Layers[i], d.Layers[j]) = (b, a);
        d.ActiveIndex = j;
        RectI dirty = a.Visible && b.Visible ? a.Rect.Intersect(b.Rect) : RectI.Empty;
        d.Commit(dir > 0 ? "Bring Forward" : "Send Backward", dirty: dirty);
    }

    private static unsafe void ScaleSurfaceOpacity(Surface target, uint a)
    {
        int w = target.Width;
        bool avx2 = Avx2.IsSupported;
        Parallel.For(0, target.Height, y =>
        {
            uint* p = target.Row(y);
            int x = 0;
            if (avx2 && w >= 8)
            {
                var mask00FF = Vector256.Create(0x00FF00FFu);
                var maskFF00 = Vector256.Create(0xFF00FF00u);
                var va = Vector256.Create((ushort)a);
                var v128 = Vector256.Create((ushort)128);
                for (; x <= w - 8; x += 8)
                {
                    var px = Vector256.Load(p + x);
                    if (Avx.TestZ(px, px)) continue;
                    var rb = Avx2.Add(Avx2.MultiplyLow(Avx2.And(px, mask00FF).AsUInt16(), va), v128);
                    rb = Avx2.ShiftRightLogical(Avx2.Add(rb, Avx2.ShiftRightLogical(rb, 8)), 8);
                    var ag = Avx2.Add(Avx2.MultiplyLow(Avx2.And(Avx2.ShiftRightLogical(px, 8), mask00FF).AsUInt16(), va), v128);
                    ag = Avx2.Add(ag, Avx2.ShiftRightLogical(ag, 8));
                    Vector256.Store(Avx2.Or(Avx2.And(rb.AsUInt32(), mask00FF), Avx2.And(ag.AsUInt32(), maskFF00)), p + x);
                }
            }
            for (; x < w; x++) if (p[x] != 0) p[x] = Px.Scale(p[x], a);
        });
        target.InvalidateOpacity();
    }

    private unsafe void MergeDown(Core.Doc d, Layer? l)
    {
        int i = d.ActiveIndex;
        if (l == null || i <= 0) { Toast("There is no layer below to merge into."); return; }
        var lower = d.Layers[i - 1];
        if (!lower.Visible) { Toast("The layer below is hidden."); return; }

        // Check l.Visible BEFORE expanding lower (0 copy when upper layer is hidden!).
        if (!l.Visible)
        {
            d.Layers.RemoveAt(i);
            d.ActiveIndex = i - 1;
            d.Commit("Merge Down", dirty: RectI.Empty);
            return;
        }

        if (lower.IsText) lower.Rasterize();
        var target = lower.CoverRect(l.X, l.Y, l.X + l.Width, l.Y + l.Height);
        if (lower.Opacity < 1)
        {
            uint a = (uint)Math.Round(Math.Clamp(lower.Opacity, 0, 1) * 255);
            ScaleSurfaceOpacity(target, a);
            lower.Opacity = 1;
        }

        // Band-parallel Skia blend of upper layer onto lower layer.
        byte upperAlpha = (byte)Math.Round(Math.Clamp(l.Opacity, 0, 1) * 255);
        if (upperAlpha > 0)
        {
            var skBlend = BlendModes.ToSk(l.Blend);
            int ox = l.X - lower.X, oy = l.Y - lower.Y;
            var hit = new RectI(ox, oy, l.Width, l.Height).Intersect(target.Bounds);
            if (!hit.IsEmpty)
            {
                using var img = l.Canvas.ToImage(opaqueHint: true);
                try
                {
                    void BlendBand(int y0, int y1)
                    {
                        using var sk = target.OpenBand(y0, y1);
                        using var paint = new SKPaint { Color = SKColors.White.WithAlpha(upperAlpha), BlendMode = skBlend };
                        sk.Canvas.DrawImage(img, ox, oy, SKSamplingOptions.Default, paint);
                    }
                    if (hit.Area >= (1 << 16) && hit.H >= 32)
                    {
                        const int StripH = 32;
                        int strips = (hit.H + StripH - 1) / StripH;
                        Parallel.For(0, strips, s =>
                        {
                            int y0 = hit.Y + s * StripH, y1 = Math.Min(hit.Bottom, y0 + StripH);
                            BlendBand(y0, y1);
                        });
                    }
                    else BlendBand(hit.Y, hit.Bottom);
                }
                finally { GC.KeepAlive(l.Canvas); }
            }
        }

        d.Layers.RemoveAt(i);
        d.ActiveIndex = i - 1;
        d.Commit("Merge Down", dirty: lower.Rect);
    }

    private void LayerFromSelection(Core.Doc d, bool cut)
    {
        var l = d.ActiveLayer;
        if (l == null) return;
        if (d.Selection == null || d.SelInfo == null)
        {
            if (!cut) _commands["duplicateLayer"]();
            else Toast("Make a selection first.");
            return;
        }
        // Intersect with both doc bounds and layer rect so small layers are never bloated.
        var b = d.SelInfo.CoverBounds.Intersect(d.Bounds).Intersect(l.Rect);
        if (b.IsEmpty)
        {
            d.InsertLayer(new Layer { Name = d.NextLayerName(), Opacity = l.Opacity, Blend = l.Blend });
            d.Commit(cut ? "Layer via Cut" : "Layer via Copy", dirty: RectI.Empty);
            return;
        }
        var c = l.Canvas.Crop(b.X - l.X, b.Y - l.Y, b.W, b.H);
        c.MaskIn(d.Selection, -b.X, -b.Y);
        if (cut)
        {
            if (l.IsText) l.Rasterize();
            l.Mutable().MaskOut(d.Selection, -l.X, -l.Y);
        }
        d.InsertLayer(new Layer { Name = d.NextLayerName(), Canvas = c, X = b.X, Y = b.Y, Opacity = l.Opacity, Blend = l.Blend });
        d.Commit(cut ? "Layer via Cut" : "Layer via Copy", dirty: l.Visible ? b : RectI.Empty);
    }

    private void ModifySelection(Core.Doc d, string kind, string label, string prompt)
    {
        if (d.Selection == null) { Toast("Make a selection first."); return; }
        if (PromptNumber(label, prompt, 5, 1, 200) is not { } r || Doc != d || d.Selection == null) return;
        var next = d.Selection.Modify(kind, r);
        var info = next.Analyze();
        if (info == null) { Toast("That would leave nothing selected."); return; }
        d.SetSelection(next, info);
        d.Commit(label, dirty: RectI.Empty);
    }

    /* ---------- sample document ---------- */

    /// <summary>A procedurally generated image so there is something to play with.</summary>
    public static Core.Doc MakeSampleDoc()
    {
        const int W = 1280, H = 800;
        var d = new Core.Doc(W, H, "Sample");
        var sky = new Surface(W, H, clear: false);
        using (var sk = sky.OpenCanvas())
        {
            var c = sk.Canvas;
            using var paint = new SKPaint { IsAntialias = true };
            using (var g = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, H),
                       [SKColor.Parse("#1d2b64"), SKColor.Parse("#f8a46b"), SKColor.Parse("#f7d794")], [0f, 0.55f, 1f], SKShaderTileMode.Clamp))
            {
                paint.Shader = g;
                c.DrawRect(0, 0, W, H, paint);
            }
            paint.Shader = null;
            // Sun with a soft glow.
            paint.Color = SKColor.Parse("#ffd27a");
            using (var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 40))
            {
                paint.MaskFilter = blur;
                c.DrawCircle(W * 0.68f, H * 0.52f, 90, paint);
            }
            paint.MaskFilter = null;
            paint.Color = SKColor.Parse("#fff6d5");
            c.DrawCircle(W * 0.68f, H * 0.52f, 90, paint);
        }
        sky.MarkOpaque(true);
        d.Layers.Add(new Layer { Name = "Sky", Canvas = sky });

        // Allocate only the tight vertical band the hills actually occupy (no full-doc alloc + crop!).
        int hillsY = (int)Math.Floor(H * 0.62 - 70.0 * 1.3) - 2;
        var hills = new Surface(W, H - hillsY);
        using (var sk = hills.OpenCanvas())
        {
            sk.Canvas.Translate(0, -hillsY);
            using var paint = new SKPaint { IsAntialias = true };
            foreach (var (col, bas, amp) in new[] { ("#3b3355", 0.62, 70.0), ("#2a2540", 0.72, 55.0), ("#16132a", 0.84, 40.0) })
            {
                paint.Color = SKColor.Parse(col);
                using var b = new SKPathBuilder();
                b.MoveTo(0, H);
                for (int x = 0; x <= W; x += 8)
                    b.LineTo(x, (float)(H * bas - Math.Sin(x / 170.0 + bas * 9) * amp - Math.Sin(x / 61.0 + bas * 3) * amp * 0.3));
                b.LineTo(W, H);
                b.Close();
                using var path = b.Detach();
                sk.Canvas.DrawPath(path, paint);
            }
        }
        d.Layers.Add(new Layer { Name = "Hills", Canvas = hills, X = 0, Y = hillsY });

        var title = new Layer { Name = AppInfo.Name, X = 60, Y = 60, Text = new TextProps(AppInfo.Name, "Georgia", 96, Rgb.White, true, false, "left") };
        title.RenderText();
        d.Layers.Add(title);
        d.ActiveIndex = 1;
        d.Commit("Open", initial: true);
        return d;
    }
}
