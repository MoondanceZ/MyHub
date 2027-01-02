using AwAUI;
using System.Security.Cryptography;
using AwAUI.UI;
using AwAUI.Platform;
using AwAUI.Imaging;
using DeskHub.Monitoring;
using DeskHub.Scheduling;
using DeskHub.Sessions;

namespace DeskHub;

internal sealed partial class Shell
{
    // Exercises AwAUI itself. No system keyboard/mouse injection or audio I/O.
    internal void Verify(TrayIcon? tray, Action restore, bool small, bool notifyTest, bool wide)
    {
        var host = window.Host!;
        var input = host.Root.Input;
        string dir = Path.GetFullPath("obj/verification");
        Directory.CreateDirectory(dir);
        using var log = new StreamWriter(Path.Combine(dir, wide ? "wide.log" : small ? "small.log" : "checks.log")) { AutoFlush = true };
        void Check(bool ok, string name)
        {
            log.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) Environment.ExitCode = 2;
        }
        void Frame() { host.RunFrame(); host.RunFrame(); }
        void Save(string file, float? dpi = null)
        {
            Frame();
            var shot = host.CaptureSnapshot(dpi) ?? throw new InvalidOperationException(file);
            File.WriteAllBytes(Path.Combine(dir, file + ".png"), PngCodec.Encode(shot));
            log.WriteLine($"{file} {shot.Width}x{shot.Height} at {host.ContentScale}");
        }
        int tick = 0;
        void Pointer(int x, int y, bool down)
        {
            var ev = new RawPointerEvent(down ? RawPointerEventType.Down : RawPointerEventType.Up, PointerType.Mouse, 1,
                new Point(x, y), PointerButtons.Left, down ? PointerButtons.Left : PointerButtons.None,
                KeyModifiers.None, TimeSpan.FromMilliseconds(++tick * 300), 0, 0, 0, false);
            input.DispatchPointer(ev);
            Frame();
        }
        void ClickAt(int x, int y) { Pointer(x, y, true); Pointer(x, y, false); }
        void VerifyTransfers(string prefix)
        {
            // Bridge page now focuses purely on audio; verify standalone Transfer Hub (page 9) and Device Management tabs.
            Go(9);
            var image = Path.Combine(dir, prefix + "bridge.png");
            var tempKeepFile = Path.Combine(dir, prefix + "keep-me.txt");
            var tempDeleteFile = Path.Combine(dir, prefix + "delete-me.txt");
            File.WriteAllText(tempKeepFile, "temp-keep-payload");
            File.WriteAllText(tempDeleteFile, "temp-delete-payload");
            var files = mobile.OfferPcFiles([image, tempKeepFile, tempDeleteFile]);
            Invalidate(); Frame();
            Check(mobile.RecentTransfers.Length >= files.Length, prefix + " transfer hub records offered files");
            if (prefix == "")
            {
                Save("transfer-hub", 1f);
                OpenTransferContextMenu(files[0].Id, 520, 320);
                Frame();
                Save("transfer-context-menu", 1f);
                CloseTransferContextMenu();
                transferSelectMode = true;
                selectedTransferIds.Add(files[0].Id);
                selectedTransferIds.Add(files[2].Id);
                Invalidate(); Frame();
                Save("transfer-multiselect", 1f);
                ExitTransferSelectMode();
                Invalidate(); Frame();

                var recOnly = mobile.DeleteTransfers([files[1].Id], deleteLocalFiles: false);
                Check(recOnly.RemovedRecords == 1 && recOnly.DeletedFiles == 0 && File.Exists(tempKeepFile), "delete transfer record only preserves local file");
                var withFile = mobile.DeleteTransfers([files[2].Id], deleteLocalFiles: true);
                Check(withFile.RemovedRecords == 1 && withFile.DeletedFiles == 1 && !File.Exists(tempDeleteFile), "delete transfer with local file removes disk file");
                try { if (File.Exists(tempKeepFile)) File.Delete(tempKeepFile); } catch { }

                GoDeviceCategory(DevCatAccess); Frame(); Save("devices-mobile", 1f);
                GoDeviceCategory(DevCatCloud); Frame(); Save("devices-cloud", 1f);
                GoDeviceCategory(DevCatEsp32); Frame();

                // Verify Clipboard management page (page 10), search, pin, settings modal, back-to-top state, and dark mode
                Go(10);
                var c1 = clipboard.CaptureText("dotnet publish DeskHub/DeskHub.csproj -c Release -r win-x64 -p:PublishAot=true");
                var c2 = clipboard.CaptureText("https://cloudhub.example.com:8095/admin — CloudHub 远程中枢");
                clipboard.RecordFromPhone("快递取件码：7-2-3048，菜鸟驿站南门货架", "Xiaomi 14 Ultra", autoPaste: false);
                for (int ci = 0; ci < 8; ci++) clipboard.CaptureText($"剪贴板历史测试条目 #{ci + 1} · 滚动回顶验证");
                Check(c1 != null && c2 != null && clipboard.TotalCount >= 11, "Clipboard page populates isolated history");
                clipboard.TogglePin(c1!.Id);
                Check(clipboard.PinnedCount == 1 && clipboard.Entries[0].Id == c1.Id, "Clipboard pin moves entry to top");
                Check(mobile.ClipboardHistory.Length == 5 && mobile.LatestClipboard != null, "Transfer hub clipboard capsule backed by unified ClipboardService");
                showClipBackTop = true;
                Invalidate(); Frame();
                Save("clipboard", 1f);
                OpenClipboardSettings();
                Frame();
                Save("clipboard-settings", 1f);
                CloseClipboardModals();
                // Verify unified image preview lightbox (works for both Transfer Hub & Clipboard) and Esc closing without focus
                OpenFileImagePreview(image, "bridge.png", new FileInfo(image).Length, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Check(clipZoom.Bitmap != null && clipImagePreview is { Width: > 0, Height: > 0 }, "Unified image preview loads high-res bitmap and dimensions");
                Invalidate(); Frame();
                Save("clipboard-lightbox", 1f);
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Equal, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), "+");
                Frame();
                Check(clipZoom.Zoom > 1.1 && clipZoom.PercentText != "100%", "Keyboard + zooms unified lightbox");
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Digit0, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), "0");
                Frame();
                Check(Math.Abs(clipZoom.Zoom - 1.0) < 0.01 && clipZoom.PercentText == "100%", "Keyboard 0 resets unified lightbox zoom");
                // Clear focus (simulating clicking canvas/thumbnail) and press Esc
                host.Root.FocusManager.ClearFocus();
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), null);
                Frame();
                Check(!HasClipboardModal && page == 10, "Escape closes image preview lightbox even without element focus and stays on current page");

                // Verify Transfer Hub image preview opens unified lightbox (including long filename truncation) and Esc returns to Transfer Hub
                Go(9);
                Frame();
                OpenFileImagePreview(image, "Screenshot_2026-12-22-01-08-01-989_com.netease.uuremote_very_long_filename_overflow_check.jpg", new FileInfo(image).Length, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Check(clipZoom.Bitmap != null && HasClipboardModal, "Transfer Hub opens same unified image preview");
                Frame();
                Save("transfer-lightbox", 1f);
                host.Root.FocusManager.ClearFocus();
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), null);
                Frame();
                Check(!HasClipboardModal && page == 9, "Escape closes Transfer Hub image preview and stays on Transfer Hub");
                Go(10);
                Frame();
                voice.SetTheme("dark");
                Invalidate(); Frame();
                Save("clipboard-dark", 1f);
                voice.SetTheme("light");
                showClipBackTop = false;
                int cleared = clipboard.ClearUnpinned();
                Check(cleared >= 10 && clipboard.TotalCount == 1 && clipboard.PinnedCount == 1, "Clipboard clear unpinned preserves pinned entries");
                clipboard.DeleteEntry(c1.Id);
                Check(clipboard.TotalCount == 0, "Clipboard delete removes final entry");

                // Verify Scheduled Task Center page (page 11), SVG icon drawer, Esc closing, notification route, and dark mode
                Go(11);
                var (_, _, st1) = schedules.SaveTask(new ScheduledTask
                {
                    Name = "起身活动",
                    Icon = "coffee",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Interval, DaysOfWeek = [1, 2, 3, 4, 5], WindowStart = "09:00", WindowEnd = "18:00", IntervalMinutes = 45 },
                    Action = new ScheduleAction { Kind = ActionKind.Reminder, ReminderTitle = "起身活动", ReminderBody = "站起来走两分钟" }
                });
                var (_, _, st2) = schedules.SaveTask(new ScheduledTask
                {
                    Name = "每日研发日报",
                    Icon = "sparkles",
                    Enabled = true,
                    Trigger = new ScheduleTrigger { Kind = TriggerKind.Weekdays, DaysOfWeek = [1, 2, 3, 4, 5], TimeOfDay = "18:30" },
                    Action = new ScheduleAction
                    {
                        Kind = ActionKind.AiBrief,
                        WorkflowVersion = 2,
                        AiProvider = AiBriefProvider.CustomApi,
                        AiEndpoint = "https://api.openai.com/v1",
                        AiModel = "gpt-5-mini",
                        CustomPrompt = "对 D:\\Workspace\\MyHub 执行 git fetch，统计今天所有分支的提交记录并按成员整理工作日志。"
                    }
                }, new PendingTaskSecrets(AiApiKey: "sk-smoke-demo"));
                Check(st1 != null && st2 != null && schedules.GetTasks().Length >= 2, "Schedule page creates isolated tasks with SVG icons");
                Invalidate(); Frame();
                Save("schedule", 1f);
                OpenNewScheduleDrawer();
                if (scheduleDraft != null)
                {
                    scheduleDraft.Action.Kind = ActionKind.LaunchAppOrScript;
                    ApplyScheduleExecutablePath(scheduleDraft.Action, "\"D:\\Tools\\Invoke-CertExpiryReminder.ps1\"", fromPicker: false);
                    Check(scheduleDraft.Action.ExecutablePath == "D:\\Tools\\Invoke-CertExpiryReminder.ps1",
                        "Pasting quoted .ps1 path strips surrounding quotes");

                    scheduleDraft.Name = "每日研发日报";
                    scheduleDraft.Icon = "sparkles";
                    scheduleDraft.Action.Kind = ActionKind.AiBrief;
                    scheduleDraft.Action.WorkflowVersion = 2;
                    scheduleDraft.Action.AiProvider = AiBriefProvider.CustomApi;
                    scheduleDraft.Action.AiEndpoint = "https://api.openai.com/v1";
                    scheduleDraft.Action.AiModel = "gpt-5-mini";
                    scheduleDraft.Action.CustomPrompt = "请对 D:\\Workspace\\MyHub 执行 git fetch，统计今天所有分支的提交记录（排除 merge commit），按成员整理工作日志和代码增删行数。";
                }
                Invalidate(); Frame();
                Save("schedule-drawer", 1f);
                showScheduleIconPicker = true;
                Invalidate(); Frame();
                Save("schedule-icon-picker", 1f);
                host.Root.FocusManager.ClearFocus();
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), null);
                Frame();
                Check(!showScheduleIconPicker && showScheduleDrawer, "First Escape closes icon picker popup while keeping drawer open");
                host.Root.FocusManager.ClearFocus();
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), null);
                Frame();
                Check(!HasScheduleModal && page == 11, "Second Escape closes schedule drawer without element focus");
                scheduleDetailRun = new TaskRun
                {
                    RunId = "smoke-trace",
                    TaskId = st2!.Id,
                    TaskNameSnapshot = "每日研发日报",
                    IsManual = false,
                    PlannedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    StartedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    EndedAtUtc = DateTimeOffset.UtcNow.AddSeconds(4.2).ToUnixTimeMilliseconds(),
                    Status = RunStatus.Succeeded,
                    ResultSummary = "执行完成（3 步）",
                    DetailText = MafAgentRuntime.FormatExecutionDetail(
                        [
                            new MafToolTrace(1, "git_fetch", "repo=\"MyHub\"", "成功", 1200, "已同步远程提交"),
                            new MafToolTrace(2, "git_log", "repo=\"MyHub\", since=\"today\"", "成功", 110, "6 条提交 · 2 位成员"),
                            new MafToolTrace(3, "write_file", "path=\"2026-12-23-daily.md\"", "成功", 15, "写入 318 字符")
                        ],
                        "自定义 API · gpt-5-mini (Chat)",
                        "已完成今日 Git 提交统计并保存日报：\n\n• 张三（4 次提交，+312 / -48 行）：完成 DeskHub 定时任务 MAF 编排接入。\n• 李四（2 次提交，+95 / -21 行）：优化 ESP32 桌面屏离线缓存与语音通道重连逻辑。")
                };
                Invalidate(); Frame();
                Save("schedule-trace-modal", 1f);
                scheduleDetailRun = null;
                sessionActivityKey = "Orca|1";
                sessionActivityLoading = false;
                sessionActivitySnap = new SessionActivitySnapshot(
                    "Orca|1",
                    "Orca",
                    true,
                    "支持计划模式确认或直接发送回复（官方 Orca CLI）；原生选择弹窗请切远程桌面。",
                    [
                        new SessionActivityEntry("command", "执行命令", "dotnet build DeskHub/DeskHub.csproj", "Build succeeded.", "done", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    ],
                    [new SessionFileDiff("SessionPage.cs", "DeskHub/SessionPage.cs", 4, 4, "@@ -1 +1 @@\n-old\n+new")],
                    true,
                    false,
                    ["继续完成构建并验证"]);
                Invalidate(); Frame();
                Save("session-activity-modal", 1f);
                host.Root.FocusManager.ClearFocus();
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), null);
                Frame();
                Check(!HasSessionActivityModal && page == 11, "Escape closes session activity modal without element focus");
                voice.SetTheme("dark");
                Invalidate(); Frame();
                Save("schedule-dark", 1f);
                voice.SetTheme("light");
                NavigateFromNotification("schedule");
                Check(page == 11, "Notification payload routes to Scheduled Task Center");
                schedules.DeleteTask(st1!.Id);
                schedules.DeleteTask(st2!.Id);

                // Verify Remote PC tab inside Device Management, AllowRemoteControl & LAN discovery toggles, match code parsing, pair modal, Esc closing, and dark mode
                GoDeviceCategory(DevCatRemote);
                Check(page == 3 && deviceCategory == DevCatRemote, "Remote PC opens inside Device Management tab");
                Check(remotePc.PairedHosts.Length >= 1, "Remote PC page loads isolated demo paired host");
                Check(mobile.AllowRemoteControl, "AllowRemoteControl defaults to enabled");
                mobile.SetAllowRemoteControl(false);
                Check(!mobile.AllowRemoteControl, "AllowRemoteControl toggle disables cleanly");
                mobile.SetAllowRemoteControl(true);
                Check(mobile.AllowRemoteControl, "AllowRemoteControl toggle re-enables cleanly");
                Check(!mobile.LanDiscoveryEnabled && !remotePc.LanDiscoveryEnabled, "LAN discovery defaults to disabled");
                remotePc.SetLanDiscoveryEnabled(true);
                Check(mobile.LanDiscoveryEnabled && remotePc.LanDiscoveryEnabled, "LAN discovery toggle enables cleanly");
                remotePc.SetLanDiscoveryEnabled(false);
                Check(!mobile.LanDiscoveryEnabled && !remotePc.LanDiscoveryEnabled, "LAN discovery toggle disables cleanly");
                Check(RemotePc.RemotePcService.TryParseMatchCode("a3f91c2b8e047d51-839201", out var parsedHid, out var parsedPin) &&
                      parsedHid == "a3f91c2b8e047d51" && parsedPin == "839201", "Remote match code parser extracts hostId and 6-digit PIN");
                Invalidate(); Frame();
                Save("remote-pc", 1f);
                OpenRemotePcPairModal(cloud: true);
                TryApplyRemoteMatchCode("a3f91c2b8e047d51-839201");
                Invalidate(); Frame();
                Save("remote-pc-pair-modal", 1f);
                host.Root.FocusManager.ClearFocus();
                input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Escape, KeyModifiers.None, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), null);
                Frame();
                Check(!HasRemotePcModal && page == 3 && deviceCategory == DevCatRemote, "Escape closes Remote PC pair modal without element focus");
                voice.SetTheme("dark");
                Invalidate(); Frame();
                Save("remote-pc-dark", 1f);
                voice.SetTheme("light");
                NavigateFromNotification("remote");
                Check(page == 3 && deviceCategory == DevCatRemote, "Notification payload routes to Device Management Remote PC tab");
            }
            else
            {
                try { if (File.Exists(tempKeepFile)) File.Delete(tempKeepFile); } catch { }
                try { if (File.Exists(tempDeleteFile)) File.Delete(tempDeleteFile); } catch { }
            }
            Go(2); Frame();
        }
        void SwipeAt(int x, int y, int dx, int dy)
        {
            Pointer(x, y, true);
            input.DispatchPointer(new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 1,
                new Point(x + dx, y + dy), PointerButtons.None, PointerButtons.Left,
                KeyModifiers.None, TimeSpan.FromMilliseconds(++tick * 300), 0, 0, 0, false));
            Frame();
            Pointer(x + dx, y + dy, false);
        }
        SpinWait.SpinUntil(() => telemetry.History.Length >= 3, 6000);
        Invalidate();
        if (notifyTest)
        {
            bool ok = DesktopToast.Show("ai-check", "DeskHub · 提醒测试", "AI 会话桌面提醒测试", "sessions", "sessions", silent: true);
            Check(ok, "Desktop notification accepted");
        }
        NavigateFromNotification("transfer");
        Check(page == 9 && transferFilter == 0 && transferQuery == "" && transferDeviceFilter == "", "Notification route transfer");
        NavigateFromNotification("clipboard");
        Check(page == 10 && clipFilter == 0 && clipQuery == "", "Notification route clipboard");
        NavigateFromNotification("device:phone");
        Check(page == 3 && deviceCategory == DevCatAccess, "Notification route device:phone");
        NavigateFromNotification("device");
        Check(page == 3 && deviceCategory == DevCatEsp32, "Notification route device");
        NavigateFromNotification("sessions");
        Check(page == 1, "Notification route sessions");
        Go(0);
        Check(model.DeviceMetric == Preview.Clock, "Default preview is clock and weather");
        bool liveWeather = Environment.GetCommandLineArgs().Contains("--weather-live");
        var forecast = liveWeather ? PreviewWeather.Download().GetAwaiter().GetResult() : null;
        long stamp = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var now = (uint)(stamp / 1000);
        var midnight = (now + 28800) / 86400 * 86400 - 28800;
        string dates = string.Join(",", Enumerable.Range(0, 7).Select(i => midnight + i * 86400));
        string example = $$$"""
            {"utc_offset_seconds":28800,"current":{"time":{{{now}}},"temperature_2m":17,"relative_humidity_2m":68,
            "is_day":1,"weather_code":2,"wind_speed_10m":1.8},"daily":{"time":[{{{dates}}}],"weather_code":[2,1,3,63,2,1,0],
            "temperature_2m_max":[19,21,18,14,17,20,19],"temperature_2m_min":[9,11,10,8,7,8,7]}}
            """;
        Check(!preview.Weather.LoadExample(example, now + 3600), "Reject stale weather");
        Check(preview.Weather.LoadExample(example, now), "Decode weather and forecast");
        Check(!preview.Weather.LoadExample(null, now), "Handle unavailable weather refresh");
        Check(preview.Weather.LoadExample(example, now), "Recover weather after outage");
        if (liveWeather)
            Check(preview.Weather.LoadExample(forecast, now), "Fetch and decode live county forecast");
        Session[] examples = [
            new("Orca", "1", "比较两款 AMOLED 开发板", Session.Running, stamp, "a", "Codex"),
            new("Antigravity", "2", "声音桥接与虚拟声卡测试", Session.Waiting, stamp, "b"),
            new("Codex", "3", "检查 Windows 托盘的消息提醒与后台运行状态及任务完成后的通知投递", Session.Complete, stamp, "c"),
            new("WorkBuddy", "4", "设备管理", Session.Stopped, stamp, "d"),
            new("DeepSeek Harness", "5", "工作区检查", Session.Ended, stamp, "e"),
            new("Codex", "6", "第六个会话", Session.Failed, stamp, "f"),
            new("Codex", "7", "设备配网验证", Session.Complete, stamp, "g")
        ];
        var quota = new Quota(null, 28, 98, 65);
        sessions.Update(examples, ["已连接", "已连接", "已连接", "已连接", "已连接"], [examples[2]], quota);
        if (wide)
        {
            sessions.MarkRead();
            sessions.Update([.. examples, new("Orca", "8", "检查触摸坐标", Session.Ended, stamp, "h"),
                new("WorkBuddy", "9", "配置桌面提醒", Session.Ended, stamp, "i")],
                ["已连接", "已连接", "已连接", "已连接", "已连接"], [], quota);
            Save("wide-overview", 1f);
            Go(1); Save("wide-ai", 1f);
            Go(8); Save("wide-assistant", 1f);
            assistantTab = AssistantTab.Role; Invalidate(); Save("wide-role", 1f);
            assistantTab = AssistantTab.Speech;
            showTrial = continuous = true;
            Invalidate();
            Save("wide-continuous", 1f);
            deviceTab = 2; GoDeviceCategory(DevCatEsp32); Save("wide-sync", 1f);
            Go(2); Save("wide-bridge", 1f);
            VerifyTransfers("wide-");
            return;
        }
        if (small)
        {
            Save("small");
            Go(1); Save("small-ai");
            Go(8); Save("small-assistant");
            assistantTab = AssistantTab.Role; Invalidate(); Save("small-role");
            assistantTab = AssistantTab.Speech; showTrial = true; Invalidate(); Save("small-trial");
            assistantTab = AssistantTab.Connection; showTrial = false;
            Go(2); Save("small-bridge");
            VerifyTransfers("small-");
            Go(5); Save("small-monitor");
            sessions.MarkRead();
            model.DeviceMetric = 4;
            GoDeviceCategory(DevCatRemote); Save("small-remote");
            GoDeviceCategory(DevCatEsp32); Save("small-screen");
            deviceTab = 2; Invalidate(); Save("small-sync");
            return;
        }
        Check(ShowingNotice, "Notice overlays weather");
        Check(sessions.LastNotice?.NoticeId == sessions.Directory.Number(examples[2]), "Notice matches completed session, not first row");
        Save("screen-notice-private");
        voice.SetSessionTitles(true);
        Invalidate();
        Save("screen-notice");
        voice.SetSessionTitles(false);
        Invalidate();
        Gesture(PanelImage.Touch(-1, 300, 240, 170, 240, 110));
        Check(!ShowingNotice && model.DeviceMetric == Preview.Clock, "Horizontal swipe dismisses the notice without losing the page");
        sessions.MarkRead();
        sessions.Update(examples, ["已连接", "已连接", "已连接", "已连接", "已连接"], [], quota);
        Check(!ShowingNotice && model.DeviceMetric == Preview.Clock, "Restore weather after notice");
        var question = examples[0] with { State = Session.Waiting, RequestId = "input", Questions = 2 };
        sessions.Update([question, .. examples.Skip(1)], sessions.Health, [question], quota);
        Check(ShowingNotice && sessions.Screen.HasPrompts && sessions.Screen.Finished == 0, "Pending input overlays weather without reporting completion");
        voice.SetSessionTitles(true);
        Invalidate();
        Save("screen-pending-input");
        voice.SetSessionTitles(false);
        sessions.Update(examples, sessions.Health, [], quota);
        Check(!ShowingNotice, "Answer dismisses the matching prompt even with another session waiting");
        sessions.MarkRead();
        Check(DemoPower && PreviewBattery(ActivePanel) == (128 | 73),
            "Offline clock shows the simulated charging battery");
        Save("overview");
        SwipeAt(1025, 413, 80, 0);
        Check(model.DeviceMetric == Preview.Settings, "Open settings by swiping on overview");
        Save("overview-settings", 1f);
        ClickAt(1025, 413);
        Check(model.DeviceMetric == Preview.Menu, "Tap settings cover on overview");
        SwipeAt(1025, 413, 0, 80);
        SwipeAt(1025, 413, -80, 0);
        Check(model.DeviceMetric == Preview.Clock, "Return to weather by swiping on overview");
        ClickAt(100, 199);
        Check(page == 8, "Navigate to assistant");
        trialText = "旧回答"; trialQuestion = "旧问题"; trialTimes = "旧耗时";
        trialStatus = "小米正在识别提问…";
        Frame();
        Check(trialQuestion == "旧问题" && trialText == "旧回答" && trialTimes == "旧耗时", "Keep previous pair during recognition");
        ShowQuestion("新问题");
        Check(trialQuestion == "新问题" && trialText == "" && trialTimes == "", "Clear old answer only after ASR");
        trialStatus = "等待提问";
        trialQuestion = trialText = "";
        Save("assistant", 1f);
        ClickAt(1100, 102);
        ClickAt(485, 187);
        Check(showTrial && speechTab && ExampleClip(0).Length > 48000 && ExampleClip(1).Length > 48000,
            "Open voice trial with both 24 kHz example clips");
        Save("assistant-trial", 1f);
        ClickAt(910, 157);
        Check(continuous && trialRun == null, "Selecting continuous mode does not open the microphone");
        using (var loop = trialRun = new CancellationTokenSource())
        {
            capturingVoice = true;
            micInput = new TrialInput(true);
            var speech = ExampleClip(0);
            for (int i = 0; i < 75; i++)
                micInput.Push(speech.AsSpan(i * TrialInput.FrameBytes, TrialInput.FrameBytes));
            trialStatus = "第 1 轮 · 检测到说话，停顿后发送";
            Invalidate();
            Save("assistant-continuous", 1f);
            ClickAt(771, 695);
            Check(loop.IsCancellationRequested && micInput == null && !capturingVoice && trialRun == null,
                "Stop continuous mode and remove live microphone meter");
        }
        using (var playback = trialRun = new CancellationTokenSource())
        {
            capturingVoice = true;
            CancelInput(window);
            Check(playback.IsCancellationRequested && trialRun == null, "Blur during playback prevents microphone restart");
        }
        EndTrial();
        Frame();
        ClickAt(767, 157);
        Check(!continuous, "Return to manual recording");
        Frame();
        Save("assistant-speech", 1f);
        ClickAt(400, 548);
        Save("assistant-voices", 1f);
        voiceSamples["冰糖"] = [1, 2];
        EditAssistant(draft! with { MimoVoice = "茉莉" });
        Frame();
        Check(Assistant.AssistantSettings.Voices.Distinct().Count() == 8 && draft!.MimoVoice == "茉莉" &&
            voiceSamples.ContainsKey("冰糖"), "Select MiMo voice without losing samples");
        using (var audition = previewRun = new CancellationTokenSource())
        {
            trialText = "保留上一轮回答";
            Frame();
            ClickAt(595, 548);
            Check(audition.IsCancellationRequested && previewRun == null && trialText == "保留上一轮回答",
                "Stop preview without clearing the conversation");
        }
        EditAssistant(draft! with { MimoKey = "temp", TtsKey = "temp" });
        EditAssistant(draft! with { MimoKey = "", TtsKey = "" });
        Frame();
        ClickAt(595, 548);
        Check(voiceSamples.Count == 0 && configError && previewRun == null, "Key change clears cache and missing key blocks preview");
        EditAssistant(draft! with { MimoVoice = "冰糖" });
        Frame();
        ClickAt(330, 698);
        ClickAt(1116, 101);
        Check(!showTrial && trialRun == null, "Leave idle voice trial");
        ClickAt(330, 140);
        Check(draft!.IsHubMode, "Switch to CloudHub site scheme");
        hubStatus = "已连接 · 系统桌面屏 (mimo-v2-flash / 冰糖) 32ms";
        hubError = false;
        Invalidate();
        Save("assistant-hub", 1f);
        hubStatus = "";
        ClickAt(530, 140);
        Check(!draft!.IsHubMode, "Return to custom three-stage scheme");
        ClickAt(580, 187);
        Check(assistantTab == AssistantTab.Role && draft!.Role.Prompt.Contains("亲切温暖的邻家伙伴"), "Default companion role");
        Save("assistant-role", 1f);
        ClickAt(350, 340);
        input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.End, KeyModifiers.Control, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), "End");
        Frame();
        Check(input.TextInputTarget?.SelectionFocus == draft!.Role.Prompt.Length, "Jump to end of long prompt");
        input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.Home, KeyModifiers.Control, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), "Home");
        Frame();
        Check(input.TextInputTarget?.SelectionFocus == 0, "Jump to start of long prompt");
        input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyA, KeyModifiers.Control, false, 0, TimeSpan.FromMilliseconds(++tick * 300)), "a");
        Frame();
        input.DispatchTextInput(Assistant.AssistantRole.Neighbor + "\n小岚");
        Frame();
        Check(draft!.Role.Prompt == Assistant.AssistantRole.Neighbor + "\n小岚", "Paste long multiline prompt with Chinese text");
        Save("role-end", 1f);
        ClickAt(485, 187);
        ClickAt(580, 187);
        Check(draft.Role.Prompt.Contains("小岚"), "Keep role across tabs");
        ClickAt(600, 273);
        Check(draft.Role.Prompt == Assistant.AssistantRole.Neighbor, "Restore built-in prompt");
        ClickAt(430, 235);
        ClickAt(355, 310);
        Check(draft.Role.Selected == 1 && draft.Role.Prompt == Assistant.AssistantRole.Brief, "Choose concise voice assistant");
        EditAssistant(draft with { Role = draft.Role with { Selected = 2 } });
        SaveAssistant();
        Check(configError && assistantTab == AssistantTab.Role, "Keep blank custom role in editor on validation error");
        EditAssistant(draft with { Role = new Assistant.AssistantRole() });
        Frame();
        ClickAt(390, 187);
        Check(asrTab, "Assistant ASR settings tab");
        Save("assistant-asr", 1f);
        TestAssistant(Assistant.Capability.Transcribe);
        Check(configError && asrTab && probeRun == null, "Missing ASR key blocks direct ASR probe");
        ClickAt(366, 404);
        input.DispatchTextInput(draft!.Key);
        Frame();
        Check(draft.MimoKey == draft.Key && draft.AsrKey == draft.Key && typingKey == null, "Paste shared key into ASR field");
        Save("assistant-key-shared", 1f);
        SaveAssistant();
        Check(savedMimoKey && savedKey && !configError, "Save same key for speech and chat");
        EditAssistant(draft! with { MimoKey = "demo-asr", AsrKey = "demo-asr" });
        SaveAssistant();
        Check(savedMimoKey && savedKey && !configError, "Save independent ASR key");
        ClickAt(290, 187);
        Check(assistantTab == AssistantTab.Connection, "Assistant connection tab");
        EditAssistant(draft! with { Endpoint = "https://other.example.com/v1" });
        Frame();
        Check(draft.Key == "" && !savedKey && draft.MimoKey == "demo-asr" && savedMimoKey, "Changing gateway only drops the gateway key");
        ClickAt(286, 525);
        Check(configError && probeRun == null, "Block empty API key before network");
        ClickAt(366, 404);
        input.DispatchTextInput("d");
        Frame();
        input.DispatchTextInput("e");
        Frame();
        Check(draft.Key == "de" && typingKey == "key", "Type a replacement in the password editor");
        ClickAt(366, 476);
        Check(typingKey == null && draft.Key == "de", "Leaving the field masks the unsaved key");
        ClickAt(366, 404);
        input.DispatchTextInput("demo-chat-replacement-4321");
        Frame();
        Check(draft.Key == "demo-chat-replacement-4321" && typingKey == null, "Paste over masked key without appending stars");
        ClickAt(330, 698);
        Check(savedKey && !configError && draft.Key == "demo-chat-replacement-4321", "Save assistant config in isolated UI");
        ClickAt(100, 251);
        Check(page == 2, "Navigate to bridge");
        Save("bridge");
        VerifyTransfers("");
        Check(voice.Listening && voice.Code != null, "Real listener and QR initialized");
        using var client = new System.Net.Sockets.TcpClient("127.0.0.1", voice.Port);
        var stream = client.GetStream();
        stream.ReadTimeout = 3000;
        var ack = new byte[32];
        stream.ReadExactly(ack);
        Check(ack.AsSpan(5).SequenceEqual("{\"type\":\"session-accepted\"}"u8), "Exact session greeting");
        Go(8);
        assistantTab = AssistantTab.Speech;
        showTrial = continuous = true;
        using (var ongoing = trialRun = new CancellationTokenSource())
        {
            capturingVoice = true;
            turn = 2;
            stream.Write("\u0001\0\0\0\u0014{\"type\":\"asr-start\"}"u8);
            Check(SpinWait.SpinUntil(() => voice.Talking, 2000), "Phone starts while trial is active");
            RefreshBridge();
            stream.Write("\u0001\0\0\0\u0013{\"type\":\"asr-stop\"}"u8);
            Check(SpinWait.SpinUntil(() => !voice.Talking, 2000), "Phone releases during trial");
            RefreshBridge();
            Check(!ongoing.IsCancellationRequested && trialRun == ongoing && turn == 2,
                "Phone push-to-talk keeps continuous trial and history alive");
            EndTrial();
        }
        Frame();
        ClickAt(1060, 147);
        Check(phoneMode && selectedPhone != null && phoneTrial == null, "Select connected phone without capturing");
        Save("assistant-phone", 1f);
        using (var active = trialRun = new CancellationTokenSource())
        {
            capturingVoice = true;
            phoneTrial = voice.OpenPhone(selectedPhone!)!;
            var pending = phoneTrial.Listen((s, active) => { trialStatus = s; phoneRecording = active; }, active.Token);
            stream.Write("\u0001\0\0\0\u0014{\"type\":\"asr-start\"}"u8);
            Check(SpinWait.SpinUntil(() => voice.Talking && phoneRecording, 2000), "Press phone for AI");
            for (int i = 0; i < 64; i++) stream.Write(new byte[] { 2, 0, 0, 0, 2, 0, (byte)(i % 10 * 11) });
            Thread.Sleep(60);
            RefreshBridge();
            Save("assistant-phone-active", 1f);
            ClickAt(761, 696);
            Check(active.IsCancellationRequested && phoneTrial == null && !phoneRecording, "Stop phone trial while held");
            stream.Write("\u0001\0\0\0\u0013{\"type\":\"asr-stop\"}"u8);
            Check(SpinWait.SpinUntil(() => !voice.Talking, 2000), "Release stops discarded phone turn");
        }
        assistantTab = AssistantTab.Connection;
        showTrial = continuous = phoneMode = false;
        Go(2);
        Frame();
        GoDeviceCategory(DevCatEsp32);
        Check(DemoPower, "A phone connection keeps round-screen demo power");
        Save("screen-demo-power", 1f);
        var request = "{\"type\":\"deskhub-monitor-v2\"}"u8;
        stream.Write([1, 0, 0, 0, (byte)request.Length]);
        stream.Write(request);
        byte[] screenFrame = new byte[31];
        stream.ReadExactly(screenFrame);
        Check(voice.DisplayCount == 1 && screenFrame.SequenceEqual(ScreenSummary.WithQuota(sessions.Screen.Snapshot, quota)), "AI screen initial state");
        byte[] monitorFrame = new byte[MonitorFrame.Size];
        stream.ReadExactly(monitorFrame);
        Check(voice.MonitorCount == 1 && telemetry.History.Any(r => monitorFrame.SequenceEqual(MonitorFrame.Encode(r))), "Monitor screen initial state");
        GoDeviceCategory(DevCatEsp32);
        Check(!voice.SyncSessionTitles, "Session title sync defaults off");
        var titleImage = ScreenTitle.Render(1, "测试设备会话 · DeskHub");
        Check(titleImage.Length == ScreenTitle.Size && titleImage.Skip(8).Any(b => b != 0), "Session title CJK rendering");
        Check(!DemoPower && PreviewBattery(ActivePanel) == 255, "Subscribed legacy screen hides demo power");
        Save("screen-connected", 1f);
        SwipeAt(250, 610, 180, 0);
        Check(string.IsNullOrEmpty(host.Root.Selection.SelectedText), "Non-selectable hint ignores drag selection");
        SwipeAt(554, 493, 115, 0);
        Check(host.Root.Selection.SelectedText.Contains("127.0.0.1"), "PC address allows drag selection");
        host.Root.Selection.Clear();
        SwipeAt(510, 361, 155, 0);
        Check(host.Root.Selection.SelectedText.Contains("ESP32-S3"), "Device summary allows drag selection");
        host.Root.Selection.Clear();
        Frame();
        ClickAt(836, 343);
        Check(model.DeviceMetric == Preview.Settings, "Choose settings from device list");
        ClickAt(1035, 343);
        Check(model.DeviceMetric == Preview.Menu, "Choose settings menu from device list");
        ClickAt(1035, 155);
        Check(model.DeviceMetric == Preview.Hourly, "Choose hourly weather from device list");
        ClickAt(830, 155);
        Check(model.DeviceMetric == Preview.Clock, "Choose clock from device list");
        ClickAt(652, 559);
        Check(voice.SyncSessionTitles, "Enable session titles");
        Save("screen-titles", 1f);
        ClickAt(652, 559);
        Check(!voice.SyncSessionTitles, "Disable session titles");
        void Swipe(int dx, int dy) => SwipeAt(455, 205, dx, dy);
        Swipe(0,-80);
        Check(model.DeviceMetric == Preview.Hourly, "Swipe up opens today hourly weather");
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Forecast, "Swipe left from hourly opens 5-day forecast");
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Forecast, "Forecast blocks further swipe left");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Hourly, "Swipe right from forecast returns to hourly");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Clock, "Swipe right from hourly returns to clock");
        ClickAt(455,205);
        Check(model.DeviceMetric == Preview.Hourly, "Tap clock opens hourly weather");
        Save("screen-hourly", 1f);
        ClickAt(455,205);
        Check(model.DeviceMetric == Preview.Forecast, "Tap hourly opens 5-day forecast");
        Save("screen-forecast", 1f);
        ClickAt(455,205);
        Check(model.DeviceMetric == Preview.Clock, "Tap forecast returns to clock");
        Swipe(-80,0);
        Check(model.DeviceMetric == 3, "Swipe clock to AI");
        Swipe(0,-80);
        Check((preview.Card >> 16) == 6, "Swipe up opens all sessions");
        uint firstAll = preview.Card;
        Swipe(-80,0);
        Check(model.DeviceMetric == 3 && (preview.Card >> 16) == 6 && preview.Card != firstAll, "Swipe left to next session");
        Swipe(80,0);
        Check(preview.Card == firstAll, "Swipe right to previous session");
        Swipe(0,80);
        Check(preview.Card == 0, "Swipe down from first session to overview");
        Swipe(0,80);
        Check(preview.Card == 0, "Swipe down on AI overview stays on overview");
        Swipe(0,-80);
        Check(preview.Card == firstAll, "Swipe up reopens first session");
        Swipe(80,0);
        uint lastAll = preview.Card;
        Check((lastAll >> 16) == 6 && lastAll != firstAll, "Right wraps from first session to last");
        Swipe(0,-80);
        Check(preview.Card == lastAll, "Up no longer pages in session details");
        Swipe(-80,0);
        Check(preview.Card == firstAll, "Left wraps from last session to first");
        Swipe(80,0);
        Check(preview.Card == lastAll, "Right wraps back to last session");
        Swipe(0,80);
        Check(preview.Card == 0, "Swipe down from last session to overview");
        Save("screen-ai", 1f);
        ClickAt(455,149);
        uint first = preview.Card;
        Check((first >> 16) == 1 && (ushort)first != 0, "Tap Codex including quota area");
        Save("screen-detail", 1f);
        Swipe(-80,0);
        Check((preview.Card >> 16) == 1 && preview.Card != first, "Left swipe stays inside chosen source");
        Swipe(80,0);
        Check(preview.Card == first, "Right swipe stays inside chosen source");
        Swipe(-80,0);
        Swipe(0,80);
        Check(preview.Card == 0, "Swipe down from second filtered session to AI overview");
        ClickAt(455,149);
        Check(preview.Card == first, "Reenter source on its first session");
        ClickAt(499,266);
        Check((preview.Card >> 16) == 1 && (ushort)preview.Card != (ushort)first, "Next Codex session");
        ClickAt(411,266);
        Check(preview.Card == first, "Previous Codex session");
        ClickAt(455,205);
        Check(preview.Card == 0, "Tap session to return");
        foreach (var (y, filter) in new[] { (186,2), (216,3), (240,4), (263,5), (119,6) })
        {
            ClickAt(455,y);
            Check((preview.Card >> 16) == filter && (ushort)preview.Card != 0, $"Tap AI row or header {filter}");
            ClickAt(455,205);
        }
        Swipe(-80,0);
        Check(model.DeviceMetric == 4, "Swipe AI to system");
        Save("screen-system", 1f);
        Swipe(0,80);
        Check(model.DeviceMetric == 4, "Swipe down stays on monitor overview");
        Swipe(0,-80);
        Check(model.DeviceMetric == 0, "Swipe up opens CPU regardless of starting row");
        Save("screen-cpu", 1f);
        Swipe(80,0);
        Check(model.DeviceMetric == 0, "Cannot swipe before CPU");
        foreach (var id in new[] { 2,1,5,5 })
        {
            Swipe(-80,0);
            Check(model.DeviceMetric == id, $"Swipe left within monitor to {id}");
        }
        Swipe(0,80);
        Check(model.DeviceMetric == 4, "Swipe down from network to monitor");
        ClickAt(416,261);
        foreach (var id in new[] { 1,2,0 })
        {
            Swipe(80,0);
            Check(model.DeviceMetric == id, $"Swipe right within monitor to {id}");
        }
        Swipe(0,80);
        Check(model.DeviceMetric == 4, "Swipe down from CPU to overview");
        foreach (var (x, y, id, next) in new[] { (455,151,0,2), (455,185,2,1), (455,219,1,5),
                                               (416,261,5,5), (493,261,5,5) })
        {
            ClickAt(x,y);
            Check(model.DeviceMetric == id, $"Tap monitor at {x},{y} opens hardware {id}");
            Swipe(0,80);
            Check(model.DeviceMetric == 4, $"Swipe down from hardware {id} returns to overview");
            ClickAt(x,y);
            Swipe(-80,0);
            Check(model.DeviceMetric == next, $"Left swipe after tapping {id} goes to {next}");
            ClickAt(455,205);
            Check(model.DeviceMetric == 4, "Tap detail to return to monitor");
        }
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Voice, "Swipe system to voice");
        foreach (int theme in new[] { 0, 1, 2, 3 })
        foreach (int view in new[] { Preview.Voice, Preview.Dictating })
        {
            int Tap(int x, int y) => PanelImage.Touch(view, x, y, x, y, 100, theme);
            Check(Tap(119, 407) == 0 && Tap(121, 407) == 8 && Tap(358, 407) == 8 &&
                Tap(360, 407) == 0 && Tap(124, 378) == 0, $"Compact dictation button bounds {theme}/{view}");
        }
        ClickAt(455,205);
        Check(model.DeviceMetric == Preview.Voice, "Tap on waveform does not start dictation");
        ClickAt(455,286);
        Check(model.DeviceMetric == Preview.Dictating, "Tap dictation button to simulate voice input");
        Save("screen-dictating", 1f);
        Swipe(-80,0);
        Swipe(0,-80);
        Gesture(4);
        Check(model.DeviceMetric == Preview.Dictating, "Simulated dictation locks navigation");
        Pointer(455,286,true);
        Check(model.DeviceMetric == Preview.Voice, "Stop on contact before pointer release");
        Pointer(495,286,false);
        Check(model.DeviceMetric == Preview.Voice, "Release after drift does not restart dictation");
        Swipe(0,80);
        Check(demo.Wave == 3 && model.DeviceMetric == Preview.Voice, "Swipe down on voice stays on dictation");
        Swipe(0,-80);
        Check(demo.Wave == 3 && model.DeviceMetric == Preview.Assistant, "Swipe voice up to assistant");
        Save("screen-standby", 1f);
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Assistant, "Standby blocks swipe left");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Assistant, "Standby blocks swipe right");
        Gesture(2);
        Check(model.DeviceMetric == Preview.Assistant, "Standby blocks horizontal wheel");
        ClickAt(455,205);
        Check(model.DeviceMetric == Preview.Assistant, "Tap outside button stays idle");
        ClickAt(455,250);
        Check(model.DeviceMetric == Preview.Listening, "Start button opens simulated listening");
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Listening, "Listening blocks swipe left");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Listening, "Listening blocks swipe right");
        Save("screen-listening", 1f);
        Swipe(0,80);
        Check(model.DeviceMetric == Preview.Voice, "Swipe assistant down to dictation");
        ClickAt(455, 205);
        Gesture(3); Gesture(4);
        Check(demo.Wave == 3 && model.DeviceMetric == Preview.Voice, "Voice never changes waveform style");
        Save("screen-voice", 1f);
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Settings, "Swipe voice to settings");
        Save("screen-cover", 1f);
        var coverSettings = demo;
        ClickAt(405, 168);
        Check(model.DeviceMetric == Preview.Menu && demo == coverSettings, "Cover sun tile opens brightness without a write");
        Gesture(8, 240, 264);
        Check(demo.Light == 50 && demo.Volume == coverSettings.Volume, "Cover shortcut changes only brightness");
        SwipeAt(455, 217, 94, 2);
        Check(model.DeviceMetric == Preview.Menu && demo.Light == 100 && demo.Volume == coverSettings.Volume,
            "Drag brightness beyond the right end without changing pages");
        SwipeAt(530, 217, -75, 0);
        Check(demo.Light is >= 48 and <= 52, "Drag brightness back to the middle");
        Gesture(8, 240, 264);
        Gesture(8, 240, 423);
        Check(model.DeviceMetric == Preview.Menu, "Brightness footer is inactive");
        SwipeAt(455, 150, 80, 0);
        Check(model.DeviceMetric == Preview.Settings, "Right swipe outside slider returns directly to cover");
        Frame();
        ClickAt(505, 168);
        Check(model.DeviceMetric == Preview.Menu, "Cover volume tile opens sound");
        Gesture(8, 240, 264);
        Check(demo.Volume == 50 && demo.Light == 50, "Cover shortcut adjusts muted volume");
        SwipeAt(455, 217, -96, 0);
        Check(model.DeviceMetric == Preview.Menu && demo.Volume == 0 && demo.Light == 50, "Drag volume left to mute");
        Swipe(0,80);
        Check(model.DeviceMetric == Preview.Settings, "Swipe down from sound shortcut returns to cover");
        demo = coverSettings;
        Invalidate(); Frame();
        Swipe(0,-80);
        Check(model.DeviceMetric == Preview.Menu, "Swipe up on the settings cover opens the menu");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Settings, "Swipe right from settings menu returns to cover");
        ClickAt(455, 275);
        Check(model.DeviceMetric == Preview.Menu, "Tap bottom All Settings pill opens settings menu");
        Save("screen-settings", 1f);
        Gesture(8,240,423);
        Check(model.DeviceMetric == Preview.Menu, "Settings footer has no hidden back action");
        Gesture(8,240,298);
        Gesture(8,240,354);
        Check(deviceTab == 0 && model.DeviceMetric == Preview.Menu, "PC address and Wi-Fi stay device-only in preview");
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Menu, "Settings menu stays open on left swipe");
        ClickAt(455, 290);
        ClickAt(455, 235);
        Save("screen-wave-settings", 1f);
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Menu, "Nested settings stay open on left swipe");
        ClickAt(455, 146);
        Check(demo.Wave == 0, "Select bars from settings");
        ClickAt(455, 230);
        Check(demo.Wave == 3, "Select Halo from settings");
        Swipe(80,0);
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Menu, "Right swipe returns from waveform through More to settings");
        ClickAt(455, 199);
        ClickAt(492, 244);
        Check(model.DeviceMetric == Preview.Schedule, "Preview scheduled sleep");
        Save("screen-schedule", 1f);
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Schedule, "Schedule ignores left swipe");
        var beforeBack = demo;
        ClickAt(455,179);
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Schedule, "Right swipe on time editor returns to schedule");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Menu && demo == beforeBack, "Right swipe on schedule returns to timeout without saving");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Menu, "Right swipe on timeout returns to settings");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Settings, "Right swipe on settings returns to cover");
        Swipe(-80,0);
        Check(model.DeviceMetric == Preview.Clock, "Swipe settings to clock");
        Swipe(80,0);
        Check(model.DeviceMetric == Preview.Settings, "Swipe home right to settings");
        Check(voice.Panels.Length == 0, "Old firmware does not accept settings");
        using (var device = new System.Net.Sockets.TcpClient("127.0.0.1", voice.Port))
        {
            var wire = device.GetStream();
            wire.ReadTimeout = 3000;
            wire.ReadExactly(ack);
            var sub = "{\"type\":\"deskhub-monitor-v3\"}"u8.ToArray();
            wire.Write([(byte)1,0,0,0,(byte)sub.Length, .. sub]);
            byte[] ReadPacket(byte type)
            {
                var h = new byte[5];
                for (int i = 0; i < 16; ++i)
                {
                    wire.ReadExactly(h);
                    byte[] body = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(1))];
                    wire.ReadExactly(body);
                    if (h[0] == type) return body;
                }
                throw new InvalidDataException();
            }
            var actual = new PanelSettings(65, 30, 2, true, false, 10, 1, true);
            byte[] report = [7,0,0,0,19,1,0,0,0,0,1,1,.. actual.Encode()];
            wire.Write(report);
            Check(SpinWait.SpinUntil(() => ActivePanel?.Settings == actual, 2000), "Read physical settings from v3 peer");
            Check(ActivePanel?.Battery == null, "Legacy screen has no battery estimate");
            void Battery(byte value, string expected)
            {
                wire.Write([11,0,0,0,2,1,value]);
                Check(SpinWait.SpinUntil(() => ActivePanel?.BatteryLabel == expected, 2000), $"Battery report {expected}");
            }
            Battery(254, "未接电池");
            Battery(255, "电量未知");
            Battery(0, "电量 0%");
            Battery(100, "电量 100%");
            Battery(128 + 73, "充电中 73%");
            SelectPreview(Preview.Clock);
            Save("screen-battery", 1f);
            Battery(9, "电量 9%");
            Check(!DemoPower && PreviewBattery(ActivePanel) == 9, "Physical battery replaces the sample");
            SelectPreview(Preview.Settings);
            Save("screen-low-battery", 1f);
            wire.Write([11,0,0,0,2,1,101]);
            wire.Write([11,0,0,0,2,2,51]);
            wire.Write(report);
            Check(ActivePanel is { Battery: 9, Revision: 1 }, "Reject corrupt power and preserve through settings refresh");
            Check(!voice.PhoneSources.Any(s => s.Label == ActivePanel?.Address), "Device excluded from mobile trial picker");
            assistantTab = AssistantTab.Connection;
            showTrial = continuous = phoneMode = false;
            GoDeviceCategory(DevCatEsp32);
            Invalidate(); Frame();
            ClickAt(914,110);
            Check(deviceTab == 1, "Open synchronized settings");
            Save("screen-edit",1f);
            var old = ActivePanel!;
            ClickAt(1139, 201);
            Check(ActivePanel?.Pending != 0, "Click brightness stepper to send change");
            Battery(45, "电量 45%");
            Check(ActivePanel?.Pending != 0 && ActivePanel?.Revision == 1, "Battery changes preserve pending writes");
            var command = ReadPacket(7);
            Check(command.Length == 19 && command[7] == 70 && command[5] == 1 && ActivePanel?.Settings.Light == 65,
                "Command carries revision and waits for acknowledgement");
            command[5] = 2; command[6] = 1;
            wire.Write([(byte)7,0,0,0,19,.. command]);
            Check(SpinWait.SpinUntil(() => ActivePanel?.Settings.Light == 70 && ActivePanel.Pending == 0, 2000), "Apply acknowledged settings");
            Check(ActivePanel?.Battery == 45, "Power preserved after settings acknowledgement");
            Check(!voice.WritePanel(old, actual), "Reject stale edits");
            Check(!voice.SetPanelTheme(ActivePanel!, 1), "Legacy firmware cannot accept theme writes");
            void ThemeReport(int theme)
            {
                var body = System.Text.Encoding.UTF8.GetBytes($$"""{"type":"deskhub-theme-v1","theme":{{theme}},"writable":true}""");
                wire.Write([1,0,0,0,(byte)body.Length,..body]);
                Check(SpinWait.SpinUntil(() => ActivePanel is { CanSetTheme: true } p && p.Theme == theme, 2000),
                    "Receive confirmed device theme " + theme);
                Invalidate(); Frame();
            }
            ThemeReport(0);
            var beforeTheme = ActivePanel!;
            SelectDevice(beforeTheme with { Id = -1, Address = "192.0.2.1" });
            Check(ActivePanel == null, "Never switch to an unrelated device on reconnect");
            SelectDevice(beforeTheme with { Id = -1 });
            pairingKey = "12345678";
            Invalidate(); Frame();
            Check(ActivePanel?.Id == beforeTheme.Id && chosenDevice == beforeTheme.Id && pairingKey == "",
                "Recover sole device by address after reconnect, clear previous pairing input");
            ClickAt(1052, 660);
            Check(ActivePanel is { Pending: not 0, Theme: 0 }, "Theme click waits for device");
            var updateTheme = ReadPacket(7);
            Check(updateTheme.Length == 19 && updateTheme[0] == 2 && updateTheme[5] == 2 &&
                updateTheme[6] == 1 && updateTheme[7] == 0 && updateTheme.Skip(8).All(b => b == 0), "Send only requested theme with revision");
            ThemeReport(1);
            command[1] = updateTheme[1]; command[2] = updateTheme[2];
            wire.Write([7,0,0,0,19,..command]);
            Check(SpinWait.SpinUntil(() => ActivePanel is { Pending: 0, Theme: 1, Battery: 45, Settings.Light: 70 }, 2000),
                "Theme saved without changing other settings");
            Check(!voice.SetPanelTheme(beforeTheme, 2), "Stale theme rejected");
            Invalidate(); Frame(); Save("screen-themes", 1f);
            Check(preview.Theme == 1, "Preview uses the confirmed mountain theme");
            foreach (int theme in new[] { 0, 1, 2, 3 })
            {
                int cy = theme == 3 ? 338 : 401;
                int Tap(int x, int y) => PanelImage.Touch(Preview.Assistant, x, y, x, y, 100, theme);
                Check(Tap(119, cy) == 0 && Tap(121, cy) == 8 && Tap(240, cy) == 8 &&
                    Tap(358, cy) == 8 && Tap(360, cy) == 0 && Tap(124, cy - 32) == 0,
                    $"Compact conversation button bounds {theme}");
            }
            preview.Control(Preview.Menu, actual, true, true, 406, 46);
            var pick = preview.Control(Preview.Menu, actual, true, true, 134, 338);
            Check(pick.Action == 5 && pick.Values == actual && preview.Theme == 1, "Preview menu requests white without optimistic updates");
            preview.ResetMenu();
            Check(preview.Control(Preview.Settings, actual, true, true, 120, 166).View == Preview.Menu &&
                preview.Control(Preview.Menu, actual, true, true, 240, 423).View == Preview.Menu &&
                preview.Control(Preview.Menu, actual, true, true, 54, 46).View == Preview.Settings,
                "Day settings use the circular header back button");
            preview.ResetMenu();
            ThemeReport(0);
            Check(!voice.RequestPair(ActivePanel!.Id,5), "Reject retired network pairing requests");
            (string Code, byte[] Key) DeviceCode(byte stage)
            {
                using var board = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                var q = board.ExportParameters(false).Q;
                byte[] opening = [stage, .. q.X!, .. q.Y!];
                wire.Write([8,0,0,0,33,12, .. SHA256.HashData(opening)]);
                var point = ReadPacket(8);
                Check(point.Length == 65 && point[0] == 7, "Fresh desktop pairing public key");
                using var desktop = ECDiffieHellman.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = point[1..33], Y = point[33..] }
                });
                byte[] salt = SHA256.HashData((byte[])[.. opening, .. point[1..]]);
                using var publicKey = desktop.PublicKey;
                var prk = HMACSHA256.HashData(salt, board.DeriveRawSecretAgreement(publicKey));
                var material = HMACSHA256.HashData(prk, (byte[])[.. "DeskHub.Pair.v2"u8,1]);
                ulong pin = 0;
                for (int i=16; i<24; i++) pin = (pin << 8) | material[i];
                wire.Write([8,0,0,0,65, .. opening]);
                Check(SpinWait.SpinUntil(() => ActivePanel?.PairStage == stage, 2000), "Device shows 8 digits");
                return ((pin % 100000000).ToString("D8"), material[..16]);
            }
            Check(PairExchange.Parse("0012 3456")==123456 && PairExchange.Parse("00000000")==0,
                "Leading zero and grouped code");
            foreach (string bad in new[]{"1234567","123456789","ab123456","12-345678","１２３４５６７８"})
            {
                bool rejected = false;
                try { PairExchange.Parse(bad); } catch (ArgumentException) { rejected = true; }
                Check(rejected, "Reject non-eight-digit code");
            }
            byte[] profileMsg = "{\"type\":\"deskhub-profile-v1\",\"mode\":\"hub\",\"host\":\"203.0.113.18:8095\"}"u8.ToArray();
            wire.Write([1, 0, 0, (byte)(profileMsg.Length >> 8), (byte)profileMsg.Length, .. profileMsg]);
            Check(SpinWait.SpinUntil(() => ActivePanel?.ProfileMode == "hub" && ActivePanel?.ProfileHost == "203.0.113.18:8095", 2000),
                "Device reports active CloudHub profile scheme and host");
            Check(ActivePanel is { SupportsSwitch: false, CanSwitch: false }, "Legacy report cannot enable remote switching");
            var pairSecret = RandomNumberGenerator.GetBytes(16);
            var switchId = ProfileSwitch.Remember(pairSecret, SwitchFolder);
            var switchKey = HMACSHA256.HashData(pairSecret, "DeskHub.Switch.v1"u8);
            Check(!ProfileSwitch.Available("../", SwitchFolder) && ProfileSwitch.Available(switchId, SwitchFolder),
                "Switch authorization belongs to a paired device");
            void Snapshot(string mode, bool dual)
            {
                string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                string address = mode == "hub" ? "203.0.113.18:8095" : "api.example.com";
                string json = $$"""
                    {"type":"deskhub-profile-v1","mode":"{{mode}}","host":"{{address}}","switchV1":true,"dual":{{(dual?"true":"false")}},"keyId":"{{switchId}}","nonce":"{{nonce}}"}
                    """;
                byte[] body = System.Text.Encoding.UTF8.GetBytes(json);
                wire.Write([1,0,0,(byte)(body.Length >> 8),(byte)body.Length,..body]);
                Check(SpinWait.SpinUntil(() => ActivePanel?.Challenge == nonce && ActivePanel.ProfileMode == mode, 2000),
                    "Receive round mode and refreshed switch challenge");
                Invalidate();
                Frame();
            }
            Go(8);
            Snapshot("hub", false);
            Check(ActivePanel is { Dual: false, CanSwitch: false }, "Missing second profile requires pairing");
            Snapshot("hub", true);
            Save("assistant-switch-site",1f);
            void SelectOther(byte op)
            {
                var before = ActivePanel!;
                ClickAt(1080,170);
                Check(ActivePanel is { Switching:true } && before.ProfileMode == ActivePanel.ProfileMode,
                    "Switch button waits for round acknowledgement");
                if (ActivePanel?.Switching != true) return;
                byte[] request = ReadPacket(8);
                Check(request.Length == 65 && request[0] == op &&
                    Convert.ToHexString(request.AsSpan(1,32)) == before.Challenge &&
                    HMACSHA256.HashData(switchKey,request.AsSpan(0,33)).AsSpan().SequenceEqual(request.AsSpan(33)),
                    "Authenticate direction and fresh nonce without retransmitting credentials");
                Check(!voice.SwitchProfile(before,request),"Reject duplicate switch before the reply");
            }
            SelectOther(15);
            Snapshot("custom",true);
            Check(ActivePanel is { Switching:false, SwitchFailed:false }, "Round confirms custom scheme");
            Save("assistant-switch-custom",1f);
            SelectOther(14);
            Snapshot("custom",true);
            Check(ActivePanel is { Switching:false, SwitchFailed:true }, "Rejected switch retains actual scheme");
            SelectOther(14);
            Snapshot("hub",true);
            GoDeviceCategory(DevCatEsp32); Frame();
            ClickAt(1100,110);
            Check(deviceTab == 2, "Open independent assistant pairing");
            Save("screen-independent",1f);
            wire.Write([8,0,0,0,1,4]);
            Check(SpinWait.SpinUntil(() => ActivePanel?.PairStage == 4,2000), "Cancelled pairing retains the stored schemes");
            Invalidate(); Frame();
            ClickAt(1070,600);
            Check(ActivePanel is { Switching: true, ProfileMode: "hub", PairStage: 0 } && ReadPacket(8)[0] == 15,
                "Device management switches saved schemes without starting pairing");
            Snapshot("custom",true);
            voice.SetTheme("dark"); Invalidate();
            Save("screen-sync-active",1.25f);
            Snapshot("hub",true);
            File.Delete(Path.Combine(SwitchFolder!,switchId+".dat"));
            voice.SetTheme("light"); Invalidate(); Frame();
            var deviceId=ActivePanel!.Id;
            Check(syncSummary is { IsHub: false, Host: "api.example.com", Keys: 3, Issue: null } &&
                !syncSummary.ToString().Contains("sample-"), "Show saved profile summary without exposing keys");
            Check(SyncSummary.From(new()).Issue != null &&
                SyncSummary.From(new() { Mode = "hub", HubEndpoint = "https://203.0.113.18", HubToken = "ch_demo" }) is { IsHub: true, Issue: null },
                "Missing configuration is identified before pairing and CloudHub summary validates");
            var savedCustom = SyncSummary.From(SavedProfile());
            var activeCustom = ActivePanel! with { ProfileMode = "custom", ProfileHost = "API.example.com", PairStage = 0 };
            Check(DeviceProfile(ActivePanel, savedCustom) == ProfileState.Stored &&
                DeviceProfile(activeCustom, savedCustom) == ProfileState.Active &&
                DeviceProfile(null, savedCustom) == ProfileState.Unknown &&
                DeviceProfile(activeCustom with { ProfileMode = "none" }, savedCustom) == ProfileState.Missing,
                "Distinguish saved, active, disconnected and cleared profiles without a pairing receipt");
            var otherPort = SyncSummary.From(SavedProfile() with { Endpoint = "https://api.example.com:8443/v1" });
            Check(DeviceProfile(activeCustom with { PairStage = 10 }, otherPort) == ProfileState.OtherAddress &&
                DeviceProfile(activeCustom with { ProfileHost = "api.example.com:8443" }, otherPort) == ProfileState.Active,
                "A previous receipt never overrides a different port");
            ClickAt(944,600);
            Check(ActivePanel?.PairStage == 7 && ReadPacket(8).SequenceEqual(new byte[]{6}), "Request button starts pairing without credentials");
            var assistantPair = DeviceCode(8);
            Invalidate(); Save("screen-sync-pin",1f);
            voice.SetTheme("dark"); Invalidate(); Frame();
            ClickAt(940,565);
            Save("screen-sync-pin-dark",1f);
            syncSummary = SyncSummary.From(new() { Mode = "hub", HubEndpoint = "https://203.0.113.18:8095", HubToken = "ch_demo" });
            Invalidate(); Save("screen-sync-pin-hub",1.25f);
            syncSummary = null; Invalidate(); Frame();
            input.DispatchTextInput("0012 3456"); Frame();
            Check(pairingKey == "0012 3456" && PairExchange.Parse(pairingKey) == 123456,
                "Masked PIN preserves leading zeroes and accepts grouped paste");
            Save("screen-sync-pin-filled",1f);
            voice.SetTheme("light"); Invalidate(); Frame();
            Check(!voice.SubmitPair(deviceId, 1, assistantPair.Code, _ => throw new InvalidOperationException()) &&
                !voice.SubmitPair(-1, 8, assistantPair.Code, _ => throw new InvalidOperationException()), "Bind code to purpose and device");
            var sample = new Assistant.AssistantSettings { Endpoint="https://example.org", Key="test-chat", MimoKey="test-chat",
                Role = new() { Selected=2, Custom=new string('好', 2200) } };
            Check(voice.SubmitPair(deviceId,8,assistantPair.Code,key=>AssistantProfilePacket.Seal(key,sample)), "Submit assistant pairing");
            var parts = new List<byte>();
            for (int i=0; i<3; i++)
            {
                var chunk = ReadPacket(9);
                Check(chunk[0]==13 && chunk[1]==(i==2?1:0), "Ordered bounded encrypted chunks");
                parts.AddRange(chunk[2..]);
            }
            var sealedProfile = parts.ToArray();
            byte[] decoded = new byte[sealedProfile.Length-29];
            Check(sealedProfile.AsSpan().IndexOf("test-chat"u8)<0,
                "Assistant transfer excludes plaintext keys");
            using var assistantCipher = new AesGcm(assistantPair.Key, 16);
            assistantCipher.Decrypt(sealedProfile.AsSpan(1,12),sealedProfile.AsSpan(29),sealedProfile.AsSpan(13,16),decoded,sealedProfile.AsSpan(0,1));
            Check(sealedProfile[0]==13 && decoded[0]==2 && decoded[1]==2 &&
                System.Text.Encoding.UTF8.GetString(decoded, 2, decoded.Length - 2).Split('\0').SequenceEqual(
                new[]{
                    "chat_completions", "https://example.org/v1", sample.Key, sample.Model,
                    "mimo", "https://api.xiaomimimo.com/v1", sample.MimoKey, sample.AsrModel,
                    "mimo", "https://api.xiaomimimo.com/v1", sample.MimoKey, sample.TtsModel,
                    sample.MimoVoice, sample.Role.Effective, ""
                }),
                "Authenticated v2 custom assistant settings round trip with shared key");
            var hubSample = new Assistant.AssistantSettings { Mode = "hub", HubEndpoint = "https://cloudhub.example.org/", HubToken = "ch_demo_token_123" };
            var hubWire = AssistantProfilePacket.Seal(assistantPair.Key, hubSample);
            var hubEnv = hubWire.AsSpan(7);
            byte[] hubPlain = new byte[hubEnv.Length - 29];
            assistantCipher.Decrypt(hubEnv.Slice(1, 12), hubEnv.Slice(29), hubEnv.Slice(13, 16), hubPlain, hubEnv.Slice(0, 1));
            Check(hubEnv[0] == 13 && hubPlain[0] == 2 && hubPlain[1] == 1 &&
                System.Text.Encoding.UTF8.GetString(hubPlain, 2, hubPlain.Length - 2).Split('\0').SequenceEqual(
                new[] { "https://cloudhub.example.org", "ch_demo_token_123", "" }),
                "Authenticated v2 CloudHub site settings round trip");
            wire.Write([8,0,0,0,1,9]);
            Check(SpinWait.SpinUntil(() => ActivePanel?.PairStage == 9, 2000) && !voice.SubmitPair(deviceId,8,assistantPair.Code,_ => throw new InvalidOperationException()), "Require fresh key before sending again");
            Invalidate(); Save("screen-sync-confirm",1f);
            Check(pairingKey == "", "Discard PIN after submission");
            wire.Write([8,0,0,0,1,10]);
            Check(SpinWait.SpinUntil(() => ActivePanel?.PairStage == 10, 2000), "Device confirmed storage");
            Snapshot("custom",true);
            Save("screen-sync-success",1f);
            Check(voice.RequestPair(deviceId,6) && ReadPacket(8)[0]==6,"Start independent code test");
            var retry=DeviceCode(8);
            bool mismatch=false;
            try { voice.SubmitPair(deviceId,8,retry.Code=="00000000"?"00000001":"00000000",_=>throw new InvalidOperationException()); }
            catch(ArgumentException){mismatch=true;}
            Check(mismatch && ReadPacket(8).SequenceEqual(new byte[]{3}) &&
                !voice.SubmitPair(deviceId,8,retry.Code,_=>throw new InvalidOperationException()),"Wrong code cancels without sending secrets");
            wire.Write([8,0,0,0,1,4]);
            Check(SpinWait.SpinUntil(() => ActivePanel?.PairStage == 4,2000), "Dismiss incorrect code");
            Invalidate(); Save("screen-sync-cancel",1f);
            Check(voice.RequestPair(deviceId,6) && ReadPacket(8)[0]==6,"Start tampered commitment test");
            wire.Write([8,0,0,0,33,12, .. new byte[32]]);
            Check(ReadPacket(8)[0]==7,"Desktop answered commitment");
            wire.Write([8,0,0,0,65,8, .. new byte[64]]);
            Check(SpinWait.SpinUntil(()=> ActivePanel?.PairStage == 5,2000),"Reject altered opening");
            deviceTab = 0;
        }
        Check(SpinWait.SpinUntil(() => voice.Panels.Length == 0, 2000), "Forget disconnected device");
        SelectDevice(null);
        Go(2);
        Frame();
        stream.Write("\u0001\0\0\0\u0014{\"type\":\"asr-start\"}"u8);
        Check(SpinWait.SpinUntil(() => voice.Talking, 2000), "Start from sender");
        for (int i = 0; i < 64; i++) stream.Write(new byte[] { 2, 0, 0, 0, 2, 0, (byte)(i % 10 * 11) });
        Thread.Sleep(60);
        RefreshBridge();
        Save("talk");
        stream.Write("\u0001\0\0\0\u0013{\"type\":\"asr-stop\"}"u8);
        Check(SpinWait.SpinUntil(() => !voice.Talking, 2000), "Stop from sender");
        RefreshBridge();
        Frame();
        ClickAt(762, 107);
        Check(!voice.Listening && voice.Code == null, "Stop listener");
        Check(DemoPower && PreviewBattery(ActivePanel) == (128 | 73), "Disconnect restores the sample");
        ClickAt(762, 107);
        Check(voice.Listening, "Resume listener");
        ClickAt(758, 340);
        Check(!model.Capturing, "Audio status does not capture keys");
        ClickAt(758, 565);
        Check(model.Capturing, "Start key capture in bridge settings");
        input.DispatchKey(new RawKeyEvent(RawKeyEventType.Down, PhysicalKey.KeyK, KeyModifiers.Control, false, 0, TimeSpan.Zero), "k");
        Frame();
        Check(voice.Shortcut == "Ctrl + K", "Record Ctrl + K");
        ClickAt(770, 615);
        Check(!voice.UseKeys && voice.Shortcut == "Ctrl + K", "Switch off input method without losing shortcut");
        Save("bridge-audio-only");
        ClickAt(770,665);
        Check(voice.AutoMic && !voice.UseKeys, "Application microphone is independent of IME hotkeys");
        ClickAt(770,665);
        Check(!voice.AutoMic, "Disable application microphone");
        ClickAt(770, 615);
        Check(voice.UseKeys && voice.Shortcut == "Ctrl + K", "Restore input method with recorded shortcut");
        ClickAt(764, 465);
        Save("select");
        ClickAt(735, 528);
        Check(voice.Output == "CABLE In 16ch", "Choose CABLE In 16ch");
        ClickAt(628, 515);
        Check(voice.Volume < 50, "Adjust volume");
        ClickAt(97, 98);
        if (page != 0) ClickAt(97, 98);
        Check(page == 0 && voice.Output == "CABLE In 16ch", "Route retained on overview");
        Save("overview-150", 1.5f);
        sessions.Update(examples, ["已连接", "已连接", "已连接", "已连接", "已连接"], [examples[2]], quota);
        for (int i = 1; i <= 7; i++) { Go(i); Save("page" + i, 1f); }
        ClickAt(1138, 446);
        Check(!voice.WantsListening && !voice.Listening, "Switch off auto-recover listener in settings");
        ClickAt(1138, 446);
        Check(voice.WantsListening && voice.Listening, "Switch on auto-recover listener in settings");
        ClickAt(1006, 152);
        Check(voice.Theme == "dark" && DarkMode, "Switch to dark night-blue theme in settings");
        Save("settings-dark", 1f);
        Go(0); Frame();
        Save("overview-dark", 1f);
        Go(7); Frame();
        ClickAt(906, 152);
        Check(voice.Theme == "light" && !DarkMode, "Switch back to light cloud-blue theme in settings");
        Go(1); Frame();
        ClickAt(350, 116);
        Check(filter == 0, "Filter by Codex");
        ClickAt(350, 116);
        Check(filter == -1, "Show all session sources");
        sessionListScroll.JumpTo(0, 120);
        Invalidate(); Frame();
        Check(sessionListScroll.OffsetY > 0 || sessions.Rows.Length <= 8, "Scroll through virtualized AI sessions");
        sessionListScroll.JumpTo(0, 0);
        sessions.MarkRead();
        Check(sessions.Unread == 0, "Mark session notifications read");
        Go(5);
        Frame();
        Check(history.Length >= 2 && current.Cpu is >= 0 and <= 100 && current.Memory is > 0 and <= 100, "CPU + physical memory sampled");
        log.WriteLine($"Probe {current}");
        ClickAt(684, 116);
        Check(selected == 2 && model.DeviceMetric == 2, "Memory details and watch");
        ClickAt(1024, 116);
        Check(selected == 1 && model.DeviceMetric == 1, "GPU details and watch");
        Save("gpu", 1f);
        ClickAt(1020, 555);
        Check(selected == 4, "Download details");
        ClickAt(1020, 633);
        Check(selected == 5, "Upload details");
        ClickAt(770, 221);
        var frozen = current.Time;
        SpinWait.SpinUntil(() => telemetry.History.LastOrDefault()?.Time > frozen, 3000);
        Invalidate(); Frame();
        Check(paused && current.Time == frozen, "Pause holds view");
        ClickAt(770, 221);
        Check(!paused && current.Time > frozen, "Resume catches up");
        if (current.GpuTemp is not null)
        {
            ClickAt(1035, 261);
            Check(selected == 3, "Temperature details");
        }
        if (current.CpuTemp is not null)
        {
            ClickAt(1033, 313);
            Check(selected == 6 && current.CpuSensor != ThermalSource.None, "CPU temperature details and source");
            Save("cpu-temperature", 1f);
        }
        if (current.CpuWatts is not null)
        {
            ClickAt(1033, 367);
            Check(selected == 7 && current.Value(7) is >= 0 and <= 500, "CPU package power detail");
            Save("cpu-power", 1f);
        }
        SelectMetric(0);
        Save("monitor", 1.25f);
        Go(0);
        Save("live-overview", 1.25f);
        Check(tray?.IsVisible == true, "Tray created");
        var chosen = voice.Output;
        var choices = voice.Outputs;
        var samePort = voice.Port;
        voice.Reconcile("127.0.0.1", choices);
        Check(voice.Listening && voice.Port == samePort, "Healthy listener kept");
        voice.Reconcile("", choices);
        Check(!voice.Listening && voice.Recovering && voice.Code == null, "Offline waits for LAN");
        voice.Reconcile("127.0.0.1", choices);
        Check(voice.Listening && voice.Output == chosen && voice.Code != null, "LAN restored");
        voice.Reconcile("127.0.0.1", []);
        Check(voice.Recovering && !voice.Listening, "Cable unplugged");
        voice.Reconcile("127.0.0.1", choices);
        Check(voice.Listening && voice.Output == chosen, "Cable restored");
        var oldCode = voice.Code;
        voice.Reconcile("127.0.0.2", choices);
        Check(voice.Listening && voice.Address == "127.0.0.2" && voice.Code != oldCode, "Rebind and refresh QR");
        using (var reconnect = new System.Net.Sockets.TcpClient(voice.Address, voice.Port))
        {
            var network = reconnect.GetStream();
            network.ReadTimeout = 2000;
            network.ReadExactly(ack);
            Check(ack.AsSpan(5).SequenceEqual("{\"type\":\"session-accepted\"}"u8), "Reconnect after rebind");
        }
        voice.Toggle();
        voice.Reconcile("127.0.0.1", choices);
        Check(!voice.WantsListening && !voice.Listening, "Manual stop survives network changes");
        voice.Toggle();
        window.Close();
        Check(!window.IsClosed && !window.IsVisible, "Close hides window");
        using (var hiddenClient = new System.Net.Sockets.TcpClient(voice.Address, voice.Port))
        {
            var network = hiddenClient.GetStream();
            network.ReadTimeout = 2000;
            network.ReadExactly(ack);
            Check(ack.AsSpan(5).SequenceEqual("{\"type\":\"session-accepted\"}"u8), "Tray listener accepts reconnect");
            network.Write([1, 0, 0, 0, (byte)request.Length]);
            network.Write(request);
            network.ReadExactly(screenFrame);
            network.ReadExactly(monitorFrame);
            network.ReadExactly(monitorFrame);
            Check(monitorFrame[0] == 4 && telemetry.History.Any(r => monitorFrame.SequenceEqual(MonitorFrame.Encode(r))),
                "Second live sample while hidden in tray");
        }
        restore();
        Frame();
        Check(window.IsVisible && !window.IsClosed, "Restore from tray action");
    }
}
