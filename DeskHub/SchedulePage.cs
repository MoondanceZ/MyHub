using AwAUI.Controls;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using DeskHub.Mobile;
using DeskHub.Scheduling;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    static readonly Dictionary<string, SvgDocument> ScheduleIconCache = [];
    static readonly Dictionary<string, SvgDocument> ScheduleSpinnerCache = [];

    static Svg ScheduleIcon(string? key, ActionKind fallbackKind, int size, string color)
    {
        string norm = ScheduleIcons.Normalize(key, fallbackKind);
        string cacheKey = norm + "|" + color;
        if (!ScheduleIconCache.TryGetValue(cacheKey, out var doc))
        {
            doc = SvgDocument.Parse(ScheduleIcons.BuildSvgMarkup(norm, fallbackKind, color));
            ScheduleIconCache[cacheKey] = doc;
        }
        return new Svg(doc) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
    }

    static Svg ScheduleSpinnerIcon(int size, string color, int frame)
    {
        int deg = (((frame % 12) + 12) % 12) * 30;
        string cacheKey = $"{color}|{deg}";
        if (!ScheduleSpinnerCache.TryGetValue(cacheKey, out var doc))
        {
            doc = SvgDocument.Parse(
                $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='{color}' stroke-width='2.6' stroke-linecap='round'>" +
                "<circle cx='12' cy='12' r='9' stroke-opacity='0.22'/>" +
                $"<path d='M12 3a9 9 0 0 1 9 9' transform='rotate({deg} 12 12)'/>" +
                "</svg>");
            ScheduleSpinnerCache[cacheKey] = doc;
        }
        return new Svg(doc) { Style = $"width:{size}px;height:{size}px;flex-shrink:0" };
    }
    readonly ScrollController scheduleScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController scheduleRunsScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController scheduleDrawerScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController schedulePromptScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin, OverscrollBehaviorY = OverscrollBehavior.Contain };
    readonly ScrollController scheduleModelDropScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin, OverscrollBehaviorY = OverscrollBehavior.Contain };
    readonly ScrollController scheduleRunDetailScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };

    int scheduleSubTab; // 0 = tasks, 1 = history
    int scheduleTypeFilter; // 0 = all, 1 = reminder, 2 = pc, 3 = script, 4 = ai
    int scheduleRunStatusFilter; // 0 = all, 1 = succeeded, 2 = failed, 3 = skipped
    string scheduleRunTaskFilter = "";
    string scheduleQuery = "";

    // Editor drawer state (no quick templates — direct form)
    bool showScheduleDrawer;
    bool showScheduleIconPicker;
    bool scheduleIsNew;
    bool scheduleIconUserPicked;
    bool scheduleTimeUserEdited;
    ScheduledTask? scheduleDraft;
    string scheduleDraftCountdown = "30";
    string scheduleDraftInterval = "45";
    string scheduleDraftVolume = "30";
    string scheduleDraftArgs = "";
    string scheduleDraftTimeout = "120";
    string scheduleDraftAiApiKey = "";
    string[] scheduleFetchedModels = [];
    bool scheduleFetchingModels;
    bool scheduleModelDropdownOpen;
    bool scheduleModelFilterActive;
    string scheduleModelFetchMsg = "";
    bool scheduleModelFetchError;
    CancellationTokenSource? scheduleModelFetchCts;

    // Overlays
    ScheduledTask? scheduleConfirmRunTask;
    ScheduledTask? scheduleConfirmDeleteTask;
    bool showScheduleClearConfirm;
    TaskRun? scheduleDetailRun;
    int scheduleDetailTab; // 0 = 主结果视图, 1 = 命令行完整日志（仅 MAF 且同时存在日志时使用）
    bool scheduleDetailConfirmRerun;
    string? scheduleLastConsoleRunId;
    int scheduleLastConsoleLen;
    Timer? scheduleLiveTimer;
    int scheduleSpinnerFrame;

    void OnSchedulesChanged()
    {
        SyncScheduleLivePolling();
        Invalidate();
    }

    void SyncScheduleLivePolling()
    {
        if (verify) return;
        bool hasRunning = schedules.RunningCount > 0;
        if (hasRunning)
        {
            if (scheduleLiveTimer == null)
            {
                scheduleLiveTimer = new Timer(_ => post(() =>
                {
                    if (schedules.RunningCount == 0)
                    {
                        StopScheduleLivePolling();
                        Invalidate();
                        return;
                    }
                    scheduleSpinnerFrame = (scheduleSpinnerFrame + 1) % 12;
                    if (page == 11 || scheduleDetailRun?.Status == RunStatus.Running)
                        Invalidate();
                }), null, 140, 140);
            }
        }
        else
        {
            StopScheduleLivePolling();
        }
    }

    void StopScheduleLivePolling()
    {
        var t = scheduleLiveTimer;
        scheduleLiveTimer = null;
        t?.Dispose();
    }

    bool HasScheduleModal =>
        showScheduleDrawer ||
        showScheduleIconPicker ||
        scheduleConfirmRunTask != null ||
        scheduleConfirmDeleteTask != null ||
        showScheduleClearConfirm ||
        scheduleDetailRun != null;

    void ResetScheduleModelFetch()
    {
        var prev = scheduleModelFetchCts;
        scheduleModelFetchCts = null;
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        scheduleFetchedModels = [];
        scheduleFetchingModels = false;
        scheduleModelDropdownOpen = false;
        scheduleModelFilterActive = false;
        scheduleModelFetchMsg = "";
        scheduleModelFetchError = false;
    }

    void CloseScheduleModals()
    {
        ResetScheduleModelFetch();
        showScheduleDrawer = false;
        showScheduleIconPicker = false;
        scheduleDraft = null;
        scheduleDraftAiApiKey = "";
        scheduleConfirmRunTask = null;
        scheduleConfirmDeleteTask = null;
        showScheduleClearConfirm = false;
        CloseScheduleDetailDialog();
    }

    void CloseScheduleDetailDialog()
    {
        scheduleDetailRun = null;
        scheduleDetailTab = 0;
        scheduleDetailConfirmRerun = false;
    }

    void OpenScheduleDetailDialog(TaskRun? run)
    {
        scheduleDetailRun = run;
        scheduleDetailTab = 0;
        scheduleDetailConfirmRerun = false;
        scheduleLastConsoleRunId = null;
        scheduleLastConsoleLen = 0;
        scheduleRunDetailScroll.JumpTo(0, 0);
    }

    void CloseTopScheduleModal()
    {
        if (scheduleConfirmDeleteTask != null) { scheduleConfirmDeleteTask = null; return; }
        if (scheduleConfirmRunTask != null) { scheduleConfirmRunTask = null; return; }
        if (showScheduleClearConfirm) { showScheduleClearConfirm = false; return; }
        if (showScheduleIconPicker) { showScheduleIconPicker = false; return; }
        if (scheduleModelDropdownOpen) { scheduleModelDropdownOpen = false; return; }
        if (scheduleDetailConfirmRerun) { scheduleDetailConfirmRerun = false; return; }
        if (scheduleDetailRun != null) { CloseScheduleDetailDialog(); return; }
        CloseScheduleModals();
    }

    void ResetScheduleScroll()
    {
        scheduleScroll.JumpTo(0, 0);
        scheduleRunsScroll.JumpTo(0, 0);
    }

    void ShowScheduleToast(string text, ToastLevel level = ToastLevel.Info) => ShowToast(text, level);

    internal void OpenScheduleRun(string runId)
    {
        Go(11);
        scheduleSubTab = 1;
        scheduleRunStatusFilter = 0;
        scheduleRunTaskFilter = "";
        OpenScheduleDetailDialog(schedules.GetRun(runId));
        Invalidate();
    }

    void OpenNewScheduleDrawer()
    {
        var nowLocal = TimeZoneInfo.ConvertTime(schedules.UtcNow, schedules.TimeZone).DateTime;
        var draft = new ScheduledTask
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "",
            Icon = ScheduleIcons.DefaultFor(ActionKind.Reminder),
            Enabled = true,
            Trigger = new ScheduleTrigger
            {
                Kind = TriggerKind.Daily,
                OnceDate = nowLocal.ToString("yyyy-MM-dd"),
                TimeOfDay = "09:00",
                CountdownMinutes = 30,
                DaysOfWeek = [1, 2, 3, 4, 5],
                WindowStart = "09:00",
                WindowEnd = "18:00",
                IntervalMinutes = 45
            },
            Action = new ScheduleAction
            {
                Kind = ActionKind.Reminder,
                ReminderTitle = "",
                ReminderBody = "",
                PcCommand = PcControlKind.LockScreen,
                VolumePercent = 30,
                WaitForExit = true,
                TimeoutSeconds = 120,
                WorkflowVersion = 2,
                AiProvider = AiBriefProvider.CustomApi,
                AiApiMode = "auto"
            },
            Notify = new NotifyPolicy()
        };
        LoadDraftIntoDrawer(draft, isNew: true);
    }

    void OpenEditScheduleDrawer(ScheduledTask task)
    {
        var copy = task.Clone();
        if (string.IsNullOrWhiteSpace(copy.Trigger.OnceDate))
            copy.Trigger.OnceDate = TimeZoneInfo.ConvertTime(schedules.UtcNow, schedules.TimeZone).DateTime.ToString("yyyy-MM-dd");
        LoadDraftIntoDrawer(copy, isNew: false);
    }

    void LoadDraftIntoDrawer(ScheduledTask draft, bool isNew)
    {
        scheduleIsNew = isNew;
        scheduleIconUserPicked = !isNew;
        scheduleTimeUserEdited = !isNew;
        if (draft.Action.Kind == ActionKind.AiBrief && draft.Action.WorkflowVersion < 2)
        {
            draft.Action.WorkflowVersion = 2;
        }
        draft.Icon = ScheduleIcons.Normalize(draft.Icon, draft.Action.Kind);
        ApplyDetectedCliPath(draft.Action, forceReplace: false);
        scheduleDraft = draft;
        scheduleDraftCountdown = Math.Max(1, draft.Trigger.CountdownMinutes).ToString();
        scheduleDraftInterval = Math.Max(1, draft.Trigger.IntervalMinutes).ToString();
        scheduleDraftVolume = Math.Clamp(draft.Action.VolumePercent, 0, 100).ToString();
        scheduleDraftArgs = JoinArguments(draft.Action.Arguments);
        scheduleDraftTimeout = Math.Clamp(draft.Action.TimeoutSeconds, 5, 3600).ToString();
        scheduleDraftAiApiKey = "";
        ResetScheduleModelFetch();
        showScheduleIconPicker = false;
        showScheduleDrawer = true;
        scheduleDrawerScroll.JumpTo(0, 0);
        schedulePromptScroll.JumpTo(0, 0);
        Invalidate();
    }

    void SyncNumericDraftFields()
    {
        if (scheduleDraft == null) return;
        if (int.TryParse(scheduleDraftCountdown.Trim(), out int cd))
            scheduleDraft.Trigger.CountdownMinutes = cd;
        if (int.TryParse(scheduleDraftInterval.Trim(), out int iv))
            scheduleDraft.Trigger.IntervalMinutes = iv;
        if (int.TryParse(scheduleDraftVolume.Trim(), out int vol))
            scheduleDraft.Action.VolumePercent = vol;
        if (int.TryParse(scheduleDraftTimeout.Trim(), out int ts))
            scheduleDraft.Action.TimeoutSeconds = ts;
        scheduleDraft.Action.Arguments = SplitArguments(scheduleDraftArgs);
        scheduleDraft.Action.ExecutablePath = NormalizePastedPath(scheduleDraft.Action.ExecutablePath);
        scheduleDraft.Action.WorkingDirectory = NormalizePastedPath(scheduleDraft.Action.WorkingDirectory);
    }

    void SaveScheduleDraft()
    {
        if (scheduleDraft == null) return;
        SyncNumericDraftFields();

        if (scheduleDraft.Trigger.Kind == TriggerKind.Countdown &&
            (!int.TryParse(scheduleDraftCountdown.Trim(), out int cd) || cd is < 1 or > 10080))
        {
            ShowScheduleToast("倒计时分钟数需为 1～10080 之间的整数", ToastLevel.Error);
            return;
        }
        if (scheduleDraft.Trigger.Kind == TriggerKind.Interval &&
            (!int.TryParse(scheduleDraftInterval.Trim(), out int iv) || iv is < 1 or > 720))
        {
            ShowScheduleToast("间隔分钟数需为 1～720 之间的整数", ToastLevel.Error);
            return;
        }
        if (scheduleDraft.Action.Kind == ActionKind.PcControl &&
            scheduleDraft.Action.PcCommand == PcControlKind.SetVolume &&
            (!int.TryParse(scheduleDraftVolume.Trim(), out int vol) || vol is < 0 or > 100))
        {
            ShowScheduleToast("音量百分比需为 0～100 之间的整数", ToastLevel.Error);
            return;
        }
        if (scheduleDraft.Action.Kind == ActionKind.LaunchAppOrScript)
        {
            scheduleDraft.Action.WaitForExit = true;
            if (!int.TryParse(scheduleDraftTimeout.Trim(), out int ts) || ts is < 5 or > 3600)
            {
                ShowScheduleToast("超时时间需为 5～3600 秒之间的整数", ToastLevel.Error);
                return;
            }
        }

        if (scheduleDraft.Action.Kind == ActionKind.AiBrief)
            scheduleDraft.Action.WorkflowVersion = 2;

        var pendingSecrets = new PendingTaskSecrets(AiApiKey: scheduleDraftAiApiKey);
        var (ok, err, saved) = schedules.SaveTask(scheduleDraft, pendingSecrets);
        if (!ok || saved == null)
        {
            ShowScheduleToast(err ?? "保存失败", ToastLevel.Error);
            return;
        }

        showScheduleDrawer = false;
        showScheduleIconPicker = false;
        ResetScheduleModelFetch();
        scheduleDraft = null;
        scheduleDraftAiApiKey = "";
        ShowScheduleToast(scheduleIsNew ? $"已创建任务「{saved.Name}」" : $"已保存任务「{saved.Name}」");
    }

    void RequestRunNow(ScheduledTask task)
    {
        if (schedules.IsTaskRunning(task.Id))
        {
            ShowScheduleToast("该任务正在执行中，请等待本次完成", ToastLevel.Warn);
            return;
        }
        if (task.Action.Kind == ActionKind.Reminder)
        {
            ExecuteRunNow(task);
            return;
        }
        scheduleConfirmRunTask = task;
        Invalidate();
    }

    void ExecuteRunNow(ScheduledTask task)
    {
        scheduleConfirmRunTask = null;
        var (started, err, _) = schedules.RunNowAsync(task.Id);
        ShowScheduleToast(started ? $"已手动触发「{task.Name}」（不影响原计划）" : (err ?? "无法执行任务"),
            started ? ToastLevel.Info : ToastLevel.Error);
    }

    void RerunInDetailDialog(ScheduledTask task)
    {
        scheduleDetailConfirmRerun = false;
        if (schedules.IsTaskRunning(task.Id))
        {
            ShowScheduleToast("该任务正在执行中，请等待本次完成", ToastLevel.Warn);
            Invalidate();
            return;
        }
        var (started, err, _) = schedules.RunNowAsync(task.Id);
        if (started)
        {
            string? newRunId = schedules.GetRunningRunId(task.Id);
            if (!string.IsNullOrWhiteSpace(newRunId) && schedules.GetRun(newRunId) is { } newRun)
                OpenScheduleDetailDialog(newRun);
        }
        ShowScheduleToast(started ? $"已手动触发「{task.Name}」（不影响原计划）" : (err ?? "无法执行任务"),
            started ? ToastLevel.Info : ToastLevel.Error);
        Invalidate();
    }

    static string NormalizePastedPath(string? raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            s = s[1..^1].Trim();
        return s;
    }

    void ApplyScheduleExecutablePath(ScheduleAction action, string rawPath, bool fromPicker)
    {
        string trimmed = (rawPath ?? "").Trim();
        string probe = NormalizePastedPath(rawPath);
        bool hadOuterQuotes = trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"';
        action.ExecutablePath = (fromPicker || hadOuterQuotes) ? probe : (rawPath ?? "");

        if (fromPicker && string.IsNullOrWhiteSpace(action.WorkingDirectory) && !string.IsNullOrEmpty(probe))
        {
            try { action.WorkingDirectory = Path.GetDirectoryName(probe) ?? ""; } catch { }
        }
    }

    void BrowseScheduleExecutable()
    {
        if (scheduleDraft == null) return;
        _ = Task.Run(() =>
        {
            var picked = PcControlService.PickSingleFile(
                "可执行文件与脚本 (*.exe;*.ps1;*.py;*.bat;*.cmd)\0*.exe;*.ps1;*.py;*.bat;*.cmd\0所有文件 (*.*)\0*.*\0\0",
                "选择要定时启动的程序或脚本");
            if (string.IsNullOrWhiteSpace(picked)) return;
            post(() =>
            {
                if (scheduleDraft == null) return;
                ApplyScheduleExecutablePath(scheduleDraft.Action, picked, fromPicker: true);
                Invalidate();
            });
        });
    }

    void FetchScheduleAiModels()
    {
        if (scheduleDraft == null || scheduleFetchingModels) return;
        var actionSnapshot = scheduleDraft.Action.Clone();
        string pendingKey = scheduleDraftAiApiKey;

        ResetScheduleModelFetch();
        scheduleFetchingModels = true;
        scheduleModelFetchMsg = "正在拉取模型列表…";
        var cts = scheduleModelFetchCts = new CancellationTokenSource();
        var token = cts.Token;
        Invalidate();

        _ = Task.Run(async () =>
        {
            (bool Ok, string Message, string[] Models) res;
            try
            {
                res = await schedules.FetchAiModelsAsync(actionSnapshot, pendingKey, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                res = (false, "拉取模型列表失败，可直接手动输入", []);
            }

            post(() =>
            {
                if (scheduleModelFetchCts != cts) return;
                scheduleFetchingModels = false;
                scheduleFetchedModels = res.Models;
                scheduleModelFetchMsg = res.Message;
                scheduleModelFetchError = !res.Ok;
                scheduleModelDropdownOpen = res.Ok && res.Models.Length > 0;
                scheduleModelFilterActive = false;
                scheduleModelDropScroll.JumpTo(0, 0);
                ShowScheduleToast(res.Message, res.Ok ? ToastLevel.Info : ToastLevel.Error);
            });
        });
    }

    static SvgDocument? chevronDownLight, chevronDownDark;
    static Svg ModelChevronIcon(bool dark, bool open)
    {
        if (dark)
        {
            chevronDownDark ??= SvgDocument.Parse(
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#909098' stroke-width='2.2' stroke-linecap='round' stroke-linejoin='round'><path d='m6 9 6 6 6-6'/></svg>");
            return new Svg(chevronDownDark) { Style = $"width:15px;height:15px;flex-shrink:0{(open ? ";transform:rotate(180deg)" : "")}" };
        }
        chevronDownLight ??= SvgDocument.Parse(
            "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='#506996' stroke-width='2.2' stroke-linecap='round' stroke-linejoin='round'><path d='m6 9 6 6 6-6'/></svg>");
        return new Svg(chevronDownLight) { Style = $"width:15px;height:15px;flex-shrink:0{(open ? ";transform:rotate(180deg)" : "")}" };
    }

    Div BuildScheduleModelPicker(ScheduleAction action, string inputKey, string watermark)
    {
        var inputField = new TextBox
        {
            Key = inputKey,
            Text = action.AiModel,
            Watermark = watermark,
            TextChanged = v => Change(() =>
            {
                action.AiModel = v;
                if (scheduleFetchedModels.Length > 0)
                {
                    scheduleModelDropdownOpen = true;
                    scheduleModelFilterActive = !string.IsNullOrWhiteSpace(v);
                }
            }),
            Style = FieldStyle("width:100%;height:34px;font-size:13px;border-radius:8px;padding:0 32px 0 0")
        };

        var chevronBtn = Click("center schedComboChevron", () =>
        {
            if (scheduleFetchedModels.Length == 0)
            {
                FetchScheduleAiModels();
                return;
            }
            Change(() =>
            {
                scheduleModelDropdownOpen = !scheduleModelDropdownOpen;
                scheduleModelFilterActive = false;
                if (scheduleModelDropdownOpen) scheduleModelDropScroll.JumpTo(0, 0);
            });
        }, ModelChevronIcon(DarkMode, scheduleModelDropdownOpen));
        chevronBtn.TabIndex = -1;

        var comboBox = Box("schedComboWrap", inputField, chevronBtn);

        var box = Box("col",
            Box("row schedFieldRow",
                comboBox,
                Click("center schedBrowseBtn" + (scheduleFetchingModels ? " disabled" : ""),
                    FetchScheduleAiModels,
                    T(scheduleFetchingModels ? "拉取中…" : "拉取模型"))));
        box.Style = "gap:6px";

        if (scheduleModelDropdownOpen && scheduleFetchedModels.Length > 0)
        {
            scheduleModelDropScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
            scheduleModelDropScroll.ScrollbarThumbColor = DarkMode
                ? AwAUI.Color.FromRgba(96, 130, 185, 135)
                : AwAUI.Color.FromRgba(140, 168, 210, 145);

            string q = scheduleModelFilterActive ? (action.AiModel ?? "").Trim() : "";
            var shown = q.Length == 0
                ? scheduleFetchedModels
                : scheduleFetchedModels.Where(m => m.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();

            var itemsCol = Box("col schedComboList");
            if (shown.Length == 0)
            {
                itemsCol.Children.Add(Box("row schedComboEmpty", T($"无匹配项，将直接使用输入的「{q}」", "note dim")));
            }
            else
            {
                foreach (var modelId in shown)
                {
                    var pickedId = modelId;
                    bool active = string.Equals(action.AiModel, pickedId, StringComparison.OrdinalIgnoreCase);
                    itemsCol.Children.Add(Click("row schedComboItem" + (active ? " active" : ""), () => Change(() =>
                    {
                        action.AiModel = pickedId;
                        scheduleModelDropdownOpen = false;
                        scheduleModelFilterActive = false;
                    }), T(pickedId, "small")));
                }
            }

            double dropHeight = Math.Min(184, Math.Max(40, Math.Max(1, shown.Length) * 32 + 8));
            box.Children.Add(Box("col schedComboDropdown", new ScrollViewer
            {
                Key = inputKey + "-drop",
                VerticalScroll = true,
                HorizontalScroll = false,
                ScrollController = scheduleModelDropScroll,
                Style = $"height:{(int)dropHeight}px;width:100%",
                Content = itemsCol
            }));
        }

        if (!string.IsNullOrWhiteSpace(scheduleModelFetchMsg) && !scheduleModelFetchError)
        {
            box.Children.Add(T(scheduleModelFetchMsg, "note dim"));
        }

        return box;
    }

    static void ApplyDetectedCliPath(ScheduleAction action, bool forceReplace)
    {
        if (action.AiProvider == AiBriefProvider.CodexCli)
        {
            if (forceReplace || string.IsNullOrWhiteSpace(action.AiCliPath))
                action.AiCliPath = DefaultScheduleActionRuntime.ResolveCodexCliPath() ?? "";
        }
        else if (action.AiProvider == AiBriefProvider.AgyCli)
        {
            if (forceReplace || string.IsNullOrWhiteSpace(action.AiCliPath))
                action.AiCliPath = DefaultScheduleActionRuntime.ResolveAgyCliPath() ?? "";
        }
    }

    void BrowseScheduleCliBinary(string title)
    {
        if (scheduleDraft == null) return;
        _ = Task.Run(() =>
        {
            var picked = PcControlService.PickSingleFile(
                "可执行文件 (*.exe;*.cmd;*.bat)\0*.exe;*.cmd;*.bat\0所有文件 (*.*)\0*.*\0\0",
                title);
            if (string.IsNullOrWhiteSpace(picked)) return;
            post(() =>
            {
                if (scheduleDraft == null) return;
                scheduleDraft.Action.AiCliPath = picked;
                Invalidate();
            });
        });
    }

    async void BrowseScheduleWorkingDir()
    {
        if (scheduleDraft == null || window.StorageProvider == null) return;
        try
        {
            var folder = await window.StorageProvider.OpenFolderAsync(new FilePickerOptions
            {
                Title = "选择工作目录"
            });
            if (folder != null && !string.IsNullOrWhiteSpace(folder.Path))
            {
                post(() =>
                {
                    if (scheduleDraft != null)
                    {
                        scheduleDraft.Action.WorkingDirectory = folder.Path;
                        Invalidate();
                    }
                });
            }
        }
        catch { }
    }

    static string[] SplitArguments(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        List<string> args = [];
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        foreach (char ch in raw)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0) { args.Add(current.ToString()); current.Clear(); }
            }
            else current.Append(ch);
        }
        if (current.Length > 0) args.Add(current.ToString());
        return [.. args];
    }

    static string JoinArguments(string[]? args)
    {
        if (args is not { Length: > 0 }) return "";
        return string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
    }

    static string ActionTypeLabel(ActionKind kind) => kind switch
    {
        ActionKind.Reminder => "提醒",
        ActionKind.PcControl => "电脑",
        ActionKind.LaunchAppOrScript => "脚本",
        ActionKind.AiBrief => "AI",
        _ => "任务"
    };

    static string ActionTypeTagClass(ActionKind kind) => kind switch
    {
        ActionKind.Reminder => "reminder",
        ActionKind.PcControl => "pc",
        ActionKind.LaunchAppOrScript => "script",
        ActionKind.AiBrief => "ai",
        _ => ""
    };

    static string FormatCompactElapsed(long elapsedMs)
    {
        long sec = Math.Max(0, elapsedMs / 1000);
        if (sec < 1) return "执行中";
        if (sec < 60) return $"执行中 · {sec}s";
        return $"执行中 · {sec / 60}:{sec % 60:00}";
    }

    static string FormatCompactFinishTime(long? unixMs, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        if (unixMs is not long ms || ms <= 0) return "";
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(ms), tz);
        var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, tz);
        return local.Date == nowLocal.Date ? local.ToString("HH:mm") : local.ToString("MM-dd");
    }

    static string TaskLastStatusLabel(string? status) => status switch
    {
        RunStatus.Succeeded => "完成",
        RunStatus.Failed => "失败",
        RunStatus.Cancelled => "取消",
        RunStatus.Skipped => "跳过",
        RunStatus.Expired => "过期",
        RunStatus.Interrupted => "中断",
        RunStatus.Running => "执行中",
        _ => "尚未执行"
    };

    static string RunStatusDotColor(string? status, bool dark) => status switch
    {
        RunStatus.Succeeded => dark ? "#2cd4b0" : "#059669",
        RunStatus.Failed => dark ? "#f87171" : "#dc2626",
        RunStatus.Skipped or RunStatus.Expired or RunStatus.Interrupted or RunStatus.Cancelled => dark ? "#f5a623" : "#d97706",
        RunStatus.Running => dark ? "#60a5fa" : "#125cec",
        _ => dark ? "#909098" : "#5f7391"
    };

    static string RunStatusClass(string? status) => status switch
    {
        RunStatus.Succeeded => "schedPill ok",
        RunStatus.Failed => "schedPill err",
        RunStatus.Skipped or RunStatus.Expired or RunStatus.Interrupted or RunStatus.Cancelled => "schedPill warn",
        RunStatus.Running => "schedPill run",
        _ => "schedPill dim"
    };

    Div ScheduleView()
    {
        SyncScheduleLivePolling();
        scheduleScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        scheduleScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);
        scheduleRunsScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        scheduleRunsScroll.ScrollbarThumbColor = scheduleScroll.ScrollbarThumbColor;

        var allTasks = schedules.GetTasks();
        var recentRuns = schedules.GetRuns(limit: 200);
        var nowUtc = schedules.UtcNow;
        var tz = schedules.TimeZone;

        int enabledCount = allTasks.Count(t => t.Enabled);
        var nextUpcoming = allTasks
            .Where(t => t.Enabled && t.NextRunUtc != null)
            .OrderBy(t => t.NextRunUtc!.Value)
            .FirstOrDefault();
        int recentFailures = recentRuns.Count(r => r.Status == RunStatus.Failed);

        var header = Box("row clipPageTop",
            T("定时任务", "h2"),
            Box("row center clipStatusPill" + (schedules.StorageError != null ? " paused" : ""),
                Dot(schedules.StorageError != null ? "#ef4444" : Mint),
                T(schedules.StorageError != null ? "存储异常 · 已暂停派发" : "本机运行中 · 休眠或退出期间跳过")));

        header.Children.Add(Space());
        if (scheduleSubTab == 1 && recentRuns.Length > 0)
            header.Children.Add(Click("center clipDangerOutline", () => Change(() => showScheduleClearConfirm = true), T("清空记录")));
        header.Children.Add(Click("center assistantBtn assistantPrimary", OpenNewScheduleDrawer, T("＋ 新建任务")));

        var summaryStrip = Box("row schedSummaryRow",
            Box("row card schedMiniCard grow",
                Box("col grow",
                    T("最近即将执行", "note dim"),
                    T(nextUpcoming != null
                        ? $"{nextUpcoming.Name} · {ScheduleCalculator.FormatLocalShort(DateTimeOffset.FromUnixTimeMilliseconds(nextUpcoming.NextRunUtc!.Value), nowUtc, tz)}"
                        : "暂无已启用的计划任务", "bold small")),
                Box("center schedPill blue", T($"已启用 {enabledCount} / {allTasks.Length}"))),
            Box("row card schedMiniCard grow",
                Box("col grow",
                    T("近期异常", "note dim"),
                    T(recentFailures > 0 ? $"{recentFailures} 条失败记录需关注" : "暂无失败记录", recentFailures > 0 ? "bold small error" : "bold small")),
                Click("center clipBtn", () => Change(() =>
                {
                    scheduleSubTab = 1;
                    scheduleRunStatusFilter = recentFailures > 0 ? 2 : 0;
                    scheduleRunTaskFilter = "";
                    ResetScheduleScroll();
                }), T("查看记录"))));

        var subTabs = Box("row sectionTabs schedSubTabs",
            Click("center deviceTab schedTabBtn" + (scheduleSubTab == 0 ? " selected" : ""),
                () => Change(() => { scheduleSubTab = 0; ResetScheduleScroll(); }),
                T($"任务列表 ({allTasks.Length})")),
            Click("center deviceTab schedTabBtn" + (scheduleSubTab == 1 ? " selected" : ""),
                () => Change(() => { scheduleSubTab = 1; ResetScheduleScroll(); }),
                T($"执行记录 ({recentRuns.Length})")));

        var toolbar = Box("row schedToolbar", subTabs);

        if (scheduleSubTab == 0)
        {
            Div TypeChip(int mode, string label) => Click(
                "row center filterChip" + (scheduleTypeFilter == mode ? " active" : ""),
                () => Change(() => { scheduleTypeFilter = mode; ResetScheduleScroll(); }),
                T(label));

            toolbar.Children.Add(Box("row schedFilterGroup",
                TypeChip(0, "全部"),
                TypeChip(1, "提醒"),
                TypeChip(2, "电脑"),
                TypeChip(3, "脚本"),
                TypeChip(4, "AI")));
            toolbar.Children.Add(Space());
            toolbar.Children.Add(new TextBox
            {
                Key = "sched-search",
                Text = scheduleQuery,
                Watermark = "搜索任务名称…",
                TextChanged = v => Change(() => { scheduleQuery = v; ResetScheduleScroll(); }),
                Style = FieldStyle("width:180px;height:34px;font-size:13px;border-radius:9px")
            });
        }
        else
        {
            Div StatusChip(int mode, string label) => Click(
                "row center filterChip" + (scheduleRunStatusFilter == mode ? " active" : ""),
                () => Change(() => { scheduleRunStatusFilter = mode; ResetScheduleScroll(); }),
                T(label));

            toolbar.Children.Add(Box("row schedFilterGroup",
                StatusChip(0, "全部结果"),
                StatusChip(1, "成功"),
                StatusChip(2, "失败"),
                StatusChip(3, "跳过/取消")));
            if (!string.IsNullOrEmpty(scheduleRunTaskFilter))
            {
                toolbar.Children.Add(Click("center clipBtn",
                    () => Change(() => { scheduleRunTaskFilter = ""; ResetScheduleScroll(); }),
                    T("清除任务筛选 ✕")));
            }
            toolbar.Children.Add(Space());
            toolbar.Children.Add(T("历史默认保留 30 天", "note dim"));
        }

        Node body = scheduleSubTab == 0
            ? BuildScheduleTaskList(allTasks, recentRuns, nowUtc, tz)
            : BuildScheduleHistoryList(recentRuns, nowUtc, tz);

        var main = Box("col card pad grow clipMainCard", header);
        if (!string.IsNullOrWhiteSpace(schedules.StorageError))
        {
            main.Children.Add(Box("row schedErrorBanner", T(schedules.StorageError!, "small error bold")));
        }
        main.Children.Add(summaryStrip);
        main.Children.Add(toolbar);
        main.Children.Add(body);
        return main;
    }

    Node BuildScheduleTaskList(ScheduledTask[] allTasks, TaskRun[] recentRuns, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var latestRunsByTask = new Dictionary<string, TaskRun>(StringComparer.Ordinal);
        foreach (var r in recentRuns)
            latestRunsByTask.TryAdd(r.TaskId, r);

        string q = scheduleQuery.Trim();
        var filtered = allTasks.Where(t =>
            (scheduleTypeFilter == 0 ||
             (scheduleTypeFilter == 1 && t.Action.Kind == ActionKind.Reminder) ||
             (scheduleTypeFilter == 2 && t.Action.Kind == ActionKind.PcControl) ||
             (scheduleTypeFilter == 3 && t.Action.Kind == ActionKind.LaunchAppOrScript) ||
             (scheduleTypeFilter == 4 && t.Action.Kind == ActionKind.AiBrief)) &&
            (q.Length == 0 ||
             t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             ScheduleCalculator.DescribeAction(t.Action).Contains(q, StringComparison.OrdinalIgnoreCase))).ToArray();

        if (filtered.Length == 0)
        {
            return Box("col center grow gap",
                Art("Clock", 34, DarkMode ? "#6c6c75" : "#9db4d4"),
                T(allTasks.Length == 0 ? "还没有定时任务" : "没有匹配的任务", "h2"),
                T(allTasks.Length == 0
                    ? "点击右上角「＋ 新建任务」，统一管理提醒、锁屏/静音、本机脚本与 AI 编排。关窗驻留托盘期间自动运行，休眠或退出跳过不补跑。"
                    : "试试清空搜索词或切换上方任务分类。", "dim small"),
                allTasks.Length == 0
                    ? Click("center assistantBtn assistantPrimary", OpenNewScheduleDrawer, T("＋ 新建第一个任务"))
                    : Box(""));
        }

        return new ItemsRepeater
        {
            Key = "sched-tasks-repeater",
            Class = "vlist schedVList",
            ItemsSource = filtered,
            ItemKey = obj => ((ScheduledTask)obj!).Id,
            ItemHeight = null,
            EstimatedItemHeight = 96,
            RowGap = 8,
            Overscan = 5,
            ScrollController = scheduleScroll,
            Style = "flex:1;min-height:0;width:100%",
            ItemTemplate = obj =>
            {
                var task = (ScheduledTask)obj!;
                bool running = schedules.IsTaskRunning(task.Id);
                string nextText = !task.Enabled
                    ? "已暂停"
                    : task.NextRunUtc is long nextMs
                        ? ScheduleCalculator.FormatLocalShort(DateTimeOffset.FromUnixTimeMilliseconds(nextMs), nowUtc, tz)
                        : "已结束";

                string? runningRunId = running ? schedules.GetRunningRunId(task.Id) : null;
                var liveRunObj = runningRunId != null ? schedules.GetRun(runningRunId) : null;
                latestRunsByTask.TryGetValue(task.Id, out var latestRun);
                var targetRun = running ? (liveRunObj ?? latestRun) : latestRun;

                string? displayStatus = running ? RunStatus.Running : (task.LastRunStatus ?? latestRun?.Status);
                string lastClass = RunStatusClass(displayStatus);
                string spinnerColor = DarkMode ? "#60a5fa" : "#125cec";
                void OpenRunOrHistory() => Change(() =>
                {
                    if (targetRun != null)
                    {
                        OpenScheduleDetailDialog(targetRun);
                        return;
                    }
                    scheduleSubTab = 1;
                    scheduleRunTaskFilter = task.Id;
                    scheduleRunStatusFilter = 0;
                    ResetScheduleScroll();
                });

                Node statusPill;
                if (running)
                {
                    string runLabel = FormatCompactElapsed(liveRunObj != null ? Math.Max(0, nowUtc.ToUnixTimeMilliseconds() - liveRunObj.StartedAtUtc) : 0);
                    statusPill = Click("row center " + lastClass + " schedStatusPill",
                        OpenRunOrHistory,
                        ScheduleSpinnerIcon(12, spinnerColor, scheduleSpinnerFrame),
                        T(runLabel, "schedStatusText"),
                        T("›", "schedStatusChev"));
                }
                else if (!string.IsNullOrWhiteSpace(displayStatus))
                {
                    string shortLabel = TaskLastStatusLabel(displayStatus);
                    string finishTime = FormatCompactFinishTime(latestRun?.EndedAtUtc ?? task.LastRunAtUtc ?? latestRun?.StartedAtUtc, nowUtc, tz);
                    string pillText = string.IsNullOrEmpty(finishTime) ? shortLabel : $"{shortLabel} · {finishTime}";
                    var dot = new Div { Class = "schedStatusDot", Style = $"background-color:{RunStatusDotColor(displayStatus, DarkMode)}" };
                    statusPill = Click("row center " + lastClass + " schedStatusPill",
                        OpenRunOrHistory,
                        dot,
                        T(pillText, "schedStatusText"),
                        T("›", "schedStatusChev"));
                }
                else
                {
                    statusPill = Click("center " + lastClass + " schedStatusPill",
                        OpenRunOrHistory,
                        T("尚未执行", "schedStatusText"));
                }

                bool planMuted = !task.Enabled || task.NextRunUtc is null;
                string planBadgeText = planMuted ? nextText : $"下次 {nextText}";
                string planClockColor = DarkMode
                    ? (planMuted ? "#8c8c96" : "#60a5fa")
                    : (planMuted ? "#64748b" : "#125cec");

                return Click("row schedTaskCard" + (!task.Enabled && !running ? " paused" : ""),
                    () => OpenEditScheduleDrawer(task),
                    Box("center schedIconTile", ScheduleIcon(task.Icon, task.Action.Kind, 20, ThemeBlue)),
                    Box("col grow schedTaskMain",
                        Box("row schedTaskTitleRow",
                            Box("center schedTypeTag " + ActionTypeTagClass(task.Action.Kind), T(ActionTypeLabel(task.Action.Kind))),
                            T(task.Name, "schedTaskTitle")),
                        T(ScheduleCalculator.DescribeAction(task.Action), "schedTaskSub"),
                        Box("row schedPlanRow",
                            Box("row center schedPlanPill" + (planMuted ? " paused" : ""),
                                Art("Clock", 13, planClockColor),
                                T(planBadgeText, "schedPlanPillText")),
                            Box("schedPlanDot"),
                            T(ScheduleCalculator.DescribeTrigger(task.Trigger, tz), "schedPlanRule"))),
                    Box("row schedStatusCol", statusPill),
                    Box("row schedRowActions",
                        running
                            ? Click("center clipDangerOutline", () =>
                            {
                                var (ok, err) = schedules.CancelRunningTask(task.Id);
                                ShowScheduleToast(ok ? $"已取消「{task.Name}」的当前执行" : (err ?? "取消失败"),
                                    ok ? ToastLevel.Warn : ToastLevel.Error);
                            }, T("取消执行"))
                            : Click("center clipBtn", () => RequestRunNow(task), T("立即执行")),
                        task.Trigger.IsRepeating && task.Enabled
                            ? Click("center clipBtn", () =>
                            {
                                var (ok, err) = schedules.SkipNext(task.Id);
                                ShowScheduleToast(ok ? $"已跳过「{task.Name}」的下一次执行" : (err ?? "跳过失败"),
                                    ok ? ToastLevel.Info : ToastLevel.Error);
                            }, T("跳过下次"))
                            : Box(""),
                        BuildTaskSwitch(task)));
            }
        };
    }

    Div BuildTaskSwitch(ScheduledTask task)
    {
        var wrap = Box("center", new ToggleSwitch
        {
            IsChecked = task.Enabled,
            IsCheckedChanged = v =>
            {
                var (ok, err) = schedules.SetEnabled(task.Id, v);
                if (!ok) ShowScheduleToast(err ?? "状态切换失败", ToastLevel.Error);
                else ShowScheduleToast(v ? $"已启用「{task.Name}」" : $"已暂停「{task.Name}」",
                    v ? ToastLevel.Info : ToastLevel.Warn);
            }
        });
        wrap.OnClick = e => e.StopPropagation();
        return wrap;
    }

    Node BuildScheduleHistoryList(TaskRun[] runs, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        var filtered = runs.Where(r =>
            (string.IsNullOrEmpty(scheduleRunTaskFilter) || r.TaskId == scheduleRunTaskFilter) &&
            (scheduleRunStatusFilter == 0 ||
             (scheduleRunStatusFilter == 1 && r.Status == RunStatus.Succeeded) ||
             (scheduleRunStatusFilter == 2 && r.Status == RunStatus.Failed) ||
             (scheduleRunStatusFilter == 3 && r.Status is RunStatus.Skipped or RunStatus.Expired or RunStatus.Interrupted or RunStatus.Cancelled))).ToArray();

        if (filtered.Length == 0)
        {
            return Box("col center grow gap",
                Art("Clock", 32, DarkMode ? "#6c6c75" : "#9db4d4"),
                T("暂无匹配的执行记录", "h2"),
                T("任务触发、手动执行或离线跳过后，结果会记录在这里。", "dim small"));
        }

        return new ItemsRepeater
        {
            Key = "sched-runs-repeater",
            Class = "vlist schedVList",
            ItemsSource = filtered,
            ItemKey = obj => ((TaskRun)obj!).RunId,
            ItemHeight = null,
            EstimatedItemHeight = 64,
            RowGap = 8,
            Overscan = 6,
            ScrollController = scheduleRunsScroll,
            Style = "flex:1;min-height:0;width:100%",
            ItemTemplate = obj =>
            {
                var run = (TaskRun)obj!;
                string when = ScheduleCalculator.FormatLocalShort(DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAtUtc), nowUtc, tz);
                bool runActive = run.Status == RunStatus.Running;
                string dur = run.EndedAtUtc is long endMs && endMs >= run.StartedAtUtc
                    ? FormatDurationMs(endMs - run.StartedAtUtc)
                    : runActive
                        ? FormatDurationMs(Math.Max(0, nowUtc.ToUnixTimeMilliseconds() - run.StartedAtUtc))
                        : "—";
                string mode = run.IsManual ? "手动运行" : "计划触发";

                return Click("row schedRunRow", () => Change(() => OpenScheduleDetailDialog(run)),
                    Box("col grow schedTaskMain",
                        Box("row schedTaskTitleRow",
                            T(run.TaskNameSnapshot, "bold small"),
                            Box("center schedTypeTag", T(mode))),
                        T(string.IsNullOrWhiteSpace(run.Reason) ? run.ResultSummary : $"{run.ResultSummary} · {run.Reason}", "note dim")),
                    T(when, "small dim"),
                    T(dur, "note dim schedDurCol"),
                    runActive
                        ? Click("center clipDangerOutline", () =>
                        {
                            var (ok, err) = schedules.CancelRun(run.RunId);
                            ShowScheduleToast(ok ? $"已取消「{run.TaskNameSnapshot}」的当前执行" : (err ?? "取消失败"),
                                ok ? ToastLevel.Warn : ToastLevel.Error);
                        }, T("取消"))
                        : Box(""),
                    runActive
                        ? Box("row center " + RunStatusClass(run.Status) + " schedStatusPill",
                            ScheduleSpinnerIcon(12, DarkMode ? "#60a5fa" : "#125cec", scheduleSpinnerFrame),
                            T(RunStatus.Label(run.Status)))
                        : Box("center " + RunStatusClass(run.Status), T(RunStatus.Label(run.Status))));
            }
        };
    }

    Div? ScheduleDrawerOverlay()
    {
        if (!showScheduleDrawer || scheduleDraft == null) return null;

        scheduleDrawerScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        scheduleDrawerScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        SyncNumericDraftFields();
        var draft = scheduleDraft;
        var tz = schedules.TimeZone;
        var nowUtc = schedules.UtcNow;

        Div TriggerChip(TriggerKind kind, string label) => Click(
            "center clipPresetChip" + (draft.Trigger.Kind == kind ? " active" : ""),
            () => Change(() =>
            {
                draft.Trigger.Kind = kind;
                if (!scheduleTimeUserEdited)
                {
                    if (kind == TriggerKind.Once)
                    {
                        var nextHour = TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime.AddHours(1);
                        draft.Trigger.OnceDate = nextHour.ToString("yyyy-MM-dd");
                        draft.Trigger.TimeOfDay = $"{nextHour.Hour:00}:00";
                    }
                    else if (kind is TriggerKind.Daily or TriggerKind.Weekdays)
                    {
                        draft.Trigger.TimeOfDay = "09:00";
                    }
                }
            }),
            T(label));

        Div ActionChip(ActionKind kind, string label) => Click(
            "center clipPresetChip" + (draft.Action.Kind == kind ? " active" : ""),
            () => Change(() =>
            {
                draft.Action.Kind = kind;
                if (!scheduleIconUserPicked) draft.Icon = ScheduleIcons.DefaultFor(kind);
            }),
            T(label));

        var triggerSection = Box("col clipSettingGroup",
            T("触发时间", "bold small"),
            Box("row schedChipWrap",
                TriggerChip(TriggerKind.Once, "单次"),
                TriggerChip(TriggerKind.Countdown, "倒计时"),
                TriggerChip(TriggerKind.Daily, "每天"),
                TriggerChip(TriggerKind.Weekdays, "指定星期"),
                TriggerChip(TriggerKind.Interval, "固定间隔")));

        switch (draft.Trigger.Kind)
        {
            case TriggerKind.Once:
                triggerSection.Children.Add(Box("row schedFieldRow",
                    Box("col grow",
                        T("日期（YYYY-MM-DD）", "note dim"),
                        new TextBox
                        {
                            Key = "sched-once-date",
                            Text = draft.Trigger.OnceDate,
                            Watermark = "2026-12-23",
                            TextChanged = v => Change(() => draft.Trigger.OnceDate = v),
                            Style = FieldStyle("height:34px;font-size:13px;border-radius:8px")
                        }),
                    Box("col grow",
                        T("时间（HH:mm）", "note dim"),
                        new TextBox
                        {
                            Key = "sched-once-time",
                            Text = draft.Trigger.TimeOfDay,
                            Watermark = "18:30",
                            TextChanged = v => Change(() => { draft.Trigger.TimeOfDay = v; scheduleTimeUserEdited = true; }),
                            Style = FieldStyle("height:34px;font-size:13px;border-radius:8px")
                        })));
                break;

            case TriggerKind.Countdown:
                triggerSection.Children.Add(Box("row schedFieldRow",
                    T("倒计时分钟数", "small"),
                    new TextBox
                    {
                        Key = "sched-cd-min",
                        Text = scheduleDraftCountdown,
                        Watermark = "30",
                        TextChanged = v => Change(() => scheduleDraftCountdown = v),
                        Style = FieldStyle("width:90px;height:34px;font-size:13px;border-radius:8px")
                    },
                    T("分钟后触发一次（过期自动失效）", "note dim")));
                break;

            case TriggerKind.Daily:
                triggerSection.Children.Add(Box("row schedFieldRow",
                    T("每天触发时间（HH:mm）", "small"),
                    new TextBox
                    {
                        Key = "sched-daily-time",
                        Text = draft.Trigger.TimeOfDay,
                        Watermark = "09:00",
                        TextChanged = v => Change(() => { draft.Trigger.TimeOfDay = v; scheduleTimeUserEdited = true; }),
                        Style = FieldStyle("width:110px;height:34px;font-size:13px;border-radius:8px")
                    }));
                break;

            case TriggerKind.Weekdays:
                triggerSection.Children.Add(BuildWeekdayPicker(draft.Trigger));
                triggerSection.Children.Add(Box("row schedFieldRow",
                    T("触发时间（HH:mm）", "small"),
                    new TextBox
                    {
                        Key = "sched-wk-time",
                        Text = draft.Trigger.TimeOfDay,
                        Watermark = "18:30",
                        TextChanged = v => Change(() => { draft.Trigger.TimeOfDay = v; scheduleTimeUserEdited = true; }),
                        Style = FieldStyle("width:110px;height:34px;font-size:13px;border-radius:8px")
                    },
                    T("按星期计算，不自动识别调休", "note dim")));
                break;

            case TriggerKind.Interval:
                triggerSection.Children.Add(BuildWeekdayPicker(draft.Trigger));
                triggerSection.Children.Add(Box("row schedFieldRow",
                    Box("col grow",
                        T("窗口开始", "note dim"),
                        new TextBox
                        {
                            Key = "sched-iv-start",
                            Text = draft.Trigger.WindowStart,
                            Watermark = "09:00",
                            TextChanged = v => Change(() => draft.Trigger.WindowStart = v),
                            Style = FieldStyle("height:34px;font-size:13px;border-radius:8px")
                        }),
                    Box("col grow",
                        T("窗口结束（不含）", "note dim"),
                        new TextBox
                        {
                            Key = "sched-iv-end",
                            Text = draft.Trigger.WindowEnd,
                            Watermark = "18:00",
                            TextChanged = v => Change(() => draft.Trigger.WindowEnd = v),
                            Style = FieldStyle("height:34px;font-size:13px;border-radius:8px")
                        }),
                    Box("col grow",
                        T("间隔（分钟）", "note dim"),
                        new TextBox
                        {
                            Key = "sched-iv-min",
                            Text = scheduleDraftInterval,
                            Watermark = "45",
                            TextChanged = v => Change(() => scheduleDraftInterval = v),
                            Style = FieldStyle("height:34px;font-size:13px;border-radius:8px")
                        })));
                break;
        }

        var actionSection = Box("col clipSettingGroup",
            T("执行动作", "bold small"),
            Box("row schedChipWrap",
                ActionChip(ActionKind.Reminder, "桌面提醒"),
                ActionChip(ActionKind.PcControl, "电脑控制"),
                ActionChip(ActionKind.LaunchAppOrScript, "程序与脚本"),
                ActionChip(ActionKind.AiBrief, "AI 编排")));

        switch (draft.Action.Kind)
        {
            case ActionKind.Reminder:
                actionSection.Children.Add(new TextBox
                {
                    Key = "sched-rem-title",
                    Text = draft.Action.ReminderTitle,
                    Watermark = "提醒标题（留空默认使用任务名称）",
                    TextChanged = v => Change(() => draft.Action.ReminderTitle = v),
                    Style = FieldStyle("width:100%;height:34px;font-size:13px;border-radius:8px")
                });
                actionSection.Children.Add(new TextBox
                {
                    Key = "sched-rem-body",
                    Text = draft.Action.ReminderBody,
                    Watermark = "提醒内容，例如：站起来走两分钟、喝杯水",
                    TextChanged = v => Change(() => draft.Action.ReminderBody = v),
                    Style = FieldStyle("width:100%;height:34px;font-size:13px;border-radius:8px")
                });
                break;

            case ActionKind.PcControl:
                Div PcChip(PcControlKind cmd, string label) => Click(
                    "center clipPresetChip" + (draft.Action.PcCommand == cmd ? " active" : ""),
                    () => Change(() => draft.Action.PcCommand = cmd),
                    T(label));
                actionSection.Children.Add(Box("row schedChipWrap",
                    PcChip(PcControlKind.LockScreen, "锁定本机"),
                    PcChip(PcControlKind.TurnOffDisplay, "关闭显示器"),
                    PcChip(PcControlKind.SetMute, "设为静音"),
                    PcChip(PcControlKind.SetVolume, "设置音量")));
                if (draft.Action.PcCommand == PcControlKind.SetVolume)
                {
                    actionSection.Children.Add(Box("row schedFieldRow",
                        T("目标音量（0～100%）", "small"),
                        new TextBox
                        {
                            Key = "sched-pc-vol",
                            Text = scheduleDraftVolume,
                            Watermark = "30",
                            TextChanged = v => Change(() => scheduleDraftVolume = v),
                            Style = FieldStyle("width:84px;height:34px;font-size:13px;border-radius:8px")
                        }));
                }
                else if (draft.Action.PcCommand == PcControlKind.SetMute)
                {
                    actionSection.Children.Add(T("显式设为静音（重复触发不会反向解除静音）。", "note dim"));
                }
                break;

            case ActionKind.LaunchAppOrScript:
                actionSection.Children.Add(Box("row schedFieldRow",
                    new TextBox
                    {
                        Key = "sched-exe-path",
                        Text = draft.Action.ExecutablePath,
                        Watermark = "请选择本机程序或脚本路径（.exe / .ps1 / .py / .bat）",
                        TextChanged = v => Change(() => ApplyScheduleExecutablePath(draft.Action, v, fromPicker: false)),
                        Style = FieldStyle("flex:1;height:34px;font-size:13px;border-radius:8px")
                    },
                    Click("center schedBrowseBtn", BrowseScheduleExecutable, T("选择文件"))));
                actionSection.Children.Add(new TextBox
                {
                    Key = "sched-exe-args",
                    Text = scheduleDraftArgs,
                    Watermark = "可选参数（空格分隔，含空格请用引号包裹）",
                    TextChanged = v => Change(() => scheduleDraftArgs = v),
                    Style = FieldStyle("width:100%;height:34px;font-size:13px;border-radius:8px")
                });
                actionSection.Children.Add(Box("row schedFieldRow",
                    new TextBox
                    {
                        Key = "sched-exe-cwd",
                        Text = draft.Action.WorkingDirectory,
                        Watermark = "工作目录（留空默认文件所在目录）",
                        TextChanged = v => Change(() => draft.Action.WorkingDirectory = v),
                        Style = FieldStyle("flex:1;height:34px;font-size:13px;border-radius:8px")
                    },
                    Click("center schedBrowseBtn", BrowseScheduleWorkingDir, T("选择目录"))));
                actionSection.Children.Add(Box("row schedFieldRow",
                    T("超时时间（秒）", "small"),
                    new TextBox
                    {
                        Key = "sched-exe-timeout",
                        Text = scheduleDraftTimeout,
                        Watermark = "120",
                        TextChanged = v => Change(() => scheduleDraftTimeout = v),
                        Style = FieldStyle("width:90px;height:34px;font-size:13px;border-radius:8px")
                    },
                    T("等待进程退出并采集输出与退出码，超时自动终止。", "note dim grow")));
                break;

            case ActionKind.AiBrief:
                draft.Action.WorkflowVersion = 2;

                Div AiProviderChip(AiBriefProvider provider, string label) => Click(
                    "center clipPresetChip" + (draft.Action.AiProvider == provider ? " active" : ""),
                    () => Change(() =>
                    {
                        bool switched = draft.Action.AiProvider != provider;
                        if (switched)
                        {
                            if (scheduleFetchedModels.Contains(draft.Action.AiModel, StringComparer.OrdinalIgnoreCase))
                                draft.Action.AiModel = "";
                            ResetScheduleModelFetch();
                        }
                        draft.Action.AiProvider = provider;
                        if (switched) ApplyDetectedCliPath(draft.Action, forceReplace: true);
                    }),
                    T(label));

                actionSection.Children.Add(Box("row schedChipWrap",
                    AiProviderChip(AiBriefProvider.CustomApi, "自定义 API"),
                    AiProviderChip(AiBriefProvider.CodexCli, "Codex CLI"),
                    AiProviderChip(AiBriefProvider.AgyCli, "AGY CLI"),
                    AiProviderChip(AiBriefProvider.Assistant, "复用 AI 助手")));

                switch (draft.Action.AiProvider)
                {
                    case AiBriefProvider.CustomApi:
                        bool hasSavedKey = schedules.HasSavedAiSecret(draft.Action.AiSecretRef);
                        draft.Action.AiApiMode = "auto";
                        actionSection.Children.Add(new TextBox
                        {
                            Key = "sched-ai-endpoint",
                            Text = draft.Action.AiEndpoint,
                            Watermark = "接口地址（自动识别 Chat / Responses，如 https://api.openai.com/v1）",
                            TextChanged = v => Change(() => { draft.Action.AiEndpoint = v; ResetScheduleModelFetch(); }),
                            Style = FieldStyle("width:100%;height:34px;font-size:13px;border-radius:8px")
                        });
                        actionSection.Children.Add(new AwAUI.UI.Input
                        {
                            Key = "sched-ai-key",
                            InputType = "password",
                            IsSensitive = true,
                            Value = scheduleDraftAiApiKey,
                            Placeholder = hasSavedKey ? "API Key 已加密保存（留空保持不变，输入可覆盖）" : "填写 API Key（DPAPI 独立加密保存）",
                            OnInput = e => Change(() => scheduleDraftAiApiKey = e.Value),
                            Style = FieldStyle("width:100%;height:34px;font-size:13px;border-radius:8px;padding:0 9px")
                        });
                        actionSection.Children.Add(BuildScheduleModelPicker(
                            draft.Action,
                            "sched-ai-model",
                            "模型名称，可直接输入或点击右侧拉取"));
                        break;

                    case AiBriefProvider.CodexCli:
                        actionSection.Children.Add(BuildScheduleModelPicker(
                            draft.Action,
                            "sched-codex-model",
                            "模型名称（留空用默认，或点击右侧拉取）"));
                        actionSection.Children.Add(Box("row schedFieldRow",
                            new TextBox
                            {
                                Key = "sched-codex-path",
                                Text = draft.Action.AiCliPath,
                                Watermark = "Codex CLI 路径（留空自动检测本机 codex）",
                                TextChanged = v => Change(() => draft.Action.AiCliPath = v),
                                Style = FieldStyle("flex:1;height:34px;font-size:13px;border-radius:8px")
                            },
                            Click("center schedBrowseBtn", () => BrowseScheduleCliBinary("选择 Codex CLI 可执行文件"), T("选择文件"))));
                        break;

                    case AiBriefProvider.AgyCli:
                        actionSection.Children.Add(BuildScheduleModelPicker(
                            draft.Action,
                            "sched-agy-model",
                            "模型名称（留空用默认，或点击右侧拉取）"));
                        actionSection.Children.Add(Box("row schedFieldRow",
                            new TextBox
                            {
                                Key = "sched-agy-path",
                                Text = draft.Action.AiCliPath,
                                Watermark = "AGY CLI 路径（留空自动检测本机 agy）",
                                TextChanged = v => Change(() => draft.Action.AiCliPath = v),
                                Style = FieldStyle("flex:1;height:34px;font-size:13px;border-radius:8px")
                            },
                            Click("center schedBrowseBtn", () => BrowseScheduleCliBinary("选择 AGY CLI 可执行文件"), T("选择文件"))));
                        break;

                    case AiBriefProvider.Assistant:
                        var (asstOk, asstMsg) = schedules.CheckAiCapability(draft.Action, hasPendingApiKey: false);
                        if (!asstOk)
                        {
                            actionSection.Children.Add(Box("col schedAiNotice warn",
                                T(asstMsg, "note error bold"),
                                Click("row link", () => { showScheduleDrawer = false; Go(8); }, T("前往 AI 助手配置 →", "note"))));
                        }
                        else
                        {
                            actionSection.Children.Add(T("将自动复用「AI 助手」已保存的自定义文本模型配置。", "note dim"));
                        }
                        break;
                }

                actionSection.Children.Add(BuildScrollablePromptBox(
                    "sched-ai-prompt",
                    draft.Action.CustomPrompt,
                    "直接描述你要 AI 完成的任务，例如：用 git 拉取 D:\\Workspace\\MyHub 最新代码，按成员统计今日提交并整理工作日志。",
                    v => Change(() => draft.Action.CustomPrompt = v),
                    schedulePromptScroll));
                break;
        }

        var notifySection = Box("col clipSettingGroup",
            T("通知偏好", "bold small"),
            Box("row clipSettingRow",
                T("执行失败时弹出桌面通知", "small"),
                Space(),
                new ToggleSwitch
                {
                    IsChecked = draft.Notify.OnFailure,
                    IsCheckedChanged = v => Change(() => draft.Notify.OnFailure = v)
                }),
            draft.Action.Kind is ActionKind.PcControl or ActionKind.LaunchAppOrScript
                ? Box("row clipSettingRow",
                    T("执行成功时也弹出通知", "small"),
                    Space(),
                    new ToggleSwitch
                    {
                        IsChecked = draft.Notify.OnSuccess,
                        IsCheckedChanged = v => Change(() => draft.Notify.OnSuccess = v)
                    })
                : Box("row clipSettingRow",
                    T(draft.Action.Kind == ActionKind.AiBrief ? "AI 编排完成后弹出桌面通知（锁屏隐藏正文）" : "到期时弹出桌面提醒通知", "small"),
                    Space(),
                    new ToggleSwitch
                    {
                        IsChecked = draft.Action.Kind == ActionKind.AiBrief ? draft.Notify.OnAiBrief : draft.Notify.OnReminder,
                        IsCheckedChanged = v => Change(() =>
                        {
                            if (draft.Action.Kind == ActionKind.AiBrief) draft.Notify.OnAiBrief = v;
                            else draft.Notify.OnReminder = v;
                        })
                    }));

        var previewTimes = ScheduleCalculator.PreviewNext(draft.Trigger, nowUtc, tz, maxCount: 3);
        var previewBox = Box("col schedPreviewBox",
            T(ScheduleCalculator.DescribeTaskRecap(draft, tz), "note bold"),
            previewTimes.Length > 0
                ? Box("row schedChipWrap", [.. previewTimes.Select(p =>
                    Box("center schedPreviewTag", T(ScheduleCalculator.FormatLocalShort(p.PlannedUtc, nowUtc, tz))))])
                : T("当前时间配置无效或已过期，请检查上方日期/时间。", "note error"));

        string activeIcon = ScheduleIcons.Normalize(draft.Icon, draft.Action.Kind);
        var form = Box("col gap",
            Box("col clipSettingGroup",
                T("任务名称", "bold small"),
                Box("row schedNameRow",
                    Click("center schedIconTrigger",
                        () => Change(() => showScheduleIconPicker = true),
                        ScheduleIcon(activeIcon, draft.Action.Kind, 20, ThemeBlue)),
                    new TextBox
                    {
                        Key = "sched-name",
                        Text = draft.Name,
                        Watermark = "例如：起身活动、下班锁屏、项目备份、每日研发日报",
                        TextChanged = v => Change(() => draft.Name = v),
                        Style = FieldStyle("flex:1;height:38px;font-size:14px;border-radius:9px")
                    })),
            triggerSection,
            actionSection,
            notifySection,
            previewBox);

        var scroller = new ScrollViewer
        {
            Key = "sched-drawer-scroll",
            VerticalScroll = true,
            HorizontalScroll = false,
            ScrollController = scheduleDrawerScroll,
            Style = "flex:1;min-height:0;width:100%",
            Content = form
        };

        var footer = Box("row clipSettingsFoot");
        if (!scheduleIsNew)
        {
            var currentId = draft.Id;
            footer.Children.Add(Click("center schedFootBtn compact", () =>
            {
                var (ok, err, copy) = schedules.DuplicateTask(currentId);
                showScheduleDrawer = false;
                showScheduleIconPicker = false;
                scheduleDraft = null;
                ShowScheduleToast(ok && copy != null ? $"已复制为「{copy.Name}」（默认暂停）" : (err ?? "复制失败"),
                    ok && copy != null ? ToastLevel.Info : ToastLevel.Error);
            }, T("复制")));
            footer.Children.Add(Click("center schedFootBtn compact dangerOutline", () =>
            {
                scheduleConfirmDeleteTask = draft.Clone();
                Invalidate();
            }, T("删除")));
        }
        footer.Children.Add(Space());
        footer.Children.Add(Click("center schedFootBtn", () => Change(() => { showScheduleDrawer = false; showScheduleIconPicker = false; scheduleDraft = null; }), T("取消")));
        footer.Children.Add(Click("center schedFootBtn primary", SaveScheduleDraft, T("保存任务")));

        var drawer = Box("col schedDrawer",
            Box("row split",
                Box("col",
                    T(scheduleIsNew ? "新建定时任务" : "编辑定时任务", "h2"),
                    T("直接填写触发时间、执行动作与通知偏好", "note dim")),
                ModalCloseButton(() => Change(() => { showScheduleDrawer = false; showScheduleIconPicker = false; scheduleDraft = null; }))),
            scroller,
            footer);
        drawer.OnClick = e => e.StopPropagation();

        var backdrop = Box("row schedDrawerBackdrop", drawer);
        backdrop.OnClick = _ => Change(() => { showScheduleDrawer = false; showScheduleIconPicker = false; scheduleDraft = null; });
        return backdrop;
    }

    Div? ScheduleIconPickerOverlay()
    {
        if (!showScheduleIconPicker || scheduleDraft == null) return null;
        var draft = scheduleDraft;
        string activeIcon = ScheduleIcons.Normalize(draft.Icon, draft.Action.Kind);

        var grid = Box("row schedIconGrid");
        foreach (var preset in ScheduleIcons.Presets)
        {
            bool picked = preset.Key == activeIcon;
            string iconColor = picked ? "#ffffff" : ThemeInk;
            var presetKey = preset.Key;
            grid.Children.Add(Click(
                "center schedIconOption" + (picked ? " active" : ""),
                () => Change(() =>
                {
                    draft.Icon = presetKey;
                    scheduleIconUserPicked = true;
                    showScheduleIconPicker = false;
                }),
                ScheduleIcon(presetKey, draft.Action.Kind, 20, iconColor)));
        }

        var dialog = Box("col schedIconModal",
            Box("row split",
                T("选择任务图标", "h2"),
                ModalCloseButton(() => Change(() => showScheduleIconPicker = false))),
            grid);
        dialog.OnClick = e => e.StopPropagation();

        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(() => showScheduleIconPicker = false);
        return backdrop;
    }

    Div BuildWeekdayPicker(ScheduleTrigger trigger)
    {
        string[] labels = ["", "一", "二", "三", "四", "五", "六", "日"];
        var selected = new HashSet<int>(trigger.DaysOfWeek ?? []);
        var row = Box("row schedChipWrap");
        for (int d = 1; d <= 7; d++)
        {
            int day = d;
            bool on = selected.Contains(day);
            row.Children.Add(Click("center clipPresetChip" + (on ? " active" : ""), () => Change(() =>
            {
                var next = new HashSet<int>(trigger.DaysOfWeek ?? []);
                if (!next.Add(day)) next.Remove(day);
                trigger.DaysOfWeek = next.OrderBy(x => x).ToArray();
            }), T("周" + labels[day])));
        }
        return row;
    }

    Div? ScheduleRunDetailOverlay()
    {
        if (scheduleDetailRun == null) return null;
        var run = schedules.GetRun(scheduleDetailRun.RunId) ?? scheduleDetailRun;
        scheduleDetailRun = run;
        bool isRunning = run.Status == RunStatus.Running;
        var tz = schedules.TimeZone;
        var nowUtc = schedules.UtcNow;

        string planned = ScheduleCalculator.FormatLocalShort(DateTimeOffset.FromUnixTimeMilliseconds(run.PlannedAtUtc), nowUtc, tz);
        string started = ScheduleCalculator.FormatLocalShort(DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAtUtc), nowUtc, tz);
        string dur = run.EndedAtUtc is long endMs && endMs >= run.StartedAtUtc
            ? FormatDurationMs(endMs - run.StartedAtUtc)
            : isRunning
                ? FormatDurationMs(Math.Max(0, nowUtc.ToUnixTimeMilliseconds() - run.StartedAtUtc))
                : "—";
        var liveTask = schedules.GetTask(run.TaskId);
        string liveLog = schedules.GetInMemoryLiveLog(run.RunId);
        string fullLog = !string.IsNullOrWhiteSpace(liveLog) ? liveLog : run.ConsoleLog;

        if (isRunning && (scheduleLastConsoleRunId != run.RunId || scheduleLastConsoleLen != fullLog.Length))
        {
            scheduleLastConsoleRunId = run.RunId;
            scheduleLastConsoleLen = fullLog.Length;
            if (fullLog.Length > 0)
                scheduleRunDetailScroll.JumpTo(0, 1_000_000);
        }

        var detailText = string.IsNullOrWhiteSpace(run.DetailText) ? run.ResultSummary : run.DetailText;
        bool hasMafDetail = MafAgentRuntime.TryParseExecutionDetail(run.DetailText, out string engineLabel, out var traces, out string mafOutput);
        bool isScriptRun = liveTask?.Action.Kind == ActionKind.LaunchAppOrScript ||
                           detailText.StartsWith("脚本 ", StringComparison.Ordinal);
        bool hasLogTab = hasMafDetail && !string.IsNullOrWhiteSpace(fullLog);
        if (!hasLogTab) scheduleDetailTab = 0;

        bool usingDarkConsole = isRunning ||
                                (hasLogTab && scheduleDetailTab == 1) ||
                                (!hasMafDetail && (!string.IsNullOrWhiteSpace(fullLog) || isScriptRun));

        scheduleRunDetailScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        scheduleRunDetailScroll.ScrollbarThumbColor = usingDarkConsole || DarkMode
            ? AwAUI.Color.FromRgba(140, 140, 152, 145)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        Div BuildConsoleFrame(string text, bool live, int maxHeight = 450) =>
            Box("col schedConsoleFrame",
                live
                    ? Box("row schedConsoleLiveBar",
                        Box("row schedConsoleLive", Dot(ThemeBlue), T("实时输出", "schedConsoleLiveText")))
                    : Box(""),
                new ScrollViewer
                {
                    Key = "sched-detail-scroll",
                    VerticalScroll = true,
                    HorizontalScroll = false,
                    ScrollController = scheduleRunDetailScroll,
                    Style = $"max-height:{maxHeight}px;width:100%",
                    Content = Box("schedConsolePad",
                        T(text.Length > 0 ? text : "进程已启动，正在等待命令行输出…", "schedConsoleText selectable"))
                },
                text.Length > 0
                    ? Click("center schedConsoleCopyBtn", () =>
                    {
                        if (UiSupport.CopyText(text)) ShowScheduleToast("已复制全部输出");
                        else ShowScheduleToast("复制失败", ToastLevel.Error);
                    }, T("复制全部"))
                    : Box(""));

        Node detailBody;
        if (isRunning)
        {
            detailBody = BuildConsoleFrame(fullLog, live: true);
        }
        else if (hasMafDetail)
        {
            var col = Box("col gap");
            if (hasLogTab)
            {
                col.Children.Add(Box("row schedDetailTabs",
                    Click("center schedDetailTab" + (scheduleDetailTab == 0 ? " active" : ""),
                        () => Change(() => { scheduleDetailTab = 0; scheduleRunDetailScroll.JumpTo(0, 0); }),
                        T("执行结果")),
                    Click("center schedDetailTab" + (scheduleDetailTab == 1 ? " active" : ""),
                        () => Change(() => { scheduleDetailTab = 1; scheduleRunDetailScroll.JumpTo(0, 0); }),
                        T("完整命令行输出"))));
            }

            if (hasLogTab && scheduleDetailTab == 1)
            {
                col.Children.Add(BuildConsoleFrame(fullLog, live: false, maxHeight: 420));
                detailBody = col;
            }
            else
            {
                var mafContent = Box("col gap");
                if (traces.Length > 0)
                {
                    var traceList = Box("col schedTraceList");
                    foreach (var st in traces)
                    {
                        bool failedStep = st.Status == "失败";
                        string stDur = FormatDurationMs(st.ElapsedMs);
                        string rightText = string.IsNullOrWhiteSpace(st.ResultSummary) ? stDur : $"{stDur} · {st.ResultSummary}";
                        traceList.Children.Add(Box("row schedTraceRow",
                            Box("center schedStepBadge" + (failedStep ? " err" : ""), T(st.Index.ToString())),
                            T(st.ToolName, "small bold"),
                            T(st.ArgsSummary, "schedMono grow"),
                            T(rightText, failedStep ? "note error" : "note dim")));
                    }
                    mafContent.Children.Add(Box("col schedWfBlock",
                        T($"MAF 工具调用轨迹（{traces.Length} 步）", "bold small"),
                        traceList));
                }
                if (!string.IsNullOrWhiteSpace(mafOutput))
                {
                    mafContent.Children.Add(Box("col schedWfBlock",
                        Box("row split schedConsoleHead",
                            T(string.IsNullOrWhiteSpace(engineLabel) ? "最终输出" : $"最终输出 · {engineLabel}", "bold small"),
                            Click("center copyChip", () =>
                            {
                                if (UiSupport.CopyText(mafOutput)) ShowScheduleToast("已复制全部输出");
                                else ShowScheduleToast("复制失败", ToastLevel.Error);
                            }, T("复制全部"))),
                        Box("clipFullTextBox", T(mafOutput, "schedDetailText selectable"))));
                }
                col.Children.Add(new ScrollViewer
                {
                    Key = "sched-detail-scroll",
                    VerticalScroll = true,
                    HorizontalScroll = false,
                    ScrollController = scheduleRunDetailScroll,
                    Style = hasLogTab ? "max-height:430px;width:100%" : "max-height:470px;width:100%",
                    Content = mafContent
                });
                detailBody = col;
            }
        }
        else if (!string.IsNullOrWhiteSpace(fullLog) || isScriptRun)
        {
            detailBody = BuildConsoleFrame(!string.IsNullOrWhiteSpace(fullLog) ? fullLog : detailText, live: false);
        }
        else
        {
            detailBody = Box("col schedTextFrame",
                new ScrollViewer
                {
                    Key = "sched-detail-scroll",
                    VerticalScroll = true,
                    HorizontalScroll = false,
                    ScrollController = scheduleRunDetailScroll,
                    Style = "max-height:440px;width:100%",
                    Content = Box("schedTextPad", T(detailText, "schedDetailText selectable"))
                },
                !string.IsNullOrWhiteSpace(detailText)
                    ? Click("center schedTextCopyBtn", () =>
                    {
                        if (UiSupport.CopyText(detailText)) ShowScheduleToast("已复制全部输出");
                        else ShowScheduleToast("复制失败", ToastLevel.Error);
                    }, T("复制全部"))
                    : Box(""));
        }

        Div footer;
        if (scheduleDetailConfirmRerun && liveTask != null && !isRunning)
        {
            footer = Box("row clipSettingsFoot",
                T("确认以当前配置立即重跑？（不影响原定计划）", "note bold schedRerunHint"),
                Space(),
                Click("center schedFootBtn", () => Change(() => scheduleDetailConfirmRerun = false), T("取消")),
                Click("center schedFootBtn primary", () => RerunInDetailDialog(liveTask), T("确认重跑")));
        }
        else
        {
            footer = Box("row clipSettingsFoot",
                liveTask == null ? T("原任务已删除，保留历史快照", "note dim") : Box(""),
                Space(),
                Click("center schedFootBtn", () => Change(CloseScheduleDetailDialog), T("关闭")),
                liveTask != null
                    ? isRunning
                        ? Click("center schedFootBtn dangerOutline", () =>
                        {
                            var (ok, err) = schedules.CancelRun(run.RunId);
                            ShowScheduleToast(ok ? $"已取消「{run.TaskNameSnapshot}」的当前执行" : (err ?? "取消失败"),
                                ok ? ToastLevel.Warn : ToastLevel.Error);
                        }, T("取消执行"))
                        : Click("center schedFootBtn primary", () =>
                        {
                            if (liveTask.Action.Kind == ActionKind.Reminder)
                                RerunInDetailDialog(liveTask);
                            else
                                Change(() => scheduleDetailConfirmRerun = true);
                        }, T("手动重跑"))
                    : isRunning
                        ? Click("center schedFootBtn dangerOutline", () =>
                        {
                            var (ok, err) = schedules.CancelRun(run.RunId);
                            ShowScheduleToast(ok ? $"已取消「{run.TaskNameSnapshot}」的当前执行" : (err ?? "取消失败"),
                                ok ? ToastLevel.Warn : ToastLevel.Error);
                        }, T("取消执行"))
                        : Box(""));
        }

        var dialog = Box("col clipLightboxDialog schedDetailDialog",
            Box("row split clipLightboxHeader",
                Box("col grow clipLightboxTitleCol",
                    T(run.TaskNameSnapshot, "clipLightboxTitle"),
                    Box("row schedRunMetaRow",
                        T($"{(run.IsManual ? "手动运行" : "计划触发")} · 计划 {planned} · 实际 {started} · {(isRunning ? "已耗时 " : "耗时 ")}{dur}", "clipLightboxSub dim"),
                        isRunning
                            ? Box("row center " + RunStatusClass(run.Status) + " inline",
                                ScheduleSpinnerIcon(11, DarkMode ? "#60a5fa" : "#125cec", scheduleSpinnerFrame),
                                T(RunStatus.Label(run.Status)))
                            : Box("center " + RunStatusClass(run.Status) + " inline", T(RunStatus.Label(run.Status))))),
                ModalCloseButton(() => Change(CloseScheduleDetailDialog))),
            !string.IsNullOrWhiteSpace(run.Reason) ? T("原因：" + run.Reason, "small bold error") : Box(""),
            detailBody,
            footer);
        dialog.OnClick = e => e.StopPropagation();

        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(CloseScheduleDetailDialog);
        return backdrop;
    }

    Div? ScheduleConfirmOverlay()
    {
        if (scheduleConfirmRunTask is { } runTask)
        {
            string impact = runTask.Action.Kind switch
            {
                ActionKind.PcControl => $"将立即执行本机操作：{ScheduleCalculator.DescribeAction(runTask.Action)}。",
                ActionKind.LaunchAppOrScript => $"将立即以当前用户权限运行：{ScheduleCalculator.DescribeAction(runTask.Action)}。",
                ActionKind.AiBrief => $"将立即执行 {ScheduleCalculator.DescribeAction(runTask.Action)}（可能调用 AI 模型或推送外部消息）。",
                _ => "将立即执行此任务。"
            };

            var dialog = Box("col confirmDialog",
                T($"立即执行「{runTask.Name}」？", "h2"),
                T($"{impact} 手动运行会使用已保存配置，不会改变原定下次执行时间。", "confirmDesc"),
                Box("row pickerFooter",
                    Space(),
                    Click("center schedFootBtn", () => Change(() => scheduleConfirmRunTask = null), T("取消")),
                    Click("center schedFootBtn primary", () => ExecuteRunNow(runTask), T("确认执行"))));
            dialog.OnClick = e => e.StopPropagation();
            var backdrop = Box("center modalBackdrop", dialog);
            backdrop.OnClick = _ => Change(() => scheduleConfirmRunTask = null);
            return backdrop;
        }

        if (scheduleConfirmDeleteTask is { } delTask)
        {
            var dialog = Box("col confirmDialog",
                T($"删除任务「{delTask.Name}」？", "h2"),
                T("删除后将停止该任务的后续计划；已有执行记录仍会保留当时的任务名称供查询。", "confirmDesc"),
                Box("row pickerFooter",
                    Space(),
                    Click("center schedFootBtn", () => Change(() => scheduleConfirmDeleteTask = null), T("取消")),
                    Click("center schedFootBtn danger", () =>
                    {
                        schedules.DeleteTask(delTask.Id);
                        scheduleConfirmDeleteTask = null;
                        showScheduleDrawer = false;
                        scheduleDraft = null;
                        ShowScheduleToast($"已删除任务「{delTask.Name}」");
                    }, T("确认删除"))));
            dialog.OnClick = e => e.StopPropagation();
            var backdrop = Box("center modalBackdrop", dialog);
            backdrop.OnClick = _ => Change(() => scheduleConfirmDeleteTask = null);
            return backdrop;
        }

        if (showScheduleClearConfirm)
        {
            var dialog = Box("col confirmDialog",
                T("清空已完成执行记录？", "h2"),
                T("将清空所有已结束的历史记录（正在运行中的任务不受影响），任务配置本身不会被删除。", "confirmDesc"),
                Box("row pickerFooter",
                    Space(),
                    Click("center schedFootBtn", () => Change(() => showScheduleClearConfirm = false), T("取消")),
                    Click("center schedFootBtn danger", () =>
                    {
                        int n = schedules.ClearHistory();
                        showScheduleClearConfirm = false;
                        ShowScheduleToast($"已清空 {n} 条执行记录");
                    }, T("确认清空"))));
            dialog.OnClick = e => e.StopPropagation();
            var backdrop = Box("center modalBackdrop", dialog);
            backdrop.OnClick = _ => Change(() => showScheduleClearConfirm = false);
            return backdrop;
        }

        return null;
    }

    static string FormatDurationMs(long ms)
    {
        if (ms < 1000) return $"{ms} ms";
        if (ms < 60_000) return $"{ms / 1000.0:0.0} s";
        return $"{ms / 60000} 分 {(ms % 60000) / 1000} 秒";
    }
}
