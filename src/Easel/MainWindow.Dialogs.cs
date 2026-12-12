using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Easel.Core;
using Easel.IO;
using Easel.Tools;
using Easel.UI;

namespace Easel;

/// <summary>Dialogs, and opening / saving / exporting files.</summary>
public partial class MainWindow
{
    private static readonly BitmapImage AboutLogo = CreateAboutLogo();

    private string _exportFormat = "png";
    private int _exportQuality = 90;

    private static BitmapImage CreateAboutLogo()
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri("pack://application:,,,/Assets/logo.png");
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /* ---------- helpers ---------- */

    private static TextBox NumBox(double value, double width = 90) => new() { Text = UiKit.Num(value), Width = width };

    /// <summary>Read a whole number in a range from a text box, or explain what is wrong.</summary>
    private static bool ReadInt(Dlg dlg, TextBox box, string what, int min, int max, out int value)
    {
        value = 0;
        if (!UiKit.TryNum(box.Text, out double v) || v < min || v > max)
        {
            dlg.Error($"{what} must be a number from {min} to {max}.");
            box.Focus();
            box.SelectAll();
            return false;
        }
        value = (int)Math.Round(v);
        return true;
    }

    private static bool ReadSize(Dlg dlg, TextBox w, TextBox h, out int width, out int height)
    {
        height = 0;
        if (!ReadInt(dlg, w, "Width", 1, Limits.MaxDim, out width) || !ReadInt(dlg, h, "Height", 1, Limits.MaxDim, out height)) return false;
        if (Limits.TooBig(width, height))
        {
            dlg.Error($"That is too large. Images can be {Limits.Text}.");
            return false;
        }
        return true;
    }

    private static void FocusFirst(Dlg dlg, TextBox box) => dlg.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

    private double? PromptNumber(string title, string label, double value, double min, double max)
    {
        var dlg = new Dlg(this, title, 320);
        var box = NumBox(value);
        dlg.Field(label, box, UiKit.Label("px"));
        FocusFirst(dlg, box);
        double? result = null;
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("OK", () =>
        {
            if (!ReadInt(dlg, box, label, (int)min, (int)max, out int v)) return false;
            result = v;
            return true;
        }, primary: true);
        return dlg.Run() ? result : null;
    }

    /* ---------- new / sizes ---------- */

    private void ShowNewDialog()
    {
        (string, string)[] presets =
        [
            ("custom", "Custom"), ("1920x1080", "1920 × 1080  (Full HD)"), ("1280x720", "1280 × 720  (HD)"), ("3840x2160", "3840 × 2160  (4K)"),
            ("1080x1080", "1080 × 1080  (Square post)"), ("1080x1920", "1080 × 1920  (Story)"), ("1200x630", "1200 × 630  (Social banner)"),
            ("800x600", "800 × 600"), ("512x512", "512 × 512  (Icon)"), ("2480x3508", "A4 @ 300 DPI"), ("2550x3300", "US Letter @ 300 DPI"),
        ];
        var dlg = new Dlg(this, "New Image", 420);
        var name = new TextBox { Text = "Untitled" };
        var w = NumBox(1280);
        var h = NumBox(720);
        bool syncing = false;
        ComboBox preset = null!;
        preset = UiKit.Select(presets, "1280x720", v =>
        {
            if (syncing || v == "custom") return;
            var parts = v.Split('x');
            syncing = true;
            w.Text = parts[0];
            h.Text = parts[1];
            syncing = false;
        });
        void MarkCustom()
        {
            if (syncing) return;
            string key = $"{w.Text.Trim()}x{h.Text.Trim()}";
            syncing = true;
            UiKit.SetValue(preset, presets.Any(p => p.Item1 == key) ? key : "custom");
            syncing = false;
        }
        w.TextChanged += (_, _) => MarkCustom();
        h.TextChanged += (_, _) => MarkCustom();
        var bg = UiKit.Select([("white", "White"), ("transparent", "Transparent"), ("fg", "Foreground colour"), ("bg", "Background colour")], "white");
        dlg.Field("Name", name);
        dlg.Field("Preset", preset);
        dlg.Field("Width", w, UiKit.Label("px"));
        dlg.Field("Height", h, UiKit.Label("px"));
        dlg.Field("Background", bg);
        FocusFirst(dlg, name);
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("Create", () =>
        {
            if (!ReadSize(dlg, w, h, out int W, out int H)) return false;
            Rgb? fill = UiKit.Value(bg) switch { "white" => Rgb.White, "fg" => Fg, "bg" => Bg, _ => null };
            string n = name.Text.Trim();
            AddDoc(Core.Doc.Create(W, H, n.Length > 0 ? n : "Untitled", fill));
            return true;
        }, primary: true);
        dlg.Run();
    }

    private void ShowImageSizeDialog()
    {
        var d = Doc!;
        var dlg = new Dlg(this, "Image Size", 400);
        var w = NumBox(d.Width);
        var h = NumBox(d.Height);
        var pct = NumBox(100, 70);
        double ratio = (double)d.Width / d.Height;
        bool syncing = false;
        var constrain = UiKit.Check("Constrain proportions", true);
        constrain.Margin = new Thickness(96, 6, 0, 6);

        void Sync(Action a)
        {
            if (syncing) return;
            syncing = true;
            a();
            syncing = false;
        }
        w.TextChanged += (_, _) => Sync(() =>
        {
            if (!UiKit.TryNum(w.Text, out double v) || v <= 0) return;
            if (constrain.IsChecked == true) h.Text = UiKit.Num(Math.Max(1, Math.Round(v / ratio)));
            pct.Text = UiKit.Num(Math.Round(v / d.Width * 1000) / 10);
        });
        h.TextChanged += (_, _) => Sync(() =>
        {
            if (!UiKit.TryNum(h.Text, out double v) || v <= 0) return;
            if (constrain.IsChecked == true)
            {
                w.Text = UiKit.Num(Math.Max(1, Math.Round(v * ratio)));
                pct.Text = UiKit.Num(Math.Round(v / d.Height * 1000) / 10);
            }
        });
        pct.TextChanged += (_, _) => Sync(() =>
        {
            if (!UiKit.TryNum(pct.Text, out double v) || v <= 0) return;
            w.Text = UiKit.Num(Math.Max(1, Math.Round(d.Width * v / 100)));
            h.Text = UiKit.Num(Math.Max(1, Math.Round(d.Height * v / 100)));
        });
        constrain.Checked += (_, _) => Sync(() =>
        {
            if (UiKit.TryNum(w.Text, out double v) && v > 0) h.Text = UiKit.Num(Math.Max(1, Math.Round(v / ratio)));
        });

        dlg.Text($"Current size: {d.Width} × {d.Height} px", muted: true);
        dlg.Field("Width", w, UiKit.Label("px"));
        dlg.Field("Height", h, UiKit.Label("px"));
        dlg.Field("Scale", pct, UiKit.Label("%"));
        dlg.Add(constrain);
        FocusFirst(dlg, w);
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("Resize", () =>
        {
            if (!ReadSize(dlg, w, h, out int W, out int H)) return false;
            if (W == d.Width && H == d.Height) return true;
            var old = Mouse.OverrideCursor;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                d.ScaleTo(W, H);
                d.Commit("Image Size");
            }
            finally { Mouse.OverrideCursor = old; }
            FitView(true);
            return true;
        }, primary: true);
        dlg.Run();
    }

    private void ShowCanvasSizeDialog()
    {
        var d = Doc!;
        var dlg = new Dlg(this, "Canvas Size", 400);
        var w = NumBox(d.Width);
        var h = NumBox(d.Height);
        int ax = 1, ay = 1;
        var anchors = new UniformGrid { Rows = 3, Columns = 3, Width = 84, Height = 84, HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < 9; i++)
        {
            int x = i % 3, y = i / 3;
            var b = new ToggleButton
            {
                Style = UiKit.Style("SegBtn"), IsChecked = x == 1 && y == 1, Margin = new Thickness(1), Padding = new Thickness(0),
                Content = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, Fill = UiKit.Brush("Text") },
            };
            b.Click += (_, _) =>
            {
                ax = x;
                ay = y;
                foreach (ToggleButton t in anchors.Children) t.IsChecked = t == b;
            };
            anchors.Children.Add(b);
        }
        dlg.Text($"Current size: {d.Width} × {d.Height} px. Layers keep their pixels; the canvas grows or is cut around the anchor.", muted: true);
        dlg.Field("Width", w, UiKit.Label("px"));
        dlg.Field("Height", h, UiKit.Label("px"));
        dlg.Field("Anchor", anchors);
        FocusFirst(dlg, w);
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("Resize", () =>
        {
            if (!ReadSize(dlg, w, h, out int W, out int H)) return false;
            if (W == d.Width && H == d.Height) return true;
            int ox = (int)Math.Round((W - d.Width) * ax / 2.0), oy = (int)Math.Round((H - d.Height) * ay / 2.0);
            d.ResizeCanvas(W, H, ox, oy);
            d.Commit("Canvas Size");
            FitView(true);
            return true;
        }, primary: true);
        dlg.Run();
    }

    private void ShowRenameDialog(Core.Doc d, Layer l)
    {
        var dlg = new Dlg(this, "Rename Layer", 360);
        var box = new TextBox { Text = l.Name, MaxLength = 120 };
        dlg.Field("Name", box);
        FocusFirst(dlg, box);
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("Rename", primary: true);
        if (!dlg.Run()) return;
        string name = box.Text.Trim();
        if (name.Length == 0 || name == l.Name || !d.Layers.Contains(l)) return;
        l.Name = name;
        d.Commit("Rename Layer", dirty: RectI.Empty);
    }

    /* ---------- text ---------- */

    private static unsafe Surface RecolorByAlpha(Surface src, Rgb color)
    {
        var dst = new Surface(src.Width, src.Height, clear: false);
        int cr = color.R, cg = color.G, cb = color.B;
        int n = src.Width * src.Height;
        uint* sp = src.Ptr, dp = dst.Ptr;
        for (int i = 0; i < n; i++)
        {
            uint a = sp[i] >> 24;
            dp[i] = a == 0 ? 0u : Px.Pack(cr, cg, cb, (int)a);
        }
        return dst;
    }

    public void ShowTextDialog(Layer? hit, Pt p)
    {
        var d = Doc;
        if (d == null || (hit != null && !d.Layers.Contains(hit))) return;
        FinishTransient();
        var textTool = _tools["text"];
        bool isNew = hit == null;
        int prevActive = d.ActiveIndex;

        TextProps start = hit?.Text ?? new TextProps("", textTool.S("font"), textTool.N("size"), Fg, textTool.B("bold"), textTool.B("italic"), "left");
        Layer layer;
        Surface? oldCanvas = hit?.Canvas;
        int oldX = hit?.X ?? 0, oldY = hit?.Y ?? 0;
        if (hit != null)
        {
            layer = hit;
            d.ActiveIndex = d.Layers.IndexOf(hit);
        }
        else
        {
            layer = new Layer { Name = "Text", Text = start };
            d.InsertLayer(layer);
        }
        RenderLayers();

        var dlg = new Dlg(this, isNew ? "Add Text" : "Edit Text", 460);
        var box = new TextBox
        {
            Text = start.Text, AcceptsReturn = true, AcceptsTab = false, TextWrapping = TextWrapping.NoWrap, Height = 110,
            VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 14, Margin = new Thickness(0, 0, 0, 8),
        };
        var fonts = TextRenderer.InstalledFonts().ToList();
        if (!fonts.Contains(start.Font)) fonts.Insert(0, start.Font);
        var font = UiKit.Select(fonts.Select(f => (f, f)).ToArray(), start.Font);
        var size = new RangeRow("Size", 4, 600, 1, start.Size, "px");
        Rgb color = start.Color;
        var swatchBrush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        var swatch = new Border
        {
            Width = 46, Height = 24, CornerRadius = new CornerRadius(3), BorderBrush = UiKit.Brush("BorderDark"),
            BorderThickness = new Thickness(1), Cursor = Cursors.Hand, HorizontalAlignment = HorizontalAlignment.Left,
            Background = swatchBrush,
        };
        var bold = UiKit.Check("Bold", start.Bold);
        var italic = UiKit.Check("Italic", start.Italic);
        italic.Margin = new Thickness(16, 0, 0, 0);
        var align = UiKit.Select([("left", "Left"), ("center", "Centre"), ("right", "Right")], start.Align);
        align.Width = 110;
        align.HorizontalAlignment = HorizontalAlignment.Left;

        TextProps Current() => new(box.Text.Replace("\r\n", "\n"), UiKit.Value(font), size.Value, color, bold.IsChecked == true, italic.IsChecked == true, UiKit.Value(align));

        TextProps? renderedProps = hit != null ? start : null;
        bool previewPending = false;
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };

        void RenderPreviewNow(bool colorOnly = false)
        {
            debounce.Stop();
            previewPending = false;
            var t = Current();
            if (renderedProps == t) return;
            var prevRect = layer.Rect;
            try
            {
                if (t.Text.Length == 0)
                {
                    layer.Text = t;
                    layer.Canvas = Layer.EmptySurface;
                    renderedProps = t;
                    dlg.Error("");
                }
                else if (colorOnly && renderedProps != null && !ReferenceEquals(layer.Canvas, Layer.EmptySurface) &&
                         renderedProps with { Color = t.Color } == t)
                {
                    // Alpha-only recolor during ColorDialog drag (<0.1 ms, zero DirectWrite re-rasterize!).
                    layer.Text = t;
                    layer.Canvas = RecolorByAlpha(layer.Canvas, t.Color);
                    renderedProps = t;
                    dlg.Error("");
                }
                else
                {
                    var canvas = TextRenderer.Render(t);
                    layer.Text = t;
                    layer.Canvas = canvas;
                    renderedProps = t;
                    dlg.Error("");
                }
            }
            catch (Exception ex) { dlg.Error(ex.Message); return; }
            if (isNew)
            {
                // Keep the first line's baseline where the user clicked, whatever the size.
                double pad = Math.Ceiling(t.Size * 0.3);
                layer.X = (int)Math.Round(p.X - pad);
                layer.Y = (int)Math.Round(p.Y - pad - t.Size * 0.6);
            }
            d.Invalidate(prevRect.Union(layer.Rect));
            RequestRender();
        }

        void SchedulePreview()
        {
            previewPending = true;
            debounce.Stop();
            debounce.Start();
        }

        debounce.Tick += (_, _) => RenderPreviewNow(colorOnly: false);

        box.TextChanged += (_, _) => SchedulePreview();
        font.SelectionChanged += (_, _) => SchedulePreview();
        size.Input += _ => SchedulePreview();
        bold.Checked += (_, _) => SchedulePreview();
        bold.Unchecked += (_, _) => SchedulePreview();
        italic.Checked += (_, _) => SchedulePreview();
        italic.Unchecked += (_, _) => SchedulePreview();
        align.SelectionChanged += (_, _) => SchedulePreview();
        swatch.MouseLeftButtonUp += (_, _) =>
        {
            Rgb before = color;
            var cd = new ColorDialog(dlg, "Text Colour", color);
            void Set(Rgb c)
            {
                color = c;
                swatchBrush.Color = Color.FromRgb(c.R, c.G, c.B);
                RenderPreviewNow(colorOnly: !previewPending);
            }
            cd.Changed = Set;
            cd.Cancelled = () => Set(before);
            cd.Run();
        };
        box.PreviewKeyDown += (_, e) =>
        {
            // Enter adds a line; Ctrl+Enter finishes.
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                dlg.Accept();
            }
        };

        dlg.Add(box);
        dlg.Field("Font", font);
        dlg.Add(size);
        var style = new StackPanel { Orientation = Orientation.Horizontal };
        style.Children.Add(bold);
        style.Children.Add(italic);
        dlg.Field("Colour", swatch);
        dlg.Field("Style", style);
        dlg.Field("Align", align);
        dlg.Text("Ctrl+Enter to finish.", muted: true);
        dlg.Loaded += (_, _) => { box.Focus(); box.CaretIndex = box.Text.Length; };
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton(isNew ? "Add" : "OK", primary: true).IsDefault = false;
        // Skip empty-string render on opening "Add Text".
        if (start.Text.Length > 0 && isNew) RenderPreviewNow();

        void Revert()
        {
            debounce.Stop();
            var prevRect = layer.Rect;
            if (isNew)
            {
                d.Layers.Remove(layer);
                d.ActiveIndex = Math.Clamp(prevActive, 0, Math.Max(0, d.Layers.Count - 1));
                if (!ReferenceEquals(layer.Canvas, Layer.EmptySurface)) d.Invalidate(prevRect);
            }
            else
            {
                layer.Text = start;
                layer.Canvas = oldCanvas!;
                layer.X = oldX;
                layer.Y = oldY;
                if (renderedProps != start) d.Invalidate(prevRect.Union(layer.Rect));
            }
            RenderLayers();
            RequestRender();
        }

        bool ok;
        try { ok = dlg.Run(); }
        catch { Revert(); throw; }
        finally { debounce.Stop(); }

        var final = Current();
        if (!ok) { Revert(); return; }

        // Ensure any pending debounced edit is rendered before committing.
        if (previewPending || renderedProps != final) RenderPreviewNow();

        // Remember the style for the next piece of text.
        textTool.Find("font")!.Str = final.Font;
        if (textTool.Find("size") is { } so) so.Num = Math.Clamp(final.Size, so.Min, so.Max);
        textTool.Find("bold")!.On = final.Bold;
        textTool.Find("italic")!.On = final.Italic;
        if (Tool == textTool) BuildOptions();

        if (final.Text.Trim().Length == 0)
        {
            // Empty text means "no text layer".
            if (isNew || d.Layers.Count == 1) { Revert(); return; }
            var delRect = layer.Rect;
            d.Layers.Remove(layer);
            d.ActiveIndex = Math.Clamp(d.ActiveIndex, 0, d.Layers.Count - 1);
            d.Commit("Delete Text Layer", dirty: delRect);
            return;
        }
        if (!isNew && final == start) { Revert(); return; } // nothing changed: no history state
        string first = final.Text.Split('\n').FirstOrDefault(s => s.Trim().Length > 0)?.Trim() ?? "Text";
        layer.Name = first.Length > 32 ? first[..32] : first;
        d.Commit(isNew ? "Add Text" : "Edit Text", dirty: RectI.Empty);
    }

    /* ---------- help ---------- */

    private void ShowShortcutsDialog()
    {
        var dlg = new Dlg(this, "Keyboard Shortcuts", 560);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var cols = new[] { new StackPanel { Margin = new Thickness(0, 0, 14, 0) }, new StackPanel { Margin = new Thickness(14, 0, 0, 0) } };
        Grid.SetColumn(cols[1], 1);
        grid.Children.Add(cols[0]);
        grid.Children.Add(cols[1]);

        void Head(StackPanel col, string text) => col.Children.Add(new TextBlock
        {
            Text = text.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = UiKit.Brush("Muted"), Margin = new Thickness(0, 10, 0, 5),
        });
        void Row(StackPanel col, string label, string keys)
        {
            var dp = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var k = new Border
            {
                Child = new TextBlock { Text = keys, FontSize = 11.5 }, Background = UiKit.Brush("Bg3"), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 1, 6, 2),
            };
            DockPanel.SetDock(k, Dock.Right);
            dp.Children.Add(k);
            dp.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            col.Children.Add(dp);
        }

        Head(cols[0], "Tools");
        foreach (string id in ToolOrder) Row(cols[0], _tools[id].Name, _tools[id].Hotkey);
        Head(cols[0], "Canvas");
        Row(cols[0], "Pan", "Space + drag");
        Row(cols[0], "Pan (any tool)", "Middle button");
        Row(cols[0], "Zoom", "Mouse wheel");
        Row(cols[0], "Scroll", "Shift / Alt + wheel");
        Row(cols[0], "Nudge layer or selection", "Arrow keys");
        Row(cols[0], "Cancel the current action", "Esc");

        Head(cols[1], "Commands");
        var seen = new HashSet<string>();
        foreach (var (combo, cmd) in ShortcutList)
        {
            if (!seen.Add(cmd)) continue;
            if (!_commandLabels.TryGetValue(cmd, out var label))
            {
                label = cmd switch
                {
                    "swapColors" => "Swap colours", "resetColors" => "Reset colours", "brushSmaller" => "Smaller brush", "brushBigger" => "Bigger brush",
                    "nextDocument" => "Next document", "previousDocument" => "Previous document", _ => null,
                };
                if (label == null) continue;
            }
            Row(cols[1], label, FormatShortcut(combo));
        }
        dlg.Add(new ScrollViewer { Content = grid, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) });
        dlg.AddButton("Close", primary: true);
        dlg.Run();
    }

    private void ShowAboutDialog()
    {
        var dlg = new Dlg(this, $"About {AppInfo.Name}", 400);
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 10) };
        head.Children.Add(new Image { Source = AboutLogo, Width = 52, Height = 52 });
        var titles = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = AppInfo.Name, FontSize = 22, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = $"Version {AppInfo.Version}", Foreground = UiKit.Brush("Muted") });
        head.Children.Add(titles);
        dlg.Add(head);
        dlg.Text("A fast, private image editor for Windows: layers, selections, brushes, adjustments and filters.");
        dlg.Text("No ads, no accounts, no tracking. Your images never leave your computer.", muted: true);
        dlg.AddButton("Close", primary: true);
        dlg.Run();
    }

    /* ---------- files ---------- */

    private void ShowOpenDialog(bool asLayers)
    {
        string images = string.Join(";", ImageIO.ImageExtensions.Select(e => "*" + e));
        var dlg = new OpenFileDialog
        {
            Title = asLayers ? "Open as Layer" : "Open", Multiselect = true, CheckFileExists = true,
            Filter = asLayers
                ? $"Images|{images}|All files|*.*"
                : $"Images and projects|{images};*{ImageIO.ProjectExt}|Images|{images}|{AppInfo.Name} projects|*{ImageIO.ProjectExt}|All files|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;
        OpenPaths(dlg.FileNames, asLayers);
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string s = new string(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return s.Length > 0 ? s : "Untitled";
    }

    private bool SaveProject(Core.Doc d, bool saveAs)
    {
        string? path = d.ProjectPath;
        if (saveAs || path == null)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Save Project", FileName = SafeFileName(d.Name) + ImageIO.ProjectExt, DefaultExt = ImageIO.ProjectExt, AddExtension = true,
                OverwritePrompt = true, Filter = $"{AppInfo.Name} project|*{ImageIO.ProjectExt}",
            };
            if (path != null) dlg.InitialDirectory = Path.GetDirectoryName(path);
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            ProjectFile.Save(d, path);
            d.ProjectPath = path;
            d.Name = ImageIO.BaseName(Path.GetFileName(path));
            d.MarkSaved();
            UpdateTitleAndTabs();
            Toast($"Saved {Path.GetFileName(path)}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OutOfMemoryException)
        {
            Toast($"Could not save: {ex.Message}");
            return false;
        }
        finally { Mouse.OverrideCursor = old; }
    }

    private void ShowExportDialog()
    {
        var d = Doc!;
        var dlg = new Dlg(this, "Export As", 400);
        var format = UiKit.Select([("png", "PNG — lossless, keeps transparency"), ("jpg", "JPEG — small, no transparency"), ("webp", "WebP — small, keeps transparency")], _exportFormat);
        var quality = new RangeRow("Quality", 1, 100, 1, _exportQuality);
        void Sync() => quality.Visibility = UiKit.Value(format) == "png" ? Visibility.Collapsed : Visibility.Visible;
        format.SelectionChanged += (_, _) => Sync();
        Sync();
        dlg.Text($"{d.Width} × {d.Height} px, all visible layers merged.", muted: true);
        dlg.Field("Format", format);
        dlg.Add(quality);
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("Export…", primary: true);
        if (!dlg.Run()) return;
        _exportFormat = UiKit.Value(format);
        _exportQuality = (int)Math.Round(quality.Value);
        ExportImage(d, _exportFormat, _exportQuality);
    }

    private void ExportImage(Core.Doc d, string format, int quality)
    {
        string ext = "." + format;
        string label = format switch { "jpg" => "JPEG image|*.jpg;*.jpeg", "webp" => "WebP image|*.webp", _ => "PNG image|*.png" };
        var dlg = new SaveFileDialog
        {
            Title = "Export", FileName = SafeFileName(d.Name) + ext, DefaultExt = ext, AddExtension = true, OverwritePrompt = true, Filter = label,
        };
        if (d.ProjectPath != null) dlg.InitialDirectory = Path.GetDirectoryName(d.ProjectPath);
        if (dlg.ShowDialog(this) != true) return;
        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            using var data = ImageIO.EncodeData(d.Composite(), format, quality);
            ImageIO.WriteAtomic(dlg.FileName, data);
            Toast($"Exported {Path.GetFileName(dlg.FileName)} ({FormatBytes(data.Size)})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OutOfMemoryException or InvalidOperationException)
        {
            Toast($"Could not export: {ex.Message}");
        }
        finally { Mouse.OverrideCursor = old; }
    }

    private static string FormatBytes(long n) => n < 1024 ? $"{n} B"
        : n < 1024 * 1024 ? (n / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB"
        : (n / 1048576.0).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
}
