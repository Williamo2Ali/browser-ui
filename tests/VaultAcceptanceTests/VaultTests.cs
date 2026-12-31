using System.Security.Cryptography;
using System.Text;
using BrowserUI.Models;
using BrowserUI.Services.Vault;
using Xunit;

// Acceptance tests for the encrypted vault (reference §14, subset that needs
// no UI). Run with: dotnet test tests/VaultAcceptanceTests
public sealed class VaultTests : IDisposable
{
    private readonly string _dir;

    static VaultTests()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public VaultTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "BrowserUI-VaultTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string PathFor(string name) => Path.Combine(_dir, name + ".dcrepo");

    private static VaultHeader Header(string id = "a1", string name = "Personal") =>
        new() { Id = id, Name = name };

    private static byte[] MakePayload(string secret)
    {
        using var conn = SqliteMemoryImage.OpenEmptyMemory();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(x TEXT); INSERT INTO t VALUES(@v);";
            var p = cmd.CreateParameter();
            p.ParameterName = "@v";
            p.Value = secret;
            cmd.Parameters.Add(p);
            cmd.ExecuteNonQuery();
        }
        return SqliteMemoryImage.Serialize(conn);
    }

    [Fact]
    public void SelfTestSerializeRoundtripPasses()
    {
        SqliteMemoryImage.SelfTestSerializeRoundtrip();
    }

    [Fact]
    public void LockedRoundtripPreservesBytesAndHeader()
    {
        string path = PathFor("locked");
        byte[] payload = MakePayload("row-one");
        using (var vault = EncryptedSqliteVault.Create(path, Header(), "correct horse", payload))
        {
            Assert.True(vault.Locked);
        }
        Assert.True(EncryptedSqliteVault.IsLocked(path));
        using var opened = EncryptedSqliteVault.Open(path, "correct horse");
        Assert.Equal(payload, opened.ReadDb());
        Assert.Equal("Personal", opened.Header.Name);
    }

    [Fact]
    public void PlainRoundtripIsUnlocked()
    {
        string path = PathFor("plain");
        byte[] payload = MakePayload("row-two");
        using (var vault = EncryptedSqliteVault.Create(path, Header(), null, payload))
        {
            Assert.False(vault.Locked);
        }
        Assert.False(EncryptedSqliteVault.IsLocked(path));
        using var opened = EncryptedSqliteVault.Open(path, null);
        Assert.Equal(payload, opened.ReadDb());
    }

    [Fact]
    public void WrongOrMissingPasswordThrows()
    {
        string path = PathFor("wrongpw");
        using (EncryptedSqliteVault.Create(path, Header(), "right password", MakePayload("x")))
        {
        }
        Assert.Throws<VaultPasswordException>(() => EncryptedSqliteVault.Open(path, "wrong password"));
        Assert.Throws<VaultPasswordException>(() => EncryptedSqliteVault.Open(path, null));
    }

    [Fact]
    public void RawFileContainsNoPlaintextMarkers()
    {
        string path = PathFor("raw");
        using (EncryptedSqliteVault.Create(path, Header(), "right password", MakePayload("top-secret-marker-12345")))
        {
        }
        string raw = Encoding.ASCII.GetString(File.ReadAllBytes(path));
        Assert.DoesNotContain("SQLite format 3", raw);
        Assert.DoesNotContain("top-secret-marker-12345", raw);
    }

    [Fact]
    public void TamperedDatabaseBlobThrowsOnRead()
    {
        string path = PathFor("tamper");
        byte[] payload = MakePayload("row-three");
        using (EncryptedSqliteVault.Create(path, Header(), "pw1234", payload))
        {
        }
        byte[] bytes = File.ReadAllBytes(path);
        bytes[VaultConstants.DataStart + 10] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        using var opened = EncryptedSqliteVault.Open(path, "pw1234");
        // .NET throws AuthenticationTagMismatchException (a CryptographicException).
        Assert.ThrowsAny<CryptographicException>(() => opened.ReadDb());
    }

    [Fact]
    public void RewrapChangesPasswordButKeepsData()
    {
        string path = PathFor("rewrap");
        byte[] payload = MakePayload("row-four");
        using (var vault = EncryptedSqliteVault.Create(path, Header(), "first-pw", payload))
        {
            vault.Rewrap("second-pw", vault.Header);
        }
        Assert.Throws<VaultPasswordException>(() => EncryptedSqliteVault.Open(path, "first-pw"));
        using var opened = EncryptedSqliteVault.Open(path, "second-pw");
        Assert.Equal(payload, opened.ReadDb());
    }

    [Fact]
    public void CorruptNewestSuperblockFallsBackToOlderCommit()
    {
        string path = PathFor("fallback");
        byte[] payload1 = MakePayload("row-five");
        byte[] payload2 = MakePayload("row-six");
        using (var vault = EncryptedSqliteVault.Create(path, Header(), "pw1234", payload1))
        {
            vault.Commit(payload2, vault.Header);
        }
        // Generation 2 lives in slot 0; zero it to simulate a torn write.
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            fs.Write(new byte[VaultConstants.SuperblockSize]);
            fs.Flush(flushToDisk: true);
        }
        using var opened = EncryptedSqliteVault.Open(path, "pw1234");
        Assert.Equal(payload1, opened.ReadDb());
    }

    [Fact]
    public void DpapiPasswordProtectionRoundtripsAndIsAccountBound()
    {
        byte[] blob = DpapiPasswordProtector.Protect("a1", "correct horse");
        Assert.NotEmpty(blob);
        Assert.False(Encoding.UTF8.GetBytes("correct horse").AsSpan().SequenceEqual(blob));
        Assert.Equal("correct horse", DpapiPasswordProtector.Unprotect("a1", blob));
        // Entropy binds the blob to one account: another account cannot open it.
        Assert.Null(DpapiPasswordProtector.Unprotect("a2", blob));
        // A tampered blob fails instead of returning garbage.
        byte[] tampered = blob.ToArray();
        tampered[^1] ^= 0xFF;
        Assert.Null(DpapiPasswordProtector.Unprotect("a1", tampered));
    }

    [Fact]
    public void BrowserUiSchemaRoundtripsThroughVault()
    {
        var schema = new BrowserUiVaultSchema();
        var data = new AppData
        {
            Apps = new List<AppEntry>
            {
                new() { Id = "p1", AccountId = "a1", Service = "github", Name = "personal-site", Url = "https://github.com", Pinned = true },
            },
            Bookmarks = new List<BookmarkItem>
            {
                new() { Id = "b1", AccountId = "a1", Title = "Supabase docs", Url = "https://supabase.com/docs", FolderId = "f2" },
                new() { Id = "b2", AccountId = "a1", Title = "GitHub", Url = "https://github.com" },
            },
            BookmarkFolders = new List<BookmarkFolder>
            {
                new() { Id = "f1", AccountId = "a1", ParentId = "", Name = "Dev" },
                new() { Id = "f2", AccountId = "a1", ParentId = "f1", Name = "Docs" },
            },
            SessionTabs = new List<SessionTabRow>
            {
                new() { AccountId = "a1", Kind = "web", Url = "https://github.com", Title = "GitHub", Active = true },
            },
        };

        string path = PathFor("schema");
        using (var conn = schema.CreateEmptyDatabase())
        {
            schema.StoreAccountData(conn, "a1", data);
            byte[] payload = SqliteMemoryImage.Serialize(conn);
            var header = Header();
            using (EncryptedSqliteVault.Create(path, header, null, payload))
            {
            }
        }

        using var vault = EncryptedSqliteVault.Open(path, null);
        using var conn2 = SqliteMemoryImage.OpenFromBytes(vault.ReadDb());
        Assert.True(SqliteMemoryImage.HasTables(conn2, schema.RequiredTables));
        var loaded = new AppData();
        schema.LoadAccountData(conn2, "a1", loaded);
        Assert.Single(loaded.Apps);
        Assert.Equal("personal-site", loaded.Apps[0].Name);
        Assert.True(loaded.Apps[0].Pinned);
        Assert.Equal(2, loaded.Bookmarks.Count);
        Assert.Equal("f2", loaded.Bookmarks[0].FolderId);
        Assert.Equal("", loaded.Bookmarks[1].FolderId);
        Assert.Equal(2, loaded.BookmarkFolders.Count);
        Assert.Equal("f1", loaded.BookmarkFolders[1].ParentId);
        Assert.Equal("Docs", loaded.BookmarkFolders[1].Name);
        Assert.Single(loaded.SessionTabs);
        Assert.True(loaded.SessionTabs[0].Active);
    }

    [Fact]
    public void V1VaultMigratesToFolderSchema()
    {
        var schema = new BrowserUiVaultSchema();
        using var conn = SqliteMemoryImage.OpenEmptyMemory();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE apps(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, sort_order INTEGER NOT NULL,
                    service TEXT NOT NULL, name TEXT NOT NULL, url TEXT NOT NULL, favicon_base64 TEXT, notes TEXT, pinned INTEGER NOT NULL);
                CREATE TABLE bookmarks(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, sort_order INTEGER NOT NULL,
                    title TEXT NOT NULL, url TEXT NOT NULL);
                CREATE TABLE recent_items(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, sort_order INTEGER NOT NULL,
                    title TEXT NOT NULL, url TEXT NOT NULL, when_label TEXT NOT NULL);
                CREATE TABLE session_tabs(sort_order INTEGER PRIMARY KEY, account_id TEXT NOT NULL, kind TEXT NOT NULL,
                    url TEXT NOT NULL, title TEXT NOT NULL, active INTEGER NOT NULL);
                INSERT INTO bookmarks(id, account_id, sort_order, title, url)
                    VALUES('b1', 'a1', 0, 'Old', 'https://example.com');
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        // Mirror AppStore.OpenVaultSession: migration runs inside the
        // transaction that also bumps user_version.
        using (var tx = conn.BeginTransaction())
        {
            schema.Migrate(conn, 1);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"PRAGMA user_version = {schema.CurrentVersion};";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }

        Assert.True(SqliteMemoryImage.HasTables(conn, schema.RequiredTables));
        var loaded = new AppData();
        schema.LoadAccountData(conn, "a1", loaded);
        Assert.Single(loaded.Bookmarks);
        Assert.Equal("", loaded.Bookmarks[0].FolderId);
        Assert.Empty(loaded.BookmarkFolders);

        // Storing after migration keeps the migrated row plus its folder.
        loaded.BookmarkFolders.Add(new BookmarkFolder { Id = "f1", AccountId = "a1", ParentId = "", Name = "Dev" });
        loaded.Bookmarks[0].FolderId = "f1";
        schema.StoreAccountData(conn, "a1", loaded);
        var reloaded = new AppData();
        schema.LoadAccountData(conn, "a1", reloaded);
        Assert.Equal("f1", reloaded.Bookmarks[0].FolderId);
        Assert.Single(reloaded.BookmarkFolders);
    }
}
