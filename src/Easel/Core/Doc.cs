using System.Buffers;
using System.Numerics;
using SkiaSharp;

namespace Easel.Core;

/// <summary>One undo state. Layer surfaces and the selection mask are shared, never copied.</summary>
public sealed class Snapshot
{
    private static long _uid;
    public readonly long Id = Interlocked.Increment(ref _uid);
    public required string Label;
    public int Width, Height, ActiveIndex;
    public Mask? Selection;
    public SelInfo? SelInfo;
    public required Layer[] Layers;
    /// <summary>Layer id when this state is a coalescable arrow-key nudge, else -1.</summary>
    public int NudgeLayer = -1;
}

public sealed class DocView
{
    public double Zoom = 1;
    /// <summary>Screen position (device pixels) of the document's top-left corner.</summary>
    public double X, Y;
}

/// <summary>
/// A document: size, layer stack, selection, view state and undo history.
/// History entries are full snapshots that share (immutable) surfaces.
/// </summary>
public sealed class Doc
{
    public const int MaxHistory = 50;
    /// <summary>Rough cap on memory held by undo snapshots; the oldest are dropped first.</summary>
    public static long MaxHistoryBytes = ComputeHistoryBudget();

    private static int _uid;

    public readonly int Id = Interlocked.Increment(ref _uid);
    public string Name;
    public int Width, Height;
    public List<Layer> Layers = [];
    public int ActiveIndex;
    public Mask? Selection;
    public SelInfo? SelInfo;
    public List<Snapshot> History = [];
    public int HistoryIndex = -1;
    public bool Modified;
    /// <summary>Monotonic id of the saved snapshot (0 = none), avoiding pinning evicted snapshots.</summary>
    public long SavedSnapshotId;
    public readonly DocView View = new();
    /// <summary>Where the project was last saved to / loaded from, if anywhere.</summary>
    public string? ProjectPath;
    /// <summary>Bumped whenever document coordinates change meaning (crop, resize, rotate…), so tools can drop remembered points.</summary>
    public int GeomRev;

    /// <summary>Raised after every commit and history jump.</summary>
    public event Action<Doc>? Changed;
    /// <summary>Raised when a history jump changed the document's dimensions.</summary>
    public event Action<Doc>? SizeChanged;

    public Doc(int width, int height, string name = "Untitled")
    {
        Name = name;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
    }

    private static long ComputeHistoryBudget()
    {
        // A quarter of physical memory, between 512 MB and 4 GB.
        long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Math.Clamp(total / 4, 512L << 20, 4L << 30);
    }

    public static Doc Create(int w, int h, string name, Rgb? fill)
    {
        var d = new Doc(w, h, name);
        if (fill is Rgb c)
        {
            var s = new Surface(w, h, clear: false);
            s.Fill(c.Premul());
            s.MarkOpaque(true);
            d.Layers.Add(new Layer { Name = "Background", Canvas = s });
        }
        else d.Layers.Add(new Layer { Name = "Layer 1" });
        d.Commit("New Document", initial: true);
        return d;
    }

    public static Doc FromSurface(Surface canvas, string name)
    {
        var d = new Doc(canvas.Width, canvas.Height, name);
        d.Layers.Add(new Layer { Name = "Background", Canvas = canvas });
        d.Commit("Open", initial: true);
        return d;
    }

    public Layer? ActiveLayer => ActiveIndex >= 0 && ActiveIndex < Layers.Count ? Layers[ActiveIndex] : null;
    public RectI Bounds => new(0, 0, Width, Height);

    public string NextLayerName(string prefix = "Layer")
    {
        var names = new HashSet<string>(Layers.Count);
        int n = 1;
        for (int i = 0; i < Layers.Count; i++)
        {
            string nm = Layers[i].Name;
            names.Add(nm);
            if (nm.StartsWith(prefix, StringComparison.Ordinal)) n++;
        }
        while (names.Contains($"{prefix} {n}")) n++;
        return $"{prefix} {n}";
    }

    public void InsertLayer(Layer layer, int index = -1)
    {
        if (index < 0) index = Math.Min(Layers.Count, ActiveIndex + 1);
        Layers.Insert(index, layer);
        ActiveIndex = index;
    }

    public void SetSelection(Mask? mask)
    {
        if (mask == null) { Selection = null; SelInfo = null; return; }
        var info = mask.Analyze();
        Selection = info == null ? null : mask;
        SelInfo = info;
    }

    /// <summary>Set selection when <see cref="SelInfo"/> has already been computed or built analytically.</summary>
    public void SetSelection(Mask? mask, SelInfo? info)
    {
        if (mask == null || info == null) { Selection = null; SelInfo = null; return; }
        Selection = mask;
        SelInfo = info;
    }

    /* ---------- history ---------- */

    private Snapshot MakeSnapshot(string label)
    {
        var arr = new Layer[Layers.Count];
        for (int i = 0; i < arr.Length; i++) arr[i] = Layers[i].Snapshot();
        return new Snapshot
        {
            Label = label, Width = Width, Height = Height, ActiveIndex = ActiveIndex,
            Selection = Selection, SelInfo = SelInfo,
            Layers = arr,
        };
    }

    private void Restore(Snapshot s)
    {
        bool sizeChanged = Width != s.Width || Height != s.Height;
        var oldLayers = Layers;
        Width = s.Width;
        Height = s.Height;
        var next = new List<Layer>(s.Layers.Length);
        for (int i = 0; i < s.Layers.Length; i++) next.Add(s.Layers[i].Snapshot());
        Layers = next;
        ActiveIndex = Math.Clamp(s.ActiveIndex, 0, Math.Max(0, Layers.Count - 1));
        Selection = s.Selection;
        SelInfo = s.SelInfo;

        if (sizeChanged)
        {
            Invalidate();
            return;
        }

        // Diff visible layers so selection-only or small-layer undo/redo invalidates minimally.
        var oldVis = new List<Layer>(oldLayers.Count);
        for (int i = 0; i < oldLayers.Count; i++)
            if (oldLayers[i].Visible && oldLayers[i].Opacity > 0) oldVis.Add(oldLayers[i]);
        var newVis = new List<Layer>(next.Count);
        for (int i = 0; i < next.Count; i++)
            if (next[i].Visible && next[i].Opacity > 0) newVis.Add(next[i]);

        RectI diff = RectI.Empty;
        int common = Math.Min(oldVis.Count, newVis.Count);
        for (int i = 0; i < common; i++)
        {
            Layer a = oldVis[i], b = newVis[i];
            if (a.Render != null) { diff = Bounds; break; }
            if (ReferenceEquals(a.Canvas, b.Canvas) && a.X == b.X && a.Y == b.Y &&
                a.Opacity == b.Opacity && a.Blend == b.Blend) continue;
            diff = diff.Union(a.Rect).Union(b.Rect);
        }
        if (diff != Bounds)
        {
            for (int i = common; i < oldVis.Count; i++)
                diff = oldVis[i].Render != null ? Bounds : diff.Union(oldVis[i].Rect);
            for (int i = common; i < newVis.Count; i++)
                diff = diff.Union(newVis[i].Rect);
        }
        if (!diff.IsEmpty) Invalidate(diff);
    }

    public void Commit(string label, bool initial = false, RectI? dirty = null)
    {
        if (HistoryIndex + 1 < History.Count) History.RemoveRange(HistoryIndex + 1, History.Count - HistoryIndex - 1);
        History.Add(MakeSnapshot(label));
        TrimHistory();
        HistoryIndex = History.Count - 1;
        if (initial) MarkSaved();
        else Modified = true;
        if (dirty == null) Invalidate();
        else if (!dirty.Value.IsEmpty) Invalidate(dirty.Value);
        Changed?.Invoke(this);
    }

    private void TrimHistory()
    {
        int drop = History.Count > MaxHistory ? History.Count - MaxHistory : 0;
        if (History.Count - drop <= 2)
        {
            if (drop > 0) History.RemoveRange(0, drop);
            return;
        }
        // Count references once across surviving snapshots so eviction is O(H*L) instead of O(H^2*L).
        var counts = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        long bytes = 0;
        for (int i = drop; i < History.Count; i++)
        {
            var s = History[i];
            if (s.Selection != null) AddRef(counts, s.Selection, s.Selection.ByteSize, ref bytes);
            if (s.SelInfo != null) AddRef(counts, s.SelInfo, s.SelInfo.Segs.Length * 4L, ref bytes);
            foreach (var l in s.Layers) AddRef(counts, l.Canvas, l.Canvas.ByteSize, ref bytes);
        }
        while (History.Count - drop > 2 && bytes > MaxHistoryBytes)
        {
            var s = History[drop++];
            if (s.Selection != null) RemoveRef(counts, s.Selection, s.Selection.ByteSize, ref bytes);
            if (s.SelInfo != null) RemoveRef(counts, s.SelInfo, s.SelInfo.Segs.Length * 4L, ref bytes);
            foreach (var l in s.Layers) RemoveRef(counts, l.Canvas, l.Canvas.ByteSize, ref bytes);
        }
        if (drop > 0) History.RemoveRange(0, drop);
    }

    private static void AddRef(Dictionary<object, int> counts, object key, long size, ref long total)
    {
        if (counts.TryGetValue(key, out int c)) counts[key] = c + 1;
        else { counts[key] = 1; total += size; }
    }

    private static void RemoveRef(Dictionary<object, int> counts, object key, long size, ref long total)
    {
        if (!counts.TryGetValue(key, out int c)) return;
        if (c <= 1) { counts.Remove(key); total -= size; }
        else counts[key] = c - 1;
    }

    /// <summary>Estimated memory held by history; surfaces shared between snapshots count once.</summary>
    public long HistoryBytes()
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        long bytes = 0;
        foreach (var s in History)
        {
            if (s.Selection != null && seen.Add(s.Selection)) bytes += s.Selection.ByteSize;
            if (s.SelInfo != null && seen.Add(s.SelInfo)) bytes += s.SelInfo.Segs.Length * 4L;
            foreach (var l in s.Layers) if (seen.Add(l.Canvas)) bytes += l.Canvas.ByteSize;
        }
        return bytes;
    }

    /// <summary>Remember the current history state as the saved one.</summary>
    public void MarkSaved()
    {
        SavedSnapshotId = HistoryIndex >= 0 ? History[HistoryIndex].Id : 0;
        Modified = false;
    }

    public bool CanUndo => HistoryIndex > 0;
    public bool CanRedo => HistoryIndex < History.Count - 1;

    public void JumpTo(int i)
    {
        if (i < 0 || i >= History.Count || i == HistoryIndex) return;
        int w = Width, h = Height;
        HistoryIndex = i;
        Restore(History[i]);
        GeomRev++;
        Modified = History[i].Id != SavedSnapshotId;
        Changed?.Invoke(this);
        // The old pan/zoom is meaningless once the document size changes.
        if (w != Width || h != Height) SizeChanged?.Invoke(this);
    }

    public void Undo() => JumpTo(HistoryIndex - 1);
    public void Redo() => JumpTo(HistoryIndex + 1);

    /* ---------- compositing ---------- */

    private Surface? _comp;
    private bool _compIsAlias;
    private RectI _dirty;
    internal RectI ViewDirty;
    internal int CompRev;
    private readonly List<(Surface S, RectI Pending)> _mips = [];
    private readonly List<(Layer Layer, byte Alpha, SKBlendMode Mode)> _visLayers = new(8);
    private readonly List<(Layer Layer, byte Alpha, SKBlendMode Mode)> _activeLayers = new(8);

    /// <summary>The whole composite needs rebuilding.</summary>
    public void Invalidate()
    {
        _dirty = Bounds;
        ViewDirty = Bounds;
    }

    /// <summary>Only this document-space region changed.</summary>
    public void Invalidate(RectI r)
    {
        var c = r.Intersect(Bounds);
        if (c.IsEmpty) return;
        _dirty = _dirty.Union(c);
        ViewDirty = ViewDirty.Union(c);
    }

    public bool IsDirty => !_dirty.IsEmpty || _comp == null;

    /// <summary>Approximate bytes pinned by composite and mip caches.</summary>
    internal long CacheBytes
    {
        get
        {
            long b = _comp != null && !_compIsAlias ? _comp.ByteSize : 0;
            for (int i = 0; i < _mips.Count; i++) b += _mips[i].S.ByteSize;
            return b;
        }
    }

    /// <summary>Drop cached buffers (after the document is closed or to trim memory).</summary>
    public void ReleaseCaches()
    {
        _comp = null;
        _compIsAlias = false;
        _mips.Clear();
        _dirty = Bounds;
        ViewDirty = Bounds;
    }

    /// <summary>
    /// Hand off the current composite as an immutable surface (used by Flatten / MergeVisible)
    /// without copying 48 MB; any subsequent write will allocate a fresh composite.
    /// </summary>
    internal Surface DetachComposite()
    {
        var c = Composite();
        _compIsAlias = true;
        return c;
    }

    private void MarkMipsDirty(RectI r)
    {
        for (int i = 0; i < _mips.Count; i++)
        {
            r = RectI.FromLTRB(r.X / 2, r.Y / 2, (r.Right + 1) / 2, (r.Bottom + 1) / 2);
            _mips[i] = (_mips[i].S, _mips[i].Pending.Union(r));
        }
    }

    /// <summary>
    /// The flattened image of all visible layers. Only the invalidated region is recomposited,
    /// and large regions are split into L2-resident strips that are blended on all cores.
    /// </summary>
    public unsafe Surface Composite()
    {
        bool sizeOk = _comp != null && _comp.Width == Width && _comp.Height == Height;
        if (!sizeOk)
        {
            _comp = null;
            _compIsAlias = false;
            _mips.Clear();
            _dirty = Bounds;
        }
        var r = _dirty.Intersect(Bounds);
        _dirty = RectI.Empty;
        if (r.IsEmpty && _comp != null) return _comp;
        if (r.IsEmpty) r = Bounds;

        // Pre-filter visible, non-zero-opacity layers once (zero LINQ allocations).
        _visLayers.Clear();
        for (int i = 0; i < Layers.Count; i++)
        {
            var l = Layers[i];
            if (!l.Visible) continue;
            byte a = (byte)Math.Round(Math.Clamp(l.Opacity, 0, 1) * 255);
            if (a == 0) continue;
            _visLayers.Add((l, a, BlendModes.ToSk(l.Blend)));
        }

        bool checkOpaque = r.Area >= (1 << 14) || r == Bounds;

        // Single-layer zero-copy fast path: return the immutable layer canvas directly.
        if (_visLayers.Count == 1)
        {
            var (only, onlyAlpha, _) = _visLayers[0];
            if (only.Render == null && onlyAlpha == 255 && only.Blend == BlendMode.Normal &&
                only.X == 0 && only.Y == 0 && only.Width == Width && only.Height == Height)
            {
                if (checkOpaque) only.Canvas.IsOpaque(checkNow: true);
                if (!ReferenceEquals(_comp, only.Canvas))
                {
                    _comp = only.Canvas;
                    _compIsAlias = true;
                }
                CompRev++;
                MarkMipsDirty(r);
                return _comp;
            }
        }

        // Materialize an owned composite buffer if we don't have one or were aliasing a layer canvas.
        if (_comp == null)
        {
            _comp = new Surface(Width, Height, clear: false);
            _compIsAlias = false;
            r = Bounds;
        }
        else if (_compIsAlias)
        {
            _comp = r == Bounds ? new Surface(Width, Height, clear: false) : _comp.Clone();
            _compIsAlias = false;
        }

        var comp = _comp;
        bool wasOpaque = comp.IsOpaque(false);

        // An opaque, normally-blended layer covering the region hides everything beneath it.
        int first = 0;
        bool needClear = true;
        for (int i = _visLayers.Count - 1; i >= 0; i--)
        {
            var (l, a, _) = _visLayers[i];
            if (l.Render != null || l.Blend != BlendMode.Normal || a < 255 || !l.Rect.Contains(r)) continue;
            if (!l.Canvas.IsOpaque(checkNow: checkOpaque)) continue;
            first = i;
            needClear = false;
            break;
        }

        _activeLayers.Clear();
        for (int i = first; i < _visLayers.Count; i++)
        {
            var entry = _visLayers[i];
            if (entry.Layer.Render != null || !entry.Layer.Rect.Intersect(r).IsEmpty)
                _activeLayers.Add(entry);
        }

        bool parallel = r.Area >= (1 << 16) && r.H >= 32;

        // 0-layer fast path: clear directly without Skia.
        if (_activeLayers.Count == 0)
        {
            if (needClear)
            {
                if (parallel)
                {
                    const int StripH = 16;
                    int strips = (r.H + StripH - 1) / StripH;
                    Parallel.For(0, strips, s =>
                    {
                        int y0 = r.Y + s * StripH, y1 = Math.Min(r.Bottom, y0 + StripH);
                        for (int y = y0; y < y1; y++) new Span<uint>(comp.Row(y) + r.X, r.W).Clear();
                    });
                    comp.MarkOpaque(false);
                }
                else comp.Clear(r);
            }
            CompRev++;
            MarkMipsDirty(r);
            return comp;
        }

        // Single covering opaque layer direct-copy fast path (no Skia).
        if (_activeLayers.Count == 1 && !needClear)
        {
            var srcLayer = _activeLayers[0].Layer;
            var srcCanvas = srcLayer.Canvas;
            int sx = r.X - srcLayer.X, syOff = srcLayer.Y;
            long rowBytes = (long)r.W * 4;
            if (parallel)
            {
                const int StripH = 16;
                int strips = (r.H + StripH - 1) / StripH;
                Parallel.For(0, strips, s =>
                {
                    int y0 = r.Y + s * StripH, y1 = Math.Min(r.Bottom, y0 + StripH);
                    for (int y = y0; y < y1; y++)
                        Buffer.MemoryCopy(srcCanvas.Row(y - syOff) + sx, comp.Row(y) + r.X, rowBytes, rowBytes);
                });
            }
            else
            {
                for (int y = r.Y; y < r.Bottom; y++)
                    Buffer.MemoryCopy(srcCanvas.Row(y - syOff) + sx, comp.Row(y) + r.X, rowBytes, rowBytes);
            }
            if (r == Bounds || wasOpaque) comp.MarkOpaque(true);
            else comp.InvalidateOpacity();
            CompRev++;
            MarkMipsDirty(r);
            return comp;
        }

        // Hoist SKImage creation out of per-band loop (1 SKImage per layer instead of 1 per band).
        int count = _activeLayers.Count;
        var images = new SKImage?[count];
        try
        {
            for (int k = 0; k < count; k++)
            {
                var l = _activeLayers[k].Layer;
                if (l.Render == null) images[k] = l.Canvas.ToImage(opaqueHint: true);
            }

            void Band(int y0, int y1)
            {
                int bh = y1 - y0;
                using var sk = comp.OpenBand(y0, y1);
                var c = sk.Canvas;
                var clip = new SKRect(r.X, y0, r.Right, y1);
                c.ClipRect(clip);
                if (needClear) c.Clear(SKColors.Transparent);
                using var paint = new SKPaint();
                var bandRect = new RectI(r.X, y0, r.W, bh);
                for (int k = 0; k < count; k++)
                {
                    var (l, alpha, skBlend) = _activeLayers[k];
                    bool isOpaqueBase = k == 0 && !needClear;
                    paint.Color = new SKColor(255, 255, 255, alpha);
                    paint.BlendMode = isOpaqueBase ? SKBlendMode.Src : skBlend;
                    if (l.Render != null)
                    {
                        // Direct-render bypass when drawing into an empty base with Normal @ 100%.
                        if (k == 0 && needClear && l.Blend == BlendMode.Normal && alpha == 255)
                        {
                            c.Save();
                            l.Render(c);
                            c.Restore();
                        }
                        else
                        {
                            int len = r.W * bh;
                            uint[] scratch = ArrayPool<uint>.Shared.Rent(len);
                            try
                            {
                                scratch.AsSpan(0, len).Clear();
                                fixed (uint* sp = scratch)
                                {
                                    var info = new SKImageInfo(r.W, bh, SKColorType.Bgra8888, SKAlphaType.Premul);
                                    using (var ts = SKSurface.Create(info, (IntPtr)sp, r.W * 4))
                                    {
                                        var tc = ts.Canvas;
                                        tc.Translate(-r.X, -y0);
                                        tc.Save();
                                        l.Render(tc);
                                        tc.Restore();
                                    }
                                    using var img = SKImage.FromPixels(info, (IntPtr)sp, r.W * 4);
                                    c.DrawImage(img, r.X, y0, SKSamplingOptions.Default, paint);
                                }
                            }
                            finally { ArrayPool<uint>.Shared.Return(scratch); }
                        }
                    }
                    else
                    {
                        if (l.Rect.Intersect(bandRect).IsEmpty) continue;
                        c.DrawImage(images[k]!, l.X, l.Y, SKSamplingOptions.Default, paint);
                    }
                }
            }

            if (!parallel) Band(r.Y, r.Bottom);
            else
            {
                const int StripH = 16;
                int strips = (r.H + StripH - 1) / StripH;
                Parallel.For(0, strips, s =>
                {
                    int y0 = r.Y + s * StripH;
                    int y1 = Math.Min(r.Bottom, y0 + StripH);
                    Band(y0, y1);
                });
            }
        }
        finally
        {
            for (int k = 0; k < count; k++)
            {
                images[k]?.Dispose();
                GC.KeepAlive(_activeLayers[k].Layer.Canvas);
            }
        }

        // Guardrail #3: every blend mode preserves alpha == 255 when destination is opaque,
        // even when upper layers use l.Render (whose DstOut only affects its own scratch buffer).
        if (!needClear && (r == Bounds || wasOpaque)) comp.MarkOpaque(true);

        CompRev++;
        MarkMipsDirty(r);
        return comp;
    }

    /// <summary>Number of half-size levels available below the full-size composite.</summary>
    public int MaxMipLevel
    {
        get
        {
            int m = Math.Max(Width, Height);
            return m <= 1 ? 0 : BitOperations.Log2((uint)(m - 1)) + 1;
        }
    }

    /// <summary>
    /// The composite reduced by 2^level (level 0 is the composite itself), brought up to date
    /// for whatever changed since it was last asked for. Used to draw zoomed-out views well and fast.
    /// </summary>
    public Surface CompositeLevel(int level)
    {
        var src = Composite();
        level = Math.Min(level, MaxMipLevel);
        for (int k = 0; k < level; k++)
        {
            int w = (src.Width + 1) / 2, h = (src.Height + 1) / 2;
            if (k >= _mips.Count) _mips.Add((new Surface(w, h, clear: false), new RectI(0, 0, w, h)));
            var (s, pending) = _mips[k];
            if (!pending.IsEmpty)
            {
                bool dstWasOpaque = s.IsOpaque(false);
                Mip.Downsample(src, s, pending);
                if (src.IsOpaque(false) && (pending == s.Bounds || dstWasOpaque)) s.MarkOpaque(true);
                // Whatever was refreshed here must be refreshed one level down too.
                if (k + 1 < _mips.Count)
                {
                    var down = RectI.FromLTRB(pending.X / 2, pending.Y / 2, (pending.Right + 1) / 2, (pending.Bottom + 1) / 2);
                    _mips[k + 1] = (_mips[k + 1].S, _mips[k + 1].Pending.Union(down));
                }
                _mips[k] = (s, RectI.Empty);
            }
            src = s;
        }
        return src;
    }

    /* ---------- geometry ---------- */

    public void ResizeCanvas(int w, int h, int ox, int oy)
    {
        foreach (var l in Layers) { l.X += ox; l.Y += oy; }
        if (Selection != null) SetSelection(Selection.Translate(ox, oy, w, h));
        Width = w;
        Height = h;
        GeomRev++;
        Invalidate();
    }

    public void CropTo(int x, int y, int w, int h)
    {
        var cropBounds = new RectI(0, 0, w, h);
        foreach (var l in Layers)
        {
            l.X -= x;
            l.Y -= y;
            if (l.IsText) continue;
            if (ReferenceEquals(l.Canvas, Layer.EmptySurface)) { l.X = 0; l.Y = 0; continue; }
            var inter = l.Rect.Intersect(cropBounds);
            if (inter.IsEmpty) { l.Canvas = Layer.EmptySurface; l.X = 0; l.Y = 0; }
            else if (inter != l.Rect)
            {
                l.Canvas = l.Canvas.Crop(inter.X - l.X, inter.Y - l.Y, inter.W, inter.H);
                l.X = inter.X;
                l.Y = inter.Y;
            }
        }
        if (Selection != null) SetSelection(Selection.Translate(-x, -y, w, h));
        Width = w;
        Height = h;
        GeomRev++;
        Invalidate();
    }

    public void ScaleTo(int nw, int nh)
    {
        GeomRev++;
        double sx = (double)nw / Width, sy = (double)nh / Height;
        foreach (var l in Layers)
        {
            if (l.IsText) l.Rasterize();
            if (ReferenceEquals(l.Canvas, Layer.EmptySurface)) { l.X = 0; l.Y = 0; continue; }
            int nx = (int)Math.Round(l.X * sx), ny = (int)Math.Round(l.Y * sy);
            int w = Math.Max(1, (int)Math.Round((l.X + l.Width) * sx) - nx);
            int h = Math.Max(1, (int)Math.Round((l.Y + l.Height) * sy) - ny);
            l.Canvas = Resample.Scale(l.Canvas, w, h);
            l.X = nx;
            l.Y = ny;
        }
        if (Selection != null) SetSelection(Selection.Scale(nw, nh));
        Width = nw;
        Height = nh;
        Invalidate();
    }

    /// <summary>Rotate or flip the entire document.</summary>
    public void TransformAll(FlipKind kind)
    {
        GeomRev++;
        int W = Width, H = Height;
        foreach (var l in Layers)
        {
            if (l.IsText) l.Rasterize();
            if (ReferenceEquals(l.Canvas, Layer.EmptySurface)) { l.X = 0; l.Y = 0; continue; }
            int lw = l.Width, lh = l.Height, x = l.X, y = l.Y;
            l.Canvas = Resample.Transform(l.Canvas, kind);
            switch (kind)
            {
                case FlipKind.Cw: l.X = H - (y + lh); l.Y = x; break;
                case FlipKind.Ccw: l.X = y; l.Y = W - (x + lw); break;
                case FlipKind.R180: l.X = W - (x + lw); l.Y = H - (y + lh); break;
                case FlipKind.FlipH: l.X = W - (x + lw); break;
                case FlipKind.FlipV: l.Y = H - (y + lh); break;
            }
        }
        if (Selection != null) SetSelection(Selection.Transform(kind));
        if (kind is FlipKind.Cw or FlipKind.Ccw) { Width = H; Height = W; }
        Invalidate();
    }
}
