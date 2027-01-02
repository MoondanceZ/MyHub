using System.Text.Json;
using DeskHub.Storage;

namespace DeskHub.Scheduling;

internal enum ClaimStatus
{
    Claimed,
    NotReady,
    Duplicate
}

internal sealed class ScheduleStore
{
    readonly DeskHubDb db;

    internal ScheduleStore(DeskHubDb db)
    {
        this.db = db;
        InitializeSchema();
    }

    void InitializeSchema()
    {
        db.WithLock(s =>
        {
            s.Exec("""
                CREATE TABLE IF NOT EXISTS scheduled_tasks (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    icon TEXT NOT NULL DEFAULT '',
                    enabled INTEGER NOT NULL,
                    version INTEGER NOT NULL,
                    trigger_json TEXT NOT NULL,
                    action_type TEXT NOT NULL,
                    action_json TEXT NOT NULL,
                    notify_json TEXT NOT NULL,
                    next_run_utc INTEGER NULL,
                    next_trigger_key TEXT NULL,
                    last_status TEXT NULL,
                    last_summary TEXT NULL,
                    last_run_utc INTEGER NULL,
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS task_runs (
                    run_id TEXT PRIMARY KEY,
                    task_id TEXT NOT NULL,
                    task_name_snapshot TEXT NOT NULL,
                    is_manual INTEGER NOT NULL,
                    trigger_key TEXT NOT NULL,
                    planned_utc INTEGER NOT NULL,
                    started_utc INTEGER NOT NULL,
                    ended_utc INTEGER NULL,
                    status TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    result_summary TEXT NOT NULL,
                    detail_text TEXT NOT NULL,
                    console_log TEXT NOT NULL DEFAULT '',
                    UNIQUE(task_id, trigger_key)
                );

                CREATE INDEX IF NOT EXISTS idx_task_runs_started ON task_runs(started_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_task_runs_task ON task_runs(task_id, started_utc DESC);
                """);

            // Forward-compatible migrations for databases created before newer columns existed.
            var taskCols = s.Query("PRAGMA table_info(scheduled_tasks);", [], r => r.GetString(1));
            if (!taskCols.Any(c => string.Equals(c, "icon", StringComparison.OrdinalIgnoreCase)))
            {
                s.Exec("ALTER TABLE scheduled_tasks ADD COLUMN icon TEXT NOT NULL DEFAULT '';");
            }

            var runCols = s.Query("PRAGMA table_info(task_runs);", [], r => r.GetString(1));
            if (!runCols.Any(c => string.Equals(c, "console_log", StringComparison.OrdinalIgnoreCase)))
            {
                s.Exec("ALTER TABLE task_runs ADD COLUMN console_log TEXT NOT NULL DEFAULT '';");
            }
        });
    }

    internal int RecoverInterruptedRuns(long nowUtc)
    {
        return db.InTransaction(s =>
        {
            var running = s.Query(
                "SELECT run_id, task_id FROM task_runs WHERE status = ?1;",
                [RunStatus.Running],
                r => (RunId: r.GetString(0), TaskId: r.GetString(1)));

            if (running.Count == 0) return 0;

            const string reason = "进程中断，结果未知";
            s.Execute(
                """
                UPDATE task_runs
                SET status = ?1, ended_utc = ?2, reason = ?3, result_summary = ?3
                WHERE status = ?4;
                """,
                [RunStatus.Interrupted, nowUtc, reason, RunStatus.Running]);

            foreach (var (_, taskId) in running.DistinctBy(x => x.TaskId))
            {
                s.Execute(
                    """
                    UPDATE scheduled_tasks
                    SET last_status = ?1, last_summary = ?2, last_run_utc = ?3
                    WHERE id = ?4;
                    """,
                    [RunStatus.Interrupted, reason, nowUtc, taskId]);
            }

            return running.Count;
        });
    }

    internal List<ScheduledTask> GetAllTasks()
    {
        return db.WithLock(s => s.Query(
            """
            SELECT id, name, icon, enabled, version, trigger_json, action_type, action_json, notify_json,
                   next_run_utc, next_trigger_key, last_status, last_summary, last_run_utc, created_utc, updated_utc
            FROM scheduled_tasks
            ORDER BY created_utc DESC, id ASC;
            """,
            [],
            MapTask));
    }

    internal ScheduledTask? GetTask(string taskId)
    {
        return db.WithLock(s => s.QuerySingle(
            """
            SELECT id, name, icon, enabled, version, trigger_json, action_type, action_json, notify_json,
                   next_run_utc, next_trigger_key, last_status, last_summary, last_run_utc, created_utc, updated_utc
            FROM scheduled_tasks
            WHERE id = ?1;
            """,
            [taskId],
            MapTask));
    }

    internal void UpsertTask(ScheduledTask task)
    {
        string triggerJson = JsonSerializer.Serialize(task.Trigger, ScheduleJsonContext.Default.ScheduleTrigger);
        string actionJson = JsonSerializer.Serialize(task.Action, ScheduleJsonContext.Default.ScheduleAction);
        string notifyJson = JsonSerializer.Serialize(task.Notify, ScheduleJsonContext.Default.NotifyPolicy);

        db.WithLock(s => s.Execute(
            """
            INSERT INTO scheduled_tasks (
                id, name, icon, enabled, version, trigger_json, action_type, action_json, notify_json,
                next_run_utc, next_trigger_key, last_status, last_summary, last_run_utc, created_utc, updated_utc
            ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                icon = excluded.icon,
                enabled = excluded.enabled,
                version = excluded.version,
                trigger_json = excluded.trigger_json,
                action_type = excluded.action_type,
                action_json = excluded.action_json,
                notify_json = excluded.notify_json,
                next_run_utc = excluded.next_run_utc,
                next_trigger_key = excluded.next_trigger_key,
                updated_utc = excluded.updated_utc;
            """,
            [
                task.Id, task.Name, ScheduleIcons.Normalize(task.Icon, task.Action.Kind),
                task.Enabled ? 1 : 0, task.Version,
                triggerJson, task.Action.Kind.ToString(), actionJson, notifyJson,
                task.NextRunUtc, task.NextTriggerKey,
                task.LastRunStatus, task.LastRunSummary, task.LastRunAtUtc,
                task.CreatedAtUtc, task.UpdatedAtUtc
            ]));
    }

    internal bool DeleteTask(string taskId)
    {
        return db.WithLock(s => s.Execute("DELETE FROM scheduled_tasks WHERE id = ?1;", [taskId])) > 0;
    }

    internal bool HasTriggerKey(string taskId, string triggerKey)
    {
        return db.WithLock(s => s.QuerySingle(
            "SELECT 1 FROM task_runs WHERE task_id = ?1 AND trigger_key = ?2 LIMIT 1;",
            [taskId, triggerKey],
            r => r.GetInt64(0))) == 1;
    }

    internal (ClaimStatus Status, TaskRun? Run, ScheduledTask? TaskSnapshot) TryClaimScheduledRun(
        string taskId,
        long expectedVersion,
        string triggerKey,
        long plannedUtc,
        long startedUtc,
        long? nextRunUtc,
        string? nextTriggerKey)
    {
        return db.InTransaction(s =>
        {
            var current = s.QuerySingle(
                """
                SELECT id, name, icon, enabled, version, trigger_json, action_type, action_json, notify_json,
                       next_run_utc, next_trigger_key, last_status, last_summary, last_run_utc, created_utc, updated_utc
                FROM scheduled_tasks
                WHERE id = ?1;
                """,
                [taskId],
                MapTask);

            if (current == null || !current.Enabled || current.Version != expectedVersion ||
                !string.Equals(current.NextTriggerKey, triggerKey, StringComparison.Ordinal))
            {
                return (ClaimStatus.NotReady, (TaskRun?)null, (ScheduledTask?)null);
            }

            string runId = Guid.NewGuid().ToString("N");
            try
            {
                s.Execute(
                    """
                    INSERT INTO task_runs (
                        run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                        planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                    ) VALUES (?1, ?2, ?3, 0, ?4, ?5, ?6, NULL, ?7, '', '正在执行…', '');
                    """,
                    [runId, current.Id, current.Name, triggerKey, plannedUtc, startedUtc, RunStatus.Running]);
            }
            catch (DeskHubDb.SqliteException ex) when (ex.IsConstraintViolation)
            {
                // Already claimed/skipped for this exact trigger_key — advance next pointer to avoid spinning.
                bool disableOneShot = !current.Trigger.IsRepeating && nextRunUtc == null;
                s.Execute(
                    """
                    UPDATE scheduled_tasks
                    SET next_run_utc = ?1, next_trigger_key = ?2, enabled = ?3, updated_utc = ?4
                    WHERE id = ?5 AND version = ?6;
                    """,
                    [nextRunUtc, nextTriggerKey, disableOneShot ? 0 : 1, startedUtc, current.Id, expectedVersion]);
                return (ClaimStatus.Duplicate, (TaskRun?)null, (ScheduledTask?)null);
            }

            bool keepEnabled = current.Trigger.IsRepeating || nextRunUtc != null;
            s.Execute(
                """
                UPDATE scheduled_tasks
                SET next_run_utc = ?1, next_trigger_key = ?2, enabled = ?3,
                    last_status = ?4, last_summary = '正在执行…', last_run_utc = ?5, updated_utc = ?5
                WHERE id = ?6 AND version = ?7;
                """,
                [nextRunUtc, nextTriggerKey, keepEnabled ? 1 : 0, RunStatus.Running, startedUtc, current.Id, expectedVersion]);

            var run = new TaskRun
            {
                RunId = runId,
                TaskId = current.Id,
                TaskNameSnapshot = current.Name,
                IsManual = false,
                TriggerKey = triggerKey,
                PlannedAtUtc = plannedUtc,
                StartedAtUtc = startedUtc,
                Status = RunStatus.Running,
                ResultSummary = "正在执行…"
            };
            return (ClaimStatus.Claimed, run, current);
        });
    }

    internal TaskRun CreateManualRun(ScheduledTask task, long startedUtc)
    {
        string runId = Guid.NewGuid().ToString("N");
        string triggerKey = "manual:" + runId;
        db.InTransaction(s =>
        {
            s.Execute(
                """
                INSERT INTO task_runs (
                    run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                    planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                ) VALUES (?1, ?2, ?3, 1, ?4, ?5, ?5, NULL, ?6, '', '手动运行中…', '');
                """,
                [runId, task.Id, task.Name, triggerKey, startedUtc, RunStatus.Running]);

            s.Execute(
                """
                UPDATE scheduled_tasks
                SET last_status = ?1, last_summary = '手动运行中…', last_run_utc = ?2
                WHERE id = ?3;
                """,
                [RunStatus.Running, startedUtc, task.Id]);
        });

        return new TaskRun
        {
            RunId = runId,
            TaskId = task.Id,
            TaskNameSnapshot = task.Name,
            IsManual = true,
            TriggerKey = triggerKey,
            PlannedAtUtc = startedUtc,
            StartedAtUtc = startedUtc,
            Status = RunStatus.Running,
            ResultSummary = "手动运行中…"
        };
    }

    internal bool RecordSkipOrExpiredAndAdvance(
        string taskId,
        long expectedVersion,
        string triggerKey,
        long plannedUtc,
        long nowUtc,
        string status,
        string reason,
        string summary,
        string detail,
        long? nextRunUtc,
        string? nextTriggerKey,
        bool disableTask,
        bool updateNextPointer = true)
    {
        return db.InTransaction(s =>
        {
            var current = s.QuerySingle(
                """
                SELECT id, name, icon, enabled, version, trigger_json, action_type, action_json, notify_json,
                       next_run_utc, next_trigger_key, last_status, last_summary, last_run_utc, created_utc, updated_utc
                FROM scheduled_tasks
                WHERE id = ?1;
                """,
                [taskId],
                MapTask);
            if (current == null || current.Version != expectedVersion) return false;

            string runId = Guid.NewGuid().ToString("N");
            try
            {
                s.Execute(
                    """
                    INSERT INTO task_runs (
                        run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                        planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                    ) VALUES (?1, ?2, ?3, 0, ?4, ?5, ?6, ?6, ?7, ?8, ?9, ?10);
                    """,
                    [runId, current.Id, current.Name, triggerKey, plannedUtc, nowUtc, status, reason, summary, detail]);
            }
            catch (DeskHubDb.SqliteException ex) when (ex.IsConstraintViolation)
            {
                // Already recorded this skip key.
            }

            if (updateNextPointer)
            {
                int nextEnabled = disableTask ? 0 : (current.Enabled ? 1 : 0);
                s.Execute(
                    """
                    UPDATE scheduled_tasks
                    SET next_run_utc = ?1, next_trigger_key = ?2, enabled = ?3,
                        last_status = ?4, last_summary = ?5, last_run_utc = ?6, updated_utc = ?6
                    WHERE id = ?7 AND version = ?8;
                    """,
                    [nextRunUtc, nextTriggerKey, nextEnabled, status, summary, nowUtc, current.Id, expectedVersion]);
            }
            return true;
        });
    }

    internal void UpdateNextPointer(string taskId, long expectedVersion, long? nextRunUtc, string? nextTriggerKey, bool? enabledOverride, long nowUtc)
    {
        db.WithLock(s =>
        {
            if (enabledOverride.HasValue)
            {
                s.Execute(
                    """
                    UPDATE scheduled_tasks
                    SET next_run_utc = ?1, next_trigger_key = ?2, enabled = ?3, updated_utc = ?4
                    WHERE id = ?5 AND version = ?6;
                    """,
                    [nextRunUtc, nextTriggerKey, enabledOverride.Value ? 1 : 0, nowUtc, taskId, expectedVersion]);
            }
            else
            {
                s.Execute(
                    """
                    UPDATE scheduled_tasks
                    SET next_run_utc = ?1, next_trigger_key = ?2, updated_utc = ?3
                    WHERE id = ?4 AND version = ?5;
                    """,
                    [nextRunUtc, nextTriggerKey, nowUtc, taskId, expectedVersion]);
            }
        });
    }

    internal void CompleteRun(string runId, string taskId, long endedUtc, string status, string reason, string summary, string detail, string consoleLog = "")
    {
        db.InTransaction(s =>
        {
            s.Execute(
                """
                UPDATE task_runs
                SET ended_utc = ?1, status = ?2, reason = ?3, result_summary = ?4, detail_text = ?5, console_log = ?6
                WHERE run_id = ?7;
                """,
                [endedUtc, status, reason, summary, detail, consoleLog ?? "", runId]);

            s.Execute(
                """
                UPDATE scheduled_tasks
                SET last_status = ?1, last_summary = ?2, last_run_utc = ?3
                WHERE id = ?4;
                """,
                [status, summary, endedUtc, taskId]);
        });
    }

    internal List<TaskRun> GetRuns(string? taskId = null, string? status = null, int limit = 200)
    {
        int clamped = Math.Clamp(limit, 1, 1000);
        return db.WithLock(s =>
        {
            if (!string.IsNullOrWhiteSpace(taskId) && !string.IsNullOrWhiteSpace(status))
            {
                return s.Query(
                    """
                    SELECT run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                           planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                    FROM task_runs
                    WHERE task_id = ?1 AND status = ?2
                    ORDER BY started_utc DESC
                    LIMIT ?3;
                    """,
                    [taskId, status, clamped],
                    MapRun);
            }
            if (!string.IsNullOrWhiteSpace(taskId))
            {
                return s.Query(
                    """
                    SELECT run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                           planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                    FROM task_runs
                    WHERE task_id = ?1
                    ORDER BY started_utc DESC
                    LIMIT ?2;
                    """,
                    [taskId, clamped],
                    MapRun);
            }
            if (!string.IsNullOrWhiteSpace(status))
            {
                return s.Query(
                    """
                    SELECT run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                           planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                    FROM task_runs
                    WHERE status = ?1
                    ORDER BY started_utc DESC
                    LIMIT ?2;
                    """,
                    [status, clamped],
                    MapRun);
            }
            return s.Query(
                """
                SELECT run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                       planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text
                FROM task_runs
                ORDER BY started_utc DESC
                LIMIT ?1;
                """,
                [clamped],
                MapRun);
        });
    }

    internal TaskRun? GetRun(string runId)
    {
        return db.WithLock(s => s.QuerySingle(
            """
            SELECT run_id, task_id, task_name_snapshot, is_manual, trigger_key,
                   planned_utc, started_utc, ended_utc, status, reason, result_summary, detail_text, console_log
            FROM task_runs
            WHERE run_id = ?1;
            """,
            [runId],
            MapRunWithConsoleLog));
    }

    internal string GetRunConsoleLog(string runId)
    {
        return db.WithLock(s => s.QuerySingle(
            "SELECT console_log FROM task_runs WHERE run_id = ?1;",
            [runId],
            r => r.GetString(0))) ?? "";
    }

    internal int PruneRunsOlderThan(long cutoffUtc)
    {
        return db.WithLock(s => s.Execute(
            "DELETE FROM task_runs WHERE started_utc < ?1 AND status != ?2;",
            [cutoffUtc, RunStatus.Running]));
    }

    internal int ClearCompletedRuns()
    {
        return db.WithLock(s => s.Execute(
            "DELETE FROM task_runs WHERE status != ?1;",
            [RunStatus.Running]));
    }

    static ScheduledTask MapTask(DeskHubDb.DbRow r)
    {
        var trigger = DeserializeSafe(r.GetString(5), ScheduleJsonContext.Default.ScheduleTrigger) ?? new ScheduleTrigger();
        var action = DeserializeSafe(r.GetString(7), ScheduleJsonContext.Default.ScheduleAction) ?? new ScheduleAction();
        var notify = DeserializeSafe(r.GetString(8), ScheduleJsonContext.Default.NotifyPolicy) ?? new NotifyPolicy();

        return new ScheduledTask
        {
            Id = r.GetString(0),
            Name = r.GetString(1),
            Icon = ScheduleIcons.Normalize(r.GetString(2), action.Kind),
            Enabled = r.GetBool(3),
            Version = r.GetInt64(4),
            Trigger = trigger,
            Action = action,
            Notify = notify,
            NextRunUtc = r.GetNullableInt64(9),
            NextTriggerKey = r.GetNullableString(10),
            LastRunStatus = r.GetNullableString(11),
            LastRunSummary = r.GetNullableString(12),
            LastRunAtUtc = r.GetNullableInt64(13),
            CreatedAtUtc = r.GetInt64(14),
            UpdatedAtUtc = r.GetInt64(15)
        };
    }

    static TaskRun MapRun(DeskHubDb.DbRow r) => new()
    {
        RunId = r.GetString(0),
        TaskId = r.GetString(1),
        TaskNameSnapshot = r.GetString(2),
        IsManual = r.GetBool(3),
        TriggerKey = r.GetString(4),
        PlannedAtUtc = r.GetInt64(5),
        StartedAtUtc = r.GetInt64(6),
        EndedAtUtc = r.GetNullableInt64(7),
        Status = r.GetString(8),
        Reason = r.GetString(9),
        ResultSummary = r.GetString(10),
        DetailText = r.GetString(11)
    };

    static TaskRun MapRunWithConsoleLog(DeskHubDb.DbRow r)
    {
        var run = MapRun(r);
        run.ConsoleLog = r.GetString(12);
        return run;
    }

    static T? DeserializeSafe<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try { return JsonSerializer.Deserialize(json, info); }
        catch (JsonException) { return default; }
    }
}
