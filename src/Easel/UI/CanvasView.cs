using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Easel.UI;

/// <summary>
/// The document viewport: a bitmap with exactly one pixel per device pixel that the editor
/// renders each frame (image, selection outline, tool overlays). WPF only presents it.
/// </summary>
public sealed unsafe class CanvasView : FrameworkElement
{
    public delegate void PaintHandler(uint* frame, int stride, int width, int height);
    public delegate void PaintDirtyHandler(uint* frame, int stride, int width, int height, Action<Int32Rect> addDirty);

    private WriteableBitmap? _bmp;

    /// <summary>Device pixels per WPF unit on the current monitor.</summary>
    public double Scale { get; private set; } = 1;
    public int PixelWidth { get; private set; } = 1;
    public int PixelHeight { get; private set; } = 1;
    /// <summary>Incremented whenever the backing WriteableBitmap is reallocated.</summary>
    public int BitmapVersion { get; private set; }

    /// <summary>Fills the frame. Called on the UI thread from <see cref="RenderFrame"/>.</summary>
    public PaintHandler? Paint;
    /// <summary>Optional dirty-rect-aware paint callback; skips AddDirtyRect when nothing changed.</summary>
    public PaintDirtyHandler? PaintDirty;
    public event Action? PixelSizeChanged;

    public CanvasView()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        Loaded += (_, _) => { Scale = VisualTreeHelper.GetDpi(this).DpiScaleX; Ensure(); };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        Scale = newDpi.DpiScaleX;
        Ensure();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Ensure();
    }

    private void Ensure()
    {
        int w = Math.Max(1, (int)Math.Round(ActualWidth * Scale)), h = Math.Max(1, (int)Math.Round(ActualHeight * Scale));
        if (_bmp != null && w == PixelWidth && h == PixelHeight && Math.Abs(_bmp.DpiX - 96 * Scale) < 0.01) return;
        PixelWidth = w;
        PixelHeight = h;
        _bmp = new WriteableBitmap(w, h, 96 * Scale, 96 * Scale, PixelFormats.Bgr32, null);
        BitmapVersion++;
        InvalidateVisual();
        PixelSizeChanged?.Invoke();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_bmp == null)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            return;
        }
        dc.DrawImage(_bmp, new Rect(0, 0, PixelWidth / Scale, PixelHeight / Scale));
    }

    /// <summary>Draw one frame into the bitmap and hand only dirty rects to the compositor.</summary>
    public void RenderFrame()
    {
        if (_bmp == null || (PaintDirty == null && Paint == null)) return;
        _bmp.Lock();
        try
        {
            if (PaintDirty != null)
            {
                int pw = PixelWidth, ph = PixelHeight;
                PaintDirty((uint*)_bmp.BackBuffer, _bmp.BackBufferStride / 4, pw, ph, r =>
                {
                    int x0 = Math.Max(0, r.X), y0 = Math.Max(0, r.Y);
                    int x1 = Math.Min(pw, r.X + r.Width), y1 = Math.Min(ph, r.Y + r.Height);
                    if (x1 > x0 && y1 > y0) _bmp.AddDirtyRect(new Int32Rect(x0, y0, x1 - x0, y1 - y0));
                });
            }
            else
            {
                Paint!((uint*)_bmp.BackBuffer, _bmp.BackBufferStride / 4, PixelWidth, PixelHeight);
                _bmp.AddDirtyRect(new Int32Rect(0, 0, PixelWidth, PixelHeight));
            }
        }
        finally { _bmp.Unlock(); }
    }
}

internal static partial class Native
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    /// <summary>Ask Windows for a dark title bar to match the rest of the window.</summary>
    public static void DarkTitleBar(Window w)
    {
        void Apply()
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int on = 1;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (19 on early Windows 10 builds).
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
            // 35 = DWMWA_CAPTION_COLOR (Windows 11): match the menu bar.
            int color = 0x00312D2B; // COLORREF 0x00BBGGRR of #2b2d31
            DwmSetWindowAttribute(hwnd, 35, ref color, sizeof(int));
        }
        if (new WindowInteropHelper(w).Handle != IntPtr.Zero) Apply();
        else w.SourceInitialized += (_, _) => Apply();
    }
}
