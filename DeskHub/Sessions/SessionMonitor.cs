using System.Diagnostics;

namespace DeskHub.Sessions;

internal sealed class SessionMonitor : IDisposable
{
    internal static readonly string[] Names = ["Codex", "Antigravity", "Orca", "WorkBuddy", "DeepSeek Harness"];
    internal static string ShortName(int i) => Names[i] == "DeepSeek Harness" ? "DeepSeek" : Names[i];
    internal Session[] Rows { get; private set; } = [];
    internal string[] Health { get; private set; } = Enumerable.Repeat("连接中", Names.Length).ToArray();
    internal Session[] Alerts { get; private set; } = [];
    internal ScreenSummary Screen { get; private set; }
    internal ScreenSessions Directory { get; } = new();
    internal ScreenSummary? LastNotice { get; private set; }
    internal Quota Quota { get; private set; }
    internal int Unread { get; private set; }
    bool notify = true;
    internal bool Notify
    {
        get => notify;
        set
        {
            if (notify == value) return;
            notify = value;
            if (!testing) NotificationStore.Save(Alerts, Unread, notify);
        }
    }
    internal event Action? Changed;
    internal event Action<Session[]>? Alerted;
    readonly bool testing;
    readonly CancellationTokenSource stop = new();
    readonly SessionSources? sources;
    readonly Task worker;

    internal SessionMonitor(Action<Action> dispatch, bool testing)
    {
        this.testing = testing;
        FollowUpQueue = new SessionFollowUpQueue(persist: !testing);
        FollowUpQueue.Changed += InvalidateActivityCache;
        if (!testing)
        {
            var (savedAlerts, savedUnread, savedNotify) = NotificationStore.Load(testing: false);
            Alerts = savedAlerts;
            Unread = savedUnread;
            notify = savedNotify;
        }
        Screen = new(this, []);
        if (testing) { worker = Task.CompletedTask; return; }
        sources = SessionSources.Local();
        Func<Session[]>[] readers = [sources.Codex, sources.Antigravity, sources.Orca, sources.WorkBuddy, sources.DeepSeek];
        var tracker = new SessionTracker(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var fallbackActivityCache = new Dictionary<string, (long Time, string Turn, string State, string Line)>(StringComparer.Ordinal);
        worker = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            try
            {
                do
                {
                    var health = new string[Names.Length];
                    List<Session> rows = [];
                    for (int i = 0; i < readers.Length; i++)
                    {
                        try { rows.AddRange(readers[i]()); health[i] = "已连接"; }
                        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { health[i] = "未找到"; }
                        catch (Exception e) { Debug.WriteLine(e); health[i] = "读取失败"; }
                    }
                    var quota = sources.ReadQuota();
                    var merged = SessionTracker.Merge(rows, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    HashSet<string>? activeKeys = null;
                    for (int i = 0; i < merged.Length; i++)
                    {
                        if (merged[i].Active && string.IsNullOrEmpty(merged[i].Activity))
                        {
                            var s = merged[i];
                            activeKeys ??= new(StringComparer.Ordinal);
                            activeKeys.Add(s.Key);
                            if (fallbackActivityCache.TryGetValue(s.Key, out var cachedAct) &&
                                cachedAct.Time == s.Time && cachedAct.Turn == s.Turn && cachedAct.State == s.State)
                            {
                                if (cachedAct.Line.Length > 0)
                                    merged[i] = s with { Activity = cachedAct.Line };
                                continue;
                            }
                            var snap = SessionActivityReader.ReadSnapshot(s, sources, limit: 1);
                            string line = "";
                            if (snap.Items.Length > 0)
                            {
                                var top = snap.Items[^1];
                                line = string.IsNullOrWhiteSpace(top.Detail)
                                    ? top.Title
                                    : $"{top.Title} · {SessionActivityReader.SanitizeOneLine(top.Detail, 90)}";
                                merged[i] = s with { Activity = line };
                            }
                            fallbackActivityCache[s.Key] = (s.Time, s.Turn, s.State, line);
                        }
                    }
                    if (fallbackActivityCache.Count > 0)
                    {
                        foreach (var k in fallbackActivityCache.Keys.Where(k => activeKeys == null || !activeKeys.Contains(k)).ToArray())
                            fallbackActivityCache.Remove(k);
                    }
                    var alerts = tracker.Observe(merged);
                    FollowUpQueue.ObserveSessions(
                        merged,
                        DispatchRawReplyAsync,
                        stop.Token,
                        hasNativeQueued: s => string.Equals(s.Source, "Orca", StringComparison.OrdinalIgnoreCase) &&
                            sources != null && SessionActivityReader.HasOrcaNativeQueued(sources.OrcaDbPath, s.NativeId));
                    if (!stop.IsCancellationRequested)
                        dispatch(() => { if (!stop.IsCancellationRequested) Update(merged, health, alerts, quota); });
                } while (await timer.WaitForNextTickAsync(stop.Token));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        });
    }

    internal void Update(Session[] rows, string[] health, Session[] alerts, Quota quota = default)
    {
        if (Quota == quota && alerts.Length == 0 && Rows.SequenceEqual(rows) && Health.SequenceEqual(health)) return;
        Quota = quota;
        Rows = rows;
        Health = health;
        if (alerts.Length > 0)
        {
            Alerts = alerts.Concat(Alerts).Take(NotificationStore.MaxAlerts).ToArray();
            Unread = Math.Min(Alerts.Length, Unread + alerts.Length);
            if (!testing) NotificationStore.Save(Alerts, Unread, notify);
            if (Notify) Alerted?.Invoke(alerts);
        }
        if (LastNotice is { HasPrompts: true } notice && !rows.Any(s =>
            s.State == Session.Waiting && (notice.NoticeId == 0 || Directory.Number(s) == notice.NoticeId)))
            LastNotice = null;
        Publish(alerts);
    }

    void Publish(Session[] alerts)
    {
        Screen = new(this, alerts);
        if (alerts.Length > 0) LastNotice = Screen;
        Changed?.Invoke();
    }

    internal SessionFollowUpQueue FollowUpQueue { get; }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, SessionActivitySnapshot> activityCache = new(StringComparer.Ordinal);

    void InvalidateActivityCache(string sessionKey)
    {
        foreach (var k in activityCache.Keys.Where(k => k.StartsWith(sessionKey + "|", StringComparison.Ordinal)).ToArray())
            activityCache.TryRemove(k, out _);
    }

    Session? FindSession(string sessionKey)
    {
        var exact = Rows.FirstOrDefault(r => string.Equals(r.Key, sessionKey, StringComparison.Ordinal));
        if (exact != null) return exact;
        if (sessionKey.StartsWith("orca/", StringComparison.OrdinalIgnoreCase))
        {
            string nid = sessionKey["orca/".Length..];
            return Rows.FirstOrDefault(r => string.Equals(r.NativeId, nid, StringComparison.Ordinal));
        }
        return null;
    }

    SessionQueuedMessage[] MergeManagedQueued(string sessionKey, string? nativeId, SessionQueuedMessage[]? nativeQueued)
    {
        var managed = FollowUpQueue.GetItems(sessionKey, nativeId);
        if (nativeQueued == null || nativeQueued.Length == 0) return managed;
        if (managed.Length == 0) return nativeQueued;
        var merged = new SessionQueuedMessage[nativeQueued.Length + managed.Length];
        Array.Copy(nativeQueued, 0, merged, 0, nativeQueued.Length);
        Array.Copy(managed, 0, merged, nativeQueued.Length, managed.Length);
        return merged;
    }

    internal SessionActivitySnapshot ReadActivity(string sessionKey, int limit = 40, string filter = "all")
    {
        string normFilter = SessionActivityReader.NormalizeFilter(filter);
        string cacheKey = $"{sessionKey}|{normFilter}";
        var session = FindSession(sessionKey);
        if (session == null || sources == null)
        {
            if (activityCache.TryGetValue(cacheKey, out var cachedMissing) &&
                (cachedMissing.Items.Length > 0 || cachedMissing.Files.Length > 0))
                return cachedMissing with { Queued = MergeManagedQueued(sessionKey, session?.NativeId, cachedMissing.Queued) };
            return new SessionActivitySnapshot(sessionKey, session?.Source ?? "", false,
                "未找到该会话的本地活动日志。", [], [], ReadOk: false, Queued: FollowUpQueue.GetItems(sessionKey));
        }
        var snap = SessionActivityReader.ReadSnapshot(session, sources, limit, normFilter);
        var combinedQueued = MergeManagedQueued(session.Key, session.NativeId, snap.Queued);
        snap = snap with { Queued = combinedQueued };
        bool hasData = snap.Items.Length > 0 || snap.Files.Length > 0 || combinedQueued.Length > 0;
        if ((!snap.ReadOk || !hasData) &&
            activityCache.TryGetValue(cacheKey, out var cached) &&
            (cached.Items.Length > 0 || cached.Files.Length > 0 || (cached.Queued?.Length ?? 0) > 0))
        {
            return cached with
            {
                CanReply = snap.CanReply,
                ReplyHint = snap.ReplyHint,
                Queued = snap.ReadOk ? combinedQueued : MergeManagedQueued(session.Key, session.NativeId, cached.Queued)
            };
        }
        if (snap.ReadOk && hasData)
        {
            if (activityCache.Count >= 24) activityCache.Clear();
            activityCache[cacheKey] = snap;
        }
        return snap;
    }

    internal byte[]? TryRecoverMissingSessionImageBytes(string rawPath, string? sessionKey)
    {
        string? rolloutPath = null;
        if (sources != null && !string.IsNullOrWhiteSpace(sessionKey))
        {
            var resolved = FindSession(sessionKey);
            string key = resolved?.Key ?? sessionKey;
            if (key.StartsWith("codex/", StringComparison.Ordinal))
                rolloutPath = sources.ResolveCodexRolloutPath(key);
        }
        return CodexRolloutImageRecovery.TryReadImageBytes(rawPath, rolloutPath);
    }

    internal async Task<string[]> PredictNextPromptsAsync(string sessionKey, CancellationToken ct = default)
    {
        var session = Rows.FirstOrDefault(r => string.Equals(r.Key, sessionKey, StringComparison.Ordinal));
        if (session == null || sources == null || !session.CanReply || session.State == Session.Running)
            return [];
        var snap = ReadActivity(sessionKey, 24);
        if (snap.Items.Length == 0) return [];
        return await SessionPromptPredictor.PredictAsync(session, snap.Items, snap.Files, ct);
    }

    internal bool IsOrcaSession(string sessionKey)
    {
        var session = Rows.FirstOrDefault(r => string.Equals(r.Key, sessionKey, StringComparison.Ordinal));
        return session != null
            ? string.Equals(session.Source, "Orca", StringComparison.OrdinalIgnoreCase)
            : sessionKey.StartsWith("orca/", StringComparison.OrdinalIgnoreCase);
    }

    internal string? GetOrcaNativeId(string sessionKey)
    {
        var session = Rows.FirstOrDefault(r => string.Equals(r.Key, sessionKey, StringComparison.Ordinal));
        if (session != null && string.Equals(session.Source, "Orca", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(session.NativeId))
            return session.NativeId;
        return sessionKey.StartsWith("orca/", StringComparison.OrdinalIgnoreCase) ? sessionKey["orca/".Length..] : null;
    }

    async Task<(bool Ok, string Message)> DispatchRawReplyAsync(Session session, string text, bool steerNow, CancellationToken ct)
    {
        SessionPromptPredictor.Invalidate(session.Key);
        InvalidateActivityCache(session.Key);

        (bool Ok, string Message) result;
        if (session.Source == "Codex" && session.Key.StartsWith("codex/", StringComparison.Ordinal))
        {
            result = await SessionActivityReader.SendCodexReplyAsync(session.Key["codex/".Length..], text, ct, session.Active);
            if (result.Ok)
            {
                if (session.Active)
                    SessionActivityReader.TrackPendingReply(session.Key, text, steerNow: false, processBacked: false);
                else
                    SessionActivityReader.TrackImmediateCodexDispatch(session.Key, text);
            }
            return result;
        }
        if (session.Source == "Antigravity" && session.Key.StartsWith("antigravity/", StringComparison.Ordinal))
        {
            return await SessionActivityReader.SendAntigravityReplyAsync(session.Key["antigravity/".Length..], text, ct);
        }
        result = await SessionActivityReader.SendOrcaReplyAsync(session.NativeId, text, steerNow, ct);
        if (result.Ok && session.Active)
            SessionActivityReader.TrackPendingReply(session.Key, text, steerNow, processBacked: false);
        return result;
    }

    internal async Task<(bool Ok, string Message, SessionQueuedMessage? QueuedItem)> ReplyToSessionAsync(
        string sessionKey,
        string text,
        bool steerNow = false,
        bool forceQueue = false,
        CancellationToken ct = default)
    {
        var session = FindSession(sessionKey);
        if (session == null)
            return (false, "未找到该会话，请刷新后重试", null);
        if (!session.CanReply)
            return (false, "当前会话来源不支持 CLI 远程回复，请通过远程桌面操作", null);
        string cleanText = (text ?? "").Trim();
        if (cleanText.Length == 0)
            return (false, "请输入回复内容", null);

        // Hold follow-ups in DeskHub's managed queue whenever the session is running, was just dispatched to,
        // already has queued follow-ups waiting, or the user explicitly tapped "排队" — so MobileHub always
        // supports edit / cancel / reorder / send-now / send-all across every AI.
        // Confirmation answers while Waiting or explicit steerNow bypass the queue immediately.
        bool isDirectQuestionReply = cleanText.StartsWith("<send_user_message_question_reply>", StringComparison.OrdinalIgnoreCase);
        bool shouldQueue = !steerNow &&
            !isDirectQuestionReply &&
            session.State != Session.Waiting &&
            (forceQueue ||
             session.State == Session.Running ||
             FollowUpQueue.HasItems(session.Key, session.NativeId) ||
             FollowUpQueue.IsRecentlyDispatched(session.Key, session.NativeId));
        if (shouldQueue)
        {
            SessionPromptPredictor.Invalidate(session.Key);
            var item = FollowUpQueue.Enqueue(session.Key, cleanText, session.NativeId);
            return (true, "已加入排队队列", item);
        }

        var (ok, msg) = await DispatchRawReplyAsync(session, cleanText, steerNow, ct);
        if (ok) FollowUpQueue.MarkExternalDispatch(session.Key, session.NativeId, session.Turn, session.Time);
        return (ok, steerNow && ok ? "已立即发送" : msg, null);
    }

    internal async Task<(bool Ok, string Message)> HandleQueueActionAsync(
        string sessionKey,
        string action,
        string itemId,
        string text,
        string[] orderedIds,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionKey))
            return (false, "缺少会话标识");
        var resolved = FindSession(sessionKey);
        string key = resolved?.Key ?? sessionKey;
        string? nativeId = resolved?.NativeId;
        string act = (action ?? "").Trim().ToLowerInvariant();
        switch (act)
        {
            case "edit":
                return FollowUpQueue.Edit(key, itemId, text, nativeId);
            case "delete":
                return FollowUpQueue.Delete(key, itemId, nativeId);
            case "reorder":
                return FollowUpQueue.Reorder(key, orderedIds, nativeId);
            case "clear_all":
                return FollowUpQueue.ClearAll(key, nativeId);
            case "resume":
            {
                var res = FollowUpQueue.Resume(key, nativeId);
                if (res.Ok)
                {
                    FollowUpQueue.ObserveSessions(
                        Rows,
                        DispatchRawReplyAsync,
                        stop.Token,
                        hasNativeQueued: s => string.Equals(s.Source, "Orca", StringComparison.OrdinalIgnoreCase) &&
                            sources != null && SessionActivityReader.HasOrcaNativeQueued(sources.OrcaDbPath, s.NativeId));
                }
                return res;
            }
            case "send_now":
            {
                if (resolved == null) return (false, "未找到该会话，请刷新后重试");
                if (!resolved.CanReply) return (false, "当前会话不支持外部发送");
                return await FollowUpQueue.SendItemNowAsync(resolved, itemId, DispatchRawReplyAsync, ct);
            }
            case "send_all":
            {
                if (resolved == null) return (false, "未找到该会话，请刷新后重试");
                if (!resolved.CanReply) return (false, "当前会话不支持外部发送");
                return await FollowUpQueue.SendAllNowAsync(resolved, DispatchRawReplyAsync, ct);
            }
            case "steer_text":
            {
                if (resolved == null) return (false, "未找到该会话，请刷新后重试");
                if (!resolved.CanReply) return (false, "当前会话不支持外部发送");
                string clean = (text ?? "").Trim();
                if (clean.Length == 0) return (false, "消息内容不能为空");
                bool steerNow = resolved.State == Session.Running &&
                                string.Equals(resolved.Source, "Orca", StringComparison.OrdinalIgnoreCase);
                var (ok, msg) = await DispatchRawReplyAsync(resolved, clean, steerNow, ct);
                if (ok) FollowUpQueue.MarkExternalDispatch(resolved.Key, resolved.NativeId, resolved.Turn, resolved.Time);
                return ok ? (true, "已立即发送") : (false, msg);
            }
            default:
                return (false, "不支持的队列操作");
        }
    }

    internal Task<SessionLaunchCatalog> GetLaunchCatalogAsync(bool forceRefresh = false, CancellationToken ct = default)
        => SessionLauncher.GetCatalogAsync(Rows, forceRefresh, ct);

    internal SessionCompletionResult QueryCompletions(string sessionKey, string mode, string query, int limit = 28)
    {
        var session = Rows.FirstOrDefault(r => string.Equals(r.Key, sessionKey, StringComparison.Ordinal));
        if (session == null || sources == null)
            return new SessionCompletionResult(sessionKey, mode, query, "", []);
        return SessionCompletion.Query(session, sources, mode, query, limit);
    }

    internal Task<(bool Ok, string Message, string SessionKey)> LaunchSessionAsync(SessionLaunchRequest req, CancellationToken ct = default)
        => SessionLauncher.LaunchAsync(req, ct);

    internal void MarkRead()
    {
        bool hadUnread = Unread != 0;
        Unread = 0;
        LastNotice = null;
        if (hadUnread && !testing) NotificationStore.Save(Alerts, Unread, notify);
        Publish([]);
    }

    public void Dispose()
    {
        stop.Cancel();
        if (worker.Wait(1500)) stop.Dispose();
    }
}
