using System.Text.Json;

namespace DeskHub.Sessions;

internal sealed partial class SessionSources
{
    DbFileStamp workBuddyCachedStamp;
    bool hasWorkBuddyCachedStamp;
    Session[] workBuddyCachedRows = [];
    (bool HasCwd, bool HasModel)? workBuddyCols;

    internal Session[] WorkBuddy()
    {
        string dbPath = Path.Combine(home, ".workbuddy", "workbuddy.db");
        var stamp = ReadDbStamp(dbPath);
        if (hasWorkBuddyCachedStamp && stamp == workBuddyCachedStamp)
            return workBuddyCachedRows;

        if (workBuddyCols == null)
        {
            var cols = LocalDatabase.Read(dbPath, "PRAGMA table_info(sessions)");
            bool hasCwd = cols.Any(c => c.Length > 1 && string.Equals(c[1], "cwd", StringComparison.OrdinalIgnoreCase));
            bool hasModel = cols.Any(c => c.Length > 1 && string.Equals(c[1], "model", StringComparison.OrdinalIgnoreCase));
            workBuddyCols = (hasCwd, hasModel);
        }
        string extraCols = (workBuddyCols.Value.HasCwd ? ",coalesce(cwd,'')" : ",''")
            + (workBuddyCols.Value.HasModel ? ",coalesce(model,'')" : ",''");

        var rows = LocalDatabase.Read(dbPath, $"""
            SELECT id,substr(coalesce(nullif(trim(custom_title),''),title,''),1,120),lower(status),
                   coalesce(nullif(last_activity_at,0),created_at){extraCols}
            FROM sessions WHERE deleted_at IS NULL AND lower(status) NOT IN ('archived','deleted')
            ORDER BY last_activity_at DESC LIMIT 64
            """);
        workBuddyCachedRows = rows.Select(r => new Session("WorkBuddy", "workbuddy/" + r[0], Title(r[1], r[0]), r[2] switch
        {
            "running" or "working" or "processing" or "in_progress" or "generating" or "active" => Session.Running,
            "pending" or "waiting" or "waiting_for_user" or "waiting_for_approval" or "requires_action" => Session.Waiting,
            "completed" => Session.Complete,
            "idle" or "created" => Session.Idle,
            "interrupted" or "cancelled" or "canceled" or "stopped" => Session.Stopped,
            "error" or "failed" => Session.Failed,
            _ => Session.Unknown
        }, Number(r[3]), r[3],
            Project: r.Length > 4 ? FormatProjectFromPath(r[4]) : "",
            Model: r.Length > 5 ? SessionLauncher.FormatModelDisplay(r[5]) : "")).ToArray();
        workBuddyCachedStamp = stamp;
        hasWorkBuddyCachedStamp = true;
        return workBuddyCachedRows;
    }

    readonly Dictionary<string, (long Ticks, long Length, Session Row)> harnessCache = [];

    internal Session[] DeepSeek()
    {
        var root = new DirectoryInfo(Path.Combine(home, ".dsh", "storages", "session_projcache", "sessions"));
        var files = root.EnumerateFiles("session-*.json").OrderByDescending(f => f.LastWriteTimeUtc).Take(64).ToArray();
        var result = new List<Session>();
        foreach (var file in files)
        {
            try
            {
                long ticks = file.LastWriteTimeUtc.Ticks;
                long len = file.Length;
                if (!harnessCache.TryGetValue(file.Name, out var cached) || ticks != cached.Ticks || len != cached.Length)
                {
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var json = JsonDocument.Parse(stream);
                    var row = ReadHarness(json.RootElement, Path.GetFileNameWithoutExtension(file.Name)[8..],
                        new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds());
                    if (row == null) continue;
                    harnessCache[file.Name] = cached = (ticks, len, row);
                }
                result.Add(cached.Row);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                // The desktop client can rewrite a cache file in place. Retry next poll.
                if (harnessCache.TryGetValue(file.Name, out var cached)) result.Add(cached.Row);
            }
        }
        foreach (string key in harnessCache.Keys.Except(files.Select(f => f.Name)).ToArray()) harnessCache.Remove(key);
        if (files.Length > 0 && result.Count == 0) throw new IOException("DeepSeek Harness cache unavailable");
        return result.ToArray();
    }

    static Session? ReadHarness(JsonElement root, string id, long modified)
    {
        static JsonElement Field(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
        var rows = Field(Field(root, "record"), "rows");
        JsonElement Value(string name) => Field(Field(rows, name), "val");
        var boundary = Value("turnBoundary");
        if (boundary.ValueKind != JsonValueKind.Object) return null;
        var step = Field(boundary, "lastStepBoundary");
        var question = Field(Field(Value("userQuestions"), "questions"), "active");
        bool open = Field(boundary, "openTurnStartSeq").ValueKind == JsonValueKind.Number ||
            Field(Value("approvalState"), "turnOpen").ValueKind == JsonValueKind.True;
        string state = Field(step, "kind").ToString() switch
        {
            _ when question.ValueKind == JsonValueKind.Array && question.GetArrayLength() > 0 => Session.Waiting,
            _ when open => Session.Running,
            "error" or "failed" => Session.Failed,
            "abort" or "interrupted" or "cancelled" or "canceled" => Session.Stopped,
            "end" => Session.Ended,
            _ => Session.Unknown
        };
        long prompt = Number(Field(Value("sessionListMetadata"), "lastPromptAt").ToString());
        static string NonEmptyStr(JsonElement el) => el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "").Trim() : "";
        string titleStr = NonEmptyStr(Value("customTitle"));
        if (titleStr.Length == 0) titleStr = NonEmptyStr(Value("title"));
        if (titleStr.Length == 0) titleStr = NonEmptyStr(Field(Field(Value("titleInput"), "first"), "text"));
        string cwd = Value("workingDirectory").ValueKind == JsonValueKind.String ? (Value("workingDirectory").GetString() ?? "") : "";
        string project = cwd.Length > 0 ? Path.GetFileName(Path.TrimEndingDirectorySeparator(cwd.Replace('/', '\\'))) : "";
        string rawModel = "";
        var lastUsed = Field(Value("modelSelection"), "lastUsed");
        if (lastUsed.ValueKind == JsonValueKind.Object && lastUsed.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
            rawModel = mEl.GetString() ?? "";
        return new("DeepSeek Harness", "deepseek/" + id,
            Title(titleStr, id),
            state, modified, prompt.ToString(),
            Project: project,
            Model: SessionLauncher.FormatModelDisplay(rawModel));
    }
}
