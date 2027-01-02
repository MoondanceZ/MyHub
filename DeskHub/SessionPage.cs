using System.Text.RegularExpressions;
using AwAUI.Controls;
using AwAUI.UI;
using DeskHub.Sessions;
using static DeskHub.Visuals;

namespace DeskHub;

internal sealed partial class Shell
{
    int filter = -1;
    string sessionQuery = "";
    bool onlyActiveSessions;
    readonly ScrollController sessionListScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    sealed record SessionListRow(int Index, int Total, Session Item);
    sealed record SessionActRow(int Index, SessionActivityEntry Entry);
    string? sessionActivityKey;
    SessionActivitySnapshot? sessionActivitySnap;
    bool sessionActivityLoading;
    string sessionReplyDraft = "";
    bool sessionReplySending;
    bool sessionDiffCardCollapsed = true;
    int sessionActivityLimit = 45;
    bool sessionActivityLoadingMore;
    string[] sessionAiSuggestions = [];
    bool sessionSuggestionsLoading;
    string sessionSuggestionsSig = "";
    bool sessionAwaitingTurnAfterSend;
    bool sessionWasRunning;
    string sessionPreSendAssistantSig = "";
    readonly List<string> sessionReplyAttachments = [];
    readonly HashSet<string> sessionExpandedDiffFiles = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (ImageSource Source, AwAUI.Graphics.Bitmap Bitmap)> sessionAttachThumbs = new(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<string> sessionAttachThumbLru = [];
    readonly HashSet<string> sessionAttachThumbPending = new(StringComparer.OrdinalIgnoreCase);

    void DisposeSessionAttachThumbs()
    {
        foreach (var entry in sessionAttachThumbs.Values)
            try { entry.Bitmap.Dispose(); } catch { }
        sessionAttachThumbs.Clear();
        sessionAttachThumbLru.Clear();
        sessionAttachThumbPending.Clear();
    }
    readonly ScrollController sessionActivityScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin };
    readonly ScrollController launchPromptScroll = new() { ScrollbarWidth = ScrollbarWidth.Thin, OverscrollBehaviorY = OverscrollBehavior.Contain };

    bool launchModalOpen;
    bool launchCatalogLoading;
    bool launchSubmitting;
    SessionLaunchCatalog? launchCatalog;
    string launchMode = "orca";
    string launchAgent = "";
    string launchWorkspaceId = "";
    string launchWorkspacePath = "";
    string launchModel = "";
    string launchEffort = "";
    string launchPrompt = "";

    bool HasSessionActivityModal => sessionActivityKey != null;
    bool HasLaunchSessionModal => launchModalOpen;

    void CloseLaunchSessionModal()
    {
        launchModalOpen = false;
        launchSubmitting = false;
    }

    void OpenLaunchSessionModal()
    {
        launchModalOpen = true;
        launchSubmitting = false;
        launchPrompt = "";
        launchPromptScroll.JumpTo(0, 0);
        Invalidate();
        LoadLaunchCatalogAsync(forceRefresh: launchCatalog == null);
    }

    void LoadLaunchCatalogAsync(bool forceRefresh = false)
    {
        launchCatalogLoading = true;
        Invalidate();
        _ = Task.Run(async () =>
        {
            var cat = await sessions.GetLaunchCatalogAsync(forceRefresh);
            post(() =>
            {
                launchCatalog = cat;
                launchCatalogLoading = false;
                EnsureLaunchSelectionValid();
                Invalidate();
            });
        });
    }

    LaunchModelOption[] CurrentLaunchModels()
    {
        var cat = launchCatalog;
        if (cat == null) return [];
        if (launchMode == "codex") return cat.CodexModels;
        if (launchMode == "antigravity") return cat.AntigravityModels;
        var ag = cat.OrcaAgents.FirstOrDefault(a => a.Id.Equals(launchAgent, StringComparison.OrdinalIgnoreCase))
            ?? cat.OrcaAgents.FirstOrDefault();
        return ag?.Models ?? [];
    }

    void EnsureLaunchSelectionValid()
    {
        var cat = launchCatalog;
        if (cat == null) return;
        if (launchMode == "orca" && !cat.OrcaAvailable)
            launchMode = cat.CodexAvailable ? "codex" : cat.AntigravityAvailable ? "antigravity" : "orca";
        else if (launchMode == "codex" && !cat.CodexAvailable)
            launchMode = cat.OrcaAvailable ? "orca" : cat.AntigravityAvailable ? "antigravity" : "codex";
        else if (launchMode == "antigravity" && !cat.AntigravityAvailable)
            launchMode = cat.OrcaAvailable ? "orca" : cat.CodexAvailable ? "codex" : "antigravity";

        if (cat.Workspaces.Length > 0 && !cat.Workspaces.Any(w => w.Path.Equals(launchWorkspacePath, StringComparison.OrdinalIgnoreCase)))
        {
            launchWorkspaceId = cat.Workspaces[0].Id;
            launchWorkspacePath = cat.Workspaces[0].Path;
        }
        if (launchMode == "orca" && cat.OrcaAgents.Length > 0 && !cat.OrcaAgents.Any(a => a.Id.Equals(launchAgent, StringComparison.OrdinalIgnoreCase)))
        {
            var defAg = cat.OrcaAgents.FirstOrDefault(a => a.IsDefault) ?? cat.OrcaAgents[0];
            launchAgent = defAg.Id;
        }
        var models = CurrentLaunchModels();
        var curModel = models.FirstOrDefault(m => m.Id.Equals(launchModel, StringComparison.OrdinalIgnoreCase));
        if (curModel == null && models.Length > 0)
        {
            curModel = models.FirstOrDefault(m => m.IsDefault) ?? models[0];
            launchModel = curModel.Id;
        }
        if (curModel != null)
        {
            if (curModel.Efforts.Length == 0)
                launchEffort = "";
            else if (!curModel.Efforts.Any(e => e.Equals(launchEffort, StringComparison.OrdinalIgnoreCase)))
                launchEffort = !string.IsNullOrWhiteSpace(curModel.DefaultEffort) ? curModel.DefaultEffort : curModel.Efforts[0];
        }
    }

    void SubmitLaunchSession()
    {
        if (launchSubmitting) return;
        launchSubmitting = true;
        var req = new SessionLaunchRequest(
            launchMode,
            launchAgent,
            launchWorkspacePath,
            launchWorkspaceId,
            launchModel,
            launchEffort,
            launchPrompt);
        Invalidate();
        _ = Task.Run(async () =>
        {
            var (ok, msg, _) = await sessions.LaunchSessionAsync(req);
            post(() =>
            {
                launchSubmitting = false;
                if (ok)
                {
                    launchModalOpen = false;
                    launchPrompt = "";
                    ShowToast(msg, ToastLevel.Info);
                }
                else
                {
                    ShowToast(msg, ToastLevel.Error);
                }
                Invalidate();
            });
        });
    }

    void CloseSessionActivityModal()
    {
        sessionActivityKey = null;
        sessionActivitySnap = null;
        sessionActivityLoading = false;
        sessionReplyDraft = "";
        sessionReplySending = false;
        sessionDiffCardCollapsed = true;
        sessionActivityLimit = 45;
        sessionActivityLoadingMore = false;
        sessionAiSuggestions = [];
        sessionSuggestionsLoading = false;
        sessionSuggestionsSig = "";
        sessionAwaitingTurnAfterSend = false;
        sessionWasRunning = false;
        sessionPreSendAssistantSig = "";
        sessionReplyAttachments.Clear();
        sessionExpandedDiffFiles.Clear();
    }

    void OpenSessionActivity(Session item)
    {
        sessionActivityKey = item.Key;
        sessionActivitySnap = null;
        sessionActivityLoading = true;
        sessionReplyDraft = "";
        sessionDiffCardCollapsed = true;
        sessionActivityLimit = 45;
        sessionActivityLoadingMore = false;
        sessionAiSuggestions = [];
        sessionSuggestionsLoading = false;
        sessionSuggestionsSig = "";
        sessionAwaitingTurnAfterSend = false;
        sessionWasRunning = false;
        sessionPreSendAssistantSig = "";
        sessionReplyAttachments.Clear();
        sessionExpandedDiffFiles.Clear();
        sessionActivityScroll.JumpTo(0, 0);
        Invalidate();
        RefreshSessionActivityAsync(item.Key);
    }

    void LoadMoreSessionActivity(string key)
    {
        if (sessionActivityLoadingMore || sessionActivityLimit >= 500) return;
        sessionActivityLoadingMore = true;
        sessionActivityLimit = Math.Min(500, sessionActivityLimit + 60);
        Invalidate();
        RefreshSessionActivityAsync(key, silent: true, loadingMore: true);
    }

    void RefreshSessionActivityAsync(string key, bool silent = false, bool loadingMore = false)
    {
        if (!silent) sessionActivityLoading = true;
        int requestedLimit = sessionActivityLimit;
        _ = Task.Run(() =>
        {
            var snap = sessions.ReadActivity(key, requestedLimit);
            post(() =>
            {
                if (sessionActivityKey != key) return;
                bool wasEmpty = sessionActivitySnap == null;
                bool incomingHasData = snap.Items.Length > 0 || snap.Files.Length > 0;
                bool existingHasData = sessionActivitySnap != null &&
                    (sessionActivitySnap.Items.Length > 0 || sessionActivitySnap.Files.Length > 0);
                if (!silent || incomingHasData || !existingHasData)
                    sessionActivitySnap = snap;
                sessionActivityLoading = false;
                if (loadingMore) sessionActivityLoadingMore = false;
                var liveRow = sessions.Rows.FirstOrDefault(r => r.Key == key);
                bool isRunning = liveRow?.State == Session.Running;
                if (isRunning)
                {
                    sessionWasRunning = true;
                    sessionAiSuggestions = [];
                    sessionSuggestionsLoading = false;
                }
                else
                {
                    string curAssistantSig = LastAssistantSignature(snap.Items);
                    if (sessionAwaitingTurnAfterSend)
                    {
                        bool turnFinished = sessionWasRunning ||
                            (!string.IsNullOrEmpty(curAssistantSig) && curAssistantSig != sessionPreSendAssistantSig);
                        if (turnFinished)
                        {
                            sessionAwaitingTurnAfterSend = false;
                            sessionWasRunning = false;
                        }
                    }
                    if (!sessionAwaitingTurnAfterSend)
                    {
                        if (snap.Suggestions is { Length: > 0 })
                        {
                            sessionAiSuggestions = snap.Suggestions;
                            sessionSuggestionsLoading = false;
                        }
                        else if (snap.CanReply && snap.Items.Length > 0)
                        {
                            string triggerSig = $"{snap.Items.Length}|{snap.Items[^1].Detail.GetHashCode()}|{liveRow?.State}";
                            if (triggerSig != sessionSuggestionsSig && !sessionSuggestionsLoading)
                            {
                                sessionSuggestionsSig = triggerSig;
                                RequestSessionSuggestionsAsync(key, triggerSig);
                            }
                        }
                    }
                }
                Invalidate();
                if (wasEmpty)
                {
                    _ = Task.Delay(40).ContinueWith(_ => post(() =>
                    {
                        if (sessionActivityKey != key) return;
                        sessionActivityScroll.JumpTo(0, Math.Max(0, sessionActivityScroll.MaxOffset.Y));
                        Invalidate();
                        _ = Task.Delay(60).ContinueWith(_ => post(() =>
                        {
                            if (sessionActivityKey != key) return;
                            if (sessionActivityScroll.MaxOffset.Y > sessionActivityScroll.OffsetY)
                            {
                                sessionActivityScroll.JumpTo(0, sessionActivityScroll.MaxOffset.Y);
                                Invalidate();
                            }
                        }));
                    }));
                }
            });
        });
    }

    void RequestSessionSuggestionsAsync(string key, string triggerSig)
    {
        sessionSuggestionsLoading = true;
        _ = Task.Run(async () =>
        {
            var res = await sessions.PredictNextPromptsAsync(key);
            post(() =>
            {
                if (sessionActivityKey != key || sessionSuggestionsSig != triggerSig) return;
                sessionSuggestionsLoading = false;
                var liveRow = sessions.Rows.FirstOrDefault(r => r.Key == key);
                if (liveRow?.State == Session.Running || sessionAwaitingTurnAfterSend) return;
                if (res.Length > 0) sessionAiSuggestions = res;
                Invalidate();
            });
        });
    }

    void PickSessionReplyAttachment()
    {
        if (sessionReplySending || sessionReplyAttachments.Count >= 5) return;
        _ = Task.Run(() =>
        {
            var picked = DeskHub.Mobile.PcControlService.PickSingleFile(
                "所有文件 (*.*)\0*.*\0图片 (*.png;*.jpg;*.jpeg;*.webp;*.gif)\0*.png;*.jpg;*.jpeg;*.webp;*.gif\0\0",
                "选择要随消息发送的文件");
            if (string.IsNullOrWhiteSpace(picked)) return;
            post(() =>
            {
                if (sessionActivityKey == null) return;
                if (!sessionReplyAttachments.Contains(picked, StringComparer.OrdinalIgnoreCase))
                    sessionReplyAttachments.Add(picked);
                Invalidate();
            });
        });
    }

    void SendSessionReply(string key, string text, bool steerNow = false)
    {
        string trimmed = text.Trim();
        var attachments = sessionReplyAttachments.Where(File.Exists).ToArray();
        if (sessionReplySending || (trimmed.Length == 0 && attachments.Length == 0)) return;
        bool isOrca = sessions.IsOrcaSession(key);
        var parts = new List<string>();
        foreach (var path in attachments) parts.Add(SessionVisuals.FormatAttachmentReference(isOrca, path));
        if (trimmed.Length > 0) parts.Add(trimmed);
        else parts.Add("请查看以上附件");
        string payload = string.Join("\n", parts);

        sessionReplySending = true;
        Invalidate();
        _ = Task.Run(async () =>
        {
            var (ok, msg, _) = await sessions.ReplyToSessionAsync(key, payload, steerNow);
            post(() =>
            {
                sessionReplySending = false;
                if (ok)
                {
                    if (sessionActivityKey == key)
                    {
                        sessionReplyDraft = "";
                        sessionReplyAttachments.Clear();
                        sessionAiSuggestions = [];
                        sessionSuggestionsLoading = false;
                        sessionSuggestionsSig = "";
                        sessionAwaitingTurnAfterSend = true;
                        sessionWasRunning = false;
                        sessionPreSendAssistantSig = LastAssistantSignature(sessionActivitySnap?.Items ?? []);
                    }
                    ShowToast(msg, ToastLevel.Info);
                    if (sessionActivityKey == key) RefreshSessionActivityAsync(key, silent: true);
                }
                else
                {
                    ShowToast(msg, ToastLevel.Error);
                }
            });
        });
    }

    static readonly Dictionary<string, ImageSource> appIcons = new();
    static Div SourceIcon(string name, string? label = null)
    {
        if (name is "Orca" or "WorkBuddy" or "DeepSeek Harness")
        {
            if (!appIcons.TryGetValue(name, out var src))
            {
                var file = name == "DeepSeek Harness" ? "DeepSeek" : name;
                src = ImageSource.FromBitmap(AwAUI.Imaging.PngCodec.Decode(Assets.Bytes($"Assets.{file}.png")));
                appIcons.Add(name, src);
            }
            var box = Box("center logo appIcon", new Image { Source = src, Width = 38, Height = 38, Alt = name });
            if (name == "Orca" && !string.IsNullOrWhiteSpace(label))
            {
                int dot = label.LastIndexOf('·');
                if (dot >= 0 && dot + 1 < label.Length)
                {
                    string sub = label[(dot + 1)..].Trim().ToLowerInvariant();
                    if (sub.Contains("codex", StringComparison.Ordinal))
                        box.Children.Add(Box("center subLogoBadge", Art("tool0", 14)));
                    else if (sub.Contains("antigravity", StringComparison.Ordinal) || sub.Contains("gemini", StringComparison.Ordinal))
                        box.Children.Add(Box("center subLogoBadge", Art("tool1", 14)));
                }
            }
            return box;
        }
        int i = name == "Codex" ? 0 : 1;
        return Box("center logo tool" + i, Art("tool" + i, 32));
    }

    Div SessionView()
    {
        Div Source(int i)
        {
            string name = SessionMonitor.Names[i];
            var rows = sessions.Rows.Where(s => s.Source == name).ToArray();
            string health = sessions.Health[i];
            int active = rows.Count(s => s.Active);
            return Click("row card grow sourceCard" + (filter == i ? " picked" : ""),
                () => Change(() => { filter = filter == i ? -1 : i; sessionListScroll.JumpTo(0, 0); }),
                SourceIcon(name), Box("col tasktext", T(SessionMonitor.ShortName(i), "taskName"),
                    Status(health == "已连接" ? $"{active} 工作中 · {rows.Length} 会话" : health,
                        health == "已连接" ? active > 0 ? Mint : Blue : "#e99424")));
        }
        return Box("col grow gap", Box("row sources", SessionMonitor.Names.Select((_, i) => (Node)Source(i)).ToArray()), SessionList());
    }

    static string ShortTitle(string title, int limit)
    {
        int width = 0, index = 0;
        foreach (var rune in title.EnumerateRunes())
        {
            width += rune.IsAscii ? 1 : 2;
            if (width > limit) return title[..index] + "…";
            index += rune.Utf16SequenceLength;
        }
        return title;
    }
    Div ModelChip(string model) => Box("row center sessionModelChip",
        ScheduleIcon("sparkles", Scheduling.ActionKind.AiBrief, 11, DarkMode ? "#c2aeff" : "#5b3fd6"),
        T(model, "sessionChipText"));

    Div SessionRow(Session item, bool compact, bool unread, bool ruled)
    {
        var color = item.State switch
        {
            Session.Running => Mint, Session.Waiting => "#f7950a",
            Session.Complete or Session.Ended => Blue, Session.Failed => "#e25956", _ => "#9aa7bb"
        };
        double width = window.ClientSize.Width / (window.Host?.ContentScale ?? 1);
        int extra = (int)(Math.Max(0, width - 1200) / (compact ? 15 : 11));
        var title = ShortTitle(item.Title, (compact ? 31 : 64) + extra);
        var clock = item.Clock;
        if (compact && item.Time > 0)
            clock = DateTimeOffset.FromUnixTimeMilliseconds(item.Time).LocalDateTime.Date == DateTime.Today
                ? clock[^5..] : clock[..5];
        Node subNode;
        if (!compact)
        {
            var meta = Box("row sessionMetaRow", T(item.Label, "dim small sessionSourceLabel"));
            if (!string.IsNullOrWhiteSpace(item.Project))
                meta.Children.Add(Box("center sessionProjChip", T(ShortTitle(item.Project, 22))));
            if (!string.IsNullOrWhiteSpace(item.Model))
                meta.Children.Add(ModelChip(item.Model));
            if (item.Active && !string.IsNullOrWhiteSpace(item.Activity))
                meta.Children.Add(T("·  " + ShortTitle(item.Activity, 36 + extra), "small sessionActivityLine"));
            subNode = meta;
        }
        else
        {
            subNode = T(title, "dim small");
        }
        var row = Click("row task grow" + (compact ? "" : " sessionRowItem") + (ruled ? " ruled" : ""),
            () => OpenSessionActivity(item),
            SourceIcon(item.Source, item.Label), Box("col grow tasktext sessionTextCol",
                Box("row sessionName", T(compact ? item.Label : title, compact ? "taskName" : "bold sessionTitleText"), unread ? Dot(ThemeBlue) : Box("")),
                subNode));
        row.Children.Add(Status(item.State, color));
        row.Children.Add(Box("separator"));
        row.Children.Add(T(clock, compact ? "time dim small" : "sessionClock dim small"));
        return row;
    }

    Div? SessionActivityOverlay()
    {
        if (sessionActivityKey == null) return null;
        string key = sessionActivityKey;
        var live = sessions.Rows.FirstOrDefault(r => r.Key == key);
        string titleText = live?.Title ?? key;
        string labelText = live?.Label ?? sessionActivitySnap?.Source ?? "AI 会话";
        string stateText = live?.State ?? "未知";
        string pillCss = stateText switch
        {
            Session.Running => "schedPill run inline",
            Session.Waiting => "schedPill warn inline",
            Session.Complete or Session.Ended => "schedPill ok inline",
            Session.Failed => "schedPill err inline",
            _ => "schedPill dim inline"
        };

        sessionActivityScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        sessionActivityScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        int scrollerH = (int)Math.Clamp(ContentHeight - 230, 260, 420);
        Node scroller;
        var snap = sessionActivitySnap;
        if (sessionActivityLoading && snap == null)
        {
            var loadingBox = Box("col center pad", T("正在读取会话活动与命令记录…", "small dim"));
            loadingBox.Style = $"height:{scrollerH}px;width:100%";
            scroller = loadingBox;
        }
        else if (snap == null || (snap.Items.Length == 0 && snap.Files.Length == 0))
        {
            var emptyBox = Box("col center pad",
                T("暂未读取到该会话的命令或工具记录", "bold small"),
                T("部分来源仅在工具执行或本轮落盘后产生明细。", "note dim"));
            emptyBox.Style = $"height:{scrollerH}px;width:100%";
            scroller = emptyBox;
        }
        else
        {
            int activeFilter = voice.SessionContextFilter;
            var filteredItems = snap.Items.Where(entry => activeFilter switch
            {
                1 => entry.Kind is "user" or "message" or "question",
                2 => entry.Kind is "command" or "tool" or "edit",
                _ => true
            }).ToArray();

            var actRows = new List<object>(filteredItems.Length + 3);
            if (snap.HasMore)
                actRows.Add("__load_more__");
            else if (snap.Items.Length >= 40)
                actRows.Add("__all_shown__");

            for (int i = 0; i < filteredItems.Length; i++)
                actRows.Add(new SessionActRow(i, filteredItems[i]));

            if (filteredItems.Length == 0 && snap.Files.Length == 0)
                actRows.Add("__empty_filter__");
            if (snap.Files.Length > 0)
                actRows.Add("__diff_summary__");

            scroller = new ItemsRepeater
            {
                Key = "session-activity-repeater",
                Class = "vlist aiActVList",
                ItemsSource = actRows,
                ItemKey = obj => obj is string s ? s : obj is SessionActRow r ? $"act-{r.Index}-{r.Entry.Timestamp}-{r.Entry.Kind}" : obj!,
                ItemHeight = null,
                EstimatedItemHeight = 108,
                RowGap = 8,
                Overscan = 4,
                ScrollController = sessionActivityScroll,
                Style = $"height:{scrollerH}px;width:100%",
                ItemTemplate = obj =>
                {
                    if (obj is string token)
                    {
                        if (token == "__load_more__")
                            return Box("center",
                                Click("center aiLoadMoreBtn" + (sessionActivityLoadingMore ? " disabled" : ""),
                                    () => LoadMoreSessionActivity(key),
                                    T(sessionActivityLoadingMore ? "正在加载更早上下文…" : "↑ 加载更早上下文")));
                        if (token == "__all_shown__")
                            return Box("center", T("已显示全部历史上下文", "note dim"));
                        if (token == "__empty_filter__")
                            return Box("col center pad", T("当前筛选下暂无记录", "small dim"));

                        int totalAdded = snap.Files.Sum(f => f.Added);
                        int totalRemoved = snap.Files.Sum(f => f.Removed);
                        var diffCard = Box("col aiDiffSummaryCard",
                            Click("row split aiDiffSummaryHead",
                                () => Change(() => sessionDiffCardCollapsed = !sessionDiffCardCollapsed),
                                Box("row aiDiffHeadStats",
                                    T($"{snap.Files.Length} 个已更改的文件", "small bold"),
                                    totalAdded > 0 ? T($"+{totalAdded}", "small bold aiDiffAdd") : Box(""),
                                    totalRemoved > 0 ? T($"-{totalRemoved}", "small bold aiDiffDel") : Box("")),
                                T(sessionDiffCardCollapsed ? "▾" : "▴", "small dim")));

                        if (!sessionDiffCardCollapsed)
                        {
                            foreach (var f in snap.Files)
                            {
                                string fileKey = f.Path;
                                bool expanded = sessionExpandedDiffFiles.Contains(fileKey);
                                string dirPath = f.Path;
                                diffCard.Children.Add(Click("row aiDiffFileRow", () => Change(() =>
                                {
                                    if (!sessionExpandedDiffFiles.Add(fileKey))
                                        sessionExpandedDiffFiles.Remove(fileKey);
                                }),
                                    T(f.FileName, "small bold aiDiffFileName"),
                                    T(dirPath, "note dim grow aiDiffFilePath"),
                                    f.Added > 0 ? T($"+{f.Added}", "note bold aiDiffAdd") : Box(""),
                                    f.Removed > 0 ? T($"-{f.Removed}", "note bold aiDiffDel") : Box(""),
                                    T(expanded ? "▾" : "›", "small dim")));

                                if (expanded)
                                {
                                    var codeBox = Box("col aiDiffCodeBox");
                                    if (!string.IsNullOrWhiteSpace(f.DiffText))
                                    {
                                        var diffLines = f.DiffText.Split('\n');
                                        foreach (var dl in diffLines)
                                        {
                                            if (dl == "...")
                                                codeBox.Children.Add(T("···", "aiDiffSep"));
                                            else if (dl.StartsWith("+ ", StringComparison.Ordinal))
                                                codeBox.Children.Add(Box("aiDiffLine add", T(dl, "aiDiffCodeText add selectable")));
                                            else if (dl.StartsWith("- ", StringComparison.Ordinal))
                                                codeBox.Children.Add(Box("aiDiffLine del", T(dl, "aiDiffCodeText del selectable")));
                                            else
                                                codeBox.Children.Add(Box("aiDiffLine", T(dl, "aiDiffCodeText selectable")));
                                        }
                                        codeBox.Children.Add(Box("row split aiDiffFoot",
                                            T(f.Path, "note dim aiDiffFilePath grow"),
                                            Click("center copyChip", () =>
                                            {
                                                if (UiSupport.CopyText(f.DiffText)) ShowToast("已复制差异代码");
                                                else ShowToast("复制失败", ToastLevel.Error);
                                            }, T("复制 Diff"))));
                                    }
                                    else
                                    {
                                        codeBox.Children.Add(T("该来源仅记录了变更路径，未包含行级差异。", "note dim"));
                                    }
                                    diffCard.Children.Add(codeBox);
                                }
                            }
                        }
                        return diffCard;
                    }

                    var entry = ((SessionActRow)obj!).Entry;
                    string kindTag = entry.Kind switch
                    {
                        "user" => "我",
                        "message" => "AI",
                        "command" => "命令",
                        "edit" => "文件",
                        "question" => "待确认",
                        _ => "工具"
                    };
                    string kindCss = entry.Kind switch
                    {
                        "user" => "aiActKind user",
                        "message" => "aiActKind msg",
                        "command" => "aiActKind cmd",
                        "edit" => "aiActKind edit",
                        "question" => "aiActKind warn",
                        _ => "aiActKind"
                    };
                    string cardCss = entry.Kind switch
                    {
                        "user" => "col aiActCard user",
                        "message" => "col aiActCard msg",
                        "question" when entry.Status == "waiting" => "col aiActCard warn",
                        _ => "col aiActCard"
                    };
                    string statusText = entry.Status switch
                    {
                        "running" => "执行中",
                        "waiting" => "待确认",
                        "failed" => "失败",
                        _ => ""
                    };
                    string tsText = entry.Timestamp > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(entry.Timestamp).LocalDateTime.ToString("HH:mm:ss")
                        : "";
                    string copyPayload = string.IsNullOrWhiteSpace(entry.Output)
                        ? entry.Detail
                        : $"{entry.Detail}\n{entry.Output}";

                    string displayTitle = entry.Kind switch
                    {
                        "message" => entry.Title.Replace("AI 回复", "").Replace("·", "").Trim(),
                        "user" when entry.Title == "我" => "",
                        _ => entry.Title
                    };

                    var card = Box(cardCss,
                        Box("row split aiActHead",
                            Box("row aiActHeadLeft",
                                Box("center " + kindCss, T(kindTag)),
                                displayTitle.Length > 0 ? T(displayTitle, "small bold") : Box(""),
                                statusText.Length > 0 ? Box("center schedPill " + (entry.Status == "failed" ? "err" : entry.Status == "waiting" ? "warn" : "run") + " inline", T(statusText)) : Box("")),
                            Box("row aiActHeadRight",
                                tsText.Length > 0 ? T(tsText, "note dim") : Box(""),
                                !string.IsNullOrWhiteSpace(copyPayload)
                                    ? Click("center copyChip", () =>
                                    {
                                        if (UiSupport.CopyText(copyPayload)) ShowToast("已复制内容");
                                        else ShowToast("复制失败", ToastLevel.Error);
                                    }, T("复制"))
                                    : Box(""))));

                    if (!string.IsNullOrWhiteSpace(entry.Detail))
                    {
                        if (entry.Kind == "command")
                            card.Children.Add(Box("schedConsoleBox aiActCmdBox", T("$ " + entry.Detail, "schedConsoleText selectable")));
                        else if (entry.Kind == "user")
                            RenderUserMessageWithAttachments(card, entry.Detail);
                        else if (entry.Kind is "message" or "question")
                            card.Children.Add(RenderMarkdownBlock(entry.Detail, key));
                        else
                            card.Children.Add(T(entry.Detail, "small selectable aiActText"));
                    }
                    if (!string.IsNullOrWhiteSpace(entry.Output))
                    {
                        card.Children.Add(Box("aiActOutBox", T(entry.Output, "note selectable aiActOutText")));
                    }
                    return card;
                }
            };
        }

        int curFilter = voice.SessionContextFilter;
        var filterBar = Box("row aiActFilterRow",
            Click("center filterChip" + (curFilter == 0 ? " active" : ""), () => Change(() => voice.SetSessionContextFilter(0)), T("全部上下文")),
            Click("center filterChip" + (curFilter == 1 ? " active" : ""), () => Change(() => voice.SetSessionContextFilter(1)), T("仅对话")),
            Click("center filterChip" + (curFilter == 2 ? " active" : ""), () => Change(() => voice.SetSessionContextFilter(2)), T("仅命令 / 工具")));

        var metaRow = Box("row schedRunMetaRow",
            T($"{labelText} · 更新 {live?.Clock ?? "—"}", "clipLightboxSub dim"),
            Box("center " + pillCss, T(stateText)));
        if (!string.IsNullOrWhiteSpace(live?.Project))
            metaRow.Children.Add(Box("center sessionProjChip", T(live.Project)));
        if (!string.IsNullOrWhiteSpace(live?.Model))
            metaRow.Children.Add(ModelChip(live.Model));

        var dialog = Box("col clipLightboxDialog schedDetailDialog",
            Box("row split clipLightboxHeader",
                Box("col grow clipLightboxTitleCol",
                    T(titleText, "clipLightboxTitle"),
                    metaRow),
                Box("row schedRowActions",
                    Click("center clipBtn", () => RefreshSessionActivityAsync(key), T("刷新")),
                    ModalCloseButton(() => Change(CloseSessionActivityModal)))),
            filterBar,
            scroller);

        bool canReply = snap?.CanReply ?? (live?.CanReply == true);
        if (canReply)
        {
            bool hideGhost = live?.State == Session.Running || sessionAwaitingTurnAfterSend;
            var suggestions = hideGhost
                ? Array.Empty<string>()
                : (sessionAiSuggestions.Length > 0 ? sessionAiSuggestions : (snap?.Suggestions ?? []));
            string? ghostSuggestion = !hideGhost &&
                string.IsNullOrWhiteSpace(sessionReplyDraft) &&
                sessionReplyAttachments.Count == 0 &&
                suggestions.Length > 0
                ? suggestions[0]
                : null;
            if (sessionReplyAttachments.Count > 0)
            {
                var attachStrip = Box("row aiAttachStrip");
                foreach (var p in sessionReplyAttachments.ToArray())
                {
                    string filePath = p;
                    string fname = Path.GetFileName(filePath);
                    attachStrip.Children.Add(Box("row aiAttachChip",
                        T("📎 " + fname, "note aiAttachName"),
                        Click("center aiAttachDel", () => Change(() => sessionReplyAttachments.Remove(filePath)), T("×"))));
                }
                dialog.Children.Add(attachStrip);
            }
            string ghostWatermark = ghostSuggestion ?? "";
            var replyInput = new TextBox
            {
                Key = "session-reply-input",
                Text = sessionReplyDraft,
                AcceptsReturn = true,
                Watermark = ghostWatermark,
                TextChanged = v => Change(() => sessionReplyDraft = v),
                Style = FieldStyle("flex:1;min-height:20px;max-height:110px;font-size:13px;line-height:20px;white-space:pre-wrap;border:none;background:transparent;overflow:auto")
            };
            var inputShell = Box("row aiReplyInputWrap", replyInput);
            if (ghostSuggestion != null)
            {
                string pick = ghostSuggestion;
                inputShell.Children.Add(Click("center aiGhostAcceptBtn",
                    () => Change(() => sessionReplyDraft = pick),
                    ScheduleIcon("sparkles", Scheduling.ActionKind.AiBrief, 15, DarkMode ? "#60a5fa" : "#1a68ff")));
            }
            var replyRow = Box("row aiReplyRow",
                Click("center clipBtn aiReplyAttachBtn" + (sessionReplySending ? " disabled" : ""),
                    PickSessionReplyAttachment,
                    T("+ 附件")),
                inputShell,
                Click("center schedFootBtn primary compact aiReplySendBtn" + (sessionReplySending ? " disabled" : ""),
                    () => SendSessionReply(key, sessionReplyDraft),
                    T(sessionReplySending ? "发送中…" : "发送")));
            replyRow.OnKeyDownCapture = e =>
            {
                if (e.Key == "Tab" && ghostSuggestion != null)
                {
                    e.PreventDefault();
                    string pick = ghostSuggestion;
                    Change(() => sessionReplyDraft = pick);
                }
                else if (e.Key == "Enter" && e.HasPrimaryModifier && !sessionReplySending && (!string.IsNullOrWhiteSpace(sessionReplyDraft) || sessionReplyAttachments.Count > 0))
                {
                    e.PreventDefault();
                    SendSessionReply(key, sessionReplyDraft);
                }
            };
            dialog.Children.Add(replyRow);
        }
        dialog.Children.Add(T(snap?.ReplyHint ?? "实时读取本机会话命令与工具活动流（已自动脱敏密钥）。", "note dim"));
        dialog.OnClick = e => e.StopPropagation();

        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(CloseSessionActivityModal);
        return backdrop;
    }

    Div? LaunchSessionOverlay()
    {
        if (!launchModalOpen) return null;
        var cat = launchCatalog;
        var body = Box("col aiLaunchBody");

        static string EffortLabel(string ef) => ef.ToLowerInvariant() switch
        {
            "low" => "Low",
            "medium" => "Medium",
            "high" => "High",
            "xhigh" => "Extra",
            "max" => "Max",
            _ => ef
        };

        // 1. Engine Mode
        var modeRow = Box("row aiLaunchModes",
            Click("center aiLaunchModeBtn" + (launchMode == "orca" ? " active" : "") + (cat != null && !cat.OrcaAvailable ? " disabled" : ""),
                () => Change(() => { launchMode = "orca"; EnsureLaunchSelectionValid(); }),
                T("Orca 托管")),
            Click("center aiLaunchModeBtn" + (launchMode == "codex" ? " active" : "") + (cat != null && !cat.CodexAvailable ? " disabled" : ""),
                () => Change(() => { launchMode = "codex"; EnsureLaunchSelectionValid(); }),
                T("独立 Codex")),
            Click("center aiLaunchModeBtn" + (launchMode == "antigravity" ? " active" : "") + (cat != null && !cat.AntigravityAvailable ? " disabled" : ""),
                () => Change(() => { launchMode = "antigravity"; EnsureLaunchSelectionValid(); }),
                T("独立 Antigravity")));
        body.Children.Add(Box("col aiLaunchSec", T("启动方式", "note bold dim"), modeRow));

        if (launchCatalogLoading && cat == null)
        {
            body.Children.Add(Box("center pad", T("正在读取工作区与可用模型列表…", "small dim")));
        }
        else if (cat != null)
        {
            // 2. Workspaces
            var wsWrap = Box("row aiLaunchChips");
            foreach (var ws in cat.Workspaces.Take(8))
            {
                var w = ws;
                bool sel = w.Path.Equals(launchWorkspacePath, StringComparison.OrdinalIgnoreCase);
                wsWrap.Children.Add(Click("col aiLaunchWsChip" + (sel ? " active" : ""),
                    () => Change(() => { launchWorkspaceId = w.Id; launchWorkspacePath = w.Path; }),
                    T(w.Name, "small bold"),
                    T(w.Branch, "note dim")));
            }
            if (cat.Workspaces.Length == 0)
                wsWrap.Children.Add(T("将使用默认用户目录启动", "note dim"));
            body.Children.Add(Box("col aiLaunchSec",
                Box("row split",
                    T("工作区 / 目录", "note bold dim"),
                    T(ShortTitle(launchWorkspacePath, 46), "note dim")),
                wsWrap));

            // 3. Agent selector (Orca mode)
            if (launchMode == "orca" && cat.OrcaAgents.Length > 0)
            {
                var agWrap = Box("row aiLaunchChips");
                foreach (var ag in cat.OrcaAgents)
                {
                    var a = ag;
                    bool sel = a.Id.Equals(launchAgent, StringComparison.OrdinalIgnoreCase);
                    agWrap.Children.Add(Click("center aiLaunchChip" + (sel ? " active" : ""),
                        () => Change(() => { launchAgent = a.Id; launchModel = ""; launchEffort = ""; EnsureLaunchSelectionValid(); }),
                        T(a.Name)));
                }
                body.Children.Add(Box("col aiLaunchSec", T("Agent 引擎", "note bold dim"), agWrap));
            }

            // 4. Models
            var models = CurrentLaunchModels();
            if (models.Length > 0)
            {
                var modWrap = Box("row aiLaunchChips");
                foreach (var mod in models.Take(10))
                {
                    var m = mod;
                    bool sel = m.Id.Equals(launchModel, StringComparison.OrdinalIgnoreCase);
                    modWrap.Children.Add(Click("center aiLaunchChip" + (sel ? " active" : ""),
                        () => Change(() =>
                        {
                            launchModel = m.Id;
                            launchEffort = m.Efforts.Length == 0 ? "" : (!string.IsNullOrWhiteSpace(m.DefaultEffort) ? m.DefaultEffort : m.Efforts[0]);
                        }),
                        T(m.Label + (m.IsDefault ? " · 默认" : ""))));
                }
                body.Children.Add(Box("col aiLaunchSec", T("选择模型", "note bold dim"), modWrap));

                var selectedModel = models.FirstOrDefault(m => m.Id.Equals(launchModel, StringComparison.OrdinalIgnoreCase));
                if (selectedModel is { Efforts.Length: > 0 })
                {
                    var efWrap = Box("row aiLaunchChips");
                    foreach (var ef in selectedModel.Efforts)
                    {
                        string eVal = ef;
                        bool sel = eVal.Equals(launchEffort, StringComparison.OrdinalIgnoreCase);
                        efWrap.Children.Add(Click("center aiLaunchChip" + (sel ? " active" : ""),
                            () => Change(() => launchEffort = eVal),
                            T(EffortLabel(eVal))));
                    }
                    body.Children.Add(Box("col aiLaunchSec", T("思考强度", "note bold dim"), efWrap));
                }
            }
        }

        // 5. Initial prompt
        var promptBox = BuildScrollablePromptBox(
            "session-launch-prompt",
            launchPrompt,
            launchMode == "orca"
                ? "输入首条任务指令（Orca 模式可留空仅打开新会话）…"
                : "输入首条任务指令（独立模式将作为开场任务直接发送）…",
            v => Change(() => launchPrompt = v),
            launchPromptScroll,
            compact: true);
        body.Children.Add(Box("col aiLaunchSec", T("初始指令", "note bold dim"), promptBox));

        var dialog = Box("col clipLightboxDialog aiLaunchDialog",
            Box("row split clipLightboxHeader",
                Box("col grow clipLightboxTitleCol",
                    T("新建 AI 会话", "clipLightboxTitle"),
                    T("支持 Orca 托管、独立 Codex 与独立 Antigravity，启动后自动接入看板", "clipLightboxSub dim")),
                Box("row schedRowActions",
                    Click("center clipBtn", () => LoadLaunchCatalogAsync(forceRefresh: true), T(launchCatalogLoading ? "刷新中…" : "刷新列表")),
                    ModalCloseButton(() => Change(CloseLaunchSessionModal)))),
            body,
            Box("row split aiLaunchFoot",
                T(launchMode == "orca" ? "通过官方 orca agent launch 启动" : launchMode == "codex" ? "通过官方 codex exec 后台启动" : "通过官方 agy CLI 后台启动", "note dim"),
                Box("row schedRowActions",
                    Click("center schedFootBtn", () => Change(CloseLaunchSessionModal), T("取消")),
                    Click("center schedFootBtn primary" + (launchSubmitting ? " disabled" : ""),
                        SubmitLaunchSession,
                        T(launchSubmitting ? "启动中…" : "启动会话")))));
        dialog.OnClick = e => e.StopPropagation();

        var backdrop = Box("center modalBackdrop", dialog);
        backdrop.OnClick = _ => Change(CloseLaunchSessionModal);
        return backdrop;
    }

    static string LastAssistantSignature(SessionActivityEntry[] items)
    {
        for (int i = items.Length - 1; i >= 0; i--)
        {
            var e = items[i];
            if (e.Kind is "message" or "question")
                return $"{e.Timestamp}|{e.Detail.Length}|{e.Detail.GetHashCode()}";
        }
        return "";
    }

    static bool TryParseStandaloneAttachmentLine(string trimmed, out string path, out string alt)
    {
        path = "";
        alt = "";
        if (trimmed.StartsWith('@') && trimmed.Length > 3)
        {
            string candidate = trimmed[1..].Trim().Trim('"');
            bool looksLikePath = (candidate.Length >= 3 && char.IsLetter(candidate[0]) && candidate[1] == ':' && (candidate[2] == '\\' || candidate[2] == '/'))
                || candidate.StartsWith('/');
            if (looksLikePath)
            {
                path = candidate;
                return true;
            }
        }
        if (trimmed.StartsWith("![", StringComparison.Ordinal) && trimmed.EndsWith(')'))
        {
            var mdImg = Regex.Match(trimmed, @"^!\[([^\]]*)\]\(([^)]+)\)$");
            if (mdImg.Success)
            {
                alt = mdImg.Groups[1].Value.Trim();
                string target = mdImg.Groups[2].Value.Trim().Trim('<', '>');
                if (target.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    path = uri.LocalPath;
                    return true;
                }
                bool looksLikePath = (target.Length >= 3 && char.IsLetter(target[0]) && target[1] == ':' && (target[2] == '\\' || target[2] == '/'))
                    || target.StartsWith('/');
                if (looksLikePath)
                {
                    path = target;
                    return true;
                }
            }
        }
        return false;
    }

    static (List<string> Attachments, string CleanBody) SplitUserAttachments(string text)
    {
        var attachments = new List<string>();
        var bodyLines = new List<string>();
        bool readingHeader = true;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string trimmed = raw.Trim();
            if (readingHeader && TryParseStandaloneAttachmentLine(trimmed, out var path, out _))
            {
                attachments.Add(path);
                continue;
            }
            if (readingHeader && trimmed.Length == 0 && attachments.Count > 0) continue;
            readingHeader = false;
            bodyLines.Add(raw);
        }
        return (attachments, string.Join("\n", bodyLines).Trim());
    }

    Node BuildInlineAttachmentNode(string rawPath, bool wide = false, string? caption = null)
    {
        string filePath = rawPath;
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName)) fileName = filePath;
        bool exists = File.Exists(filePath);
        bool isImg = exists && DeskHub.Mobile.ThumbnailCache.IsImageFile(fileName);

        if (isImg)
        {
            int maxW = wide ? 640 : 240;
            int maxH = wide ? 400 : 160;
            string cacheKey = wide ? "W|" + filePath : filePath;
            if (!sessionAttachThumbs.TryGetValue(cacheKey, out _) && sessionAttachThumbPending.Add(cacheKey))
            {
                string thumbId = (wide ? "sessw_" : "sess_") + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(filePath)))[..12];
                DeskHub.Mobile.ThumbnailCache.RequestFitAsync(thumbId, filePath, maxW, maxH, png =>
                {
                    post(() =>
                    {
                        sessionAttachThumbPending.Remove(cacheKey);
                        if (png != null && png.Length > 0)
                        {
                            try
                            {
                                var bmp = AwAUI.Imaging.PngCodec.Decode(png);
                                var img = ImageSource.FromBitmap(bmp);
                                if (sessionAttachThumbs.TryGetValue(cacheKey, out var prev))
                                {
                                    DeferDisposeBitmap(prev.Bitmap);
                                }
                                else
                                {
                                    sessionAttachThumbLru.AddLast(cacheKey);
                                    while (sessionAttachThumbLru.Count > 40)
                                    {
                                        var oldest = sessionAttachThumbLru.First!.Value;
                                        sessionAttachThumbLru.RemoveFirst();
                                        if (sessionAttachThumbs.Remove(oldest, out var evicted))
                                            DeferDisposeBitmap(evicted.Bitmap);
                                    }
                                }
                                sessionAttachThumbs[cacheKey] = (img, bmp);
                                Invalidate();
                            }
                            catch { }
                        }
                    });
                });
            }

            if (sessionAttachThumbs.TryGetValue(cacheKey, out var readyImg))
            {
                string label = !string.IsNullOrWhiteSpace(caption) ? caption : (wide ? "AI 生成图片 · 点击查看大图" : fileName);
                string imgStyle = wide
                    ? "max-width:480px;max-height:300px;border-radius:8px"
                    : "max-width:200px;max-height:132px;border-radius:7px";
                return Click(wide ? "col aiInlineImgCard" : "col aiUserImgCard", () => OpenSessionImageOrFile(filePath, fileName),
                    new Image { Source = readyImg.Source, Alt = fileName, Style = imgStyle },
                    T(label, "note dim aiUserAttachName"));
            }
        }

        string sizeText = "";
        if (exists)
        {
            try { sizeText = " · " + FormatAttachBytes(new FileInfo(filePath).Length); } catch { }
        }
        return Click("row aiUserFileCard", () => OpenSessionImageOrFile(filePath, fileName),
            T(isImg ? "🖼" : "📎", "small"),
            T(fileName + sizeText, "note aiAttachName"));
    }

    void OpenSessionImageOrFile(string path, string displayName)
    {
        if (!File.Exists(path)) { ShowToast("本机已找不到该附件文件", ToastLevel.Warn); return; }
        if (DeskHub.Mobile.ThumbnailCache.IsImageFile(displayName))
        {
            long sz = 0;
            long ts = 0;
            try
            {
                var fi = new FileInfo(path);
                sz = fi.Length;
                ts = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
            }
            catch { }
            OpenFileImagePreview(path, displayName, sz, ts, "photo");
            return;
        }
        OpenLocalAttachmentFile(path);
    }

    void RenderUserMessageWithAttachments(Div card, string rawText)
    {
        var (attachments, cleanBody) = SplitUserAttachments(rawText);
        if (attachments.Count > 0)
        {
            var strip = Box("row aiUserAttachWrap");
            foreach (var rawPath in attachments)
                strip.Children.Add(BuildInlineAttachmentNode(rawPath, wide: false));
            card.Children.Add(strip);
        }
        if (!string.IsNullOrWhiteSpace(cleanBody))
            card.Children.Add(T(cleanBody, "small selectable aiActText"));
    }

    void OpenLocalAttachmentFile(string path)
    {
        if (!File.Exists(path)) { ShowToast("本机已找不到该附件文件", ToastLevel.Warn); return; }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { ShowToast("无法打开该附件", ToastLevel.Error); }
    }

    static string FormatAttachBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024.0):F1} MB"
    };

    void OpenSessionVisualInBrowser(string sessionKey, string fileName)
    {
        if (SessionVisuals.TryResolveLocalHtmlPath(fileName, out string localHtmlPath))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(localHtmlPath) { UseShellExecute = true });
                return;
            }
            catch
            {
                ShowToast("无法在浏览器中打开该网页文件", ToastLevel.Error);
                return;
            }
        }
        string lookupId = sessions.GetOrcaNativeId(sessionKey) ?? sessionKey;
        var (ok, html, _, _, err) = SessionVisuals.ReadVisualHtml(lookupId, fileName);
        if (!ok || string.IsNullOrEmpty(html))
        {
            ShowToast(string.IsNullOrEmpty(err) ? "未找到该交互预览页面" : err, ToastLevel.Warn);
            return;
        }
        try
        {
            string previewPath = SessionVisuals.WriteThemedBrowserPreview(html, fileName, DarkMode);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(previewPath) { UseShellExecute = true });
        }
        catch
        {
            ShowToast("无法在浏览器中打开预览页面", ToastLevel.Error);
        }
    }

    Div RenderMarkdownBlock(string rawMarkdown, string sessionKey = "")
    {
        var wrap = Box("col aiMdWrap");
        var lines = rawMarkdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var para = new List<string>();

        void FlushPara()
        {
            if (para.Count == 0) return;
            string joined = CleanInlineMarkdown(string.Join("\n", para)).Trim();
            para.Clear();
            if (joined.Length > 0)
                wrap.Children.Add(T(joined, "small selectable aiActText"));
        }

        int i = 0;
        bool hadInlineImage = false;
        while (i < lines.Length)
        {
            string line = lines[i];
            string trimmed = line.Trim();
            if (trimmed.Length == 0) { FlushPara(); i++; continue; }

            // Standalone local image/attachment line (@C:\...\img.png or ![alt](file:///...))
            if (TryParseStandaloneAttachmentLine(trimmed, out string imgPath, out string imgAlt) &&
                DeskHub.Mobile.ThumbnailCache.IsImageFile(imgPath))
            {
                FlushPara();
                hadInlineImage = true;
                wrap.Children.Add(BuildInlineAttachmentNode(imgPath, wide: true, caption: imgAlt));
                i++;
                continue;
            }
            // Skip Orca's generic "Generated image" fallback caption right after an inline generated image
            if (hadInlineImage && string.Equals(trimmed, "Generated image", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            // Inline Orca HTML Visual directive OR standalone local HTML file link
            if (SessionVisuals.TryParseDirective(line, out string visualFile, out string visualTitle) ||
                SessionVisuals.TryParseStandaloneHtmlLinkLine(line, out visualFile, out visualTitle))
            {
                FlushPara();
                string f = visualFile;
                string displayFile = Path.GetFileName(f);
                if (string.IsNullOrEmpty(displayFile)) displayFile = f;
                string titleLabel = string.IsNullOrWhiteSpace(visualTitle) ? displayFile : visualTitle;
                string? resolvedPath = SessionVisuals.TryResolveLocalHtmlPath(f, out string localHtml)
                    ? localHtml
                    : SessionVisuals.ResolveVisualFilePath(sessions.GetOrcaNativeId(sessionKey) ?? sessionKey, f);
                long size = 0;
                if (!string.IsNullOrEmpty(resolvedPath))
                {
                    try { size = new FileInfo(resolvedPath).Length; } catch { }
                }
                string meta = size > 0
                    ? $"{displayFile} · {FormatAttachBytes(size)} · 点击在浏览器中交互预览"
                    : $"{displayFile} · HTML 交互预览";
                wrap.Children.Add(Click("row aiVisualCard", () => OpenSessionVisualInBrowser(sessionKey, f),
                    Box("center aiVisualBadge", ScheduleIcon("sparkles", Scheduling.ActionKind.AiBrief, 17, DarkMode ? "#60a5fa" : "#1a68ff")),
                    Box("col grow aiVisualMeta",
                        T(titleLabel, "small bold aiVisualTitle"),
                        T(meta, "note dim")),
                    Box("center aiVisualOpenBtn", T("打开预览 ↗"))));
                i++;
                continue;
            }

            // Fenced code block
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                FlushPara();
                string fence = trimmed[..3];
                string lang = trimmed[3..].Trim();
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length)
                {
                    if (lines[i].Trim().StartsWith(fence, StringComparison.Ordinal)) { i++; break; }
                    codeLines.Add(lines[i]);
                    i++;
                }
                string codeText = string.Join("\n", codeLines);
                var codeCard = Box("col aiMdCodeCard",
                    Box("row split aiMdCodeHead",
                        T(lang.Length > 0 ? lang : "code", "note aiMdCodeLang"),
                        Click("center copyChip", () =>
                        {
                            if (UiSupport.CopyText(codeText)) ShowToast("已复制代码");
                            else ShowToast("复制失败", ToastLevel.Error);
                        }, T("复制"))),
                    Box("aiMdCodeBody", T(codeText, "schedConsoleText selectable")));
                wrap.Children.Add(codeCard);
                continue;
            }

            // GFM Table
            if (trimmed.Contains('|') && i + 1 < lines.Length && IsMdTableSep(lines[i + 1]))
            {
                FlushPara();
                var headers = SplitMdTableRow(line);
                var table = Box("col aiMdTable");
                var headRow = Box("row aiMdTableRow head");
                foreach (var h in headers)
                    headRow.Children.Add(T(CleanInlineMarkdown(h), "note bold grow aiMdCell"));
                table.Children.Add(headRow);
                i += 2;
                while (i < lines.Length)
                {
                    string rt = lines[i].Trim();
                    if (rt.Length == 0 || !rt.Contains('|')) break;
                    var cells = SplitMdTableRow(lines[i]);
                    var rowNode = Box("row aiMdTableRow");
                    for (int c = 0; c < headers.Length; c++)
                        rowNode.Children.Add(T(c < cells.Length ? CleanInlineMarkdown(cells[c]) : "", "note grow aiMdCell selectable"));
                    table.Children.Add(rowNode);
                    i++;
                }
                wrap.Children.Add(table);
                continue;
            }

            // Heading
            var hm = Regex.Match(trimmed, @"^(#{1,6})\s+(.+)$");
            if (hm.Success)
            {
                FlushPara();
                int lvl = hm.Groups[1].Value.Length;
                wrap.Children.Add(T(CleanInlineMarkdown(hm.Groups[2].Value.Trim()),
                    lvl <= 2 ? "aiMdH2 selectable" : "small bold aiMdH3 selectable"));
                i++;
                continue;
            }

            // Horizontal rule
            if (Regex.IsMatch(trimmed, @"^([-*_]\s*){3,}$"))
            {
                FlushPara();
                wrap.Children.Add(Box("aiMdHr"));
                i++;
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith('>'))
            {
                FlushPara();
                var qLines = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith('>'))
                {
                    qLines.Add(lines[i].Trim()[1..].TrimStart());
                    i++;
                }
                wrap.Children.Add(Box("aiMdQuote", T(CleanInlineMarkdown(string.Join("\n", qLines)), "note dim selectable aiActText")));
                continue;
            }

            // Task list / Bullet / Ordered list
            var tm = Regex.Match(line, @"^(\s*)[-*+]\s+\[([ xX])\]\s+(.+)$");
            if (tm.Success)
            {
                FlushPara();
                bool done = tm.Groups[2].Value is "x" or "X";
                wrap.Children.Add(Box("row aiMdListRow",
                    T(done ? "☑" : "☐", done ? "small aiMdCheckDone" : "small dim"),
                    T(CleanInlineMarkdown(tm.Groups[3].Value.Trim()), "small grow selectable aiActText")));
                i++;
                continue;
            }
            var bm = Regex.Match(line, @"^(\s*)[-*+•]\s+(.+)$");
            if (bm.Success)
            {
                FlushPara();
                wrap.Children.Add(Box("row aiMdListRow",
                    T("•", "small bold aiMdBullet"),
                    T(CleanInlineMarkdown(bm.Groups[2].Value.Trim()), "small grow selectable aiActText")));
                i++;
                continue;
            }
            var om = Regex.Match(line, @"^(\s*)(\d+[.)])\s+(.+)$");
            if (om.Success)
            {
                FlushPara();
                wrap.Children.Add(Box("row aiMdListRow",
                    T(om.Groups[2].Value, "small bold aiMdBullet"),
                    T(CleanInlineMarkdown(om.Groups[3].Value.Trim()), "small grow selectable aiActText")));
                i++;
                continue;
            }

            para.Add(line);
            i++;
        }
        FlushPara();
        return wrap;
    }

    static bool IsMdTableSep(string line)
    {
        string t = line.Trim();
        if (!t.Contains('|') || !t.Contains('-')) return false;
        var cells = SplitMdTableRow(t);
        return cells.Length > 0 && cells.All(c => Regex.IsMatch(c.Replace(" ", ""), @"^:?-{2,}:?$"));
    }

    static string[] SplitMdTableRow(string line)
    {
        string s = line.Trim();
        if (s.StartsWith('|')) s = s[1..];
        if (s.EndsWith('|')) s = s[..^1];
        return s.Split('|').Select(x => x.Trim()).ToArray();
    }

    static string CleanInlineMarkdown(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string s = Regex.Replace(text, @"\[([^\]]+)\]\(([^)\s]+)\)", "$1");
        s = Regex.Replace(s, @"\*\*([^*\n]+)\*\*", "$1");
        s = Regex.Replace(s, @"__([^_\n]+)__", "$1");
        s = Regex.Replace(s, @"~~([^~\n]+)~~", "$1");
        s = Regex.Replace(s, @"`([^`\n]+)`", "$1");
        return s;
    }

    Div Tasks()
    {
        int count = Math.Clamp((int)((ContentHeight - 438) / 68), 5, 12);
        var rows = sessions.Rows.Take(count).ToArray();
        var panel = Box("card col pad grow", Box("row sectionTitle monitorTitle", T("AI 会话", "h2"),
            T($"{sessions.Rows.Count(x => x.Active)} 工作中", "dim small"), Space(),
            Click("row link", () => { filter = -1; Go(1); }, T("全部会话"), Art("ChevronRight", 15, Blue))));
        for (int i = 0; i < rows.Length; i++)
            panel.Children.Add(SessionRow(rows[i], true, false, i < rows.Length - 1));
        if (rows.Length == 0) panel.Children.Add(Box("center grow", T("暂无会话，点击全部会话查看连接状态", "dim")));
        else for (int i = rows.Length; i < count; i++) panel.Children.Add(Space());
        return panel;
    }

    Div SessionList()
    {
        sessionListScroll.ScrollbarTrackColor = AwAUI.Color.FromRgba(0, 0, 0, 0);
        sessionListScroll.ScrollbarThumbColor = DarkMode
            ? AwAUI.Color.FromRgba(128, 128, 138, 135)
            : AwAUI.Color.FromRgba(140, 168, 210, 145);

        var rows = filter < 0 ? sessions.Rows :
            sessions.Rows.Where(s => s.Source == SessionMonitor.Names[filter]).ToArray();
        if (onlyActiveSessions) rows = rows.Where(s => s.Active).ToArray();
        if (!string.IsNullOrWhiteSpace(sessionQuery))
        {
            var q = sessionQuery.Trim();
            rows = rows.Where(s => s.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Label.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Project.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Model.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Activity.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        var panel = Box("col card pad grow");
        var header = Box("row sectionTitle", T(filter < 0 ? "全部会话" : SessionMonitor.Names[filter], "h2"));
        if (filter >= 0) header.Children.Add(Click("row link", () => Change(() => { filter = -1; sessionListScroll.JumpTo(0, 0); }), T("查看全部")));
        header.Children.Add(Space());
        if (sessions.Quota == default)
            header.Children.Add(T("工作中优先  ·  最近更新", "small dim"));
        else
        {
            var bar = Box("row quotaBar", T("剩余额度", "small dim"));
            for (int i = 0; i < 2; i++)
            {
                var limits = sessions.Quota.Text(i);
                if (limits.Length > 0) bar.Children.Add(T((i == 0 ? "Codex  " : "Gemini  ") + limits, "quotaValue"));
            }
            header.Children.Add(bar);
        }
        panel.Children.Add(header);
        var search = new AwAUI.Controls.TextBox
        {
            Key = "session-search", Text = sessionQuery, Watermark = "搜索会话标题、项目、模型或来源…",
            TextChanged = v => Change(() => { sessionQuery = v; sessionListScroll.JumpTo(0, 0); }),
            Style = FieldStyle("flex:1;height:34px;font-size:14px;border-radius:9px")
        };
        var filterBar = Box("row sessionFilter", search);
        if (sessionQuery.Length > 0)
            filterBar.Children.Add(Click("center filterChip", () => Change(() => { sessionQuery = ""; sessionListScroll.JumpTo(0, 0); }), T("清空")));
        filterBar.Children.Add(Click("row center filterChip" + (onlyActiveSessions ? " active" : ""),
            () => Change(() => { onlyActiveSessions = !onlyActiveSessions; sessionListScroll.JumpTo(0, 0); }),
            Dot(onlyActiveSessions ? Mint : "#9aa7bb"), T("仅看工作中 / 待确认")));
        filterBar.Children.Add(Click("row center aiNewBtn", OpenLaunchSessionModal, T("＋ 新建会话")));
        panel.Children.Add(filterBar);
        if (rows.Length == 0)
        {
            panel.Children.Add(Box("col center grow gap", Art("MessageSquareMore", 36, ThemeBlue),
                T(!string.IsNullOrWhiteSpace(sessionQuery) || onlyActiveSessions ? "没有匹配的会话" : "暂无会话", "h2"),
                T(!string.IsNullOrWhiteSpace(sessionQuery) || onlyActiveSessions ? "试试清空搜索关键词或关闭筛选。" : "等待本机会话记录。", "dim")));
        }
        else
        {
            var indexed = new SessionListRow[rows.Length];
            for (int i = 0; i < rows.Length; i++) indexed[i] = new SessionListRow(i, rows.Length, rows[i]);
            panel.Children.Add(new ItemsRepeater
            {
                Key = "session-list-repeater",
                Class = "vlist sessionVList",
                ItemsSource = indexed,
                ItemKey = obj => ((SessionListRow)obj!).Item.Key,
                ItemHeight = null,
                EstimatedItemHeight = 68,
                RowGap = 0,
                Overscan = 6,
                ScrollController = sessionListScroll,
                Style = "flex:1;min-height:0;width:100%",
                ItemTemplate = obj =>
                {
                    var r = (SessionListRow)obj!;
                    return SessionRow(r.Item, false, false, r.Index + 1 < r.Total);
                }
            });
        }
        panel.Children.Add(Box("row pager", T($"共 {rows.Length} 条", "dim small"),
            Click("row link", () => Change(() => sessions.Notify = !sessions.Notify),
                Art("Bell", 16, ThemeBlue), T(sessions.Notify ? "桌面提醒已开" : "桌面提醒已关")), Space()));
        return panel;
    }
}
