using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace DeskHub.Sessions;

internal sealed partial class SessionSources(string codex, string gemini, string orca, string home)
{
    internal static SessionSources Local()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex"),
            Path.Combine(home, ".gemini"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "orca"), home);
    }

    readonly Dictionary<string, CodexTail> tails = [];
    readonly ConcurrentDictionary<string, string> codexPaths = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> antigravityPaths = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> workBuddyPaths = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> deepSeekV4Paths = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, (long Ticks, string Model)> antigravityModelCache = new(StringComparer.Ordinal);

    internal readonly record struct DbFileStamp(
        long DbLength, long DbWriteTicks, uint ChangeCounter,
        bool HasWal, long WalLength, long WalWriteTicks, ulong WalSalt, ulong WalTailHash, ulong ShmHdrHash);

    internal static DbFileStamp ReadDbStamp(string dbPath)
    {
        var dbInfo = new FileInfo(dbPath);
        if (!dbInfo.Exists) throw new FileNotFoundException("SQLite database not found", dbPath);
        uint changeCounter = 0;
        try
        {
            using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length >= 28)
            {
                Span<byte> hdr = stackalloc byte[4];
                fs.Position = 24;
                if (fs.Read(hdr) == 4) changeCounter = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            }
        }
        catch { }

        string walPath = dbPath + "-wal";
        var walInfo = new FileInfo(walPath);
        if (!walInfo.Exists)
            return new(dbInfo.Length, dbInfo.LastWriteTimeUtc.Ticks, changeCounter, false, 0, 0, 0, 0, 0);

        ulong walSalt = 0, walTail = 0, shmHash = 0;
        try
        {
            using var ws = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long wlen = ws.Length;
            if (wlen >= 24)
            {
                Span<byte> salt = stackalloc byte[8];
                ws.Position = 16;
                if (ws.Read(salt) == 8) walSalt = BinaryPrimitives.ReadUInt64LittleEndian(salt);
            }
            if (wlen >= 16)
            {
                Span<byte> tail = stackalloc byte[16];
                ws.Position = wlen - 16;
                if (ws.Read(tail) == 16)
                    walTail = BinaryPrimitives.ReadUInt64LittleEndian(tail[..8]) ^ BinaryPrimitives.ReadUInt64LittleEndian(tail[8..]);
            }
        }
        catch { }

        // In SQLite WAL mode, commits after a checkpoint reuse the existing -wal file from frame 0
        // without changing -wal length or tail bytes. The 48-byte WalIndexHdr in -shm (iChange,
        // mxFrame, nPage, aFrameCksum, aSalt) updates atomically on every commit.
        string shmPath = dbPath + "-shm";
        if (File.Exists(shmPath))
        {
            try
            {
                using var ss = new FileStream(shmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Span<byte> shm = stackalloc byte[48];
                if (ss.Read(shm) >= 40)
                {
                    ulong h = 14695981039346656037UL;
                    for (int i = 8; i < 40; i += 8)
                    {
                        h ^= BinaryPrimitives.ReadUInt64LittleEndian(shm.Slice(i, 8));
                        h *= 1099511628211UL;
                    }
                    shmHash = h;
                }
            }
            catch { }
        }

        return new(dbInfo.Length, dbInfo.LastWriteTimeUtc.Ticks, changeCounter, true, walInfo.Length, walInfo.LastWriteTimeUtc.Ticks, walSalt, walTail, shmHash);
    }

    string? codexCachedDbPath;
    long codexDbScanUntil;
    DbFileStamp codexCachedStamp;
    List<string[]>? codexCachedThreads;
    readonly Dictionary<string, bool> codexHasTitleCol = new(StringComparer.OrdinalIgnoreCase);
    (long Ticks, long Length, Dictionary<string, (string Name, long UpdatedAtMs)> Map)? codexIndexCache;

    readonly Dictionary<string, (DbFileStamp Stamp, Session[] Rows)> antigravityDbCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (bool HasWorkspace, bool HasPreview)> antigravityColsCache = new(StringComparer.OrdinalIgnoreCase);

    DbFileStamp orcaCachedStamp;
    bool hasOrcaCachedStamp;
    bool? orcaHasExtendedChatState;
    Session[] orcaCachedRows = [];
    readonly Dictionary<string, (string Epoch, string LastActivity, string LastSequence, string DerivedTurn, string RecordSig, Session? Row)> orcaSessionCache = new(StringComparer.Ordinal);

    (long Ticks, long Length, Quota Value)? quotaFileCache;

    internal string OrcaDbPath => Path.Combine(orca, "agent-session-domain.db");
    internal string HomeDir => home;
    internal string CodexDir => codex;
    internal string GeminiDir => gemini;

    readonly ConcurrentDictionary<string, string> workspacePaths = new(StringComparer.Ordinal);

    internal string? ResolveWorkspacePath(Session session)
    {
        if (workspacePaths.TryGetValue(session.Key, out var cached) && Directory.Exists(cached))
            return cached;

        string? found = null;
        try
        {
            switch (session.Source)
            {
                case "Orca":
                {
                    if (!string.IsNullOrWhiteSpace(session.NativeId) && File.Exists(OrcaDbPath))
                    {
                        string safeId = session.NativeId.Replace("'", "''");
                        var rows = LocalDatabase.Read(OrcaDbPath, $"SELECT record_json FROM agent_session_records WHERE session_id='{safeId}' LIMIT 1");
                        if (rows.Count > 0 && rows[0].Length > 0 && !string.IsNullOrWhiteSpace(rows[0][0]))
                        {
                            static string ReadStr(JsonElement o, string k) =>
                                o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String
                                    ? el.GetString() ?? "" : "";
                            using var doc = JsonDocument.Parse(rows[0][0]);
                            var rec = doc.RootElement;
                            string ws = "";
                            if (rec.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
                            {
                                ws = ReadStr(locEl, "workspacePath");
                                if (ws.Length == 0) ws = ReadStr(locEl, "worktreePath");
                                if (ws.Length == 0) ws = ReadStr(locEl, "cwd");
                                if (ws.Length == 0)
                                {
                                    string locWsId = ReadStr(locEl, "workspaceId");
                                    int sep = locWsId.IndexOf("::", StringComparison.Ordinal);
                                    if (sep >= 0 && sep + 2 < locWsId.Length)
                                    {
                                        ws = locWsId[(sep + 2)..];
                                        int tailSep = ws.IndexOf("::", StringComparison.Ordinal);
                                        if (tailSep >= 0) ws = ws[..tailSep];
                                    }
                                }
                            }
                            if (ws.Length == 0) ws = ReadStr(rec, "worktreePath");
                            if (ws.Length == 0) ws = ReadStr(rec, "workspacePath");
                            if (ws.Length == 0) ws = ReadStr(rec, "cwd");
                            if (ws.Length > 0) found = ws;
                        }
                    }
                    break;
                }
                case "Codex":
                {
                    string id = session.Key.StartsWith("codex/", StringComparison.Ordinal) ? session.Key["codex/".Length..] : session.Key;
                    if (!string.IsNullOrWhiteSpace(id) && Directory.Exists(codex))
                    {
                        var db = Directory.EnumerateFiles(codex, "state_*.sqlite")
                            .OrderByDescending(f => Number(Path.GetFileNameWithoutExtension(f)[6..])).FirstOrDefault();
                        if (db != null)
                        {
                            string safeId = id.Replace("'", "''");
                            var rows = LocalDatabase.Read(db, $"SELECT cwd FROM threads WHERE id='{safeId}' LIMIT 1");
                            if (rows.Count > 0 && rows[0].Length > 0 && !string.IsNullOrWhiteSpace(rows[0][0]))
                                found = rows[0][0];
                        }
                    }
                    break;
                }
                case "Antigravity":
                {
                    string id = session.Key.StartsWith("antigravity/", StringComparison.Ordinal) ? session.Key["antigravity/".Length..] : session.Key;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        string safeId = id.Replace("'", "''");
                        foreach (string folder in new[] { "antigravity", "antigravity-cli", "antigravity-ide" })
                        {
                            string dbPath = Path.Combine(gemini, folder, "conversation_summaries.db");
                            if (!File.Exists(dbPath)) continue;
                            var rows = LocalDatabase.Read(dbPath, $"SELECT workspace_uris FROM conversation_summaries WHERE conversation_id='{safeId}' LIMIT 1");
                            if (rows.Count > 0 && rows[0].Length > 0 && !string.IsNullOrWhiteSpace(rows[0][0]))
                            {
                                found = ParseFirstWorkspaceUriPath(rows[0][0]);
                                if (!string.IsNullOrWhiteSpace(found)) break;
                            }
                        }
                    }
                    break;
                }
                case "WorkBuddy":
                {
                    string id = session.Key.StartsWith("workbuddy/", StringComparison.Ordinal) ? session.Key["workbuddy/".Length..] : session.Key;
                    string dbPath = Path.Combine(home, ".workbuddy", "workbuddy.db");
                    if (!string.IsNullOrWhiteSpace(id) && File.Exists(dbPath))
                    {
                        string safeId = id.Replace("'", "''");
                        var rows = LocalDatabase.Read(dbPath, $"SELECT cwd FROM sessions WHERE id='{safeId}' LIMIT 1");
                        if (rows.Count > 0 && rows[0].Length > 0 && !string.IsNullOrWhiteSpace(rows[0][0]))
                            found = rows[0][0];
                    }
                    break;
                }
                case "DeepSeek Harness":
                {
                    string? path = ResolveDeepSeekSessionPath(session.Key);
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var doc = JsonDocument.Parse(fs);
                        if (doc.RootElement.TryGetProperty("record", out var rec) &&
                            rec.TryGetProperty("rows", out var rowsEl) &&
                            rowsEl.TryGetProperty("workingDirectory", out var wd) &&
                            wd.TryGetProperty("val", out var wdv) &&
                            wdv.ValueKind == JsonValueKind.String)
                        {
                            found = wdv.GetString();
                        }
                    }
                    break;
                }
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(found))
        {
            string clean = found.Trim().Trim('"');
            if (clean.StartsWith(@"\\?\", StringComparison.Ordinal)) clean = clean[4..];
            if (Directory.Exists(clean))
            {
                workspacePaths[session.Key] = clean;
                return clean;
            }
        }
        return null;
    }

    static string? ParseFirstWorkspaceUriPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        try
        {
            if (s.StartsWith('['))
            {
                using var doc = JsonDocument.Parse(s);
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    string u = el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
                    string? p = UriToLocalDir(u);
                    if (!string.IsNullOrWhiteSpace(p)) return p;
                }
                return null;
            }
        }
        catch { }
        foreach (var part in s.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string? p = UriToLocalDir(part);
            if (!string.IsNullOrWhiteSpace(p)) return p;
        }
        return null;
    }

    static string? UriToLocalDir(string raw)
    {
        string s = raw.Trim().Trim('"');
        if (s.Length == 0) return null;
        if (s.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            s = uri.LocalPath;
        }
        return Directory.Exists(s) ? s : null;
    }

    internal string? ResolveCodexQueueDbPath()
    {
        try
        {
            if (!Directory.Exists(codex)) return null;
            return Directory.EnumerateFiles(codex, "queue_*.sqlite")
                .OrderByDescending(f => Number(Path.GetFileNameWithoutExtension(f)[6..]))
                .FirstOrDefault();
        }
        catch { return null; }
    }

    internal string? ResolveCodexRolloutPath(string key)
    {
        if (codexPaths.TryGetValue(key, out var p) && File.Exists(p)) return p;
        string id = key.StartsWith("codex/", StringComparison.Ordinal) ? key["codex/".Length..] : key;
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            var db = Directory.EnumerateFiles(codex, "state_*.sqlite")
                .OrderByDescending(f => Number(Path.GetFileNameWithoutExtension(f)[6..])).FirstOrDefault();
            if (db != null)
            {
                string safeId = id.Replace("'", "''");
                var rows = LocalDatabase.Read(db, $"SELECT rollout_path FROM threads WHERE id='{safeId}' LIMIT 1");
                if (rows.Count > 0 && rows[0].Length > 0)
                {
                    var raw = rows[0][0].StartsWith(@"\\?\", StringComparison.Ordinal) ? rows[0][0][4..] : rows[0][0];
                    if (File.Exists(raw))
                    {
                        codexPaths[key] = raw;
                        return raw;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    internal string? ResolveAntigravityTranscriptPath(string key)
    {
        if (antigravityPaths.TryGetValue(key, out var cached) && File.Exists(cached)) return cached;
        string id = key.StartsWith("antigravity/", StringComparison.Ordinal) ? key["antigravity/".Length..] : key;
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (string folder in new[] { "antigravity", "antigravity-cli", "antigravity-ide" })
        {
            string candidate = Path.Combine(gemini, folder, "brain", id, ".system_generated", "logs", "transcript.jsonl");
            if (File.Exists(candidate)) { antigravityPaths[key] = candidate; return candidate; }
        }
        try
        {
            string agySessions = Path.Combine(orca, "agy-sessions");
            if (Directory.Exists(agySessions))
            {
                foreach (var dir in Directory.EnumerateDirectories(agySessions))
                {
                    string candidate = Path.Combine(dir, "brain", id, ".system_generated", "logs", "transcript.jsonl");
                    if (File.Exists(candidate)) { antigravityPaths[key] = candidate; return candidate; }
                }
            }
        }
        catch { }
        return null;
    }

    internal string? ResolveWorkBuddyTranscriptPath(string key)
    {
        if (workBuddyPaths.TryGetValue(key, out var cached) && File.Exists(cached)) return cached;
        string id = key.StartsWith("workbuddy/", StringComparison.Ordinal) ? key["workbuddy/".Length..] : key;
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            string projectsDir = Path.Combine(home, ".workbuddy", "projects");
            if (Directory.Exists(projectsDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(projectsDir))
                {
                    string candidate = Path.Combine(dir, id + ".jsonl");
                    if (File.Exists(candidate)) { workBuddyPaths[key] = candidate; return candidate; }
                }
            }
        }
        catch { }
        return null;
    }

    internal string? ResolveDeepSeekSessionPath(string key)
    {
        string id = key.StartsWith("deepseek/", StringComparison.Ordinal) ? key["deepseek/".Length..] : key;
        if (string.IsNullOrWhiteSpace(id)) return null;
        string candidate = Path.Combine(home, ".dsh", "storages", "session_projcache", "sessions", $"session-{id}.json");
        return File.Exists(candidate) ? candidate : null;
    }

    internal string? ResolveDeepSeekV4LogPath(string key)
    {
        if (deepSeekV4Paths.TryGetValue(key, out var cached) && File.Exists(cached)) return cached;
        string id = key.StartsWith("deepseek/", StringComparison.Ordinal) ? key["deepseek/".Length..] : key;
        if (string.IsNullOrWhiteSpace(id)) return null;
        string folderName = id.StartsWith("session-", StringComparison.Ordinal) ? id : "session-" + id;
        try
        {
            string sessionsDir = Path.Combine(home, ".dsh", "sessions");
            if (Directory.Exists(sessionsDir))
            {
                foreach (var wsDir in Directory.EnumerateDirectories(sessionsDir))
                {
                    string candidate = Path.Combine(wsDir, folderName, "session.v4.jsonl.zstd");
                    if (File.Exists(candidate))
                    {
                        deepSeekV4Paths[key] = candidate;
                        return candidate;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    internal string DeepSeekAttachmentsObjectsDir => Path.Combine(home, ".dsh", "attachments", "v1", "objects");

    internal Quota ReadQuota()
    {
        string path = Path.Combine(orca, "orca-usage-readings.json");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // If no fallback codex limits exist and the quota file hasn't changed, reuse cached result when still fresh.
        var info = new FileInfo(path);
        bool hasTailLimits = tails.Values.Any(t => t.Limits.Count > 0);
        if (!hasTailLimits && info.Exists && quotaFileCache is { } qc &&
            qc.Ticks == info.LastWriteTimeUtc.Ticks && qc.Length == info.Length)
            return qc.Value;
        var q = Quota.Read(path, now, tails.Values);
        if (!hasTailLimits && info.Exists)
            quotaFileCache = (info.LastWriteTimeUtc.Ticks, info.Length, q);
        else
            quotaFileCache = null;
        return q;
    }

    readonly byte[] buffer = new byte[65536];

    static string Title(string value, string key)
    {
        var title = value.Split(['\r', '\n'], 2)[0].Trim();
        return title.Length == 0 ? $"会话 {key[..Math.Min(8, key.Length)]}" : title;
    }
    static long Number(string value) => long.TryParse(value, out long n) && n is > 0 and <= 253402300799999 ? n : 0;
    static long Date(string value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var date) ? Math.Max(0, date.ToUnixTimeMilliseconds()) : 0;

    Dictionary<string, (string Name, long UpdatedAtMs)> ReadCodexSessionIndexCached()
    {
        string path = Path.Combine(codex, "session_index.jsonl");
        var info = new FileInfo(path);
        if (!info.Exists) return [];
        if (codexIndexCache is { } cached && cached.Ticks == info.LastWriteTimeUtc.Ticks && cached.Length == info.Length)
            return cached.Map;
        var map = new Dictionary<string, (string Name, long UpdatedAtMs)>(StringComparer.Ordinal);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            while (sr.ReadLine() is { } line)
            {
                if (line.Length < 10 || !line.Contains("\"thread_name\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    string id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "").Trim() : "";
                    string name = root.TryGetProperty("thread_name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? "").Trim() : "";
                    if (id.Length == 0 || name.Length == 0) continue;
                    long updatedMs = root.TryGetProperty("updated_at", out var uEl) && uEl.ValueKind == JsonValueKind.String ? Date(uEl.GetString() ?? "") : 0;
                    map[id] = (name, updatedMs);
                }
                catch { }
            }
            codexIndexCache = (info.LastWriteTimeUtc.Ticks, info.Length, map);
        }
        catch { }
        return map;
    }

    internal Session[] Codex()
    {
        long nowTick = Environment.TickCount64;
        string? db = codexCachedDbPath;
        if (db == null || nowTick >= codexDbScanUntil || !File.Exists(db))
        {
            db = Directory.EnumerateFiles(codex, "state_*.sqlite")
                .OrderByDescending(p => Number(Path.GetFileNameWithoutExtension(p)[6..])).FirstOrDefault()
                ?? throw new FileNotFoundException();
            codexDbScanUntil = nowTick + 30_000;
        }
        var stamp = ReadDbStamp(db);
        List<string[]> rows;
        if (codexCachedThreads != null && string.Equals(codexCachedDbPath, db, StringComparison.OrdinalIgnoreCase) && stamp == codexCachedStamp)
        {
            rows = codexCachedThreads;
        }
        else
        {
            if (!codexHasTitleCol.TryGetValue(db, out bool hasTitleCol))
            {
                var cols = LocalDatabase.Read(db, "PRAGMA table_info(threads)");
                hasTitleCol = cols.Any(c => c.Length > 1 && string.Equals(c[1], "title", StringComparison.OrdinalIgnoreCase));
                codexHasTitleCol[db] = hasTitleCol;
            }
            string titleFallbackCol = hasTitleCol ? ",substr(coalesce(title,''),1,120)" : ",''";
            // Unary '+' prevents SQLite from choosing idx_threads_archived + temp B-tree sort
            // so it walks idx_threads_updated_at_ms DESC and stops after 32 matching rows.
            rows = LocalDatabase.Read(db, $"""
                SELECT id,rollout_path,substr(coalesce(name,''),1,120),cwd,updated_at_ms{titleFallbackCol} FROM threads
                WHERE +archived=0 AND coalesce(thread_source,'user')='user'
                  AND coalesce(originator,'') NOT LIKE 'orca%' AND source NOT LIKE '%subagent%'
                ORDER BY updated_at_ms DESC LIMIT 32
                """);
            codexCachedDbPath = db;
            codexCachedStamp = stamp;
            codexCachedThreads = rows;
        }
        var indexNames = ReadCodexSessionIndexCached();
        var result = new List<Session>();
        var paths = new HashSet<string>();
        var root = Path.GetFullPath(Path.Combine(codex, "sessions")) + Path.DirectorySeparatorChar;
        foreach (var r in rows)
        {
            var path = r[1].StartsWith(@"\\?\", StringComparison.Ordinal) ? r[1][4..] : r[1];
            if (!Path.IsPathFullyQualified(path) || !Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase)
                || !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) continue;
            paths.Add(path);
            codexPaths["codex/" + r[0]] = path;
            if (!tails.TryGetValue(path, out var tail)) tails[path] = tail = new();
            var projectName = string.IsNullOrWhiteSpace(r[3]) ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(r[3]));
            long dbUpdatedMs = Number(r[4]);
            string rawTitle = r[2].Trim();
            if (indexNames.TryGetValue(r[0], out var idxEntry) &&
                (rawTitle.Length == 0 || (idxEntry.UpdatedAtMs > dbUpdatedMs && idxEntry.Name.Length > 0)))
            {
                rawTitle = idxEntry.Name;
            }
            if (rawTitle.Length == 0 && r.Length > 5) rawTitle = r[5].Trim();
            var title = Title(rawTitle.Length == 0 ? projectName : rawTitle, r[0]);
            try
            {
                var session = tail.Read(path, "codex/" + r[0], title, buffer);
                result.Add(session with { Time = session.Time == 0 ? dbUpdatedMs : session.Time, Project = projectName });
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                result.Add(new("Codex", "codex/" + r[0], title, Session.Unknown, dbUpdatedMs, "", Project: projectName));
            }
        }
        foreach (var path in tails.Keys.Except(paths).ToArray()) tails.Remove(path);
        return result.ToArray();
    }

    internal Session[] Antigravity()
    {
        List<Session> result = [];
        Exception? problem = null;
        int successes = 0;
        foreach (string folder in new[] { "antigravity", "antigravity-cli", "antigravity-ide" })
        {
            var db = Path.Combine(gemini, folder, "conversation_summaries.db");
            if (!File.Exists(db)) continue;
            try
            {
                var stamp = ReadDbStamp(db);
                if (antigravityDbCache.TryGetValue(db, out var cachedDb) && cachedDb.Stamp == stamp)
                {
                    result.AddRange(cachedDb.Rows);
                    successes++;
                    continue;
                }
                if (!antigravityColsCache.TryGetValue(db, out var colInfo))
                {
                    var cols = LocalDatabase.Read(db, "PRAGMA table_info(conversation_summaries)");
                    bool hasWsCol = cols.Any(c => c.Length > 1 && string.Equals(c[1], "workspace_uris", StringComparison.OrdinalIgnoreCase));
                    bool hasPreviewCol = cols.Any(c => c.Length > 1 && string.Equals(c[1], "preview", StringComparison.OrdinalIgnoreCase));
                    colInfo = (hasWsCol, hasPreviewCol);
                    antigravityColsCache[db] = colInfo;
                }
                string titleExpr = colInfo.HasPreview
                    ? "substr(coalesce(nullif(trim(title),''),preview,''),1,120)"
                    : "substr(coalesce(title,''),1,120)";
                string wsSelect = colInfo.HasWorkspace ? ",workspace_uris" : ",''";
                var rows = LocalDatabase.Read(db, $"""
                    SELECT conversation_id,{titleExpr},status,not_fully_idle,killed,
                           last_modified_time,last_user_input_time{wsSelect} FROM conversation_summaries
                    WHERE coalesce(parent_conversation_id,'')='' AND status<>''
                    ORDER BY last_modified_time DESC LIMIT 64
                    """);
                var folderSessions = new List<Session>(rows.Count);
                foreach (var r in rows)
                {
                    string state = r[4] == "1" ? Session.Stopped : r[2] switch
                    {
                        "CASCADE_RUN_STATUS_IDLE" when r[3] != "1" => Session.Idle,
                        "CASCADE_RUN_STATUS_WAITING_FOR_USER" or "CASCADE_RUN_STATUS_WAITING_FOR_USER_INPUT" => Session.Waiting,
                        "CASCADE_RUN_STATUS_RUNNING" or "CASCADE_RUN_STATUS_IDLE" => Session.Running,
                        "CASCADE_RUN_STATUS_ERROR" or "CASCADE_RUN_STATUS_FAILED" => Session.Failed,
                        "CASCADE_RUN_STATUS_CANCELLED" => Session.Stopped,
                        _ => Session.Unknown
                    };
                    string key = "antigravity/" + r[0];
                    string project = r.Length > 7 ? ExtractProjectFromWorkspaceUris(r[7]) : "";
                    string model = ReadAntigravityModelCached(key);
                    folderSessions.Add(new("Antigravity", key, Title(r[1], r[0]), state, Date(r[5]), Date(r[6]).ToString(), Project: project, Model: model));
                }
                var arr = folderSessions.ToArray();
                antigravityDbCache[db] = (stamp, arr);
                result.AddRange(arr);
                successes++;
            }
            catch (IOException e) { problem = e; }
        }
        if (successes == 0) throw problem ?? new FileNotFoundException();
        return result.OrderByDescending(s => s.Time).DistinctBy(s => s.Key).ToArray();
    }

    internal Session[] Orca()
    {
        string dbPath = Path.Combine(orca, "agent-session-domain.db");
        var stamp = ReadDbStamp(dbPath);
        if (hasOrcaCachedStamp && stamp == orcaCachedStamp)
            return orcaCachedRows;

        return LocalDatabase.ReadScope(dbPath, db =>
        {
            if (orcaHasExtendedChatState == null)
            {
                var cols = db.Query("PRAGMA table_info(journal_chat_state)");
                bool hasSeq = cols.Any(c => c.Length > 1 && string.Equals(c[1], "last_sequence", StringComparison.OrdinalIgnoreCase));
                bool hasDerived = cols.Any(c => c.Length > 1 && string.Equals(c[1], "derived_turn_item_id", StringComparison.OrdinalIgnoreCase));
                orcaHasExtendedChatState = hasSeq && hasDerived;
            }

            if (orcaHasExtendedChatState == true)
            {
                // Lightweight header query (top 64 sessions + agent_session_records metadata for renames/open-turn changes).
                var headers = db.Query("""
                    SELECT s.session_id, s.epoch, s.last_activity_at, s.last_sequence, coalesce(s.derived_turn_item_id,''),
                           coalesce(r.record_json,'')
                    FROM (
                        SELECT session_id, epoch, last_activity_at, last_sequence, derived_turn_item_id
                        FROM journal_chat_state
                        WHERE epoch IS NOT NULL
                        ORDER BY last_activity_at DESC
                        LIMIT 64
                    ) s
                    LEFT JOIN agent_session_records r USING(session_id)
                    """);

                var dirtyIds = new List<string>();
                var activeIds = new HashSet<string>(StringComparer.Ordinal);
                var recordSigs = new Dictionary<string, string>(headers.Count, StringComparer.Ordinal);
                foreach (var h in headers)
                {
                    string sid = h[0];
                    activeIds.Add(sid);
                    string recSig = ExtractOrcaRecordSig(h[5]);
                    recordSigs[sid] = recSig;
                    if (!orcaSessionCache.TryGetValue(sid, out var cached) ||
                        cached.Epoch != h[1] ||
                        cached.LastActivity != h[2] ||
                        cached.LastSequence != h[3] ||
                        cached.DerivedTurn != h[4] ||
                        cached.RecordSig != recSig ||
                        cached.Row is null or { Active: true })
                    {
                        dirtyIds.Add(sid);
                    }
                }

                if (dirtyIds.Count > 0)
                {
                    string inClause = string.Join(",", dirtyIds.Select(id => "'" + id.Replace("'", "''") + "'"));
                    var fetched = db.Query($"""
                        SELECT s.session_id, r.record_json, s.last_activity_at, j.lifecycle_state,
                               CAST(j.turn_completed_at AS INTEGER), coalesce(j.turn_id, j.item_id), j.unverified_end,
                               q.item_id, q.payload_json,
                               CASE WHEN j.lifecycle_state='completed' THEN
                                 EXISTS(SELECT 1 FROM journal_items
                                   WHERE session_id=s.session_id AND epoch=s.epoch AND ordinal>j.ordinal
                                     AND hidden=0 AND kind='message' AND message_role='user' AND turn_item_id IS NULL)
                               ELSE 0 END,
                               a.kind, a.payload_json
                        FROM journal_chat_state s JOIN agent_session_records r USING(session_id)
                        JOIN journal_items j ON j.session_id=s.session_id AND j.epoch=s.epoch
                          AND j.item_id=COALESCE(NULLIF(s.derived_turn_item_id,''), (
                            SELECT item_id FROM journal_items
                            WHERE session_id=s.session_id AND epoch=s.epoch AND turn_marker=1 AND hidden=0
                            ORDER BY sequence DESC, sequence_index DESC, ordinal DESC LIMIT 1
                          ))
                        LEFT JOIN journal_items q ON q.session_id=s.session_id AND q.epoch=s.epoch
                          AND q.item_id=CASE WHEN j.lifecycle_state IN ('running','pending','waiting') THEN (
                            SELECT item_id FROM journal_items
                            WHERE session_id=s.session_id AND epoch=s.epoch AND turn_item_id=j.item_id
                              AND hidden=0 AND kind IN ('approval','question') AND lifecycle_state='pending'
                            ORDER BY sequence DESC, sequence_index DESC, ordinal DESC LIMIT 1
                          ) END
                        LEFT JOIN journal_items a ON a.session_id=s.session_id AND a.epoch=s.epoch
                          AND a.item_id=CASE WHEN j.lifecycle_state IN ('running','pending','waiting') THEN (
                            SELECT item_id FROM journal_items
                            WHERE session_id=s.session_id AND epoch=s.epoch AND ordinal>j.ordinal AND turn_item_id=j.item_id
                              AND hidden=0 AND kind IN ('tool-call','diff','question','approval')
                            ORDER BY ordinal DESC LIMIT 1
                          ) END
                        WHERE s.session_id IN ({inClause})
                        """);

                    var byId = new Dictionary<string, Session>(StringComparer.Ordinal);
                    foreach (var r in fetched)
                    {
                        if (ParseOrcaRow(r) is { } parsed) byId[r[0]] = parsed;
                    }
                    foreach (var h in headers)
                    {
                        if (!dirtyIds.Contains(h[0])) continue;
                        byId.TryGetValue(h[0], out var parsed);
                        orcaSessionCache[h[0]] = (h[1], h[2], h[3], h[4], recordSigs[h[0]], parsed);
                    }
                }

                foreach (var stale in orcaSessionCache.Keys.Where(k => !activeIds.Contains(k)).ToArray())
                    orcaSessionCache.Remove(stale);

                var list = new List<Session>(headers.Count);
                foreach (var h in headers)
                {
                    if (orcaSessionCache.TryGetValue(h[0], out var entry) && entry.Row != null)
                        list.Add(entry.Row);
                }
                orcaCachedRows = list.ToArray();
                orcaCachedStamp = stamp;
                hasOrcaCachedStamp = true;
                return orcaCachedRows;
            }

            // Fallback query for minimal schemas without last_sequence/derived_turn_item_id (e.g. unit test fixtures).
            var rows = db.Query("""
                WITH recent AS MATERIALIZED (
                  SELECT session_id, epoch, last_activity_at
                  FROM journal_chat_state
                  WHERE epoch IS NOT NULL
                  ORDER BY last_activity_at DESC
                  LIMIT 64
                )
                SELECT s.session_id, r.record_json, s.last_activity_at, j.lifecycle_state,
                       CAST(j.turn_completed_at AS INTEGER), coalesce(j.turn_id, j.item_id), j.unverified_end,
                       q.item_id, q.payload_json,
                       CASE WHEN j.lifecycle_state='completed' THEN
                         EXISTS(SELECT 1 FROM journal_items
                           WHERE session_id=s.session_id AND epoch=s.epoch AND ordinal>j.ordinal
                             AND hidden=0 AND kind='message' AND message_role='user' AND turn_item_id IS NULL)
                       ELSE 0 END,
                       a.kind, a.payload_json
                FROM recent s JOIN agent_session_records r USING(session_id)
                JOIN journal_items j ON j.session_id=s.session_id AND j.epoch=s.epoch
                  AND j.item_id=(SELECT item_id FROM journal_items
                    WHERE session_id=s.session_id AND epoch=s.epoch AND turn_marker=1 AND hidden=0
                    ORDER BY ordinal DESC LIMIT 1)
                LEFT JOIN journal_items q ON q.session_id=s.session_id AND q.epoch=s.epoch
                  AND q.item_id=CASE WHEN j.lifecycle_state IN ('running','pending','waiting') THEN (
                    SELECT item_id FROM journal_items
                    WHERE session_id=s.session_id AND epoch=s.epoch AND turn_item_id=j.item_id
                      AND hidden=0 AND kind IN ('approval','question') AND lifecycle_state='pending'
                    ORDER BY sequence DESC, sequence_index DESC, ordinal DESC LIMIT 1
                  ) END
                LEFT JOIN journal_items a ON a.session_id=s.session_id AND a.epoch=s.epoch
                  AND a.item_id=CASE WHEN j.lifecycle_state IN ('running','pending','waiting') THEN (
                    SELECT item_id FROM journal_items
                    WHERE session_id=s.session_id AND epoch=s.epoch AND ordinal>j.ordinal AND turn_item_id=j.item_id
                      AND hidden=0 AND kind IN ('tool-call','diff','question','approval')
                    ORDER BY ordinal DESC LIMIT 1
                  ) END
                ORDER BY s.last_activity_at DESC
                """);
            var result = new List<Session>(rows.Count);
            foreach (var r in rows)
            {
                if (ParseOrcaRow(r) is { } parsed) result.Add(parsed);
            }
            orcaCachedRows = result.ToArray();
            orcaCachedStamp = stamp;
            hasOrcaCachedStamp = true;
            return orcaCachedRows;
        });
    }

    static string ExtractOrcaTitle(JsonElement record)
    {
        static string Field(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        string name = Field(record, "conversationName").Trim();
        if (name.Length > 0) return name;
        if (record.TryGetProperty("providerConversationTitle", out var pct) && pct.ValueKind == JsonValueKind.Object)
        {
            string pt = Field(pct, "title").Trim();
            if (pt.Length > 0) return pt;
        }
        return "";
    }

    static string ExtractOrcaRecordSig(string recordJson)
    {
        if (string.IsNullOrEmpty(recordJson)) return "";
        static string Field(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        try
        {
            using var doc = JsonDocument.Parse(recordJson);
            var root = doc.RootElement;
            string name = ExtractOrcaTitle(root);
            string lastState = root.TryGetProperty("lastTurn", out var lt) ? Field(lt, "state") : "";
            string model = root.TryGetProperty("options", out var opt) ? Field(opt, "model") : "";
            if (model.Length == 0) model = Field(root, "model");
            return string.Concat(name, "\0", lastState, "\0", model);
        }
        catch { return ""; }
    }

    Session? ParseOrcaRow(string[] r)
    {
        static string Field(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        try
        {
            using var json = JsonDocument.Parse(r[1]);
            var record = json.RootElement;
            string provider = Field(record, "provider");
            string key = "orca/" + r[0];
            if (record.TryGetProperty("providerHandleChain", out var chain) && chain.ValueKind == JsonValueKind.Array &&
                chain.GetArrayLength() > 0 && chain[chain.GetArrayLength() - 1].TryGetProperty("handle", out var handle))
            {
                var id = Field(handle, provider == "codex" ? "threadId" : "nativeId");
                if (id.Length > 0) key = provider + "/" + id;
            }
            long at = Number(r[4]), requestedAt = 0;
            // Orca can save the next user message before creating its turn.
            // Never announce the previous completion during that interval.
            bool submitting = r[3] == "completed" && (r[9] == "1" ||
                (record.TryGetProperty("lastTurn", out var last) && Field(last, "state") == "open"));
            var state = r[3] switch
            {
                _ when submitting => Session.Running,
                "running" or "pending" or "waiting" => Session.Running,
                "completed" when r[6] != "1" && at > 0 => Session.Complete,
                "interrupted" or "cancelled" => Session.Stopped,
                "failed" or "error" => Session.Failed,
                _ => Session.Unknown
            };
            if (submitting || at == 0) at = Number(r[2]);
            int questions = 0;
            if (r[7].Length > 0)
            {
                // Orca keeps the parent turn running while the user answers.
                state = Session.Waiting;
                try
                {
                    using var request = JsonDocument.Parse(r[8]);
                    var root = request.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("observedAt", out var time)) requestedAt = Number(time.ToString());
                        if (root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object &&
                            body.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array)
                            questions = list.GetArrayLength();
                    }
                }
                catch (JsonException) { } // The pending item itself is sufficient.
            }
            string activity = "";
            if (state == Session.Waiting && r[8].Length > 0)
                activity = SessionActivityReader.SummarizeOrcaPayload("question", r[8]);
            else if (state is Session.Running or Session.Waiting && r.Length > 11 && r[10].Length > 0)
                activity = SessionActivityReader.SummarizeOrcaPayload(r[10], r[11]);

            string wsPath = "";
            if (record.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                wsPath = Field(locEl, "workspacePath");
                if (wsPath.Length == 0) wsPath = Field(locEl, "worktreePath");
                if (wsPath.Length == 0) wsPath = Field(locEl, "cwd");
                if (wsPath.Length == 0)
                {
                    string locWsId = Field(locEl, "workspaceId");
                    int sep = locWsId.IndexOf("::", StringComparison.Ordinal);
                    if (sep >= 0 && sep + 2 < locWsId.Length)
                    {
                        wsPath = locWsId[(sep + 2)..];
                        int tailSep = wsPath.IndexOf("::", StringComparison.Ordinal);
                        if (tailSep >= 0) wsPath = wsPath[..tailSep];
                    }
                }
            }
            if (wsPath.Length == 0) wsPath = Field(record, "worktreePath");
            if (wsPath.Length == 0) wsPath = Field(record, "workspacePath");
            if (wsPath.Length == 0) wsPath = Field(record, "cwd");
            if (wsPath.Length == 0)
            {
                string wtId = Field(record, "worktreeId");
                int sep = wtId.IndexOf("::", StringComparison.Ordinal);
                if (sep >= 0 && sep + 2 < wtId.Length) wsPath = wtId[(sep + 2)..];
            }
            string project = FormatProjectFromPath(wsPath);

            string rawModel = "";
            if (record.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Object)
                rawModel = Field(optEl, "model");
            if (rawModel.Length == 0 && record.TryGetProperty("providerHandleChain", out var modChain) &&
                modChain.ValueKind == JsonValueKind.Array)
            {
                for (int ci = modChain.GetArrayLength() - 1; ci >= 0 && rawModel.Length == 0; ci--)
                {
                    var link = modChain[ci];
                    if (link.ValueKind == JsonValueKind.Object && link.TryGetProperty("handle", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
                    {
                        string cursor = Field(hEl, "resumeCursor");
                        if (cursor.Length > 0 && cursor.StartsWith('{'))
                        {
                            try
                            {
                                using var cDoc = JsonDocument.Parse(cursor);
                                rawModel = Field(cDoc.RootElement, "model");
                            }
                            catch { }
                        }
                    }
                }
            }
            if (rawModel.Length == 0) rawModel = Field(record, "model");
            if (rawModel.Length == 0) rawModel = Field(record, "modelId");
            if (rawModel.Length == 0) rawModel = Field(record, "selectedModel");
            if (rawModel.Length == 0 && record.TryGetProperty("lastTurn", out var ltEl) && ltEl.ValueKind == JsonValueKind.Object)
            {
                rawModel = Field(ltEl, "model");
                if (rawModel.Length == 0) rawModel = Field(ltEl, "modelId");
            }
            string effort = Field(record, "effort");
            if (effort.Length == 0) effort = Field(record, "reasoningEffort");
            string modelDisplay = SessionLauncher.FormatModelDisplay(
                effort.Length > 0 && rawModel.Length > 0 && !rawModel.Contains(effort, StringComparison.OrdinalIgnoreCase)
                    ? $"{rawModel}-{effort}"
                    : rawModel);
            if (modelDisplay.Length == 0 && provider == "antigravity")
                modelDisplay = ReadAntigravityModelCached(key);

            return new("Orca", key, Title(ExtractOrcaTitle(record), r[0]), state,
                Math.Max(at, requestedAt), submitting ? "" : r[5],
                provider switch { "codex" => "Codex", "antigravity" => "Antigravity", _ => provider },
                r[7], requestedAt, questions, activity, r[0], project, modelDisplay);
        }
        catch (JsonException) { return null; }
    }

    static string FormatProjectFromPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        string cleaned = rawPath.Trim();
        int extraMeta = cleaned.IndexOf("::", StringComparison.Ordinal);
        if (extraMeta >= 0) cleaned = cleaned[..extraMeta].Trim();
        if (cleaned.StartsWith("folder:", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("workspace:", StringComparison.OrdinalIgnoreCase))
            return "";
        string norm = cleaned.Replace('/', '\\').TrimEnd('\\');
        if (norm.Length == 0 || (!norm.Contains('\\') && !norm.Contains(':'))) return "";
        const string wtMarker = @"\.orca\worktrees\";
        int wtIdx = norm.IndexOf(wtMarker, StringComparison.OrdinalIgnoreCase);
        if (wtIdx >= 0)
        {
            string rest = norm[(wtIdx + wtMarker.Length)..];
            var parts = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return string.Equals(parts[0], parts[1], StringComparison.OrdinalIgnoreCase)
                    ? parts[0]
                    : $"{parts[0]}/{parts[1]}";
            if (parts.Length == 1) return parts[0];
        }
        return Path.GetFileName(norm);
    }

    static string ExtractProjectFromWorkspaceUris(string urisJson)
    {
        if (string.IsNullOrWhiteSpace(urisJson)) return "";
        string raw = urisJson.Trim();
        string? firstUri = null;
        if (raw.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                        {
                            string s = (el.GetString() ?? "").Trim();
                            if (s.Length > 0) { firstUri = s; break; }
                        }
                    }
                }
            }
            catch { }
        }
        else if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            firstUri = raw;
        }
        if (string.IsNullOrEmpty(firstUri)) return "";
        try
        {
            string decoded = Uri.UnescapeDataString(firstUri);
            if (decoded.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                decoded = decoded["file:///".Length..];
            else if (decoded.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                decoded = decoded["file://".Length..];
            return FormatProjectFromPath(decoded);
        }
        catch { return ""; }
    }

    string ReadAntigravityModelCached(string key)
    {
        string? path = ResolveAntigravityTranscriptPath(key);
        if (string.IsNullOrEmpty(path)) return "";
        try
        {
            long ticks = File.GetLastWriteTimeUtc(path).Ticks;
            if (antigravityModelCache.TryGetValue(key, out var cached) && cached.Ticks == ticks)
                return cached.Model;

            string foundModel = "";
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long len = fs.Length;
                int toRead = (int)Math.Min(len, 48 * 1024);
                fs.Position = len - toRead;
                var bytes = new byte[toRead];
                int n = fs.Read(bytes, 0, toRead);
                string text = System.Text.Encoding.UTF8.GetString(bytes, 0, n);
                var lines = text.Split('\n');
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string line = lines[i].Trim();
                    if (line.Length < 10 || !line.Contains("\"model\"", StringComparison.Ordinal)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("model", out var mEl) &&
                            mEl.ValueKind == JsonValueKind.String)
                        {
                            string raw = (mEl.GetString() ?? "").Trim();
                            if (raw.Length > 0)
                            {
                                foundModel = SessionLauncher.FormatModelDisplay(raw);
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }
            if (antigravityModelCache.Count > 128) antigravityModelCache.Clear();
            antigravityModelCache[key] = (ticks, foundModel);
            return foundModel;
        }
        catch { return ""; }
    }
}
