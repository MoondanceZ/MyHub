using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskHub.Scheduling;
using ZstdSharp;

namespace DeskHub.Sessions;

internal sealed record SessionPromptOption(
    string Id,
    string Label,
    string Description = "",
    bool Recommended = false,
    string Intent = ""); // "" | "allow_once" | "allow_always" | "reject_once"

internal sealed record SessionPromptQuestion(
    string Id,
    string Header,
    string Question,
    bool MultiSelect,
    bool AllowOther,
    bool Skippable,
    SessionPromptOption[] Options,
    string[] SelectedOptionIds,
    string SelectedOther = "");

internal sealed record SessionInteractivePrompt(
    string PromptKind, // "question" | "approval"
    string ItemId,
    int Revision,
    bool Resolved,
    string Title,
    string Description,
    SessionPromptQuestion[] Questions);

internal sealed record SessionActivityEntry(
    string Kind,      // user | message | question | command | edit | tool
    string Title,
    string Detail,
    string Output,
    string Status,    // running | waiting | done | failed
    long Timestamp,
    SessionInteractivePrompt? Prompt = null);

internal sealed record SessionFileDiff(
    string FileName,
    string Path,
    int Added,
    int Removed,
    string DiffText);

internal sealed record SessionQueuedMessage(
    string Id,
    string Text,
    string State,       // waiting | paused | returned | sending
    string Mode,        // queue | steer
    long Timestamp,
    int ImageCount = 0,
    string Reason = "",
    string TargetAgent = "",
    bool Managed = false);

internal sealed record SessionActivitySnapshot(
    string Key,
    string Source,
    bool CanReply,
    string ReplyHint,
    SessionActivityEntry[] Items,
    SessionFileDiff[] Files,
    bool ReadOk = true,
    bool HasMore = false,
    string[]? Suggestions = null,
    SessionQueuedMessage[]? Queued = null);

internal static class SessionActivityReader
{
    internal static string FormatToolSummary(string? toolName, string? detail)
    {
        string name = (toolName ?? "").Trim();
        string lower = name.ToLowerInvariant();
        string action = lower switch
        {
            "execute" or "run_command" or "shell" or "shell_command" or "exec_command" or "bash" or "terminal" or "pwsh" or "powershell" => "执行命令",
            "edit_file" or "write_file" or "apply_patch" or "replace_file_content" or "multi_replace_file_content" or "write_to_file" or "edit" or "write" => "编辑文件",
            "read_file" or "view_file" or "read" => "读取文件",
            "grep_search" or "find_by_name" or "search" or "glob" or "grep" or "list_dir" => "检索代码",
            "search_web" or "read_url_content" => "联网检索",
            "ask_question" or "ask_user_question" or "request_user_input" or "request_user_input_async" => "等待确认",
            "update_steps" or "todo_write" => "更新进度",
            "invoke_subagent" or "subagent" => "调度子代理",
            "automation_run" => "定时巡检触发",
            "automation_update" => "更新定时巡检",
            _ when name.Length > 0 => name,
            _ => "工具调用"
        };
        string cleanDetail = SanitizeOneLine(detail, 110);
        return cleanDetail.Length > 0 ? $"{action} · {cleanDetail}" : action;
    }

    internal static string ClassifyToolKind(string? toolName)
    {
        string lower = (toolName ?? "").Trim().ToLowerInvariant();
        return lower switch
        {
            "execute" or "run_command" or "shell" or "shell_command" or "exec_command" or "bash" or "terminal" or "pwsh" or "powershell" => "command",
            "edit_file" or "write_file" or "apply_patch" or "replace_file_content" or "multi_replace_file_content" or "write_to_file" or "edit" or "write" => "edit",
            "ask_question" or "ask_user_question" or "request_user_input" or "request_user_input_async" => "question",
            _ => "tool"
        };
    }

    internal static string ExtractToolDetail(string? toolName, JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.String)
        {
            string raw = args.GetString() ?? "";
            string trimmed = raw.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    return ExtractToolDetail(toolName, doc.RootElement);
                }
                catch { }
            }
            return SanitizeMultiline(trimmed, 360);
        }
        if (args.ValueKind != JsonValueKind.Object) return "";

        string[] priorityKeys =
        [
            "command", "CommandLine", "cmd", "script",
            "path", "Path", "file_path", "TargetFile", "AbsolutePath", "filePath",
            "query", "Query", "pattern", "Pattern", "url", "Url",
            "toolSummary", "Description", "question"
        ];
        foreach (var k in priorityKeys)
        {
            if (TryGetString(args, k, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                if (k is "path" or "Path" or "file_path" or "TargetFile" or "AbsolutePath" or "filePath")
                    return ShortPath(val);
                return SanitizeMultiline(val, 360);
            }
        }
        if (args.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var st in steps.EnumerateArray())
            {
                if (TryGetString(st, "status", out var stState) && stState == "in_progress" &&
                    TryGetString(st, "title", out var stTitle) && !string.IsNullOrWhiteSpace(stTitle))
                    return SanitizeOneLine(stTitle, 140);
            }
            return $"共 {steps.GetArrayLength()} 个步骤";
        }
        if (args.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array && qs.GetArrayLength() > 0)
        {
            var first = qs[0];
            if ((TryGetString(first, "question", out var qText) && !string.IsNullOrWhiteSpace(qText)) ||
                (TryGetString(first, "title", out qText) && !string.IsNullOrWhiteSpace(qText)) ||
                (TryGetString(first, "prompt", out qText) && !string.IsNullOrWhiteSpace(qText)))
                return SanitizeOneLine(qText, 160);
        }
        return "";
    }

    internal static string ShortPath(string path)
    {
        string p = path.Trim().TrimStart('/');
        int slash = Math.Max(p.LastIndexOf('/'), p.LastIndexOf('\\'));
        if (slash <= 0) return p;
        int prev = Math.Max(p.LastIndexOf('/', slash - 1), p.LastIndexOf('\\', slash - 1));
        return prev >= 0 ? p[(prev + 1)..] : p[(slash + 1)..];
    }

    internal static string SanitizeOneLine(string? raw, int maxLen = 120)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string clean = DefaultScheduleActionRuntime.RedactSecrets(raw)
            .Replace("\r", " ")
            .Replace("\n", " ")
            .Trim();
        while (clean.Contains("  ", StringComparison.Ordinal))
            clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        return clean.Length > maxLen ? clean[..maxLen] + "…" : clean;
    }

    internal static string SanitizeMultiline(string? raw, int maxLen = 500)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string clean = DefaultScheduleActionRuntime.CleanConsoleChunk(raw).Trim();
        return clean.Length > maxLen ? clean[..maxLen] + "…" : clean;
    }

    internal static string SummarizeOrcaPayload(string kind, string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return "";
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object) return "";
            switch (kind)
            {
                case "tool-call":
                {
                    TryGetString(body, "name", out var name);
                    string detail = body.TryGetProperty("input", out var input) ? ExtractToolDetail(name, input) : "";
                    return FormatToolSummary(name, detail);
                }
                case "diff":
                {
                    if (TryGetString(body, "path", out var p) && !string.IsNullOrWhiteSpace(p))
                        return "修改文件 · " + ShortPath(p);
                    return "修改文件";
                }
                case "question":
                {
                    if (TryGetString(body, "question", out var q) && !string.IsNullOrWhiteSpace(q))
                        return "等待确认 · " + SanitizeOneLine(q, 90);
                    if (body.TryGetProperty("questions", out var qs) && qs.ValueKind == JsonValueKind.Array && qs.GetArrayLength() > 0 &&
                        TryGetString(qs[0], "question", out var q0) && !string.IsNullOrWhiteSpace(q0))
                        return "等待确认 · " + SanitizeOneLine(q0, 90);
                    return "等待你的确认";
                }
                case "approval":
                    return "等待执行权限确认";
                default:
                    return "";
            }
        }
        catch { return ""; }
    }

    internal static string NormalizeFilter(string? filter) =>
        string.Equals(filter, "chat", StringComparison.OrdinalIgnoreCase) ? "chat"
        : string.Equals(filter, "tools", StringComparison.OrdinalIgnoreCase) ? "tools"
        : "all";

    internal static bool MatchesFilter(string itemKind, string filter) => filter switch
    {
        "chat" => itemKind is "user" or "message" or "question",
        "tools" => itemKind is "command" or "tool" or "edit",
        _ => true,
    };

    internal static SessionActivitySnapshot ReadSnapshot(Session session, SessionSources sources, int limit = 40, string filter = "all")
    {
        string normFilter = NormalizeFilter(filter);
        bool canReply = session.CanReply;
        string replyHint = session.Source switch
        {
            "Orca" when canReply => "支持计划模式确认或直接发送回复（官方 Orca CLI）；原生选择弹窗请切远程桌面。",
            "Codex" when canReply => "支持排队发送计划确认或继续指令（官方 Codex CLI）；终端审批弹窗请切远程桌面。",
            "Antigravity" when canReply => "支持向此独立 Antigravity 会话发送消息（官方 agy CLI）；审批弹窗请切远程桌面。",
            _ => "当前独立工具暂无官方外部回复接口，可浏览完整上下文；如需确认操作请切远程桌面。"
        };

        List<SessionFileDiff> files = [];
        bool readOk = true;
        bool hasMore = false;
        List<SessionActivityEntry> items = session.Source switch
        {
            "Orca" => ReadOrcaWithLiveOverlay(session, sources, limit, normFilter, files, out readOk, out hasMore),
            "Codex" => ReadCodexEntries(sources.ResolveCodexRolloutPath(session.Key), limit, normFilter, files, out hasMore),
            "Antigravity" => ReadAntigravityEntries(sources, session.Key, limit, normFilter, files, out hasMore),
            "WorkBuddy" => ReadWorkBuddyEntries(sources, session.Key, limit, normFilter, files, out hasMore),
            "DeepSeek Harness" => ReadDeepSeekEntries(sources, session.Key, limit, normFilter, files, out hasMore),
            _ => []
        };

        var itemsArr = items.ToArray();
        var filesArr = files.ToArray();
        var queuedArr = ReadQueuedMessages(session, sources, itemsArr);
        var suggestions = canReply && limit > 1
            ? SessionPromptPredictor.TryGetCached(session, itemsArr, filesArr)
            : [];

        return new SessionActivitySnapshot(
            session.Key,
            session.Source,
            canReply,
            replyHint,
            itemsArr,
            filesArr,
            readOk,
            hasMore,
            suggestions,
            queuedArr);
    }

    sealed class TrackedPendingReply
    {
        public required string Id { get; init; }
        public required string SessionKey { get; init; }
        public required string RawText { get; init; }
        public required string CleanText { get; init; }
        public required string Mode { get; init; }
        public required long Timestamp { get; init; }
        public required int ImageCount { get; init; }
        public long ExpiresAtMs;
        public string State = "waiting"; // waiting | sending | returned
        public string Reason = "";
        public bool ProcessBacked;
    }

    static readonly object PendingQueueLock = new();
    static readonly List<TrackedPendingReply> PendingReplies = [];
    static readonly List<(string SessionKey, string CompareKey, long Timestamp)> ImmediateCodexDispatches = [];
    static int PendingReplySeq;

    internal static void TrackImmediateCodexDispatch(string sessionKey, string rawText)
    {
        if (string.IsNullOrWhiteSpace(sessionKey) || string.IsNullOrWhiteSpace(rawText)) return;
        string clean = CleanQueuedDisplayText(rawText, out _);
        string cmp = NormalizeQueueCompareKey(clean);
        if (cmp.Length == 0) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (PendingQueueLock)
        {
            ImmediateCodexDispatches.RemoveAll(x => now - x.Timestamp > 5_000);
            ImmediateCodexDispatches.Add((sessionKey, cmp, now));
        }
    }

    static bool IsTransientImmediateCodexDispatch(string sessionKey, string cleanText, long now)
    {
        string cmp = NormalizeQueueCompareKey(cleanText);
        if (cmp.Length == 0) return false;
        lock (PendingQueueLock)
        {
            ImmediateCodexDispatches.RemoveAll(x => now - x.Timestamp > 5_000);
            return ImmediateCodexDispatches.Any(x =>
                string.Equals(x.SessionKey, sessionKey, StringComparison.Ordinal) &&
                string.Equals(x.CompareKey, cmp, StringComparison.Ordinal) &&
                now - x.Timestamp <= 4_500);
        }
    }

    internal static string TrackPendingReply(string sessionKey, string rawText, bool steerNow, bool processBacked = false)
    {
        string clean = CleanQueuedDisplayText(rawText, out int imgCount);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string id = $"pending-{now}-{Interlocked.Increment(ref PendingReplySeq)}";
        var item = new TrackedPendingReply
        {
            Id = id,
            SessionKey = sessionKey,
            RawText = rawText ?? "",
            CleanText = clean,
            Mode = steerNow ? "steer" : "queue",
            Timestamp = now,
            ImageCount = imgCount,
            ExpiresAtMs = now + (processBacked ? 5 * 60_000L : 12_000L),
            State = "waiting",
            ProcessBacked = processBacked
        };
        lock (PendingQueueLock)
        {
            PruneExpiredPendingLocked(now);
            PendingReplies.Add(item);
            if (PendingReplies.Count > 64) PendingReplies.RemoveAt(0);
        }
        return id;
    }

    internal static void CompletePendingReply(string id, bool ok, string? errorReason = null)
    {
        if (string.IsNullOrEmpty(id)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (PendingQueueLock)
        {
            var found = PendingReplies.FirstOrDefault(x => x.Id == id);
            if (found == null) return;
            if (ok)
            {
                // Keep briefly so native DB/transcript has time to flush before disappearing.
                found.ExpiresAtMs = Math.Min(found.ExpiresAtMs, now + 3_500L);
            }
            else
            {
                found.State = "returned";
                found.Reason = SanitizeOneLine(errorReason, 160);
                found.ExpiresAtMs = now + 45_000L;
            }
        }
    }

    internal static void ClearPendingRepliesForTest()
    {
        lock (PendingQueueLock) PendingReplies.Clear();
    }

    static void PruneExpiredPendingLocked(long nowMs)
    {
        PendingReplies.RemoveAll(x => x.ExpiresAtMs <= nowMs);
    }

    static string NormalizeQueueCompareKey(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool prevWs = false;
        foreach (char ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevWs) { sb.Append(' '); prevWs = true; }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevWs = false;
            }
            if (sb.Length >= 240) break;
        }
        return sb.ToString();
    }

    static readonly Regex MarkdownImageLinkRegex =
        new(@"!\[[^\]]*\]\((?:file://|/)(?:[^()\r\n]|\([^()\r\n]*\))+\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static string CleanQueuedDisplayText(string? raw, out int imageCount)
    {
        imageCount = 0;
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();

        // Count Codex Desktop "# Files mentioned by the user:" wrapper attachments and extract request body.
        if (s.StartsWith("# Files mentioned by the user:", StringComparison.Ordinal))
        {
            int reqIdx = s.IndexOf("## My request:", StringComparison.Ordinal);
            string header = reqIdx >= 0 ? s[..reqIdx] : s;
            imageCount += CodexMentionedFileRegex.Matches(header).Count;
            s = reqIdx >= 0 ? s[(reqIdx + "## My request:".Length)..].Trim() : "";
        }

        // Count native Codex <image ...> tags
        var imgTags = CodexImageTagRegex.Matches(s);
        if (imgTags.Count > 0)
        {
            imageCount += imgTags.Count;
            s = CodexImageTagRegex.Replace(s, "").Trim();
        }

        // Count markdown local file image links (e.g. ![scaled.jpg](file:///...))
        var mdImgs = MarkdownImageLinkRegex.Matches(s);
        if (mdImgs.Count > 0)
        {
            imageCount += mdImgs.Count;
            s = MarkdownImageLinkRegex.Replace(s, "").Trim();
        }

        // Strip leading @C:\... or @/... attachment lines and count them
        var lines = s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            string t = line.Trim();
            if (t.StartsWith('@') && t.Length > 3)
            {
                string p = t[1..].Trim().Trim('"');
                bool isLocalPath = (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/'))
                    || p.StartsWith('/');
                if (isLocalPath)
                {
                    imageCount++;
                    continue;
                }
            }
            kept.Add(line);
        }
        string cleaned = string.Join("\n", kept).Trim();
        cleaned = Regex.Replace(cleaned, @"^\[Image #\d+\]\s*", "").Trim();
        return SanitizeMultiline(cleaned, 1200);
    }

    static bool IsQueuedStatus(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "queued" or "pending" or "waiting" or "enqueued" => true,
        _ => false
    };

    static SessionQueuedMessage[] ReadQueuedMessages(Session session, SessionSources sources, SessionActivityEntry[] items)
    {
        List<SessionQueuedMessage> list = [];
        try
        {
            switch (session.Source)
            {
                case "Orca":
                    list.AddRange(ReadOrcaQueuedMessages(sources.OrcaDbPath, session.NativeId, session.Provider));
                    if (session.Key.StartsWith("codex/", StringComparison.Ordinal))
                    {
                        var codexExtra = ReadCodexQueuedMessages(sources.ResolveCodexQueueDbPath(), session.Key["codex/".Length..]);
                        MergeUniqueQueued(list, codexExtra);
                    }
                    break;
                case "Codex":
                    if (session.Key.StartsWith("codex/", StringComparison.Ordinal))
                    {
                        var codexItems = ReadCodexQueuedMessages(sources.ResolveCodexQueueDbPath(), session.Key["codex/".Length..]);
                        if (!session.Active && codexItems.Count > 0)
                        {
                            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            codexItems.RemoveAll(q => IsTransientImmediateCodexDispatch(session.Key, q.Text, nowMs));
                        }
                        list.AddRange(codexItems);
                    }
                    break;
                case "DeepSeek Harness":
                    list.AddRange(ReadDeepSeekQueuedMessages(sources.ResolveDeepSeekSessionPath(session.Key)));
                    break;
                case "Antigravity":
                    list.AddRange(ReadAntigravityQueuedMessages(sources, session.Key));
                    break;
                case "WorkBuddy":
                    list.AddRange(ReadWorkBuddyQueuedMessages(sources, session.Key));
                    break;
            }
        }
        catch { }

        // Merge DeskHub's in-flight / tracked pending replies (covers standalone Antigravity `agy -r -p`
        // and eliminates brief race gaps while native DBs flush).
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nativeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in list)
        {
            string k = NormalizeQueueCompareKey(q.Text);
            if (k.Length > 0) nativeKeys.Add(k);
        }

        var recentUserKeys = new List<(string Key, long Ts)>();
        for (int i = Math.Max(0, items.Length - 12); i < items.Length; i++)
        {
            if (items[i].Kind != "user") continue;
            string cleanItem = CleanQueuedDisplayText(items[i].Detail, out _);
            string k = NormalizeQueueCompareKey(cleanItem);
            if (k.Length > 0) recentUserKeys.Add((k, items[i].Timestamp));
        }

        lock (PendingQueueLock)
        {
            PruneExpiredPendingLocked(now);
            for (int i = PendingReplies.Count - 1; i >= 0; i--)
            {
                var p = PendingReplies[i];
                if (!string.Equals(p.SessionKey, session.Key, StringComparison.Ordinal)) continue;
                string pk = NormalizeQueueCompareKey(p.CleanText);
                bool seenInNative = pk.Length > 0 && nativeKeys.Contains(pk);
                bool seenInItems = pk.Length > 0 && p.State != "returned" &&
                    recentUserKeys.Any(u => u.Key == pk && (u.Ts == 0 || u.Ts >= p.Timestamp - 8_000));
                if (seenInNative || seenInItems)
                {
                    PendingReplies.RemoveAt(i);
                }
            }

            foreach (var p in PendingReplies)
            {
                if (!string.Equals(p.SessionKey, session.Key, StringComparison.Ordinal)) continue;
                list.Add(new SessionQueuedMessage(
                    p.Id,
                    p.CleanText,
                    p.State,
                    p.Mode,
                    p.Timestamp,
                    p.ImageCount,
                    p.Reason,
                    ""));
            }
        }

        return list.ToArray();
    }

    static void MergeUniqueQueued(List<SessionQueuedMessage> target, List<SessionQueuedMessage> extra)
    {
        if (extra.Count == 0) return;
        var seen = new HashSet<string>(target.Select(x => NormalizeQueueCompareKey(x.Text)).Where(k => k.Length > 0), StringComparer.Ordinal);
        foreach (var item in extra)
        {
            string k = NormalizeQueueCompareKey(item.Text);
            if (k.Length == 0 || seen.Add(k))
                target.Add(item);
        }
    }

    static string NormalizeAgentId(string? raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("codex", StringComparison.Ordinal)) return "codex";
        if (s.StartsWith("antigravity", StringComparison.Ordinal) || s == "agy") return "antigravity";
        if (s.StartsWith("claude", StringComparison.Ordinal)) return "claude";
        if (s.StartsWith("deepseek", StringComparison.Ordinal)) return "deepseek";
        if (s.StartsWith("workbuddy", StringComparison.Ordinal)) return "workbuddy";
        return s;
    }

    internal static bool HasOrcaNativeQueued(string dbPath, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !File.Exists(dbPath)) return false;
        string safeId = sessionId.Replace("'", "''");
        try
        {
            var rows = LocalDatabase.Read(dbPath, $"""
                SELECT 1
                FROM journal_queue_cards q
                WHERE q.session_id='{safeId}'
                  AND q.epoch=COALESCE((SELECT epoch FROM journal_chat_state WHERE session_id='{safeId}'), q.epoch)
                  AND q.state='waiting'
                LIMIT 1
                """);
            return rows.Count > 0;
        }
        catch { return false; }
    }

    static List<SessionQueuedMessage> ReadOrcaQueuedMessages(string dbPath, string sessionId, string currentProvider = "")
    {
        List<SessionQueuedMessage> result = [];
        if (string.IsNullOrWhiteSpace(sessionId) || !File.Exists(dbPath)) return result;
        string safeId = sessionId.Replace("'", "''");
        try
        {
            bool queuePaused = false;
            try
            {
                var stateRows = LocalDatabase.Read(dbPath, $"""
                    SELECT queue_held_sequence, queue_resumed_sequence, queue_manual_stop_json
                    FROM journal_chat_state
                    WHERE session_id='{safeId}'
                    LIMIT 1
                    """);
                if (stateRows.Count > 0 && stateRows[0].Length >= 2)
                {
                    long held = long.TryParse(stateRows[0][0], out var hv) ? hv : 0;
                    long resumed = long.TryParse(stateRows[0][1], out var rv) ? rv : 0;
                    bool hasManualStop = stateRows[0].Length >= 3 && !string.IsNullOrWhiteSpace(stateRows[0][2]) && stateRows[0][2] != "null";
                    queuePaused = (held > resumed) || hasManualStop;
                }
            }
            catch { }

            var rows = LocalDatabase.Read(dbPath, $"""
                SELECT q.message_id, q.state, q.position, q.payload_json
                FROM journal_queue_cards q
                WHERE q.session_id='{safeId}'
                  AND q.epoch=COALESCE((SELECT epoch FROM journal_chat_state WHERE session_id='{safeId}'), q.epoch)
                  AND q.state IN ('waiting','returned')
                ORDER BY q.position ASC, q.message_id ASC
                LIMIT 50
                """);

            foreach (var r in rows)
            {
                if (r.Length < 4 || string.IsNullOrWhiteSpace(r[3])) continue;
                string messageId = r[0];
                string rawState = r[1];
                string payloadJson = r[3];
                try
                {
                    using var doc = JsonDocument.Parse(payloadJson);
                    var root = doc.RootElement;
                    string text = "";
                    int imageCount = 0;
                    if (root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
                    {
                        if (body.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
                        {
                            var textParts = new List<string>();
                            foreach (var blk in blocks.EnumerateArray())
                            {
                                if (blk.ValueKind == JsonValueKind.Object && TryGetString(blk, "type", out var bt))
                                {
                                    if (bt is "image-ref" or "image" or "input_image" or "output_image")
                                    {
                                        imageCount++;
                                        continue;
                                    }
                                    if (bt == "text" && TryGetString(blk, "text", out var t) && !string.IsNullOrWhiteSpace(t))
                                        textParts.Add(t);
                                }
                            }
                            string joined = string.Join("\n", textParts);
                            text = CleanQueuedDisplayText(joined, out int inlineImgs);
                            imageCount += inlineImgs;
                        }
                        else
                        {
                            string extracted = ExtractMessageBodyText(body, 1200);
                            text = CleanQueuedDisplayText(extracted, out int inlineImgs);
                            imageCount += inlineImgs;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(text) && imageCount == 0) continue;

                    TryGetString(root, "holdReason", out var holdReason);
                    TryGetString(root, "returnedReason", out var returnedReason);
                    TryGetString(root, "deliveryMode", out var deliveryMode);
                    bool unattended = root.TryGetProperty("unattended", out var unEl) && unEl.ValueKind == JsonValueKind.True;
                    string targetAgent = "";
                    if (root.TryGetProperty("targetSelection", out var tsEl) && tsEl.ValueKind == JsonValueKind.Object &&
                        TryGetString(tsEl, "agent", out var ta) && !string.IsNullOrWhiteSpace(ta))
                    {
                        string normTarget = NormalizeAgentId(ta);
                        string normCurrent = NormalizeAgentId(currentProvider);
                        if (normCurrent.Length == 0 || !string.Equals(normTarget, normCurrent, StringComparison.Ordinal))
                            targetAgent = ta;
                    }

                    string state;
                    if (string.Equals(rawState, "returned", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(holdReason, "send_failed", StringComparison.OrdinalIgnoreCase))
                        state = "returned";
                    else if (!string.IsNullOrWhiteSpace(holdReason) || (queuePaused && !unattended))
                        state = "paused";
                    else
                        state = "waiting";

                    string mode = string.Equals(deliveryMode, "steer", StringComparison.OrdinalIgnoreCase) ? "steer" : "queue";
                    string reason = !string.IsNullOrWhiteSpace(returnedReason)
                        ? SanitizeOneLine(returnedReason, 160)
                        : string.Equals(holdReason, "send_failed", StringComparison.OrdinalIgnoreCase)
                            ? "发送失败，等待重试"
                            : !string.IsNullOrWhiteSpace(holdReason)
                                ? SanitizeOneLine(holdReason, 120)
                                : "";

                    long ts = 0;
                    int dash = messageId.IndexOf('-');
                    if (dash > 0 && long.TryParse(messageId[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTs) && parsedTs > 1_000_000_000_000L)
                        ts = parsedTs;

                    result.Add(new SessionQueuedMessage(messageId, text, state, mode, ts, imageCount, reason, targetAgent));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    static List<SessionQueuedMessage> ReadCodexQueuedMessages(string? queueDbPath, string threadId)
    {
        List<SessionQueuedMessage> result = [];
        if (string.IsNullOrWhiteSpace(queueDbPath) || string.IsNullOrWhiteSpace(threadId) || !File.Exists(queueDbPath))
            return result;
        string safeId = threadId.Replace("'", "''");
        try
        {
            var rows = LocalDatabase.Read(queueDbPath, $"""
                SELECT id, payload_json, queue_order, created_at_ms
                FROM queued_items
                WHERE thread_id='{safeId}'
                ORDER BY queue_order ASC, created_at_ms ASC
                LIMIT 50
                """);

            foreach (var r in rows)
            {
                if (r.Length < 4 || string.IsNullOrWhiteSpace(r[1])) continue;
                string id = r[0];
                string payloadJson = r[1];
                long createdMs = long.TryParse(r[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cv) ? cv : 0;
                try
                {
                    using var doc = JsonDocument.Parse(payloadJson);
                    var root = doc.RootElement;
                    string mode = "queue";
                    JsonElement inner = root;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("UserInput", out var ui))
                            inner = ui;
                        else if (root.TryGetProperty("Steer", out var st))
                        {
                            inner = st;
                            mode = "steer";
                        }
                        else if (root.TryGetProperty("Message", out var msg))
                            inner = msg;
                    }

                    int imageCount = 0;
                    var textParts = new List<string>();
                    if (inner.ValueKind == JsonValueKind.Object &&
                        inner.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in content.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object && TryGetString(item, "type", out var bt))
                            {
                                if (bt.Contains("image", StringComparison.OrdinalIgnoreCase))
                                {
                                    imageCount++;
                                    continue;
                                }
                                if (TryGetString(item, "text", out var t) && !string.IsNullOrWhiteSpace(t))
                                    textParts.Add(t);
                            }
                            else if (item.ValueKind == JsonValueKind.String)
                            {
                                string s = item.GetString() ?? "";
                                if (!string.IsNullOrWhiteSpace(s)) textParts.Add(s);
                            }
                        }
                    }
                    else
                    {
                        string fallback = ExtractTextValue(inner, 1200);
                        if (!string.IsNullOrWhiteSpace(fallback)) textParts.Add(fallback);
                    }

                    string rawText = string.Join("\n", textParts);
                    string clean = CleanQueuedDisplayText(rawText, out int inlineImgs);
                    imageCount += inlineImgs;
                    if (string.IsNullOrWhiteSpace(clean) && imageCount == 0) continue;

                    result.Add(new SessionQueuedMessage(id, clean, "waiting", mode, createdMs, imageCount));
                }
                catch { }
            }
        }
        catch { }
        return result;
    }

    static List<SessionQueuedMessage> ReadDeepSeekQueuedMessages(string? sessionJsonPath)
    {
        List<SessionQueuedMessage> result = [];
        if (string.IsNullOrWhiteSpace(sessionJsonPath) || !File.Exists(sessionJsonPath)) return result;
        try
        {
            using var stream = File.Open(sessionJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("record", out var rec) ||
                !rec.TryGetProperty("rows", out var rows) ||
                !rows.TryGetProperty("inbox", out var inbox) ||
                !inbox.TryGetProperty("val", out var val) ||
                val.ValueKind != JsonValueKind.Object)
                return result;

            void ReadBucket(string propName, string mode)
            {
                if (!val.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
                int idx = 0;
                foreach (var el in arr.EnumerateArray())
                {
                    idx++;
                    string id = $"dsh-{propName}-{idx}";
                    long ts = 0;
                    int imageCount = 0;
                    string rawText = "";
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        rawText = el.GetString() ?? "";
                    }
                    else if (el.ValueKind == JsonValueKind.Object)
                    {
                        if (TryGetString(el, "id", out var eid) && !string.IsNullOrWhiteSpace(eid)) id = eid;
                        if (el.TryGetProperty("timestamp", out var ts1) && ts1.TryGetInt64(out var tv1)) ts = tv1;
                        else if (el.TryGetProperty("createdAt", out var ts2) && ts2.TryGetInt64(out var tv2)) ts = tv2;
                        else if (el.TryGetProperty("time", out var ts3) && ts3.TryGetInt64(out var tv3)) ts = tv3;

                        if (el.TryGetProperty("content", out var cEl))
                        {
                            if (cEl.ValueKind == JsonValueKind.Array)
                            {
                                var parts = new List<string>();
                                foreach (var blk in cEl.EnumerateArray())
                                {
                                    if (blk.ValueKind == JsonValueKind.Object && TryGetString(blk, "type", out var bt) &&
                                        bt.Contains("image", StringComparison.OrdinalIgnoreCase))
                                    {
                                        imageCount++;
                                        continue;
                                    }
                                    string p = ExtractTextValue(blk, 1200);
                                    if (!string.IsNullOrWhiteSpace(p)) parts.Add(p);
                                }
                                rawText = string.Join("\n", parts);
                            }
                            else
                            {
                                rawText = ExtractTextValue(cEl, 1200);
                            }
                        }
                        else if (TryGetString(el, "text", out var t1)) rawText = t1;
                        else if (TryGetString(el, "message", out var t2)) rawText = t2;
                        else if (TryGetString(el, "prompt", out var t3)) rawText = t3;
                    }

                    string clean = CleanQueuedDisplayText(rawText, out int inlineImgs);
                    imageCount += inlineImgs;
                    if (string.IsNullOrWhiteSpace(clean) && imageCount == 0) continue;
                    result.Add(new SessionQueuedMessage(id, clean, "waiting", mode, ts, imageCount));
                }
            }

            ReadBucket("next-step", "steer");
            ReadBucket("next-turn", "queue");
        }
        catch { }
        return result;
    }

    static List<SessionQueuedMessage> ReadAntigravityQueuedMessages(SessionSources sources, string key)
    {
        List<SessionQueuedMessage> result = [];
        string? path = sources.ResolveAntigravityTranscriptPath(key);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return result;
        var lines = ReadTailLines(path, 128 * 1024);
        int idx = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0 || line[0] != '{' || !line.Contains("USER_INPUT", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!TryGetString(root, "type", out var typ) || typ != "USER_INPUT") continue;
                TryGetString(root, "status", out var st);
                if (!IsQueuedStatus(st)) continue;
                long ts = TryGetString(root, "created_at", out var tsStr) &&
                          DateTimeOffset.TryParse(tsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                    ? dto.ToUnixTimeMilliseconds() : 0;
                int imgCount = root.TryGetProperty("media", out var mediaEl) && mediaEl.ValueKind == JsonValueKind.Array
                    ? mediaEl.GetArrayLength() : 0;
                TryGetString(root, "content", out var raw);
                string clean = CleanQueuedDisplayText(CleanAntigravityUserInput(raw ?? ""), out int inlineImgs);
                imgCount += inlineImgs;
                if (string.IsNullOrWhiteSpace(clean) && imgCount == 0) continue;
                idx++;
                result.Add(new SessionQueuedMessage($"agy-q-{ts}-{idx}", clean, "waiting", "queue", ts, imgCount));
            }
            catch { }
        }
        return result;
    }

    static List<SessionQueuedMessage> ReadWorkBuddyQueuedMessages(SessionSources sources, string key)
    {
        List<SessionQueuedMessage> result = [];
        string? path = sources.ResolveWorkBuddyTranscriptPath(key);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return result;
        var lines = ReadTailLines(path, 128 * 1024);
        int idx = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!TryGetString(root, "type", out var typ) || typ != "message") continue;
                if (!TryGetString(root, "role", out var role) || !string.Equals(role, "user", StringComparison.OrdinalIgnoreCase)) continue;
                TryGetString(root, "status", out var st);
                if (!IsQueuedStatus(st)) continue;
                long ts = root.TryGetProperty("timestamp", out var tsEl) && tsEl.TryGetInt64(out var t) ? t : 0;
                int imgCount = 0;
                var textParts = new List<string>();
                if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var blk in content.EnumerateArray())
                    {
                        if (blk.ValueKind == JsonValueKind.Object && TryGetString(blk, "type", out var bt))
                        {
                            if (bt is "input_image" or "image" or "image_url" or "file" or "attachment")
                            {
                                imgCount++;
                                continue;
                            }
                            if (bt is "input_text" or "text" && TryGetString(blk, "text", out var txt))
                            {
                                string c = SystemReminderBlockRegex.Replace(txt, "").Trim();
                                if (c.Length > 0) textParts.Add(c);
                            }
                        }
                    }
                }
                string clean = CleanQueuedDisplayText(string.Join("\n", textParts), out int inlineImgs);
                imgCount += inlineImgs;
                if (string.IsNullOrWhiteSpace(clean) && imgCount == 0) continue;
                idx++;
                result.Add(new SessionQueuedMessage($"wb-q-{ts}-{idx}", clean, "waiting", "queue", ts, imgCount));
            }
            catch { }
        }
        return result;
    }

    sealed class FileDiffAccumulator
    {
        readonly List<string> order = [];
        readonly Dictionary<string, (string Path, int Added, int Removed, List<string> Hunks)> map = new(StringComparer.OrdinalIgnoreCase);

        internal void AddEdit(string rawPath, string? oldText, string? newText)
        {
            string normPath = NormalizeDisplayPath(rawPath);
            if (string.IsNullOrEmpty(normPath)) return;
            var (added, removed, hunk) = BuildLineDiff(oldText ?? "", newText ?? "");
            AddHunk(normPath, added, removed, hunk);
        }

        internal void AddNewFile(string rawPath, string? content)
        {
            string normPath = NormalizeDisplayPath(rawPath);
            if (string.IsNullOrEmpty(normPath)) return;
            var lines = SplitLines(content ?? "");
            int added = lines.Length;
            var sb = new StringBuilder();
            int cap = Math.Min(lines.Length, 48);
            for (int i = 0; i < cap; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append("+ ").Append(DefaultScheduleActionRuntime.RedactSecrets(lines[i]));
            }
            if (lines.Length > cap) sb.Append("\n...");
            AddHunk(normPath, added, 0, sb.ToString());
        }

        internal void AddRawPatch(string patchText)
        {
            if (string.IsNullOrWhiteSpace(patchText)) return;
            var lines = SplitLines(patchText);
            string currentPath = "";
            int added = 0, removed = 0;
            var sb = new StringBuilder();

            void Flush()
            {
                if (!string.IsNullOrEmpty(currentPath) && (added > 0 || removed > 0 || sb.Length > 0))
                    AddHunk(NormalizeDisplayPath(currentPath), added, removed, sb.ToString().TrimEnd());
                currentPath = "";
                added = 0;
                removed = 0;
                sb.Clear();
            }

            foreach (var raw in lines)
            {
                if (raw.StartsWith("*** Update File: ", StringComparison.Ordinal) ||
                    raw.StartsWith("*** Add File: ", StringComparison.Ordinal) ||
                    raw.StartsWith("*** Delete File: ", StringComparison.Ordinal))
                {
                    Flush();
                    int colon = raw.IndexOf(':');
                    currentPath = colon > 0 ? raw[(colon + 1)..].Trim() : "";
                    continue;
                }
                if (raw.StartsWith("*** ", StringComparison.Ordinal)) continue;
                if (string.IsNullOrEmpty(currentPath)) continue;
                if (raw.StartsWith("@@", StringComparison.Ordinal))
                {
                    if (sb.Length > 0) sb.Append("\n...");
                    continue;
                }
                string safe = DefaultScheduleActionRuntime.RedactSecrets(raw);
                if (raw.StartsWith('+') && !raw.StartsWith("+++", StringComparison.Ordinal))
                {
                    added++;
                    if (sb.Length < 4000)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append("+ ").Append(safe.Length > 1 ? safe[1..] : "");
                    }
                }
                else if (raw.StartsWith('-') && !raw.StartsWith("---", StringComparison.Ordinal))
                {
                    removed++;
                    if (sb.Length < 4000)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append("- ").Append(safe.Length > 1 ? safe[1..] : "");
                    }
                }
                else
                {
                    if (sb.Length < 4000)
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append("  ").Append(safe.StartsWith(' ') ? safe[1..] : safe);
                    }
                }
            }
            Flush();
        }

        internal void AddPathOnly(string rawPath)
        {
            string normPath = NormalizeDisplayPath(rawPath);
            if (string.IsNullOrEmpty(normPath)) return;
            if (!map.ContainsKey(normPath))
            {
                order.Add(normPath);
                map[normPath] = (normPath, 0, 0, []);
            }
        }

        void AddHunk(string normPath, int added, int removed, string hunk)
        {
            if (!map.TryGetValue(normPath, out var entry))
            {
                order.Add(normPath);
                entry = (normPath, 0, 0, []);
            }
            if (!string.IsNullOrWhiteSpace(hunk) && entry.Hunks.Count < 8)
                entry.Hunks.Add(hunk);
            map[normPath] = (normPath, entry.Added + added, entry.Removed + removed, entry.Hunks);
        }

        internal void CollectFromToolCall(string? toolName, JsonElement args)
        {
            if (args.ValueKind == JsonValueKind.String)
            {
                string raw = args.GetString() ?? "";
                string trimmed = raw.Trim();
                if (trimmed.StartsWith('{'))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(trimmed);
                        CollectFromToolCall(toolName, doc.RootElement);
                        return;
                    }
                    catch { }
                }
                if (trimmed.Contains("*** Update File:", StringComparison.Ordinal) ||
                    trimmed.Contains("*** Add File:", StringComparison.Ordinal) ||
                    trimmed.Contains("*** Delete File:", StringComparison.Ordinal))
                {
                    AddRawPatch(trimmed);
                }
                return;
            }
            if (args.ValueKind != JsonValueKind.Object) return;

            string lower = (toolName ?? "").Trim().ToLowerInvariant();
            if (lower is "apply_patch" && TryGetString(args, "patch", out var patchStr))
            {
                AddRawPatch(patchStr);
                return;
            }

            string path = "";
            foreach (var pk in new[] { "file_path", "Path", "path", "TargetFile", "AbsolutePath", "filePath" })
            {
                if (TryGetString(args, pk, out var pv) && !string.IsNullOrWhiteSpace(pv)) { path = pv; break; }
            }
            if (string.IsNullOrEmpty(path)) return;

            // Multi-edit arrays: edits / Edits / ReplacementChunks
            foreach (var arrKey in new[] { "edits", "Edits", "ReplacementChunks" })
            {
                if (args.TryGetProperty(arrKey, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        string oldStr = TryGetString(item, "old_string", out var o1) ? o1
                            : TryGetString(item, "Target", out var o2) ? o2
                            : TryGetString(item, "TargetContent", out var o3) ? o3 : "";
                        string newStr = TryGetString(item, "new_string", out var n1) ? n1
                            : TryGetString(item, "Replacement", out var n2) ? n2
                            : TryGetString(item, "ReplacementContent", out var n3) ? n3 : "";
                        if (oldStr.Length > 0 || newStr.Length > 0)
                            AddEdit(path, oldStr, newStr);
                    }
                    return;
                }
            }

            // Single edit: old_string/new_string or Target/Replacement
            if (TryGetString(args, "old_string", out var oldS) | TryGetString(args, "new_string", out var newS))
            {
                AddEdit(path, oldS, newS);
                return;
            }
            if (TryGetString(args, "Target", out var tgt) | TryGetString(args, "Replacement", out var rep))
            {
                AddEdit(path, tgt, rep);
                return;
            }
            if (TryGetString(args, "TargetContent", out var tc) | TryGetString(args, "ReplacementContent", out var rc))
            {
                AddEdit(path, tc, rc);
                return;
            }

            // Full file write
            if (lower is "write_file" or "write_to_file" or "write")
            {
                string content = TryGetString(args, "content", out var c1) ? c1
                    : TryGetString(args, "Content", out var c2) ? c2
                    : TryGetString(args, "CodeContent", out var c3) ? c3 : "";
                if (content.Length > 0) AddNewFile(path, content);
                else AddPathOnly(path);
            }
        }

        internal List<SessionFileDiff> Build()
        {
            var res = new List<SessionFileDiff>(order.Count);
            foreach (var p in order)
            {
                var entry = map[p];
                string fileName = Path.GetFileName(entry.Path.Replace('/', '\\'));
                if (string.IsNullOrEmpty(fileName)) fileName = entry.Path;
                string diff = string.Join("\n...\n", entry.Hunks);
                if (diff.Length > 4500) diff = diff[..4500] + "\n...";
                res.Add(new SessionFileDiff(fileName, entry.Path, entry.Added, entry.Removed, diff));
            }
            return res;
        }
    }

    static string NormalizeDisplayPath(string raw)
    {
        string p = (raw ?? "").Trim().Replace('\\', '/');
        if (p.Length >= 3 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == ':')
            p = p[1..];
        return p;
    }

    static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    static (int Added, int Removed, string Hunk) BuildLineDiff(string oldText, string newText)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);
        int prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix])
            prefix++;
        int suffix = 0;
        while (suffix < oldLines.Length - prefix && suffix < newLines.Length - prefix &&
               oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
            suffix++;

        int oldMidEnd = oldLines.Length - suffix;
        int newMidEnd = newLines.Length - suffix;
        int removed = Math.Max(0, oldMidEnd - prefix);
        int added = Math.Max(0, newMidEnd - prefix);

        var sb = new StringBuilder();
        int ctxBeforeStart = Math.Max(0, prefix - 2);
        for (int i = ctxBeforeStart; i < prefix; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("  ").Append(DefaultScheduleActionRuntime.RedactSecrets(oldLines[i]));
        }
        int maxShown = 36;
        int shown = 0;
        for (int i = prefix; i < oldMidEnd && shown < maxShown; i++, shown++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("- ").Append(DefaultScheduleActionRuntime.RedactSecrets(oldLines[i]));
        }
        for (int i = prefix; i < newMidEnd && shown < maxShown; i++, shown++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("+ ").Append(DefaultScheduleActionRuntime.RedactSecrets(newLines[i]));
        }
        if (removed + added > maxShown)
            sb.Append("\n...");
        int ctxAfterEnd = Math.Min(newLines.Length, newMidEnd + 2);
        for (int i = newMidEnd; i < ctxAfterEnd; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("  ").Append(DefaultScheduleActionRuntime.RedactSecrets(newLines[i]));
        }
        return (added, removed, sb.ToString());
    }

    static List<SessionActivityEntry> ReadOrcaWithLiveOverlay(Session session, SessionSources sources, int limit, string filter, List<SessionFileDiff> outFiles, out bool readOk, out bool hasMore)
    {
        var items = ReadOrcaEntries(sources.OrcaDbPath, session.NativeId, limit, filter, outFiles, out readOk, out hasMore);
        if (!MatchesFilter("message", filter)) return items;
        // Orca debounces SQLite flushes while streaming or waiting on background tasks, so journal_items
        // can lag on revision 1 (partial text) for minutes while the provider's own log already has the complete reply.
        try
        {
            SessionActivityEntry? latestLiveMsg = null;
            if (session.Key.StartsWith("antigravity/", StringComparison.Ordinal))
            {
                string? path = sources.ResolveAntigravityTranscriptPath(session.Key);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    latestLiveMsg = ReadLatestAntigravityAssistantMessage(path);
            }
            else if (session.Key.StartsWith("codex/", StringComparison.Ordinal))
            {
                string? path = sources.ResolveCodexRolloutPath(session.Key);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    CodexRolloutImageRecovery.RememberRolloutHints(path, items);
                    latestLiveMsg = ReadLatestCodexAssistantMessage(path);
                }
            }

            if (latestLiveMsg != null && !string.IsNullOrWhiteSpace(latestLiveMsg.Detail))
            {
                int lastMsgIdx = items.FindLastIndex(e => e.Kind == "message");
                if (lastMsgIdx >= 0)
                {
                    var cur = items[lastMsgIdx];
                    string curTrim = cur.Detail.Trim();
                    string liveTrim = latestLiveMsg.Detail.Trim();
                    bool isPrefixLag = liveTrim.Length > curTrim.Length &&
                        liveTrim.StartsWith(curTrim, StringComparison.Ordinal);
                    if (isPrefixLag)
                    {
                        items[lastMsgIdx] = cur with { Detail = latestLiveMsg.Detail };
                    }
                    else if (curTrim != liveTrim)
                    {
                        long maxTs = items.Count > 0 ? items.Max(e => e.Timestamp) : 0;
                        // Only append if the live message is strictly newer than Orca's latest flushed item
                        if (latestLiveMsg.Timestamp > maxTs + 1500 && !liveTrim.Contains(curTrim, StringComparison.Ordinal))
                        {
                            items.Add(latestLiveMsg);
                            if (items.Count > limit) items.RemoveAt(0);
                        }
                    }
                }
                else if (items.Count > 0 || filter == "chat")
                {
                    long maxTs = items.Count > 0 ? items.Max(e => e.Timestamp) : 0;
                    if (items.Count == 0 || latestLiveMsg.Timestamp > maxTs + 1500)
                        items.Add(latestLiveMsg);
                }
            }
        }
        catch { }
        return items;
    }

    static SessionActivityEntry? ReadLatestAntigravityAssistantMessage(string transcriptPath)
    {
        var lines = ReadTailLines(transcriptPath, 64 * 1024);
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (line.Length == 0 || line[0] != '{' || !line.Contains("PLANNER_RESPONSE", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!TryGetString(root, "type", out var typ) || typ != "PLANNER_RESPONSE") continue;
                if (!TryGetString(root, "content", out var text) || string.IsNullOrWhiteSpace(text)) continue;
                long ts = TryGetString(root, "created_at", out var tsStr) &&
                          DateTimeOffset.TryParse(tsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                    ? dto.ToUnixTimeMilliseconds() : 0;
                return new SessionActivityEntry("message", "AI 回复", SanitizeMultiline(text, 4000), "", "done", ts);
            }
            catch { }
        }
        return null;
    }

    static SessionActivityEntry? ReadLatestCodexAssistantMessage(string rolloutPath)
    {
        var lines = ReadTailLines(rolloutPath, 64 * 1024);
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!TryGetString(root, "type", out var envType) || envType != "response_item") continue;
                if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                if (!TryGetString(p, "type", out var pt) || pt != "message") continue;
                if (!TryGetString(p, "role", out var role) || role != "assistant") continue;
                string text = p.TryGetProperty("content", out var cEl) ? ExtractTextValue(cEl, 4000) : "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                var (msgTitle, msgDetail) = FormatCodexAssistantMessage(text);
                if (string.IsNullOrWhiteSpace(msgDetail)) continue;
                long ts = TryGetString(root, "timestamp", out var tsStr) &&
                          DateTimeOffset.TryParse(tsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                    ? dto.ToUnixTimeMilliseconds() : 0;
                return new SessionActivityEntry("message", msgTitle, msgDetail, "", "done", ts);
            }
            catch { }
        }
        return null;
    }

    static List<SessionActivityEntry> ReadOrcaEntries(string dbPath, string sessionId, int limit, string filter, List<SessionFileDiff> outFiles, out bool readOk, out bool hasMore)
    {
        readOk = true;
        hasMore = false;
        List<SessionActivityEntry> items = [];
        var diffAcc = new FileDiffAccumulator();
        if (string.IsNullOrWhiteSpace(sessionId) || !File.Exists(dbPath))
        {
            readOk = false;
            return items;
        }
        try
        {
            string safeId = sessionId.Replace("'", "''");
            string kindClause = filter switch
            {
                "chat" => "kind IN ('message','question','approval')",
                "tools" => "kind IN ('tool-call','diff')",
                _ => "kind IN ('tool-call','diff','question','approval','message')"
            };
            // In chat mode, Orca stores reasoning/system items under kind='message' too, so fetch a generous multiplier
            // directly filtered by SQL kind; if heavy reasoning/tool bursts still yield too few dialogue rows, widen once.
            int sqlLimit = filter == "chat"
                ? Math.Clamp(limit * 10, 320, 4500) + 1
                : Math.Clamp(limit * 4, 60, 2000) + 1;
            int maxPasses = filter == "chat" ? 2 : 1;
            List<string[]> rows = [];
            bool sqlTruncated = false;

            for (int pass = 0; pass < maxPasses; pass++)
            {
                items.Clear();
                hasMore = false;
                rows = LocalDatabase.Read(dbPath, $"""
                    SELECT kind, lifecycle_state, payload_json
                    FROM journal_items
                    WHERE session_id='{safeId}'
                      AND epoch=COALESCE((SELECT epoch FROM journal_chat_state WHERE session_id='{safeId}'), epoch)
                      AND hidden=0
                      AND {kindClause}
                    ORDER BY ordinal DESC LIMIT {sqlLimit}
                    """);
                sqlTruncated = rows.Count >= sqlLimit;

                for (int rIdx = 0; rIdx < rows.Count; rIdx++)
                {
                    if (items.Count >= limit)
                    {
                        hasMore = true;
                        break;
                    }
                    var r = rows[rIdx];
                    string kind = r[0];
                    string life = r[1];
                    string payloadJson = r[2];
                    if (string.IsNullOrWhiteSpace(payloadJson)) continue;
                    if (kind == "diff") continue; // already aggregated into the collapsible Files diff card
                    try
                    {
                        using var doc = JsonDocument.Parse(payloadJson);
                        var root = doc.RootElement;
                        long ts = root.TryGetProperty("observedAt", out var obs) && obs.TryGetInt64(out var t) ? t : 0;
                        if (!root.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object) continue;

                        switch (kind)
                        {
                            case "tool-call":
                            {
                                TryGetString(body, "name", out var name);
                                string detail = body.TryGetProperty("input", out var inp) ? ExtractToolDetail(name, inp) : "";
                                string outText = "";
                                if (body.TryGetProperty("output", out var outEl))
                                    outText = ExtractTextValue(outEl, 360);
                                else if (body.TryGetProperty("result", out var resEl))
                                    outText = ExtractTextValue(resEl, 360);
                                TryGetString(body, "state", out var bodyState);
                                string status = NormalizeStatus(string.IsNullOrEmpty(bodyState) ? life : bodyState);
                                string itemKind = ClassifyToolKind(name);
                                // Orca writes a dedicated structured kind='question' card for ask_question;
                                // skip the raw ask_question tool-call so MobileHub never shows two duplicate cards.
                                if (itemKind == "question") break;
                                if (!MatchesFilter(itemKind, filter)) break;
                                string title = itemKind switch
                                {
                                    "command" => "执行命令",
                                    "edit" => "编辑文件",
                                    "question" => "提问确认",
                                    _ => string.IsNullOrWhiteSpace(name) ? "工具调用" : name
                                };
                                items.Add(new SessionActivityEntry(itemKind, title, detail, outText, status, ts));
                                break;
                            }
                            case "question":
                            case "approval":
                            {
                                if (!MatchesFilter("question", filter)) break;
                                var prompt = ParseOrcaInteractivePrompt(kind, life, root, body, out string fallbackDetail, out string fallbackOutput, out string st);
                                string cardTitle = kind == "approval"
                                    ? (st == "waiting" ? "需要审批" : "已处理审批")
                                    : (st == "waiting" ? "待确认" : "已确认");
                                items.Add(new SessionActivityEntry(
                                    "question",
                                    cardTitle,
                                    fallbackDetail,
                                    fallbackOutput,
                                    st,
                                    ts,
                                    prompt));
                                break;
                            }
                            case "message":
                            {
                                TryGetString(body, "role", out var role);
                                bool isAssistant = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);
                                bool isUser = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);
                                if (!isAssistant && !isUser) continue;
                                string msgKind = isUser ? "user" : "message";
                                if (!MatchesFilter(msgKind, filter)) break;
                                string text = ExtractMessageBodyText(body, 12000);
                                if (string.IsNullOrWhiteSpace(text)) continue;
                                if (isUser && TryParseCodexAsyncQuestionReply(text, out var orcaAsyncCallId, out var orcaAsyncItems, out _))
                                {
                                    if (MatchesFilter("question", filter) && orcaAsyncItems.Count > 0)
                                    {
                                        var replyPrompt = BuildPromptFromCodexAsyncReply(
                                            !string.IsNullOrWhiteSpace(orcaAsyncCallId) ? $"codex-asyncq-{orcaAsyncCallId}" : $"orca-asyncq-{rIdx}",
                                            orcaAsyncItems,
                                            out var fbDet,
                                            out var fbOut);
                                        items.Add(new SessionActivityEntry("question", "已确认", fbDet, fbOut, "done", ts, replyPrompt));
                                    }
                                    continue;
                                }
                                if (text.Length > 4000) text = SanitizeMultiline(text, 4000);
                                string entryTitle = isUser ? "我" : "AI 回复";
                                if (isAssistant)
                                {
                                    (entryTitle, text) = FormatCodexAssistantMessage(text);
                                    if (string.IsNullOrWhiteSpace(text)) continue;
                                }
                                items.Add(new SessionActivityEntry(
                                    msgKind,
                                    entryTitle,
                                    text, "", "done", ts));
                                break;
                            }
                        }
                    }
                    catch { }
                }

                if (pass == 0 && maxPasses > 1 && sqlTruncated && items.Count < Math.Min(limit, 12) && sqlLimit < 15000)
                {
                    sqlLimit = 15000;
                    continue;
                }
                break;
            }

            // Collect recent file diffs (even in chat mode, keep the collapsible bottom file diff card accurate).
            var diffRows = filter == "chat"
                ? LocalDatabase.Read(dbPath, $"""
                    SELECT kind, lifecycle_state, payload_json
                    FROM journal_items
                    WHERE session_id='{safeId}'
                      AND epoch=COALESCE((SELECT epoch FROM journal_chat_state WHERE session_id='{safeId}'), epoch)
                      AND hidden=0
                      AND kind IN ('tool-call','diff')
                    ORDER BY ordinal DESC LIMIT 180
                    """)
                : rows;
            for (int ri = diffRows.Count - 1; ri >= 0; ri--)
            {
                string kind = diffRows[ri][0];
                string payloadJson = diffRows[ri][2];
                if (string.IsNullOrWhiteSpace(payloadJson)) continue;
                if (kind is not ("tool-call" or "diff")) continue;
                try
                {
                    using var doc = JsonDocument.Parse(payloadJson);
                    if (!doc.RootElement.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object) continue;
                    if (kind == "tool-call")
                    {
                        TryGetString(body, "name", out var name);
                        if (ClassifyToolKind(name) == "edit" && body.TryGetProperty("input", out var inp))
                            diffAcc.CollectFromToolCall(name, inp);
                    }
                    else if (kind == "diff" && TryGetString(body, "path", out var dp))
                    {
                        diffAcc.AddPathOnly(dp);
                    }
                }
                catch { }
            }
            outFiles.AddRange(diffAcc.Build());

            if (!hasMore && sqlTruncated) hasMore = true;
            items.Reverse();
        }
        catch
        {
            readOk = false;
        }
        return items;
    }

    static readonly Regex RecommendedPrefixRegex =
        new(@"^\s*(?:\(Recommended\)|\[Recommended\]|（推荐）|\[推荐\]|\(推荐\))\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static (string Label, string Description, bool Recommended) ParsePromptOptionText(string rawLabel, string rawDesc)
    {
        string label = SanitizeOneLine(rawLabel, 240);
        string desc = SanitizeMultiline(rawDesc, 400);
        bool recommended = false;
        var m = RecommendedPrefixRegex.Match(label);
        if (m.Success)
        {
            recommended = true;
            label = label[m.Length..].Trim();
        }
        if (string.IsNullOrWhiteSpace(desc))
        {
            int emDash = label.IndexOf(" — ", StringComparison.Ordinal);
            if (emDash > 0 && emDash < label.Length - 3)
            {
                desc = label[(emDash + 3)..].Trim();
                label = label[..emDash].Trim();
            }
        }
        return (label, desc, recommended);
    }

    static string LocalizeApprovalTitle(string rawTitle, string toolName)
    {
        string t = rawTitle.Trim();
        if (string.IsNullOrEmpty(t))
            return string.IsNullOrWhiteSpace(toolName) ? "需要确认操作" : $"允许调用 {toolName}？";
        return t switch
        {
            "Review proposed plan" => "审阅执行计划",
            "Apply file changes?" => "应用文件修改？",
            "Run a command?" => "执行终端命令？",
            "Approve this action?" => "确认执行此操作？",
            "Allow this tool call?" => "允许此工具调用？",
            _ => SanitizeOneLine(t, 200)
        };
    }

    static string LocalizeApprovalOptionLabel(string id, string intent, string rawLabel)
    {
        string key = $"{id} {intent} {rawLabel}".Trim();
        return key switch
        {
            "allow allow_once Allow" or "accept allow_once Allow" => "允许",
            "allowForSession allow_always Allow for this session" or "acceptForSession allow_always Allow for this session" => "本会话允许",
            "deny reject_once Deny" or "decline reject_once Deny" or "cancel reject_once Deny" => "拒绝",
            "allow allow_once Approve plan" => "批准计划",
            "deny reject_once Keep planning" => "继续规划",
            "yes allow_once Yes" => "是",
            "no reject_once No" => "否",
            _ => SanitizeOneLine(rawLabel, 120)
        };
    }

    static SessionInteractivePrompt ParseOrcaInteractivePrompt(
        string kind,
        string life,
        JsonElement root,
        JsonElement body,
        out string fallbackDetail,
        out string fallbackOutput,
        out string status)
    {
        TryGetString(root, "itemId", out var itemId);
        int revision = root.TryGetProperty("revision", out var revEl) && revEl.TryGetInt32(out var rv) ? rv : 0;

        bool resolved = !string.Equals(life, "pending", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(life, "running", StringComparison.OrdinalIgnoreCase);

        // Parse Orca resolution.answers (or legacy selectedOptionId / question-group:[...] payload)
        var answersByQid = new Dictionary<string, (List<string> OptionIds, string Other)>(StringComparer.Ordinal);
        string topSelectedOptionId = "";
        if (body.TryGetProperty("resolution", out var resEl) && resEl.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(resEl, "state", out var resState) &&
                string.Equals(resState, "resolved", StringComparison.OrdinalIgnoreCase))
            {
                resolved = true;
            }
            if (TryGetString(resEl, "selectedOptionId", out var selId) && !string.IsNullOrWhiteSpace(selId))
                topSelectedOptionId = selId.Trim();
            else if (TryGetString(resEl, "optionId", out var optIdVal) && !string.IsNullOrWhiteSpace(optIdVal))
                topSelectedOptionId = optIdVal.Trim();

            if (resEl.TryGetProperty("answers", out var ansArr) && ansArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var ans in ansArr.EnumerateArray())
                {
                    if (ans.ValueKind != JsonValueKind.Object) continue;
                    TryGetString(ans, "questionId", out var qid);
                    if (string.IsNullOrWhiteSpace(qid)) qid = "q1";
                    var optIds = new List<string>();
                    if (ans.TryGetProperty("optionIds", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var oid in oArr.EnumerateArray())
                        {
                            if (oid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(oid.GetString()))
                                optIds.Add(oid.GetString()!);
                        }
                    }
                    TryGetString(ans, "other", out var otherVal);
                    answersByQid[qid] = (optIds, SanitizeMultiline(otherVal ?? "", 500));
                }
            }
            else if (topSelectedOptionId.StartsWith("question-group:", StringComparison.Ordinal))
            {
                try
                {
                    string jsonPart = Uri.UnescapeDataString(topSelectedOptionId["question-group:".Length..]);
                    using var gDoc = JsonDocument.Parse(jsonPart);
                    if (gDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ans in gDoc.RootElement.EnumerateArray())
                        {
                            if (ans.ValueKind != JsonValueKind.Object) continue;
                            TryGetString(ans, "questionId", out var qid);
                            if (string.IsNullOrWhiteSpace(qid)) qid = "q1";
                            var optIds = new List<string>();
                            if (ans.TryGetProperty("optionIds", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var oid in oArr.EnumerateArray())
                                {
                                    if (oid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(oid.GetString()))
                                        optIds.Add(oid.GetString()!);
                                }
                            }
                            TryGetString(ans, "other", out var otherVal);
                            answersByQid[qid] = (optIds, SanitizeMultiline(otherVal ?? "", 500));
                        }
                    }
                }
                catch { }
            }
        }

        status = resolved ? "done" : "waiting";

        if (kind == "approval")
        {
            TryGetString(body, "title", out var rawTitle);
            TryGetString(body, "toolName", out var toolName);
            TryGetString(body, "description", out var desc);
            TryGetString(body, "detail", out var det);
            TryGetString(body, "blockedPath", out var blockedPath);

            string title = LocalizeApprovalTitle(rawTitle ?? "", toolName ?? "");
            var descParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(desc)) descParts.Add(SanitizeMultiline(desc, 400));
            if (!string.IsNullOrWhiteSpace(det)) descParts.Add(SanitizeMultiline(det, 400));
            if (!string.IsNullOrWhiteSpace(blockedPath)) descParts.Add($"路径：{blockedPath}");
            string mergedDesc = string.Join("\n", descParts);

            var options = new List<SessionPromptOption>();
            if (body.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var o in optArr.EnumerateArray())
                {
                    if (o.ValueKind != JsonValueKind.Object) continue;
                    TryGetString(o, "id", out var oid);
                    TryGetString(o, "label", out var olbl);
                    TryGetString(o, "intent", out var intent);
                    if (string.IsNullOrWhiteSpace(olbl)) continue;
                    string cleanId = string.IsNullOrWhiteSpace(oid) ? $"o{idx}" : oid;
                    string localized = LocalizeApprovalOptionLabel(cleanId, intent ?? "", olbl);
                    options.Add(new SessionPromptOption(cleanId, localized, "", intent == "allow_once", intent ?? ""));
                    idx++;
                }
            }
            string[] selIds = !string.IsNullOrWhiteSpace(topSelectedOptionId) ? [topSelectedOptionId] : [];
            var q = new SessionPromptQuestion("a1", title, mergedDesc.Length > 0 ? mergedDesc : title, false, false, false, [.. options], selIds);
            fallbackDetail = title;
            fallbackOutput = string.Join("\n", options.Select((o, i) => $"{i + 1}. {o.Label}"));
            return new SessionInteractivePrompt("approval", itemId ?? "", revision, resolved, title, mergedDesc, [q]);
        }

        // kind == "question"
        var parsedQuestions = new List<SessionPromptQuestion>();
        TryGetString(body, "freeTextQuestionId", out var topFreeTextQid);

        static SessionPromptOption[] ParseOptionsArray(JsonElement arr)
        {
            var list = new List<SessionPromptOption>();
            int idx = 1;
            foreach (var opt in arr.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                TryGetString(opt, "id", out var oid);
                TryGetString(opt, "label", out var olbl);
                TryGetString(opt, "description", out var odesc);
                if (string.IsNullOrWhiteSpace(olbl)) continue;
                var (cleanLbl, cleanDesc, rec) = ParsePromptOptionText(olbl, odesc ?? "");
                list.Add(new SessionPromptOption(
                    string.IsNullOrWhiteSpace(oid) ? $"o{idx}" : oid,
                    cleanLbl,
                    cleanDesc,
                    rec));
                idx++;
            }
            return [.. list];
        }

        if (body.TryGetProperty("questions", out var qsArr) && qsArr.ValueKind == JsonValueKind.Array && qsArr.GetArrayLength() > 0)
        {
            int qIdx = 1;
            foreach (var qEl in qsArr.EnumerateArray())
            {
                if (qEl.ValueKind != JsonValueKind.Object) continue;
                TryGetString(qEl, "id", out var qid);
                string cleanQid = string.IsNullOrWhiteSpace(qid) ? $"q{qIdx}" : qid;
                TryGetString(qEl, "question", out var qText);
                TryGetString(qEl, "header", out var header);
                bool multi = qEl.TryGetProperty("multiSelect", out var msEl) && msEl.ValueKind == JsonValueKind.True;
                bool skippable = qEl.TryGetProperty("skippable", out var skEl) && skEl.ValueKind == JsonValueKind.True;
                TryGetString(qEl, "freeTextQuestionId", out var qFreeId);
                bool allowOther = !string.IsNullOrWhiteSpace(qFreeId) || !string.IsNullOrWhiteSpace(topFreeTextQid);
                var opts = qEl.TryGetProperty("options", out var oArr) && oArr.ValueKind == JsonValueKind.Array
                    ? ParseOptionsArray(oArr)
                    : [];

                string[] selIds = [];
                string selOther = "";
                if (answersByQid.TryGetValue(cleanQid, out var ans))
                {
                    selIds = [.. ans.OptionIds];
                    selOther = ans.Other;
                }
                else if (qIdx == 1 && !string.IsNullOrWhiteSpace(topSelectedOptionId) && !topSelectedOptionId.StartsWith("question-group:", StringComparison.Ordinal))
                {
                    if (opts.Any(o => o.Id == topSelectedOptionId))
                        selIds = [topSelectedOptionId];
                    else if (topSelectedOptionId.Contains(':'))
                    {
                        int colon = topSelectedOptionId.IndexOf(':');
                        try { selOther = SanitizeMultiline(Uri.UnescapeDataString(topSelectedOptionId[(colon + 1)..]), 500); } catch { }
                    }
                }

                string cleanQ = SanitizeMultiline(qText ?? header ?? "", 500);
                string cleanH = SanitizeOneLine(header ?? cleanQ, 120);
                parsedQuestions.Add(new SessionPromptQuestion(cleanQid, cleanH, cleanQ, multi, allowOther, skippable, opts, selIds, selOther));
                qIdx++;
            }
        }
        else
        {
            TryGetString(body, "question", out var qText);
            string cleanQ = SanitizeMultiline(qText ?? "", 500);
            var opts = body.TryGetProperty("options", out var topOpts) && topOpts.ValueKind == JsonValueKind.Array
                ? ParseOptionsArray(topOpts)
                : [];
            string cleanQid = !string.IsNullOrWhiteSpace(topFreeTextQid) ? topFreeTextQid : "q1";
            string[] selIds = [];
            string selOther = "";
            if (answersByQid.TryGetValue(cleanQid, out var ans))
            {
                selIds = [.. ans.OptionIds];
                selOther = ans.Other;
            }
            else if (!string.IsNullOrWhiteSpace(topSelectedOptionId))
            {
                if (opts.Any(o => o.Id == topSelectedOptionId))
                    selIds = [topSelectedOptionId];
                else if (topSelectedOptionId.Contains(':'))
                {
                    int colon = topSelectedOptionId.IndexOf(':');
                    try { selOther = SanitizeMultiline(Uri.UnescapeDataString(topSelectedOptionId[(colon + 1)..]), 500); } catch { }
                }
            }
            parsedQuestions.Add(new SessionPromptQuestion(
                cleanQid,
                SanitizeOneLine(cleanQ, 120),
                cleanQ.Length > 0 ? cleanQ : "等待方案确认",
                false,
                !string.IsNullOrWhiteSpace(topFreeTextQid),
                true,
                opts,
                selIds,
                selOther));
        }

        var firstQ = parsedQuestions.Count > 0 ? parsedQuestions[0] : null;
        fallbackDetail = firstQ != null && !string.IsNullOrWhiteSpace(firstQ.Question) ? firstQ.Question : "等待权限或方案确认";
        fallbackOutput = firstQ != null
            ? string.Join("\n", firstQ.Options.Select((o, i) => $"{i + 1}. {(o.Recommended ? "[推荐] " : "")}{o.Label}"))
            : "";

        return new SessionInteractivePrompt(
            "question",
            itemId ?? "",
            revision,
            resolved,
            fallbackDetail,
            "",
            [.. parsedQuestions]);
    }

    static readonly Regex AntigravityAnswerLineRegex =
        new(@"^\s*A(\d+)\s*:\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
    static readonly Regex CodexAsyncQuestionReplyRegex =
        new(@"<send_user_message_question_reply\b[^>]*>([\s\S]*?)</send_user_message_question_reply>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal sealed record CodexAsyncQuestionReplyItem(int QuestionIndex, string Question, string Answer);

    static bool IsCodexAsyncAcceptedOutput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string t = raw.Trim();
        if (!t.StartsWith('{') || !t.EndsWith('}') || t.Length > 80) return false;
        try
        {
            using var doc = JsonDocument.Parse(t);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            int propCount = 0;
            bool accepted = false;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                propCount++;
                if (p.Name == "accepted" && p.Value.ValueKind == JsonValueKind.True)
                    accepted = true;
            }
            return accepted && propCount == 1;
        }
        catch
        {
            return false;
        }
    }

    static bool TryParseCodexQuestionItemId(string? questionItemId, out string callId, out int questionIndex)
    {
        callId = "";
        questionIndex = -1;
        if (string.IsNullOrWhiteSpace(questionItemId)) return false;
        string trimmed = questionItemId.Trim();
        if (!trimmed.StartsWith('[')) return false;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() < 3)
                return false;
            var arr = doc.RootElement;
            if (arr[1].ValueKind == JsonValueKind.String)
                callId = (arr[1].GetString() ?? "").Trim();
            if (arr[2].ValueKind == JsonValueKind.Number && arr[2].TryGetInt32(out int idx) && idx >= 0)
                questionIndex = idx;
            return !string.IsNullOrWhiteSpace(callId) || questionIndex >= 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryParseCodexAsyncQuestionReply(
        string? raw,
        out string? callId,
        out List<CodexAsyncQuestionReplyItem> items,
        out string rawJsonArray)
    {
        callId = null;
        items = [];
        rawJsonArray = "";
        if (string.IsNullOrWhiteSpace(raw) ||
            !raw.Contains("<send_user_message_question_reply", StringComparison.OrdinalIgnoreCase))
            return false;

        var match = CodexAsyncQuestionReplyRegex.Match(raw);
        if (!match.Success) return false;
        string inner = match.Groups[1].Value.Trim();
        rawJsonArray = inner;
        if (!inner.StartsWith('[')) return true;
        try
        {
            using var doc = JsonDocument.Parse(inner);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return true;
            int seq = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                int qIdx = seq;
                if (TryGetString(el, "questionItemId", out var qItemId) &&
                    TryParseCodexQuestionItemId(qItemId, out var parsedCallId, out var parsedIdx))
                {
                    if (string.IsNullOrWhiteSpace(callId) && !string.IsNullOrWhiteSpace(parsedCallId))
                        callId = parsedCallId;
                    if (parsedIdx >= 0) qIdx = parsedIdx;
                }
                TryGetString(el, "question", out var question);
                TryGetString(el, "answer", out var answer);
                string cleanQ = SanitizeMultiline(question ?? "", 500);
                string cleanA = SanitizeMultiline(answer ?? "", 500);
                if (cleanQ.Length > 0 || cleanA.Length > 0)
                    items.Add(new CodexAsyncQuestionReplyItem(qIdx, cleanQ, cleanA));
                seq++;
            }
        }
        catch { }
        return true;
    }

    static SessionInteractivePrompt BuildPromptFromCodexAsyncReply(
        string itemId,
        List<CodexAsyncQuestionReplyItem> replyItems,
        out string fallbackDetail,
        out string fallbackOutput)
    {
        var questions = new List<SessionPromptQuestion>(replyItems.Count);
        for (int idx = 0; idx < replyItems.Count; idx++)
        {
            var r = replyItems[idx];
            string qText = r.Question.Length > 0 ? r.Question : $"问题 {idx + 1}";
            string header = SanitizeOneLine(qText, 120);
            questions.Add(new SessionPromptQuestion(
                $"q{r.QuestionIndex + 1}",
                header,
                qText,
                false,
                true,
                true,
                [],
                [],
                r.Answer));
        }
        if (questions.Count == 0)
            questions.Add(new SessionPromptQuestion("q1", "已提交回答", "已提交回答", false, true, true, [], []));
        fallbackDetail = questions[0].Question;
        fallbackOutput = string.Join("\n", replyItems.Select((r, i) =>
            string.IsNullOrWhiteSpace(r.Answer) ? "" : $"{i + 1}. {r.Answer}").Where(s => s.Length > 0));
        return new SessionInteractivePrompt("question", itemId, 1, true, fallbackDetail, "", [.. questions]);
    }

    static string FormatCodexAsyncReplyPlainText(List<CodexAsyncQuestionReplyItem> items)
    {
        if (items.Count == 0) return "";
        if (items.Count == 1)
        {
            var r = items[0];
            return string.IsNullOrWhiteSpace(r.Question) ? r.Answer : $"{r.Question}\n回答：{r.Answer}";
        }
        var lines = new List<string>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var r = items[i];
            if (string.IsNullOrWhiteSpace(r.Answer)) continue;
            string head = SanitizeOneLine(r.Question, 36);
            lines.Add(head.Length > 0 ? $"{i + 1}. {head}：{r.Answer}" : $"{i + 1}. {r.Answer}");
        }
        return string.Join("\n", lines);
    }

    static SessionPromptOption[] ParseFlexibleOptionsArray(JsonElement arr)
    {
        var list = new List<SessionPromptOption>();
        int idx = 1;
        foreach (var opt in arr.EnumerateArray())
        {
            if (opt.ValueKind == JsonValueKind.String)
            {
                string raw = opt.GetString() ?? "";
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var (cleanLbl, cleanDesc, rec) = ParsePromptOptionText(raw, "");
                if (string.IsNullOrWhiteSpace(cleanLbl)) continue;
                list.Add(new SessionPromptOption($"o{idx}", cleanLbl, cleanDesc, rec));
                idx++;
                continue;
            }
            if (opt.ValueKind != JsonValueKind.Object) continue;
            TryGetString(opt, "id", out var oid);
            if (string.IsNullOrWhiteSpace(oid)) TryGetString(opt, "value", out oid);
            TryGetString(opt, "label", out var olbl);
            if (string.IsNullOrWhiteSpace(olbl)) TryGetString(opt, "title", out olbl);
            if (string.IsNullOrWhiteSpace(olbl)) TryGetString(opt, "text", out olbl);
            if (string.IsNullOrWhiteSpace(olbl)) TryGetString(opt, "name", out olbl);
            if (string.IsNullOrWhiteSpace(olbl)) continue;
            TryGetString(opt, "description", out var odesc);
            if (string.IsNullOrWhiteSpace(odesc)) TryGetString(opt, "detail", out odesc);
            if (string.IsNullOrWhiteSpace(odesc)) TryGetString(opt, "subtitle", out odesc);
            TryGetString(opt, "intent", out var intent);
            var (cleanLabel, cleanDescription, recFromPrefix) = ParsePromptOptionText(olbl, odesc ?? "");
            bool explicitRec = opt.TryGetProperty("recommended", out var recEl) && recEl.ValueKind == JsonValueKind.True;
            list.Add(new SessionPromptOption(
                string.IsNullOrWhiteSpace(oid) ? $"o{idx}" : oid,
                cleanLabel,
                cleanDescription,
                recFromPrefix || explicitRec,
                intent ?? ""));
            idx++;
        }
        return [.. list];
    }

    static bool TryMatchOptionByAnswerText(SessionPromptOption[] options, string rawAnswer, out string matchedId)
    {
        matchedId = "";
        string trimmed = rawAnswer.Trim();
        if (trimmed.Length == 0 || options.Length == 0) return false;
        var (normLabel, normDesc, _) = ParsePromptOptionText(trimmed, "");
        string normFull = string.IsNullOrWhiteSpace(normDesc) ? normLabel : $"{normLabel} — {normDesc}";
        foreach (var o in options)
        {
            if (string.Equals(o.Id, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.Label, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.Label, normLabel, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(o.Label, normFull, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(o.Description) &&
                 string.Equals($"{o.Label} — {o.Description}", normFull, StringComparison.OrdinalIgnoreCase)))
            {
                matchedId = o.Id;
                return true;
            }
        }
        return false;
    }

    static SessionPromptQuestion ApplyAnswerStringsToQuestion(SessionPromptQuestion q, IEnumerable<string> rawAnswers)
    {
        var selIds = new List<string>(q.SelectedOptionIds);
        var otherParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(q.SelectedOther)) otherParts.Add(q.SelectedOther);

        foreach (var raw in rawAnswers)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0) continue;
            if (TryMatchOptionByAnswerText(q.Options, trimmed, out var matchedId))
            {
                if (!selIds.Contains(matchedId, StringComparer.Ordinal))
                    selIds.Add(matchedId);
                continue;
            }
            if (q.MultiSelect)
            {
                var parts = trimmed.Split([", ", "、", "; ", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length > 1)
                {
                    bool anyMatched = false;
                    var unmatched = new List<string>();
                    foreach (var part in parts)
                    {
                        if (TryMatchOptionByAnswerText(q.Options, part, out var subId))
                        {
                            anyMatched = true;
                            if (!selIds.Contains(subId, StringComparer.Ordinal))
                                selIds.Add(subId);
                        }
                        else
                        {
                            unmatched.Add(part);
                        }
                    }
                    if (anyMatched)
                    {
                        if (unmatched.Count > 0) otherParts.Add(string.Join("、", unmatched));
                        continue;
                    }
                }
            }
            var (cleanLbl, cleanDesc, _) = ParsePromptOptionText(trimmed, "");
            string clean = string.IsNullOrWhiteSpace(cleanDesc) ? cleanLbl : $"{cleanLbl} — {cleanDesc}";
            if (!string.IsNullOrWhiteSpace(clean))
                otherParts.Add(clean);
        }

        return q with
        {
            SelectedOptionIds = [.. selIds],
            SelectedOther = SanitizeMultiline(string.Join("、", otherParts), 500)
        };
    }

    static SessionPromptQuestion[] ApplyRawAnswersToQuestions(List<SessionPromptQuestion> questions, string? rawAnswerText)
    {
        if (questions.Count == 0 || string.IsNullOrWhiteSpace(rawAnswerText) || IsCodexAsyncAcceptedOutput(rawAnswerText))
            return [.. questions];

        var result = questions.ToArray();
        string trimmed = rawAnswerText.Trim();

        // 1. JSON tool output formats (Codex request_user_input / request_user_input_async, WorkBuddy, DeepSeek)
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                JsonElement ansNode = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("answers", out var aEl) ? aEl : root;

                if (ansNode.ValueKind == JsonValueKind.Object)
                {
                    bool matchedAny = false;
                    for (int i = 0; i < result.Length; i++)
                    {
                        var q = result[i];
                        if (!ansNode.TryGetProperty(q.Id, out var qAns) &&
                            !ansNode.TryGetProperty($"q{i + 1}", out qAns) &&
                            !ansNode.TryGetProperty(q.Question, out qAns))
                            continue;
                        matchedAny = true;
                        var vals = ExtractAnswerStrings(qAns);
                        result[i] = ApplyAnswerStringsToQuestion(q, vals);
                    }
                    if (matchedAny) return result;
                }
                else if (ansNode.ValueKind == JsonValueKind.Array)
                {
                    bool matchedAny = false;
                    int idx = 0;
                    foreach (var item in ansNode.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object)
                        {
                            int targetIdx = -1;
                            if (TryGetString(item, "questionItemId", out var qItemId) &&
                                TryParseCodexQuestionItemId(qItemId, out _, out int parsedIdx) &&
                                parsedIdx >= 0 && parsedIdx < result.Length)
                            {
                                targetIdx = parsedIdx;
                            }
                            if (targetIdx < 0 && TryGetString(item, "questionId", out var qid) && !string.IsNullOrWhiteSpace(qid))
                            {
                                targetIdx = Array.FindIndex(result, q => string.Equals(q.Id, qid, StringComparison.Ordinal));
                            }
                            if (targetIdx < 0 && TryGetString(item, "question", out var qTitle) && !string.IsNullOrWhiteSpace(qTitle))
                            {
                                string cleanTitle = SanitizeMultiline(qTitle, 500);
                                targetIdx = Array.FindIndex(result, q => string.Equals(q.Question, cleanTitle, StringComparison.Ordinal));
                            }
                            if (targetIdx < 0) targetIdx = idx;

                            if (targetIdx >= 0 && targetIdx < result.Length)
                            {
                                matchedAny = true;
                                var vals = new List<string>();
                                if (item.TryGetProperty("optionIds", out var oids) && oids.ValueKind == JsonValueKind.Array)
                                    foreach (var o in oids.EnumerateArray()) if (o.ValueKind == JsonValueKind.String) vals.Add(o.GetString() ?? "");
                                if (item.TryGetProperty("answers", out var arr))
                                    vals.AddRange(ExtractAnswerStrings(arr));
                                if (TryGetString(item, "answer", out var singleAns)) vals.Add(singleAns);
                                if (TryGetString(item, "other", out var otherAns)) vals.Add(otherAns);
                                result[targetIdx] = ApplyAnswerStringsToQuestion(result[targetIdx], vals);
                            }
                        }
                        else if (item.ValueKind == JsonValueKind.String && idx < result.Length)
                        {
                            matchedAny = true;
                            result[idx] = ApplyAnswerStringsToQuestion(result[idx], [item.GetString() ?? ""]);
                        }
                        idx++;
                    }
                    if (matchedAny) return result;
                }
            }
            catch { }
        }

        // 2. Antigravity GENERIC step lines: "A1: ...\nA2: ..."
        var matches = AntigravityAnswerLineRegex.Matches(trimmed);
        if (matches.Count > 0)
        {
            foreach (Match m in matches)
            {
                if (int.TryParse(m.Groups[1].Value, out int oneBased) && oneBased >= 1 && oneBased <= result.Length)
                {
                    result[oneBased - 1] = ApplyAnswerStringsToQuestion(result[oneBased - 1], [m.Groups[2].Value]);
                }
            }
            return result;
        }

        // 3. Single-question plain text fallback
        if (result.Length == 1)
        {
            result[0] = ApplyAnswerStringsToQuestion(result[0], [trimmed]);
        }
        return result;
    }

    static List<string> ExtractAnswerStrings(JsonElement el)
    {
        var list = new List<string>();
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                if (!string.IsNullOrWhiteSpace(el.GetString())) list.Add(el.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var it in el.EnumerateArray())
                    if (it.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(it.GetString()))
                        list.Add(it.GetString()!);
                break;
            case JsonValueKind.Object:
                if (el.TryGetProperty("answers", out var inner)) list.AddRange(ExtractAnswerStrings(inner));
                if (el.TryGetProperty("optionIds", out var oids)) list.AddRange(ExtractAnswerStrings(oids));
                if (TryGetString(el, "answer", out var a) && !string.IsNullOrWhiteSpace(a)) list.Add(a);
                if (TryGetString(el, "value", out var v) && !string.IsNullOrWhiteSpace(v)) list.Add(v);
                if (TryGetString(el, "other", out var o) && !string.IsNullOrWhiteSpace(o)) list.Add(o);
                break;
        }
        return list;
    }

    static SessionInteractivePrompt? TryParseQuestionsArrayPrompt(
        string itemId,
        JsonElement questionsArray,
        bool resolved,
        string? rawAnswerText,
        out string fallbackDetail,
        out string fallbackOutput)
    {
        fallbackDetail = "";
        fallbackOutput = "";
        if (questionsArray.ValueKind != JsonValueKind.Array || questionsArray.GetArrayLength() == 0)
            return null;

        var parsed = new List<SessionPromptQuestion>();
        int qIdx = 1;
        foreach (var qEl in questionsArray.EnumerateArray())
        {
            if (qEl.ValueKind == JsonValueKind.String)
            {
                string qt = SanitizeMultiline(qEl.GetString() ?? "", 500);
                if (qt.Length == 0) continue;
                parsed.Add(new SessionPromptQuestion($"q{qIdx}", SanitizeOneLine(qt, 120), qt, false, true, true, [], []));
                qIdx++;
                continue;
            }
            if (qEl.ValueKind != JsonValueKind.Object) continue;
            TryGetString(qEl, "id", out var qid);
            string cleanQid = string.IsNullOrWhiteSpace(qid) ? $"q{qIdx}" : qid;
            TryGetString(qEl, "question", out var qText);
            if (string.IsNullOrWhiteSpace(qText)) TryGetString(qEl, "prompt", out qText);
            if (string.IsNullOrWhiteSpace(qText)) TryGetString(qEl, "text", out qText);
            if (string.IsNullOrWhiteSpace(qText)) TryGetString(qEl, "title", out qText);
            TryGetString(qEl, "header", out var header);
            bool multi = (qEl.TryGetProperty("multiSelect", out var ms1) && ms1.ValueKind == JsonValueKind.True) ||
                         (qEl.TryGetProperty("is_multi_select", out var ms2) && ms2.ValueKind == JsonValueKind.True) ||
                         (qEl.TryGetProperty("multi_select", out var ms3) && ms3.ValueKind == JsonValueKind.True);
            bool allowOther = true;
            if (qEl.TryGetProperty("allowOther", out var ao1) && ao1.ValueKind == JsonValueKind.False) allowOther = false;
            else if (qEl.TryGetProperty("allow_other", out var ao2) && ao2.ValueKind == JsonValueKind.False) allowOther = false;
            else if (qEl.TryGetProperty("isOther", out var ao3) && ao3.ValueKind == JsonValueKind.False) allowOther = false;
            bool skippable = !(qEl.TryGetProperty("skippable", out var skEl) && skEl.ValueKind == JsonValueKind.False);
            var opts = qEl.TryGetProperty("options", out var oArr) && oArr.ValueKind == JsonValueKind.Array
                ? ParseFlexibleOptionsArray(oArr)
                : [];
            string cleanQ = SanitizeMultiline(qText ?? header ?? "", 500);
            if (cleanQ.Length == 0 && opts.Length == 0) continue;
            string cleanH = SanitizeOneLine(string.IsNullOrWhiteSpace(header) ? cleanQ : header, 120);
            parsed.Add(new SessionPromptQuestion(cleanQid, cleanH, cleanQ.Length > 0 ? cleanQ : "等待方案确认", multi, allowOther, skippable, opts, []));
            qIdx++;
        }

        if (parsed.Count == 0) return null;
        var finalQuestions = resolved
            ? ApplyRawAnswersToQuestions(parsed, rawAnswerText)
            : [.. parsed];
        var firstQ = finalQuestions[0];
        fallbackDetail = firstQ.Question;
        fallbackOutput = string.Join("\n", firstQ.Options.Select((o, i) => $"{i + 1}. {(o.Recommended ? "[推荐] " : "")}{o.Label}"));
        return new SessionInteractivePrompt("question", itemId, 1, resolved, firstQ.Question, "", finalQuestions);
    }

    static SessionInteractivePrompt? TryParseToolQuestionPrompt(
        string itemId,
        JsonElement argsOrInput,
        bool resolved,
        string? rawAnswerText,
        out string fallbackDetail,
        out string fallbackOutput)
    {
        fallbackDetail = "";
        fallbackOutput = "";

        if (argsOrInput.ValueKind == JsonValueKind.String)
        {
            string raw = (argsOrInput.GetString() ?? "").Trim();
            if (raw.StartsWith('{') || raw.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    return TryParseToolQuestionPrompt(itemId, doc.RootElement, resolved, rawAnswerText, out fallbackDetail, out fallbackOutput);
                }
                catch { }
            }
            if (raw.Length == 0) return null;
            string clean = SanitizeMultiline(raw, 500);
            var single = new List<SessionPromptQuestion>
            {
                new("q1", SanitizeOneLine(clean, 120), clean, false, true, true, [], [])
            };
            var finalQ = resolved ? ApplyRawAnswersToQuestions(single, rawAnswerText) : [.. single];
            fallbackDetail = clean;
            return new SessionInteractivePrompt("question", itemId, 1, resolved, clean, "", finalQ);
        }

        if (argsOrInput.ValueKind == JsonValueKind.Array)
            return TryParseQuestionsArrayPrompt(itemId, argsOrInput, resolved, rawAnswerText, out fallbackDetail, out fallbackOutput);

        if (argsOrInput.ValueKind != JsonValueKind.Object) return null;

        if (argsOrInput.TryGetProperty("questions", out var qsEl))
        {
            if (qsEl.ValueKind == JsonValueKind.Array)
                return TryParseQuestionsArrayPrompt(itemId, qsEl, resolved, rawAnswerText, out fallbackDetail, out fallbackOutput);
            if (qsEl.ValueKind == JsonValueKind.String)
            {
                string rawQs = (qsEl.GetString() ?? "").Trim();
                if (rawQs.StartsWith('['))
                {
                    try
                    {
                        using var qDoc = JsonDocument.Parse(rawQs);
                        return TryParseQuestionsArrayPrompt(itemId, qDoc.RootElement, resolved, rawAnswerText, out fallbackDetail, out fallbackOutput);
                    }
                    catch { }
                }
            }
        }

        // Single-question object form: { question, options, multiSelect, ... }
        TryGetString(argsOrInput, "question", out var qText);
        if (string.IsNullOrWhiteSpace(qText)) TryGetString(argsOrInput, "prompt", out qText);
        if (string.IsNullOrWhiteSpace(qText)) TryGetString(argsOrInput, "title", out qText);
        var opts = argsOrInput.TryGetProperty("options", out var oArr) && oArr.ValueKind == JsonValueKind.Array
            ? ParseFlexibleOptionsArray(oArr)
            : [];
        string cleanQ = SanitizeMultiline(qText ?? "", 500);
        if (cleanQ.Length == 0 && opts.Length == 0) return null;
        bool multi = (argsOrInput.TryGetProperty("multiSelect", out var ms1) && ms1.ValueKind == JsonValueKind.True) ||
                     (argsOrInput.TryGetProperty("is_multi_select", out var ms2) && ms2.ValueKind == JsonValueKind.True);
        var singleList = new List<SessionPromptQuestion>
        {
            new("q1", SanitizeOneLine(cleanQ, 120), cleanQ.Length > 0 ? cleanQ : "等待方案确认", multi, true, true, opts, [])
        };
        var resolvedQs = resolved ? ApplyRawAnswersToQuestions(singleList, rawAnswerText) : [.. singleList];
        fallbackDetail = resolvedQs[0].Question;
        fallbackOutput = string.Join("\n", resolvedQs[0].Options.Select((o, i) => $"{i + 1}. {(o.Recommended ? "[推荐] " : "")}{o.Label}"));
        return new SessionInteractivePrompt("question", itemId, 1, resolved, fallbackDetail, "", resolvedQs);
    }

    static string MapApprovalDecisionToOptionId(string? rawDecision)
    {
        string d = (rawDecision ?? "").Trim().ToLowerInvariant();
        if (d.Length == 0) return "";
        if (d is "allow_always" or "allowforsession" or "acceptforsession" or "session" or "always" or "approved_for_session")
            return "allowForSession";
        if (d is "allow" or "allow_once" or "approved" or "approve" or "accept" or "accepted" or "once" or "yes" or "true")
            return "allow";
        if (d is "deny" or "denied" or "reject" or "rejected" or "reject_once" or "decline" or "declined" or "cancel" or "cancelled" or "no" or "false")
            return "deny";
        return "";
    }

    static SessionInteractivePrompt BuildApprovalPrompt(
        string itemId,
        string title,
        string description,
        bool resolved,
        string? rawDecision,
        out string fallbackOutput)
    {
        SessionPromptOption[] options =
        [
            new("allow", "允许", "", true, "allow_once"),
            new("allowForSession", "本会话允许", "", false, "allow_always"),
            new("deny", "拒绝", "", false, "reject_once")
        ];
        string selectedId = resolved ? MapApprovalDecisionToOptionId(rawDecision) : "";
        string[] selIds = selectedId.Length > 0 ? [selectedId] : [];
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "需要确认操作" : SanitizeOneLine(title, 200);
        string cleanDesc = SanitizeMultiline(description, 500);
        var q = new SessionPromptQuestion("a1", cleanTitle, cleanDesc.Length > 0 ? cleanDesc : cleanTitle, false, false, false, options, selIds);
        fallbackOutput = string.Join("\n", options.Select((o, i) => $"{i + 1}. {o.Label}"));
        return new SessionInteractivePrompt("approval", itemId, 1, resolved, cleanTitle, cleanDesc, [q]);
    }

    static int ComputeAdaptiveTailBytes(string filter, int limit, long fileLen, int pass)
    {
        if (pass > 0)
        {
            long expanded = Math.Min(fileLen > 0 ? fileLen : 24L * 1024 * 1024, 24L * 1024 * 1024);
            return (int)Math.Clamp(expanded, 8 * 1024 * 1024, 24 * 1024 * 1024);
        }
        return filter switch
        {
            "chat" => Math.Clamp(limit * 64 * 1024, 3 * 1024 * 1024, 16 * 1024 * 1024),
            "tools" => Math.Clamp(limit * 32 * 1024, 1024 * 1024, 12 * 1024 * 1024),
            _ => Math.Clamp(limit * 16 * 1024, 512 * 1024, 6 * 1024 * 1024)
        };
    }

    static List<SessionActivityEntry> ReadCodexEntries(string? rolloutPath, int limit, string filter, List<SessionFileDiff> outFiles, out bool hasMore)
    {
        hasMore = false;
        List<SessionActivityEntry> items = [];
        if (string.IsNullOrWhiteSpace(rolloutPath) || !File.Exists(rolloutPath)) return items;
        long fileLen = 0;
        try { fileLen = new FileInfo(rolloutPath).Length; } catch { }
        int desiredMin = Math.Min(limit, 12);

        for (int pass = 0; pass < 2; pass++)
        {
            items.Clear();
            outFiles.Clear();
            var diffAcc = new FileDiffAccumulator();
            int tailBytes = ComputeAdaptiveTailBytes(filter, limit, fileLen, pass);
            bool fileTrimmed = fileLen > tailBytes;
            var lines = ReadTailLines(rolloutPath, tailBytes);
            var outputsByCall = new Dictionary<string, string>(StringComparer.Ordinal);
            var asyncQuestionCalls = new Dictionary<string, int>(StringComparer.Ordinal);
            var asyncRepliesByCall = new Dictionary<string, (int LineIdx, string RawJson, List<CodexAsyncQuestionReplyItem> Items)>(StringComparer.Ordinal);
            int latestActivityLine = -1;
            int latestTurnEndLine = -1;

            // Pass 1: map call_id -> output snippet, link request_user_input_async replies, track turn boundaries, and collect file diffs chronologically
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    TryGetString(root, "type", out var envType);
                    if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                    TryGetString(p, "type", out var pt);
                    if (pt is "function_call_output" or "custom_tool_call_output" &&
                        TryGetString(p, "call_id", out var cid) && !string.IsNullOrWhiteSpace(cid))
                    {
                        string output = p.TryGetProperty("output", out var oEl) ? ExtractTextValue(oEl, 1200) : "";
                        if (!string.IsNullOrWhiteSpace(output)) outputsByCall[cid] = output;
                        if (!(asyncQuestionCalls.ContainsKey(cid) && IsCodexAsyncAcceptedOutput(output)))
                            latestActivityLine = i;
                    }
                    else if (pt is "function_call" or "custom_tool_call")
                    {
                        TryGetString(p, "name", out var name);
                        if (string.Equals(name, "request_user_input_async", StringComparison.OrdinalIgnoreCase) &&
                            TryGetString(p, "call_id", out var asyncCid) && !string.IsNullOrWhiteSpace(asyncCid))
                        {
                            asyncQuestionCalls[asyncCid] = i;
                        }
                        if (ClassifyToolKind(name) == "edit")
                        {
                            if (p.TryGetProperty("arguments", out var argsEl)) diffAcc.CollectFromToolCall(name, argsEl);
                            else if (p.TryGetProperty("input", out var inpEl)) diffAcc.CollectFromToolCall(name, inpEl);
                        }
                        if (ClassifyToolKind(name) != "question")
                            latestActivityLine = i;
                    }
                    else if (pt == "message" && TryGetString(p, "role", out var role) && role is "assistant" or "user")
                    {
                        if (role == "user" && p.TryGetProperty("content", out var cEl))
                        {
                            string rawUser = ExtractTextValue(cEl, 12000);
                            if (TryParseCodexAsyncQuestionReply(rawUser, out var replyCallId, out var replyItems, out var replyJson))
                            {
                                if (!string.IsNullOrWhiteSpace(replyCallId))
                                    asyncRepliesByCall[replyCallId] = (i, replyJson, replyItems);
                                continue;
                            }
                        }
                        latestActivityLine = i;
                    }
                    else if (envType == "event_msg" &&
                             pt is "task_complete" or "turn_aborted" or "task_aborted" or "task_failed" or "item_completed" or "exec_command_begin" or "patch_apply_begin" or "user_message")
                    {
                        if (pt is "task_complete" or "turn_aborted" or "task_aborted" or "task_failed")
                            latestTurnEndLine = i;
                        latestActivityLine = i;
                    }
                }
                catch { }
            }
            outFiles.AddRange(diffAcc.Build());

            var emittedAsyncCallIds = new HashSet<string>(StringComparer.Ordinal);
            var deferredAsyncFallbacks = new List<(string CallId, long Ts, int InsertIndex, List<CodexAsyncQuestionReplyItem> Items)>();

            // Pass 2: walk newest -> oldest
            for (int i = lines.Count - 1; i >= 0 && items.Count < limit; i--)
            {
                var line = lines[i];
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    long ts = TryGetString(root, "timestamp", out var tsStr) &&
                              DateTimeOffset.TryParse(tsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                        ? dto.ToUnixTimeMilliseconds() : 0;
                    TryGetString(root, "type", out var envType);
                    if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                    TryGetString(p, "type", out var pt);

                    if (envType == "response_item")
                    {
                        if (pt is "function_call" or "custom_tool_call")
                        {
                            TryGetString(p, "name", out var name);
                            string itemKind = ClassifyToolKind(name);
                            if (!MatchesFilter(itemKind, filter)) continue;
                            TryGetString(p, "call_id", out var cid);
                            TryGetString(p, "status", out var st);
                            JsonElement argsOrInput = p.TryGetProperty("arguments", out var argsEl)
                                ? argsEl
                                : p.TryGetProperty("input", out var inpEl) ? inpEl : default;
                            outputsByCall.TryGetValue(cid ?? "", out var outText);

                            if (itemKind == "question")
                            {
                                bool isAsyncQ = string.Equals(name, "request_user_input_async", StringComparison.OrdinalIgnoreCase);
                                bool hasAsyncReply = isAsyncQ && !string.IsNullOrWhiteSpace(cid) &&
                                    asyncRepliesByCall.TryGetValue(cid, out var asyncReply);
                                bool resolved = isAsyncQ
                                    ? (hasAsyncReply || latestTurnEndLine > i)
                                    : (!string.IsNullOrWhiteSpace(outText) || latestActivityLine > i);
                                string? answerSource = isAsyncQ
                                    ? (hasAsyncReply ? asyncRepliesByCall[cid!].RawJson : null)
                                    : outText;
                                string itemId = isAsyncQ
                                    ? (!string.IsNullOrWhiteSpace(cid) ? $"codex-asyncq-{cid}" : $"codex-asyncq-{i}")
                                    : (!string.IsNullOrWhiteSpace(cid) ? $"codex-q-{cid}" : $"codex-q-{i}");
                                var prompt = TryParseToolQuestionPrompt(itemId, argsOrInput, resolved, answerSource, out var fbDetail, out var fbOutput);
                                if (prompt != null)
                                {
                                    if (isAsyncQ && !string.IsNullOrWhiteSpace(cid))
                                        emittedAsyncCallIds.Add(cid);
                                    items.Add(new SessionActivityEntry(
                                        "question",
                                        resolved ? "已确认" : "待确认",
                                        fbDetail,
                                        fbOutput,
                                        resolved ? "done" : "waiting",
                                        ts,
                                        prompt));
                                    continue;
                                }
                            }

                            string detail = argsOrInput.ValueKind != JsonValueKind.Undefined ? ExtractToolDetail(name, argsOrInput) : "";
                            string cleanOut = CleanCodexToolOutput(name, outText ?? "");
                            string title = itemKind switch
                            {
                                "command" => "执行命令",
                                "edit" => "编辑文件",
                                "question" => "待确认",
                                _ when string.Equals(name, "automation_run", StringComparison.OrdinalIgnoreCase) => "定时巡检触发",
                                _ when string.Equals(name, "automation_update", StringComparison.OrdinalIgnoreCase) => "更新定时巡检",
                                _ => string.IsNullOrWhiteSpace(name) ? "工具调用" : name
                            };
                            items.Add(new SessionActivityEntry(itemKind, title, detail, SanitizeMultiline(cleanOut, 320), NormalizeStatus(st), ts));
                        }
                        else if (pt == "message" && TryGetString(p, "role", out var role) && role is "assistant" or "user")
                        {
                            string msgKind = role == "user" ? "user" : "message";
                            if (role == "user")
                            {
                                string rawText = p.TryGetProperty("content", out var cEl) ? ExtractTextValue(cEl, 12000) : "";
                                if (TryParseCodexAsyncQuestionReply(rawText, out var rCallId, out var rItems, out _))
                                {
                                    if (!MatchesFilter("question", filter) || rItems.Count == 0) continue;
                                    if (!string.IsNullOrWhiteSpace(rCallId) && asyncQuestionCalls.ContainsKey(rCallId))
                                    {
                                        deferredAsyncFallbacks.Add((rCallId, ts, items.Count, rItems));
                                    }
                                    else
                                    {
                                        string fbId = !string.IsNullOrWhiteSpace(rCallId) ? $"codex-asyncq-{rCallId}" : $"codex-asyncq-reply-{i}";
                                        var replyPrompt = BuildPromptFromCodexAsyncReply(fbId, rItems, out var fbDet, out var fbOut);
                                        items.Add(new SessionActivityEntry("question", "已确认", fbDet, fbOut, "done", ts, replyPrompt));
                                    }
                                    continue;
                                }
                                if (!MatchesFilter(msgKind, filter)) continue;
                                string text = CleanCodexUserPrompt(rawText.Length > 4000 ? SanitizeMultiline(rawText, 4000) : rawText);
                                if (!string.IsNullOrWhiteSpace(text))
                                    items.Add(new SessionActivityEntry(msgKind, "我", text, "", "done", ts));
                            }
                            else
                            {
                                if (!MatchesFilter(msgKind, filter)) continue;
                                string text = p.TryGetProperty("content", out var cEl) ? ExtractTextValue(cEl, 4000) : "";
                                (string entryTitle, text) = FormatCodexAssistantMessage(text);
                                if (!string.IsNullOrWhiteSpace(text))
                                    items.Add(new SessionActivityEntry(msgKind, entryTitle, text, "", "done", ts));
                            }
                        }
                    }
                    else if (envType == "event_msg" && pt is "exec_approval_request" or "apply_patch_approval_request")
                    {
                        if (!MatchesFilter("question", filter)) continue;
                        string cmd = p.TryGetProperty("command", out var cmdEl) ? ExtractTextValue(cmdEl, 360) : "";
                        TryGetString(p, "reason", out var reason);
                        TryGetString(p, "cwd", out var cwd);
                        var descParts = new List<string>();
                        if (!string.IsNullOrWhiteSpace(cmd)) descParts.Add(cmd);
                        if (!string.IsNullOrWhiteSpace(reason)) descParts.Add(reason);
                        if (!string.IsNullOrWhiteSpace(cwd)) descParts.Add($"目录：{cwd}");
                        string title = pt == "apply_patch_approval_request" ? "应用文件修改？" : "执行终端命令？";
                        string desc = string.Join("\n", descParts);
                        bool resolved = latestActivityLine > i;
                        TryGetString(p, "call_id", out var aid);
                        string itemId = !string.IsNullOrWhiteSpace(aid) ? $"codex-approval-{aid}" : $"codex-approval-{i}";
                        var prompt = BuildApprovalPrompt(itemId, title, desc, resolved, null, out var fbOut);
                        items.Add(new SessionActivityEntry(
                            "question",
                            resolved ? "已处理审批" : "需要审批",
                            title,
                            desc.Length > 0 ? desc : fbOut,
                            resolved ? "done" : "waiting",
                            ts,
                            prompt));
                    }
                    else if (envType == "event_msg" && pt == "request_user_input")
                    {
                        if (!MatchesFilter("question", filter)) continue;
                        bool resolved = latestActivityLine > i;
                        var prompt = TryParseToolQuestionPrompt($"codex-evq-{i}", p, resolved, null, out var fbDetail, out var fbOut);
                        if (prompt != null)
                        {
                            items.Add(new SessionActivityEntry(
                                "question",
                                resolved ? "已确认" : "待确认",
                                fbDetail,
                                fbOut,
                                resolved ? "done" : "waiting",
                                ts,
                                prompt));
                        }
                    }
                    else if (envType == "event_msg" && pt == "item_completed" &&
                             p.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object &&
                             TryGetString(itemEl, "kind", out var itemKindName) &&
                             itemKindName.Contains("image_gen", StringComparison.OrdinalIgnoreCase) &&
                             TryGetString(itemEl, "id", out var genId) && !string.IsNullOrWhiteSpace(genId))
                    {
                        if (!MatchesFilter("message", filter)) continue;
                        TryGetString(p, "thread_id", out var threadId);
                        string? imgPath = ResolveCodexGeneratedImagePath(threadId, genId);
                        if (!string.IsNullOrWhiteSpace(imgPath))
                            items.Add(new SessionActivityEntry("message", "AI 回复", $"@{imgPath}\nGenerated image", "", "done", ts));
                    }
                }
                catch { }
            }

            // If any <send_user_message_question_reply> had its matching call_id truncated by limit, synthesize its resolved card at its original position.
            if (deferredAsyncFallbacks.Count > 0)
            {
                int inserted = 0;
                foreach (var (fbCallId, fbTs, fbInsertIdx, fbItems) in deferredAsyncFallbacks)
                {
                    if (emittedAsyncCallIds.Contains(fbCallId)) continue;
                    var replyPrompt = BuildPromptFromCodexAsyncReply($"codex-asyncq-{fbCallId}", fbItems, out var fbDet, out var fbOut);
                    int pos = Math.Clamp(fbInsertIdx + inserted, 0, items.Count);
                    items.Insert(pos, new SessionActivityEntry("question", "已确认", fbDet, fbOut, "done", fbTs, replyPrompt));
                    inserted++;
                }
                if (items.Count > limit) items.RemoveRange(limit, items.Count - limit);
            }

            hasMore = items.Count >= limit || fileTrimmed;
            if (pass == 0 && fileTrimmed && items.Count < desiredMin)
                continue;
            break;
        }
        items.Reverse();
        return items;
    }

    static string? ResolveCodexGeneratedImagePath(string? threadId, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        string cleanId = itemId.Trim();
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "generated_images");
        if (!Directory.Exists(baseDir)) return null;
        string[] exts = [".png", ".jpg", ".jpeg", ".webp"];
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            string dir = Path.Combine(baseDir, threadId.Trim());
            foreach (var ext in exts)
            {
                string cand = Path.Combine(dir, cleanId + ext);
                if (File.Exists(cand)) return cand;
            }
        }
        return null;
    }

    static List<SessionActivityEntry> ReadAntigravityEntries(SessionSources sources, string key, int limit, string filter, List<SessionFileDiff> outFiles, out bool hasMore)
    {
        hasMore = false;
        List<SessionActivityEntry> items = [];
        string? path = sources.ResolveAntigravityTranscriptPath(key);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return items;
        long fileLen = 0;
        try { fileLen = new FileInfo(path).Length; } catch { }
        int desiredMin = Math.Min(limit, 12);

        for (int pass = 0; pass < 2; pass++)
        {
            items.Clear();
            outFiles.Clear();
            var diffAcc = new FileDiffAccumulator();
            int tailBytes = ComputeAdaptiveTailBytes(filter, limit, fileLen, pass);
            bool fileTrimmed = fileLen > tailBytes;
            var lines = ReadTailLines(path, tailBytes);
            var questionAnswersByLine = new Dictionary<int, string>();
            int latestMeaningfulTurnLine = -1;
            int pendingAskLine = -1;

            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    TryGetString(root, "type", out var typ);
                    if (typ == "USER_INPUT")
                    {
                        latestMeaningfulTurnLine = i;
                        pendingAskLine = -1;
                    }
                    else if (typ == "GENERIC")
                    {
                        if (pendingAskLine >= 0 && TryGetString(root, "content", out var gText) &&
                            AntigravityAnswerLineRegex.IsMatch(gText))
                        {
                            questionAnswersByLine[pendingAskLine] = gText;
                            latestMeaningfulTurnLine = i;
                            pendingAskLine = -1;
                        }
                    }
                    else if (typ == "PLANNER_RESPONSE")
                    {
                        bool hasAsk = false;
                        if (root.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var tc in calls.EnumerateArray())
                            {
                                TryGetString(tc, "name", out var name);
                                string kind = ClassifyToolKind(name);
                                if (kind == "question") hasAsk = true;
                                if (kind != "edit") continue;
                                if (tc.TryGetProperty("args", out var a0)) diffAcc.CollectFromToolCall(name, a0);
                                else if (tc.TryGetProperty("arguments", out var argsEl)) diffAcc.CollectFromToolCall(name, argsEl);
                                else if (tc.TryGetProperty("input", out var inpEl)) diffAcc.CollectFromToolCall(name, inpEl);
                            }
                        }
                        if (hasAsk)
                        {
                            pendingAskLine = i;
                        }
                        else
                        {
                            latestMeaningfulTurnLine = i;
                            pendingAskLine = -1;
                        }
                    }
                }
                catch { }
            }
            outFiles.AddRange(diffAcc.Build());

            for (int i = lines.Count - 1; i >= 0 && items.Count < limit; i--)
            {
                var line = lines[i];
                if (line.Length == 0 || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    long ts = TryGetString(root, "created_at", out var tsStr) &&
                              DateTimeOffset.TryParse(tsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                        ? dto.ToUnixTimeMilliseconds() : 0;
                    TryGetString(root, "type", out var typ);
                    TryGetString(root, "status", out var st);

                    if (typ == "USER_INPUT")
                    {
                        if (IsQueuedStatus(st)) continue;
                        if (!MatchesFilter("user", filter)) continue;
                        var mediaPaths = new List<string>();
                        var seenMedia = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        void AddMediaPath(string rawUri)
                        {
                            string p = rawUri.Trim().Trim('"');
                            if (p.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                                Uri.TryCreate(p, UriKind.Absolute, out var u) && u.IsFile)
                                p = u.LocalPath;
                            if (p.Length < 3) return;
                            try { p = Path.GetFullPath(p); } catch { }
                            if (seenMedia.Add(p)) mediaPaths.Add(p);
                        }
                        if (root.TryGetProperty("media", out var mediaEl) && mediaEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var m in mediaEl.EnumerateArray())
                            {
                                if (TryGetString(m, "uri", out var uri) && !string.IsNullOrWhiteSpace(uri))
                                    AddMediaPath(uri);
                                else if (TryGetString(m, "path", out var mp) && !string.IsNullOrWhiteSpace(mp))
                                    AddMediaPath(mp);
                            }
                        }

                        TryGetString(root, "content", out var uRaw);
                        string cleaned = CleanAntigravityUserInput(uRaw ?? "");
                        if (mediaPaths.Count == 0 && !string.IsNullOrEmpty(uRaw))
                        {
                            foreach (var p in ExtractAntigravityUploadedImagePaths(uRaw))
                                AddMediaPath(p);
                        }
                        if (mediaPaths.Count > 0)
                        {
                            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\[Image #\d+\]\s*", "").Trim();
                            var parts = new List<string>(mediaPaths.Count + 1);
                            foreach (var p in mediaPaths) parts.Add("@" + p);
                            if (!string.IsNullOrWhiteSpace(cleaned)) parts.Add(cleaned);
                            cleaned = string.Join("\n", parts);
                        }
                        if (!string.IsNullOrWhiteSpace(cleaned))
                            items.Add(new SessionActivityEntry("user", "我", SanitizeMultiline(cleaned, 1800), "", "done", ts));
                    }
                    else if (typ == "PLANNER_RESPONSE")
                    {
                        if (root.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        {
                            for (int j = calls.GetArrayLength() - 1; j >= 0 && items.Count < limit; j--)
                            {
                                var tc = calls[j];
                                TryGetString(tc, "name", out var name);
                                JsonElement toolArgs = tc.TryGetProperty("args", out var a0) ? a0
                                    : tc.TryGetProperty("arguments", out var argsEl) ? argsEl
                                    : tc.TryGetProperty("input", out var inpEl) ? inpEl : default;
                                string itemKind = ClassifyToolKind(name);
                                if (!MatchesFilter(itemKind, filter)) continue;
                                if (itemKind == "question")
                                {
                                    questionAnswersByLine.TryGetValue(i, out var rawAns);
                                    bool resolved = !string.IsNullOrWhiteSpace(rawAns) || latestMeaningfulTurnLine > i;
                                    string stepId = root.TryGetProperty("step_index", out var siEl) && siEl.TryGetInt64(out var si)
                                        ? $"agy-q-{si}-{j}"
                                        : $"agy-q-{i}-{j}";
                                    var prompt = TryParseToolQuestionPrompt(stepId, toolArgs, resolved, rawAns, out var fbDetail, out var fbOut);
                                    if (prompt != null)
                                    {
                                        items.Add(new SessionActivityEntry(
                                            "question",
                                            resolved ? "已确认" : "待确认",
                                            fbDetail,
                                            fbOut,
                                            resolved ? "done" : "waiting",
                                            ts,
                                            prompt));
                                        continue;
                                    }
                                }
                                string detail = toolArgs.ValueKind != JsonValueKind.Undefined ? ExtractToolDetail(name, toolArgs) : "";
                                string title = itemKind switch
                                {
                                    "command" => "执行命令",
                                    "edit" => "编辑文件",
                                    "question" => "提问确认",
                                    _ => string.IsNullOrWhiteSpace(name) ? "工具调用" : name
                                };
                                items.Add(new SessionActivityEntry(itemKind, title, detail, "", NormalizeStatus(st), ts));
                            }
                        }
                        if (MatchesFilter("message", filter) && items.Count < limit && TryGetString(root, "content", out var text) && !string.IsNullOrWhiteSpace(text))
                        {
                            items.Add(new SessionActivityEntry("message", "AI 回复", SanitizeMultiline(text, 4000), "", "done", ts));
                        }
                    }
                    else if (typ == "GENERIC" && root.TryGetProperty("exit_code", out var ecEl) && ecEl.TryGetInt32(out int exitCode))
                    {
                        if (!MatchesFilter("command", filter)) continue;
                        string outText = TryGetString(root, "content", out var cText) ? SanitizeMultiline(cText, 300) : "";
                        items.Add(new SessionActivityEntry("command",
                            exitCode == 0 ? "命令完成 (0)" : $"命令退出 ({exitCode})",
                            outText, "", exitCode == 0 ? "done" : "failed", ts));
                    }
                }
                catch { }
            }

            hasMore = items.Count >= limit || fileTrimmed;
            if (pass == 0 && fileTrimmed && items.Count < desiredMin)
                continue;
            break;
        }
        items.Reverse();
        return items;
    }

    static readonly Regex SystemReminderBlockRegex =
        new(@"<system-reminder\b[^>]*>[\s\S]*?</system-reminder>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    const long AttachCacheMaxBytes = 500L * 1024 * 1024;
    const long AttachCacheTargetBytes = 380L * 1024 * 1024;
    static readonly TimeSpan AttachCacheMaxAge = TimeSpan.FromDays(30);
    static long lastAttachCachePruneTick;

    static string GetAttachCacheDir()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskHub", "attach-cache");
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void PruneAttachCacheIfNeeded(string dir)
    {
        long nowTick = Environment.TickCount64;
        long prev = Interlocked.Read(ref lastAttachCachePruneTick);
        if (prev != 0 && nowTick - prev < 10 * 60_000L) return;
        if (Interlocked.CompareExchange(ref lastAttachCachePruneTick, nowTick, prev) != prev) return;

        _ = Task.Run(() =>
        {
            try
            {
                var di = new DirectoryInfo(dir);
                if (!di.Exists) return;
                DateTime cutoff = DateTime.UtcNow - AttachCacheMaxAge;
                var list = new List<FileInfo>();
                long total = 0;
                foreach (var fi in di.EnumerateFiles())
                {
                    if (fi.LastWriteTimeUtc < cutoff)
                    {
                        try { fi.Delete(); } catch { }
                        continue;
                    }
                    list.Add(fi);
                    total += fi.Length;
                }
                if (total <= AttachCacheMaxBytes) return;
                list.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                foreach (var fi in list)
                {
                    if (total <= AttachCacheTargetBytes) break;
                    long len = fi.Length;
                    try
                    {
                        fi.Delete();
                        total -= len;
                    }
                    catch { }
                }
            }
            catch { }
        });
    }

    static string ExtensionFromMediaType(string? mime, ReadOnlySpan<byte> header = default)
    {
        string m = (mime ?? "").Trim().ToLowerInvariant();
        if (m.Contains("png")) return ".png";
        if (m.Contains("jpeg") || m.Contains("jpg")) return ".jpg";
        if (m.Contains("webp")) return ".webp";
        if (m.Contains("gif")) return ".gif";
        if (m.Contains("bmp")) return ".bmp";
        if (header.Length >= 4)
        {
            if (header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47) return ".png";
            if (header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return ".jpg";
            if (header[0] == 0x47 && header[1] == 0x49 && header[2] == 0x46) return ".gif";
            if (header[0] == 0x42 && header[1] == 0x4D) return ".bmp";
            if (header.Length >= 12 && header[0] == 0x52 && header[1] == 0x49 && header[8] == 0x57 && header[9] == 0x45) return ".webp";
        }
        return ".png";
    }

    static string? MaterializeBase64Image(string prefix, string? mediaType, string rawBase64)
    {
        if (string.IsNullOrWhiteSpace(rawBase64)) return null;
        try
        {
            string b64 = rawBase64.Trim();
            if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = b64.IndexOf(',');
                if (comma < 0) return null;
                string meta = b64[5..comma];
                if (string.IsNullOrEmpty(mediaType)) mediaType = meta.Split(';')[0];
                b64 = b64[(comma + 1)..];
            }
            if (b64.Length > 14 * 1024 * 1024) return null;
            byte[] bytes = Convert.FromBase64String(b64);
            if (bytes.Length < 8) return null;
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
            string ext = ExtensionFromMediaType(mediaType, bytes);
            string dir = GetAttachCacheDir();
            string dest = Path.Combine(dir, $"{prefix}_{hash}{ext}");
            if (!File.Exists(dest))
            {
                File.WriteAllBytes(dest, bytes);
                PruneAttachCacheIfNeeded(dir);
            }
            return dest;
        }
        catch { return null; }
    }

    static string? MaterializeDeepSeekAttachment(SessionSources sources, string attachmentId, string? mediaType, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(attachmentId)) return null;
        string hash = attachmentId.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? attachmentId["sha256:".Length..].Trim().ToLowerInvariant()
            : attachmentId.Trim().ToLowerInvariant();
        if (hash.Length != 64) return null;
        foreach (char ch in hash)
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return null;

        string src = Path.Combine(sources.DeepSeekAttachmentsObjectsDir, hash[..2], hash);
        if (!File.Exists(src)) return null;
        try
        {
            Span<byte> hdr = stackalloc byte[12];
            int n;
            using (var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                n = fs.Read(hdr);
            string ext = !string.IsNullOrWhiteSpace(fileName) && Path.HasExtension(fileName)
                ? Path.GetExtension(fileName).ToLowerInvariant()
                : ExtensionFromMediaType(mediaType, hdr[..n]);
            string dir = GetAttachCacheDir();
            string dest = Path.Combine(dir, $"dsh_{hash[..16]}{ext}");
            if (!File.Exists(dest))
            {
                File.Copy(src, dest, overwrite: false);
                PruneAttachCacheIfNeeded(dir);
            }
            return dest;
        }
        catch { return null; }
    }

    static List<SessionActivityEntry> ReadWorkBuddyEntries(SessionSources sources, string key, int limit, string filter, List<SessionFileDiff> outFiles, out bool hasMore)
    {
        hasMore = false;
        List<SessionActivityEntry> items = [];
        var diffAcc = new FileDiffAccumulator();
        string? path = sources.ResolveWorkBuddyTranscriptPath(key);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return items;
        long fileLen = 0;
        try { fileLen = new FileInfo(path).Length; } catch { }
        int tailBytes = ComputeAdaptiveTailBytes(filter, limit, fileLen, fileLen > 3 * 1024 * 1024 && filter == "chat" ? 1 : 0);
        bool fileTrimmed = fileLen > tailBytes;
        var lines = ReadTailLines(path, tailBytes);
        var toolResultsById = new Dictionary<string, string>(StringComparer.Ordinal);
        int latestWorkBuddyProgressLine = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                TryGetString(root, "type", out var rType);
                TryGetString(root, "role", out var rRole);
                if (rType == "message" && root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    bool onlyQuestion = false;
                    foreach (var block in content.EnumerateArray())
                    {
                        TryGetString(block, "type", out var bt);
                        if (bt is "tool_result" or "function_call_output")
                        {
                            TryGetString(block, "tool_use_id", out var tid);
                            if (string.IsNullOrWhiteSpace(tid)) TryGetString(block, "call_id", out tid);
                            string outTxt = block.TryGetProperty("content", out var cEl)
                                ? ExtractTextValue(cEl, 1200)
                                : block.TryGetProperty("output", out var oEl) ? ExtractTextValue(oEl, 1200) : "";
                            if (!string.IsNullOrWhiteSpace(tid) && !string.IsNullOrWhiteSpace(outTxt))
                                toolResultsById[tid] = outTxt;
                            latestWorkBuddyProgressLine = i;
                        }
                        else if (bt is "tool_use" or "function_call")
                        {
                            TryGetString(block, "name", out var name);
                            string kind = ClassifyToolKind(name);
                            if (kind == "question") onlyQuestion = true;
                            else latestWorkBuddyProgressLine = i;
                            if (kind == "edit")
                            {
                                if (block.TryGetProperty("input", out var inp)) diffAcc.CollectFromToolCall(name, inp);
                                else if (block.TryGetProperty("arguments", out var argsEl)) diffAcc.CollectFromToolCall(name, argsEl);
                            }
                        }
                        else if (bt is "input_text" or "text" or "output_text")
                        {
                            if (string.Equals(rRole, "user", StringComparison.OrdinalIgnoreCase))
                                latestWorkBuddyProgressLine = i;
                        }
                    }
                    if (!onlyQuestion && string.Equals(rRole, "assistant", StringComparison.OrdinalIgnoreCase))
                        latestWorkBuddyProgressLine = i;
                }
            }
            catch { }
        }
        outFiles.AddRange(diffAcc.Build());

        for (int i = lines.Count - 1; i >= 0 && items.Count < limit; i--)
        {
            var line = lines[i];
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                long ts = root.TryGetProperty("timestamp", out var tsEl) && tsEl.TryGetInt64(out var t) ? t : 0;
                TryGetString(root, "type", out var typ);
                if (typ != "message") continue;
                TryGetString(root, "role", out var role);
                bool isAssistant = string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase);
                bool isUser = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);
                if (!isAssistant && !isUser) continue;
                if (!root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;

                if (isUser)
                {
                    TryGetString(root, "status", out var userStatus);
                    if (IsQueuedStatus(userStatus)) continue;
                    if (!MatchesFilter("user", filter)) continue;
                    var imgPaths = new List<string>();
                    var textParts = new List<string>();
                    foreach (var block in content.EnumerateArray())
                    {
                        TryGetString(block, "type", out var bt);
                        if (bt is "input_image" or "image" or "image_url" or "file" or "attachment")
                        {
                            string? resolved = ExtractWorkBuddyMediaPath(block);
                            if (!string.IsNullOrWhiteSpace(resolved)) imgPaths.Add("@" + resolved);
                        }
                        else if (bt is "input_text" or "text" && TryGetString(block, "text", out var rawTxt))
                        {
                            string cleaned = SystemReminderBlockRegex.Replace(rawTxt, "").Trim();
                            if (cleaned.Length > 0) textParts.Add(cleaned);
                        }
                    }
                    if (imgPaths.Count > 0 || textParts.Count > 0)
                    {
                        var combined = new List<string>(imgPaths.Count + textParts.Count);
                        combined.AddRange(imgPaths);
                        if (textParts.Count > 0) combined.Add(string.Join("\n", textParts));
                        items.Add(new SessionActivityEntry("user", "我", SanitizeMultiline(string.Join("\n", combined), 2400), "", "done", ts));
                    }
                    continue;
                }

                for (int j = content.GetArrayLength() - 1; j >= 0 && items.Count < limit; j--)
                {
                    var block = content[j];
                    TryGetString(block, "type", out var bt);
                    if (bt is "tool_use" or "function_call")
                    {
                        TryGetString(block, "name", out var name);
                        string itemKind = ClassifyToolKind(name);
                        if (!MatchesFilter(itemKind, filter)) continue;
                        JsonElement toolArgs = block.TryGetProperty("input", out var inp) ? inp
                            : block.TryGetProperty("arguments", out var argsEl) ? argsEl : default;
                        if (itemKind == "question")
                        {
                            TryGetString(block, "id", out var tid);
                            if (string.IsNullOrWhiteSpace(tid)) TryGetString(block, "call_id", out tid);
                            toolResultsById.TryGetValue(tid ?? "", out var rawAns);
                            bool resolved = !string.IsNullOrWhiteSpace(rawAns) || latestWorkBuddyProgressLine > i;
                            string itemId = !string.IsNullOrWhiteSpace(tid) ? $"wb-q-{tid}" : $"wb-q-{i}-{j}";
                            var prompt = TryParseToolQuestionPrompt(itemId, toolArgs, resolved, rawAns, out var fbDetail, out var fbOut);
                            if (prompt != null)
                            {
                                items.Add(new SessionActivityEntry(
                                    "question",
                                    resolved ? "已确认" : "待确认",
                                    fbDetail,
                                    fbOut,
                                    resolved ? "done" : "waiting",
                                    ts,
                                    prompt));
                                continue;
                            }
                        }
                        string detail = toolArgs.ValueKind != JsonValueKind.Undefined ? ExtractToolDetail(name, toolArgs) : "";
                        items.Add(new SessionActivityEntry(itemKind,
                            itemKind == "command" ? "执行命令" : itemKind == "edit" ? "编辑文件" : (name ?? "工具调用"),
                            detail, "", "done", ts));
                    }
                    else if (bt is "output_text" or "text" && MatchesFilter("message", filter) && TryGetString(block, "text", out var txt) && !string.IsNullOrWhiteSpace(txt))
                    {
                        items.Add(new SessionActivityEntry("message", "AI 回复", SanitizeMultiline(txt, 4000), "", "done", ts));
                    }
                }
            }
            catch { }
        }
        if (items.Count >= limit || fileTrimmed) hasMore = true;
        items.Reverse();
        return items;
    }

    static string? ExtractWorkBuddyMediaPath(JsonElement block)
    {
        static string? NormalizeLocal(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().Trim('"');
            if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return MaterializeBase64Image("wb", null, s);
            if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(s, UriKind.Absolute, out var u) && u.IsFile)
                s = u.LocalPath;
            if ((s.Length >= 3 && char.IsLetter(s[0]) && s[1] == ':') || s.StartsWith('/'))
                return s;
            return null;
        }

        if (TryGetString(block, "path", out var p) && NormalizeLocal(p) is string np) return np;
        if (TryGetString(block, "file_path", out var fp) && NormalizeLocal(fp) is string nfp) return nfp;
        if (TryGetString(block, "uri", out var uri) && NormalizeLocal(uri) is string nuri) return nuri;
        if (block.TryGetProperty("image_url", out var iu))
        {
            if (iu.ValueKind == JsonValueKind.String && NormalizeLocal(iu.GetString()) is string s1) return s1;
            if (iu.ValueKind == JsonValueKind.Object && TryGetString(iu, "url", out var u2) && NormalizeLocal(u2) is string s2) return s2;
        }
        if (block.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object)
        {
            TryGetString(src, "media_type", out var mt);
            if (TryGetString(src, "data", out var b64) && !string.IsNullOrWhiteSpace(b64))
                return MaterializeBase64Image("wb", mt, b64);
            if (TryGetString(src, "path", out var sp) && NormalizeLocal(sp) is string nsp) return nsp;
        }
        if (TryGetString(block, "data", out var rawData) && !string.IsNullOrWhiteSpace(rawData))
        {
            TryGetString(block, "media_type", out var mt);
            return MaterializeBase64Image("wb", mt, rawData);
        }
        return null;
    }

    static List<SessionActivityEntry> ReadDeepSeekEntries(SessionSources sources, string key, int limit, string filter, List<SessionFileDiff> outFiles, out bool hasMore)
    {
        hasMore = false;
        string? v4Path = sources.ResolveDeepSeekV4LogPath(key);
        if (!string.IsNullOrWhiteSpace(v4Path) && File.Exists(v4Path))
        {
            var fullItems = ReadDeepSeekV4Entries(sources, v4Path, limit, filter, outFiles, out hasMore);
            if (fullItems.Count > 0 || outFiles.Count > 0)
                return fullItems;
        }
        if (filter == "tools") return [];

        List<SessionActivityEntry> items = [];
        string? path = sources.ResolveDeepSeekSessionPath(key);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return items;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("record", out var rec) || !rec.TryGetProperty("rows", out var rows)) return items;

            // Recent turns (chronological, taking latest turns up to limit)
            if (rows.TryGetProperty("turnOutline", out var to) && to.TryGetProperty("val", out var tov) &&
                tov.TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array)
            {
                int total = turns.GetArrayLength();
                int startIdx = Math.Max(0, total - Math.Max(1, limit / 2));
                hasMore = startIdx > 0;
                for (int i = startIdx; i < total && items.Count < limit; i++)
                {
                    var turn = turns[i];
                    TryGetString(turn, "prompt", out var prompt);
                    TryGetString(turn, "response", out var resp);
                    if (!string.IsNullOrWhiteSpace(prompt))
                        items.Add(new SessionActivityEntry("user", "我", SanitizeMultiline(prompt, 1800), "", "done", 0));
                    if (items.Count < limit && !string.IsNullOrWhiteSpace(resp))
                        items.Add(new SessionActivityEntry("message", $"Turn #{i + 1} · AI 回复", SanitizeMultiline(resp, 4000), "", "done", 0));
                }
            }

            // Active questions at the bottom (newest)
            if (rows.TryGetProperty("userQuestions", out var uq2) && uq2.TryGetProperty("val", out var uqv2) &&
                uqv2.TryGetProperty("questions", out var qs2) && qs2.TryGetProperty("active", out var act2) && act2.ValueKind == JsonValueKind.Array &&
                act2.GetArrayLength() > 0)
            {
                var prompt = TryParseQuestionsArrayPrompt("dsh-active-q", act2, resolved: false, rawAnswerText: null, out var fbDetail, out var fbOut);
                if (prompt != null)
                {
                    items.Add(new SessionActivityEntry("question", "待确认", fbDetail, fbOut, "waiting", 0, prompt));
                }
                else
                {
                    foreach (var q in act2.EnumerateArray())
                    {
                        string qText = ExtractTextValue(q, 500);
                        if (!string.IsNullOrWhiteSpace(qText))
                            items.Add(new SessionActivityEntry("question", "待确认", qText, "", "waiting", 0));
                    }
                }
            }
        }
        catch { }
        return items;
    }

    static List<SessionActivityEntry> ReadDeepSeekV4Entries(SessionSources sources, string zstdPath, int limit, string filter, List<SessionFileDiff> outFiles, out bool hasMore)
    {
        hasMore = false;
        var items = new List<SessionActivityEntry>();
        var diffAcc = new FileDiffAccumulator();
        var lines = new List<string>();
        try
        {
            using var fs = new FileStream(zstdPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zs = new DecompressionStream(fs);
            using var sr = new StreamReader(zs, Encoding.UTF8);
            const int maxLines = 6000;
            while (sr.ReadLine() is string line)
            {
                if (line.Length == 0 || line[0] != '{') continue;
                lines.Add(line);
                if (lines.Count > maxLines) lines.RemoveAt(0);
            }
        }
        catch { return items; }

        var toolOutputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var decidedApprovals = new Dictionary<string, string>(StringComparer.Ordinal);
        int latestDshProgressLine = -1;

        // Pass 1: collect tool outputs, approval outcomes, and file diffs
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                TryGetString(root, "type", out var typ);
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;

                if (typ == "tool/result" && data.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetString(msg, "toolCallId", out var callId) && !string.IsNullOrWhiteSpace(callId) &&
                        msg.TryGetProperty("content", out var cEl))
                    {
                        string outText = ExtractTextValue(cEl, 1200);
                        if (!string.IsNullOrWhiteSpace(outText)) toolOutputs[callId] = outText;
                    }
                    latestDshProgressLine = i;
                }
                else if (typ == "tool/call")
                {
                    TryGetString(data, "name", out var name);
                    string k = ClassifyToolKind(name);
                    if (k == "edit" && data.TryGetProperty("arguments", out var argsEl))
                        diffAcc.CollectFromToolCall(name, argsEl);
                    if (k != "question") latestDshProgressLine = i;
                }
                else if (typ == "approval/decided" && TryGetString(data, "id", out var aid) && !string.IsNullOrWhiteSpace(aid))
                {
                    TryGetString(data, "decision", out var dec);
                    if (string.IsNullOrWhiteSpace(dec)) TryGetString(data, "outcome", out dec);
                    if (string.IsNullOrWhiteSpace(dec) && data.TryGetProperty("approved", out var appEl))
                        dec = appEl.ValueKind == JsonValueKind.True ? "allow" : appEl.ValueKind == JsonValueKind.False ? "deny" : "";
                    decidedApprovals[aid] = dec ?? "";
                    latestDshProgressLine = i;
                }
                else if (typ is "user/message" or "assistant/message")
                {
                    latestDshProgressLine = i;
                }
            }
            catch { }
        }
        outFiles.AddRange(diffAcc.Build());

        // Pass 2: walk newest -> oldest
        for (int i = lines.Count - 1; i >= 0 && items.Count < limit; i--)
        {
            try
            {
                using var doc = JsonDocument.Parse(lines[i]);
                var root = doc.RootElement;
                TryGetString(root, "type", out var typ);
                long ts = root.TryGetProperty("time", out var tEl) && tEl.TryGetInt64(out var tv) ? tv : 0;
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;

                if (typ == "user/message")
                {
                    if (!MatchesFilter("user", filter)) continue;
                    if (!data.TryGetProperty("source", out var src) || !TryGetString(src, "kind", out var sk) || sk != "user")
                        continue;
                    if (!data.TryGetProperty("content", out var cArr) || cArr.ValueKind != JsonValueKind.Array)
                        continue;
                    var attachLines = new List<string>();
                    var textParts = new List<string>();
                    foreach (var blk in cArr.EnumerateArray())
                    {
                        TryGetString(blk, "type", out var bt);
                        if (bt == "image" && blk.TryGetProperty("attachment", out var att) && att.ValueKind == JsonValueKind.Object)
                        {
                            TryGetString(att, "attachmentId", out var attId);
                            TryGetString(att, "mediaType", out var mt);
                            TryGetString(att, "name", out var nm);
                            string? cached = MaterializeDeepSeekAttachment(sources, attId ?? "", mt, nm);
                            if (!string.IsNullOrWhiteSpace(cached)) attachLines.Add("@" + cached);
                        }
                        else if (bt == "text" && TryGetString(blk, "text", out var txt))
                        {
                            string clean = SystemReminderBlockRegex.Replace(txt, "").Trim();
                            if (clean.Length > 0) textParts.Add(clean);
                        }
                    }
                    if (attachLines.Count > 0 || textParts.Count > 0)
                    {
                        var combined = new List<string>(attachLines.Count + textParts.Count);
                        combined.AddRange(attachLines);
                        if (textParts.Count > 0) combined.Add(string.Join("\n", textParts));
                        items.Add(new SessionActivityEntry("user", "我", SanitizeMultiline(string.Join("\n", combined), 2400), "", "done", ts));
                    }
                }
                else if (typ == "assistant/message" && MatchesFilter("message", filter) && data.TryGetProperty("message", out var msg) &&
                         msg.TryGetProperty("content", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                {
                    var textParts = new List<string>();
                    foreach (var blk in cArr.EnumerateArray())
                    {
                        if (TryGetString(blk, "type", out var bt) && bt == "text" && TryGetString(blk, "text", out var txt) && !string.IsNullOrWhiteSpace(txt))
                            textParts.Add(txt.Trim());
                    }
                    if (textParts.Count > 0)
                        items.Add(new SessionActivityEntry("message", "AI 回复", SanitizeMultiline(string.Join("\n\n", textParts), 4000), "", "done", ts));
                }
                else if (typ == "tool/call")
                {
                    TryGetString(data, "name", out var name);
                    string itemKind = ClassifyToolKind(name);
                    if (!MatchesFilter(itemKind, filter)) continue;
                    TryGetString(data, "callId", out var callId);
                    toolOutputs.TryGetValue(callId ?? "", out var outText);
                    if (itemKind == "question" && data.TryGetProperty("arguments", out var qArgsEl))
                    {
                        bool resolved = !string.IsNullOrWhiteSpace(outText) || latestDshProgressLine > i;
                        string qId = !string.IsNullOrWhiteSpace(callId) ? $"dsh-q-{callId}" : $"dsh-q-{i}";
                        var prompt = TryParseToolQuestionPrompt(qId, qArgsEl, resolved, outText, out var fbDetail, out var fbOut);
                        if (prompt != null)
                        {
                            items.Add(new SessionActivityEntry(
                                "question",
                                resolved ? "已确认" : "待确认",
                                fbDetail,
                                fbOut,
                                resolved ? "done" : "waiting",
                                ts,
                                prompt));
                            continue;
                        }
                    }
                    string detail = data.TryGetProperty("arguments", out var argsEl) ? ExtractToolDetail(name, argsEl) : "";
                    string title = itemKind switch
                    {
                        "command" => "执行命令",
                        "edit" => "编辑文件",
                        "question" => "待确认",
                        _ => string.IsNullOrWhiteSpace(name) ? "工具调用" : name
                    };
                    items.Add(new SessionActivityEntry(itemKind, title, detail, SanitizeMultiline(outText ?? "", 320), "done", ts));
                }
                else if (typ == "approval/asked")
                {
                    if (!MatchesFilter("question", filter)) continue;
                    TryGetString(data, "id", out var aid);
                    TryGetString(data, "reason", out var reason);
                    TryGetString(data, "toolName", out var tn);
                    string? decStr = null;
                    bool hasDec = !string.IsNullOrEmpty(aid) && decidedApprovals.TryGetValue(aid, out decStr);
                    bool waiting = !hasDec && latestDshProgressLine <= i;
                    string title = LocalizeApprovalTitle("", tn ?? "");
                    string detail = !string.IsNullOrWhiteSpace(reason) ? reason : (tn ?? "等待审批");
                    string itemId = !string.IsNullOrEmpty(aid) ? $"dsh-approval-{aid}" : $"dsh-approval-{i}";
                    var prompt = BuildApprovalPrompt(itemId, title, detail, !waiting, hasDec ? decStr : null, out var fbOut);
                    items.Add(new SessionActivityEntry(
                        "question",
                        waiting ? "需要审批" : "已处理审批",
                        title,
                        SanitizeMultiline(detail, 500),
                        waiting ? "waiting" : "done",
                        ts,
                        prompt));
                }
            }
            catch { }
        }
        if (items.Count >= limit) hasMore = true;
        items.Reverse();
        return items;
    }

    static string ExtractMessageBodyText(JsonElement body, int maxLen)
    {
        if (body.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            var imgLines = new List<string>();
            var textParts = new List<string>();
            foreach (var item in blocks.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && TryGetString(item, "type", out var bt))
                {
                    if (bt is "image-ref" or "image" or "input_image" or "output_image")
                    {
                        if (TryGetString(item, "path", out var imgPath) && !string.IsNullOrWhiteSpace(imgPath))
                        {
                            imgLines.Add("@" + imgPath.Trim());
                            continue;
                        }
                        if (TryGetString(item, "url", out var imgUrl) && imgUrl.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                        {
                            string? cached = MaterializeBase64Image("orca", null, imgUrl);
                            if (!string.IsNullOrWhiteSpace(cached))
                            {
                                imgLines.Add("@" + cached);
                                continue;
                            }
                        }
                        if (item.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object &&
                            TryGetString(srcEl, "data", out var b64Data) && !string.IsNullOrWhiteSpace(b64Data))
                        {
                            TryGetString(srcEl, "media_type", out var mt);
                            string? cached = MaterializeBase64Image("orca", mt, b64Data);
                            if (!string.IsNullOrWhiteSpace(cached))
                            {
                                imgLines.Add("@" + cached);
                                continue;
                            }
                        }
                    }
                }
                string part = item.ValueKind == JsonValueKind.String
                    ? item.GetString() ?? ""
                    : TryGetString(item, "text", out var t) ? t
                    : TryGetString(item, "content", out var c) ? c : "";
                if (!string.IsNullOrWhiteSpace(part))
                    textParts.Add(part);
            }
            if (imgLines.Count > 0 || textParts.Count > 0)
            {
                string combined = imgLines.Count > 0
                    ? string.Join("\n", imgLines) + (textParts.Count > 0 ? "\n" + string.Join("\n", textParts) : "")
                    : string.Join("\n", textParts);
                return SanitizeMultiline(combined, maxLen);
            }
        }
        if (body.TryGetProperty("text", out var tEl))
        {
            string fromText = ExtractTextValue(tEl, maxLen);
            if (!string.IsNullOrWhiteSpace(fromText)) return fromText;
        }
        if (body.TryGetProperty("content", out var cEl))
            return ExtractTextValue(cEl, maxLen);
        return "";
    }

    static List<string> ExtractAntigravityUploadedImagePaths(string raw)
    {
        var result = new List<string>();
        int metaIdx = raw.IndexOf("<ADDITIONAL_METADATA>", StringComparison.Ordinal);
        if (metaIdx < 0) return result;
        string meta = raw[metaIdx..];
        foreach (var line in meta.Replace("\r\n", "\n").Split('\n'))
        {
            string t = line.Trim();
            if (!t.StartsWith("- ", StringComparison.Ordinal)) continue;
            string cand = t[2..].Trim();
            bool looksLikePath = (cand.Length >= 4 && char.IsLetter(cand[0]) && cand[1] == ':' && (cand[2] == '/' || cand[2] == '\\'))
                || cand.StartsWith('/');
            if (looksLikePath) result.Add(cand);
        }
        return result;
    }

    static string CleanAntigravityUserInput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        const string startTag = "<USER_REQUEST>";
        const string endTag = "</USER_REQUEST>";
        int s = raw.IndexOf(startTag, StringComparison.Ordinal);
        if (s >= 0)
        {
            int from = s + startTag.Length;
            int e = raw.IndexOf(endTag, from, StringComparison.Ordinal);
            string inner = e >= 0 ? raw[from..e] : raw[from..];
            return inner.Trim();
        }
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("<CONTEXT_SUMMARY>", StringComparison.Ordinal) ||
            trimmed.StartsWith("<SYSTEM_MESSAGE>", StringComparison.Ordinal))
            return "";
        int metaIdx = trimmed.IndexOf("<ADDITIONAL_METADATA>", StringComparison.Ordinal);
        if (metaIdx >= 0) trimmed = trimmed[..metaIdx].Trim();
        return trimmed;
    }

    static readonly System.Text.RegularExpressions.Regex CodexImageTagRegex =
        new(@"<image\b[^>]*\bpath=""([^""]+)""[^>]*>(?:\s*</image>)?", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex CodexMentionedFileRegex =
        new(@"^##\s+[^:\r\n]+:\s*([A-Za-z]:[\\/][^\r\n]+|/[^\r\n]+)\s*$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Multiline);
    static readonly System.Text.RegularExpressions.Regex CodexHeartbeatBlockRegex =
        new(@"<heartbeat\b[^>]*>([\s\S]*?)</heartbeat>", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex CodexHeartbeatDecisionRegex =
        new(@"<decision\b[^>]*>([\s\S]*?)</decision>", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex CodexHeartbeatMessageRegex =
        new(@"<message\b[^>]*>([\s\S]*?)</message>", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static readonly System.Text.RegularExpressions.Regex CodexHeartbeatInstructionsRegex =
        new(@"<instructions\b[^>]*>([\s\S]*?)</instructions>", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    static string UnescapeXmlText(string raw)
    {
        if (string.IsNullOrEmpty(raw) || !raw.Contains('&', StringComparison.Ordinal))
            return raw;
        return raw
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }

    internal static (string Title, string Detail) FormatCodexAssistantMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("AI 回复", "");
        if (!raw.Contains("<heartbeat", StringComparison.OrdinalIgnoreCase))
            return ("AI 回复", raw);

        var match = CodexHeartbeatBlockRegex.Match(raw);
        if (!match.Success)
            return ("AI 回复", raw);

        string inner = match.Groups[1].Value;
        var decMatch = CodexHeartbeatDecisionRegex.Match(inner);
        var msgMatch = CodexHeartbeatMessageRegex.Match(inner);
        if (!decMatch.Success && !msgMatch.Success)
            return ("AI 回复", raw);

        string decision = decMatch.Success ? decMatch.Groups[1].Value.Trim().ToUpperInvariant() : "NOTIFY";
        string hbMsg = msgMatch.Success ? UnescapeXmlText(msgMatch.Groups[1].Value).Trim() : "";
        string outer = CodexHeartbeatBlockRegex.Replace(raw, "").Trim();

        string combined;
        if (outer.Length > 0 && hbMsg.Length > 0)
        {
            if (outer.Contains(hbMsg, StringComparison.Ordinal))
                combined = outer;
            else if (hbMsg.Contains(outer, StringComparison.Ordinal))
                combined = hbMsg;
            else
                combined = outer + "\n\n" + hbMsg;
        }
        else
        {
            combined = hbMsg.Length > 0 ? hbMsg : outer;
        }

        string title = decision == "DONT_NOTIFY" ? "AI 回复 · 静默巡检" : "AI 回复 · 定时巡检";
        return (title, combined);
    }

    static string CleanCodexToolOutput(string? toolName, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (string.Equals(toolName, "automation_run", StringComparison.OrdinalIgnoreCase) &&
            raw.Contains("<heartbeat", StringComparison.OrdinalIgnoreCase))
        {
            var inst = CodexHeartbeatInstructionsRegex.Match(raw);
            if (inst.Success)
            {
                string body = UnescapeXmlText(inst.Groups[1].Value).Trim();
                if (body.Length > 0) return body;
            }
        }
        return raw;
    }

    static string CleanCodexUserPrompt(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim();
        if (TryParseCodexAsyncQuestionReply(trimmed, out _, out var asyncReplyItems, out _))
            return FormatCodexAsyncReplyPlainText(asyncReplyItems);
        if (trimmed.StartsWith("<environment_context>", StringComparison.Ordinal) ||
            trimmed.StartsWith("<permissions ", StringComparison.Ordinal) ||
            trimmed.StartsWith("<INSTRUCTIONS>", StringComparison.Ordinal) ||
            trimmed.StartsWith("<collaboration_mode>", StringComparison.Ordinal) ||
            trimmed.StartsWith("<heartbeat_instructions>", StringComparison.Ordinal) ||
            trimmed.StartsWith("<turn_aborted>", StringComparison.Ordinal) ||
            trimmed.StartsWith("# AGENTS.md instructions", StringComparison.Ordinal))
            return "";

        var attachPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddPath(string p)
        {
            string clean = p.Trim().Trim('"');
            if (clean.Length < 3) return;
            try { clean = Path.GetFullPath(clean); } catch { }
            if (seen.Add(clean)) attachPaths.Add(clean);
        }

        // Extract native Codex <image name=[Image #1] path="...">...</image> tags
        foreach (System.Text.RegularExpressions.Match m in CodexImageTagRegex.Matches(trimmed))
            AddPath(m.Groups[1].Value);
        string body = CodexImageTagRegex.Replace(trimmed, "").Trim();

        // Parse Codex Desktop's "# Files mentioned by the user:" + "## My request:" wrapper
        if (body.StartsWith("# Files mentioned by the user:", StringComparison.Ordinal))
        {
            int reqIdx = body.IndexOf("## My request:", StringComparison.Ordinal);
            string header = reqIdx >= 0 ? body[..reqIdx] : body;
            foreach (System.Text.RegularExpressions.Match m in CodexMentionedFileRegex.Matches(header))
                AddPath(m.Groups[1].Value);
            body = reqIdx >= 0 ? body[(reqIdx + "## My request:".Length)..].Trim() : "";
        }

        if (attachPaths.Count == 0) return body;
        var parts = new List<string>(attachPaths.Count + 1);
        foreach (var p in attachPaths) parts.Add("@" + p);
        if (body.Length > 0) parts.Add(body);
        return string.Join("\n", parts);
    }

    static string? _cachedCodexDesktopExe;
    static long _cachedCodexDesktopExeTicks;

    internal static async Task<(bool Ok, string Message)> SendCodexReplyAsync(
        string threadId,
        string text,
        CancellationToken ct,
        bool sessionActive = false)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return (false, "未识别到 Codex 会话 ID");
        string cleanText = (text ?? "").Trim();
        if (cleanText.Length == 0)
            return (false, "请输入回复内容");
        if (cleanText.Length > 4000)
            cleanText = cleanText[..4000];
        bool isAsyncQuestionReply = cleanText.StartsWith("<send_user_message_question_reply>", StringComparison.OrdinalIgnoreCase);

        string? codexCli = ResolveCodexCliPath();
        if (codexCli == null)
            return (false, "本机未找到 codex CLI，请确认 Codex 已安装");

        string ext = Path.GetExtension(codexCli).ToLowerInvariant();
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (ext is ".cmd" or ".bat")
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(codexCli);
        }
        else
        {
            psi.FileName = codexCli;
        }
        psi.ArgumentList.Add("queue");
        psi.ArgumentList.Add("--thread");
        psi.ArgumentList.Add(threadId);
        psi.ArgumentList.Add("--message");
        psi.ArgumentList.Add(cleanText);
        psi.ArgumentList.Add("--resume");

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 codex CLI");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return (false, "Codex 回复超时，请确认 Codex 正在运行");
            }
            string stdout = (await outTask).Trim();
            string stderr = (await errTask).Trim();
            if (proc.ExitCode == 0)
                return (true, isAsyncQuestionReply
                    ? "已发送回答到 Codex 会话"
                    : (sessionActive ? "已排队发送到 Codex 会话" : "已发送到 Codex 会话"));

            string errMsg = SanitizeOneLine(string.IsNullOrEmpty(stderr) ? stdout : stderr, 140);
            return (false, string.IsNullOrEmpty(errMsg) ? $"发送失败（退出码 {proc.ExitCode}）" : errMsg);
        }
        catch (Exception ex)
        {
            return (false, "发送失败：" + SanitizeOneLine(ex.Message, 100));
        }
    }

    static string? TryResolveCodexDesktopExe()
    {
        long now = Environment.TickCount64;
        if (!string.IsNullOrWhiteSpace(_cachedCodexDesktopExe) &&
            now - _cachedCodexDesktopExeTicks < 5 * 60 * 1000 &&
            File.Exists(_cachedCodexDesktopExe))
        {
            return _cachedCodexDesktopExe;
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add("(Get-AppxPackage -Name OpenAI.Codex).InstallLocation");
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                string loc = proc.StandardOutput.ReadToEnd().Trim();
                proc.WaitForExit(4000);
                if (!string.IsNullOrWhiteSpace(loc))
                {
                    string exe = Path.Combine(loc, "app", "resources", "codex.exe");
                    if (File.Exists(exe))
                    {
                        _cachedCodexDesktopExe = exe;
                        _cachedCodexDesktopExeTicks = now;
                        return exe;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    internal static string? ResolveCodexCliPath()
    {
        string? cmdFallback = null;
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            string exeCand = Path.Combine(dir, "codex.exe");
            if (File.Exists(exeCand)) return exeCand;
            string cmdCand = Path.Combine(dir, "codex.cmd");
            if (cmdFallback == null && File.Exists(cmdCand)) cmdFallback = cmdCand;
        }
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string homeExe = Path.Combine(home, ".codex", "bin", "codex.exe");
        if (File.Exists(homeExe)) return homeExe;

        // Prefer native Codex Desktop codex.exe over codex.cmd wrapper so ArgumentList preserves <tags>/quotes cleanly.
        string? desktopExe = TryResolveCodexDesktopExe();
        if (!string.IsNullOrWhiteSpace(desktopExe)) return desktopExe;

        if (cmdFallback != null) return cmdFallback;
        string[] fallbacks =
        [
            Path.Combine(home, ".codex", "bin", "codex.cmd"),
            Path.Combine(appData, "npm", "codex.cmd")
        ];
        return fallbacks.FirstOrDefault(File.Exists);
    }

    internal static async Task<(bool Ok, string Message)> SendOrcaReplyAsync(string orcaSessionId, string text, bool steerNow, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(orcaSessionId))
            return (false, "当前会话不支持远程回复");
        string cleanText = (text ?? "").Trim();
        if (cleanText.Length == 0)
            return (false, "请输入回复内容");
        if (cleanText.Length > 2000)
            cleanText = cleanText[..2000];

        string? orcaCli = ResolveOrcaCliPath();
        if (orcaCli == null)
            return (false, "本机未找到 orca CLI，请确认 Orca 已安装");

        var psi = new ProcessStartInfo
        {
            FileName = orcaCli,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("agent");
        psi.ArgumentList.Add("send");
        psi.ArgumentList.Add($"orca_session_id:{orcaSessionId}");
        psi.ArgumentList.Add(cleanText);
        if (steerNow) psi.ArgumentList.Add("--now");
        psi.ArgumentList.Add("--json");

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 orca CLI");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return (false, "发送超时，请确认 Orca 正在运行");
            }
            string stdout = (await outTask).Trim();
            string stderr = (await errTask).Trim();
            if (proc.ExitCode == 0)
                return (true, "已发送到 Orca 会话");

            string errMsg = SanitizeOneLine(string.IsNullOrEmpty(stderr) ? stdout : stderr, 140);
            return (false, string.IsNullOrEmpty(errMsg) ? $"发送失败（退出码 {proc.ExitCode}）" : errMsg);
        }
        catch (Exception ex)
        {
            return (false, "发送失败：" + SanitizeOneLine(ex.Message, 100));
        }
    }

    internal static string? ResolveOrcaCliPath()
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            string candidate = Path.Combine(dir, "orca.exe");
            if (File.Exists(candidate)) return candidate;
        }
        string[] fallbacks =
        [
            @"D:\Orca\resources\bin\orca.exe",
            @"C:\Program Files\Orca\resources\bin\orca.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Orca", "resources", "bin", "orca.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Orca", "resources", "bin", "orca.exe")
        ];
        return fallbacks.FirstOrDefault(File.Exists);
    }

    internal static string? ResolveAgyCliPath()
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string dir = rawDir.Trim('"');
            foreach (var name in new[] { "agy.exe", "agy.cmd" })
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] fallbacks =
        [
            Path.Combine(local, "Programs", "Antigravity", "bin", "agy.cmd"),
            Path.Combine(local, "Programs", "Antigravity", "bin", "agy.exe"),
            Path.Combine(local, "Antigravity", "bin", "agy.cmd"),
            Path.Combine(local, "Antigravity", "bin", "agy.exe")
        ];
        return fallbacks.FirstOrDefault(File.Exists);
    }

    internal static async Task<(bool Ok, string Message)> SendAntigravityReplyAsync(string conversationId, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return (false, "当前会话不支持远程回复");
        string cleanText = (text ?? "").Trim();
        if (cleanText.Length == 0)
            return (false, "请输入回复内容");
        if (cleanText.Length > 2000)
            cleanText = cleanText[..2000];

        string? agyCli = ResolveAgyCliPath();
        if (agyCli == null)
            return (false, "本机未找到 agy CLI，请确认 Antigravity 已安装");

        string ext = Path.GetExtension(agyCli).ToLowerInvariant();
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (ext is ".cmd" or ".bat")
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(agyCli);
        }
        else
        {
            psi.FileName = agyCli;
        }
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add(conversationId);
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(cleanText);

        try
        {
            string sessionKey = $"antigravity/{conversationId}";
            var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 agy CLI");
            // Wait briefly to catch immediate CLI startup/argument failures; normal turns run asynchronously.
            var earlyExitTask = proc.WaitForExitAsync(ct);
            var completed = await Task.WhenAny(earlyExitTask, Task.Delay(700, ct));
            if (completed == earlyExitTask && proc.HasExited && proc.ExitCode != 0)
            {
                string err = "";
                try { err = (await proc.StandardError.ReadToEndAsync(ct)).Trim(); } catch { }
                proc.Dispose();
                string errMsg = SanitizeOneLine(err, 140);
                return (false, string.IsNullOrEmpty(errMsg) ? $"发送失败（退出码 {proc.ExitCode}）" : errMsg);
            }
            if (proc.HasExited)
            {
                proc.Dispose();
            }
            else
            {
                string pendingId = TrackPendingReply(sessionKey, cleanText, steerNow: false, processBacked: true);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await proc.WaitForExitAsync();
                        if (proc.ExitCode == 0)
                        {
                            CompletePendingReply(pendingId, ok: true);
                        }
                        else
                        {
                            string err = "";
                            try { err = (await proc.StandardError.ReadToEndAsync()).Trim(); } catch { }
                            CompletePendingReply(pendingId, ok: false,
                                string.IsNullOrEmpty(err) ? $"发送失败（退出码 {proc.ExitCode}）" : err);
                        }
                    }
                    catch
                    {
                        CompletePendingReply(pendingId, ok: true);
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                });
            }
            return (true, "已发送到 Antigravity 会话");
        }
        catch (Exception ex)
        {
            return (false, "发送失败：" + SanitizeOneLine(ex.Message, 100));
        }
    }

    static List<string> ReadTailLines(string path, int maxBytes)
    {
        List<string> lines = [];
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            long start = Math.Max(0, len - maxBytes);
            fs.Position = start;
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
            if (start > 0) sr.ReadLine(); // drop partial first line
            while (sr.ReadLine() is { } line)
            {
                if (line.Length > 0) lines.Add(line);
            }
        }
        catch { }
        return lines;
    }

    static string NormalizeStatus(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "running" or "in_progress" or "working" or "started" => "running",
        "pending" or "waiting" => "waiting",
        "failed" or "error" or "cancelled" or "canceled" => "failed",
        _ => "done"
    };

    static bool TryGetString(JsonElement obj, string prop, out string value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString() ?? "";
            return true;
        }
        value = "";
        return false;
    }

    static string ExtractTextValue(JsonElement el, int maxLen)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                return SanitizeMultiline(el.GetString(), maxLen);
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder();
                foreach (var item in el.EnumerateArray())
                {
                    string part = item.ValueKind == JsonValueKind.String
                        ? item.GetString() ?? ""
                        : TryGetString(item, "text", out var t) ? t
                        : TryGetString(item, "content", out var c) ? c : "";
                    if (!string.IsNullOrWhiteSpace(part))
                    {
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(part);
                        if (sb.Length >= maxLen) break;
                    }
                }
                return SanitizeMultiline(sb.ToString(), maxLen);
            }
            case JsonValueKind.Object:
                if (TryGetString(el, "text", out var txt)) return SanitizeMultiline(txt, maxLen);
                if (TryGetString(el, "stdout", out var so)) return SanitizeMultiline(so, maxLen);
                if (TryGetString(el, "output", out var o)) return SanitizeMultiline(o, maxLen);
                if (TryGetString(el, "content", out var ct)) return SanitizeMultiline(ct, maxLen);
                return "";
            default:
                return "";
        }
    }
}
