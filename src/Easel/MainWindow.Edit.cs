using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Easel.Core;
using Easel.IO;
using Easel.Tools;
using Easel.UI;
using SkiaSharp;

namespace Easel;

/// <summary>Pixel edits on the active layer: clipboard, clear / fill, colour sampling and filters.</summary>
public partial class MainWindow
{
    private const string PngFormat = "PNG";

    // Where the last thing we copied came from, plus its immutable Surface for instant in-app Paste.
    private uint _clipSeq;
    private int _clipX, _clipY;
    private Surface? _clipSurface;

    /* ---------- sampling ---------- */

    /// <summary>A document-sized surface to read colours from. Never write to it.</summary>
    public Surface SampleSurface(bool sampleAll)
    {
        var d = Doc!;
        if (sampleAll || d.ActiveLayer is not { } l) return d.Composite();
        return l.DocCanvasReadOnly(d.Width, d.Height);
    }

    public Rgb? PickColor(Pt p, bool sampleAll)
    {
        var d = Doc;
        if (d == null) return null;
        int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
        if (x < 0 || y < 0 || x >= d.Width || y >= d.Height) return null;
        uint px;
        if (sampleAll || d.ActiveLayer is not { } l) px = d.Composite().GetPixel(x, y);
        else px = l.Canvas.GetPixel(x - l.X, y - l.Y);
        if (px >> 24 == 0) return null;
        px = Px.ToStraight(px);
        return new Rgb((byte)(px >> 16), (byte)(px >> 8), (byte)px);
    }

    private static bool MaskAll255(Mask mask, RectI r)
    {
        r = r.Intersect(new RectI(0, 0, mask.Width, mask.Height));
        var data = mask.Data;
        int w = mask.Width;
        for (int y = r.Y; y < r.Bottom; y++)
        {
            var span = data.AsSpan(y * w + r.X, r.W);
            if (span.IndexOfAnyExcept((byte)255) >= 0) return false;
        }
        return true;
    }

    /* ---------- clipboard ---------- */

    private static unsafe BitmapSource ToBitmapSource(Surface s)
    {
        var bmp = BitmapSource.Create(s.Width, s.Height, 96, 96, PixelFormats.Pbgra32, null, (IntPtr)s.Ptr, checked(s.Stride * s.Height), s.Stride);
        GC.KeepAlive(s);
        bmp.Freeze();
        return bmp;
    }

    internal static bool TryCopyPixels(Core.Doc d, Layer l, bool merged, out Surface cut, out RectI region)
    {
        cut = null!;
        region = RectI.Empty;
        if (d.Selection == null)
        {
            // Check ContentBounds BEFORE cropping so we never allocate & crop twice!
            // Paste may retain this surface in another document's history indefinitely.
            Surface src = merged ? d.DetachComposite() : l.Canvas;
            int ox = merged ? 0 : l.X, oy = merged ? 0 : l.Y;
            var clipped = new RectI(ox, oy, src.Width, src.Height).Intersect(d.Bounds);
            if (clipped.IsEmpty) return false;
            Surface bounded = clipped == new RectI(ox, oy, src.Width, src.Height)
                ? src
                : src.Crop(clipped.X - ox, clipped.Y - oy, clipped.W, clipped.H);
            if (bounded.ContentBounds() is not { } cb) return false;
            cut = cb == bounded.Bounds ? bounded : bounded.Crop(cb.X, cb.Y, cb.W, cb.H);
            region = new RectI(clipped.X + cb.X, clipped.Y + cb.Y, cb.W, cb.H);
        }
        else
        {
            region = d.SelInfo!.CoverBounds.Intersect(d.Bounds);
            if (!merged) region = region.Intersect(l.Rect);
            if (region.IsEmpty) return false;
            cut = merged
                ? d.Composite().Crop(region.X, region.Y, region.W, region.H)
                : l.Canvas.Crop(region.X - l.X, region.Y - l.Y, region.W, region.H);
            cut.MaskIn(d.Selection, -region.X, -region.Y);
            if (!cut.HasVisiblePixel()) return false;
        }
        return true;
    }

    private bool Copy(bool merged)
    {
        var d = Doc;
        var l = d?.ActiveLayer;
        if (d == null || l == null) return false;

        if (!TryCopyPixels(d, l, merged, out var cut, out var region))
        {
            Toast(d.Selection == null ? "Nothing to copy. The layer is empty." : "Nothing to copy. The selected area is empty.");
            return false;
        }

        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var data = new DataObject();
            data.SetData(PngFormat, new MemoryStream(ImageIO.EncodePng(cut, fast: true)));
            data.SetImage(ToBitmapSource(cut));
            Clipboard.SetDataObject(data, true);
            _clipSeq = Native.GetClipboardSequenceNumber();
            _clipX = region.X;
            _clipY = region.Y;
            _clipSurface = cut;
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Toast("The clipboard is busy. Try again.");
            return false;
        }
        finally { Mouse.OverrideCursor = old; }
    }

    private Surface? ReadClipboardImage(out string[]? files)
    {
        files = null;
        // Instant zero-copy in-app paste when we still own the clipboard!
        if (_clipSurface != null && _clipSeq != 0 && _clipSeq == Native.GetClipboardSequenceNumber())
            return _clipSurface;

        IDataObject? data;
        try { data = Clipboard.GetDataObject(); }
        catch (System.Runtime.InteropServices.ExternalException) { return null; }
        if (data == null) return null;
        // PNG keeps transparency; the plain bitmap formats do not.
        if (data.GetDataPresent(PngFormat) && data.GetData(PngFormat) is Stream png)
        {
            try
            {
                if (png is MemoryStream existingMs && existingMs.TryGetBuffer(out var seg0))
                    return ImageIO.DecodeSpan(seg0.AsSpan(), allowSvg: false);
                using var ms = new MemoryStream();
                if (png.CanSeek) png.Position = 0;
                png.CopyTo(ms);
                if (ms.TryGetBuffer(out var seg))
                    return ImageIO.DecodeSpan(seg.AsSpan(), allowSvg: false);
                return ImageIO.Decode(ms.ToArray(), ".png", allowSvg: false);
            }
            catch (InvalidDataException) { /* fall back to standard clipboard image formats */ }
        }
        if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0)
        {
            files = f;
            return null;
        }
        if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img) return ImageIO.FromBitmapSource(img);
        return null;
    }

    private void Paste()
    {
        var surface = ReadClipboardImage(out var files);
        if (files != null) { OpenPaths(files, asLayers: Doc != null); return; }
        if (surface == null) { Toast("There is no image on the clipboard."); return; }
        var d = Doc;
        if (d == null) { AddDoc(Core.Doc.FromSurface(surface, "Pasted image")); return; }
        int x = (int)Math.Round((d.Width - surface.Width) / 2.0), y = (int)Math.Round((d.Height - surface.Height) / 2.0);
        // Our own copy goes back where it came from, as long as that is still inside this document.
        if (_clipSeq != 0 && _clipSeq == Native.GetClipboardSequenceNumber() &&
            !new RectI(_clipX, _clipY, surface.Width, surface.Height).Intersect(d.Bounds).IsEmpty)
        {
            x = _clipX;
            y = _clipY;
        }
        var layer = new Layer { Name = d.NextLayerName(), Canvas = surface, X = x, Y = y };
        d.InsertLayer(layer);
        d.Commit("Paste", dirty: layer.Rect);
    }

    /* ---------- clear and fill ---------- */

    private bool EditableLayer(out Core.Doc d, out Layer l)
    {
        d = Doc!;
        l = d?.ActiveLayer!;
        if (d == null || l == null) return false;
        if (!l.Visible) { Toast("The active layer is hidden."); return false; }
        return true;
    }

    private void ClearPixels(string label, bool canvasOnly = false)
    {
        if (!EditableLayer(out var d, out var l)) return;
        ClearPixels(d, l, label, canvasOnly);
    }

    internal static void ClearPixels(Core.Doc d, Layer l, string label, bool canvasOnly)
    {
        RectI dirty;
        if (d.Selection != null)
        {
            var hit = d.SelInfo!.CoverBounds.Intersect(l.Rect);
            if (hit.IsEmpty) return; // nothing of this layer is selected
            if (d.SelInfo.Bounds.Contains(l.Rect) && MaskAll255(d.Selection, l.Rect))
            {
                if (!l.Canvas.HasVisiblePixel()) return;
                dirty = l.Rect;
                l.Rasterize();
                l.Canvas = Layer.EmptySurface;
                l.X = l.Y = 0;
            }
            else
            {
                dirty = hit;
                if (l.IsText) l.Rasterize();
                l.Mutable().MaskOut(d.Selection, -l.X, -l.Y);
            }
        }
        else if (canvasOnly && !d.Bounds.Contains(l.Rect))
        {
            // Copy clips to the canvas. Keep any pixels it could not put on the clipboard.
            dirty = d.Bounds.Intersect(l.Rect);
            if (dirty.IsEmpty) return;
            l.Rasterize();
            l.Mutable().Clear(dirty.Offset(-l.X, -l.Y));
        }
        else
        {
            if (!l.Canvas.HasVisiblePixel()) return; // already empty
            dirty = l.Rect;
            l.Rasterize();
            l.Canvas = Layer.EmptySurface;
            l.X = l.Y = 0;
        }
        d.Commit(label, dirty: dirty);
    }

    private void FillPixels(Rgb color, string label)
    {
        if (!EditableLayer(out var d, out var l)) return;
        if (l.IsText) l.Rasterize();
        var area = d.SelInfo?.CoverBounds ?? d.Bounds;
        if (d.Selection == null && area.Contains(l.Rect))
        {
            // Full opaque fill: allocate uninitialized and fill directly (skips 48 MB dead copy and sets _opaque = 1!).
            var s = new Surface(area.W, area.H, clear: false);
            s.Fill(color.Premul());
            l.Canvas = s;
            l.X = area.X;
            l.Y = area.Y;
        }
        else
        {
            var s = l.CoverRect(area.X, area.Y, area.Right, area.Bottom);
            s.FillMasked(d.Selection, -l.X, -l.Y, color, 1, area.Offset(-l.X, -l.Y));
        }
        d.Commit(label, dirty: area);
    }

    /* ---------- filters ---------- */

    internal sealed class FilterPreview
    {
        public Surface? Result;
        public SKImage? ResultImage;
        public int ResX, ResY;
        public string Signature = "";
        public FilterValues? Pending;
        public CancellationTokenSource? Cts;
        public bool Running, Closed;
        public readonly object Gate = new();

        public void CancelPending()
        {
            Cts?.Cancel();
            Pending = null;
        }

        public bool Queue(FilterValues values)
        {
            // Even a cache hit supersedes any running or queued slider value.
            CancelPending();
            if (Result != null && Signature == values.Signature()) return false;
            Pending = values.Copy();
            return true;
        }

        public void SetResult(Surface surf, int rx, int ry, string sig)
        {
            var img = surf.ToImage(opaqueHint: true);
            SKImage? oldImg;
            Surface? oldSurf;
            lock (Gate)
            {
                oldImg = ResultImage;
                oldSurf = Result;
                Result = surf;
                ResultImage = img;
                ResX = rx;
                ResY = ry;
                Signature = sig;
            }
            oldImg?.Dispose();
            if (oldSurf != null) GC.KeepAlive(oldSurf);
        }

        public void Dispose()
        {
            CancelPending();
            Cts?.Dispose();
            Cts = null;
            SKImage? oldImg;
            Surface? oldSurf;
            lock (Gate)
            {
                oldImg = ResultImage;
                oldSurf = Result;
                ResultImage = null;
                Result = null;
            }
            oldImg?.Dispose();
            if (oldSurf != null) GC.KeepAlive(oldSurf);
        }
    }

    private static bool IsNeutralFilter(FilterDef def, FilterValues v) => def.IsIdentity != null && def.IsIdentity(v);

    private static int FilterPad(string key, FilterValues v) => key switch
    {
        "gaussianBlur" => (int)Math.Ceiling(v["radius"] * 3) + 2,
        "unsharpMask" => (int)Math.Ceiling(v["radius"] * 3) + 2,
        "sharpen" => 4,
        "emboss" or "findEdges" => 2,
        _ => 0,
    };

    /// <summary>Single-pass AVX2 masked blend: writes filtered*mask + orig*(255-mask) directly into dst.</summary>
    private static unsafe void BlendMaskedInto(Surface dst, int dx, int dy, Surface filtered, int fx, int fy, Mask sel, RectI writeDocRect, int maxThreads)
    {
        var r = writeDocRect.Intersect(new RectI(dx, dy, dst.Width, dst.Height))
            .Intersect(new RectI(fx, fy, filtered.Width, filtered.Height))
            .Intersect(new RectI(0, 0, sel.Width, sel.Height));
        if (r.IsEmpty) return;
        bool keepOpaque = dst.IsOpaque(false) && filtered.IsOpaque(false);
        if (!keepOpaque) dst.InvalidateOpacity();
        int mw = sel.Width;
        var mData = sel.Data;
        var opts = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
        Parallel.For(r.Y, r.Bottom, opts, y =>
        {
            fixed (byte* mp = mData)
            {
                uint* d = dst.Row(y - dy) + (r.X - dx);
                uint* f = filtered.Row(y - fy) + (r.X - fx);
                byte* m = mp + (long)y * mw + r.X;
                int x = 0, w = r.W;
                if (Avx2.IsSupported)
                {
                    var all255 = Vector256.Create((byte)255);
                    for (; x <= w - 32; x += 32)
                    {
                        var mv = Vector256.Load(m + x);
                        if (Avx2.TestZ(mv, mv)) continue;
                        byte* dp = (byte*)(d + x);
                        byte* fp = (byte*)(f + x);
                        if (Avx2.TestC(mv, all255))
                        {
                            Vector256.Store(Vector256.Load(fp), dp);
                            Vector256.Store(Vector256.Load(fp + 32), dp + 32);
                            Vector256.Store(Vector256.Load(fp + 64), dp + 64);
                            Vector256.Store(Vector256.Load(fp + 96), dp + 96);
                            continue;
                        }
                        var inv = Avx2.Subtract(all255, mv);
                        var mLo = mv.GetLower();
                        var mHi = mv.GetUpper();
                        var iLo = inv.GetLower();
                        var iHi = inv.GetUpper();

                        Vector256.Store(Avx2.AddSaturate(Px.Scale8(Vector256.Load(fp), mLo), Px.Scale8(Vector256.Load(dp), iLo)), dp);
                        Vector256.Store(Avx2.AddSaturate(Px.Scale8(Vector256.Load(fp + 32), Sse2.ShiftRightLogical128BitLane(mLo, 8)), Px.Scale8(Vector256.Load(dp + 32), Sse2.ShiftRightLogical128BitLane(iLo, 8))), dp + 32);
                        Vector256.Store(Avx2.AddSaturate(Px.Scale8(Vector256.Load(fp + 64), mHi), Px.Scale8(Vector256.Load(dp + 64), iHi)), dp + 64);
                        Vector256.Store(Avx2.AddSaturate(Px.Scale8(Vector256.Load(fp + 96), Sse2.ShiftRightLogical128BitLane(mHi, 8)), Px.Scale8(Vector256.Load(dp + 96), Sse2.ShiftRightLogical128BitLane(iHi, 8))), dp + 96);
                    }
                }
                for (; x < w; x++)
                {
                    uint a = m[x];
                    if (a == 0) continue;
                    if (a == 255) { d[x] = f[x]; continue; }
                    uint fs = Px.Scale(f[x], a), os = Px.Scale(d[x], 255 - a);
                    uint b0 = Math.Min(255u, (fs & 255u) + (os & 255u));
                    uint b1 = Math.Min(255u, ((fs >> 8) & 255u) + ((os >> 8) & 255u));
                    uint b2 = Math.Min(255u, ((fs >> 16) & 255u) + ((os >> 16) & 255u));
                    uint b3 = Math.Min(255u, (fs >> 24) + (os >> 24));
                    d[x] = b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
                }
            }
        });
    }

    private void RunFilter(string key)
    {
        var def = Filters.ByKey[key];
        if (!EditableLayer(out var d, out var l)) return;
        if (!l.Canvas.HasVisiblePixel()) { Toast("The layer is empty."); return; }

        var sel = d.Selection;
        var selInfo = d.SelInfo;
        var baseRect = l.Rect;
        var docBounds = d.Bounds;
        int previewThreads = Math.Max(1, Environment.ProcessorCount - 2);

        (Surface Result, int X, int Y) Compute(FilterValues v, bool isPreview, CancellationToken token)
        {
            if (IsNeutralFilter(def, v))
                return (l.Canvas.Clone(), l.X, l.Y);

            int pad = FilterPad(key, v);
            RectI targetRect;
            if (def.Expand)
            {
                // Tight expansion padded by blur radius instead of unconditionally inflating a tiny layer to 12 MP!
                targetRect = baseRect.Inflate(pad).Intersect(baseRect.Union(docBounds));
            }
            else
            {
                targetRect = baseRect;
            }

            Surface ApplyDef(Surface src, RectI srcRect) => key switch
            {
                "gaussianBlur" => Blur.Gaussian(src, v["radius"], token),
                "unsharpMask" => Filters.UnsharpMask(src, v["amount"], v["radius"], v["threshold"], token),
                "vignette" when srcRect != targetRect => Filters.Vignette(
                    src, v["amount"], v["size"],
                    targetRect.W / 2.0, targetRect.H / 2.0,
                    Math.Sqrt(targetRect.W * targetRect.W + targetRect.H * targetRect.H) * 0.5,
                    srcRect.X - targetRect.X, srcRect.Y - targetRect.Y),
                _ => def.Apply(src, v),
            };

            // ROI scoping when a selection is active (now including Vignette via full-layer center coords!).
            if (sel != null && selInfo != null)
            {
                var selRoi = selInfo.CoverBounds.Intersect(targetRect);
                if (selRoi.IsEmpty)
                    return (l.Canvas.Clone(), l.X, l.Y);

                RectI paddedRoi;
                if (key == "pixelate")
                {
                    int cell = Math.Max(2, (int)Math.Round(v["size"]));
                    // Align ROI origin to cell grid in targetRect coordinates so Pixelate cells match identically.
                    int rx0 = ((selRoi.X - targetRect.X) / cell) * cell + targetRect.X;
                    int ry0 = ((selRoi.Y - targetRect.Y) / cell) * cell + targetRect.Y;
                    int rx1 = Math.Min(targetRect.Right, ((selRoi.Right - targetRect.X + cell - 1) / cell) * cell + targetRect.X);
                    int ry1 = Math.Min(targetRect.Bottom, ((selRoi.Bottom - targetRect.Y + cell - 1) / cell) * cell + targetRect.Y);
                    paddedRoi = RectI.FromLTRB(rx0, ry0, rx1, ry1);
                }
                else
                {
                    paddedRoi = selRoi.Inflate(pad).Intersect(targetRect);
                }

                // Filter only the small padded ROI, then single-pass AVX2 blend into output!
                Surface roiSrc = (paddedRoi == baseRect)
                    ? l.Canvas
                    : l.Canvas.Crop(paddedRoi.X - l.X, paddedRoi.Y - l.Y, paddedRoi.W, paddedRoi.H);
                Surface filtered = ApplyDef(roiSrc, paddedRoi);
                token.ThrowIfCancellationRequested();

                // When filtering full-layer with a selection, blend directly into filtered (avoids extra 48 MB Clone!).
                if (paddedRoi == targetRect && targetRect == baseRect && !ReferenceEquals(filtered, l.Canvas))
                {
                    filtered.BlendMasked(l.Canvas, sel, -targetRect.X, -targetRect.Y);
                    return (filtered, targetRect.X, targetRect.Y);
                }

                Surface output = targetRect == baseRect
                    ? l.Canvas.Clone()
                    : l.Canvas.Crop(targetRect.X - l.X, targetRect.Y - l.Y, targetRect.W, targetRect.H);
                BlendMaskedInto(output, targetRect.X, targetRect.Y, filtered, paddedRoi.X, paddedRoi.Y, sel, selRoi, isPreview ? previewThreads : Environment.ProcessorCount);
                return (output, targetRect.X, targetRect.Y);
            }

            // Full-layer filter (no selection).
            Surface src = targetRect == baseRect
                ? l.Canvas
                : l.Canvas.Crop(targetRect.X - l.X, targetRect.Y - l.Y, targetRect.W, targetRect.H);
            Surface f = ApplyDef(src, targetRect);
            if (ReferenceEquals(f, src)) f = src.Clone();
            return (f, targetRect.X, targetRect.Y);
        }

        void Apply(Surface result, int rx, int ry)
        {
            var oldRect = l.Rect;
            if (l.IsText) l.Rasterize();
            l.Canvas = result;
            l.X = rx;
            l.Y = ry;
            var dirty = selInfo != null ? selInfo.CoverBounds.Intersect(oldRect.Union(l.Rect)) : oldRect.Union(l.Rect);
            d.Commit(def.Title, dirty: dirty);
        }

        if (def.Params.Length == 0)
        {
            var old = Mouse.OverrideCursor;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                var (res, rx, ry) = Compute(def.Defaults(), isPreview: false, CancellationToken.None);
                Apply(res, rx, ry);
            }
            finally { Mouse.OverrideCursor = old; }
            return;
        }

        var values = def.Defaults();
        var st = new FilterPreview();
        bool previewOn = true;
        var dlg = new Dlg(this, def.Title, 400);
        RectI lastPreviewDirty = baseRect;
        var origImage = l.Canvas.ToImage(opaqueHint: true);

        void Show()
        {
            RectI cur = st.Result != null ? new RectI(st.ResX, st.ResY, st.Result.Width, st.Result.Height) : baseRect;
            var dirty = selInfo != null ? selInfo.CoverBounds.Intersect(cur.Union(lastPreviewDirty)) : cur.Union(lastPreviewDirty);
            lastPreviewDirty = cur;
            if (!dirty.IsEmpty) d.Invalidate(dirty);
            RequestRender();
        }

        async void Pump()
        {
            st.Running = true;
            try
            {
                while (st.Pending is { } v && !st.Closed)
                {
                    st.Pending = null;
                    st.Cts?.Dispose();
                    st.Cts = new CancellationTokenSource();
                    var token = st.Cts.Token;
                    try
                    {
                        var (res, rx, ry) = await Task.Run(() => Compute(v, isPreview: true, token), token);
                        if (st.Closed || token.IsCancellationRequested) continue;
                        st.SetResult(res, rx, ry, v.Signature());
                        if (previewOn) Show();
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        if (!st.Closed) dlg.Error(ex is OutOfMemoryException ? "Not enough memory to preview this." : ex.Message);
                    }
                }
            }
            finally { st.Running = false; }
        }

        void Schedule()
        {
            if (!previewOn) return;
            if (IsNeutralFilter(def, values))
            {
                bool hadResult = st.Result != null;
                st.Dispose();
                if (hadResult) Show();
                return;
            }
            if (!st.Queue(values)) { Show(); return; }
            if (!st.Running) Pump();
        }

        foreach (var p in def.Params)
        {
            if (p.IsCheck)
            {
                var c = UiKit.Check(p.Label, p.Value != 0, on => { values[p.Id] = on ? 1 : 0; Schedule(); });
                c.Margin = new Thickness(96, 6, 0, 6);
                dlg.Add(c);
            }
            else
            {
                var row = new RangeRow(p.Label, p.Min, p.Max, p.Step, p.Value, p.Unit);
                row.Input += v => { values[p.Id] = v; Schedule(); };
                if (def.Params.All(x => x.Unit.Length == 0)) row.HideUnit();
                dlg.Add(row);
            }
        }
        var previewBox = UiKit.Check("Preview", true, on =>
        {
            previewOn = on;
            if (on) Schedule();
            else { st.CancelPending(); Show(); }
        });
        previewBox.Margin = new Thickness(96, 6, 0, 6);
        dlg.Add(previewBox);
        dlg.AddButton("Cancel", cancel: true);
        dlg.AddButton("Apply", primary: true);

        // Hoisted SKImage in live preview (zero per-band SKImage alloc/dispose churn).
        l.Render = canvas =>
        {
            SKImage? img = null;
            int rx = l.X, ry = l.Y;
            if (previewOn)
            {
                lock (st.Gate)
                {
                    img = st.ResultImage;
                    rx = st.ResX;
                    ry = st.ResY;
                }
            }
            if (img != null) canvas.DrawImage(img, rx, ry, SKSamplingOptions.Default);
            else canvas.DrawImage(origImage, l.X, l.Y, SKSamplingOptions.Default);
        };

        // Skip neutral defaults on open (instant 0 ms dialog open for neutral filters!).
        if (!IsNeutralFilter(def, values)) Schedule();
        bool ok;
        try { ok = dlg.Run(); }
        finally
        {
            st.Closed = true;
            st.Cts?.Cancel();
            l.Render = null;
            origImage.Dispose();
            GC.KeepAlive(l.Canvas);
            if (st.Result != null) Show();
        }
        if (!ok) { st.Dispose(); return; }

        var cur = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            Surface result;
            int rx, ry;
            if (st.Result != null && st.Signature == values.Signature())
            {
                result = st.Result;
                rx = st.ResX;
                ry = st.ResY;
                st.Result = null; // transfer ownership to layer
                st.Dispose();
            }
            else
            {
                st.Dispose();
                (result, rx, ry) = Compute(values, isPreview: false, CancellationToken.None);
            }
            Apply(result, rx, ry);
        }
        finally { Mouse.OverrideCursor = cur; }
    }
}
