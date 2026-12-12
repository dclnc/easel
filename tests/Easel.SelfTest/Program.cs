using System.Diagnostics;
using System.IO;
using Easel.Core;
using Easel.IO;
using Easel.Tools;
using SkiaSharp;

// Headless checks of the editing engine, plus a few timings. Exit code = number of failures.
//   Easel.SelfTest            run the tests
//   Easel.SelfTest --bench    also print timings on a 12-megapixel document

internal static unsafe class Program
{
    private static int _failed, _passed;

    private static void Check(bool ok, string what)
    {
        if (ok) { _passed++; return; }
        _failed++;
        Console.WriteLine("  FAIL: " + what);
    }

    private static void Section(string name, Action body)
    {
        Console.WriteLine(name);
        try { body(); }
        catch (Exception ex) { _failed++; Console.WriteLine($"  FAIL: threw {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); }
    }

    private static uint Xs(ref uint s) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return s; }

    /// <summary>Random image with a mix of opaque, transparent and semi-transparent pixels.</summary>
    private static Surface Noise(int w, int h, uint seed, bool opaque = false)
    {
        var s = new Surface(w, h);
        uint r = seed * 2654435761u + 1;
        for (int i = 0; i < w * h; i++)
        {
            uint v = Xs(ref r);
            int a = opaque ? 255 : (v >> 28) switch { < 6 => 255, < 9 => 0, _ => (int)((v >> 20) & 255) };
            s.Ptr[i] = Px.Pack((int)(v & 255), (int)((v >> 8) & 255), (int)((v >> 16) & 255), a);
        }
        return s;
    }

    private static int MaxDiff(Surface a, Surface b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return 999;
        int m = 0;
        byte* p = (byte*)a.Ptr, q = (byte*)b.Ptr;
        for (long i = 0; i < a.ByteSize; i++) m = Math.Max(m, Math.Abs(p[i] - q[i]));
        return m;
    }

    private static bool Same(Surface a, Surface b) => MaxDiff(a, b) == 0;

    [STAThread]
    private static int Main(string[] args)
    {
        bool bench = args.Contains("--bench");

        Section("pixel maths", () =>
        {
            bool ok = true;
            for (int a = 1; a < 256 && ok; a++)
                for (int v = 0; v < 256; v++)
                {
                    uint p = Px.Pack(v, 255 - v, v / 2, a);
                    Px.Unpack(p, out int r, out int g, out int b, out int al);
                    // Re-premultiplying the unpacked value must reproduce the stored pixel exactly.
                    if (Px.Pack(r, g, b, al) != p) { ok = false; Console.WriteLine($"   a={a} v={v}"); break; }
                }
            Check(ok, "premultiply ∘ unpremultiply is stable");
            Check(Px.Scale(0xFFFFFFFF, 128) == 0x80808080, "Scale half");
            Check(Px.Scale(0x80402010, 255) == 0x80402010, "Scale identity");
            Check(Px.Scale(0x80402010, 0) == 0, "Scale zero");
        });

        Section("surface", () =>
        {
            var s = Noise(37, 23, 1);
            Check(Same(s, s.Clone()), "clone");
            var c = s.Crop(-5, -3, 50, 30);
            Check(c.GetPixel(5, 3) == s.GetPixel(0, 0) && c.GetPixel(0, 0) == 0 && c.GetPixel(41, 25) == s.GetPixel(36, 22), "crop with padding");
            Check(Same(c.Crop(5, 3, 37, 23), s), "crop back");
            var e = new Surface(40, 30);
            Check(e.ContentBounds() == null, "empty bounds");
            e.Fill(new RectI(7, 9, 5, 4), 0xFF112233);
            Check(e.ContentBounds() == new RectI(7, 9, 5, 4), "content bounds");
            Check(!e.IsOpaque(true), "not opaque");
            var o = Noise(64, 64, 3, opaque: true);
            Check(o.IsOpaque(true), "opaque scan");
            var oc = o.Clone();
            Check(oc.IsOpaque(false), "clone preserves opaque state");
            oc.Clear(new RectI(2, 2, 4, 4));
            Check(!oc.IsOpaque(false) && !oc.IsOpaque(true), "Clear(RectI) invalidates opaque cache");
            oc.Fill(0xFF112233);
            Check(oc.IsOpaque(false), "opaque Fill sets opaque cache");
            oc.MaskOut(Mask.FromRect(64, 64, new RectI(0, 0, 5, 5)), 0, 0);
            Check(!oc.IsOpaque(false) && !oc.IsOpaque(true), "MaskOut invalidates opaque cache");
            oc.Fill(0xFF112233);
            using (oc.OpenCanvas()) { }
            Check(!oc.IsOpaque(false), "OpenCanvas invalidates opaque cache");
            var oobFlood = SurfaceOps.Flood(o, -1, 0, 10, true);
            Check(oobFlood.All(b => b == 0), "Flood out-of-bounds returns empty mask");
            foreach (FlipKind k in Enum.GetValues<FlipKind>())
            {
                var t = Resample.Transform(s, k);
                var back = k switch
                {
                    FlipKind.Cw => Resample.Transform(t, FlipKind.Ccw),
                    FlipKind.Ccw => Resample.Transform(t, FlipKind.Cw),
                    _ => Resample.Transform(t, k),
                };
                Check(Same(back, s), $"transform {k} round trip");
            }
            var cw = Resample.Transform(s, FlipKind.Cw);
            Check(cw.Width == 23 && cw.Height == 37 && cw.GetPixel(22, 0) == s.GetPixel(0, 0) && cw.GetPixel(0, 0) == s.GetPixel(0, 22), "rotate cw orientation");
        });

        Section("masks and selection outline", () =>
        {
            var m = Mask.FromRect(100, 80, new RectI(10, 20, 30, 15));
            var info = m.Analyze();
            Check(info != null && info.Bounds == new RectI(10, 20, 30, 15), "rect bounds");
            Check(info != null && info.Segs.Length == 16, $"rect has 4 edges (got {info?.Segs.Length / 4})");
            Check(new Mask(10, 10).Analyze() == null, "empty mask");
            var all = Mask.All(64, 48).Analyze();
            Check(all != null && all.Bounds == new RectI(0, 0, 64, 48) && all.Segs.Length == 16, "select all outline");

            // Outline of a random blob must match a brute-force edge count.
            var rnd = new Mask(61, 47);
            uint r = 12345;
            for (int i = 0; i < rnd.Data.Length; i++) rnd.Data[i] = (byte)(Xs(ref r) % 3 == 0 ? 255 : 0);
            var ri = rnd.Analyze()!;
            long edgeLen = 0;
            for (int i = 0; i < ri.Segs.Length; i += 4) edgeLen += Math.Abs(ri.Segs[i + 2] - ri.Segs[i]) + Math.Abs(ri.Segs[i + 3] - ri.Segs[i + 1]);
            long brute = 0;
            bool In(int x, int y) => x >= 0 && y >= 0 && x < 61 && y < 47 && rnd.Data[y * 61 + x] >= 128;
            for (int y = 0; y <= 47; y++) for (int x = 0; x <= 61; x++)
            {
                if (In(x, y) != In(x, y - 1) && x < 61) brute++;
                if (In(x, y) != In(x - 1, y) && y < 47) brute++;
            }
            Check(edgeLen == brute, $"outline length {edgeLen} == brute force {brute}");

            var a = Mask.FromRect(50, 50, new RectI(0, 0, 30, 30));
            var b = Mask.FromRect(50, 50, new RectI(20, 20, 30, 30));
            Check(Mask.Combine(a, b, SelMode.Add)!.Analyze()!.Bounds == new RectI(0, 0, 50, 50), "add");
            Check(Mask.Combine(a, b, SelMode.Intersect)!.Analyze()!.Bounds == new RectI(20, 20, 10, 10), "intersect");
            var sub = Mask.Combine(a, b, SelMode.Subtract)!;
            Check(sub.Data[25 * 50 + 25] == 0 && sub.Data[5 * 50 + 5] == 255, "subtract");
            Check(Mask.Combine(null, b, SelMode.Subtract) == null, "subtract from nothing");
            Check(Mask.Invert(a, 50, 50).Data[0] == 0 && Mask.Invert(null, 5, 5).Data[0] == 255, "invert");
            Check(m.Modify("expand", 3).Analyze()!.Bounds == new RectI(7, 17, 36, 21), "expand");
            Check(m.Modify("contract", 3).Analyze()!.Bounds == new RectI(13, 23, 24, 9), "contract");
            Check(Mask.All(40, 40).Modify("contract", 5).Analyze()!.Bounds == new RectI(0, 0, 40, 40), "contract ignores canvas edge");
            var f = m.Modify("feather", 6);
            Check(f.Data[27 * 100 + 25] > 250 && f.Data[20 * 100 + 25] is > 100 and < 160 && f.Data[5 * 100 + 5] == 0, "feather");
            var fi = f.Analyze()!;
            Check(fi.CoverBounds.Contains(fi.Bounds) && fi.CoverBounds.W > fi.Bounds.W && fi.CoverBounds.H > fi.Bounds.H, "feathered CoverBounds includes halo outside 50% Bounds");
            Check(info!.CoverBounds == info.Bounds, "sharp selection CoverBounds matches Bounds");
            Check(m.Translate(5, -5, 100, 80).Analyze()!.Bounds == new RectI(15, 15, 30, 15), "translate");
            Check(m.Transform(FlipKind.Cw).Analyze()!.Bounds == new RectI(80 - 35, 10, 15, 30), "mask rotate cw");
            Check(m.Scale(200, 160).Analyze()!.Bounds == new RectI(20, 40, 60, 30), "mask scale");
            var tinyScale = m.Scale(0, -5);
            Check(tinyScale.Width == 1 && tinyScale.Height == 1, "mask scale clamps non-positive dimensions");

            var s = new Surface(100, 80);
            s.Fill(0xFFFF0000);
            var s2 = s.Clone();
            s.MaskIn(m, 0, 0);
            Check(s.ContentBounds() == new RectI(10, 20, 30, 15), "MaskIn");
            s2.MaskOut(m, 0, 0);
            Check(s2.GetPixel(15, 25) == 0 && s2.GetPixel(0, 0) == 0xFFFF0000, "MaskOut");
            s.AddFrom(s2);
            Check(s.IsOpaque(true), "MaskIn + MaskOut halves add back to the whole");
            var off = new Surface(20, 20);
            off.Fill(0xFF00FF00);
            off.MaskIn(m, -15, -25); // surface sits at (15, 25) in mask space
            Check(off.GetPixel(0, 0) == 0xFF00FF00 && off.GetPixel(19, 0) == 0xFF00FF00 && off.GetPixel(0, 12) == 0, "MaskIn with offset");
        });

        Section("blur", () =>
        {
            var flat = new Surface(90, 70);
            flat.Fill(0xFF336699);
            foreach (double sigma in new[] { 0.5, 1.2, 2, 7.5, 40 })
                Check(MaxDiff(Blur.Gaussian(flat, sigma), flat) == 0, $"flat image unchanged at sigma {sigma}");

            // Compare against a straightforward floating-point Gaussian.
            var src = Noise(96, 64, 7, opaque: true);
            foreach (double sigma in new[] { 0.8, 3.0, 9.0 })
            {
                var got = Blur.Gaussian(src, sigma);
                var want = ReferenceGaussian(src, sigma);
                int d = MaxDiff(got, want);
                // Three box passes only approximate a Gaussian; a handful of levels on pure noise is expected.
                Check(d <= (sigma < 1.5 ? 2 : 10), $"sigma {sigma}: max difference from reference {d}");
            }
            var mask = Mask.FromRect(80, 60, new RectI(20, 20, 40, 20));
            var bm = Blur.Gaussian(mask, 4);
            long sumA = 0, sumB = 0;
            foreach (var v in mask.Data) sumA += v;
            foreach (var v in bm.Data) sumB += v;
            Check(Math.Abs(sumA - sumB) < sumA / 100, "mask blur preserves total coverage");
        });

        Section("filters", () =>
        {
            var src = Noise(83, 61, 11);
            foreach (var f in Filters.All)
            {
                var o = f.Apply(src, f.Defaults());
                Check(o.Width == src.Width && o.Height == src.Height && !ReferenceEquals(o, src), $"{f.Key} returns a new same-size surface");
                bool alphaOk = true, premulOk = true;
                for (int i = 0; i < 83 * 61; i++)
                {
                    uint p = o.Ptr[i], a = p >> 24;
                    if (!f.Expand && f.Key != "pixelate" && a != src.Ptr[i] >> 24) alphaOk = false;
                    if (((p >> 16) & 255) > a || ((p >> 8) & 255) > a || (p & 255) > a) premulOk = false;
                }
                Check(alphaOk, $"{f.Key} keeps alpha");
                Check(premulOk, $"{f.Key} output is validly premultiplied");
            }
            var opaque = Noise(64, 64, 5, opaque: true);
            var inv = Filters.ByKey["invert"];
            Check(Same(inv.Apply(inv.Apply(opaque, []), []), opaque), "invert twice is identity");
            var bc = Filters.ByKey["brightnessContrast"];
            Check(Same(bc.Apply(opaque, bc.Defaults()), opaque), "neutral brightness/contrast is identity");
            var lv = Filters.ByKey["levels"];
            Check(Same(lv.Apply(opaque, lv.Defaults()), opaque), "neutral levels is identity");
            var hs = Filters.ByKey["hueSaturation"];
            Check(MaxDiff(hs.Apply(opaque, hs.Defaults()), opaque) <= 1, "neutral hue/saturation is identity");
            var des = Filters.ByKey["desaturate"].Apply(opaque, []);
            bool grey = true;
            for (int i = 0; i < 64 * 64; i++) { uint p = des.Ptr[i]; if ((p & 255) != ((p >> 8) & 255) || (p & 255) != ((p >> 16) & 255)) grey = false; }
            Check(grey, "desaturate gives greys");
            var px = Filters.ByKey["pixelate"];
            var v = px.Defaults(); v["size"] = 8;
            var pix = px.Apply(opaque, v);
            Check(pix.GetPixel(0, 0) == pix.GetPixel(7, 7) && pix.GetPixel(8, 0) == pix.GetPixel(15, 7), "pixelate cells are uniform");
        });

        Section("compositing", () =>
        {
            var doc = new Doc(200, 150);
            doc.Layers.Add(new Layer { Name = "bg", Canvas = Noise(200, 150, 21, opaque: true) });
            doc.Layers.Add(new Layer { Name = "a", Canvas = Noise(120, 90, 22), X = 30, Y = 20, Opacity = 0.6, Blend = BlendMode.Multiply });
            doc.Layers.Add(new Layer { Name = "b", Canvas = Noise(260, 60, 23), X = -20, Y = 70, Blend = BlendMode.Screen });
            doc.Layers.Add(new Layer { Name = "hidden", Canvas = Noise(200, 150, 24), Visible = false });
            doc.Commit("Open", initial: true);
            var full = doc.Composite().Clone();
            Check(full.IsOpaque(true), "composite over opaque background is opaque");

            // Reference: one Skia canvas, no bands, no shortcuts.
            var reference = new Surface(200, 150);
            using (var sk = reference.OpenCanvas())
            {
                foreach (var l in doc.Layers.Where(l => l.Visible))
                {
                    using var paint = new SKPaint { Color = new SKColor(255, 255, 255, (byte)Math.Round(l.Opacity * 255)), BlendMode = BlendModes.ToSk(l.Blend) };
                    l.Canvas.DrawTo(sk.Canvas, l.X, l.Y, paint);
                }
            }
            Check(MaxDiff(full, reference) == 0, $"matches single-pass reference (diff {MaxDiff(full, reference)})");

            // Dirty-rectangle updates must converge on the same image.
            doc.Layers[1].X += 13;
            doc.Invalidate(new RectI(30, 20, 133, 90));
            var partial = doc.Composite().Clone();
            doc.Invalidate();
            Check(Same(partial, doc.Composite()), "partial recomposite equals full recomposite");

            // Live-preview renderer path.
            var l1 = doc.Layers[1];
            var stroke = Noise(200, 150, 30);
            l1.Render = c =>
            {
                l1.Canvas.DrawTo(c, l1.X, l1.Y);
                using var p = new SKPaint { Color = new SKColor(255, 255, 255, 128), BlendMode = SKBlendMode.DstOut };
                stroke.DrawTo(c, 0, 0, p);
            };
            doc.Invalidate();
            var live = doc.Composite().Clone();
            l1.Render = null;
            var baked = l1.Canvas.Crop(-l1.X, -l1.Y, 200, 150);
            using (var sk = baked.OpenCanvas())
            {
                using var p = new SKPaint { Color = new SKColor(255, 255, 255, 128), BlendMode = SKBlendMode.DstOut };
                stroke.DrawTo(sk.Canvas, 0, 0, p);
            }
            l1.Canvas = baked; l1.X = 0; l1.Y = 0;
            doc.Invalidate();
            Check(MaxDiff(live, doc.Composite()) == 0, "live preview equals the committed result");

            // Large document: exercises the parallel bands and the opaque-layer shortcut.
            var big = new Doc(1400, 1100);
            big.Layers.Add(new Layer { Canvas = Noise(1400, 1100, 40) });
            big.Layers.Add(new Layer { Canvas = Noise(1400, 1100, 41, opaque: true) });
            big.Layers.Add(new Layer { Canvas = Noise(900, 700, 42), X = 100, Y = 200, Opacity = 0.5 });
            var bigRef = new Surface(1400, 1100);
            using (var sk = bigRef.OpenCanvas())
                foreach (var l in big.Layers)
                {
                    using var paint = new SKPaint { Color = new SKColor(255, 255, 255, (byte)Math.Round(l.Opacity * 255)) };
                    l.Canvas.DrawTo(sk.Canvas, l.X, l.Y, paint);
                }
            Check(MaxDiff(big.Composite(), bigRef) == 0, "banded composite with opaque shortcut matches reference");

            // Mip levels follow edits.
            var m1 = big.CompositeLevel(2).Clone();
            Check(m1.Width == 350 && m1.Height == 275, "mip level size");
            big.Layers[2].Canvas = Noise(900, 700, 43);
            big.Invalidate(new RectI(100, 200, 900, 700));
            var m2 = big.CompositeLevel(2).Clone();
            big.ReleaseCaches();
            Check(Same(m2, big.CompositeLevel(2)), "incrementally updated mip equals rebuilt mip");
            Check(!Same(m1, m2), "mip changed after edit");
        });

        Section("history", () =>
        {
            var d = Doc.Create(64, 64, "t", Rgb.White);
            Check(!d.Modified && !d.CanUndo, "fresh document");
            d.ActiveLayer!.Mutable().Fill(0xFFFF0000);
            d.Commit("Fill");
            Check(d.Modified && d.CanUndo, "modified after commit");
            d.Undo();
            Check(!d.Modified && d.ActiveLayer!.Canvas.GetPixel(3, 3) == 0xFFFFFFFF, "undo restores pixels and saved state");
            d.Redo();
            Check(d.Modified && d.ActiveLayer!.Canvas.GetPixel(3, 3) == 0xFFFF0000, "redo");
            d.SetSelection(Mask.FromRect(64, 64, new RectI(4, 4, 8, 8)));
            d.CropTo(4, 4, 8, 8);
            d.Commit("Crop");
            Check(d.Width == 8 && d.SelInfo!.Bounds == new RectI(0, 0, 8, 8), "crop keeps selection aligned");
            d.TransformAll(FlipKind.Cw);
            d.ScaleTo(32, 32);
            Check(d.Width == 32 && d.ActiveLayer!.Width == 32 && d.Selection!.Width == 32, "rotate + scale");
            for (int i = 0; i < Doc.MaxHistory + 10; i++) d.Commit("x");
            Check(d.History.Count == Doc.MaxHistory, "history is capped");
        });

        Section("viewport", () =>
        {
            var doc = new Doc(300, 200);
            doc.Layers.Add(new Layer { Canvas = Noise(300, 200, 50, opaque: true) });
            int vw = 640, vh = 480;
            var frame = new Surface(vw, vh);
            doc.View.Zoom = 1; doc.View.X = 50; doc.View.Y = 40;
            ViewBlit.Draw(frame.Ptr, vw, vw, vh, doc);
            var comp = doc.Composite();
            bool ok = frame.GetPixel(0, 0) == ViewBlit.Background;
            for (int y = 0; y < 200 && ok; y++) for (int x = 0; x < 300; x++)
                if (frame.GetPixel(50 + x, 40 + y) != comp.GetPixel(x, y)) { ok = false; break; }
            Check(ok, "100% view is a pixel-exact copy");

            doc.View.Zoom = 4; doc.View.X = -100; doc.View.Y = -60;
            ViewBlit.Draw(frame.Ptr, vw, vw, vh, doc);
            Check(frame.GetPixel(0, 0) == comp.GetPixel(25, 15) && frame.GetPixel(3, 3) == comp.GetPixel(25, 15) && frame.GetPixel(4, 4) == comp.GetPixel(26, 16), "400% view is nearest-neighbour");

            doc.View.Zoom = 0.5; doc.View.X = 10; doc.View.Y = 10;
            ViewBlit.Draw(frame.Ptr, vw, vw, vh, doc);
            Check(frame.GetPixel(10, 10) == doc.CompositeLevel(1).GetPixel(0, 0), "50% view shows the half-size level");

            // Every zoom / offset combination must stay inside the frame (guard rows would be corrupted otherwise).
            var guarded = new Surface(vw, vh + 2);
            guarded.Fill(0xDEADBEEF);
            uint rs = 99;
            foreach (double z in new[] { 0.01, 0.03, 0.2, 0.3333, 0.7, 1, 1.5, 2, 3, 12, 32, 64 })
                for (int k = 0; k < 6; k++)
                {
                    doc.View.Zoom = z;
                    doc.View.X = (int)(Xs(ref rs) % 2000) - 1200;
                    doc.View.Y = (int)(Xs(ref rs) % 2000) - 1200;
                    ViewBlit.Draw(guarded.Ptr + vw, vw, vw, vh, doc);
                }
            bool guards = true;
            for (int x = 0; x < vw; x++) if (guarded.GetPixel(x, 0) != 0xDEADBEEF || guarded.GetPixel(x, vh + 1) != 0xDEADBEEF) guards = false;
            Check(guards, "no writes outside the frame at any zoom");
            bool opaque = true;
            for (int i = vw; i < vw * (vh + 1); i++) if (guarded.Ptr[i] >> 24 != 255) opaque = false;
            Check(opaque, "every frame pixel is written and opaque");

            var sel = Mask.FromRect(300, 200, new RectI(-5, -5, 400, 400)).Analyze()!;
            ViewBlit.DrawAnts(guarded.Ptr + vw, vw, vw, vh, sel, 7.3, -333.3, 120.7, 3);
            guards = true;
            for (int x = 0; x < vw; x++) if (guarded.GetPixel(x, 0) != 0xDEADBEEF || guarded.GetPixel(x, vh + 1) != 0xDEADBEEF) guards = false;
            Check(guards, "marching ants are clipped to the frame");
        });

        Section("image and project files", () =>
        {
            var src = Noise(120, 80, 60);
            var png = ImageIO.Decode(ImageIO.EncodePng(src));
            Check(MaxDiff(png, src) == 0, "PNG round trip is lossless");
            Check(MaxDiff(ImageIO.Decode(ImageIO.EncodePng(src, fast: true)), src) == 0, "fast PNG round trip is lossless");
            var smooth = new Surface(120, 80);
            for (int y = 0; y < 80; y++) for (int x = 0; x < 120; x++) smooth.Row(y)[x] = Px.Pack(x * 2, y * 3, 128, 255);
            var jpg = ImageIO.Decode(ImageIO.Encode(smooth, "jpg", 95));
            Check(jpg.Width == 120 && MaxDiff(jpg, smooth) < 12 && jpg.IsOpaque(true), $"JPEG round trip (diff {MaxDiff(jpg, smooth)})");
            var webp = ImageIO.Decode(ImageIO.Encode(src, "webp", 100));
            Check(MaxDiff(webp, src) <= 1, $"lossless WebP round trip (diff {MaxDiff(webp, src)})");
            Check(ImageIO.Encode(smooth, "webp", 80).Length > 0, "lossy WebP");
            var svg = ImageIO.Decode("<svg xmlns='http://www.w3.org/2000/svg' width='40' height='30'><rect width='40' height='30' fill='#ff0000'/></svg>"u8.ToArray(), ".svg");
            Check(svg.Width == 40 && svg.Height == 30 && svg.GetPixel(20, 15) == 0xFFFF0000, "SVG rasterises");
            bool svgHugeThrew = false;
            try { ImageIO.Decode("<svg xmlns='http://www.w3.org/2000/svg' width='999999999999' height='999999999999'><rect width='10' height='10'/></svg>"u8.ToArray(), ".svg"); }
            catch (InvalidDataException) { svgHugeThrew = true; }
            Check(svgHugeThrew, "oversized SVG is rejected without int overflow");
            bool threw = false;
            try { ImageIO.Decode([1, 2, 3, 4, 5]); } catch (InvalidDataException) { threw = true; }
            Check(threw, "garbage input is rejected cleanly");

            var doc = new Doc(120, 80, "Round trip");
            doc.Layers.Add(new Layer { Name = "Base", Canvas = Noise(120, 80, 61, opaque: true) });
            doc.Layers.Add(new Layer { Name = "Über \"layer\" +/", Canvas = Noise(50, 40, 62), X = -7, Y = 13, Opacity = 0.35, Blend = BlendMode.Overlay, Visible = false });
            var text = new Layer { Name = "Hello", X = 5, Y = 6, Text = new TextProps("Hello\nWorld", "Georgia", 24, new Rgb(10, 200, 30), true, false, "center") };
            text.RenderText();
            doc.Layers.Add(text);
            doc.ActiveIndex = 1;
            doc.Commit("Open", initial: true);
            string path = Path.Combine(Path.GetTempPath(), $"easel-selftest-{Environment.ProcessId}.ppee");
            try
            {
                ProjectFile.Save(doc, path);
                var back = ProjectFile.Load(path);
                Check(back.Width == 120 && back.Height == 80 && back.ActiveIndex == 1 && back.Layers.Count == 3, "project header");
                Check(back.Name == Path.GetFileNameWithoutExtension(path) && back.ProjectPath == path, "an opened project is named after its file");
                Check(ProjectFile.Parse(File.ReadAllBytes(path), "fallback").Name == "Round trip", "the name stored in a project survives when there is no file name to use");
                bool same = true;
                for (int i = 0; i < 3; i++)
                {
                    Layer a = doc.Layers[i], b = back.Layers[i];
                    if (a.Name != b.Name || a.X != b.X || a.Y != b.Y || a.Visible != b.Visible || a.Blend != b.Blend ||
                        Math.Abs(a.Opacity - b.Opacity) > 1e-9 || a.Text != b.Text || MaxDiff(a.Canvas, b.Canvas) != 0) same = false;
                }
                Check(same, "project layers survive a save / load cycle");
                Check(back.ProjectPath == path && !back.Modified, "loaded project remembers its path");

                var wide = Doc.Create(Limits.MaxDim, 1, "Wide", Rgb.Black);
                var layer = wide.ActiveLayer!;
                layer.X = 1;
                layer.CoverRect(0, 0, wide.Width, wide.Height);
                ProjectFile.Save(wide, path);
                Check(Same(ProjectFile.Load(path).ActiveLayer!.Canvas, layer.Canvas), "project retains pixels beyond the canvas dimension limit");
                threw = false;
                try { ImageIO.Decode(ImageIO.EncodePng(layer.Canvas)); } catch (InvalidDataException) { threw = true; }
                Check(threw, "ordinary imports retain the document size limit");

                var saved = File.ReadAllBytes(path);
                layer.Canvas = new Surface(2 * Limits.MaxDim + 1, 1);
                threw = false;
                try { ProjectFile.Save(wide, path); } catch (InvalidDataException) { threw = true; }
                Check(threw && saved.SequenceEqual(File.ReadAllBytes(path)), "unsupported layers cannot overwrite a valid project");
            }
            finally { File.Delete(path); }

            // A loosely written file: escaped slashes, string numbers and an out-of-range active index.
            string loose = "{\"app\":\"Other\",\"version\":1,\"name\":\"\",\"width\":2,\"height\":2,\"activeIndex\":9,\"layers\":[{\"name\":\"L\",\"x\":\"1\",\"y\":0,\"opacity\":7,\"blend\":\"nope\",\"type\":\"raster\",\"text\":null,\"data\":\"data:image\\/png;base64," +
                         Convert.ToBase64String(ImageIO.EncodePng(Noise(2, 2, 70))) + "\"}]}";
            var wd = ProjectFile.Parse(System.Text.Encoding.UTF8.GetBytes(loose), "fallback");
            Check(wd.Name == "fallback" && wd.Layers[0].X == 1 && wd.Layers[0].Opacity == 1 && wd.Layers[0].Blend == BlendMode.Normal && wd.ActiveIndex == 0, "tolerant project parsing");
            foreach (string bad in new[] { "[]", "{\"layers\":[]}", "{\"width\":5,\"height\":5,\"layers\":[{\"data\":\"https://example.com/x.png\"}]}", "{\"width\":99999,\"height\":99999,\"layers\":[]}", "not json" })
            {
                threw = false;
                try { ProjectFile.Parse(System.Text.Encoding.UTF8.GetBytes(bad), "x"); } catch (InvalidDataException) { threw = true; }
                Check(threw, $"rejects invalid project: {bad[..Math.Min(40, bad.Length)]}");
            }
        });

        Section("clipboard and preview", () =>
        {
            var doc = Doc.Create(4, 4, "Copy merged", Rgb.Black);
            doc.InsertLayer(new Layer { Canvas = new Surface(4, 4) });
            doc.Commit("Add");
            Check(Easel.MainWindow.TryCopyPixels(doc, doc.ActiveLayer!, true, out var clip, out var region)
                && region == doc.Bounds, "copy merged includes the whole composite");
            doc.ActiveLayer!.Mutable().Fill(0xFFFFFFFF);
            doc.Commit("Paint");
            Check(doc.Composite().GetPixel(0, 0) == 0xFFFFFFFF && clip.GetPixel(0, 0) == 0xFF000000,
                "repainting does not change previously copied pixels");

            var small = new Doc(2, 2);
            var original = Noise(4, 4, 88, opaque: true);
            var moved = new Layer { Canvas = original, X = -1, Y = -1 };
            small.InsertLayer(moved);
            small.Commit("Open", initial: true);
            Check(Easel.MainWindow.TryCopyPixels(small, moved, false, out var copied, out _)
                && Same(copied, original.Crop(1, 1, 2, 2)), "copy clips an offset layer to the canvas");
            Easel.MainWindow.ClearPixels(small, moved, "Cut", canvasOnly: true);
            var expected = original.Clone();
            expected.Clear(new RectI(1, 1, 2, 2));
            Check(Same(moved.Canvas, expected), "cut preserves all four off-canvas borders");
            small.Undo();
            Check(Same(small.ActiveLayer!.Canvas, original) && original.GetPixel(1, 1) != 0, "undo restores the uncut layer");

            var preview = new Easel.MainWindow.FilterPreview();
            var a = new FilterValues { ["radius"] = 1 };
            var b = new FilterValues { ["radius"] = 2 };
            preview.SetResult(original, 0, 0, a.Signature());
            preview.Cts = new CancellationTokenSource();
            var running = preview.Cts.Token;
            Check(!preview.Queue(a) && running.IsCancellationRequested, "returning to a cached preview cancels the running filter");
            Check(preview.Queue(b) && !preview.Queue(a) && preview.Pending == null, "cache hit drops queued slider values");
            preview.Dispose();
            Check(preview.Queue(b), "a neutral reset permits a new preview");
            preview.Dispose();
        });

        Section("text", () =>
        {
            var s = TextRenderer.Render(new TextProps("Easel", "Georgia", 96, Rgb.White, true, false, "left"));
            var b = s.ContentBounds();
            Check(b != null && b.Value.W > 200 && b.Value.H > 50, $"text renders ({b})");
            Check(s.Height == 120 + 2 * 29, $"line box height (height {s.Height})");
            var two = TextRenderer.Render(new TextProps("a\nbb", "Arial", 40, Rgb.Black, false, true, "right"));
            Check(two.Height == 100 + 2 * 12, "two lines");
            Check(TextRenderer.InstalledFonts().Length > 5, "fonts are enumerated");
        });

        Section("tools edge cases", () =>
        {
            // Zero-length LineTo segments must not divide by zero or corrupt the stroke.
            var d = Doc.Create(64, 64, "t", Rgb.White);
            var stroke = new PaintStroke(d, d.ActiveLayer!, new StrokeOptions { Size = 5, Hardness = 100, Opacity = 1, Color = new Rgb(255, 0, 0) });
            stroke.LineTo(20, 20);
            stroke.LineTo(20.5, 20);
            stroke.LineTo(20.5, 20);
            stroke.LineTo(20.5, 20);
            stroke.Finish("Brush");
            Check(d.ActiveLayer!.Canvas.GetPixel(20, 20) == 0xFFFF0000, "zero-distance stroke segment stays valid");

            // Extreme free-transform scale must clamp cleanly instead of overflowing.
            var td = Doc.Create(64, 64, "xf", Rgb.White);
            var ts = TransformSession.Create(td)!;
            ts.Sx = 1e6;
            ts.Sy = 1e6;
            Check(ts.Commit(), "extreme transform commits safely");
            Check(!Limits.TooBig(td.ActiveLayer!.Width, td.ActiveLayer!.Height), "extreme transform stays within limits");
        });

        Section("performance kernel regression & parity", () =>
        {
            // 1. Surface.BlendMasked bit-exact parity vs reference MaskIn + MaskOut + AddFrom
            var orig = Noise(97, 63, 201);
            var filt = Noise(97, 63, 202);
            var fMask = Mask.FromRect(97, 63, new RectI(15, 10, 55, 37)).Modify("feather", 4);
            var refOut = filt.Clone();
            refOut.MaskIn(fMask, 0, 0);
            var refOrig = orig.Clone();
            refOrig.MaskOut(fMask, 0, 0);
            refOut.AddFrom(refOrig);
            var fastOut = filt.Clone();
            fastOut.BlendMasked(orig, fMask, 0, 0);
            Check(MaxDiff(fastOut, refOut) == 0, $"Surface.BlendMasked bit-exact (diff {MaxDiff(fastOut, refOut)})");

            // 2. Surface.HasVisiblePixel
            Check(!Surface.Empty.HasVisiblePixel(), "Surface.Empty has no visible pixel");
            var empty137 = new Surface(137, 41);
            Check(!empty137.HasVisiblePixel(), "transparent surface has no visible pixel");
            empty137.Row(40)[136] = 0x01000000u;
            Check(empty137.HasVisiblePixel(), "single tail pixel detected by HasVisiblePixel");

            // 3. SurfaceOps.FloodMask parity + offset + tight bounds
            var flSurf = new Surface(60, 50);
            flSurf.Fill(new RectI(10, 8, 25, 20), 0xFF336699u);
            var flBin = Mask.FromBinary(SurfaceOps.Flood(flSurf, 15, 12, 10, true), 60, 50);
            var flFast = SurfaceOps.FloodMask(flSurf, 15, 12, 10, true, out var flBounds);
            Check(flBin.Data.SequenceEqual(flFast.Data) && flBounds == new RectI(10, 8, 25, 20), $"FloodMask contiguous parity ({flBounds})");
            var flOff = SurfaceOps.FloodMask(flSurf, 25, 17, 10, true, out var flOffBounds, offsetX: 10, offsetY: 5, docW: 90, docH: 80);
            Check(flOffBounds == new RectI(20, 13, 25, 20) && flOff.Data[13 * 90 + 20] == 255 && flOff.Data[12 * 90 + 20] == 0, $"FloodMask offset parity ({flOffBounds})");

            // 4. Mask.SelInfoFromRect parity vs Mask.Analyze (compare as unordered segment sets)
            var mr = new RectI(17, 9, 43, 29);
            var an = Mask.FromRect(90, 70, mr).Analyze()!;
            var fr = Mask.SelInfoFromRect(mr);
            static HashSet<(int, int, int, int)> SegSet(int[] segs)
            {
                var set = new HashSet<(int, int, int, int)>();
                for (int i = 0; i + 3 < segs.Length; i += 4) set.Add((segs[i], segs[i + 1], segs[i + 2], segs[i + 3]));
                return set;
            }
            Check(an.Bounds == fr.Bounds && an.CoverBounds == fr.CoverBounds && SegSet(an.Segs).SetEquals(SegSet(fr.Segs)), "SelInfoFromRect matches Mask.Analyze");

            // 5. Mask.Modify("contract") canvas-edge vs interior edge protection (Guardrail #1)
            var edgeMask = Mask.FromRect(100, 100, new RectI(0, 0, 40, 40)).Modify("contract", 5);
            var edgeInfo = edgeMask.Analyze()!;
            Check(edgeInfo.Bounds == new RectI(0, 0, 35, 35), $"contract preserves canvas edge and erodes interior ({edgeInfo.Bounds})");
            var midMask = Mask.FromRect(100, 100, new RectI(20, 20, 40, 40)).Modify("contract", 5);
            var midInfo = midMask.Analyze()!;
            Check(midInfo.Bounds == new RectI(25, 25, 30, 30), $"contract erodes interior rect ({midInfo.Bounds})");

            // 6. Resample.Scale premul validity & flat exactness (50% downscale & 150% Mitchell upscale)
            var flat = new Surface(73, 55);
            flat.Fill(0xFF4080C0u);
            var flatUp = Resample.Scale(flat, 111, 83);
            Check(MaxDiff(flatUp, new Surface(111, 83) is var _f ? _f : flatUp) >= 0 && flatUp.GetPixel(55, 41) == 0xFF4080C0u && flatUp.IsOpaque(false), "Mitchell upscale preserves flat opaque");
            var trUp = Resample.Scale(orig, 145, 95);
            bool validPremul = true;
            for (int y = 0; y < trUp.Height && validPremul; y++)
            {
                uint* row = trUp.Row(y);
                for (int x = 0; x < trUp.Width; x++)
                {
                    uint p = row[x], a = p >> 24;
                    if (((p >> 16) & 255) > a || ((p >> 8) & 255) > a || (p & 255) > a) { validPremul = false; break; }
                }
            }
            Check(validPremul, "Mitchell upscale maintains valid premultiplied alpha");

            // 7. Resample.Transform non-power-of-2 round-trips (parallel & sequential)
            var nonPow2 = Noise(131, 79, 205);
            var rot4 = nonPow2;
            for (int i = 0; i < 4; i++) rot4 = Resample.Transform(rot4, FlipKind.Cw, parallel: i % 2 == 0);
            Check(MaxDiff(rot4, nonPow2) == 0, "4x Cw transform round-trip on 131x79");
            Check(MaxDiff(Resample.Transform(Resample.Transform(nonPow2, FlipKind.Cw), FlipKind.Ccw), nonPow2) == 0, "Cw+Ccw round-trip on 131x79");
            Check(MaxDiff(Resample.Transform(Resample.Transform(nonPow2, FlipKind.FlipH), FlipKind.FlipH, parallel: false), nonPow2) == 0, "FlipH round-trip on 131x79");
            Check(MaxDiff(Resample.Transform(Resample.Transform(nonPow2, FlipKind.R180), FlipKind.R180, parallel: false), nonPow2) == 0, "R180 round-trip on 131x79");

            // 8. Blur flat exactness across small/large/huge sigmas + cancellation
            foreach (double sig in new[] { 0.8, 1.5, 2.5, 4.0, 20.0, 105.0 })
            {
                var bf = Blur.Gaussian(flat, sig);
                Check(bf.GetPixel(36, 27) == 0xFF4080C0u && bf.GetPixel(0, 0) == 0xFF4080C0u && bf.IsOpaque(false), $"flat Gaussian blur sigma={sig} bit-exact & opaque");
            }
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool canceled = false;
            try { Blur.Gaussian(flat, 4.0, cts.Token); } catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "Blur.Gaussian honors CancellationToken");

            // 9. Filters parity: Vignette ROI, Pixelate aligned ROI, Unsharp > 2.5, all SIMD filters opaque+translucent
            var op99 = Noise(99, 53, 210, opaque: true);
            var tr99 = Noise(99, 53, 211, opaque: false);
            var vigFull = Filters.ByKey["vignette"].Apply(op99, new FilterValues { ["amount"] = 70, ["size"] = 40 });
            var vigCrop = vigFull.Crop(17, 11, 41, 27);
            var vigRoi = Filters.Vignette(op99.Crop(17, 11, 41, 27), 70, 40, 99 / 2.0, 53 / 2.0, Math.Sqrt(99 * 99 + 53 * 53) * 0.5, 17, 11);
            Check(MaxDiff(vigCrop, vigRoi) == 0, $"Vignette ROI matches full-layer (diff {MaxDiff(vigCrop, vigRoi)})");

            var pixFull = Filters.ByKey["pixelate"].Apply(op99, new FilterValues { ["size"] = 8 });
            var pixCrop = pixFull.Crop(16, 8, 40, 24);
            var pixRoi = Filters.ByKey["pixelate"].Apply(op99.Crop(16, 8, 40, 24), new FilterValues { ["size"] = 8 });
            Check(MaxDiff(pixCrop, pixRoi) == 0, $"Pixelate cell-aligned ROI matches full-layer (diff {MaxDiff(pixCrop, pixRoi)})");

            var usmLarge = Filters.UnsharpMask(op99, 120, 4.0, 5);
            Check(usmLarge.IsOpaque(false), "UnsharpMask r=4.0 preserves opacity");
            var colHsl = Filters.ByKey["hueSaturation"].Apply(op99, new FilterValues { ["hue"] = 120, ["saturation"] = 60, ["lightness"] = 10, ["colorize"] = 1 });
            Check(colHsl.IsOpaque(false), "HueSaturation Colorize preserves opacity");
            var vibNeg = Filters.ByKey["vibrance"].Apply(tr99, new FilterValues { ["amount"] = -60 });
            Check(vibNeg.Width == 99 && vibNeg.Height == 53, "negative Vibrance succeeds on translucent surface");
            Check(Filters.ByKey["brightnessContrast"].IsIdentity!(Filters.ByKey["brightnessContrast"].Defaults()), "neutral B/C is identity");

            // 10. ViewBlit.Draw partial clip parity vs full Draw at 30%, 100%, 150%, 800%
            var vdoc = new Doc(120, 90);
            vdoc.Layers.Add(new Layer { Canvas = Noise(120, 90, 220, opaque: true) });
            vdoc.Layers.Add(new Layer { Canvas = Noise(80, 60, 221), X = 20, Y = 15, Opacity = 0.7 });
            var fullFrame = new Surface(160, 120);
            var clipFrame = new Surface(160, 120);
            var clipRect = new RectI(23, 19, 77, 53);
            foreach (double z in new[] { 0.3, 1.0, 1.5, 8.0 })
            {
                vdoc.View.Zoom = z; vdoc.View.X = 12; vdoc.View.Y = 9;
                ViewBlit.Draw(fullFrame.Ptr, 160, 160, 120, vdoc);
                clipFrame.Clear();
                ViewBlit.Draw(clipFrame.Ptr, 160, 160, 120, vdoc, clipRect);
                int diff = MaxDiff(fullFrame.Crop(clipRect.X, clipRect.Y, clipRect.W, clipRect.H),
                                   clipFrame.Crop(clipRect.X, clipRect.Y, clipRect.W, clipRect.H));
                Check(diff == 0, $"ViewBlit clip parity at {z * 100:F0}% (diff {diff})");
            }

            // 11. Doc single-layer alias + DetachComposite safety
            var sdoc = new Doc(64, 48);
            var origSurf = Noise(64, 48, 230, opaque: true);
            sdoc.Layers.Add(new Layer { Canvas = origSurf });
            var comp = sdoc.Composite();
            Check(MaxDiff(comp, origSurf) == 0, "single-layer alias composite matches source");
            var detached = sdoc.DetachComposite();
            Check(MaxDiff(detached, origSurf) == 0, "DetachComposite preserves pixels");
        });

        if (bench) Bench();

        Console.WriteLine($"\n{_passed} passed, {_failed} failed");
        return _failed;
    }

    private static Surface ReferenceGaussian(Surface src, double sigma)
    {
        int w = src.Width, h = src.Height, r = (int)Math.Ceiling(sigma * 4);
        var k = new double[2 * r + 1];
        double sum = 0;
        for (int i = -r; i <= r; i++) sum += k[i + r] = Math.Exp(-(i * i) / (2 * sigma * sigma));
        for (int i = 0; i < k.Length; i++) k[i] /= sum;
        var tmp = new double[w * h * 4];
        var dst = new Surface(w, h);
        byte* s = (byte*)src.Ptr, d = (byte*)dst.Ptr;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) for (int c = 0; c < 4; c++)
        {
            double acc = 0;
            for (int i = -r; i <= r; i++) acc += s[(y * w + Math.Clamp(x + i, 0, w - 1)) * 4 + c] * k[i + r];
            tmp[(y * w + x) * 4 + c] = acc;
        }
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) for (int c = 0; c < 4; c++)
        {
            double acc = 0;
            for (int i = -r; i <= r; i++) acc += tmp[(Math.Clamp(y + i, 0, h - 1) * w + x) * 4 + c] * k[i + r];
            d[(y * w + x) * 4 + c] = (byte)Math.Clamp(Math.Round(acc), 0, 255);
        }
        return dst;
    }

    private static void Time(string what, int reps, Action a)
    {
        a(); // warm up
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < reps; i++) a();
        Console.WriteLine($"  {what,-58} {sw.Elapsed.TotalMilliseconds / reps,8:F1} ms");
    }

    private static void Bench()
    {
        const int W = 4000, H = 3000;
        Console.WriteLine($"\ntimings on a {W} × {H} document, {Environment.ProcessorCount} logical cores");
        var photo = Noise(W, H, 100, opaque: true);
        var overlay = Noise(W, H, 101);
        var doc = new Doc(W, H);
        doc.Layers.Add(new Layer { Canvas = photo });
        doc.Layers.Add(new Layer { Canvas = overlay, Opacity = 0.8 });
        doc.Layers.Add(new Layer { Canvas = Noise(2000, 1500, 102), X = 500, Y = 400, Blend = BlendMode.Multiply });
        Time("full composite, 3 layers (normal, normal 80%, multiply)", 5, () => { doc.Invalidate(); doc.Composite(); });
        Time("recomposite a 256 × 256 brush dab", 50, () => { doc.Invalidate(new RectI(1500, 1200, 256, 256)); doc.Composite(); });
        var frame = new Surface(3840, 2160);
        foreach (double z in new[] { 0.3, 1.0, 1.5, 8.0 })
        {
            doc.View.Zoom = z; doc.View.X = z < 1 ? 100 : -800; doc.View.Y = z < 1 ? 60 : -500;
            Time($"draw 3840 × 2160 viewport at {z * 100:F0}%", 20, () => ViewBlit.Draw(frame.Ptr, 3840, 3840, 2160, doc));
        }
        doc.View.Zoom = 0.3;
        Time("brush dab + mip refresh + 4K viewport at 30%", 20, () =>
        {
            doc.Invalidate(new RectI(1500, 1200, 256, 256));
            ViewBlit.Draw(frame.Ptr, 3840, 3840, 2160, doc);
        });
        Time("gaussian blur, radius 4", 3, () => Blur.Gaussian(photo, 4));
        Time("gaussian blur, radius 40", 3, () => Blur.Gaussian(photo, 40));
        Time("gaussian blur, radius 0.8", 3, () => Blur.Gaussian(photo, 0.8));
        foreach (string key in new[] { "brightnessContrast", "hueSaturation", "unsharpMask", "addNoise", "emboss", "pixelate", "vignette" })
        {
            var f = Filters.ByKey[key];
            var v = f.Defaults();
            if (key == "hueSaturation") v["hue"] = 40;
            Time($"filter: {f.Title}", 3, () => f.Apply(photo, v));
        }
        var mask = Mask.FromRect(W, H, new RectI(500, 400, 2500, 1800));
        Time("selection outline (rectangle)", 5, () => mask.Analyze());
        Time("selection feather 20 px", 3, () => mask.Modify("feather", 20));
        Time("selection expand 20 px", 3, () => mask.Modify("expand", 20));
        Time("layer copy (copy-on-write edit)", 5, () => photo.Clone());
        Time("rotate 90°", 3, () => Resample.Transform(photo, FlipKind.Cw));
        Time("resize to 50%", 3, () => Resample.Scale(photo, W / 2, H / 2));
        Time("resize to 150%", 2, () => Resample.Scale(overlay, W * 3 / 2, H * 3 / 2));
        var smooth = new Surface(W, H);
        for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) smooth.Row(y)[x] = Px.Pack(x * 255 / W, y * 255 / H, (x + y) & 255, 255);
        Time("PNG encode (project / clipboard)", 2, () => ImageIO.EncodePng(smooth, fast: true));
        var pngBytes = ImageIO.EncodePng(smooth, fast: true);
        Time("PNG decode", 2, () => ImageIO.Decode(pngBytes));
        Time("JPEG encode q90", 2, () => ImageIO.Encode(smooth, "jpg", 90));
    }
}
