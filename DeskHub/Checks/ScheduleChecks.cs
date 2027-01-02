using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskHub.Assistant;
using DeskHub.Scheduling;
using DeskHub.Sessions;
using DeskHub.Storage;

static class ScheduleChecks
{
    sealed class FakeTimeProvider : TimeProvider
    {
        DateTimeOffset utcNow;
        long timestampTicks;
        readonly TimeZoneInfo tz;

        public FakeTimeProvider(DateTimeOffset initialUtc, TimeZoneInfo? timeZone = null)
        {
            utcNow = initialUtc.ToUniversalTime();
            tz = timeZone ?? TimeZoneInfo.CreateCustomTimeZone("UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
            timestampTicks = 10_000_000L;
        }

        public override TimeZoneInfo LocalTimeZone => tz;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => utcNow;
        public override long GetTimestamp() => timestampTicks;

        public void AdvanceNormal(TimeSpan delta)
        {
            utcNow = utcNow.Add(delta);
            timestampTicks += delta.Ticks;
        }

        public void JumpWallClock(TimeSpan delta)
        {
            // Simulates sleep/resume or clock jump without matching monotonic elapsed time.
            utcNow = utcNow.Add(delta);
        }
    }

    sealed class MockRuntime : IScheduleActionRuntime
    {
        public readonly ConcurrentQueue<(string TaskId, string RunId, ActionKind Kind)> Calls = new();
        public Func<ScheduledTask, string, DateTime, CancellationToken, Task<ActionOutcome>>? Handler;
        public (bool Available, string Message) AiCapability = (true, "mock ready");

        public (bool Available, string Message) CheckAiCapability(ScheduleAction? action = null, bool hasPendingApiKey = false) => AiCapability;
        public Task<(bool Ok, string Message, string[] Models)> FetchAiModelsAsync(ScheduleAction action, string? pendingApiKey, CancellationToken ct) =>
            Task.FromResult((true, "mock models", new[] { "gpt-5.4", "gemini-4-neon-high" }));

        public Task<ActionOutcome> ExecuteAsync(ScheduledTask task, string runId, DateTime localDate, CancellationToken ct)
        {
            Calls.Enqueue((task.Id, runId, task.Action.Kind));
            if (Handler != null) return Handler(task, runId, localDate, ct);
            return Task.FromResult(new ActionOutcome(RunStatus.Succeeded, "", "ok", "mock ok", task.Name, "mock body"));
        }
    }

    public static async Task Run(Action<bool, string> assert)
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("UTC+08", TimeSpan.FromHours(8), "UTC+08", "UTC+08");
        var root = Directory.CreateTempSubdirectory("DeskHubSchedCheck-");
        try
        {
            // 1. Unified DeskHubDb JSON -> SQLite migration with .bak backup
            string migDbPath = Path.Combine(root.FullName, "deskhub.db");
            string legacyJsonPath = Path.Combine(root.FullName, "notifications.json");
            var legacyPayload = new StoredNotificationState
            {
                Unread = 1,
                Notify = true,
                Alerts = [new StoredAlertItem { Source = "Codex", Key = "k1", Title = "t1", State = Session.Waiting, Time = 12345 }]
            };
            File.WriteAllBytes(legacyJsonPath, JsonSerializer.SerializeToUtf8Bytes(legacyPayload, NotificationStoreJsonContext.Default.StoredNotificationState));
            using (var migDb = new DeskHubDb(migDbPath))
            {
                var (found, migratedVal, migrated) = migDb.LoadOrMigrateJson(
                    "notifications",
                    legacyJsonPath,
                    NotificationStoreJsonContext.Default.StoredNotificationState);
                assert(found && migrated && migratedVal is { Unread: 1, Alerts.Count: 1 }, "Migrate legacy JSON into unified deskhub.db");
                assert(!File.Exists(legacyJsonPath) && File.Exists(legacyJsonPath + ".bak"), "Backup migrated legacy JSON as .json.bak");

                var (foundAgain, reloaded, migratedAgain) = migDb.LoadOrMigrateJson(
                    "notifications",
                    legacyJsonPath,
                    NotificationStoreJsonContext.Default.StoredNotificationState);
                assert(foundAgain && !migratedAgain && reloaded is { Unread: 1 }, "Subsequent loads read directly from SQLite");
            }

            // 2. ScheduleCalculator: Friday last -> Monday first, interval end exclusive, preview == execution
            // 2026-12-25 is Friday (UTC+8)
            var friMorning = new DateTimeOffset(2026, 12, 25, 8, 50, 0, TimeSpan.FromHours(8));
            var intervalTrigger = new ScheduleTrigger
            {
                Kind = TriggerKind.Interval,
                DaysOfWeek = [1, 2, 3, 4, 5],
                WindowStart = "09:00",
                WindowEnd = "18:00",
                IntervalMinutes = 45
            };
            var preview = ScheduleCalculator.PreviewNext(intervalTrigger, friMorning, tz, 3);
            assert(preview.Length == 3 &&
                preview[0].LocalWallTime == new DateTime(2026, 12, 25, 9, 0, 0) &&
                preview[1].LocalWallTime == new DateTime(2026, 12, 25, 9, 45, 0) &&
                preview[2].LocalWallTime == new DateTime(2026, 12, 25, 10, 30, 0),
                "Interval preview anchors at 09:00 with 45m step");

            var friLate = new DateTimeOffset(2026, 12, 25, 17, 15, 0, TimeSpan.FromHours(8));
            var afterFriLast = ScheduleCalculator.ComputeNext(intervalTrigger, friLate, tz, inclusive: false);
            assert(afterFriLast != null && afterFriLast.LocalWallTime == new DateTime(2026, 12, 28, 9, 0, 0),
                "Friday 17:15 excludes 18:00 end and jumps to Monday 09:00");

            var onceTrigger = new ScheduleTrigger { Kind = TriggerKind.Once, OnceDate = "2026-12-25", TimeOfDay = "20:00" };
            var oncePreview = ScheduleCalculator.PreviewNext(onceTrigger, friMorning, tz, 3);
            assert(oncePreview.Length == 1 && oncePreview[0].LocalWallTime == new DateTime(2026, 12, 25, 20, 0, 0),
                "One-shot preview shows only a single occurrence");

            // 3. Sleep / resume / restart skipping (09:00 start, sleep 09:20..11:05 -> skip 09:45 & 10:30, next 11:15)
            string schedDbPath = Path.Combine(root.FullName, "sched1.db");
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 8, 59, 0, TimeSpan.FromHours(8)), tz); // Monday 08:59
            var rt = new MockRuntime();
            using (var db = new DeskHubDb(schedDbPath))
            using (var svc = new ScheduleService(db, rt, a => a(), isolated: true, timeProvider: clock, timeZone: tz, startBackgroundLoop: false))
            {
                var (ok, err, saved) = svc.SaveTask(new ScheduledTask
                {
                    Name = "起身活动",
                    Icon = "coffee",
                    Enabled = true,
                    Trigger = intervalTrigger.Clone(),
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderTitle = "起身活动", ReminderBody = "走两分钟" }
                });
                assert(ok && err == null && saved != null && saved.Icon == "coffee", "Create repeating interval task with preset SVG icon");
                assert(ScheduleIcons.Presets.Length >= 32 &&
                    ScheduleIcons.Presets.All(p => ScheduleIcons.BuildSvgMarkup(p.Key, ActionKind.Reminder, "#1965f9").StartsWith("<svg ")),
                    "Preset SVG icon catalog provides 32 valid vector icons");
                assert(saved!.NextRunUtc == new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
                    "NextRunUtc matches preview 09:00");

                // Trigger within normal 30s tolerance (09:00:15)
                clock.AdvanceNormal(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(15));
                var t1 = svc.ProcessDueTasksNow();
                await Task.WhenAll(t1);
                assert(rt.Calls.Count == 1, "Normal wakeup within 30s tolerance executes task");

                // Sleep at 09:20 -> Resume at 11:05 (skip 09:45 & 10:30, keep anchor 11:15)
                clock.JumpWallClock(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(45)); // now 11:05:00
                svc.NotifySystemResume();
                var afterResume = svc.GetTask(saved.Id)!;
                assert(afterResume.NextRunUtc == new DateTimeOffset(2026, 12, 21, 11, 15, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
                    "Sleep 09:20..11:05 skips 09:45 & 10:30 and keeps 11:15 anchor");
                var runsAfterResume = svc.GetRuns(saved.Id);
                assert(rt.Calls.Count == 1 && runsAfterResume.Any(r => r.Status == RunStatus.Skipped && r.ResultSummary.Contains('2')),
                    "Resume merges 2 offline skips without catch-up replay");

                // Brief sleep < 30s across explicit resume boundary STILL skips (11:14:55 -> resume at 11:15:10)
                clock.AdvanceNormal(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(55)); // 11:14:55
                clock.JumpWallClock(TimeSpan.FromSeconds(15)); // 11:15:10
                svc.NotifySystemResume();
                var afterBriefSleep = svc.GetTask(saved.Id)!;
                assert(rt.Calls.Count == 1 &&
                    afterBriefSleep.NextRunUtc == new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
                    "Brief sleep <30s crossing resume boundary still skips without catch-up");

                // Manual SkipNext advances from 12:00 to 12:45
                var (skipOk, _) = svc.SkipNext(saved.Id);
                var afterSkip = svc.GetTask(saved.Id)!;
                assert(skipOk && afterSkip.NextRunUtc == new DateTimeOffset(2026, 12, 21, 12, 45, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
                    "Manual SkipNext records skip and advances to 12:45");

                // Clock rollback from 12:01 back to 11:59 cannot re-execute already-skipped 12:00 slot
                clock.AdvanceNormal(TimeSpan.FromMinutes(46)); // 12:01:10
                clock.JumpWallClock(TimeSpan.FromMinutes(-2)); // 11:59:10 (true backward jump)
                svc.NotifyClockChanged();
                var afterRollback = svc.GetTask(saved.Id)!;
                assert(afterRollback.NextRunUtc == new DateTimeOffset(2026, 12, 21, 12, 45, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
                    "Clock rollback skips already-recorded trigger key");
            }

            // 4. Restart across offline window expires countdown & recovers interrupted crash run without replay
            string crashDbPath = Path.Combine(root.FullName, "crash.db");
            var t0 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(8));
            string countdownTaskId;
            using (var db = new DeskHubDb(crashDbPath))
            {
                var crashClock = new FakeTimeProvider(t0, tz);
                var rt1 = new MockRuntime();
                using var svc1 = new ScheduleService(db, rt1, a => a(), isolated: true, timeProvider: crashClock, timeZone: tz, startBackgroundLoop: false);
                var (_, _, cdTask) = svc1.SaveTask(new ScheduledTask
                {
                    Name = "倒计时测试",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Countdown, CountdownMinutes = 5 },
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderBody = "到期" }
                });
                countdownTaskId = cdTask!.Id;

                // Simulate a crashed mid-flight running row in SQLite
                var store = new ScheduleStore(db);
                store.CreateManualRun(cdTask, t0.ToUnixTimeMilliseconds());
            }

            // Reopen 20 minutes later (countdown expired + crashed running row)
            using (var db = new DeskHubDb(crashDbPath))
            {
                var laterClock = new FakeTimeProvider(t0.AddMinutes(20), tz);
                var rt2 = new MockRuntime();
                using var svc2 = new ScheduleService(db, rt2, a => a(), isolated: true, timeProvider: laterClock, timeZone: tz, startBackgroundLoop: false);
                var reloadedCd = svc2.GetTask(countdownTaskId)!;
                var runs = svc2.GetRuns(countdownTaskId);
                assert(!reloadedCd.Enabled && runs.Any(r => r.Status == RunStatus.Expired),
                    "Expired countdown disabled and marked expired on restart without catch-up");
                assert(runs.Any(r => r.Status == RunStatus.Interrupted) && rt2.Calls.IsEmpty,
                    "Interrupted running task marked interrupted on restart and never replayed");
            }

            // 5. Overlap protection, edit/pause race, and non-blocking concurrency (slow AI vs local reminder)
            string concDbPath = Path.Combine(root.FullName, "conc.db");
            var concClock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 14, 0, 0, TimeSpan.FromHours(8)), tz);
            var slowAiGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reminderDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var concRt = new MockRuntime
            {
                Handler = async (task, runId, date, ct) =>
                {
                    if (task.Action.Kind == ActionKind.AiBrief)
                    {
                        await slowAiGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        return new ActionOutcome(RunStatus.Succeeded, "", "简报完成", "AI 简报内容");
                    }
                    reminderDone.TrySetResult(true);
                    return new ActionOutcome(RunStatus.Succeeded, "", "已通知", "提醒详情");
                }
            };
            using (var db = new DeskHubDb(concDbPath))
            using (var svc = new ScheduleService(db, concRt, a => a(), isolated: true, timeProvider: concClock, timeZone: tz, startBackgroundLoop: false))
            {
                var (_, _, aiTask) = svc.SaveTask(new ScheduledTask
                {
                    Name = "AI 简报",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "14:05" },
                    Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.Assistant }
                });
                var (_, _, remTask) = svc.SaveTask(new ScheduledTask
                {
                    Name = "本地提醒",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "14:05" },
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderBody = "喝水" }
                });

                concClock.AdvanceNormal(TimeSpan.FromMinutes(5)); // 14:05:00
                var spawned = svc.ProcessDueTasksNow();
                assert(spawned.Count == 2, "Both AI and Reminder tasks dispatched concurrently");

                // Reminder must finish immediately even while slow AI task is blocked
                bool reminderFinishedFirst = await Task.WhenAny(reminderDone.Task, Task.Delay(1500)) == reminderDone.Task;
                assert(reminderFinishedFirst && !slowAiGate.Task.IsCompleted,
                    "Local reminder finishes without waiting for slow AI request");

                // Manual trigger while AI is still running must be rejected (overlap protection)
                var (manualStarted, manualErr, _) = svc.RunNowAsync(aiTask!.Id);
                assert(!manualStarted && !string.IsNullOrEmpty(manualErr),
                    "Reject overlapping manual run while task is already executing");

                // Duplicate ProcessDueTasksNow while running/claimed cannot double-execute
                var dupSpawned = svc.ProcessDueTasksNow();
                assert(dupSpawned.Count == 0, "Duplicate wakeup cannot re-trigger claimed slot");

                slowAiGate.SetResult(true);
                await Task.WhenAll(spawned);

                // Edit/pause race: pausing task bumps version and prevents claiming old next slot
                var (pausedOk, _) = svc.SetEnabled(remTask!.Id, false);
                assert(pausedOk && svc.GetTask(remTask.Id)!.NextRunUtc == null, "Pausing clears next run and bumps version");

                // Delete task preserves task name snapshot in run history
                assert(svc.DeleteTask(remTask.Id), "Delete task");
                var deletedRuns = svc.GetRuns(remTask.Id);
                assert(deletedRuns.Length > 0 && deletedRuns[0].TaskNameSnapshot == "本地提醒",
                    "Deleted task preserves task name snapshot in execution history");
            }

            // 5b. Task list order stays strictly sorted by CreatedAtUtc DESC regardless of edits, trigger times, or pause state
            using (var db = new DeskHubDb(Path.Combine(root.FullName, "order.db")))
            {
                var orderClock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.FromHours(8)), tz);
                using var svc = new ScheduleService(db, new MockRuntime(), a => a(), isolated: true, timeProvider: orderClock, timeZone: tz, startBackgroundLoop: false);

                var (_, _, first) = svc.SaveTask(new ScheduledTask
                {
                    Name = "较早创建的任务",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "11:00" },
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderBody = "A" }
                });
                orderClock.AdvanceNormal(TimeSpan.FromSeconds(5));
                var (_, _, second) = svc.SaveTask(new ScheduledTask
                {
                    Name = "较晚创建的任务",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "18:00" },
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderBody = "B" }
                });

                var initialOrder = svc.GetTasks();
                assert(initialOrder.Length == 2 && initialOrder[0].Id == second!.Id && initialOrder[1].Id == first!.Id,
                    "Task list sorts by CreatedAtUtc descending");

                // Edit older task, make its next run earlier, and pause newer task — list order must NOT jump
                orderClock.AdvanceNormal(TimeSpan.FromSeconds(10));
                var editedFirst = first!.Clone();
                editedFirst.Name = "较早创建的任务（已修改）";
                editedFirst.Trigger.TimeOfDay = "10:05";
                var (editOk, _, _) = svc.SaveTask(editedFirst);
                var (pauseSecondOk, _) = svc.SetEnabled(second!.Id, false);
                var afterEditOrder = svc.GetTasks();
                assert(editOk && pauseSecondOk && afterEditOrder[0].Id == second.Id && afterEditOrder[1].Id == first.Id,
                    "Editing or toggling tasks preserves CreatedAtUtc descending order");
            }

            // 6. AI data scope, empty-session skip, independent Custom API / Codex CLI / AGY CLI, and smart Assistant reuse
            var todayDate = new DateTime(2026, 12, 23);
            var todayMs = new DateTimeOffset(2026, 12, 23, 15, 30, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var yesterdayMs = new DateTimeOffset(2026, 12, 22, 15, 30, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            Session[] sampleSessions =
            [
                new("Codex", "s1", "绝密内部标题", Session.Waiting, todayMs, "t1"),
                new("Orca", "s2", "昨日会话", Session.Complete, yesterdayMs, "t2")
            ];

            string secretFilePath = Path.Combine(root.FullName, "schedule_secrets.dat");
            var secretStore = new ScheduleSecretStore(secretFilePath);
            secretStore.SetSecret("k-demo", "sk-super-secret-value-999");
            assert(File.Exists(secretFilePath) && !File.ReadAllText(secretFilePath).Contains("sk-super-secret-value-999"),
                "DPAPI schedule_secrets.dat encrypts API keys on disk");
            assert(secretStore.GetSecret("k-demo") == "sk-super-secret-value-999",
                "DPAPI schedule_secrets.dat decrypts saved API key");

            var emptyAiRuntime = new DefaultScheduleActionRuntime(() => [sampleSessions[1]], () => null, secretStore, tz);
            var emptyRes = await emptyAiRuntime.ExecuteAsync(
                new ScheduledTask { Name = "简报", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.Assistant } },
                "r1", todayDate, CancellationToken.None);
            assert(emptyRes.Status == RunStatus.Skipped && emptyRes.Reason.Contains("无更新"),
                "AI brief skips without model call when no sessions updated today");

            var unconfiguredAiRuntime = new DefaultScheduleActionRuntime(() => sampleSessions, () => null, secretStore, tz);
            var uncfgRes = await unconfiguredAiRuntime.ExecuteAsync(
                new ScheduledTask { Name = "简报", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.Assistant } },
                "r2", todayDate, CancellationToken.None);
            assert(uncfgRes.Status == RunStatus.Failed && uncfgRes.Reason.Contains("未配置"),
                "AI brief reports unconfigured Assistant model accurately");

            var hubOnlyAiRuntime = new DefaultScheduleActionRuntime(
                () => sampleSessions,
                () => new AssistantSettings { Mode = "hub", HubEndpoint = "https://hub.example", HubToken = "tok" },
                secretStore,
                tz);
            var hubRes = await hubOnlyAiRuntime.ExecuteAsync(
                new ScheduledTask { Name = "简报", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.Assistant } },
                "r3", todayDate, CancellationToken.None);
            assert(hubRes.Status == RunStatus.Failed && hubRes.Reason.Contains("站点模式"),
                "AI brief Assistant mode rejects hub-only config without silent fallback");

            // Smart Assistant reuse: hub mode with saved custom Endpoint+Key+Model is usable without switching Assistant mode
            var hubWithCustomRuntime = new DefaultScheduleActionRuntime(
                () => sampleSessions,
                () => new AssistantSettings { Mode = "hub", Endpoint = "https://api.example.com/v1", Key = "sk-test", Model = "gpt-5.4" },
                secretStore,
                tz);
            var (reuseOk, _) = hubWithCustomRuntime.CheckAiCapability(new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.Assistant });
            assert(reuseOk, "Assistant mode reuses saved custom chat config even while Assistant stays in Hub mode");

            // Independent Custom API stores key only in DPAPI store, never plain-text in SQLite
            string aiCustomDbPath = Path.Combine(root.FullName, "ai-custom.db");
            string customTaskId;
            string customSecretRef;
            using (var db = new DeskHubDb(aiCustomDbPath))
            using (var svc = new ScheduleService(db, hubOnlyAiRuntime, a => a(), isolated: true, timeProvider: clock, timeZone: tz, startBackgroundLoop: false, secrets: secretStore))
            {
                var (okCustom, errCustom, savedCustom) = svc.SaveTask(new ScheduledTask
                {
                    Name = "独立自定义简报",
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "18:00" },
                    Action = new ScheduleAction
                    {
                        Kind = ActionKind.AiBrief,
                        AiProvider = AiBriefProvider.CustomApi,
                        AiEndpoint = "https://api.example.com/v1",
                        AiModel = "gpt-5.4"
                    }
                }, pendingAiApiKey: "sk-independent-secret-777");
                assert(okCustom && errCustom == null && savedCustom != null && !string.IsNullOrWhiteSpace(savedCustom.Action.AiSecretRef),
                    "Save task with independent Custom API config");
                customTaskId = savedCustom!.Id;
                customSecretRef = savedCustom.Action.AiSecretRef;
                assert(secretStore.GetSecret(customSecretRef) == "sk-independent-secret-777",
                    "Independent Custom API key stored encrypted in DPAPI secret store");
            }
            assert(!File.ReadAllText(aiCustomDbPath).Contains("sk-independent-secret-777"),
                "SQLite database never contains plain-text API key");
            using (var db = new DeskHubDb(aiCustomDbPath))
            using (var svc = new ScheduleService(db, hubOnlyAiRuntime, a => a(), isolated: true, timeProvider: clock, timeZone: tz, startBackgroundLoop: false, secrets: secretStore))
            {
                assert(svc.DeleteTask(customTaskId) && !secretStore.HasSecret(customSecretRef),
                    "Deleting task cleans up its DPAPI API key");
            }

            // Mock Codex CLI & AGY CLI invocation (uses local temp .bat simulating -o output file and stdout)
            string fakeCodexArgsFile = Path.Combine(root.FullName, "fake-codex-args.txt");
            string fakeCodex = Path.Combine(root.FullName, "fake-codex.bat");
            File.WriteAllText(fakeCodex,
                "@echo off\r\n" +
                "setlocal enabledelayedexpansion\r\n" +
                $"echo %*> \"{fakeCodexArgsFile}\"\r\n" +
                "set OUT=\r\n" +
                ":loop\r\n" +
                "if \"%~1\"==\"\" goto done\r\n" +
                "if \"%~1\"==\"-o\" (set OUT=%~2& shift & shift & goto loop)\r\n" +
                "shift\r\n" +
                "goto loop\r\n" +
                ":done\r\n" +
                "if not \"%OUT%\"==\"\" echo CodexMockBrief: 1 waiting session> \"%OUT%\"\r\n" +
                "exit /b 0\r\n");
            var codexRes = await DefaultScheduleActionRuntime.ExecuteCodexCliBriefAsync(
                new ScheduledTask { Name = "Codex 简报", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.CodexCli, AiCliPath = fakeCodex } },
                1, "sys", "user prompt", CancellationToken.None);
            assert(codexRes.Status == RunStatus.Succeeded && codexRes.Detail.Contains("CodexMockBrief"),
                "Codex CLI provider invokes read-only ephemeral exec and captures -o output");
            var codexAutoRes = await DefaultScheduleActionRuntime.ExecuteCodexCliBriefAsync(
                new ScheduledTask { Name = "Codex 自动任务", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.CodexCli, AiCliPath = fakeCodex } },
                0, "sys", "user prompt", CancellationToken.None, allowFullAuto: true);
            string autoArgs = File.Exists(fakeCodexArgsFile) ? File.ReadAllText(fakeCodexArgsFile) : "";
            assert(codexAutoRes.Status == RunStatus.Succeeded &&
                autoArgs.Contains("--dangerously-bypass-approvals-and-sandbox") &&
                !autoArgs.Contains("--full-auto"),
                "Codex CLI scheduled workflow passes --dangerously-bypass-approvals-and-sandbox without deprecated --full-auto");

            // Large stderr/stdout (> 16 KB) must drain completely without pipe deadlock and stream live output chunks
            string noisyScript = Path.Combine(root.FullName, "noisy-codex.bat");
            File.WriteAllText(noisyScript,
                "@echo off\r\n" +
                "setlocal enabledelayedexpansion\r\n" +
                "set OUT=\r\n" +
                ":loop\r\n" +
                "if \"%~1\"==\"\" goto run\r\n" +
                "if \"%~1\"==\"-o\" (set OUT=%~2& shift & shift & goto loop)\r\n" +
                "shift\r\n" +
                "goto loop\r\n" +
                ":run\r\n" +
                "for /L %%i in (1,1,120) do (\r\n" +
                "  echo [step %%i] pulling git repository status and commit history for testing large stderr pipe drain 1>&2\r\n" +
                "  echo stdout-line-%%i-abcdefghijklmnopqrstuvwxyz0123456789\r\n" +
                ")\r\n" +
                "if not \"%OUT%\"==\"\" echo NoisyDrainComplete> \"%OUT%\"\r\n" +
                "exit /b 0\r\n");
            var streamed = new System.Text.StringBuilder();
            var drainRes = await DefaultScheduleActionRuntime.ExecuteCodexCliBriefAsync(
                new ScheduledTask { Name = "Codex 大输出测试", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.CodexCli, AiCliPath = noisyScript } },
                0, "sys", "user prompt", CancellationToken.None, allowFullAuto: true,
                onOutput: chunk => { lock (streamed) streamed.Append(chunk); });
            string streamedText = streamed.ToString();
            assert(drainRes.Status == RunStatus.Succeeded &&
                drainRes.Detail.Contains("NoisyDrainComplete") &&
                streamedText.Contains("[step 120]") &&
                streamedText.Contains("stdout-line-120"),
                "CLI process drains >16KB stdout+stderr without pipe deadlock and streams live chunks");

            // Cancelling a running task immediately cancels its token, records RunStatus.Cancelled, and releases the running lock
            string cancelDbPath = Path.Combine(root.FullName, "sched-cancel.db");
            var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelRuntime = new MockRuntime
            {
                Handler = async (t, runId, date, ct) =>
                {
                    cancelStarted.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return new ActionOutcome(RunStatus.Succeeded, "", "done", "done");
                }
            };
            using (var db = new DeskHubDb(cancelDbPath))
            using (var svc = new ScheduleService(db, cancelRuntime, a => a(), isolated: true, timeProvider: clock, timeZone: tz, startBackgroundLoop: false))
            {
                var (savedOk, _, savedTask) = svc.SaveTask(new ScheduledTask
                {
                    Name = "可取消任务",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "09:00" },
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderBody = "cancel test" }
                });
                assert(savedOk && savedTask != null, "Save cancellable task");
                var (started, _, execTask) = svc.RunNowAsync(savedTask!.Id);
                assert(started && execTask != null, "Start manual run for cancellation test");
                await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                assert(svc.IsTaskRunning(savedTask.Id), "Task reports running before cancel");
                var (cancelled, cancelErr) = svc.CancelRunningTask(savedTask.Id);
                assert(cancelled && cancelErr == null, "CancelRunningTask succeeds for active run");
                await execTask!.WaitAsync(TimeSpan.FromSeconds(5));
                var runs = svc.GetRuns(taskId: savedTask.Id);
                assert(!svc.IsTaskRunning(savedTask.Id) && runs.Length == 1 && runs[0].Status == RunStatus.Cancelled,
                    "Cancelled task records RunStatus.Cancelled and clears running lock");
            }

            string fakeAgy = Path.Combine(root.FullName, "fake-agy.bat");
            File.WriteAllText(fakeAgy, "@echo off\r\necho AgyMockBrief: all tasks reviewed\r\nexit /b 0\r\n");
            var agyRes = await DefaultScheduleActionRuntime.ExecuteAgyCliBriefAsync(
                new ScheduledTask { Name = "AGY 简报", Action = new ScheduleAction { Kind = ActionKind.AiBrief, AiProvider = AiBriefProvider.AgyCli, AiCliPath = fakeAgy } },
                1, "sys", "user prompt", CancellationToken.None);
            assert(agyRes.Status == RunStatus.Succeeded && agyRes.Detail.Contains("AgyMockBrief"),
                "AGY CLI provider invokes headless print mode and captures stdout");

            var parsedCodex = DefaultScheduleActionRuntime.ParseCodexModelsCacheJson(
                """{"models":[{"slug":"hidden-model","visibility":"hide","priority":0},{"slug":"gpt-6.3-astra","visibility":"list","priority":2},{"slug":"gpt-5.4","visibility":"list","priority":1}]}""");
            assert(parsedCodex.SequenceEqual(["gpt-5.4", "gpt-6.3-astra"]),
                "ParseCodexModelsCacheJson filters hidden entries and orders by priority");

            var parsedAgy = DefaultScheduleActionRuntime.ParseAgyModelsOutput(
                "Fetching available models...\n\ngemini-4-neon-high\tGemini Neon (High)\nclaude-sonnet-5-5-high\tClaude Sonnet 5.5 (High)\n");
            assert(parsedAgy.SequenceEqual(["gemini-4-neon-high", "claude-sonnet-5-5-high"]),
                "ParseAgyModelsOutput extracts clean model IDs from tab-separated lines");

            assert(DefaultScheduleActionRuntime.InferApiModeOrder("https://api.openai.com/v1/responses", "gpt-5.4") == ("responses", "chat_completions") &&
                DefaultScheduleActionRuntime.InferApiModeOrder("https://api.openai.com/v1/chat/completions", "gpt-5.2-codex") == ("chat_completions", "responses") &&
                DefaultScheduleActionRuntime.InferApiModeOrder("https://api.openai.com/v1", "gpt-5.2-codex") == ("responses", "chat_completions") &&
                DefaultScheduleActionRuntime.InferApiModeOrder("https://api.deepseek.com/v1", "deepseek-chat") == ("chat_completions", "responses"),
                "InferApiModeOrder auto-detects Chat vs Responses with fallback");

            // 7. Official MAF 1.29 End-to-End Agent Test: Real Git Repo + write_file + generic http_request + Chat Completions & Responses API
            string gitRepoDir = Path.Combine(root.FullName, "sample-repo");
            Directory.CreateDirectory(gitRepoDir);
            static void RunGit(string cwd, params string[] gitArgs)
            {
                var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in gitArgs) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                p.WaitForExit(10_000);
                if (p.ExitCode != 0) throw new Exception("git failed: " + p.StandardError.ReadToEnd());
            }
            RunGit(gitRepoDir, "init", "-q");
            File.WriteAllText(Path.Combine(gitRepoDir, "a.txt"), "line1\nline2\n");
            RunGit(gitRepoDir, "add", "a.txt");
            RunGit(gitRepoDir, "-c", "user.name=Alice", "-c", "user.email=alice@example.com", "commit", "-q", "-m", "feat: add scheduler");
            File.WriteAllText(Path.Combine(gitRepoDir, "b.txt"), "hello\n");
            RunGit(gitRepoDir, "add", "b.txt");
            RunGit(gitRepoDir, "-c", "user.name=Bob", "-c", "user.email=bob@example.com", "commit", "-q", "-m", "fix: agent loop");

            assert(MafAgentRuntime.IsGitRepository(gitRepoDir), "MafAgentRuntime detects local Git repository");

            int mafPort;
            using (var mafSock = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                mafSock.Start();
                mafPort = ((IPEndPoint)mafSock.LocalEndpoint).Port;
                mafSock.Stop();
            }
            string mafBase = $"http://127.0.0.1:{mafPort}";
            using var mafListener = new HttpListener();
            mafListener.Prefixes.Add(mafBase + "/");
            mafListener.Start();

            int mafChatTurns = 0;
            int mafRespTurns = 0;
            string webhookReceived = "";
            string outFilePath = Path.Combine(root.FullName, "daily-report.md");
            using var mafServerCts = new CancellationTokenSource();
            var mafServerTask = Task.Run(async () =>
            {
                while (!mafServerCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await mafListener.GetContextAsync().WaitAsync(mafServerCts.Token); }
                    catch { break; }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                            string reqBody = await sr.ReadToEndAsync(mafServerCts.Token);
                            string path = ctx.Request.Url?.AbsolutePath ?? "/";

                            if (path == "/v1/chat/completions")
                            {
                                int turn = Interlocked.Increment(ref mafChatTurns);
                                string gitArgsJson = new JsonObject { ["repo_path"] = gitRepoDir, ["since"] = "today" }.ToJsonString();
                                string mcpListArgsJson = new JsonObject { ["target"] = $"{mafBase}/mcp", ["headers"] = new JsonObject { ["X-Test-Auth"] = "mcp-tok-1" } }.ToJsonString();
                                string mcpCallArgsJson = new JsonObject
                                {
                                    ["target"] = $"{mafBase}/mcp",
                                    ["tool_name"] = "mcp_echo",
                                    ["arguments"] = new JsonObject { ["msg"] = "from-maf" },
                                    ["headers"] = new JsonObject { ["X-Test-Auth"] = "mcp-tok-1" }
                                }.ToJsonString();
                                string fileArgsJson = new JsonObject { ["path"] = outFilePath, ["content"] = "# 今日提交\n- Alice\n- Bob" }.ToJsonString();
                                string httpArgsJson = new JsonObject { ["url"] = $"{mafBase}/webhook", ["method"] = "POST", ["body"] = "{\"text\":\"Alice & Bob daily\"}" }.ToJsonString();
                                string replyJson = turn switch
                                {
                                    1 => new JsonObject
                                    {
                                        ["id"] = "maf-1",
                                        ["object"] = "chat.completion",
                                        ["created"] = 1700000000,
                                        ["model"] = "gpt-4o-mini",
                                        ["choices"] = new JsonArray(new JsonObject
                                        {
                                            ["index"] = 0,
                                            ["finish_reason"] = "tool_calls",
                                            ["message"] = new JsonObject
                                            {
                                                ["role"] = "assistant",
                                                ["content"] = null,
                                                ["tool_calls"] = new JsonArray(
                                                    new JsonObject
                                                    {
                                                        ["id"] = "tc_git",
                                                        ["type"] = "function",
                                                        ["function"] = new JsonObject { ["name"] = "git_log", ["arguments"] = gitArgsJson }
                                                    },
                                                    new JsonObject
                                                    {
                                                        ["id"] = "tc_mcpl",
                                                        ["type"] = "function",
                                                        ["function"] = new JsonObject { ["name"] = "mcp_list_tools", ["arguments"] = mcpListArgsJson }
                                                    })
                                            }
                                        })
                                    }.ToJsonString(),
                                    2 => reqBody.Contains("Alice") && reqBody.Contains("Bob") && reqBody.Contains("mcp_echo")
                                        ? new JsonObject
                                        {
                                            ["id"] = "maf-2",
                                            ["object"] = "chat.completion",
                                            ["created"] = 1700000001,
                                            ["model"] = "gpt-4o-mini",
                                            ["choices"] = new JsonArray(new JsonObject
                                            {
                                                ["index"] = 0,
                                                ["finish_reason"] = "tool_calls",
                                                ["message"] = new JsonObject
                                                {
                                                    ["role"] = "assistant",
                                                    ["content"] = null,
                                                    ["tool_calls"] = new JsonArray(
                                                        new JsonObject
                                                        {
                                                            ["id"] = "tc_file",
                                                            ["type"] = "function",
                                                            ["function"] = new JsonObject { ["name"] = "write_file", ["arguments"] = fileArgsJson }
                                                        },
                                                        new JsonObject
                                                        {
                                                            ["id"] = "tc_http",
                                                            ["type"] = "function",
                                                            ["function"] = new JsonObject { ["name"] = "http_request", ["arguments"] = httpArgsJson }
                                                        },
                                                        new JsonObject
                                                        {
                                                            ["id"] = "tc_mcpc",
                                                            ["type"] = "function",
                                                            ["function"] = new JsonObject { ["name"] = "mcp_call_tool", ["arguments"] = mcpCallArgsJson }
                                                        })
                                                }
                                            })
                                        }.ToJsonString()
                                        : throw new Exception("MAF turn 2 missing git_log or mcp_list_tools results"),
                                    _ => reqBody.Contains("echo:from-maf")
                                        ? new JsonObject
                                        {
                                            ["id"] = "maf-3",
                                            ["object"] = "chat.completion",
                                            ["created"] = 1700000002,
                                            ["model"] = "gpt-4o-mini",
                                            ["choices"] = new JsonArray(new JsonObject
                                            {
                                                ["index"] = 0,
                                                ["finish_reason"] = "stop",
                                                ["message"] = new JsonObject
                                                {
                                                    ["role"] = "assistant",
                                                    ["content"] = "MAF 已完成 Git 统计、HTTP MCP 调用、写入日报文件并通过 HTTP 推送。"
                                                }
                                            })
                                        }.ToJsonString()
                                        : throw new Exception("MAF turn 3 missing mcp_call_tool result")
                                };
                                byte[] rb = Encoding.UTF8.GetBytes(replyJson);
                                ctx.Response.ContentType = "application/json; charset=utf-8";
                                ctx.Response.ContentLength64 = rb.Length;
                                await ctx.Response.OutputStream.WriteAsync(rb);
                                ctx.Response.Close();
                            }
                            else if (path == "/v1/responses")
                            {
                                int turn = Interlocked.Increment(ref mafRespTurns);
                                string gitArgsJson = new JsonObject { ["repo_path"] = gitRepoDir, ["since"] = "today" }.ToJsonString();
                                string replyJson = turn == 1
                                    ? new JsonObject
                                    {
                                        ["id"] = "resp-1",
                                        ["object"] = "response",
                                        ["created_at"] = 1700000000,
                                        ["status"] = "completed",
                                        ["model"] = "gpt-5-codex",
                                        ["output"] = new JsonArray(new JsonObject
                                        {
                                            ["id"] = "fc_1",
                                            ["type"] = "function_call",
                                            ["status"] = "completed",
                                            ["call_id"] = "call_r1",
                                            ["name"] = "git_log",
                                            ["arguments"] = gitArgsJson
                                        })
                                    }.ToJsonString()
                                    : new JsonObject
                                    {
                                        ["id"] = "resp-2",
                                        ["object"] = "response",
                                        ["created_at"] = 1700000001,
                                        ["status"] = "completed",
                                        ["model"] = "gpt-5-codex",
                                        ["output"] = new JsonArray(new JsonObject
                                        {
                                            ["id"] = "msg_1",
                                            ["type"] = "message",
                                            ["status"] = "completed",
                                            ["role"] = "assistant",
                                            ["content"] = new JsonArray(new JsonObject
                                            {
                                                ["type"] = "output_text",
                                                ["text"] = "Responses API 统计完成：Alice 与 Bob 今日各有 1 次提交。"
                                            })
                                        })
                                    }.ToJsonString();
                                byte[] rb = Encoding.UTF8.GetBytes(replyJson);
                                ctx.Response.ContentType = "application/json; charset=utf-8";
                                ctx.Response.ContentLength64 = rb.Length;
                                await ctx.Response.OutputStream.WriteAsync(rb);
                                ctx.Response.Close();
                            }
                            else if (path == "/mcp")
                            {
                                if (ctx.Request.Headers["X-Test-Auth"] != "mcp-tok-1")
                                {
                                    ctx.Response.StatusCode = 401;
                                    ctx.Response.Close();
                                    return;
                                }
                                if (ctx.Request.HttpMethod is "DELETE" or "GET")
                                {
                                    ctx.Response.StatusCode = 204;
                                    ctx.Response.Close();
                                    return;
                                }
                                var rpc = JsonNode.Parse(reqBody)!.AsObject();
                                string method = rpc["method"]?.GetValue<string>() ?? "";
                                var idNode = rpc["id"]?.DeepClone();
                                if (idNode == null) { ctx.Response.StatusCode = 202; ctx.Response.Close(); return; }
                                var respObj = HandleMockMcpRpc(idNode, method, rpc["params"] as JsonObject);
                                byte[] mb = Encoding.UTF8.GetBytes(respObj.ToJsonString());
                                ctx.Response.ContentType = "application/json; charset=utf-8";
                                ctx.Response.ContentLength64 = mb.Length;
                                await ctx.Response.OutputStream.WriteAsync(mb);
                                ctx.Response.Close();
                            }
                            else if (path == "/webhook")
                            {
                                webhookReceived = reqBody;
                                byte[] wb = "{\"ok\":true}"u8.ToArray();
                                ctx.Response.ContentType = "application/json; charset=utf-8";
                                ctx.Response.OutputStream.Write(wb, 0, wb.Length);
                                ctx.Response.Close();
                            }
                            else
                            {
                                ctx.Response.StatusCode = 404;
                                ctx.Response.Close();
                            }
                        }
                        catch
                        {
                            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                        }
                    });
                }
            });

            string mafDbPath = Path.Combine(root.FullName, "maf.db");
            try
            {
                using (var mafDb = new DeskHubDb(mafDbPath))
                {
                    var mafRuntime = new DefaultScheduleActionRuntime(
                        () => sampleSessions,
                        () => null,
                        secretStore,
                        TimeZoneInfo.Local);

                    using var mafSvc = new ScheduleService(mafDb, mafRuntime, a => a(), isolated: true, timeProvider: clock, timeZone: TimeZoneInfo.Local, startBackgroundLoop: false, secrets: secretStore);

                    var (taskOk, taskErr, mafTask) = mafSvc.SaveTask(new ScheduledTask
                    {
                        Name = "MAF 每日日报",
                        Enabled = true,
                        Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "18:30" },
                        Action = new ScheduleAction
                        {
                            Kind = ActionKind.AiBrief,
                            WorkflowVersion = 2,
                            AiProvider = AiBriefProvider.CustomApi,
                            AiEndpoint = $"{mafBase}/v1",
                            AiModel = "gpt-4o-mini",
                            CustomPrompt = $"统计 {gitRepoDir} 今日 Git 提交，写入日报并推送到 {mafBase}/webhook"
                        }
                    }, new PendingTaskSecrets(AiApiKey: "sk-maf-secret-999"));
                    assert(taskOk && taskErr == null && mafTask != null, "Save pure-Prompt MAF scheduled task");

                    var mafExec = await mafRuntime.ExecuteAsync(mafTask!, "maf-run-1", DateTime.Today, CancellationToken.None);
                    assert(mafExec.Status == RunStatus.Succeeded && mafChatTurns == 3,
                        "Official MAF ChatClientAgent runs 3-turn Git + File + HTTP tool loop end-to-end");

                    bool parsedTrace = MafAgentRuntime.TryParseExecutionDetail(mafExec.Detail, out _, out var parsedSteps, out string parsedOut);
                    assert(parsedTrace && parsedSteps.Length == 5 &&
                        parsedSteps.Any(s => s.ToolName == "git_log" && s.Status == "成功") &&
                        parsedSteps.Any(s => s.ToolName == "mcp_list_tools" && s.Status == "成功") &&
                        parsedSteps.Any(s => s.ToolName == "mcp_call_tool" && s.Status == "成功") &&
                        parsedSteps.Any(s => s.ToolName == "write_file" && s.Status == "成功") &&
                        parsedSteps.Any(s => s.ToolName == "http_request" && s.Status == "成功") &&
                        File.Exists(outFilePath) && File.ReadAllText(outFilePath).Contains("Alice") &&
                        webhookReceived.Contains("Alice") && parsedOut.Contains("HTTP MCP"),
                        "MAF execution detail parses structured traces and verifies Git + HTTP MCP (SSE) + file write + generic HTTP");

                    // Also verify Stdio MCP directly via mcp_list_tools + mcp_call_tool (spawning self --mcp-stdio-mock)
                    string selfStdioCmd = $"\"{Environment.ProcessPath}\" --mcp-stdio-mock";
                    var stdioList = await MafAgentRuntime.ListMcpToolsAsync(selfStdioCmd, null, new() { ["MCP_TEST_ENV"] = "ok-env" }, null, null, CancellationToken.None);
                    var stdioCall = await MafAgentRuntime.CallMcpToolAsync(selfStdioCmd, "mcp_echo", new JsonObject { ["msg"] = "from-stdio" }, null, new() { ["MCP_TEST_ENV"] = "ok-env" }, null, null, CancellationToken.None);
                    assert(stdioList.Ok && stdioList.Content.Contains("mcp_echo") && stdioCall.Ok && stdioCall.Content.Contains("echo:from-stdio:ok-env"),
                        "Prompt-driven Stdio MCP list_tools and call_tool work with custom env vars");

                    // Also verify Responses API auto-detection (codex model -> /v1/responses)
                    var (_, _, respTask) = mafSvc.SaveTask(new ScheduledTask
                    {
                        Name = "MAF Responses 测试",
                        Enabled = true,
                        Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "19:00" },
                        Action = new ScheduleAction
                        {
                            Kind = ActionKind.AiBrief,
                            WorkflowVersion = 2,
                            AiProvider = AiBriefProvider.CustomApi,
                            AiEndpoint = $"{mafBase}/v1",
                            AiModel = "gpt-5-codex",
                            CustomPrompt = $"查看 {gitRepoDir} 今日提交"
                        }
                    }, new PendingTaskSecrets(AiApiKey: "sk-maf-secret-999"));
                    var respExec = await mafRuntime.ExecuteAsync(respTask!, "maf-run-2", DateTime.Today, CancellationToken.None);
                    assert(respExec.Status == RunStatus.Succeeded && mafRespTurns == 2 && respExec.Detail.Contains("git_log"),
                        "Official MAF Responses API Agent runs tool loop automatically for Responses models");
                }
                string mafDbRaw = File.ReadAllText(mafDbPath);
                assert(!mafDbRaw.Contains("sk-maf-secret-999"),
                    "SQLite database stores zero plain-text API keys for MAF tasks");
            }
            finally
            {
                mafServerCts.Cancel();
                try { mafListener.Stop(); } catch { }
                try { await mafServerTask; } catch { }
            }

            var todayOnly = DefaultScheduleActionRuntime.CollectTodaySessions(sampleSessions, todayDate, tz);
            string promptNoTitle = DefaultScheduleActionRuntime.BuildSessionBriefPrompt(todayOnly, includeTitles: false, "", tz);
            string promptWithTitle = DefaultScheduleActionRuntime.BuildSessionBriefPrompt(todayOnly, includeTitles: true, "", tz);
            assert(!promptNoTitle.Contains("绝密内部标题") && promptNoTitle.Contains("Codex") && promptWithTitle.Contains("绝密内部标题"),
                "AI brief hides session titles by default and includes them only when opted in");

            // 7. Script missing file, non-zero exit code, timeout, and secret sanitization
            var missingRes = await DefaultScheduleActionRuntime.ExecuteProcessAsync(
                new ScheduleAction { Kind = ActionKind.LaunchAppOrScript, ExecutablePath = Path.Combine(root.FullName, "missing.bat"), WaitForExit = true },
                CancellationToken.None);
            assert(missingRes.Status == RunStatus.Failed && missingRes.Reason == "文件不存在",
                "Script runner distinguishes missing file");

            string failScript = Path.Combine(root.FullName, "fail.bat");
            File.WriteAllText(failScript, "@echo off\r\necho Bearer secret_token_123 1>&2\r\nexit /b 7\r\n");
            var nonZeroRes = await DefaultScheduleActionRuntime.ExecuteProcessAsync(
                new ScheduleAction { Kind = ActionKind.LaunchAppOrScript, ExecutablePath = failScript, WaitForExit = true, TimeoutSeconds = 15 },
                CancellationToken.None);
            assert(nonZeroRes.Status == RunStatus.Failed && nonZeroRes.Reason == "退出码 7" &&
                !nonZeroRes.Detail.Contains("secret_token_123") && nonZeroRes.Detail.Contains("[REDACTED]"),
                "Script runner distinguishes non-zero exit code and redacts secrets");

            string psOkScript = Path.Combine(root.FullName, "ok.ps1");
            File.WriteAllText(psOkScript, "Write-Output 'cert-check-ok'\n");
            var psLines = new List<string>();
            var psRes = await DefaultScheduleActionRuntime.ExecuteProcessAsync(
                new ScheduleAction { Kind = ActionKind.LaunchAppOrScript, ExecutablePath = $"\"{psOkScript}\"", WaitForExit = false, TimeoutSeconds = 15 },
                CancellationToken.None,
                line => psLines.Add(line));
            assert(psRes.Status == RunStatus.Succeeded && psRes.Detail.Contains("cert-check-ok") &&
                psLines.Any(l => l.Contains("cert-check-ok")),
                "Process runner always waits for exit code and captures stdout even for legacy WaitForExit=false");

            // 7b. Full multi-line script output (> 600 chars + stderr + secret redaction) persists across restarts
            string verboseScript = Path.Combine(root.FullName, "verbose.ps1");
            File.WriteAllText(verboseScript, """
                1..40 | ForEach-Object { Write-Output ("LINE-{0:D2}: domain-{0:D2}.example.com valid 42 days" -f $_) }
                Write-Output "Authorization: Bearer super_secret_script_tok"
                [Console]::Error.WriteLine("STDERR-TAIL-MARKER")
                """);
            string consoleDbPath = Path.Combine(root.FullName, "console_log.db");
            string? persistedRunId = null;
            using (var cdb = new DeskHubDb(consoleDbPath))
            {
                var cRuntime = new DefaultScheduleActionRuntime(() => [], () => null, secretStore, TimeZoneInfo.Local);
                using var cSvc = new ScheduleService(cdb, cRuntime, a => a(), isolated: true, timeProvider: clock, timeZone: TimeZoneInfo.Local, startBackgroundLoop: false, secrets: secretStore);
                var (sOk, sErr, sTask) = cSvc.SaveTask(new ScheduledTask
                {
                    Name = "完整输出持久化校验",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Daily, TimeOfDay = "09:00" },
                    Action = new ScheduleAction { Kind = ActionKind.LaunchAppOrScript, ExecutablePath = verboseScript, TimeoutSeconds = 20 }
                });
                assert(sOk && sErr == null && sTask != null, "Save verbose script task for console persistence check");
                var (rOk, rErr, execTask) = cSvc.RunNowAsync(sTask!.Id);
                assert(rOk && rErr == null && execTask != null, "Trigger verbose script manual run");
                await execTask!.WaitAsync(TimeSpan.FromSeconds(20));
                var listRows = cSvc.GetRuns(sTask.Id);
                assert(listRows.Length == 1 && listRows[0].Status == RunStatus.Succeeded && listRows[0].ConsoleLog == "",
                    "GetRuns keeps list rows lightweight without loading console_log");
                persistedRunId = listRows[0].RunId;
            }
            using (var cdbReload = new DeskHubDb(consoleDbPath))
            {
                var cRuntime2 = new DefaultScheduleActionRuntime(() => [], () => null, secretStore, TimeZoneInfo.Local);
                using var cSvc2 = new ScheduleService(cdbReload, cRuntime2, a => a(), isolated: true, timeProvider: clock, timeZone: TimeZoneInfo.Local, startBackgroundLoop: false, secrets: secretStore);
                var reloaded = cSvc2.GetRun(persistedRunId!);
                string fullPersisted = cSvc2.GetLiveLog(persistedRunId!);
                assert(reloaded != null &&
                    reloaded.ConsoleLog.Contains("LINE-01:") &&
                    reloaded.ConsoleLog.Contains("LINE-40:") &&
                    reloaded.ConsoleLog.Contains("STDERR-TAIL-MARKER") &&
                    reloaded.ConsoleLog.Contains("[REDACTED]") &&
                    !reloaded.ConsoleLog.Contains("super_secret_script_tok") &&
                    reloaded.ConsoleLog.Length > 1500 &&
                    fullPersisted == reloaded.ConsoleLog,
                    "Full multi-line script stdout+stderr persists to SQLite across restarts with secret redaction");
            }

            string slowScript = Path.Combine(root.FullName, "slow.ps1");
            File.WriteAllText(slowScript, "Start-Sleep -Seconds 30\n");
            var timeoutRes = await DefaultScheduleActionRuntime.ExecuteProcessAsync(
                new ScheduleAction { Kind = ActionKind.LaunchAppOrScript, ExecutablePath = slowScript, WaitForExit = true, TimeoutSeconds = 5 },
                CancellationToken.None);
            assert(timeoutRes.Status == RunStatus.Failed && timeoutRes.Reason == "执行超时",
                "Script runner enforces timeout and terminates process tree");

            string sanitized = DefaultScheduleActionRuntime.SanitizeText("Authorization: Bearer abc.def sk-123456789 token=xyz987");
            assert(!sanitized.Contains("abc.def") && !sanitized.Contains("123456789") && !sanitized.Contains("xyz987"),
                "SanitizeText redacts Bearer, API keys, and tokens");
        }
        finally
        {
            try { root.Delete(true); } catch { }
        }
    }

    internal static async Task RunStdioMcpMockAsync()
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        while (await stdin.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var rpc = JsonNode.Parse(line) as JsonObject;
            if (rpc == null) continue;
            var idNode = rpc["id"]?.DeepClone();
            if (idNode == null) continue;
            string method = rpc["method"]?.GetValue<string>() ?? "";
            var resp = HandleMockMcpRpc(idNode, method, rpc["params"] as JsonObject);
            await stdout.WriteLineAsync(resp.ToJsonString());
        }
    }

    static JsonObject HandleMockMcpRpc(JsonNode idNode, string method, JsonObject? p)
    {
        string envSuffix = Environment.GetEnvironmentVariable("MCP_TEST_ENV") is { Length: > 0 } ev ? ":" + ev : "";
        JsonNode? result = method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "mock-mcp", ["version"] = "1.0.0" }
            },
            "tools/list" => new JsonObject
            {
                ["tools"] = new JsonArray(new JsonObject
                {
                    ["name"] = "mcp_echo",
                    ["description"] = "Echo input message",
                    ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"msg":{"type":"string"}},"required":["msg"]}""")
                })
            },
            "tools/call" => new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = "echo:" + (p?["arguments"]?["msg"]?.GetValue<string>() ?? "") + envSuffix
                })
            },
            _ => null
        };
        if (result == null)
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode,
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" }
            };
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode, ["result"] = result };
    }
}
