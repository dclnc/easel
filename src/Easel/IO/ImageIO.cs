using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Easel.Core;
using SkiaSharp;

namespace Easel.IO;

/// <summary>Decoding and encoding of image files.</summary>
public static unsafe class ImageIO
{
    public static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".jfif", ".gif", ".webp", ".bmp", ".svg", ".ico", ".avif", ".heic", ".heif", ".tif", ".tiff", ".wbmp"];

    public const string ProjectExt = ".ppee";

    public static bool IsProject(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(ProjectExt, StringComparison.OrdinalIgnoreCase) || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsImage(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static string BaseName(string? name)
    {
        var n = Path.GetFileNameWithoutExtension(name ?? "");
        return string.IsNullOrWhiteSpace(n) ? "Untitled" : n;
    }

    public static Surface Load(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase))
            return DecodeSvg(File.ReadAllBytes(path));

        // Memory-map via SKData.Create(path) to avoid duplicating the compressed file on the managed LOH.
        using (var data = SKData.Create(path))
        {
            if (data != null)
            {
                if (data.Size == 0) throw new InvalidDataException("the file is empty");
                var span = data.AsSpan();
                if (LooksLikeSvg(span, ext)) return DecodeSvg(span.ToArray());
                var s = DecodeSkiaData(data, parallel: true);
                if (s != null) return s;
            }
        }
        return Decode(File.ReadAllBytes(path), ext);
    }

    /// <summary>Decode any supported image. Throws with a readable message when it cannot.</summary>
    public static Surface Decode(byte[] bytes, string? extensionHint = null, bool allowSvg = true)
    {
        if (bytes.Length == 0) throw new InvalidDataException("the file is empty");
        if (allowSvg && LooksLikeSvg(bytes, extensionHint)) return DecodeSvg(bytes);

        var s = DecodeSkiaSpan(bytes, parallel: true);
        if (s != null) return s;
        return DecodeWic(bytes) ?? throw new InvalidDataException("could not decode image");
    }

    /// <summary>Zero-copy span decode used by ProjectFile.Parse (avoids SKData.CreateCopy and nested parallelism).</summary>
    internal static Surface DecodeSpan(ReadOnlySpan<byte> bytes, bool allowSvg = false, bool parallel = true, bool projectLayer = false)
    {
        if (bytes.Length == 0) throw new InvalidDataException("the file is empty");
        if (allowSvg && LooksLikeSvg(bytes, null)) return DecodeSvg(bytes.ToArray());

        var s = DecodeSkiaSpan(bytes, parallel, projectLayer);
        if (s != null) return s;
        return DecodeWic(bytes.ToArray()) ?? throw new InvalidDataException("could not decode image");
    }

    private static void CheckSize(long w, long h)
    {
        if (w < 1 || h < 1) throw new InvalidDataException("could not decode image");
        if (Limits.TooBig(w, h)) throw new InvalidDataException($"image is too large ({w} × {h}); the limit is {Limits.Text}");
    }

    private static Surface? DecodeSkiaSpan(ReadOnlySpan<byte> bytes, bool parallel, bool projectLayer = false)
    {
        fixed (byte* p = bytes)
        {
            using var data = SKData.Create((IntPtr)p, bytes.Length);
            return DecodeSkiaData(data, parallel, projectLayer);
        }
    }

    private static Surface? DecodeSkiaData(SKData data, bool parallel, bool projectLayer = false)
    {
        using var codec = SKCodec.Create(data);
        if (codec == null) return null;
        var info = codec.Info;
        if (projectLayer) ProjectFile.CheckLayerSize(info.Width, info.Height);
        else CheckSize(info.Width, info.Height);
        var s = new Surface(info.Width, info.Height, clear: false);
        var res = codec.GetPixels(s.Info, (IntPtr)s.Ptr);
        GC.KeepAlive(s);
        if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput) return null;
        bool opaque = info.AlphaType == SKAlphaType.Opaque;
        if (opaque) s.MarkOpaque(true);

        // Honour EXIF orientation, as browsers do (single-pass transpose for LeftTop / RightBottom).
        Surface Turn(Surface src, FlipKind op)
        {
            var r = Resample.Transform(src, op, parallel);
            if (opaque) r.MarkOpaque(true);
            return r;
        }
        return codec.EncodedOrigin switch
        {
            SKEncodedOrigin.TopRight => Turn(s, FlipKind.FlipH),
            SKEncodedOrigin.BottomRight => Turn(s, FlipKind.R180),
            SKEncodedOrigin.BottomLeft => Turn(s, FlipKind.FlipV),
            SKEncodedOrigin.LeftTop => Transpose(s, anti: false, opaque, parallel),
            SKEncodedOrigin.RightTop => Turn(s, FlipKind.Cw),
            SKEncodedOrigin.RightBottom => Transpose(s, anti: true, opaque, parallel),
            SKEncodedOrigin.LeftBottom => Turn(s, FlipKind.Ccw),
            _ => s,
        };
    }

    /// <summary>Single-pass tiled transpose (LeftTop: Cw+FlipH) or anti-transpose (RightBottom: Cw+FlipV).</summary>
    private static Surface Transpose(Surface src, bool anti, bool opaque, bool parallel)
    {
        int w = src.Width, h = src.Height;
        var dst = new Surface(h, w, clear: false);
        const int Tile = 32;
        int tyCount = (h + Tile - 1) / Tile;

        void DoTileRow(int ty)
        {
            int y0 = ty * Tile, y1 = Math.Min(h, y0 + Tile);
            for (int x0 = 0; x0 < w; x0 += Tile)
            {
                int x1 = Math.Min(w, x0 + Tile);
                if (!anti)
                {
                    // (x, y) -> (y, x)
                    for (int y = y0; y < y1; y++)
                    {
                        uint* sr = src.Row(y);
                        for (int x = x0; x < x1; x++) dst.Row(x)[y] = sr[x];
                    }
                }
                else
                {
                    // (x, y) -> (h - 1 - y, w - 1 - x)
                    for (int y = y0; y < y1; y++)
                    {
                        uint* sr = src.Row(y);
                        int dx = h - 1 - y;
                        for (int x = x0; x < x1; x++) dst.Row(w - 1 - x)[dx] = sr[x];
                    }
                }
            }
        }

        if (parallel && (long)w * h >= (1 << 16))
            Parallel.For(0, tyCount, DoTileRow);
        else
            for (int ty = 0; ty < tyCount; ty++) DoTileRow(ty);

        if (opaque) dst.MarkOpaque(true);
        return dst;
    }

    private static bool IsOpaqueFormat(PixelFormat fmt) =>
        fmt == PixelFormats.Bgr24 || fmt == PixelFormats.Bgr32 || fmt == PixelFormats.Rgb24 ||
        fmt == PixelFormats.Gray8 || fmt == PixelFormats.Gray16 || fmt == PixelFormats.Gray2 ||
        fmt == PixelFormats.Gray4 || fmt == PixelFormats.BlackWhite || fmt == PixelFormats.Bgr555 ||
        fmt == PixelFormats.Bgr565 || fmt == PixelFormats.Rgb48 || fmt == PixelFormats.Rgb128Float ||
        fmt == PixelFormats.Cmyk32;

    /// <summary>Fallback through Windows Imaging Component: TIFF, and HEIC / AVIF when the codecs are installed.</summary>
    private static Surface? DecodeWic(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            BitmapSource frame = dec.Frames[0];
            CheckSize(frame.PixelWidth, frame.PixelHeight);
            bool opaque = IsOpaqueFormat(frame.Format);
            if (frame.Format != PixelFormats.Pbgra32) frame = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            var s = FromBitmapSource(frame);
            if (opaque) s.MarkOpaque(true);
            return s;
        }
        catch (InvalidDataException) { throw; }
        catch { return null; }
    }

    /// <summary>Copy a WPF bitmap (any format) into a surface.</summary>
    public static Surface FromBitmapSource(BitmapSource src)
    {
        bool opaque = IsOpaqueFormat(src.Format);
        if (src.Format != PixelFormats.Pbgra32) src = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
        CheckSize(src.PixelWidth, src.PixelHeight);
        var s = new Surface(src.PixelWidth, src.PixelHeight, clear: false);
        src.CopyPixels(new System.Windows.Int32Rect(0, 0, s.Width, s.Height), (IntPtr)s.Ptr, checked((int)s.ByteSize), s.Stride);
        GC.KeepAlive(s);
        if (opaque) s.MarkOpaque(true);
        return s;
    }

    private static bool LooksLikeSvg(ReadOnlySpan<byte> bytes, string? ext)
    {
        if (string.Equals(ext, ".svg", StringComparison.OrdinalIgnoreCase)) return true;
        int len = Math.Min(bytes.Length, 512);
        var head = bytes[..len];
        // Skip UTF-8 BOM (EF BB BF).
        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) head = head[3..];
        int i = 0;
        while (i < head.Length && (head[i] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')) i++;
        head = head[i..];
        if (head.Length < 4 || head[0] != (byte)'<') return false;
        if (Ascii.EqualsIgnoreCase(head[..4], "<svg"u8)) return true;
        if (head.Length >= 5 && Ascii.EqualsIgnoreCase(head[..5], "<?xml"u8))
        {
            for (int k = 5; k + 4 <= head.Length; k++)
                if (head[k] == (byte)'<' && Ascii.EqualsIgnoreCase(head.Slice(k, 4), "<svg"u8)) return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Surface DecodeSvg(byte[] bytes)
    {
        // SVG files are untrusted: never fetch anything they point at.
        Svg.SvgDocument.DisableDtdProcessing = true;
        Svg.SvgDocument.ResolveExternalXmlEntites = Svg.ExternalType.None;
        Svg.SvgDocument.ResolveExternalImages = Svg.ExternalType.None;
        Svg.SvgDocument.ResolveExternalElements = Svg.ExternalType.None;
        using var svg = new Svg.Skia.SKSvg();
        using var ms = new MemoryStream(bytes, writable: false);
        var picture = svg.Load(ms) ?? throw new InvalidDataException("could not decode image");
        var cull = picture.CullRect;
        double cw = Math.Ceiling(cull.Width), ch = Math.Ceiling(cull.Height);
        int w, h;
        if (!double.IsFinite(cw) || !double.IsFinite(ch) || cw < 1 || ch < 1)
        {
            w = 512;
            h = 512;
        }
        else if (cw > Limits.MaxDim || ch > Limits.MaxDim)
        {
            CheckSize((long)Math.Min(cw, long.MaxValue), (long)Math.Min(ch, long.MaxValue));
            return null!; // CheckSize always throws here
        }
        else
        {
            w = (int)cw;
            h = (int)ch;
        }
        CheckSize(w, h);
        var s = new Surface(w, h);
        using var sk = s.OpenCanvas();
        sk.Canvas.Translate(-cull.Left, -cull.Top);
        sk.Canvas.DrawPicture(picture);
        return s;
    }

    /* ---------- encoding ---------- */

    /// <summary>Opacity check that avoids nested Parallel.For when called from parallel layer encoders.</summary>
    internal static bool IsOpaqueForEncode(Surface s, bool parallel) =>
        s.IsOpaque(checkNow: true, parallel: parallel);

    /// <summary>Encode as PNG returning native SKData directly (avoids managed .ToArray() copy).</summary>
    internal static SKData EncodePngData(Surface s, bool fast = false, bool parallelOpaqueCheck = true)
    {
        bool opaque = IsOpaqueForEncode(s, parallelOpaqueCheck);
        var info = opaque
            ? new SKImageInfo(s.Width, s.Height, SKColorType.Bgra8888, SKAlphaType.Opaque)
            : s.Info;
        using var pm = new SKPixmap(info, (IntPtr)s.Ptr, s.Stride);
        var opts = fast
            ? new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1)
            : new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6);
        var data = pm.Encode(opts) ?? throw new IOException("PNG encoding failed");
        GC.KeepAlive(s);
        return data;
    }

    /// <param name="fast">Favour speed over size (projects, clipboard); otherwise favour size (exports).</param>
    public static byte[] EncodePng(Surface s, bool fast = false)
    {
        using var data = EncodePngData(s, fast);
        return data.AsSpan().ToArray();
    }

    /// <summary>Encode as "png", "jpg" or "webp" returning native SKData (stream directly to WriteAtomic).</summary>
    internal static SKData EncodeData(Surface s, string format, int quality)
    {
        quality = Math.Clamp(quality, 1, 100);
        switch (format)
        {
            case "png":
                return EncodePngData(s, fast: false);
            case "jpg":
            {
                var jpegOpts = new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore);
                if (s.IsOpaque(checkNow: true))
                {
                    // Already opaque: skip 48 MB flatten allocation and pass!
                    var info = new SKImageInfo(s.Width, s.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    using var pm = new SKPixmap(info, (IntPtr)s.Ptr, s.Stride);
                    var data = pm.Encode(jpegOpts) ?? throw new IOException("JPEG encoding failed");
                    GC.KeepAlive(s);
                    return data;
                }
                // JPEG has no transparency: flatten onto white with AVX2.
                var flat = new Surface(s.Width, s.Height, clear: false);
                int w = s.Width;
                bool avx2 = Avx2.IsSupported;
                Parallel.For(0, s.Height, y =>
                {
                    uint* src = s.Row(y), dst = flat.Row(y);
                    int x = 0;
                    if (avx2 && w >= 8)
                    {
                        var v255 = Vector256.Create(255u);
                        var alphaFF = Vector256.Create(0xFF000000u);
                        for (; x <= w - 8; x += 8)
                        {
                            var p = Vector256.Load(src + x);
                            if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(p, alphaFF), alphaFF).AsByte()) == -1)
                            {
                                Vector256.Store(p, dst + x);
                                continue;
                            }
                            // White is 0xFFFFFFFF: Px.Scale(0xFFFFFFFF, 255 - a) == ia | (ia<<8) | (ia<<16)!
                            var ia = Avx2.Subtract(v255, Avx2.ShiftRightLogical(p, 24));
                            var rgb = Avx2.Or(Avx2.Or(ia, Avx2.ShiftLeftLogical(ia, 8)), Avx2.ShiftLeftLogical(ia, 16));
                            Vector256.Store(Avx2.Or(Avx2.Add(p, rgb), alphaFF), dst + x);
                        }
                    }
                    for (; x < w; x++)
                    {
                        uint p = src[x], a = p >> 24;
                        if (a == 255) { dst[x] = p; continue; }
                        uint ia = 255 - a;
                        dst[x] = (p + (ia | (ia << 8) | (ia << 16))) | 0xFF000000u;
                    }
                });
                var fInfo = new SKImageInfo(flat.Width, flat.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using (var pm = new SKPixmap(fInfo, (IntPtr)flat.Ptr, flat.Stride))
                {
                    var data = pm.Encode(jpegOpts) ?? throw new IOException("JPEG encoding failed");
                    GC.KeepAlive(flat);
                    return data;
                }
            }
            case "webp":
            {
                bool opaque = s.IsOpaque(checkNow: true);
                var info = opaque
                    ? new SKImageInfo(s.Width, s.Height, SKColorType.Bgra8888, SKAlphaType.Opaque)
                    : s.Info;
                using var pm = new SKPixmap(info, (IntPtr)s.Ptr, s.Stride);
                var opts = quality >= 100
                    ? new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75)
                    : new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality);
                var data = pm.Encode(opts) ?? throw new IOException("WebP encoding failed");
                GC.KeepAlive(s);
                return data;
            }
            default:
                throw new ArgumentException($"Unknown format: {format}");
        }
    }

    /// <summary>Encode as "png", "jpg" or "webp". Quality is 1..100.</summary>
    public static byte[] Encode(Surface s, string format, int quality)
    {
        using var data = EncodeData(s, format, quality);
        return data.AsSpan().ToArray();
    }

    /// <summary>Stream native SKData directly to disk atomically (avoids managed LOH .ToArray() copy).</summary>
    public static void WriteAtomic(string path, SKData data) => WriteAtomic(path, data.AsSpan());

    /// <summary>Write a file via a temporary sibling so a failed save never destroys the existing file.</summary>
    public static void WriteAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        string tmp = path + ".tmp-" + Environment.ProcessId;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                fs.Write(bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }
}
