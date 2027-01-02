using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using DeskHub.Mobile;
using static DeskHub.Visuals;

namespace DeskHub.Clipboard;

// Reusable high-DPI zoom/pan image canvas supporting Alt + Mouse Wheel zoom around pointer,
// left-drag pan when zoomed, double-click reset, and crisp DrawingSurface rendering.
internal sealed class ClipboardImageZoomState : IDisposable
{
    const double MinZoom = 0.25;
    const double MaxZoom = 8.0;
    const double ZoomStep = 1.18;

    Bitmap? bitmap;
    double zoom = 1.0;
    double panX;
    double panY;
    int paintVersion;
    bool dragging;
    Point dragStart;
    double dragOriginPanX;
    double dragOriginPanY;
    Rect lastContentBox;
    readonly Ref<Element> surfaceRef = new();

    internal Bitmap? Bitmap => bitmap;
    internal double Zoom => zoom;
    internal string PercentText => $"{(int)Math.Round(zoom * 100)}%";

    internal void SetBitmap(Bitmap? next)
    {
        var old = bitmap;
        bitmap = next;
        zoom = 1.0;
        panX = 0;
        panY = 0;
        dragging = false;
        paintVersion++;
        old?.Dispose();
    }

    internal void ResetZoom()
    {
        zoom = 1.0;
        panX = 0;
        panY = 0;
        paintVersion++;
        Repaint();
    }

    internal void ZoomBy(double factor, Point? anchorLocal = null)
    {
        double prev = zoom;
        double next = Math.Clamp(prev * factor, MinZoom, MaxZoom);
        if (Math.Abs(next - prev) < 0.0005) return;

        if (anchorLocal is { } pt && lastContentBox.Width > 1 && lastContentBox.Height > 1)
        {
            double cx = lastContentBox.Width * 0.5;
            double cy = lastContentBox.Height * 0.5;
            double relX = pt.X - cx - panX;
            double relY = pt.Y - cy - panY;
            double ratio = next / prev;
            panX -= relX * (ratio - 1.0);
            panY -= relY * (ratio - 1.0);
        }

        zoom = next;
        ClampPan();
        paintVersion++;
        Repaint();
    }

    internal void ZoomIn() => ZoomBy(ZoomStep);
    internal void ZoomOut() => ZoomBy(1.0 / ZoomStep);

    void ClampPan()
    {
        if (bitmap == null || lastContentBox.Width <= 1 || lastContentBox.Height <= 1) return;
        double fit = Math.Min(lastContentBox.Width / bitmap.Width, lastContentBox.Height / bitmap.Height);
        double drawW = bitmap.Width * fit * zoom;
        double drawH = bitmap.Height * fit * zoom;
        double maxPanX = Math.Max(0, (drawW - lastContentBox.Width) * 0.5 + 80);
        double maxPanY = Math.Max(0, (drawH - lastContentBox.Height) * 0.5 + 80);
        if (zoom <= 1.01)
        {
            panX = 0;
            panY = 0;
            return;
        }
        panX = Math.Clamp(panX, -maxPanX, maxPanX);
        panY = Math.Clamp(panY, -maxPanY, maxPanY);
    }

    void Repaint()
    {
        if (surfaceRef.Current is DrawingSurfaceElement el)
            el.InvalidatePaint();
    }

    internal Div BuildCanvas(Action onUiChanged, double stageWidth, double stageHeight, string cssClass = "col grow clipZoomCanvas")
    {
        int sw = (int)Math.Max(200, Math.Round(stageWidth));
        int sh = (int)Math.Max(160, Math.Round(stageHeight));
        var surface = new DrawingSurface
        {
            Ref = surfaceRef,
            ClipToBounds = true,
            PaintVersion = paintVersion,
            Style = $"width:{sw}px;height:{sh}px;flex:1;min-width:0;min-height:0",
            Draw = ctx =>
            {
                var box = ctx.ContentBox;
                lastContentBox = box;
                var bmp = bitmap;
                if (bmp == null || bmp.IsDisposed || box.Width <= 1 || box.Height <= 1) return;

                double pad = 10;
                double availW = Math.Max(1, box.Width - pad * 2);
                double availH = Math.Max(1, box.Height - pad * 2);
                double fit = Math.Min(availW / bmp.Width, availH / bmp.Height);
                double drawW = bmp.Width * fit * zoom;
                double drawH = bmp.Height * fit * zoom;
                double left = box.Left + (box.Width - drawW) * 0.5 + panX;
                double top = box.Top + (box.Height - drawH) * 0.5 + panY;

                ctx.DrawingContext.Save();
                ctx.DrawingContext.ClipRect(box, false);
                ctx.DrawingContext.DrawImage(
                    bmp,
                    new Rect((float)left, (float)top, (float)drawW, (float)drawH),
                    zoom >= 3.0 ? ImageSampling.Nearest : ImageSampling.Linear,
                    1f);
                ctx.DrawingContext.Restore();
            }
        };

        var host = Box(cssClass, surface);
        host.OnWheel = e =>
        {
            if (bitmap == null || e.DeltaY == 0) return;
            bool altHeld = e.Modifiers.HasFlag(KeyModifiers.Alt) || UiSupport.IsAltPressed();
            if (!altHeld) return;
            e.PreventDefault();
            e.StopPropagation();
            var bounds = e.CurrentTarget?.GetBoundingClientRect() ?? lastContentBox;
            var local = new Point(e.Position.X - bounds.Left, e.Position.Y - bounds.Top);
            ZoomBy(e.DeltaY < 0 ? ZoomStep : 1.0 / ZoomStep, local);
            onUiChanged();
        };
        host.OnPointerDown = e =>
        {
            if (bitmap == null || e.Button != PointerButtons.Left) return;
            e.StopPropagation();
            dragging = true;
            dragStart = e.Position;
            dragOriginPanX = panX;
            dragOriginPanY = panY;
            e.CurrentTarget?.SetPointerCapture(e.PointerId);
        };
        host.OnPointerMove = e =>
        {
            if (!dragging) return;
            e.StopPropagation();
            panX = dragOriginPanX + (e.Position.X - dragStart.X);
            panY = dragOriginPanY + (e.Position.Y - dragStart.Y);
            ClampPan();
            paintVersion++;
            Repaint();
        };
        host.OnPointerUp = e =>
        {
            if (!dragging) return;
            dragging = false;
            try { e.CurrentTarget?.ReleasePointerCapture(e.PointerId); } catch { }
        };
        host.OnPointerCancel = _ => dragging = false;
        host.OnDoubleTap = e =>
        {
            e.StopPropagation();
            ResetZoom();
            onUiChanged();
        };
        return host;
    }

    internal static Bitmap? LoadHighResBitmap(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return null;
            var info = new FileInfo(fullPath);
            var (w, h) = ClipboardStore.TryReadPngDimensions(fullPath);
            if (info.Length <= 8 * 1024 * 1024 && w is > 0 and <= 2560 && h is > 0 and <= 2560)
            {
                return PngCodec.Decode(File.ReadAllBytes(fullPath));
            }
            var png = ThumbnailCache.GenerateFitPng(fullPath, 2560, 2560);
            return png != null ? PngCodec.Decode(png) : null;
        }
        catch { return null; }
    }

    internal static byte[]? LoadPngBytesForClipboard(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return null;
            var info = new FileInfo(fullPath);
            var (w, h) = ClipboardStore.TryReadPngDimensions(fullPath);
            if (w > 0 && h > 0 && info.Length <= ClipboardStore.MaxImageBytes)
            {
                return File.ReadAllBytes(fullPath);
            }
            return ThumbnailCache.GenerateFitPng(fullPath, 4096, 4096);
        }
        catch { return null; }
    }

    public void Dispose()
    {
        var old = bitmap;
        bitmap = null;
        old?.Dispose();
    }
}
