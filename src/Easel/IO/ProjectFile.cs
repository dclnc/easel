using System.Buffers;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Easel.Core;
using SkiaSharp;

namespace Easel.IO;

/// <summary>
/// Project files (.ppee) are JSON with each layer stored as a PNG data URL, so they keep
/// layers, text and positions. Parsing is tolerant: string numbers, out-of-range values and
/// unknown blend modes fall back to defaults.
/// </summary>
public static class ProjectFile
{
    private static readonly byte[] DataPrefix = "data:image/png;base64,"u8.ToArray();

    // Bounded weak cache of fast-PNG bytes per immutable Surface for instant incremental Ctrl+S.
    private static readonly ConditionalWeakTable<Surface, WeakReference<byte[]>> PngWeakCache = new();
    private static readonly Queue<byte[]> PngStrongPin = new();
    private static long _pinnedCacheBytes;
    private const long MaxPinnedCacheBytes = 128L << 20;

    private static bool TryGetCachedPng(Surface s, out byte[] png)
    {
        if (PngWeakCache.TryGetValue(s, out var wr) && wr.TryGetTarget(out png!)) return true;
        png = null!;
        return false;
    }

    private static void CachePng(Surface s, byte[] png)
    {
        if (png.Length > 32 << 20) return;
        PngWeakCache.AddOrUpdate(s, new WeakReference<byte[]>(png));
        lock (PngStrongPin)
        {
            PngStrongPin.Enqueue(png);
            _pinnedCacheBytes += png.Length;
            while (_pinnedCacheBytes > MaxPinnedCacheBytes && PngStrongPin.Count > 1)
                _pinnedCacheBytes -= PngStrongPin.Dequeue().Length;
        }
    }

    private readonly struct EncodedLayer : IDisposable
    {
        public readonly SKData? SkData;
        public readonly byte[]? Cached;

        public EncodedLayer(SKData data) { SkData = data; Cached = null; }
        public EncodedLayer(byte[] cached) { SkData = null; Cached = cached; }
        public ReadOnlySpan<byte> Span => Cached != null ? Cached : SkData!.AsSpan();
        public void Dispose() => SkData?.Dispose();
    }

    // A translated layer can span both its original extent and the whole canvas.
    // Keep the same pixel budget as ordinary imports, even for wide or tall layers.
    internal static void CheckLayerSize(int width, int height)
    {
        const int maxSide = 2 * Limits.MaxDim;
        if (width < 1 || height < 1 || width > maxSide || height > maxSide || (long)width * height > Limits.MaxArea)
            throw new InvalidDataException($"Layer size {width} × {height} exceeds project limits. Crop to {maxSide} px per side and {Limits.MaxArea / 1_000_000} megapixels or less.");
    }

    public static void Save(Doc doc, string path)
    {
        var layers = doc.Layers.ToArray();
        foreach (var layer in layers) CheckLayerSize(layer.Width, layer.Height);
        int n = layers.Length;
        bool multi = n > 1;
        using var gate = new SemaphoreSlim(Math.Max(1, Environment.ProcessorCount));
        var tasks = new Task<EncodedLayer>[n];
        for (int i = 0; i < n; i++)
        {
            var surface = layers[i].Canvas;
            if (TryGetCachedPng(surface, out var hit))
            {
                tasks[i] = Task.FromResult(new EncodedLayer(hit));
            }
            else if (multi)
            {
                tasks[i] = Task.Run(() =>
                {
                    gate.Wait();
                    try
                    {
                        var data = ImageIO.EncodePngData(surface, fast: true, parallelOpaqueCheck: false);
                        return new EncodedLayer(data);
                    }
                    finally { gate.Release(); }
                });
            }
            else
            {
                tasks[i] = Task.FromResult(new EncodedLayer(ImageIO.EncodePngData(surface, fast: true, parallelOpaqueCheck: true)));
            }
        }

        string tmp = path + ".tmp-" + Environment.ProcessId;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                w.WriteString("app", "Easel");
                w.WriteNumber("version", 1);
                w.WriteString("name", doc.Name);
                w.WriteNumber("width", doc.Width);
                w.WriteNumber("height", doc.Height);
                w.WriteNumber("activeIndex", doc.ActiveIndex);
                w.WriteStartArray("layers");
                for (int i = 0; i < n; i++)
                {
                    var l = layers[i];
                    w.WriteStartObject();
                    w.WriteString("name", l.Name);
                    w.WriteNumber("x", l.X);
                    w.WriteNumber("y", l.Y);
                    w.WriteBoolean("visible", l.Visible);
                    w.WriteNumber("opacity", l.Opacity);
                    w.WriteString("blend", BlendModes.Css(l.Blend));
                    w.WriteString("type", l.IsText ? "text" : "raster");
                    if (l.Text is { } t)
                    {
                        w.WriteStartObject("text");
                        w.WriteString("text", t.Text);
                        w.WriteString("font", t.Font);
                        w.WriteNumber("size", t.Size);
                        w.WriteString("color", t.Color.Hex);
                        w.WriteBoolean("bold", t.Bold);
                        w.WriteBoolean("italic", t.Italic);
                        w.WriteString("align", t.Align);
                        w.WriteEndObject();
                    }
                    else w.WriteNull("text");

                    // Wait for layer i's PNG, encode directly to pooled UTF-8 base64, write, then release immediately.
                    using var enc = tasks[i].GetAwaiter().GetResult();
                    var pngSpan = enc.Span;
                    if (enc.Cached == null && pngSpan.Length <= 32 << 20)
                        CachePng(l.Canvas, pngSpan.ToArray());

                    int maxUrl = DataPrefix.Length + Base64.GetMaxEncodedToUtf8Length(pngSpan.Length);
                    byte[] urlBuf = ArrayPool<byte>.Shared.Rent(maxUrl);
                    try
                    {
                        DataPrefix.CopyTo(urlBuf, 0);
                        Base64.EncodeToUtf8(pngSpan, urlBuf.AsSpan(DataPrefix.Length), out _, out int written);
                        w.WriteString("data"u8, urlBuf.AsSpan(0, DataPrefix.Length + written));
                    }
                    finally { ArrayPool<byte>.Shared.Return(urlBuf); }

                    w.WriteEndObject();
                    w.Flush();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            for (int i = 0; i < n; i++)
            {
                try { if (tasks[i].IsCompletedSuccessfully) tasks[i].Result.Dispose(); } catch { }
            }
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    public static Doc Load(string path)
    {
        var doc = Parse(File.ReadAllBytes(path), ImageIO.BaseName(path));
        if (Path.GetExtension(path).Equals(ImageIO.ProjectExt, StringComparison.OrdinalIgnoreCase))
        {
            doc.ProjectPath = path;
            // The file on disk is the document's identity: a renamed or "saved as" project shows its file name.
            doc.Name = ImageIO.BaseName(path);
        }
        return doc;
    }

    private sealed class LayerInfo
    {
        public string Name = "Layer";
        public double X, Y, Opacity = 1;
        public bool Visible = true;
        public BlendMode Blend;
        public TextProps? Text;
        public JsonElement DataEl;
        public Surface? Canvas;
    }

    public static Doc Parse(byte[] json, string fallbackName)
    {
        JsonDocument jd;
        try { jd = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, MaxDepth = 16 }); }
        catch (JsonException) { throw new InvalidDataException("Not an Easel project"); }
        using (jd)
        {
            var root = jd.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("layers", out var layersEl) || layersEl.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Not an Easel project");

            long W = (long)Math.Round(Num(root, "width", 0)), H = (long)Math.Round(Num(root, "height", 0));
            if (!(W >= 1 && H >= 1)) throw new InvalidDataException("Not an Easel project");
            if (Limits.TooBig(W, H)) throw new InvalidDataException($"project is too large ({W} × {H}); the limit is {Limits.Text}");

            string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } s
                ? s : fallbackName;

            var infos = new List<LayerInfo>();
            foreach (var ld in layersEl.EnumerateArray())
            {
                // Project files are untrusted: only embedded raster images, and only known fields.
                if (ld.ValueKind != JsonValueKind.Object || !ld.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Invalid layer data");
                var info = new LayerInfo
                {
                    DataEl = dataEl,
                    Name = ld.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() ?? "Layer" : "Layer",
                    X = Num(ld, "x", 0), Y = Num(ld, "y", 0),
                    Visible = !(ld.TryGetProperty("visible", out var vis) && vis.ValueKind == JsonValueKind.False),
                    Opacity = Math.Clamp(Num(ld, "opacity", 1), 0, 1),
                    Blend = BlendModes.FromCss(ld.TryGetProperty("blend", out var bl) && bl.ValueKind == JsonValueKind.String ? bl.GetString() : null),
                };
                bool isText = ld.TryGetProperty("type", out var ty) && ty.ValueKind == JsonValueKind.String && ty.GetString() == "text";
                if (isText && ld.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.Object &&
                    t.TryGetProperty("text", out var tt) && tt.ValueKind == JsonValueKind.String)
                {
                    string align = Str(t, "align", "left");
                    info.Text = new TextProps(
                        tt.GetString() ?? "",
                        Str(t, "font", "Arial"),
                        Math.Clamp(Num(t, "size", 48), 1, 2000),
                        Rgb.Parse(Str(t, "color", "#000000")),
                        Bool(t, "bold"), Bool(t, "italic"),
                        align is "left" or "center" or "right" ? align : "left");
                }
                infos.Add(info);
            }

            // Base64-decode (into pooled buffers) AND PNG-decode all layers in parallel!
            Exception? failure = null;
            bool parallelDecode = infos.Count > 1;
            if (parallelDecode)
            {
                Parallel.ForEach(infos, info => DecodeLayer(info, parallelInternal: false, ref failure));
            }
            else if (infos.Count == 1)
            {
                DecodeLayer(infos[0], parallelInternal: true, ref failure);
            }
            if (failure != null) throw new InvalidDataException("Invalid layer data: " + failure.Message);

            var doc = new Doc((int)W, (int)H, name);
            foreach (var info in infos)
            {
                doc.Layers.Add(new Layer
                {
                    Name = info.Name, Canvas = info.Canvas!,
                    X = (int)Math.Clamp(Math.Round(info.X), -10_000_000, 10_000_000),
                    Y = (int)Math.Clamp(Math.Round(info.Y), -10_000_000, 10_000_000),
                    Visible = info.Visible, Opacity = info.Opacity, Blend = info.Blend, Text = info.Text,
                });
            }
            if (doc.Layers.Count == 0) doc.Layers.Add(new Layer { Name = "Layer 1" });
            int last = doc.Layers.Count - 1;
            doc.ActiveIndex = root.TryGetProperty("activeIndex", out var ai) && ai.ValueKind == JsonValueKind.Number && ai.TryGetInt32(out int idx)
                ? Math.Clamp(idx, 0, last) : last;
            doc.Commit("Open", initial: true);
            return doc;
        }
    }

    private static void DecodeLayer(LayerInfo info, bool parallelInternal, ref Exception? failure)
    {
        if (Volatile.Read(ref failure) != null) return;
        byte[]? rented = null;
        try
        {
            ReadOnlySpan<byte> raw = JsonMarshal.GetRawUtf8Value(info.DataEl);
            if (raw.Length < 2) throw new InvalidDataException("Invalid layer data");
            raw = raw[1..^1]; // strip quotes
            byte[]? unescaped = null;
            if (raw.IndexOf((byte)'\\') >= 0)
            {
                unescaped = Encoding.UTF8.GetBytes(info.DataEl.GetString() ?? "");
                raw = unescaped;
            }
            if (raw.Length < 11 || !Ascii.EqualsIgnoreCase(raw[..11], "data:image/"u8))
                throw new InvalidDataException("Invalid layer data");
            int comma = raw.IndexOf((byte)',');
            if (comma < 0 || raw[..comma].IndexOf(";base64"u8) < 0)
                throw new InvalidDataException("Invalid layer data");
            var payload = raw[(comma + 1)..];
            int maxLen = Base64.GetMaxDecodedFromUtf8Length(payload.Length);
            rented = ArrayPool<byte>.Shared.Rent(maxLen);
            var status = Base64.DecodeFromUtf8(payload, rented, out _, out int written);
            if (status != OperationStatus.Done) throw new InvalidDataException("Invalid layer data");
            info.Canvas = ImageIO.DecodeSpan(rented.AsSpan(0, written), parallel: parallelInternal, projectLayer: true);
        }
        catch (Exception ex) { Interlocked.CompareExchange(ref failure, ex, null); }
        finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented); }
    }

    private static double Num(JsonElement obj, string prop, double fallback)
    {
        if (!obj.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out d) && double.IsFinite(d)) return d;
        return fallback;
    }

    private static string Str(JsonElement obj, string prop, string fallback) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static bool Bool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;
}
