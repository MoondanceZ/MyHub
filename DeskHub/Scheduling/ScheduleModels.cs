using System.Text.Json.Serialization;

namespace DeskHub.Scheduling;

internal enum TriggerKind
{
    Once = 0,
    Countdown = 1,
    Daily = 2,
    Weekdays = 3,
    Interval = 4
}

internal enum ActionKind
{
    Reminder = 0,
    PcControl = 1,
    LaunchAppOrScript = 2,
    AiBrief = 3
}

internal enum PcControlKind
{
    LockScreen = 0,
    TurnOffDisplay = 1,
    SetMute = 2,
    SetVolume = 3
}

internal enum AiBriefProvider
{
    Assistant = 0,
    CustomApi = 1,
    CodexCli = 2,
    AgyCli = 3
}

internal static class RunStatus
{
    internal const string Running = "running";
    internal const string Succeeded = "succeeded";
    internal const string Failed = "failed";
    internal const string Skipped = "skipped";
    internal const string Interrupted = "interrupted";
    internal const string Expired = "expired";
    internal const string Cancelled = "cancelled";

    internal static string Label(string status) => status switch
    {
        Running => "执行中",
        Succeeded => "成功",
        Failed => "失败",
        Skipped => "已跳过",
        Interrupted => "已中断",
        Expired => "已过期",
        Cancelled => "已取消",
        _ => "未知"
    };
}

internal sealed class ScheduleTrigger
{
    public TriggerKind Kind { get; set; } = TriggerKind.Daily;

    // Calendar date for Once (local yyyy-MM-dd)
    public string OnceDate { get; set; } = "";

    // Calendar time for Once / Daily / Weekdays (local HH:mm)
    public string TimeOfDay { get; set; } = "09:00";

    // Countdown duration in minutes and resolved absolute expiry UTC unix ms
    public int CountdownMinutes { get; set; } = 30;
    public long? ExpiresAtUtc { get; set; }

    // Weekdays (ISO: 1=Mon .. 7=Sun). Used by Weekdays and Interval.
    public int[] DaysOfWeek { get; set; } = [1, 2, 3, 4, 5];

    // Same-day window [WindowStart, WindowEnd) for Interval (local HH:mm)
    public string WindowStart { get; set; } = "09:00";
    public string WindowEnd { get; set; } = "18:00";
    public int IntervalMinutes { get; set; } = 45;

    internal bool IsRepeating => Kind is TriggerKind.Daily or TriggerKind.Weekdays or TriggerKind.Interval;

    internal ScheduleTrigger Clone() => new()
    {
        Kind = Kind,
        OnceDate = OnceDate,
        TimeOfDay = TimeOfDay,
        CountdownMinutes = CountdownMinutes,
        ExpiresAtUtc = ExpiresAtUtc,
        DaysOfWeek = DaysOfWeek is { Length: > 0 } ? [.. DaysOfWeek] : [],
        WindowStart = WindowStart,
        WindowEnd = WindowEnd,
        IntervalMinutes = IntervalMinutes
    };
}

internal sealed class ScheduleAction
{
    public ActionKind Kind { get; set; } = ActionKind.Reminder;

    // Reminder
    public string ReminderTitle { get; set; } = "";
    public string ReminderBody { get; set; } = "";

    // PC Control
    public PcControlKind PcCommand { get; set; } = PcControlKind.LockScreen;
    public int VolumePercent { get; set; } = 30;

    // Launch App / Script
    public string ExecutablePath { get; set; } = "";
    public string[] Arguments { get; set; } = [];
    public string WorkingDirectory { get; set; } = "";
    public bool WaitForExit { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 120;

    // AI Orchestration (Workflow: Sources -> AI Engine + Prompt -> Delivery)
    // WorkflowVersion == 0 represents legacy "AI Session Brief" tasks (auto-treated as UseSessionSource = true).
    public int WorkflowVersion { get; set; }
    public AiBriefProvider AiProvider { get; set; } = AiBriefProvider.CustomApi;
    public string AiApiMode { get; set; } = "auto"; // auto | chat_completions | responses
    public string AiEndpoint { get; set; } = "";
    public string AiModel { get; set; } = "";
    public string AiSecretRef { get; set; } = "";
    public string AiCliPath { get; set; } = "";

    // Stage 1: Data Sources
    public bool UseSessionSource { get; set; }
    public bool IncludeTitles { get; set; }
    public bool UseGitSource { get; set; }
    public string[] GitRepoPaths { get; set; } = [];
    public string GitRange { get; set; } = "today"; // today | 24h | week | 7d
    public bool GitFetchBeforeLog { get; set; } = true;
    public bool GitAllBranches { get; set; } = true;
    public bool GitIncludeDiffStat { get; set; } = true;
    public bool UseCommandSource { get; set; }
    public string SourceCommandPath { get; set; } = "";
    public bool SkipIfNoSourceData { get; set; } = true;

    // Stage 2: Prompt
    public string CustomPrompt { get; set; } = "";
    public string ProfileRef { get; set; } = "assistant.default";

    // Stage 3: Delivery (Feishu + Markdown export)
    public bool PushToFeishu { get; set; }
    public string FeishuMode { get; set; } = "webhook"; // webhook | app
    public string FeishuTitle { get; set; } = "";
    public string FeishuWebhookSecretRef { get; set; } = "";
    public string FeishuSignSecretRef { get; set; } = "";
    public string FeishuAppId { get; set; } = "";
    public string FeishuAppSecretRef { get; set; } = "";
    public string FeishuReceiveIdType { get; set; } = "chat_id"; // chat_id | open_id
    public string FeishuReceiveId { get; set; } = "";
    public bool SaveToMarkdown { get; set; }
    public string OutputDirectory { get; set; } = "";

    internal bool EffectiveUseSessionSource => WorkflowVersion == 0 ? true : UseSessionSource;

    internal ScheduleAction Clone() => new()
    {
        Kind = Kind,
        ReminderTitle = ReminderTitle,
        ReminderBody = ReminderBody,
        PcCommand = PcCommand,
        VolumePercent = VolumePercent,
        ExecutablePath = ExecutablePath,
        Arguments = Arguments is { Length: > 0 } ? [.. Arguments] : [],
        WorkingDirectory = WorkingDirectory,
        WaitForExit = WaitForExit,
        TimeoutSeconds = TimeoutSeconds,
        WorkflowVersion = WorkflowVersion,
        AiProvider = AiProvider,
        AiApiMode = AiApiMode,
        AiEndpoint = AiEndpoint,
        AiModel = AiModel,
        AiSecretRef = AiSecretRef,
        AiCliPath = AiCliPath,
        UseSessionSource = UseSessionSource,
        IncludeTitles = IncludeTitles,
        UseGitSource = UseGitSource,
        GitRepoPaths = GitRepoPaths is { Length: > 0 } ? [.. GitRepoPaths] : [],
        GitRange = GitRange,
        GitFetchBeforeLog = GitFetchBeforeLog,
        GitAllBranches = GitAllBranches,
        GitIncludeDiffStat = GitIncludeDiffStat,
        UseCommandSource = UseCommandSource,
        SourceCommandPath = SourceCommandPath,
        SkipIfNoSourceData = SkipIfNoSourceData,
        CustomPrompt = CustomPrompt,
        ProfileRef = ProfileRef,
        PushToFeishu = PushToFeishu,
        FeishuMode = FeishuMode,
        FeishuTitle = FeishuTitle,
        FeishuWebhookSecretRef = FeishuWebhookSecretRef,
        FeishuSignSecretRef = FeishuSignSecretRef,
        FeishuAppId = FeishuAppId,
        FeishuAppSecretRef = FeishuAppSecretRef,
        FeishuReceiveIdType = FeishuReceiveIdType,
        FeishuReceiveId = FeishuReceiveId,
        SaveToMarkdown = SaveToMarkdown,
        OutputDirectory = OutputDirectory
    };
}

internal sealed class NotifyPolicy
{
    public bool OnReminder { get; set; } = true;
    public bool OnAiBrief { get; set; } = true;
    public bool OnFailure { get; set; } = true;
    public bool OnSuccess { get; set; }

    internal NotifyPolicy Clone() => new()
    {
        OnReminder = OnReminder,
        OnAiBrief = OnAiBrief,
        OnFailure = OnFailure,
        OnSuccess = OnSuccess
    };
}

internal sealed class ScheduledTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public long Version { get; set; } = 1;
    public ScheduleTrigger Trigger { get; set; } = new();
    public ScheduleAction Action { get; set; } = new();
    public NotifyPolicy Notify { get; set; } = new();

    public long? NextRunUtc { get; set; }
    public string? NextTriggerKey { get; set; }

    public string? LastRunStatus { get; set; }
    public string? LastRunSummary { get; set; }
    public long? LastRunAtUtc { get; set; }

    public long CreatedAtUtc { get; set; }
    public long UpdatedAtUtc { get; set; }

    internal ScheduledTask Clone() => new()
    {
        Id = Id,
        Name = Name,
        Icon = Icon,
        Enabled = Enabled,
        Version = Version,
        Trigger = Trigger.Clone(),
        Action = Action.Clone(),
        Notify = Notify.Clone(),
        NextRunUtc = NextRunUtc,
        NextTriggerKey = NextTriggerKey,
        LastRunStatus = LastRunStatus,
        LastRunSummary = LastRunSummary,
        LastRunAtUtc = LastRunAtUtc,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc
    };
}

internal sealed class TaskRun
{
    public string RunId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string TaskNameSnapshot { get; set; } = "";
    public bool IsManual { get; set; }
    public string TriggerKey { get; set; } = "";
    public long PlannedAtUtc { get; set; }
    public long StartedAtUtc { get; set; }
    public long? EndedAtUtc { get; set; }
    public string Status { get; set; } = RunStatus.Running;
    public string Reason { get; set; } = "";
    public string ResultSummary { get; set; } = "";
    public string DetailText { get; set; } = "";
    public string ConsoleLog { get; set; } = "";
}

internal sealed record PendingTaskSecrets(string? AiApiKey = null);

internal sealed record ScheduledOccurrence(DateTimeOffset PlannedUtc, string TriggerKey, DateTime LocalWallTime);

internal sealed record ScheduleNotification(
    string RunId,
    string TaskId,
    string Title,
    string Body,
    string Payload,
    bool IsFailure);

[JsonSerializable(typeof(ScheduleTrigger))]
[JsonSerializable(typeof(ScheduleAction))]
[JsonSerializable(typeof(NotifyPolicy))]
[JsonSerializable(typeof(ScheduledTask))]
[JsonSerializable(typeof(TaskRun))]
internal partial class ScheduleJsonContext : JsonSerializerContext { }
