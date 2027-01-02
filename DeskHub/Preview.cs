namespace DeskHub;

internal sealed class Preview
{

    internal static readonly string[] Metrics = ["CPU", "GPU", "内存"];
    // Keep the Reading.Value indices stable across cards, charts and the preview.
    internal static readonly int[] MetricOrder = [0, 2, 1];
    internal const int Clock = 6, Forecast = 7, Voice = 8, Settings = 9, Menu = 10, Schedule = 11, Assistant = 13, Listening = 14, Dictating = 15, Hourly = 16;
    internal static readonly string[] Colors = ["#1768ff", "#9156ff", "#00baa9"];
    internal int DeviceMetric = Clock;
    internal bool Capturing;
    internal void Cancel() { Capturing = false; }
}
