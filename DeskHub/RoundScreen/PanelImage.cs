using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using DeskHub.Monitoring;
using DeskHub.Sessions;

namespace DeskHub;

internal sealed class PanelImage(bool verify) : IDisposable
{
    internal readonly PreviewWeather Weather = new(verify);
    const int Side = 480;
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int DrawPanel(int view, byte[] frames, int length, uint[] times, [Out] ushort[] pixels, int theme);

    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int ControlSize();
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int ControlDrag(byte[] state, int length, [In,Out] byte[] values,
        int startX, int startY, int x, int y, int captured);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern int ControlTap([In,Out] byte[] state, int length, [In,Out] byte[] values,
        int start, int x, int y, int connected, int clock, int gesture, int theme);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    internal static extern int HardwareView(int view, int gesture, int y, int theme);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern uint PickSession(uint key, byte[] summary, int size, byte[] directory, int length, int gesture, int x, int y, int theme);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    internal static extern int Touch(int page, int x, int y, int endX, int endY, uint elapsed, int theme = 0);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    static extern void Transition(ushort[] from, ushort[] to, [Out] ushort[] output, int direction, uint elapsed);

    readonly byte[] controls = new byte[ControlSize()];
    int menu;
    internal PanelSettings? DragLevel(PanelSettings current, int startX, int startY, int x, int y, bool captured)
    {
        if (menu != Preview.Menu) return null;
        var bytes = current.Encode();
        return ControlDrag(controls, controls.Length, bytes, startX, startY, x, y, captured ? 1 : 0) != 0
            ? PanelSettings.Decode(bytes) : null;
    }
    internal void ResetMenu() => menu = 0;
    internal (int View, int Action, PanelSettings Values) Control(int view, PanelSettings settings, bool connected, bool clock, int x = -1, int y = -1, int gesture = 0)
    {
        var bytes = settings.Encode();
        int result = ControlTap(controls, controls.Length, bytes, view == menu ? 0 : view, x, y, connected ? 1 : 0, clock ? 1 : 0, gesture, Theme);
        if (result < 0) throw new InvalidDataException("Invalid panel settings");
        menu = result / 10;
        return (menu, result % 10, PanelSettings.Decode(bytes)!);
    }

    readonly ushort[] before = new ushort[Side * Side], mixed = new ushort[Side * Side];
    long started;
    int direction;
    internal void Slide(int gesture)
    {
        // A quick second swipe starts where the previous frame actually was.
        (Sliding ? mixed : pixels).CopyTo(before, 0);
        if (!Sliding) before.CopyTo(mixed, 0);
        started = Environment.TickCount64;
        direction = gesture;
    }
    internal void StopSlide()
    {
        if (!Sliding) return;
        direction = 0;
        cached = null;
    }
    const int SlideMs = 260;
    bool Sliding => direction != 0;
    internal bool NeedsFrame => Sliding && Environment.TickCount64 - started < SlideMs;

    ushort titleId;
    string? titleText;
    byte[] titleFrame = [];
    internal uint Card;
    internal void NavigateSession(ScreenSummary summary, int gesture, int x, int y)
    {
        var data = ScreenSummary.WithQuota(summary.Snapshot, summary.Quota);
        Card = PickSession(Card, data, data.Length, summary.Details, summary.Details.Length, gesture, x, y, Theme);
    }
    byte[] WithTitle(ScreenSummary summary, byte[] data, ushort id, string title)
    {
        if (titleId != id || titleText != title)
        {
            titleId = id;
            titleText = title;
            titleFrame = ScreenTitle.Render(id, title);
        }
        var directory = summary.Details.ToArray();
        directory[5] |= 128;
        return [.. data, .. directory, .. titleFrame];
    }
    byte[] Details(ScreenSummary summary, byte[] data, bool titles)
    {
        var directory = summary.Details;
        Card = PickSession(Card, data, data.Length, directory, directory.Length, 0, 0, 0, Theme);
        if (Card == 0) return data;
        ushort selected = (ushort)Card;
        if (titles && summary.Titles.TryGetValue(selected, out string? title))
            return WithTitle(summary, data, selected, title);
        return [.. data, .. directory];
    }

    readonly ushort[] pixels = new ushort[Side * Side];
    internal int Theme { get; private set; }
    internal static bool VisiblePixel(int x, int y, int theme)
    {
        int radius = theme == 3 ? Side : 138;
        int dx = Math.Max(0, Math.Abs(2*x - 479) - (Side-radius));
        int dy = Math.Max(0, Math.Abs(2*y - 479) - (Side-radius));
        return dx*dx + dy*dy < radius*radius;
    }

    // Rounded RGB565 channel lookup tables (compact L1-resident arrays; preserves PanelImage BGRA channel order).
    static readonly float[] lutB = Enumerable.Range(0, 32).Select(v => (float)((v * 255 + 15) / 31)).ToArray();
    static readonly float[] lutG = Enumerable.Range(0, 64).Select(v => (float)((v * 255 + 31) / 63)).ToArray();
    static readonly float[] lutR = Enumerable.Range(0, 32).Select(v => (float)((v * 255 + 15) / 31)).ToArray();
    static readonly uint[] colors = Enumerable.Range(0, 65536).Select(c =>
        (uint)(((c >> 11) * 255 + 15) / 31 | (((c >> 5) & 63) * 255 + 31) / 63 << 8 | ((c & 31) * 255 + 15) / 31 << 16)).ToArray();

    // Cached Lanczos-3 separable tap tables, scratch buffers, and 4x4 supersampled AA bezel mask per physical target size.
    int tapSize;
    int[] tapStarts = [];
    float[][] tapWeights = [];
    float[] tmpB = [], tmpG = [], tmpR = [];
    float[] outB = [], outG = [], outR = [];
    uint[] dstBgra = [];
    byte[] alphaMask = [];
    int maskSize, maskTheme = -1;

    byte[] previous = [];
    long previousTime;
    int previousView = -2;
    Bitmap? cached;
    int cachedSize;
    bool frameDirty = true;
    long dictationStart;
    long AudioTick(int view) => view == Preview.Dictating
        ? verify ? 87 : (Environment.TickCount64 - dictationStart) / 50
        : verify ? 17 : Environment.TickCount64 / 50;

    static double Lanczos3(double x)
    {
        double ax = Math.Abs(x);
        if (ax < 1e-8) return 1.0;
        if (ax >= 3.0) return 0.0;
        double px = Math.PI * ax;
        double px3 = px / 3.0;
        return (Math.Sin(px) / px) * (Math.Sin(px3) / px3);
    }

    void EnsureResampler(int target)
    {
        if (tapSize == target) return;
        tapSize = target;
        dstBgra = new uint[target * target];
        if (target >= Side)
        {
            tapStarts = [];
            tapWeights = [];
            tmpB = tmpG = tmpR = [];
            outB = outG = outR = [];
            return;
        }
        double scale = (double)Side / target;
        double support = 3.0 * scale;
        tapStarts = new int[target];
        tapWeights = new float[target][];
        for (int d = 0; d < target; d++)
        {
            double center = (d + 0.5) * scale - 0.5;
            int left = Math.Max(0, (int)Math.Ceiling(center - support));
            int right = Math.Min(Side - 1, (int)Math.Floor(center + support));
            int count = Math.Max(1, right - left + 1);
            var w = new float[count];
            double sum = 0;
            for (int i = 0; i < count; i++)
            {
                double v = Lanczos3((left + i - center) / scale);
                w[i] = (float)v;
                sum += v;
            }
            float inv = sum > 1e-9 ? (float)(1.0 / sum) : 1f;
            for (int i = 0; i < count; i++) w[i] *= inv;
            tapStarts[d] = left;
            tapWeights[d] = w;
        }
        tmpB = new float[Side * target];
        tmpG = new float[Side * target];
        tmpR = new float[Side * target];
        outB = new float[target * target];
        outG = new float[target * target];
        outR = new float[target * target];
    }

    void EnsureAlphaMask(int target, int theme)
    {
        if (maskSize == target && maskTheme == theme && alphaMask.Length == target * target) return;
        maskSize = target;
        maskTheme = theme;
        alphaMask = new byte[target * target];
        double radius = theme == 3 ? Side : 138.0;
        double r2 = radius * radius;
        double straight = Side - radius;
        double invDst = (double)Side / target;
        for (int y = 0; y < target; y++)
        {
            int row = y * target;
            for (int x = 0; x < target; x++)
            {
                // Fast interior/exterior test before 4x4 supersampling along the rounded border.
                double cx = (x + 0.5) * invDst;
                double cy = (y + 0.5) * invDst;
                double cdx = Math.Max(0.0, Math.Abs(2.0 * cx - Side) - straight);
                double cdy = Math.Max(0.0, Math.Abs(2.0 * cy - Side) - straight);
                double cd = Math.Sqrt(cdx * cdx + cdy * cdy);
                double margin = 2.0 * invDst + 1.5;
                if (cd <= radius - margin) { alphaMask[row + x] = 255; continue; }
                if (cd >= radius + margin) { alphaMask[row + x] = 0; continue; }

                int inside = 0;
                for (int sy = 0; sy < 4; sy++)
                {
                    double v = (y + (sy + 0.5) * 0.25) * invDst;
                    double dy = Math.Max(0.0, Math.Abs(2.0 * v - Side) - straight);
                    double dy2 = dy * dy;
                    for (int sx = 0; sx < 4; sx++)
                    {
                        double u = (x + (sx + 0.5) * 0.25) * invDst;
                        double dx = Math.Max(0.0, Math.Abs(2.0 * u - Side) - straight);
                        if (dx * dx + dy2 < r2) inside++;
                    }
                }
                alphaMask[row + x] = (byte)((inside * 255 + 8) / 16);
            }
        }
    }

    static uint PackBgra(float b, float g, float r, byte a)
    {
        uint ub = (uint)Math.Clamp((int)(b + 0.5f), 0, 255);
        uint ug = (uint)Math.Clamp((int)(g + 0.5f), 0, 255);
        uint ur = (uint)Math.Clamp((int)(r + 0.5f), 0, 255);
        return ub | (ug << 8) | (ur << 16) | ((uint)a << 24);
    }

    public void Render(int view, ScreenSummary summary, Reading[] history, bool connected,
        PanelSettings settings, bool clockReady, bool titles, byte battery, int theme)
    {
        if (theme != Theme) { Theme = theme; StopSlide(); frameDirty = true; }
        if (view < 0) StopSlide();
        bool clock = view is Preview.Clock or Preview.Hourly or Preview.Forecast;
        bool monitor = view is 0 or 1 or 2 or 4 or 5;
        if (view == Preview.Dictating && previousView != view) dictationStart = Environment.TickCount64;
        long last = view is Preview.Listening or Preview.Dictating ? AudioTick(view)
            : clock ? DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            : monitor && history.Length > 0 ? history[^1].Time.Ticks : 0;
        if (view is >= Preview.Settings and <= Preview.Schedule) Control(view, settings, connected, clockReady);
        else if (view >= 0) ResetMenu();
        byte[] data = view switch
        {
            -1 when summary.HasPrompts => summary.NoticeFrame(titles),
            -1 or 3 => ScreenSummary.WithQuota(view == -1 ? summary.Update : summary.Snapshot, summary.Quota),
            Preview.Clock or Preview.Hourly or Preview.Forecast => Weather.Current((uint)last),
            Preview.Settings or Preview.Menu or Preview.Schedule => controls,
            Preview.Voice or Preview.Dictating => [(byte)settings.Wave],
            _ => [0]
        };
        // Include power in the image cache key, not in the device settings.
        if (view is Preview.Clock or Preview.Settings) data = [.. data, battery];
        if (view == -1 && titles && summary.NoticeId != 0 && summary.Titles.TryGetValue(summary.NoticeId, out var title))
            data = WithTitle(summary, summary.NoticeFrame(), summary.NoticeId, title);
        if (view == 3 && Card != 0)
        {
            data = Details(summary, data, titles);
            if (Card != 0) { view = 12; last = Card; }
        }
        if (view == previousView && previousTime == last && cached != null && !frameDirty && (monitor || previous.AsSpan().SequenceEqual(data)))
            return;

        uint[] times = [clock || view is 12 or Preview.Listening or Preview.Dictating ? (uint)last : 0];
        if (monitor)
        {
            Reading[] samples = history.Length == 0 ? [new()] : history.TakeLast(256).ToArray();
            data = new byte[samples.Length * MonitorFrame.Size];
            times = new uint[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                MonitorFrame.Encode(samples[i]).CopyTo(data, i * MonitorFrame.Size);
                times[i] = unchecked((uint)(samples[i].Time.Ticks / TimeSpan.TicksPerMillisecond));
            }
        }
        if (DrawPanel(view, data, data.Length, times, pixels, Theme) != 1) throw new InvalidDataException("Invalid display frame");
        previous = clock || view >= Preview.Settings ? data.ToArray() : data;
        previousTime = last;
        previousView = view;
        frameDirty = true;
    }

    internal Bitmap Frame(int targetPx = Side)
    {
        int target = Math.Clamp(targetPx, 64, Side);
        // Redraw only the dial between UI updates. Leave a slide's source frozen.
        if (previousView is Preview.Listening or Preview.Dictating && !Sliding)
        {
            long tick = AudioTick(previousView);
            if (previousTime != tick)
            {
                if (DrawPanel(previousView, previous, previous.Length, [(uint)tick], pixels, Theme) != 1)
                    throw new InvalidDataException("Invalid listening frame");
                previousTime = tick;
                frameDirty = true;
            }
        }
        if (!Sliding && !frameDirty && cached != null && !cached.IsDisposed && cachedSize == target) return cached;
        var output = pixels;
        if (Sliding)
        {
            var elapsed = Environment.TickCount64 - started;
            if (verify || elapsed >= SlideMs) direction = 0;
            else
            {
                Transition(before, pixels, mixed, direction, (uint)elapsed);
                output = mixed;
            }
        }

        EnsureResampler(target);
        EnsureAlphaMask(target, Theme);

        if (target >= Side)
        {
            for (int i = 0; i < Side * Side; i++)
                dstBgra[i] = ((uint)alphaMask[i] << 24) | colors[output[i]];
        }
        else
        {
            // Horizontal Lanczos-3 pass: Side x target
            for (int y = 0; y < Side; y++)
            {
                int srcRow = y * Side;
                int dstRow = y * target;
                for (int x = 0; x < target; x++)
                {
                    int left = tapStarts[x];
                    var w = tapWeights[x];
                    float sb = 0, sg = 0, sr = 0;
                    for (int i = 0; i < w.Length; i++)
                    {
                        ushort p = output[srcRow + left + i];
                        float wi = w[i];
                        sb += lutB[p >> 11] * wi;
                        sg += lutG[(p >> 5) & 63] * wi;
                        sr += lutR[p & 31] * wi;
                    }
                    tmpB[dstRow + x] = sb;
                    tmpG[dstRow + x] = sg;
                    tmpR[dstRow + x] = sr;
                }
            }

            // Vertical Lanczos-3 pass: target x target
            for (int y = 0; y < target; y++)
            {
                int top = tapStarts[y];
                var w = tapWeights[y];
                int dstRow = y * target;
                for (int x = 0; x < target; x++)
                {
                    float sb = 0, sg = 0, sr = 0;
                    for (int i = 0; i < w.Length; i++)
                    {
                        int idx = (top + i) * target + x;
                        float wi = w[i];
                        sb += tmpB[idx] * wi;
                        sg += tmpG[idx] * wi;
                        sr += tmpR[idx] * wi;
                    }
                    outB[dstRow + x] = Math.Clamp(sb, 0f, 255f);
                    outG[dstRow + x] = Math.Clamp(sg, 0f, 255f);
                    outR[dstRow + x] = Math.Clamp(sr, 0f, 255f);
                }
            }

            // Gentle overshoot-clamped unsharp pass on resting frames restores crispness to 1-2px CJK strokes
            // without introducing bright ringing halos around dark-mode waveforms or icons.
            float sharpen = Sliding ? 0f : target <= 380 ? 0.30f : 0.18f;
            for (int y = 0; y < target; y++)
            {
                int row = y * target;
                bool innerY = sharpen > 0f && y > 0 && y < target - 1;
                for (int x = 0; x < target; x++)
                {
                    int idx = row + x;
                    float b = outB[idx], g = outG[idx], r = outR[idx];
                    if (innerY && x > 0 && x < target - 1)
                    {
                        float blurB = (b * 4f + outB[idx - 1] + outB[idx + 1] + outB[idx - target] + outB[idx + target]) * 0.125f;
                        float blurG = (g * 4f + outG[idx - 1] + outG[idx + 1] + outG[idx - target] + outG[idx + target]) * 0.125f;
                        float blurR = (r * 4f + outR[idx - 1] + outR[idx + 1] + outR[idx - target] + outR[idx + target]) * 0.125f;
                        b += Math.Clamp((b - blurB) * sharpen, -28f, 28f);
                        g += Math.Clamp((g - blurG) * sharpen, -28f, 28f);
                        r += Math.Clamp((r - blurR) * sharpen, -28f, 28f);
                    }
                    dstBgra[idx] = PackBgra(b, g, r, alphaMask[idx]);
                }
            }
        }

        cachedSize = target;
        frameDirty = false;
        var srcBytes = MemoryMarshal.AsBytes(dstBgra.AsSpan());
        if (cached != null && !cached.IsDisposed && cached.Width == target && cached.Height == target)
        {
            // Bitmap created via FromRgbaUnpremultiplied(..., PixelFormat.Bgra8888) stores premultiplied BGRA.
            // Convert in-place from unpremultiplied RGBA (dstBgra byte order: R, G, B, A) without reallocating native memory.
            int rowBytes = target * 4;
            for (int y = 0; y < target; y++)
            {
                var srcRow = srcBytes.Slice(y * rowBytes, rowBytes);
                var dstRow = cached.GetRow(y);
                for (int o = 0; o < rowBytes; o += 4)
                {
                    byte a = srcRow[o + 3];
                    if (a == 255)
                    {
                        dstRow[o] = srcRow[o + 2];     // B
                        dstRow[o + 1] = srcRow[o + 1]; // G
                        dstRow[o + 2] = srcRow[o];     // R
                        dstRow[o + 3] = 255;           // A
                    }
                    else if (a == 0)
                    {
                        dstRow[o] = 0;
                        dstRow[o + 1] = 0;
                        dstRow[o + 2] = 0;
                        dstRow[o + 3] = 0;
                    }
                    else
                    {
                        dstRow[o] = (byte)((srcRow[o + 2] * a + 127) / 255);
                        dstRow[o + 1] = (byte)((srcRow[o + 1] * a + 127) / 255);
                        dstRow[o + 2] = (byte)((srcRow[o] * a + 127) / 255);
                        dstRow[o + 3] = a;
                    }
                }
            }
            cached.Invalidate();
            return cached;
        }
        cached?.Dispose();
        return cached = Bitmap.FromRgbaUnpremultiplied(
            srcBytes, new PixelSize(target, target), PixelFormat.Bgra8888);
    }

    public void Dispose()
    {
        cached?.Dispose();
        cached = null;
        cachedSize = 0;
        frameDirty = true;
    }
}
