using AwAUI;
using AwAUI.UI;

namespace DeskHub;

// Refresh only the input waveform at 25 Hz.
internal sealed class Meter(Action<Span<float>> copyLevels) : Component
{
    internal Meter(BridgeHost voice) : this(voice.CopyLevels) { }
    readonly Ref<Element> surface = new();
    IDisposable? timer;
    readonly float[] levels = new float[64];
    protected override void OnMount() => Tick();
    protected override void OnUnmount() => timer?.Dispose();
    void Tick()
    {
        if (!IsMounted) return;
        copyLevels(levels);
        (surface.Current as DrawingSurfaceElement)?.InvalidatePaint();
        timer = HostWindow?.Host?.Root.Clock?.Schedule(TimeSpan.FromMilliseconds(40), Tick);
    }
    protected override Node Build() => new DrawingSurface { Ref = surface, Style = "width:100%;height:41px", Draw = Paint };
    void Paint(DrawingSurfacePaintContext ctx)
    {
        var b = ctx.ContentBox;
        var step = b.Width / 64;
        for (int i = 0; i < 64; i++)
        {
            var amp = levels[i];
            float height = b.Height * (.08f + amp * .92f);
            var r = new Rect(b.Left + i * step, b.Top + (b.Height - height) / 2, step * .55f, height);
            ctx.DrawingContext.FillRoundRect(new RoundRect(r, step * .27f), Color.FromRgb(28, 99, 251));
        }
    }
}
