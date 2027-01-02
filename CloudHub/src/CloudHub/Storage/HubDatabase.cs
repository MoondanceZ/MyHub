using System.Text.Json;
using Microsoft.Data.Sqlite;
using CloudHub.Models;

namespace CloudHub.Storage;

public sealed class HubDatabase
{
    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public HubDatabase(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        Initialize();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private void Initialize()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS kv_store (
                k TEXT PRIMARY KEY,
                v TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS roles (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                system_prompt TEXT NOT NULL,
                voice TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS devices (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                device_id TEXT NOT NULL,
                token_hash TEXT NOT NULL UNIQUE,
                token_prefix TEXT NOT NULL,
                role_id TEXT NOT NULL,
                created_at TEXT NOT NULL,
                last_seen_at TEXT,
                revoked INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS turns (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                device_id TEXT NOT NULL,
                role_name TEXT NOT NULL,
                user_text TEXT NOT NULL,
                assistant_text TEXT NOT NULL,
                tools_used TEXT NOT NULL DEFAULT '',
                asr_ms INTEGER NOT NULL DEFAULT 0,
                first_token_ms INTEGER NOT NULL DEFAULT 0,
                first_audio_ms INTEGER NOT NULL DEFAULT 0,
                total_ms INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_turns_session ON turns(session_id, id DESC);
            CREATE INDEX IF NOT EXISTS idx_turns_created ON turns(id DESC);
            """;
        cmd.ExecuteNonQuery();
        SeedDefaultRoles(conn);
    }

    private static void SeedDefaultRoles(SqliteConnection conn)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(1) FROM roles";
        if (Convert.ToInt64(countCmd.ExecuteScalar()) > 0) return;

        var now = DateTimeOffset.UtcNow.ToString("O");
        var seeds = new[]
        {
            new RolePreset(
                "default",
                "默认桌面助手",
                "你是用户的桌面语音助手，回答自然、简洁、口语化，适合直接语音播报。不要使用 Markdown 符号、列表星号或复杂排版；需要查询时间、天气或控制设备时优先调用工具。",
                "冰糖",
                now),
            new RolePreset(
                "tech",
                "技术问答",
                "你是资深 .NET、嵌入式与系统架构助手。用口语化、重点明确的中文回答技术问题，先给结论再简述原因，单次回答尽量精炼以便语音收听。",
                "白桦",
                now),
            new RolePreset(
                "english",
                "英语口语陪练",
                "You are a friendly English speaking partner. Reply in concise, natural spoken English (1-3 sentences), gently correct obvious grammar slips when helpful, and ask one short follow-up question.",
                "Mia",
                now)
        };

        foreach (var role in seeds)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT OR IGNORE INTO roles (id, name, system_prompt, voice, created_at)
                VALUES ($id, $name, $prompt, $voice, $created)
                """;
            ins.Parameters.AddWithValue("$id", role.Id);
            ins.Parameters.AddWithValue("$name", role.Name);
            ins.Parameters.AddWithValue("$prompt", role.SystemPrompt);
            ins.Parameters.AddWithValue("$voice", role.Voice);
            ins.Parameters.AddWithValue("$created", role.CreatedAt);
            ins.ExecuteNonQuery();
        }
    }

    public string? GetKv(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT v FROM kv_store WHERE k = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetKv(string key, string value)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO kv_store (k, v) VALUES ($k, $v) ON CONFLICT(k) DO UPDATE SET v = excluded.v";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    public AiSettings GetSettings()
    {
        var raw = GetKv("ai_settings");
        if (string.IsNullOrWhiteSpace(raw)) return new AiSettings();
        return JsonSerializer.Deserialize<AiSettings>(raw) ?? new AiSettings();
    }

    public AiSettings SaveSettings(AiSettingsUpdate update)
    {
        var current = GetSettings();
        var asrProvider = string.Equals(update.AsrProvider, "openai_whisper", StringComparison.OrdinalIgnoreCase) ? "openai_whisper" : "mimo";
        var ttsProvider = string.Equals(update.TtsProvider, "openai_speech", StringComparison.OrdinalIgnoreCase) ? "openai_speech" : "mimo";
        var ttsVoice = string.IsNullOrWhiteSpace(update.TtsVoice) ? current.EffectiveTtsVoice() : update.TtsVoice.Trim();

        var merged = new AiSettings
        {
            ChatEndpoint = string.IsNullOrWhiteSpace(update.ChatEndpoint) ? "https://api.xiaomimimo.com/v1" : update.ChatEndpoint.Trim(),
            ChatApiKey = string.IsNullOrWhiteSpace(update.ChatApiKey) ? current.ChatApiKey : update.ChatApiKey.Trim(),
            ChatModel = string.IsNullOrWhiteSpace(update.ChatModel) ? AiSettings.DefaultChatModel : update.ChatModel.Trim(),
            ChatApiMode = string.Equals(update.ChatApiMode, "responses", StringComparison.OrdinalIgnoreCase) ? "responses" : "chat_completions",

            AsrProvider = asrProvider,
            AsrEndpoint = string.IsNullOrWhiteSpace(update.AsrEndpoint)
                ? (asrProvider == "mimo" ? "https://api.xiaomimimo.com/v1" : current.ChatEndpoint)
                : update.AsrEndpoint.Trim(),
            AsrApiKey = string.IsNullOrWhiteSpace(update.AsrApiKey)
                ? AiSettings.FirstNonEmpty(current.AsrApiKey, current.MimoApiKey)
                : update.AsrApiKey.Trim(),
            AsrModel = string.IsNullOrWhiteSpace(update.AsrModel)
                ? (asrProvider == "mimo" ? "mimo-v2.5-asr" : "whisper-1")
                : update.AsrModel.Trim(),

            TtsProvider = ttsProvider,
            TtsEndpoint = string.IsNullOrWhiteSpace(update.TtsEndpoint)
                ? (ttsProvider == "mimo" ? "https://api.xiaomimimo.com/v1" : current.ChatEndpoint)
                : update.TtsEndpoint.Trim(),
            TtsApiKey = string.IsNullOrWhiteSpace(update.TtsApiKey)
                ? AiSettings.FirstNonEmpty(current.TtsApiKey, current.MimoApiKey)
                : update.TtsApiKey.Trim(),
            TtsModel = string.IsNullOrWhiteSpace(update.TtsModel)
                ? (ttsProvider == "mimo" ? "mimo-v2.5-tts" : "tts-1")
                : update.TtsModel.Trim(),
            TtsVoice = ttsVoice,

            MimoApiKey = current.MimoApiKey,
            MimoVoice = ttsVoice,
            EnableTools = update.EnableTools,
            MaxHistoryTurns = Math.Clamp(update.MaxHistoryTurns, 0, 30),
            DefaultCity = string.IsNullOrWhiteSpace(update.DefaultCity) ? "北京" : update.DefaultCity.Trim(),
            DefaultLat = update.DefaultLat is >= -90 and <= 90 ? update.DefaultLat : 39.9042,
            DefaultLon = update.DefaultLon is >= -180 and <= 180 ? update.DefaultLon : 116.4074,
            ActiveRoleId = string.IsNullOrWhiteSpace(update.ActiveRoleId) ? "default" : update.ActiveRoleId.Trim()
        };
        _ = merged.ChatBaseUri();
        _ = merged.AsrBaseUri();
        _ = merged.TtsBaseUri();
        SetKv("ai_settings", JsonSerializer.Serialize(merged));
        return merged;
    }

    public AiSettingsView GetSettingsView()
    {
        var s = GetSettings();
        var asrKey = AiSettings.FirstNonEmpty(s.AsrApiKey, s.MimoApiKey);
        var ttsKey = AiSettings.FirstNonEmpty(s.TtsApiKey, s.MimoApiKey);
        return new AiSettingsView(
            s.ChatEndpoint,
            AiSettings.MaskKey(s.ChatApiKey),
            !string.IsNullOrWhiteSpace(s.ChatApiKey),
            s.ChatModel,
            s.UseResponsesApi() ? "responses" : "chat_completions",
            s.AsrProvider,
            s.AsrEndpoint,
            AiSettings.MaskKey(asrKey),
            !string.IsNullOrWhiteSpace(asrKey),
            s.AsrModel,
            s.TtsProvider,
            s.TtsEndpoint,
            AiSettings.MaskKey(ttsKey),
            !string.IsNullOrWhiteSpace(ttsKey),
            s.TtsModel,
            s.EffectiveTtsVoice(),
            s.EnableTools,
            s.MaxHistoryTurns,
            s.DefaultCity,
            s.DefaultLat,
            s.DefaultLon,
            s.ActiveRoleId,
            AiSettings.MimoVoices,
            AiSettings.OpenAiVoices);
    }

    public List<RolePreset> ListRoles()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, system_prompt, voice, created_at FROM roles ORDER BY created_at ASC, id ASC";
        using var reader = cmd.ExecuteReader();
        var list = new List<RolePreset>();
        while (reader.Read())
        {
            list.Add(new RolePreset(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4)));
        }
        return list;
    }

    public RolePreset GetEffectiveRole(string? roleId)
    {
        var roles = ListRoles();
        if (!string.IsNullOrWhiteSpace(roleId))
        {
            var found = roles.FirstOrDefault(r => r.Id == roleId);
            if (found != null) return found;
        }
        var active = GetSettings().ActiveRoleId;
        return roles.FirstOrDefault(r => r.Id == active)
            ?? roles.FirstOrDefault()
            ?? new RolePreset("default", "默认助手", "你是用户的桌面语音助手，请简洁自然地回答。", "冰糖", DateTimeOffset.UtcNow.ToString("O"));
    }

    public RolePreset UpsertRole(RoleUpsertRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) throw new ArgumentException("角色名称不能为空");
        if (string.IsNullOrWhiteSpace(req.SystemPrompt)) throw new ArgumentException("系统提示词不能为空");
        var id = string.IsNullOrWhiteSpace(req.Id) ? $"role_{Guid.NewGuid():N}"[..13] : req.Id.Trim();
        var voice = string.IsNullOrWhiteSpace(req.Voice) ? "" : req.Voice.Trim();
        var now = DateTimeOffset.UtcNow.ToString("O");
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO roles (id, name, system_prompt, voice, created_at)
                VALUES ($id, $name, $prompt, $voice, $created)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    system_prompt = excluded.system_prompt,
                    voice = excluded.voice
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$name", req.Name.Trim());
            cmd.Parameters.AddWithValue("$prompt", req.SystemPrompt.Trim());
            cmd.Parameters.AddWithValue("$voice", voice);
            cmd.Parameters.AddWithValue("$created", now);
            cmd.ExecuteNonQuery();
        }
        return new RolePreset(id, req.Name.Trim(), req.SystemPrompt.Trim(), voice, now);
    }

    public bool DeleteRole(string id)
    {
        if (id == "default") throw new ArgumentException("不能删除默认角色");
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM roles WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public DeviceRecord CreateDevice(string name, string deviceId, string roleId, string tokenHash, string tokenPrefix)
    {
        var rec = new DeviceRecord(
            $"dev_{Guid.NewGuid():N}"[..12],
            name.Trim(),
            deviceId.Trim(),
            tokenPrefix,
            string.IsNullOrWhiteSpace(roleId) ? "default" : roleId.Trim(),
            DateTimeOffset.UtcNow.ToString("O"),
            null,
            false);

        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO devices (id, name, device_id, token_hash, token_prefix, role_id, created_at, revoked)
                VALUES ($id, $name, $deviceId, $hash, $prefix, $roleId, $created, 0)
                """;
            cmd.Parameters.AddWithValue("$id", rec.Id);
            cmd.Parameters.AddWithValue("$name", rec.Name);
            cmd.Parameters.AddWithValue("$deviceId", rec.DeviceId);
            cmd.Parameters.AddWithValue("$hash", tokenHash);
            cmd.Parameters.AddWithValue("$prefix", rec.TokenPrefix);
            cmd.Parameters.AddWithValue("$roleId", rec.RoleId);
            cmd.Parameters.AddWithValue("$created", rec.CreatedAt);
            cmd.ExecuteNonQuery();
        }
        return rec;
    }

    public List<DeviceRecord> ListDevices()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, device_id, token_prefix, role_id, created_at, last_seen_at, revoked FROM devices ORDER BY created_at DESC";
        using var r = cmd.ExecuteReader();
        var list = new List<DeviceRecord>();
        while (r.Read())
        {
            list.Add(new DeviceRecord(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.GetString(4),
                r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6),
                r.GetInt32(7) != 0));
        }
        return list;
    }

    public DeviceRecord? FindActiveDeviceByTokenHash(string tokenHash)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, device_id, token_prefix, role_id, created_at, last_seen_at, revoked FROM devices WHERE token_hash = $h AND revoked = 0";
        cmd.Parameters.AddWithValue("$h", tokenHash);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new DeviceRecord(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), false);
    }

    public void TouchDevice(string id)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE devices SET last_seen_at = $t WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public bool RevokeDevice(string id)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE devices SET revoked = 1 WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public bool DeleteDevice(string id)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM devices WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    public long AddTurn(string sessionId, string deviceId, string roleName, string userText, string assistantText, string toolsUsed, TurnMetrics metrics)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO turns (session_id, device_id, role_name, user_text, assistant_text, tools_used, asr_ms, first_token_ms, first_audio_ms, total_ms, created_at)
                VALUES ($sid, $did, $role, $u, $a, $tools, $asr, $ft, $fa, $tot, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$did", deviceId);
            cmd.Parameters.AddWithValue("$role", roleName);
            cmd.Parameters.AddWithValue("$u", userText);
            cmd.Parameters.AddWithValue("$a", assistantText);
            cmd.Parameters.AddWithValue("$tools", toolsUsed);
            cmd.Parameters.AddWithValue("$asr", metrics.AsrMs);
            cmd.Parameters.AddWithValue("$ft", metrics.FirstTokenMs);
            cmd.Parameters.AddWithValue("$fa", metrics.FirstAudioMs);
            cmd.Parameters.AddWithValue("$tot", metrics.TotalMs);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
    }

    public List<(string User, string Assistant)> GetSessionHistory(string sessionId, int maxTurns)
    {
        if (maxTurns <= 0) return [];
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT user_text, assistant_text FROM (
                SELECT id, user_text, assistant_text FROM turns
                WHERE session_id = $sid
                ORDER BY id DESC
                LIMIT $lim
            ) ORDER BY id ASC
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$lim", maxTurns);
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
        return list;
    }

    public List<TurnRecord> ListRecentTurns(int limit = 50)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, device_id, role_name, user_text, assistant_text, tools_used,
                   asr_ms, first_token_ms, first_audio_ms, total_ms, created_at
            FROM turns
            ORDER BY id DESC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
        using var r = cmd.ExecuteReader();
        var list = new List<TurnRecord>();
        while (r.Read())
        {
            list.Add(new TurnRecord(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10),
                r.GetString(11)));
        }
        return list;
    }

    public int ClearTurns(string? sessionId = null)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                cmd.CommandText = "DELETE FROM turns";
            }
            else
            {
                cmd.CommandText = "DELETE FROM turns WHERE session_id = $sid";
                cmd.Parameters.AddWithValue("$sid", sessionId);
            }
            return cmd.ExecuteNonQuery();
        }
    }

    public string GetOrCreateActiveSession(string deviceId)
    {
        var key = $"active_session:{deviceId}";
        var existing = GetKv(key);
        if (!string.IsNullOrWhiteSpace(existing)) return existing;
        return RotateActiveSession(deviceId);
    }

    public string RotateActiveSession(string deviceId)
    {
        var sid = $"s_{Guid.NewGuid():N}"[..12];
        SetKv($"active_session:{deviceId}", sid);
        return sid;
    }

    public void SetActiveSession(string deviceId, string sessionId) =>
        SetKv($"active_session:{deviceId}", sessionId);

    public List<SessionSummary> ListSessions(int limit = 40)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                t.session_id,
                t.device_id,
                (SELECT t2.user_text FROM turns t2 WHERE t2.session_id = t.session_id ORDER BY t2.id ASC LIMIT 1) AS first_q,
                COUNT(*) AS cnt,
                MAX(t.created_at) AS last_at
            FROM turns t
            GROUP BY t.session_id, t.device_id
            ORDER BY MAX(t.id) DESC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 100));
        using var r = cmd.ExecuteReader();
        var list = new List<SessionSummary>();
        while (r.Read())
        {
            var rawTitle = r.IsDBNull(2) ? "新对话" : r.GetString(2).Trim();
            var title = rawTitle.Length <= 24 ? rawTitle : rawTitle[..24] + "...";
            list.Add(new SessionSummary(r.GetString(0), r.GetString(1), title, r.GetInt32(3), r.GetString(4)));
        }
        return list;
    }

    public List<TurnRecord> GetSessionTurns(string sessionId, int limit = 100)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, session_id, device_id, role_name, user_text, assistant_text, tools_used,
                   asr_ms, first_token_ms, first_audio_ms, total_ms, created_at
            FROM turns
            WHERE session_id = $sid
            ORDER BY id ASC
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, 200));
        using var r = cmd.ExecuteReader();
        var list = new List<TurnRecord>();
        while (r.Read())
        {
            list.Add(new TurnRecord(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetString(6),
                r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10),
                r.GetString(11)));
        }
        return list;
    }
}
