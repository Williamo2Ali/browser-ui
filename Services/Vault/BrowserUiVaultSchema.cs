using Microsoft.Data.Sqlite;
using BrowserUI.Models;

namespace BrowserUI.Services.Vault;

// BrowserUI's own schema inside each account's encrypted vault (reference §8):
// one account's apps, bookmarks, recent history and session tabs. The account
// row itself and global settings live in the separate global.db (see AppStore).
// The in-memory AppData aggregate stays the controllers' facade; Load/Store
// below translate between it and this schema by account_id.
public sealed class BrowserUiVaultSchema : IVaultSchemaProvider
{
    public int CurrentVersion => 6;

    public string[] RequiredTables => new[] { "apps", "bookmarks", "bookmark_folders", "recent_items", "session_tabs" };

    public string CreateSchemaSql => """
        CREATE TABLE apps(
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            service TEXT NOT NULL,
            name TEXT NOT NULL,
            url TEXT NOT NULL,
            favicon_base64 TEXT,
            notes TEXT,
            pinned INTEGER NOT NULL,
            show_in_apps INTEGER NOT NULL DEFAULT 1,
            open_as_window INTEGER NOT NULL DEFAULT 1,
            open_links_in_app INTEGER NOT NULL DEFAULT 1
        );
        CREATE TABLE bookmarks(
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            title TEXT NOT NULL,
            url TEXT NOT NULL,
            folder_id TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE bookmark_folders(
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            parent_id TEXT NOT NULL,
            name TEXT NOT NULL
        );
        CREATE TABLE recent_items(
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL,
            sort_order INTEGER NOT NULL,
            title TEXT NOT NULL,
            url TEXT NOT NULL,
            when_label TEXT NOT NULL,
            visited_at_utc TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE session_tabs(
            sort_order INTEGER PRIMARY KEY,
            account_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            url TEXT NOT NULL,
            title TEXT NOT NULL,
            active INTEGER NOT NULL
        );
        CREATE TABLE wkeepass_entries(
            id TEXT PRIMARY KEY, account_id TEXT NOT NULL, title TEXT NOT NULL,
            url TEXT NOT NULL DEFAULT '', host TEXT NOT NULL DEFAULT '',
            username_enc TEXT NOT NULL DEFAULT '', password_enc TEXT NOT NULL DEFAULT '',
            totp_secret_enc TEXT NOT NULL DEFAULT '', totp_digits INTEGER NOT NULL DEFAULT 6,
            totp_period INTEGER NOT NULL DEFAULT 30, totp_hash TEXT NOT NULL DEFAULT 'SHA1',
            notes_enc TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '',
            created_utc TEXT NOT NULL, last_used_utc TEXT NULL, sort_order INTEGER NOT NULL);
        CREATE TABLE wkeepass_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE wkeepass_never_ask(host TEXT PRIMARY KEY, created_utc TEXT NOT NULL);
        """;

    public void Seed(SqliteConnection conn)
    {
        // No founding rows: an account vault starts empty and the account's
        // rows are written by StoreAccountData.
    }

    public void Migrate(SqliteConnection conn, int fromVersion)
    {
        // The caller owns the transaction.
        if (fromVersion < 3)
        {
            using var wk = conn.CreateCommand();
            wk.CommandText = """
                CREATE TABLE wkeepass_entries(
                    id TEXT PRIMARY KEY, account_id TEXT NOT NULL, title TEXT NOT NULL,
                    url TEXT NOT NULL DEFAULT '', host TEXT NOT NULL DEFAULT '',
                    username_enc TEXT NOT NULL DEFAULT '', password_enc TEXT NOT NULL DEFAULT '',
                    totp_secret_enc TEXT NOT NULL DEFAULT '', totp_digits INTEGER NOT NULL DEFAULT 6,
                    totp_period INTEGER NOT NULL DEFAULT 30, totp_hash TEXT NOT NULL DEFAULT 'SHA1',
                    notes_enc TEXT NOT NULL DEFAULT '', tags TEXT NOT NULL DEFAULT '',
                    created_utc TEXT NOT NULL, last_used_utc TEXT NULL, sort_order INTEGER NOT NULL);
                CREATE TABLE wkeepass_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE wkeepass_never_ask(host TEXT PRIMARY KEY, created_utc TEXT NOT NULL);
                """;
            wk.ExecuteNonQuery();
        }

        if (fromVersion < 4)
        {
            // v4: real visit instants on recent_items ("" = recorded before
            // v4; the history page falls back to when_label/list order).
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE recent_items ADD COLUMN visited_at_utc TEXT NOT NULL DEFAULT '';";
            cmd.ExecuteNonQuery();
        }

        if (fromVersion < 5)
        {
            // v5: installed apps can be shortcut-only (hidden from the
            // in-browser Apps lists, launched from a Windows shortcut).
            // Existing rows stay visible.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE apps ADD COLUMN show_in_apps INTEGER NOT NULL DEFAULT 1;";
            cmd.ExecuteNonQuery();
        }

        if (fromVersion < 6)
        {
            // v6: per-app settings-dialog preferences (open as window /
            // open supported links in the app). Existing rows default
            // to the historical behavior (window + in-app links).
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "ALTER TABLE apps ADD COLUMN open_as_window INTEGER NOT NULL DEFAULT 1;" +
                "ALTER TABLE apps ADD COLUMN open_links_in_app INTEGER NOT NULL DEFAULT 1;";
            cmd.ExecuteNonQuery();
        }

        if (fromVersion < 2)
        {
            // v2: bookmark folders (per-account tree; shared folders live
            // in global.db, not in account vaults).
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "ALTER TABLE bookmarks ADD COLUMN folder_id TEXT NOT NULL DEFAULT '';";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE bookmark_folders(
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL,
                        sort_order INTEGER NOT NULL,
                        parent_id TEXT NOT NULL,
                        name TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }
        }
    }

    public void RefreshPublicCounts(SqliteConnection conn, VaultHeader header)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT (SELECT COUNT(*) FROM apps) + (SELECT COUNT(*) FROM bookmarks) " +
            "+ (SELECT COUNT(*) FROM bookmark_folders) " +
            "+ (SELECT COUNT(*) FROM wkeepass_entries) " +
            "+ (SELECT COUNT(*) FROM recent_items) + (SELECT COUNT(*) FROM session_tabs);";
        header.RecordCount = Convert.ToInt64(cmd.ExecuteScalar());
        header.UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    // A fresh, empty in-memory database with this schema applied.
    public SqliteConnection CreateEmptyDatabase()
    {
        var conn = SqliteMemoryImage.OpenEmptyMemory();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = CreateSchemaSql;
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA user_version = {CurrentVersion};";
            cmd.ExecuteNonQuery();
        }
        Seed(conn);
        return conn;
    }

    /* ------------------------------------------------------ aggregate <-> rows */

    // Replace this account's slice of the aggregate with what the vault holds.
    public void LoadAccountData(SqliteConnection conn, string accountId, AppData data)
    {
        data.Apps.RemoveAll(a => a.AccountId == accountId);
        data.Bookmarks.RemoveAll(b => b.AccountId == accountId);
        data.BookmarkFolders.RemoveAll(f => f.AccountId == accountId);
        data.Recent.RemoveAll(r => r.AccountId == accountId);
        data.SessionTabs.RemoveAll(t => t.AccountId == accountId);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, service, name, url, favicon_base64, notes, pinned, show_in_apps, open_as_window, open_links_in_app FROM apps " +
                "WHERE account_id=@id ORDER BY sort_order;";
            AddParam(cmd, "@id", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                data.Apps.Add(new AppEntry
                {
                    Id = GetString(reader, "id"),
                    AccountId = accountId,
                    Service = GetString(reader, "service"),
                    Name = GetString(reader, "name"),
                    Url = GetString(reader, "url"),
                    FaviconBase64 = GetNullableString(reader, "favicon_base64"),
                    Notes = GetNullableString(reader, "notes"),
                    Pinned = reader.GetInt64(reader.GetOrdinal("pinned")) != 0,
                    ShowInApps = reader.GetInt64(reader.GetOrdinal("show_in_apps")) != 0,
                    OpenAsWindow = reader.GetInt64(reader.GetOrdinal("open_as_window")) != 0,
                    OpenLinksInApp = reader.GetInt64(reader.GetOrdinal("open_links_in_app")) != 0,
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, title, url, folder_id FROM bookmarks WHERE account_id=@id ORDER BY sort_order;";
            AddParam(cmd, "@id", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                data.Bookmarks.Add(new BookmarkItem
                {
                    Id = GetString(reader, "id"),
                    AccountId = accountId,
                    Title = GetString(reader, "title"),
                    Url = GetString(reader, "url"),
                    FolderId = GetNullableString(reader, "folder_id") ?? "",
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, parent_id, name FROM bookmark_folders WHERE account_id=@id ORDER BY sort_order;";
            AddParam(cmd, "@id", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                data.BookmarkFolders.Add(new BookmarkFolder
                {
                    Id = GetString(reader, "id"),
                    AccountId = accountId,
                    ParentId = GetNullableString(reader, "parent_id") ?? "",
                    Name = GetString(reader, "name"),
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, title, url, when_label, visited_at_utc FROM recent_items WHERE account_id=@id ORDER BY sort_order;";
            AddParam(cmd, "@id", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                data.Recent.Add(new RecentItem
                {
                    Id = GetString(reader, "id"),
                    AccountId = accountId,
                    Title = GetString(reader, "title"),
                    Url = GetString(reader, "url"),
                    When = GetString(reader, "when_label"),
                    VisitedAtUtc = GetNullableString(reader, "visited_at_utc") ?? "",
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT kind, url, title, active FROM session_tabs WHERE account_id=@id ORDER BY sort_order;";
            AddParam(cmd, "@id", accountId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                data.SessionTabs.Add(new SessionTabRow
                {
                    AccountId = accountId,
                    Kind = GetString(reader, "kind"),
                    Url = GetString(reader, "url"),
                    Title = GetString(reader, "title"),
                    Active = reader.GetInt64(reader.GetOrdinal("active")) != 0,
                });
            }
        }
    }

    // Rewrite this account's rows from the aggregate (one transaction).
    public void StoreAccountData(SqliteConnection conn, string accountId, AppData data)
    {
        using var tx = conn.BeginTransaction();

        foreach (string table in new[] { "apps", "bookmarks", "bookmark_folders", "recent_items", "session_tabs" })
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {table} WHERE account_id=@id;";
            AddParam(del, "@id", accountId);
            del.ExecuteNonQuery();
        }

        var apps = data.Apps.Where(a => a.AccountId == accountId).ToList();
        for (int i = 0; i < apps.Count; i++)
        {
            var a = apps[i];
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO apps(id, account_id, sort_order, service, name, url, favicon_base64, notes, pinned, show_in_apps, open_as_window, open_links_in_app) " +
                "VALUES(@id, @acc, @ord, @svc, @name, @url, @fav, @notes, @pinned, @showinapps, @openwin, @openlinks);";
            AddParam(cmd, "@id", a.Id);
            AddParam(cmd, "@acc", accountId);
            AddParam(cmd, "@ord", i);
            AddParam(cmd, "@svc", a.Service);
            AddParam(cmd, "@name", a.Name);
            AddParam(cmd, "@url", a.Url);
            AddParam(cmd, "@fav", a.FaviconBase64);
            AddParam(cmd, "@notes", a.Notes);
            AddParam(cmd, "@pinned", a.Pinned ? 1 : 0);
            AddParam(cmd, "@showinapps", a.ShowInApps ? 1 : 0);
            AddParam(cmd, "@openwin", a.OpenAsWindow ? 1 : 0);
            AddParam(cmd, "@openlinks", a.OpenLinksInApp ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        var bookmarks = data.Bookmarks.Where(b => b.AccountId == accountId).ToList();
        for (int i = 0; i < bookmarks.Count; i++)
        {
            var b = bookmarks[i];
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO bookmarks(id, account_id, sort_order, title, url, folder_id) " +
                "VALUES(@id, @acc, @ord, @title, @url, @folder);";
            AddParam(cmd, "@id", b.Id);
            AddParam(cmd, "@acc", accountId);
            AddParam(cmd, "@ord", i);
            AddParam(cmd, "@title", b.Title);
            AddParam(cmd, "@url", b.Url);
            AddParam(cmd, "@folder", b.FolderId ?? "");
            cmd.ExecuteNonQuery();
        }

        var folders = data.BookmarkFolders.Where(f => f.AccountId == accountId).ToList();
        for (int i = 0; i < folders.Count; i++)
        {
            var f = folders[i];
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO bookmark_folders(id, account_id, sort_order, parent_id, name) " +
                "VALUES(@id, @acc, @ord, @parent, @name);";
            AddParam(cmd, "@id", f.Id);
            AddParam(cmd, "@acc", accountId);
            AddParam(cmd, "@ord", i);
            AddParam(cmd, "@parent", f.ParentId ?? "");
            AddParam(cmd, "@name", f.Name);
            cmd.ExecuteNonQuery();
        }

        var recent = data.Recent.Where(r => r.AccountId == accountId).ToList();
        for (int i = 0; i < recent.Count; i++)
        {
            var r = recent[i];
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO recent_items(id, account_id, sort_order, title, url, when_label, visited_at_utc) " +
                "VALUES(@id, @acc, @ord, @title, @url, @when, @visited);";
            AddParam(cmd, "@id", r.Id);
            AddParam(cmd, "@acc", accountId);
            AddParam(cmd, "@ord", i);
            AddParam(cmd, "@title", r.Title);
            AddParam(cmd, "@url", r.Url);
            AddParam(cmd, "@when", r.When);
            AddParam(cmd, "@visited", r.VisitedAtUtc ?? "");
            cmd.ExecuteNonQuery();
        }

        var tabs = data.SessionTabs.Where(t => t.AccountId == accountId).ToList();
        for (int i = 0; i < tabs.Count; i++)
        {
            var t = tabs[i];
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO session_tabs(sort_order, account_id, kind, url, title, active) " +
                "VALUES(@ord, @acc, @kind, @url, @title, @active);";
            AddParam(cmd, "@ord", i);
            AddParam(cmd, "@acc", accountId);
            AddParam(cmd, "@kind", t.Kind);
            AddParam(cmd, "@url", t.Url);
            AddParam(cmd, "@title", t.Title);
            AddParam(cmd, "@active", t.Active ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void AddParam(SqliteCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static string GetString(SqliteDataReader reader, string column) =>
        reader.GetString(reader.GetOrdinal(column));

    private static string? GetNullableString(SqliteDataReader reader, string column)
    {
        int ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    }
}
