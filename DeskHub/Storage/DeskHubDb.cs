using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace DeskHub.Storage;

/// <summary>
/// Lightweight, Native AOT-safe read/write SQLite wrapper over Windows' built-in winsqlite3.dll.
/// Centralizes DeskHub's unified local database (%LocalAppData%\DeskHub\deskhub.db).
/// </summary>
internal sealed class DeskHubDb : IDisposable
{
    const string Library = "winsqlite3.dll";
    const int SQLITE_OK = 0;
    const int SQLITE_ROW = 100;
    const int SQLITE_DONE = 101;
    const int SQLITE_CONSTRAINT = 19;
    const int SQLITE_OPEN_READWRITE = 0x00000002;
    const int SQLITE_OPEN_CREATE = 0x00000004;
    const int SQLITE_OPEN_FULLMUTEX = 0x00010000;
    const int SQLITE_NULL = 5;
    static readonly nint SQLITE_TRANSIENT = (nint)(-1);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out nint ppDb, int flags, nint zVfs);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close_v2(nint db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(nint db, int ms);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint arg, out nint errmsg);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern void sqlite3_free(nint ptr);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string zSql, int nByte, out nint ppStmt, nint pzTail);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_bind_text(nint stmt, int idx, byte[] val, int nBytes, nint destructor);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_bind_int64(nint stmt, int idx, long val);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_bind_null(nint stmt, int idx);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(nint stmt);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_type(nint stmt, int col);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern nint sqlite3_column_text(nint stmt, int col);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern long sqlite3_column_int64(nint stmt, int col);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_changes(nint db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(nint stmt);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_errcode(nint db);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern nint sqlite3_errmsg(nint db);

    internal static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "deskhub.db");

    static readonly Lazy<DeskHubDb> DefaultInstance = new(() => new DeskHubDb(DefaultPath));
    internal static DeskHubDb Default => DefaultInstance.Value;

    readonly object gate = new();
    nint handle;
    bool disposed;

    internal string FilePath { get; }

    internal DeskHubDb(string filePath)
    {
        FilePath = filePath;
        EnsureOpenLocked();
        InitializeCoreSchemaLocked();
    }

    void EnsureOpenLocked()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (handle != 0) return;

        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        int rc = sqlite3_open_v2(
            FilePath,
            out handle,
            SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX,
            0);
        if (rc != SQLITE_OK || handle == 0)
        {
            string msg = handle != 0 ? (Marshal.PtrToStringUTF8(sqlite3_errmsg(handle)) ?? $"SQLite error {rc}") : $"SQLite open failed ({rc})";
            if (handle != 0) { sqlite3_close_v2(handle); handle = 0; }
            throw new IOException(msg);
        }

        sqlite3_busy_timeout(handle, 5000);
        ExecLocked("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA journal_size_limit = 1048576;");
        try
        {
            var wal = new FileInfo(FilePath + "-wal");
            if (wal.Exists && wal.Length > 1024 * 1024)
                ExecLocked("PRAGMA wal_checkpoint(TRUNCATE);");
        }
        catch { }
    }

    void InitializeCoreSchemaLocked()
    {
        ExecLocked("""
            CREATE TABLE IF NOT EXISTS kv_store (
                key TEXT PRIMARY KEY,
                value_json TEXT NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            """);
    }

    internal T WithLock<T>(Func<DbSession, T> action)
    {
        lock (gate)
        {
            EnsureOpenLocked();
            return action(new DbSession(this));
        }
    }

    internal void WithLock(Action<DbSession> action)
    {
        lock (gate)
        {
            EnsureOpenLocked();
            action(new DbSession(this));
        }
    }

    internal T InTransaction<T>(Func<DbSession, T> action)
    {
        lock (gate)
        {
            EnsureOpenLocked();
            ExecLocked("BEGIN IMMEDIATE;");
            try
            {
                var result = action(new DbSession(this));
                ExecLocked("COMMIT;");
                return result;
            }
            catch
            {
                try { ExecLocked("ROLLBACK;"); } catch { }
                throw;
            }
        }
    }

    internal void InTransaction(Action<DbSession> action)
    {
        InTransaction(s => { action(s); return 0; });
    }

    internal string? GetKvJson(string key)
    {
        return WithLock(s => s.QuerySingle(
            "SELECT value_json FROM kv_store WHERE key = ?1;",
            [key],
            r => r.GetString(0)));
    }

    internal void SetKvJson(string key, string json)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        WithLock(s => s.Execute(
            """
            INSERT INTO kv_store (key, value_json, updated_utc)
            VALUES (?1, ?2, ?3)
            ON CONFLICT(key) DO UPDATE SET
                value_json = excluded.value_json,
                updated_utc = excluded.updated_utc;
            """,
            [key, json, now]));
    }

    internal void DeleteKv(string key)
    {
        WithLock(s => s.Execute("DELETE FROM kv_store WHERE key = ?1;", [key]));
    }

    internal bool HasKv(string key)
    {
        return WithLock(s => s.QuerySingle(
            "SELECT 1 FROM kv_store WHERE key = ?1 LIMIT 1;",
            [key],
            r => r.GetInt64(0))) == 1;
    }

    /// <summary>
    /// Loads a value from kv_store. If absent and a legacy JSON file exists,
    /// migrates it into SQLite and renames the owned legacy file to *.json.bak.
    /// </summary>
    internal (bool Found, T? Value, bool MigratedFromFile) LoadOrMigrateJson<T>(
        string key,
        string? legacyJsonPath,
        JsonTypeInfo<T> typeInfo,
        string? externalFallbackPath = null)
    {
        string? stored = GetKvJson(key);
        if (stored != null)
        {
            return (true, JsonSerializer.Deserialize(stored, typeInfo), false);
        }

        if (!string.IsNullOrWhiteSpace(legacyJsonPath) && File.Exists(legacyJsonPath))
        {
            byte[] bytes = File.ReadAllBytes(legacyJsonPath);
            var parsed = JsonSerializer.Deserialize(bytes, typeInfo);
            if (parsed != null)
            {
                string normalizedJson = JsonSerializer.Serialize(parsed, typeInfo);
                SetKvJson(key, normalizedJson);
                BackupLegacyFile(legacyJsonPath);
                return (true, parsed, true);
            }
        }

        if (!string.IsNullOrWhiteSpace(externalFallbackPath) && File.Exists(externalFallbackPath))
        {
            byte[] bytes = File.ReadAllBytes(externalFallbackPath);
            var parsed = JsonSerializer.Deserialize(bytes, typeInfo);
            if (parsed != null)
            {
                return (true, parsed, true);
            }
        }

        return (false, default, false);
    }

    internal void SaveJson<T>(string key, T value, JsonTypeInfo<T> typeInfo)
    {
        string json = JsonSerializer.Serialize(value, typeInfo);
        SetKvJson(key, json);
    }

    internal static void BackupLegacyFile(string legacyPath)
    {
        try
        {
            if (!File.Exists(legacyPath)) return;
            string bakPath = legacyPath + ".bak";
            if (!File.Exists(bakPath))
            {
                File.Move(legacyPath, bakPath);
            }
            else
            {
                string stamped = $"{legacyPath}.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
                File.Move(legacyPath, stamped);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep migration non-fatal if another process temporarily holds the legacy file.
        }
    }

    internal void ExecLocked(string sql)
    {
        int rc = sqlite3_exec(handle, sql, 0, 0, out nint errmsg);
        if (rc != SQLITE_OK)
        {
            string msg = errmsg != 0
                ? (Marshal.PtrToStringUTF8(errmsg) ?? $"SQLite error {rc}")
                : (Marshal.PtrToStringUTF8(sqlite3_errmsg(handle)) ?? $"SQLite error {rc}");
            if (errmsg != 0) sqlite3_free(errmsg);
            throw new SqliteException(rc, msg);
        }
    }

    internal nint PrepareLocked(string sql, ReadOnlySpan<object?> parameters)
    {
        int rc = sqlite3_prepare_v2(handle, sql, -1, out nint stmt, 0);
        if (rc != SQLITE_OK || stmt == 0)
            throw CreateErrorLocked(rc);

        try
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                int idx = i + 1;
                object? val = parameters[i];
                int brc = val switch
                {
                    null => sqlite3_bind_null(stmt, idx),
                    string s => BindUtf8(stmt, idx, s),
                    int n => sqlite3_bind_int64(stmt, idx, n),
                    long l => sqlite3_bind_int64(stmt, idx, l),
                    bool b => sqlite3_bind_int64(stmt, idx, b ? 1L : 0L),
                    _ => BindUtf8(stmt, idx, val.ToString() ?? "")
                };
                if (brc != SQLITE_OK) throw CreateErrorLocked(brc);
            }
            return stmt;
        }
        catch
        {
            sqlite3_finalize(stmt);
            throw;
        }
    }

    static readonly byte[] EmptyUtf8 = [0];

    static int BindUtf8(nint stmt, int idx, string value)
    {
        if (value.Length == 0)
            return sqlite3_bind_text(stmt, idx, EmptyUtf8, 0, SQLITE_TRANSIENT);
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        return sqlite3_bind_text(stmt, idx, bytes, bytes.Length, SQLITE_TRANSIENT);
    }

    internal SqliteException CreateErrorLocked(int rc)
    {
        int primary = rc & 0xFF;
        string msg = handle != 0
            ? (Marshal.PtrToStringUTF8(sqlite3_errmsg(handle)) ?? $"SQLite error {rc}")
            : $"SQLite error {rc}";
        return new SqliteException(primary, msg);
    }

    internal int ExecuteLocked(string sql, ReadOnlySpan<object?> parameters)
    {
        nint stmt = PrepareLocked(sql, parameters);
        try
        {
            int rc = sqlite3_step(stmt);
            if (rc != SQLITE_DONE && rc != SQLITE_ROW)
                throw CreateErrorLocked(rc);
            return sqlite3_changes(handle);
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
    }

    internal List<T> QueryLocked<T>(string sql, ReadOnlySpan<object?> parameters, Func<DbRow, T> map)
    {
        nint stmt = PrepareLocked(sql, parameters);
        try
        {
            List<T> rows = [];
            int rc;
            while ((rc = sqlite3_step(stmt)) == SQLITE_ROW)
            {
                rows.Add(map(new DbRow(stmt)));
            }
            if (rc != SQLITE_DONE) throw CreateErrorLocked(rc);
            return rows;
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
    }

    internal T? QuerySingleLocked<T>(string sql, ReadOnlySpan<object?> parameters, Func<DbRow, T> map)
    {
        nint stmt = PrepareLocked(sql, parameters);
        try
        {
            int rc = sqlite3_step(stmt);
            if (rc == SQLITE_ROW) return map(new DbRow(stmt));
            if (rc == SQLITE_DONE) return default;
            throw CreateErrorLocked(rc);
        }
        finally
        {
            sqlite3_finalize(stmt);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (handle != 0)
            {
                try { ExecLocked("PRAGMA wal_checkpoint(TRUNCATE);"); } catch { }
                sqlite3_close_v2(handle);
                handle = 0;
            }
        }
    }

    internal readonly struct DbSession(DeskHubDb db)
    {
        internal void Exec(string sql) => db.ExecLocked(sql);
        internal int Execute(string sql, params object?[] parameters) => db.ExecuteLocked(sql, parameters);
        internal List<T> Query<T>(string sql, object?[] parameters, Func<DbRow, T> map) => db.QueryLocked(sql, parameters, map);
        internal T? QuerySingle<T>(string sql, object?[] parameters, Func<DbRow, T> map) => db.QuerySingleLocked(sql, parameters, map);
    }

    internal readonly struct DbRow(nint stmt)
    {
        internal bool IsNull(int col) => sqlite3_column_type(stmt, col) == SQLITE_NULL;
        internal string GetString(int col) => IsNull(col) ? "" : (Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, col)) ?? "");
        internal string? GetNullableString(int col) => IsNull(col) ? null : Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, col));
        internal long GetInt64(int col) => IsNull(col) ? 0 : sqlite3_column_int64(stmt, col);
        internal long? GetNullableInt64(int col) => IsNull(col) ? null : sqlite3_column_int64(stmt, col);
        internal int GetInt32(int col) => (int)GetInt64(col);
        internal bool GetBool(int col) => GetInt64(col) != 0;
    }

    internal sealed class SqliteException(int errorCode, string message) : IOException(message)
    {
        internal int ErrorCode { get; } = errorCode;
        internal bool IsConstraintViolation => ErrorCode == SQLITE_CONSTRAINT;
    }
}
