namespace DeskHub.Sessions;

// Summary and anonymous per-session snapshot have independent subscriptions.
internal sealed class ScreenSummary
{
    internal static readonly string[] States = ["离线", "空闲", "已完成", "已中断", "失败", "未更新", "未知", "本轮结束"];
    internal static byte[] Empty()
    {
        byte[] frame = new byte[7 + 4 * SessionMonitor.Names.Length];
        frame[0] = 3;
        frame[4] = (byte)(frame.Length - 5);
        frame[5] = 2;
        return frame;
    }
    internal static byte[] Legacy(byte[] frame)
    {
        var old = frame[..19];
        old[4] = 14;
        old[5] = 1;
        return old;
    }
    internal Quota Quota { get; }
    internal static byte[] WithQuota(byte[] frame, Quota quota)
    {
        byte[] result = [.. frame, quota.Codex5h ?? 255, quota.CodexWeek ?? 255,
            quota.Gemini5h ?? 255, quota.GeminiWeek ?? 255];
        result[4] = 26;
        result[5] = 3;
        return result;
    }
    internal byte[] Snapshot { get; } = Empty();
    internal byte[] Details { get; }
    internal Dictionary<ushort, string> Titles { get; }
    internal byte[] Update { get; }
    internal ushort NoticeId { get; }
    readonly byte[]? promptUpdate;
    internal bool HasPrompts => promptUpdate != null;
    // Only v5 clients understand input requests. Older versions always see
    // the waiting counts in Update, with completion counters kept separate.
    internal byte[] NoticeFrame(bool titles = true)
    {
        var frame = WithQuota(promptUpdate ?? Update, Quota);
        ushort id = titles ? NoticeId : (ushort)0;
        if (!HasPrompts && id == 0) return frame;
        frame[4] = 28;
        frame[5] = HasPrompts ? (byte)5 : (byte)4;
        return [.. frame, (byte)(id >> 8), (byte)id];
    }
    internal long Until { get; }
    internal int Finished { get; }
    internal ScreenSummary(SessionMonitor monitor, Session[] alerts)
    {
        Quota = monitor.Quota;
        Details = monitor.Directory.Encode(monitor);
        Titles = monitor.Rows.Take(ScreenSessions.Capacity)
            .ToDictionary(monitor.Directory.Number, s => s.Title);
        Snapshot[6] = (byte)monitor.Unread;
        for (int i = 0; i < SessionMonitor.Names.Length; i++)
        {
            var rows = monitor.Rows.Where(s => s.Source == SessionMonitor.Names[i]).ToArray();
            int offset = 7 + 4 * i;
            string status = monitor.Health.ElementAtOrDefault(i) != "已连接" ? "离线" :
                rows.FirstOrDefault()?.State ?? Session.Idle;
            int code = Array.IndexOf(States, status == "久未更新" ? "未更新" : status);
            Snapshot[offset] = (byte)(code < 0 ? 6 : code);
            Snapshot[offset + 1] = (byte)Math.Min(255, rows.Count(s => s.State == Session.Running));
            Snapshot[offset + 2] = (byte)Math.Min(255, rows.Count(s => s.State == Session.Waiting));
        }
        Update = Snapshot;
        if (alerts.Length == 0) return;
        Update = (byte[])Snapshot.Clone();
        var requests = alerts.Where(s => s.State == Session.Waiting).ToArray();
        if (requests.Length > 0) promptUpdate = (byte[])Snapshot.Clone();
        for (int i = 0; i < SessionMonitor.Names.Length; i++)
        {
            int offset = 10 + 4 * i;
            int waiting = requests.Count(s => s.Source == SessionMonitor.Names[i]);
            if (promptUpdate != null) promptUpdate[offset] = (byte)Math.Min(255, waiting);
            Update[offset] = (byte)Math.Min(255, alerts.Count(s => s.Source == SessionMonitor.Names[i]) - waiting);
        }
        Finished = alerts.Length - requests.Length;
        var visible = HasPrompts ? requests : alerts;
        if (visible.Length == 1) NoticeId = monitor.Directory.Number(visible[0]);
        Until = Environment.TickCount64 + 8000;
    }
}
