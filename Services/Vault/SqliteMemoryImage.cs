using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace BrowserUI.Services.Vault;

// The live database exists only in memory: a ":memory:" connection with
// Pooling=false. Serialize/deserialize bridge Microsoft.Data.Sqlite's
// native handle to SQLitePCLRaw's serialize API (reference §5).
// Requires the e_sqlite3 provider — winsqlite3 does not guarantee these calls.
public static class SqliteMemoryImage
{
    private const int SQLITE_OK = 0;
    private const int DESERIALIZE_FREEONCLOSE = 1;   // SQLite frees the buffer on close
    private const int DESERIALIZE_RESIZEABLE = 2;    // SQLite may realloc the buffer as it grows

    private static SqliteConnection CreateMemoryConnection()
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = ":memory:",
            Mode = SqliteOpenMode.Memory,
            Pooling = false, // mandatory: a pooled connection could carry stale state
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    // Per-connection pragmas are not part of the database image, so they are
    // (re)applied after every Open and after every deserialize.
    private static void ApplyConnectionPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();
    }

    public static SqliteConnection OpenEmptyMemory()
    {
        var conn = CreateMemoryConnection();
        ApplyConnectionPragmas(conn);
        return conn;
    }

    // Live database -> standard SQLite bytes (start with "SQLite format 3\0").
    public static byte[] Serialize(SqliteConnection conn)
    {
        var handle = conn.Handle
            ?? throw new InvalidOperationException("SQLite handle unavailable (connection closed?).");
        IntPtr ptr = raw.sqlite3_serialize(handle, "main", out long size, 0);
        if (ptr == IntPtr.Zero || size <= 0)
            throw new InvalidOperationException("sqlite3_serialize failed — check the e_sqlite3 provider.");
        try
        {
            if (size > int.MaxValue)
                throw new InvalidOperationException("Database image too large to serialize.");
            byte[] bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, (int)size);
            return bytes;
        }
        finally { raw.sqlite3_free(ptr); } // serialize buffers are freed only this way
    }

    // SQLite bytes -> live, writable in-memory connection.
    public static SqliteConnection OpenFromBytes(byte[] payload)
    {
        // Cheap corruption check before touching SQLite at all.
        byte[] header = Encoding.ASCII.GetBytes("SQLite format 3\0");
        if (payload.Length < 100 || !payload.AsSpan(0, 16).SequenceEqual(header))
            throw new InvalidDataException("Database payload is not a valid SQLite image.");

        // SQLite refuses to deserialize a WAL-mode image (bytes 18/19 = 2).
        // Apply the documented fix: turn it into rollback (1) first.
        // (payload is a freshly decrypted array, safe to mutate.)
        if (payload.Length > 19 && payload[18] == 2) { payload[18] = 1; payload[19] = 1; }

        // Must be the very first operation after Open: no SQL before this.
        var conn = CreateMemoryConnection();
        try
        {
            var handle = conn.Handle
                ?? throw new InvalidOperationException("SQLite handle unavailable.");
            if (handle.IsInvalid) throw new InvalidOperationException("SQLite handle invalid.");

            // The buffer must be owned by SQLite: allocate it with
            // sqlite3_malloc64 so FREEONCLOSE/RESIZEABLE work, and add slack
            // so the first growing insert does not run out of room.
            long slack = Math.Max(256L * 1024, payload.Length / 8);
            long bufferSize = payload.Length + slack;
            IntPtr buf = raw.sqlite3_malloc64(bufferSize);
            if (buf == IntPtr.Zero) throw new OutOfMemoryException("sqlite3_malloc64 failed.");
            Marshal.Copy(payload, 0, buf, payload.Length);

            int rc = raw.sqlite3_deserialize(handle, "main", buf,
                payload.Length, bufferSize,
                DESERIALIZE_FREEONCLOSE | DESERIALIZE_RESIZEABLE);
            if (rc != SQLITE_OK)
                // With FREEONCLOSE, SQLite frees the buffer on failure/close —
                // never free it again here (double-free).
                throw new InvalidDataException($"sqlite3_deserialize failed (rc={rc}).");
            // From now on the buffer belongs to SQLite: plain Dispose frees it.
            ApplyConnectionPragmas(conn);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static bool HasTables(SqliteConnection conn, params string[] tables)
    {
        foreach (string t in tables)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@n;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@n";
            p.Value = t;
            cmd.Parameters.Add(p);
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return false;
        }
        return true;
    }

    // Mandatory boot self-test (reference §2.3): proves the native provider
    // in this environment really supports serialize/deserialize.
    public static void SelfTestSerializeRoundtrip()
    {
        using var src = OpenEmptyMemory();
        using (var cmd = src.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(x TEXT); INSERT INTO t VALUES('ok');";
            cmd.ExecuteNonQuery();
        }
        byte[] bytes = Serialize(src);

        using var dst = OpenFromBytes(bytes);
        using var q = dst.CreateCommand();
        q.CommandText = "SELECT x FROM t;";
        var v = (string)q.ExecuteScalar()!;
        if (v != "ok") throw new InvalidOperationException("Serialize self-test failed.");
    }
}
