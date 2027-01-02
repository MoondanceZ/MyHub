namespace DeskHub.Sessions;

internal sealed record Session(string Source, string Key, string Title, string State, long Time, string Turn, string Provider = "",
    string RequestId = "", long RequestedAt = 0, int Questions = 0, string Activity = "", string NativeId = "",
    string Project = "", string Model = "")
{
    internal const string Running = "运行中", Waiting = "待确认", Complete = "已完成", Idle = "空闲",
        Stopped = "已中断", Failed = "失败", Unknown = "未知", Ended = "本轮结束";
    internal bool Active => State is Running or Waiting;
    internal bool CanReply => (Source == "Orca" && NativeId.Length > 0) ||
        (Source == "Codex" && Key.StartsWith("codex/", StringComparison.Ordinal) && Key.Length > 6) ||
        (Source == "Antigravity" && Key.StartsWith("antigravity/", StringComparison.Ordinal) && Key.Length > 12);
    internal string Label => Provider == "" ? Source : $"{Source} · {Provider}";
    internal string Clock => Time > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(Time).LocalDateTime.ToString("MM/dd HH:mm") : "—";
}
