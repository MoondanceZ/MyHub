using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using DeskHub.Assistant;
using DeskHub.Sessions;
using DeskHub.Storage;
using Microsoft.Win32;

namespace DeskHub.Scheduling;

internal sealed class ScheduleService : IDisposable
{
    static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(30);
    static readonly TimeSpan WallJumpThreshold = TimeSpan.FromSeconds(15);

    readonly DeskHubDb db;
    readonly bool ownsDb;
    readonly ScheduleStore store;
    readonly ScheduleSecretStore secrets;
    readonly IScheduleActionRuntime runtime;
    readonly TimeProvider timeProvider;
    readonly TimeZoneInfo timeZone;
    readonly Action<Action> dispatch;
    readonly bool isolated;
    readonly ConcurrentDictionary<string, string> runningTasks = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, CancellationTokenSource> runningCts = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, LiveRunLog> liveLogs = new(StringComparer.Ordinal);
    readonly ConcurrentQueue<string> liveLogOrder = new();
    readonly CancellationTokenSource stopCts = new();
    readonly object signalLock = new();
    readonly object logNotifyLock = new();
    CancellationTokenSource wakeCts = new();
    readonly Task loopTask;
    Timer? logFlushTimer;
    long lastLogNotifyTick;

    sealed class LiveRunLog
    {
        const int MaxChars = 128_000;
        const string TruncationBanner = "...（输出超出 128,000 字符上限，仅保留末尾内容）\n";
        readonly object gate = new();
        readonly StringBuilder sb = new();
        bool truncated;
        bool prevEndedWithCr;

        internal void AppendRaw(string rawChunk)
        {
            if (string.IsNullOrEmpty(rawChunk)) return;
            lock (gate)
            {
                string chunk = rawChunk;
                if (prevEndedWithCr && chunk[0] == '\n')
                    chunk = chunk[1..];
                prevEndedWithCr = rawChunk[^1] == '\r';
                if (chunk.Length == 0) return;

                string cleaned = DefaultScheduleActionRuntime.CleanConsoleChunk(chunk);
                if (string.IsNullOrEmpty(cleaned)) return;

                sb.Append(cleaned);
                if (sb.Length > MaxChars)
                {
                    truncated = true;
                    int cut = sb.Length - MaxChars;
                    // Align cut to a newline if one is nearby so lines stay clean
                    int nl = -1;
                    int limit = Math.Min(sb.Length, cut + 200);
                    for (int i = cut; i < limit; i++)
                    {
                        if (sb[i] == '\n') { nl = i + 1; break; }
                    }
                    sb.Remove(0, nl > 0 ? nl : cut);
                }
            }
        }

        internal string Snapshot()
        {
            lock (gate)
            {
                if (sb.Length == 0) return "";
                return truncated ? TruncationBanner + sb.ToString() : sb.ToString();
            }
        }
    }

    volatile bool disposed;
    volatile string? storageError;
    long lastWakeStamp;
    DateTimeOffset lastWakeWallUtc;
    long lastPruneUtc;

    internal event Action? Changed;
    internal event Action<ScheduleNotification>? Notified;

    internal string? StorageError => storageError;
    internal TimeZoneInfo TimeZone => timeZone;
    internal DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    internal ScheduleService(
        DeskHubDb db,
        IScheduleActionRuntime runtime,
        Action<Action> dispatch,
        bool isolated = false,
        TimeProvider? timeProvider = null,
        TimeZoneInfo? timeZone = null,
        bool ownsDb = false,
        bool startBackgroundLoop = true,
        ScheduleSecretStore? secrets = null)
    {
        this.db = db;
        this.ownsDb = ownsDb;
        this.store = new ScheduleStore(db);
        this.secrets = secrets ?? new ScheduleSecretStore(inMemory: isolated);
        this.runtime = runtime;
        this.dispatch = dispatch;
        this.isolated = isolated;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.timeZone = timeZone ?? this.timeProvider.LocalTimeZone;

        var now = this.timeProvider.GetUtcNow();
        lastWakeStamp = this.timeProvider.GetTimestamp();
        lastWakeWallUtc = now;

        try
        {
            store.RecoverInterruptedRuns(now.ToUnixTimeMilliseconds());
            ReconcileOfflineTasks(now, reason: "应用启动跳过离线区间");
            PruneOldRunsIfNeeded(now);
        }
        catch (Exception ex)
        {
            storageError = "任务数据库初始化失败：" + ex.Message;
        }

        if (!isolated)
        {
            try
            {
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                SystemEvents.TimeChanged += OnTimeChanged;
            }
            catch { }
        }

        loopTask = startBackgroundLoop ? Task.Run(RunLoopAsync) : Task.CompletedTask;
    }

    internal static ScheduleService CreateDefault(SessionMonitor sessions, Action<Action> dispatch, bool isolated)
    {
        var db = isolated
            ? new DeskHubDb(Path.Combine(Path.GetTempPath(), $"DeskHub-verify-{Guid.NewGuid():N}.db"))
            : DeskHubDb.Default;
        var secrets = new ScheduleSecretStore(inMemory: isolated);
        var runtime = DefaultScheduleActionRuntime.CreateDefault(sessions, secrets);
        return new ScheduleService(db, runtime, dispatch, isolated, ownsDb: isolated, secrets: secrets);
    }

    internal (bool Available, string Message) CheckAiCapability(ScheduleAction? action = null, bool hasPendingApiKey = false) =>
        runtime.CheckAiCapability(action, hasPendingApiKey);

    internal Task<(bool Ok, string Message, string[] Models)> FetchAiModelsAsync(
        ScheduleAction action,
        string? pendingApiKey,
        CancellationToken ct) =>
        runtime.FetchAiModelsAsync(action, pendingApiKey, ct);

    internal bool HasSavedAiSecret(string? secretRef) => secrets.HasSecret(secretRef);
    internal bool HasSavedSecret(string? secretRef) => secrets.HasSecret(secretRef);

    internal bool IsTaskRunning(string taskId) => runningTasks.ContainsKey(taskId);

    internal string? GetRunningRunId(string taskId) =>
        runningTasks.TryGetValue(taskId, out var runId) && runId is not ("pending" or "claiming") ? runId : null;

    internal (bool Ok, string? Error) CancelRunningTask(string taskId)
    {
        if (!runningTasks.TryGetValue(taskId, out var runId) || runId is "pending" or "claiming")
            return (false, "该任务当前未在运行");
        return CancelRun(runId);
    }

    internal (bool Ok, string? Error) CancelRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId) || !runningCts.TryGetValue(runId, out var cts))
            return (false, "该执行已结束或无法取消");
        try
        {
            AppendLiveLog(runId, "\n[取消中] 正在终止任务进程…\n");
            cts.Cancel();
            return (true, null);
        }
        catch (ObjectDisposedException)
        {
            return (false, "该执行已结束");
        }
    }

    internal string GetLiveLog(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return "";
        if (liveLogs.TryGetValue(runId, out var buf))
            return buf.Snapshot();
        try { return store.GetRunConsoleLog(runId); }
        catch { return ""; }
    }

    internal string GetInMemoryLiveLog(string runId) =>
        !string.IsNullOrWhiteSpace(runId) && liveLogs.TryGetValue(runId, out var buf) ? buf.Snapshot() : "";

    internal int RunningCount => runningTasks.Count;

    internal ScheduledTask[] GetTasks()
    {
        try
        {
            var list = store.GetAllTasks();
            return [.. list
                .OrderByDescending(t => t.CreatedAtUtc)
                .ThenBy(t => t.Id, StringComparer.Ordinal)];
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return [];
        }
    }

    internal ScheduledTask? GetTask(string taskId)
    {
        try { return store.GetTask(taskId); }
        catch (Exception ex) { SetStorageError(ex); return null; }
    }

    internal TaskRun[] GetRuns(string? taskId = null, string? status = null, int limit = 200)
    {
        try { return [.. store.GetRuns(taskId, status, limit)]; }
        catch (Exception ex) { SetStorageError(ex); return []; }
    }

    internal TaskRun? GetRun(string runId)
    {
        try { return store.GetRun(runId); }
        catch (Exception ex) { SetStorageError(ex); return null; }
    }

    internal (bool Ok, string? Error, ScheduledTask? Saved) SaveTask(ScheduledTask draft, string? pendingAiApiKey) =>
        SaveTask(draft, string.IsNullOrWhiteSpace(pendingAiApiKey) ? null : new PendingTaskSecrets(AiApiKey: pendingAiApiKey));

    internal (bool Ok, string? Error, ScheduledTask? Saved) SaveTask(ScheduledTask draft, PendingTaskSecrets? pendingSecrets = null)
    {
        var err = ValidateTask(draft, secrets, pendingSecrets);
        if (err != null) return (false, err, null);

        var now = timeProvider.GetUtcNow();
        long nowMs = now.ToUnixTimeMilliseconds();
        var task = draft.Clone();
        task.Name = task.Name.Trim();
        task.Icon = ScheduleIcons.Normalize(task.Icon, task.Action.Kind);
        task.Action.AiEndpoint = (task.Action.AiEndpoint ?? "").Trim();
        task.Action.AiModel = (task.Action.AiModel ?? "").Trim();
        task.Action.AiCliPath = (task.Action.AiCliPath ?? "").Trim();
        task.Action.SourceCommandPath = (task.Action.SourceCommandPath ?? "").Trim();
        task.Action.FeishuTitle = (task.Action.FeishuTitle ?? "").Trim();
        task.Action.FeishuAppId = (task.Action.FeishuAppId ?? "").Trim();
        task.Action.FeishuReceiveId = (task.Action.FeishuReceiveId ?? "").Trim();
        task.Action.OutputDirectory = (task.Action.OutputDirectory ?? "").Trim();
        task.Action.GitRepoPaths = (task.Action.GitRepoPaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (task.Action.Kind == ActionKind.AiBrief)
        {
            try
            {
                if (task.Action.AiProvider == AiBriefProvider.CustomApi && !string.IsNullOrWhiteSpace(pendingSecrets?.AiApiKey))
                {
                    if (string.IsNullOrWhiteSpace(task.Action.AiSecretRef))
                        task.Action.AiSecretRef = "sched-ai-" + Guid.NewGuid().ToString("N");
                    string validatedKey = AssistantSettings.ValidSecret(pendingSecrets.AiApiKey, "API Key");
                    secrets.SetSecret(task.Action.AiSecretRef, validatedKey);
                }
            }
            catch (Exception ex)
            {
                return (false, "保存加密凭证失败：" + ex.Message, null);
            }
        }

        if (task.Trigger.Kind == TriggerKind.Countdown)
        {
            // Countdown saves as a one-shot absolute expiry timestamp from save time.
            task.Trigger.ExpiresAtUtc = now.AddMinutes(Math.Max(1, task.Trigger.CountdownMinutes)).ToUnixTimeMilliseconds();
        }
        else
        {
            task.Trigger.ExpiresAtUtc = null;
        }

        try
        {
            var existing = string.IsNullOrWhiteSpace(task.Id) ? null : store.GetTask(task.Id);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(task.Id)) task.Id = Guid.NewGuid().ToString("N");
                task.Version = 1;
                task.CreatedAtUtc = nowMs;
            }
            else
            {
                task.Version = existing.Version + 1;
                task.CreatedAtUtc = existing.CreatedAtUtc;
                task.LastRunStatus = existing.LastRunStatus;
                task.LastRunSummary = existing.LastRunSummary;
                task.LastRunAtUtc = existing.LastRunAtUtc;
            }
            task.UpdatedAtUtc = nowMs;

            if (task.Enabled)
            {
                var next = ScheduleCalculator.ComputeNext(task.Trigger, now, timeZone, inclusive: false);
                task.NextRunUtc = next?.PlannedUtc.ToUnixTimeMilliseconds();
                task.NextTriggerKey = next?.TriggerKey;
            }
            else
            {
                task.NextRunUtc = null;
                task.NextTriggerKey = null;
            }

            store.UpsertTask(task);
            storageError = null;
            SignalReschedule();
            NotifyChanged();
            return (true, null, task);
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return (false, "保存任务失败：" + ex.Message, null);
        }
    }

    internal (bool Ok, string? Error) SetEnabled(string taskId, bool enabled)
    {
        try
        {
            var task = store.GetTask(taskId);
            if (task == null) return (false, "任务不存在");
            if (task.Enabled == enabled) return (true, null);

            var now = timeProvider.GetUtcNow();
            long nowMs = now.ToUnixTimeMilliseconds();
            task.Enabled = enabled;
            task.Version++;
            task.UpdatedAtUtc = nowMs;

            if (enabled)
            {
                if (task.Trigger.Kind == TriggerKind.Countdown && task.Trigger.ExpiresAtUtc is long expMs && expMs <= nowMs)
                {
                    task.Trigger.ExpiresAtUtc = now.AddMinutes(Math.Max(1, task.Trigger.CountdownMinutes)).ToUnixTimeMilliseconds();
                }
                var next = ScheduleCalculator.ComputeNext(task.Trigger, now, timeZone, inclusive: false);
                if (next == null)
                {
                    return (false, "该单次任务时间已过期，请先修改执行时间再启用");
                }
                task.NextRunUtc = next.PlannedUtc.ToUnixTimeMilliseconds();
                task.NextTriggerKey = next.TriggerKey;
            }
            else
            {
                task.NextRunUtc = null;
                task.NextTriggerKey = null;
            }

            store.UpsertTask(task);
            storageError = null;
            SignalReschedule();
            NotifyChanged();
            return (true, null);
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return (false, "切换任务状态失败：" + ex.Message);
        }
    }

    internal (bool Ok, string? Error) SkipNext(string taskId)
    {
        try
        {
            var task = store.GetTask(taskId);
            if (task == null) return (false, "任务不存在");
            if (!task.Trigger.IsRepeating) return (false, "仅重复任务支持跳过下一次");
            if (!task.Enabled || task.NextRunUtc == null || string.IsNullOrWhiteSpace(task.NextTriggerKey))
                return (false, "任务当前未启用，无需跳过");

            var now = timeProvider.GetUtcNow();
            long nowMs = now.ToUnixTimeMilliseconds();
            var skippedAt = DateTimeOffset.FromUnixTimeMilliseconds(task.NextRunUtc.Value);
            var afterSkip = ScheduleCalculator.ComputeNext(task.Trigger, skippedAt, timeZone, inclusive: false);
            string localTime = ScheduleCalculator.FormatLocalShort(skippedAt, now, timeZone);

            store.RecordSkipOrExpiredAndAdvance(
                task.Id,
                task.Version,
                task.NextTriggerKey,
                task.NextRunUtc.Value,
                nowMs,
                RunStatus.Skipped,
                "手动跳过",
                $"已跳过 {localTime}",
                $"用户主动跳过计划触发（{localTime}），后续计划照常进行。",
                afterSkip?.PlannedUtc.ToUnixTimeMilliseconds(),
                afterSkip?.TriggerKey,
                disableTask: false);

            SignalReschedule();
            NotifyChanged();
            return (true, null);
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return (false, "跳过失败：" + ex.Message);
        }
    }

    internal (bool Ok, string? Error, ScheduledTask? Copy) DuplicateTask(string taskId)
    {
        var original = GetTask(taskId);
        if (original == null) return (false, "任务不存在", null);
        var copy = original.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = original.Name + "（副本）";
        copy.Enabled = false;
        copy.LastRunStatus = null;
        copy.LastRunSummary = null;
        copy.LastRunAtUtc = null;
        string? clonedAiKey = null;
        if (copy.Action.Kind == ActionKind.AiBrief &&
            copy.Action.AiProvider == AiBriefProvider.CustomApi &&
            !string.IsNullOrWhiteSpace(original.Action.AiSecretRef))
        {
            clonedAiKey = secrets.GetSecret(original.Action.AiSecretRef);
            copy.Action.AiSecretRef = "sched-ai-" + Guid.NewGuid().ToString("N");
        }
        return SaveTask(copy, new PendingTaskSecrets(clonedAiKey));
    }

    internal bool DeleteTask(string taskId)
    {
        try
        {
            var existing = store.GetTask(taskId);
            bool deleted = store.DeleteTask(taskId);
            if (deleted)
            {
                if (existing != null)
                {
                    secrets.DeleteSecret(existing.Action.AiSecretRef);
                    secrets.DeleteSecret(existing.Action.FeishuWebhookSecretRef);
                    secrets.DeleteSecret(existing.Action.FeishuSignSecretRef);
                    secrets.DeleteSecret(existing.Action.FeishuAppSecretRef);
                }
                SignalReschedule();
                NotifyChanged();
            }
            return deleted;
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return false;
        }
    }

    internal int ClearHistory()
    {
        try
        {
            int n = store.ClearCompletedRuns();
            NotifyChanged();
            return n;
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return 0;
        }
    }

    internal (bool Started, string? Error, Task? ExecutionTask) RunNowAsync(string taskId)
    {
        if (storageError != null) return (false, "存储异常，已暂停派发任务", null);
        var task = GetTask(taskId);
        if (task == null) return (false, "任务不存在", null);

        string placeholder = "pending";
        if (!runningTasks.TryAdd(task.Id, placeholder))
            return (false, "该任务正在执行中，请等待本次结束", null);

        try
        {
            long nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            var run = store.CreateManualRun(task, nowMs);
            runningTasks[task.Id] = run.RunId;
            NotifyChanged();
            var execTask = Task.Run(() => ExecuteClaimedRunAsync(task, run));
            return (true, null, execTask);
        }
        catch (Exception ex)
        {
            runningTasks.TryRemove(task.Id, out _);
            SetStorageError(ex);
            return (false, "启动手动运行失败：" + ex.Message, null);
        }
    }

    /// <summary>
    /// Handles resume from sleep/hibernate: skips any occurrences inside the offline boundary without catch-up.
    /// </summary>
    internal void NotifySystemResume()
    {
        var now = timeProvider.GetUtcNow();
        lastWakeStamp = timeProvider.GetTimestamp();
        lastWakeWallUtc = now;
        try
        {
            ReconcileOfflineTasks(now, reason: "休眠恢复跳过离线区间");
            storageError = null;
            SignalReschedule();
            NotifyChanged();
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
        }
    }

    /// <summary>
    /// Handles system clock or timezone change: recalculates upcoming trigger points from current instant.
    /// </summary>
    internal void NotifyClockChanged()
    {
        var now = timeProvider.GetUtcNow();
        lastWakeStamp = timeProvider.GetTimestamp();
        lastWakeWallUtc = now;
        try
        {
            RecalculateAllFromNow(now, reason: "系统时间变更重算");
            storageError = null;
            SignalReschedule();
            NotifyChanged();
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
        }
    }

    /// <summary>
    /// Deterministic single scheduler tick — used by the background loop and directly by automated tests.
    /// Returns any newly spawned execution tasks so tests can await them cleanly.
    /// </summary>
    internal List<Task> ProcessDueTasksNow(bool crossedOfflineBoundary = false)
    {
        List<Task> spawned = [];
        if (storageError != null || disposed) return spawned;

        var now = timeProvider.GetUtcNow();
        long nowMs = now.ToUnixTimeMilliseconds();

        if (crossedOfflineBoundary)
        {
            ReconcileOfflineTasks(now, reason: "休眠恢复跳过离线区间");
            NotifyChanged();
            return spawned;
        }

        List<ScheduledTask> tasks;
        try
        {
            tasks = store.GetAllTasks();
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return spawned;
        }

        bool changed = false;
        foreach (var task in tasks)
        {
            if (!task.Enabled || task.NextRunUtc is not long nextMs || string.IsNullOrWhiteSpace(task.NextTriggerKey))
                continue;

            if (nextMs > nowMs) continue;

            var plannedUtc = DateTimeOffset.FromUnixTimeMilliseconds(nextMs);
            var lateness = now - plannedUtc;

            // Outside normal 30s tolerance -> treat as missed and skip without catch-up.
            if (lateness > ScheduleCalculator.NormalLateTolerance)
            {
                ReconcileSingleTaskOffline(task, now, "错过执行窗口已跳过");
                changed = true;
                continue;
            }

            var nextAfter = task.Trigger.IsRepeating
                ? ScheduleCalculator.ComputeNext(task.Trigger, plannedUtc, timeZone, inclusive: false)
                : null;

            // Overlap protection: skip if the same task is already executing.
            if (!runningTasks.TryAdd(task.Id, "claiming"))
            {
                store.RecordSkipOrExpiredAndAdvance(
                    task.Id,
                    task.Version,
                    task.NextTriggerKey,
                    nextMs,
                    nowMs,
                    RunStatus.Skipped,
                    "上一次仍在执行",
                    "跳过 · 上次未结束",
                    "同一任务禁止重叠执行，本次计划触发已跳过。",
                    nextAfter?.PlannedUtc.ToUnixTimeMilliseconds(),
                    nextAfter?.TriggerKey,
                    disableTask: !task.Trigger.IsRepeating);
                changed = true;
                continue;
            }

            try
            {
                var (status, run, snapshot) = store.TryClaimScheduledRun(
                    task.Id,
                    task.Version,
                    task.NextTriggerKey,
                    nextMs,
                    nowMs,
                    nextAfter?.PlannedUtc.ToUnixTimeMilliseconds(),
                    nextAfter?.TriggerKey);

                if (status != ClaimStatus.Claimed || run == null || snapshot == null)
                {
                    runningTasks.TryRemove(task.Id, out _);
                    if (status == ClaimStatus.Duplicate) changed = true;
                    continue;
                }

                runningTasks[task.Id] = run.RunId;
                changed = true;
                // Execute outside DB transaction so slow AI calls never block local reminders.
                spawned.Add(Task.Run(() => ExecuteClaimedRunAsync(snapshot, run)));
            }
            catch (Exception ex)
            {
                runningTasks.TryRemove(task.Id, out _);
                SetStorageError(ex);
                return spawned;
            }
        }

        PruneOldRunsIfNeeded(now);
        if (changed) NotifyChanged();
        return spawned;
    }

    async Task ExecuteClaimedRunAsync(ScheduledTask task, TaskRun run)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token);
        runningCts[run.RunId] = runCts;
        try
        {
            var localDate = TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), timeZone).Date;
            var outcome = await runtime.ExecuteAsync(
                task,
                run.RunId,
                localDate,
                chunk => AppendLiveLog(run.RunId, chunk),
                runCts.Token);
            long endedMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            string consoleLog = GetInMemoryLiveLog(run.RunId);

            store.CompleteRun(run.RunId, task.Id, endedMs, outcome.Status, outcome.Reason, outcome.Summary, outcome.Detail, consoleLog);
            EmitNotificationIfNeeded(task, run, outcome);
        }
        catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
        {
            try
            {
                long endedMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                string consoleLog = GetInMemoryLiveLog(run.RunId);
                store.CompleteRun(run.RunId, task.Id, endedMs, RunStatus.Interrupted, "应用退出中断", "已中断", "应用退出导致任务中止。", consoleLog);
            }
            catch { }
        }
        catch (OperationCanceledException) when (runCts.IsCancellationRequested)
        {
            try
            {
                AppendLiveLog(run.RunId, "[已取消] 任务已被用户手动终止。\n");
                long endedMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                string consoleLog = GetInMemoryLiveLog(run.RunId);
                store.CompleteRun(run.RunId, task.Id, endedMs, RunStatus.Cancelled, "用户手动取消", "已取消", "任务执行已被用户手动取消。", consoleLog);
            }
            catch (Exception storeEx)
            {
                SetStorageError(storeEx);
            }
        }
        catch (Exception ex)
        {
            try
            {
                long endedMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                string safe = DefaultScheduleActionRuntime.SanitizeText(ex.Message);
                var outcome = new ActionOutcome(RunStatus.Failed, "执行异常", "执行失败", safe);
                string consoleLog = GetInMemoryLiveLog(run.RunId);
                store.CompleteRun(run.RunId, task.Id, endedMs, outcome.Status, outcome.Reason, outcome.Summary, outcome.Detail, consoleLog);
                EmitNotificationIfNeeded(task, run, outcome);
            }
            catch (Exception storeEx)
            {
                SetStorageError(storeEx);
            }
        }
        finally
        {
            runningCts.TryRemove(run.RunId, out _);
            runningTasks.TryRemove(task.Id, out _);
            NotifyChanged();
        }
    }

    void EmitNotificationIfNeeded(ScheduledTask task, TaskRun run, ActionOutcome outcome)
    {
        bool shouldNotify = outcome.Status switch
        {
            RunStatus.Failed => task.Notify.OnFailure,
            RunStatus.Succeeded when task.Action.Kind == ActionKind.Reminder => task.Notify.OnReminder,
            RunStatus.Succeeded when task.Action.Kind == ActionKind.AiBrief => task.Notify.OnAiBrief,
            RunStatus.Succeeded => task.Notify.OnSuccess,
            _ => false
        };
        if (!shouldNotify) return;

        bool isFailure = outcome.Status == RunStatus.Failed;
        string title = outcome.NotifyTitle ?? (isFailure ? $"{task.Name} · 执行失败" : $"{task.Name} · {outcome.Summary}");
        string body = outcome.NotifyBody ?? (isFailure
            ? (string.IsNullOrWhiteSpace(outcome.Reason) ? "点击查看错误详情" : $"{outcome.Reason}，点击查看详情")
            : outcome.Summary);

        Notified?.Invoke(new ScheduleNotification(
            run.RunId,
            task.Id,
            title,
            body,
            "schedule:" + run.RunId,
            isFailure));
    }

    void ReconcileOfflineTasks(DateTimeOffset nowUtc, string reason)
    {
        var tasks = store.GetAllTasks();
        foreach (var task in tasks)
        {
            if (!task.Enabled) continue;
            ReconcileSingleTaskOffline(task, nowUtc, reason);
        }
    }

    void ReconcileSingleTaskOffline(ScheduledTask task, DateTimeOffset nowUtc, string reason)
    {
        long nowMs = nowUtc.ToUnixTimeMilliseconds();
        if (task.NextRunUtc == null || string.IsNullOrWhiteSpace(task.NextTriggerKey))
        {
            var fresh = ScheduleCalculator.ComputeNext(task.Trigger, nowUtc, timeZone, inclusive: false);
            store.UpdateNextPointer(task.Id, task.Version, fresh?.PlannedUtc.ToUnixTimeMilliseconds(), fresh?.TriggerKey,
                enabledOverride: fresh == null && !task.Trigger.IsRepeating ? false : null, nowMs);
            return;
        }

        // Only advance if NextRunUtc is in the past (even by 1 ms across sleep/startup boundary!).
        if (task.NextRunUtc.Value > nowMs) return;

        var firstPlanned = DateTimeOffset.FromUnixTimeMilliseconds(task.NextRunUtc.Value);
        if (!task.Trigger.IsRepeating)
        {
            string localStr = ScheduleCalculator.FormatLocalShort(firstPlanned, nowUtc, timeZone);
            store.RecordSkipOrExpiredAndAdvance(
                task.Id,
                task.Version,
                task.NextTriggerKey,
                task.NextRunUtc.Value,
                nowMs,
                RunStatus.Expired,
                reason,
                "已过期",
                $"一次性任务原定于 {localStr} 执行，离线期间已过期，不再补跑。",
                nextRunUtc: null,
                nextTriggerKey: null,
                disableTask: true);
            return;
        }

        var (missedCount, first, last) = ScheduleCalculator.ComputeMissedInRange(task.Trigger, firstPlanned, nowUtc, timeZone);
        var nextFuture = ScheduleCalculator.ComputeNext(task.Trigger, nowUtc, timeZone, inclusive: false);

        if (missedCount <= 0)
        {
            store.UpdateNextPointer(task.Id, task.Version, nextFuture?.PlannedUtc.ToUnixTimeMilliseconds(), nextFuture?.TriggerKey, null, nowMs);
            return;
        }

        string skipKey = missedCount == 1 && first != null
            ? first.TriggerKey
            : $"offline:{first!.TriggerKey}..{last!.TriggerKey}";
        string summary = missedCount == 1 ? "离线跳过 1 次" : $"离线跳过 {missedCount} 次";
        string firstText = ScheduleCalculator.FormatLocalShort(first!.PlannedUtc, nowUtc, timeZone);
        string lastText = ScheduleCalculator.FormatLocalShort(last!.PlannedUtc, nowUtc, timeZone);
        string detail = missedCount == 1
            ? $"{reason}：跳过 {firstText} 的计划触发，未补跑。"
            : $"{reason}：合并跳过 {firstText} 至 {lastText} 期间共 {missedCount} 次触发，下一次保持原规则锚点。";

        store.RecordSkipOrExpiredAndAdvance(
            task.Id,
            task.Version,
            skipKey,
            first.PlannedUtc.ToUnixTimeMilliseconds(),
            nowMs,
            RunStatus.Skipped,
            reason,
            summary,
            detail,
            nextFuture?.PlannedUtc.ToUnixTimeMilliseconds(),
            nextFuture?.TriggerKey,
            disableTask: false);
    }

    void RecalculateAllFromNow(DateTimeOffset nowUtc, string reason)
    {
        long nowMs = nowUtc.ToUnixTimeMilliseconds();
        var tasks = store.GetAllTasks();
        foreach (var task in tasks)
        {
            if (!task.Enabled) continue;

            // Advance past any trigger keys already executed/skipped in case clock rolled backward!
            var cursor = nowUtc;
            ScheduledOccurrence? candidate = null;
            for (int guard = 0; guard < 16; guard++)
            {
                candidate = ScheduleCalculator.ComputeNext(task.Trigger, cursor, timeZone, inclusive: false);
                if (candidate == null) break;
                if (!store.HasTriggerKey(task.Id, candidate.TriggerKey)) break;
                cursor = candidate.PlannedUtc;
            }

            if (candidate == null && !task.Trigger.IsRepeating && task.NextRunUtc is long oldMs && !string.IsNullOrWhiteSpace(task.NextTriggerKey))
            {
                store.RecordSkipOrExpiredAndAdvance(
                    task.Id, task.Version, task.NextTriggerKey, oldMs, nowMs,
                    RunStatus.Expired, reason, "已过期", "系统时间变更后该单次任务已过期。",
                    null, null, disableTask: true);
            }
            else
            {
                store.UpdateNextPointer(task.Id, task.Version, candidate?.PlannedUtc.ToUnixTimeMilliseconds(), candidate?.TriggerKey, null, nowMs);
            }
        }
    }

    async Task RunLoopAsync()
    {
        while (!stopCts.IsCancellationRequested)
        {
            try
            {
                var now = timeProvider.GetUtcNow();
                long stamp = timeProvider.GetTimestamp();
                var monoElapsed = timeProvider.GetElapsedTime(lastWakeStamp, stamp);
                var wallElapsed = now - lastWakeWallUtc;
                lastWakeStamp = stamp;
                lastWakeWallUtc = now;

                bool crossedOffline = wallElapsed - monoElapsed > WallJumpThreshold;
                bool clockRolledBack = wallElapsed < -WallJumpThreshold;

                if (clockRolledBack)
                {
                    RecalculateAllFromNow(now, "检测到系统时钟回拨");
                    NotifyChanged();
                }
                else
                {
                    ProcessDueTasksNow(crossedOfflineBoundary: crossedOffline);
                }

                TimeSpan delay = ComputeWaitDuration(now);
                CancellationToken wakeToken;
                lock (signalLock) wakeToken = wakeCts.Token;

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopCts.Token, wakeToken);
                try
                {
                    await Task.Delay(delay, timeProvider, linked.Token);
                }
                catch (OperationCanceledException) when (!stopCts.IsCancellationRequested)
                {
                    // Woken early by task change, resume, or clock event.
                }
            }
            catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stopCts.Token); } catch { break; }
            }
        }
    }

    TimeSpan ComputeWaitDuration(DateTimeOffset nowUtc)
    {
        if (storageError != null) return TimeSpan.FromMinutes(1);
        try
        {
            var tasks = store.GetAllTasks();
            long? earliest = null;
            foreach (var t in tasks)
            {
                if (!t.Enabled || t.NextRunUtc is not long ms) continue;
                if (earliest == null || ms < earliest.Value) earliest = ms;
            }
            if (earliest == null) return TimeSpan.FromMinutes(1);
            var delta = DateTimeOffset.FromUnixTimeMilliseconds(earliest.Value) - nowUtc;
            if (delta <= TimeSpan.Zero) return TimeSpan.FromMilliseconds(50);
            // Cap wait to 30 seconds so wall-vs-monotonic drift is detected promptly.
            return delta < TimeSpan.FromSeconds(30) ? delta : TimeSpan.FromSeconds(30);
        }
        catch (Exception ex)
        {
            SetStorageError(ex);
            return TimeSpan.FromMinutes(1);
        }
    }

    void PruneOldRunsIfNeeded(DateTimeOffset nowUtc)
    {
        long nowMs = nowUtc.ToUnixTimeMilliseconds();
        if (nowMs - lastPruneUtc < TimeSpan.FromHours(6).TotalMilliseconds) return;
        lastPruneUtc = nowMs;
        try { store.PruneRunsOlderThan((nowUtc - RetentionWindow).ToUnixTimeMilliseconds()); }
        catch { }
    }

    void SignalReschedule()
    {
        lock (signalLock)
        {
            var prev = wakeCts;
            wakeCts = new CancellationTokenSource();
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            NotifySystemResume();
    }

    void OnTimeChanged(object? sender, EventArgs e) => NotifyClockChanged();

    void SetStorageError(Exception ex)
    {
        storageError = "任务数据库读写失败，已暂停调度：" + ex.Message;
        NotifyChanged();
    }

    void AppendLiveLog(string runId, string rawChunk)
    {
        if (disposed || string.IsNullOrEmpty(rawChunk)) return;

        bool added = false;
        var buf = liveLogs.GetOrAdd(runId, _ => { added = true; return new LiveRunLog(); });
        buf.AppendRaw(rawChunk);
        if (added)
        {
            liveLogOrder.Enqueue(runId);
            while (liveLogOrder.Count > 24 && liveLogOrder.TryDequeue(out var oldId))
            {
                if (!runningTasks.Values.Contains(oldId))
                    liveLogs.TryRemove(oldId, out _);
            }
        }
        ScheduleLiveLogNotify();
    }

    void ScheduleLiveLogNotify()
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        lock (logNotifyLock)
        {
            if (now - lastLogNotifyTick >= 180)
            {
                lastLogNotifyTick = now;
                NotifyChanged();
                return;
            }
            logFlushTimer ??= new Timer(_ =>
            {
                lock (logNotifyLock)
                {
                    lastLogNotifyTick = Environment.TickCount64;
                }
                NotifyChanged();
            }, null, Timeout.Infinite, Timeout.Infinite);
            logFlushTimer.Change(180, Timeout.Infinite);
        }
    }

    void NotifyChanged()
    {
        if (disposed) return;
        dispatch(() => Changed?.Invoke());
    }

    internal static string? ValidateTask(ScheduledTask draft, ScheduleSecretStore? secrets = null, PendingTaskSecrets? pendingSecrets = null)
    {
        if (string.IsNullOrWhiteSpace(draft.Name)) return "请填写任务名称";
        if (draft.Name.Trim().Length > 60) return "任务名称不能超过 60 个字符";

        var trigErr = ScheduleCalculator.ValidateTrigger(draft.Trigger);
        if (trigErr != null) return trigErr;

        switch (draft.Action.Kind)
        {
            case ActionKind.Reminder:
                if (string.IsNullOrWhiteSpace(draft.Action.ReminderBody) && string.IsNullOrWhiteSpace(draft.Action.ReminderTitle))
                    return "请填写提醒内容";
                break;
            case ActionKind.PcControl:
                if (draft.Action.PcCommand == PcControlKind.SetVolume && draft.Action.VolumePercent is < 0 or > 100)
                    return "音量百分比需在 0～100 之间";
                break;
            case ActionKind.LaunchAppOrScript:
                if (string.IsNullOrWhiteSpace(draft.Action.ExecutablePath))
                    return "请选择本机程序或脚本文件";
                draft.Action.WaitForExit = true;
                if (draft.Action.TimeoutSeconds is < 5 or > 3600)
                    return "脚本超时时间需在 5～3600 秒之间";
                break;
            case ActionKind.AiBrief:
                if (draft.Action.WorkflowVersion >= 2 && string.IsNullOrWhiteSpace(draft.Action.CustomPrompt))
                    return "请填写任务 Prompt 指令";

                if (draft.Action.AiProvider == AiBriefProvider.CustomApi)
                {
                    if (string.IsNullOrWhiteSpace(draft.Action.AiEndpoint))
                        return "请填写自定义 API 接口地址";
                    try { _ = AssistantSettings.ParseEndpoint(draft.Action.AiEndpoint, "接口地址", appendV1: true); }
                    catch (ArgumentException ex) { return ex.Message; }
                    if (!AssistantSettings.SupportsTextTrial(draft.Action.AiModel))
                        return "请填写支持纯文本对话的模型名称";
                    if (string.IsNullOrWhiteSpace(pendingSecrets?.AiApiKey) && secrets != null && !secrets.HasSecret(draft.Action.AiSecretRef))
                        return "请填写自定义 API Key";
                }
                else if (draft.Action.AiProvider is AiBriefProvider.CodexCli or AiBriefProvider.AgyCli &&
                    !string.IsNullOrWhiteSpace(draft.Action.AiCliPath) &&
                    !File.Exists(draft.Action.AiCliPath.Trim()))
                {
                    return "指定的 CLI 可执行文件不存在，请重新选择或留空自动检测";
                }
                break;
        }
        return null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!isolated)
        {
            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                SystemEvents.TimeChanged -= OnTimeChanged;
            }
            catch { }
        }
        stopCts.Cancel();
        SignalReschedule();
        try { loopTask.Wait(1500); } catch { }
        stopCts.Dispose();
        lock (logNotifyLock) { logFlushTimer?.Dispose(); logFlushTimer = null; }
        lock (signalLock) wakeCts.Dispose();
        if (ownsDb)
        {
            string path = db.FilePath;
            db.Dispose();
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try { if (File.Exists(path + "-wal")) File.Delete(path + "-wal"); } catch { }
            try { if (File.Exists(path + "-shm")) File.Delete(path + "-shm"); } catch { }
        }
    }
}
