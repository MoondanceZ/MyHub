using System.Text;
using System.Text.Json;
using DeskHub.Storage;

namespace DeskHub.Sessions;

internal delegate Task<(bool Ok, string Message)> SessionQueueDispatchAsync(
    Session session,
    string text,
    bool steerNow,
    CancellationToken ct);

/// <summary>
/// DeskHub-managed per-session follow-up queue enabling full Orca-style queue controls
/// (drag reorder, edit, delete/withdraw, send-now/steer, send-all, pause-on-abort/resume)
/// consistently across Orca, Codex, Antigravity, and any other CLI-replyable AI session.
/// Persists pending items to DeskHubDb and tracks session key aliases (e.g. orca/&lt;id&gt; -&gt; codex/&lt;threadId&gt;).
/// </summary>
internal sealed class SessionFollowUpQueue
{
    const string StorageKvKey = "session_followup_queue_v1";
    const long RecentDispatchWindowMs = 8_000;

    sealed class ManagedItem
    {
        public required string Id { get; init; }
        public required string RawText { get; set; }
        public required string DisplayText { get; set; }
        public required int ImageCount { get; set; }
        public required long Timestamp { get; init; }
        public string State { get; set; } = "waiting"; // waiting | paused | returned | sending
        public string Mode { get; set; } = "queue";    // queue | steer
        public string Reason { get; set; } = "";
    }

    sealed class Bucket
    {
        public string NativeAlias { get; set; } = "";
        public List<ManagedItem> Items { get; } = [];
        public bool Paused { get; set; }
        public string PauseReason { get; set; } = "";
        public bool DispatchInFlight { get; set; }
        public long LastDispatchedAtMs { get; set; }
        public string LastDispatchedTurn { get; set; } = "";
        public long LastDispatchedSessionTime { get; set; }
        public bool SawRunningAfterDispatch { get; set; }
    }

    readonly object gate = new();
    readonly Dictionary<string, Bucket> buckets = new(StringComparer.Ordinal);
    readonly bool persist;
    int seq;

    internal event Action<string>? Changed;

    internal SessionFollowUpQueue(bool persist = false)
    {
        this.persist = persist;
        if (persist) LoadPersisted();
    }

    static string BuildAlias(string? nativeId) =>
        string.IsNullOrWhiteSpace(nativeId) ? "" : "orca/" + nativeId.Trim();

    Bucket? FindBucketLocked(string sessionKey, string? nativeId, out string actualKey)
    {
        actualKey = sessionKey;
        if (!string.IsNullOrWhiteSpace(sessionKey) && buckets.TryGetValue(sessionKey, out var exact))
            return exact;

        string alias = BuildAlias(nativeId);
        if (alias.Length > 0 && buckets.TryGetValue(alias, out var byAlias))
        {
            if (!string.IsNullOrWhiteSpace(sessionKey) && !string.Equals(alias, sessionKey, StringComparison.Ordinal))
            {
                buckets.Remove(alias);
                byAlias.NativeAlias = alias;
                buckets[sessionKey] = byAlias;
                actualKey = sessionKey;
                return byAlias;
            }
            actualKey = alias;
            return byAlias;
        }

        foreach (var (k, b) in buckets)
        {
            if ((!string.IsNullOrWhiteSpace(sessionKey) && string.Equals(b.NativeAlias, sessionKey, StringComparison.Ordinal)) ||
                (alias.Length > 0 && string.Equals(b.NativeAlias, alias, StringComparison.Ordinal)))
            {
                actualKey = k;
                return b;
            }
        }
        return null;
    }

    Bucket GetOrCreateLocked(string sessionKey, string? nativeId)
    {
        var existing = FindBucketLocked(sessionKey, nativeId, out string actualKey);
        string alias = BuildAlias(nativeId);
        if (existing != null)
        {
            if (alias.Length > 0 && existing.NativeAlias.Length == 0)
                existing.NativeAlias = alias;
            if (!string.IsNullOrWhiteSpace(sessionKey) && !string.Equals(actualKey, sessionKey, StringComparison.Ordinal))
            {
                buckets.Remove(actualKey);
                buckets[sessionKey] = existing;
            }
            return existing;
        }
        var b = new Bucket { NativeAlias = alias };
        buckets[sessionKey] = b;
        return b;
    }

    internal bool HasItems(string sessionKey, string? nativeId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) && string.IsNullOrWhiteSpace(nativeId)) return false;
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out _);
            return b != null && b.Items.Count > 0;
        }
    }

    internal bool IsRecentlyDispatched(string sessionKey, string? nativeId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) && string.IsNullOrWhiteSpace(nativeId)) return false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out _);
            if (b == null) return false;
            if (b.DispatchInFlight) return true;
            return b.LastDispatchedAtMs > 0 &&
                   !b.SawRunningAfterDispatch &&
                   now - b.LastDispatchedAtMs < RecentDispatchWindowMs;
        }
    }

    internal void MarkExternalDispatch(string sessionKey, string? nativeId, string turn, long sessionTime)
    {
        if (string.IsNullOrWhiteSpace(sessionKey)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            var b = GetOrCreateLocked(sessionKey, nativeId);
            b.LastDispatchedAtMs = now;
            b.LastDispatchedTurn = turn ?? "";
            b.LastDispatchedSessionTime = sessionTime;
            b.SawRunningAfterDispatch = false;
        }
    }

    internal SessionQueuedMessage[] GetItems(string sessionKey, string? nativeId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) && string.IsNullOrWhiteSpace(nativeId)) return [];
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out _);
            if (b == null || b.Items.Count == 0)
                return [];
            var res = new SessionQueuedMessage[b.Items.Count];
            for (int i = 0; i < b.Items.Count; i++)
            {
                var it = b.Items[i];
                string st = it.State == "sending"
                    ? "sending"
                    : it.State == "returned"
                        ? "returned"
                        : b.Paused
                            ? "paused"
                            : it.State;
                string reason = !string.IsNullOrEmpty(it.Reason)
                    ? it.Reason
                    : (st == "paused" ? b.PauseReason : "");
                res[i] = new SessionQueuedMessage(
                    it.Id,
                    it.DisplayText,
                    st,
                    it.Mode,
                    it.Timestamp,
                    it.ImageCount,
                    reason,
                    "",
                    Managed: true);
            }
            return res;
        }
    }

    internal SessionQueuedMessage Enqueue(string sessionKey, string rawText, string? nativeId = null)
    {
        string clean = SessionActivityReader.CleanQueuedDisplayText(rawText, out int imgCount);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string id = $"mq-{now}-{Interlocked.Increment(ref seq)}";
        ManagedItem item;
        string notifyKey;
        lock (gate)
        {
            var b = GetOrCreateLocked(sessionKey, nativeId);
            notifyKey = sessionKey;
            item = new ManagedItem
            {
                Id = id,
                RawText = rawText ?? "",
                DisplayText = clean,
                ImageCount = imgCount,
                Timestamp = now,
                State = b.Paused ? "paused" : "waiting",
                Mode = "queue",
                Reason = b.Paused ? b.PauseReason : ""
            };
            b.Items.Add(item);
            SavePersistedLocked();
        }
        Changed?.Invoke(notifyKey);
        return new SessionQueuedMessage(
            item.Id, item.DisplayText, item.State, item.Mode, item.Timestamp, item.ImageCount, item.Reason, "", Managed: true);
    }

    internal (bool Ok, string Message) Edit(string sessionKey, string itemId, string newText, string? nativeId = null)
    {
        string trimmed = (newText ?? "").Trim();
        if (trimmed.Length == 0) return (false, "消息内容不能为空");
        bool updated = false;
        string notifyKey = sessionKey;
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out notifyKey);
            if (b != null)
            {
                var found = b.Items.FirstOrDefault(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                if (found != null && found.State != "sending")
                {
                    // Preserve any attachment prefix lines (@path or markdown image links) from the original raw payload.
                    string preservedPrefix = ExtractLeadingAttachmentLines(found.RawText);
                    string nextRaw = preservedPrefix.Length > 0 ? $"{preservedPrefix}\n{trimmed}" : trimmed;
                    found.RawText = nextRaw;
                    found.DisplayText = SessionActivityReader.CleanQueuedDisplayText(nextRaw, out int imgCount);
                    found.ImageCount = imgCount;
                    if (found.State == "returned")
                    {
                        found.State = b.Paused ? "paused" : "waiting";
                        found.Reason = b.Paused ? b.PauseReason : "";
                    }
                    updated = true;
                    SavePersistedLocked();
                }
            }
        }
        if (updated) Changed?.Invoke(notifyKey);
        return updated ? (true, "已更新排队消息") : (false, "该排队消息已发送或不存在");
    }

    internal (bool Ok, string Message) Delete(string sessionKey, string itemId, string? nativeId = null)
    {
        bool removed = false;
        string notifyKey = sessionKey;
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out notifyKey);
            if (b != null)
            {
                int idx = b.Items.FindIndex(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                if (idx >= 0 && b.Items[idx].State != "sending")
                {
                    b.Items.RemoveAt(idx);
                    if (b.Items.Count == 0)
                    {
                        b.Paused = false;
                        b.PauseReason = "";
                    }
                    removed = true;
                    SavePersistedLocked();
                }
            }
        }
        if (removed) Changed?.Invoke(notifyKey);
        return removed ? (true, "已取消该排队消息") : (false, "该排队消息已发送或不存在");
    }

    internal (bool Ok, string Message) Reorder(string sessionKey, IReadOnlyList<string> orderedIds, string? nativeId = null)
    {
        if (orderedIds.Count == 0) return (false, "排序列表为空");
        bool changed = false;
        string notifyKey = sessionKey;
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out notifyKey);
            if (b != null && b.Items.Count >= 2)
            {
                var byId = b.Items.ToDictionary(x => x.Id, StringComparer.Ordinal);
                var next = new List<ManagedItem>(b.Items.Count);
                var added = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in orderedIds)
                {
                    if (byId.TryGetValue(id, out var it) && added.Add(id))
                        next.Add(it);
                }
                foreach (var it in b.Items)
                {
                    if (added.Add(it.Id))
                        next.Add(it);
                }
                for (int i = 0; i < b.Items.Count; i++)
                {
                    if (!ReferenceEquals(b.Items[i], next[i])) { changed = true; break; }
                }
                if (changed)
                {
                    b.Items.Clear();
                    b.Items.AddRange(next);
                    SavePersistedLocked();
                }
            }
        }
        if (changed) Changed?.Invoke(notifyKey);
        return (true, "已调整排队顺序");
    }

    internal (bool Ok, string Message) ClearAll(string sessionKey, string? nativeId = null)
    {
        int removed = 0;
        string notifyKey = sessionKey;
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out notifyKey);
            if (b != null)
            {
                removed = b.Items.RemoveAll(x => x.State != "sending");
                if (b.Items.Count == 0)
                {
                    b.Paused = false;
                    b.PauseReason = "";
                }
                if (removed > 0) SavePersistedLocked();
            }
        }
        if (removed > 0) Changed?.Invoke(notifyKey);
        return removed > 0 ? (true, $"已清空 {removed} 条排队消息") : (true, "当前没有可清空的排队消息");
    }

    internal (bool Ok, string Message) Resume(string sessionKey, string? nativeId = null)
    {
        bool resumed = false;
        string notifyKey = sessionKey;
        lock (gate)
        {
            var b = FindBucketLocked(sessionKey, nativeId, out notifyKey);
            if (b != null && b.Items.Count > 0)
            {
                b.Paused = false;
                b.PauseReason = "";
                b.LastDispatchedAtMs = 0;
                foreach (var it in b.Items)
                {
                    if (it.State is "paused" or "returned")
                    {
                        it.State = "waiting";
                        it.Reason = "";
                    }
                }
                resumed = true;
                SavePersistedLocked();
            }
        }
        if (resumed) Changed?.Invoke(notifyKey);
        return resumed ? (true, "已恢复排队发送") : (false, "当前没有等待中的排队消息");
    }

    internal async Task<(bool Ok, string Message)> SendItemNowAsync(
        Session session,
        string itemId,
        SessionQueueDispatchAsync dispatchFn,
        CancellationToken ct)
    {
        ManagedItem? target = null;
        string actualKey;
        lock (gate)
        {
            var b = FindBucketLocked(session.Key, session.NativeId, out actualKey);
            if (b == null) return (false, "未找到该排队消息");
            target = b.Items.FirstOrDefault(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
            if (target == null) return (false, "该排队消息已发送或不存在");
            if (target.State == "sending") return (false, "该消息正在发送中");
            target.State = "sending";
            target.Reason = "";
        }
        Changed?.Invoke(actualKey);

        bool steerNow = session.State == Session.Running &&
                        string.Equals(session.Source, "Orca", StringComparison.OrdinalIgnoreCase);
        (bool ok, string msg) = await dispatchFn(session, target.RawText, steerNow, ct);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (gate)
        {
            var b = FindBucketLocked(session.Key, session.NativeId, out actualKey);
            if (b != null)
            {
                if (ok)
                {
                    b.Items.RemoveAll(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                    b.LastDispatchedAtMs = now;
                    b.LastDispatchedTurn = session.Turn;
                    b.LastDispatchedSessionTime = session.Time;
                    b.SawRunningAfterDispatch = session.State == Session.Running;
                    if (b.Items.Count == 0)
                    {
                        b.Paused = false;
                        b.PauseReason = "";
                    }
                }
                else
                {
                    var still = b.Items.FirstOrDefault(x => string.Equals(x.Id, itemId, StringComparison.Ordinal));
                    if (still != null)
                    {
                        still.State = "returned";
                        still.Reason = SessionActivityReader.SanitizeOneLine(msg, 160);
                    }
                }
                SavePersistedLocked();
            }
        }
        Changed?.Invoke(actualKey);
        return ok
            ? (true, "已立即发送")
            : (false, string.IsNullOrWhiteSpace(msg) ? "立即发送失败" : msg);
    }

    internal async Task<(bool Ok, string Message)> SendAllNowAsync(
        Session session,
        SessionQueueDispatchAsync dispatchFn,
        CancellationToken ct)
    {
        List<ManagedItem> batch;
        string actualKey;
        lock (gate)
        {
            var b = FindBucketLocked(session.Key, session.NativeId, out actualKey);
            if (b == null || b.Items.Count == 0)
                return (false, "当前没有可发送的排队消息");
            batch = b.Items.Where(x => x.State != "sending").ToList();
            if (batch.Count == 0) return (false, "排队消息正在发送中");
            foreach (var it in batch)
            {
                it.State = "sending";
                it.Reason = "";
            }
        }
        Changed?.Invoke(actualKey);

        string merged = batch.Count == 1
            ? batch[0].RawText
            : string.Join("\n\n", batch.Select(x => x.RawText.Trim()).Where(s => s.Length > 0));
        bool steerNow = session.State == Session.Running &&
                        string.Equals(session.Source, "Orca", StringComparison.OrdinalIgnoreCase);

        (bool ok, string msg) = await dispatchFn(session, merged, steerNow, ct);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var batchIds = new HashSet<string>(batch.Select(x => x.Id), StringComparer.Ordinal);

        lock (gate)
        {
            var b = FindBucketLocked(session.Key, session.NativeId, out actualKey);
            if (b != null)
            {
                if (ok)
                {
                    b.Items.RemoveAll(x => batchIds.Contains(x.Id));
                    b.LastDispatchedAtMs = now;
                    b.LastDispatchedTurn = session.Turn;
                    b.LastDispatchedSessionTime = session.Time;
                    b.SawRunningAfterDispatch = session.State == Session.Running;
                    if (b.Items.Count == 0)
                    {
                        b.Paused = false;
                        b.PauseReason = "";
                    }
                }
                else
                {
                    string cleanErr = SessionActivityReader.SanitizeOneLine(msg, 160);
                    foreach (var it in b.Items)
                    {
                        if (!batchIds.Contains(it.Id)) continue;
                        it.State = "returned";
                        it.Reason = cleanErr;
                    }
                }
                SavePersistedLocked();
            }
        }
        Changed?.Invoke(actualKey);
        return ok
            ? (true, batch.Count == 1 ? "已立即发送" : $"已合并发送全部 {batch.Count} 条排队消息")
            : (false, string.IsNullOrWhiteSpace(msg) ? "全部发送失败" : msg);
    }

    internal void ObserveSessions(
        Session[] rows,
        SessionQueueDispatchAsync dispatchFn,
        CancellationToken ct,
        Func<Session, bool>? hasNativeQueued = null)
    {
        if (rows.Length == 0) return;
        List<(Session Session, ManagedItem Item, string BucketKey)> toDispatch = [];
        List<string> changedKeys = [];
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (gate)
        {
            if (buckets.Count == 0) return;
            var byKey = new Dictionary<string, Session>(rows.Length, StringComparer.Ordinal);
            var byAlias = new Dictionary<string, Session>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                byKey[r.Key] = r;
                string alias = BuildAlias(r.NativeId);
                if (alias.Length > 0) byAlias[alias] = r;
            }

            // Migrate any bucket stored under an initial orca/<nativeId> key to the resolved provider key (e.g. codex/<threadId>)
            bool migrated = false;
            foreach (var r in rows)
            {
                string alias = BuildAlias(r.NativeId);
                if (alias.Length == 0 || string.Equals(alias, r.Key, StringComparison.Ordinal)) continue;
                if (buckets.TryGetValue(alias, out var aliasBucket))
                {
                    buckets.Remove(alias);
                    if (buckets.TryGetValue(r.Key, out var targetBucket))
                    {
                        targetBucket.NativeAlias = alias;
                        if (aliasBucket.Items.Count > 0)
                            targetBucket.Items.InsertRange(0, aliasBucket.Items);
                        if (aliasBucket.LastDispatchedAtMs > targetBucket.LastDispatchedAtMs)
                        {
                            targetBucket.LastDispatchedAtMs = aliasBucket.LastDispatchedAtMs;
                            targetBucket.LastDispatchedTurn = aliasBucket.LastDispatchedTurn;
                            targetBucket.LastDispatchedSessionTime = aliasBucket.LastDispatchedSessionTime;
                            targetBucket.SawRunningAfterDispatch = aliasBucket.SawRunningAfterDispatch;
                        }
                    }
                    else
                    {
                        aliasBucket.NativeAlias = alias;
                        buckets[r.Key] = aliasBucket;
                    }
                    migrated = true;
                    changedKeys.Add(r.Key);
                }
            }
            if (migrated) SavePersistedLocked();

            foreach (var (key, b) in buckets)
            {
                if (!byKey.TryGetValue(key, out var s))
                {
                    if (b.NativeAlias.Length == 0 || !byAlias.TryGetValue(b.NativeAlias, out s))
                        continue;
                }

                if (s.State == Session.Running)
                {
                    b.SawRunningAfterDispatch = true;
                    continue;
                }
                if (s.State == Session.Waiting)
                {
                    b.SawRunningAfterDispatch = true;
                    // Never auto-dispatch follow-ups while the AI is waiting on a confirmation prompt.
                    continue;
                }

                // Clear recent-dispatch guard once a fast turn has clearly advanced & settled.
                if (b.LastDispatchedAtMs > 0 && !b.SawRunningAfterDispatch &&
                    ((!string.IsNullOrEmpty(s.Turn) && !string.Equals(s.Turn, b.LastDispatchedTurn, StringComparison.Ordinal)) ||
                     (b.LastDispatchedSessionTime > 0 && s.Time > b.LastDispatchedSessionTime)))
                {
                    b.SawRunningAfterDispatch = true;
                }

                if (b.Items.Count == 0) continue;
                if (!s.CanReply) continue;

                if (s.State is Session.Stopped or Session.Failed)
                {
                    if (!b.Paused && (b.SawRunningAfterDispatch || b.LastDispatchedAtMs > 0))
                    {
                        b.Paused = true;
                        b.PauseReason = s.State == Session.Failed
                            ? "上轮执行失败，点击恢复或发送"
                            : "会话已中断，点击恢复或发送";
                        foreach (var it in b.Items)
                        {
                            if (it.State == "waiting")
                            {
                                it.State = "paused";
                                it.Reason = b.PauseReason;
                            }
                        }
                        SavePersistedLocked();
                        changedKeys.Add(key);
                    }
                    continue;
                }

                // Session is settled / idle (Complete, Ended, Idle)
                if (b.Paused || b.DispatchInFlight) continue;
                if (hasNativeQueued != null && hasNativeQueued(s)) continue;

                bool readyForNext;
                if (b.LastDispatchedAtMs == 0)
                {
                    readyForNext = true;
                }
                else if (b.SawRunningAfterDispatch)
                {
                    // Confirmed the previously dispatched turn ran and has now settled.
                    readyForNext = now - b.LastDispatchedAtMs >= 1_200;
                }
                else
                {
                    // Never blindly dump remaining items on a wall-clock timeout before seeing the previous turn run.
                    // Only treat a fast turn as finished if a genuinely new turn completed AFTER our dispatch timestamp.
                    bool turnChanged = !string.IsNullOrEmpty(s.Turn) &&
                                       !string.Equals(s.Turn, b.LastDispatchedTurn, StringComparison.Ordinal);
                    bool completedAfterDispatch = s.State == Session.Complete &&
                                                  s.Time > b.LastDispatchedAtMs + 1_500 &&
                                                  s.Time > b.LastDispatchedSessionTime;
                    readyForNext = turnChanged && completedAfterDispatch && (now - b.LastDispatchedAtMs >= 3_500);
                }
                if (!readyForNext) continue;

                var head = b.Items.FirstOrDefault(x => x.State == "waiting");
                if (head == null) continue;

                head.State = "sending";
                head.Reason = "";
                b.DispatchInFlight = true;
                toDispatch.Add((s, head, key));
                changedKeys.Add(key);
            }
        }

        foreach (var k in changedKeys) Changed?.Invoke(k);

        foreach (var (session, item, bucketKey) in toDispatch)
        {
            _ = Task.Run(async () =>
            {
                bool ok = false;
                string err = "";
                try
                {
                    (ok, err) = await dispatchFn(session, item.RawText, false, ct);
                }
                catch (Exception ex)
                {
                    ok = false;
                    err = ex.Message;
                }

                long doneMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string notifyKey = bucketKey;
                lock (gate)
                {
                    var b = FindBucketLocked(session.Key, session.NativeId, out notifyKey);
                    if (b == null && buckets.TryGetValue(bucketKey, out var fallback))
                    {
                        b = fallback;
                        notifyKey = bucketKey;
                    }
                    if (b != null)
                    {
                        b.DispatchInFlight = false;
                        if (ok)
                        {
                            b.Items.RemoveAll(x => string.Equals(x.Id, item.Id, StringComparison.Ordinal));
                            b.LastDispatchedAtMs = doneMs;
                            b.LastDispatchedTurn = session.Turn;
                            b.LastDispatchedSessionTime = session.Time;
                            b.SawRunningAfterDispatch = false;
                            if (b.Items.Count == 0)
                            {
                                b.Paused = false;
                                b.PauseReason = "";
                            }
                        }
                        else
                        {
                            string cleanErr = SessionActivityReader.SanitizeOneLine(err, 160);
                            var still = b.Items.FirstOrDefault(x => string.Equals(x.Id, item.Id, StringComparison.Ordinal));
                            if (still != null)
                            {
                                still.State = "returned";
                                still.Reason = cleanErr;
                            }
                            b.Paused = true;
                            b.PauseReason = string.IsNullOrWhiteSpace(cleanErr) ? "发送失败，已暂停排队" : cleanErr;
                        }
                        SavePersistedLocked();
                    }
                }
                Changed?.Invoke(notifyKey);
            }, ct);
        }
    }

    void LoadPersisted()
    {
        try
        {
            string? json = DeskHubDb.Default.GetKvJson(StorageKvKey);
            if (string.IsNullOrWhiteSpace(json)) return;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            lock (gate)
            {
                foreach (var bEl in doc.RootElement.EnumerateArray())
                {
                    if (bEl.ValueKind != JsonValueKind.Object) continue;
                    string key = bEl.TryGetProperty("key", out var kEl) ? (kEl.GetString() ?? "").Trim() : "";
                    if (key.Length == 0) continue;
                    string alias = bEl.TryGetProperty("alias", out var aEl) ? (aEl.GetString() ?? "").Trim() : "";
                    bool paused = bEl.TryGetProperty("paused", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                    string pauseReason = bEl.TryGetProperty("pauseReason", out var prEl) ? (prEl.GetString() ?? "") : "";
                    if (!bEl.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array) continue;

                    var b = new Bucket { NativeAlias = alias, Paused = paused, PauseReason = pauseReason };
                    foreach (var itEl in itemsEl.EnumerateArray())
                    {
                        if (itEl.ValueKind != JsonValueKind.Object) continue;
                        string id = itEl.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "").Trim() : "";
                        string raw = itEl.TryGetProperty("raw", out var rEl) ? (rEl.GetString() ?? "") : "";
                        string st = itEl.TryGetProperty("state", out var sEl) ? (sEl.GetString() ?? "waiting") : "waiting";
                        string mode = itEl.TryGetProperty("mode", out var mEl) ? (mEl.GetString() ?? "queue") : "queue";
                        string reason = itEl.TryGetProperty("reason", out var reEl) ? (reEl.GetString() ?? "") : "";
                        long ts = itEl.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var tsv) ? tsv : 0;
                        if (id.Length == 0 || string.IsNullOrWhiteSpace(raw)) continue;
                        if (st == "sending")
                        {
                            st = "paused";
                            b.Paused = true;
                            if (string.IsNullOrEmpty(reason)) reason = "电脑端已重启，点击恢复或发送";
                            if (string.IsNullOrEmpty(b.PauseReason)) b.PauseReason = reason;
                        }
                        string display = SessionActivityReader.CleanQueuedDisplayText(raw, out int imgCount);
                        b.Items.Add(new ManagedItem
                        {
                            Id = id,
                            RawText = raw,
                            DisplayText = display,
                            ImageCount = imgCount,
                            Timestamp = ts,
                            State = st,
                            Mode = mode,
                            Reason = reason,
                        });
                    }
                    if (b.Items.Count > 0) buckets[key] = b;
                }
            }
        }
        catch { }
    }

    void SavePersistedLocked()
    {
        if (!persist) return;
        try
        {
            using var ms = new MemoryStream(1024);
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var (key, b) in buckets)
                {
                    if (b.Items.Count == 0) continue;
                    w.WriteStartObject();
                    w.WriteString("key", key);
                    if (b.NativeAlias.Length > 0) w.WriteString("alias", b.NativeAlias);
                    w.WriteBoolean("paused", b.Paused);
                    if (b.PauseReason.Length > 0) w.WriteString("pauseReason", b.PauseReason);
                    w.WritePropertyName("items");
                    w.WriteStartArray();
                    foreach (var it in b.Items)
                    {
                        w.WriteStartObject();
                        w.WriteString("id", it.Id);
                        w.WriteString("raw", it.RawText);
                        w.WriteString("state", it.State);
                        w.WriteString("mode", it.Mode);
                        w.WriteNumber("ts", it.Timestamp);
                        if (it.Reason.Length > 0) w.WriteString("reason", it.Reason);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            DeskHubDb.Default.SetKvJson(StorageKvKey, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
        }
        catch { }
    }

    static string ExtractLeadingAttachmentLines(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var prefix = new List<string>();
        foreach (var line in lines)
        {
            string t = line.Trim();
            bool isAttach =
                (t.StartsWith('@') && t.Length > 3 &&
                 ((t.Length >= 4 && char.IsLetter(t[1]) && t[2] == ':' && (t[3] == '\\' || t[3] == '/')) || t[1] == '/')) ||
                (t.StartsWith("![", StringComparison.Ordinal) && t.Contains("](file://", StringComparison.OrdinalIgnoreCase));
            if (isAttach) prefix.Add(line);
            else break;
        }
        return prefix.Count > 0 ? string.Join("\n", prefix) : "";
    }
}
