using System.Runtime.InteropServices;

namespace DeskHub.Sessions;

// Use Windows' SQLite in read-only mode. Materialize the rows before inspecting
// other files so we never hold a client's WAL snapshot between polls.
internal static class LocalDatabase
{
    const string Library = "winsqlite3.dll";
    [DllImport(Library)] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out nint db, int flags, nint vfs);
    [DllImport(Library)] static extern int sqlite3_busy_timeout(nint db, int ms);
    [DllImport(Library)] static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int size, out nint statement, nint tail);
    [DllImport(Library)] static extern int sqlite3_step(nint statement);
    [DllImport(Library)] static extern int sqlite3_column_count(nint statement);
    [DllImport(Library)] static extern nint sqlite3_column_text(nint statement, int column);
    [DllImport(Library)] static extern int sqlite3_finalize(nint statement);
    [DllImport(Library)] static extern int sqlite3_close(nint db);
    [DllImport(Library)] static extern nint sqlite3_errmsg(nint db);

    internal readonly struct Reader
    {
        readonly nint db;
        internal Reader(nint db) => this.db = db;
        internal List<string[]> Query(string sql) => ExecuteQuery(db, sql);
    }

    internal static List<string[]> Read(string file, string sql) => ReadScope(file, db => db.Query(sql));

    internal static T ReadScope<T>(string file, Func<Reader, T> work)
    {
        if (!File.Exists(file)) throw new FileNotFoundException();
        const int readOnly = 1, busy = 5, locked = 6;
        for (int attempt = 0; ; attempt++)
        {
            int code = sqlite3_open_v2(file, out var db, readOnly, 0);
            try
            {
                if (code != 0)
                {
                    if ((code == busy || code == locked) && attempt < 2)
                    {
                        Thread.Sleep(45);
                        continue;
                    }
                    throw new IOException(db == 0 ? "SQLite" : Marshal.PtrToStringUTF8(sqlite3_errmsg(db)));
                }
                sqlite3_busy_timeout(db, 300);
                return work(new Reader(db));
            }
            catch (BusyException) when (attempt < 2)
            {
                Thread.Sleep(45);
            }
            catch (BusyException ex)
            {
                throw new IOException(ex.Message);
            }
            finally
            {
                if (db != 0) sqlite3_close(db);
            }
        }
    }

    sealed class BusyException(string message) : Exception(message);

    static List<string[]> ExecuteQuery(nint db, string sql)
    {
        const int busy = 5, locked = 6, row = 100, done = 101;
        nint statement = 0;
        string ErrorText() => Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "SQLite";
        try
        {
            int code = sqlite3_prepare_v2(db, sql, -1, out statement, 0);
            if (code != 0)
            {
                if (code == busy || code == locked) throw new BusyException(ErrorText());
                throw new IOException(ErrorText());
            }
            List<string[]> rows = [];
            while ((code = sqlite3_step(statement)) == row)
            {
                var fields = new string[sqlite3_column_count(statement)];
                for (int i = 0; i < fields.Length; i++)
                    fields[i] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, i)) ?? "";
                rows.Add(fields);
            }
            if (code != done)
            {
                if (code == busy || code == locked) throw new BusyException(ErrorText());
                throw new IOException(ErrorText());
            }
            return rows;
        }
        finally
        {
            if (statement != 0) sqlite3_finalize(statement);
        }
    }
}
