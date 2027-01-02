using System.Text.Json;

namespace DeskHub.Sessions;

// Each window belongs to a provider, not to the host running a session.
internal readonly record struct Quota(byte? Codex5h = null, byte? CodexWeek = null,
    byte? Gemini5h = null, byte? GeminiWeek = null)
{
    internal string Text(int source)
    {
        var (shortTerm, week) = source == 0 ? (Codex5h, CodexWeek) : (Gemini5h, GeminiWeek);
        return string.Join("  ", new[] { shortTerm.HasValue ? $"5h {shortTerm}%" : null,
            week.HasValue ? $"周 {week}%" : null }.Where(x => x != null));
    }

    internal static byte? Remaining(double used, long time, long reset, int minutes, long now)
    {
        if (used is not (>= 0 and <= 100) || time <= 0 || time > now || reset <= now ||
            reset - time > minutes * 60L + 60) return null;
        return used == 100 ? (byte)0 : (byte)Math.Max(1, Math.Round(100 - used));
    }

    static void ReadOrca(string file, Action<int, long, double, long> record)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > 8 * 1024 * 1024) return;
        using var doc = JsonDocument.Parse(input);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var v) ||
            v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != 1 ||
            !root.TryGetProperty("series", out var series) || series.ValueKind != JsonValueKind.Object) return;

        foreach (var entry in series.EnumerateObject())
        {
            int i = entry.Name switch
            {
                "local|codex|default|session" or "local|codex|default|5h" => 0,
                "local|codex|default|weekly" => 1,
                "local|antigravity|default|gemini-5h" => 2,
                "local|antigravity|default|gemini-weekly" => 3,
                _ => -1
            };
            if (i < 0 || entry.Value.ValueKind != JsonValueKind.Object ||
                !entry.Value.TryGetProperty("windowMinutes", out var window) ||
                window.ValueKind != JsonValueKind.Number || !window.TryGetInt32(out int duration) ||
                duration != (i % 2 == 0 ? 300 : 10080) ||
                !entry.Value.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array ||
                points.GetArrayLength() == 0) continue;
            // Orca stores changes only. An unchanged reading is valid until its own reset.
            var p = points[points.GetArrayLength() - 1];
            if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 3 &&
                p[0].ValueKind == JsonValueKind.Number && p[0].TryGetInt64(out long timestamp) &&
                p[1].ValueKind == JsonValueKind.Number && p[1].TryGetDouble(out double used))
                record(i, timestamp, used, p[2].ValueKind == JsonValueKind.Number && p[2].TryGetInt64(out long reset) ? reset : 0);
        }
    }

    internal static Quota Read(string file, long now, IEnumerable<CodexTail> tails)
    {
        long[] latest = new long[4];
        byte?[] values = new byte?[4];
        void Record(int index, long time, double used, long reset)
        {
            if (time < latest[index] || time > now) return;
            latest[index] = time;
            values[index] = Remaining(used, time, reset, index % 2 == 0 ? 300 : 10080, now);
        }
        foreach (var tail in tails)
            foreach (var (minutes, point) in tail.Limits)
                Record(minutes == 300 ? 0 : 1, point.Time, point.Used, point.Reset);
        try { ReadOrca(file, Record); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new(values[0], values[1], values[2], values[3]);
    }
}
