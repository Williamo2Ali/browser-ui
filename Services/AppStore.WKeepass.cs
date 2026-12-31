using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using BrowserUI.Services.Vault;

namespace BrowserUI.Services;

public enum WKeepassState { VaultClosed, NotInitialized, Locked, Unlocked }

public sealed class WKeepassEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string TotpSecret { get; set; } = "";
    public int TotpDigits { get; set; } = 6;
    public int TotpPeriod { get; set; } = 30;
    public string TotpHash { get; set; } = "SHA1";
    public string Notes { get; set; } = "";
    public string Tags { get; set; } = "";
    public string Host { get; set; } = "";
    public string LastUsedUtc { get; set; } = "";
}

// Plaintext-only row for the autofill suggestions: titles are shown on web
// pages before any secret is released, so no decrypted field rides along.
public sealed class WKeepassSuggestion
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public bool HasTotp { get; set; }
}

public sealed partial class AppStore
{
    private readonly Dictionary<string, byte[]> _wkKeys = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeHost(string url) => WKeepassCrypto.NormalizeHost(url);

    public WKeepassState GetWKeepassState(string accountId) =>
        !_sessions.ContainsKey(accountId) ? WKeepassState.VaultClosed
        : WkMeta(accountId, "wrapped_dek_b64") is null ? WKeepassState.NotInitialized
        : _wkKeys.ContainsKey(accountId) ? WKeepassState.Unlocked : WKeepassState.Locked;

    public bool IsWKeepassInitialized(string accountId) => _sessions.ContainsKey(accountId)
        ? WkMeta(accountId, "wrapped_dek_b64") is not null
        : throw new InvalidOperationException("Account vault is closed");

    public void LockAllWKeepass()
    {
        foreach (string id in _wkKeys.Keys.ToList()) LockWKeepass(id);
    }
    public bool IsWKeepassUnlocked(string accountId) => _wkKeys.ContainsKey(accountId);

    public void LockWKeepass(string accountId)
    {
        if (_wkKeys.Remove(accountId, out var dek)) CryptographicOperations.ZeroMemory(dek);
    }

    public void InitializeWKeepass(string accountId, string password)
    {
        if (password.Length < 8) throw new ArgumentException("Password too short");
        if (IsWKeepassInitialized(accountId)) throw new InvalidOperationException("Already initialized");
        var salt = RandomNumberGenerator.GetBytes(WKeepassCrypto.SaltSize);
        var dek = RandomNumberGenerator.GetBytes(WKeepassCrypto.KeySize);
        int n = WKeepassCrypto.Iterations;
        string wrapped = WKeepassCrypto.WrapDek(dek, password, salt, n);
        WkExec(accountId, "INSERT INTO wkeepass_meta VALUES('kdf_salt_b64',$p0),('kdf_iterations',$p1),('wrapped_dek_b64',$p2);",
            Convert.ToBase64String(salt), n.ToString(), wrapped);
        _wkKeys[accountId] = dek;
    }

    public bool TryUnlockWKeepass(string accountId, string password)
    {
        string? salt = WkMeta(accountId, "kdf_salt_b64"), n = WkMeta(accountId, "kdf_iterations"),
            wrapped = WkMeta(accountId, "wrapped_dek_b64");
        if (salt is null || n is null || wrapped is null) return false;
        try
        {
            var dek = WKeepassCrypto.UnwrapDek(wrapped, password, Convert.FromBase64String(salt), int.Parse(n));
            LockWKeepass(accountId);
            _wkKeys[accountId] = dek;
            return true;
        }
        catch (CryptographicException) { return false; }
    }

    public void SaveWKeepassEntry(string accountId, WKeepassEntry e)
    {
        if (!_wkKeys.TryGetValue(accountId, out var k))
            throw new InvalidOperationException("WKeepass is locked");
        string Enc(string field, string value) => WKeepassCrypto.EncryptField(k, e.Id, field, value);
        WkExec(accountId, """
            INSERT INTO wkeepass_entries VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13,NULL,
                (SELECT COALESCE(MAX(sort_order),0)+1 FROM wkeepass_entries))
            ON CONFLICT(id) DO UPDATE SET title=$p2, url=$p3, host=$p4, username_enc=$p5, password_enc=$p6,
                totp_secret_enc=$p7, totp_digits=$p8, totp_period=$p9, totp_hash=$p10, notes_enc=$p11, tags=$p12;
            """,
            e.Id, accountId, e.Title, e.Url, NormalizeHost(e.Url), Enc("username", e.Username),
            Enc("password", e.Password), Enc("totp_secret", e.TotpSecret), e.TotpDigits, e.TotpPeriod,
            e.TotpHash, Enc("notes", e.Notes), e.Tags, DateTime.UtcNow.ToString("O"));
    }

    public IReadOnlyList<WKeepassEntry> ListWKeepassEntries(string accountId)
    {
        var list = new List<WKeepassEntry>();
        if (!_wkKeys.TryGetValue(accountId, out var k) || !_sessions.TryGetValue(accountId, out var s)) return list;
        using var cmd = s.Conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM wkeepass_entries WHERE account_id=$a ORDER BY sort_order;";
        cmd.Parameters.AddWithValue("$a", accountId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string Text(string c) => r.GetString(r.GetOrdinal(c));
            string id = Text("id");
            string Dec(string field) => WKeepassCrypto.DecryptField(k, id, field, Text(field + "_enc"));
            list.Add(new WKeepassEntry
            {
                Id = id, Title = Text("title"), Url = Text("url"), Tags = Text("tags"),
                Username = Dec("username"), Password = Dec("password"),
                TotpSecret = Dec("totp_secret"), Notes = Dec("notes"),
                TotpDigits = r.GetInt32(r.GetOrdinal("totp_digits")),
                TotpPeriod = r.GetInt32(r.GetOrdinal("totp_period")), TotpHash = Text("totp_hash"),
                Host = Text("host"),
                LastUsedUtc = r.IsDBNull(r.GetOrdinal("last_used_utc")) ? "" : r.GetString(r.GetOrdinal("last_used_utc"))
            });
        }
        return list;
    }

    public void DeleteWKeepassEntry(string accountId, string id)
    {
        if (IsWKeepassUnlocked(accountId))
            WkExec(accountId, "DELETE FROM wkeepass_entries WHERE id=$p0;", id);
    }

    // Re-wraps the DEK under a new master password. The old password is
    // verified by unwrapping first (CryptographicException when wrong);
    // the live DEK itself never changes, so no field is re-encrypted.
    public void ChangeWKeepassPassword(string accountId, string oldPassword, string newPassword)
    {
        if (newPassword.Length < 8) throw new ArgumentException("Password too short");
        string? saltB64 = WkMeta(accountId, "kdf_salt_b64"), nStr = WkMeta(accountId, "kdf_iterations"),
            wrapped = WkMeta(accountId, "wrapped_dek_b64");
        if (saltB64 is null || nStr is null || wrapped is null)
            throw new InvalidOperationException("WKeepass is not initialized");
        var dekCopy = WKeepassCrypto.UnwrapDek(wrapped, oldPassword, Convert.FromBase64String(saltB64), int.Parse(nStr));
        try
        {
            var salt = RandomNumberGenerator.GetBytes(WKeepassCrypto.SaltSize);
            string newWrapped = WKeepassCrypto.WrapDek(dekCopy, newPassword, salt, WKeepassCrypto.Iterations);
            WkExec(accountId, """
                UPDATE wkeepass_meta SET value=$p0 WHERE key='kdf_salt_b64';
                UPDATE wkeepass_meta SET value=$p1 WHERE key='kdf_iterations';
                UPDATE wkeepass_meta SET value=$p2 WHERE key='wrapped_dek_b64';
                """, Convert.ToBase64String(salt), WKeepassCrypto.Iterations.ToString(), newWrapped);
        }
        finally { CryptographicOperations.ZeroMemory(dekCopy); }
    }

    public WKeepassEntry? GetWKeepassEntry(string accountId, string id) =>
        ListWKeepassEntries(accountId).FirstOrDefault(e => e.Id == id);

    // Suggestions for the autofill prompt: plaintext columns only, so this
    // also works while WKeepass is locked (no secret leaves the vault).
    public IReadOnlyList<WKeepassSuggestion> ListWKeepassSuggestions(string accountId, string host)
    {
        var list = new List<WKeepassSuggestion>();
        string h = NormalizeHost(host);
        if (h.Length == 0 || !_sessions.TryGetValue(accountId, out var s)) return list;
        using var cmd = s.Conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, totp_secret_enc FROM wkeepass_entries WHERE account_id=$a AND host=$h ORDER BY sort_order;";
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.Parameters.AddWithValue("$h", h);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new WKeepassSuggestion
            {
                Id = r.GetString(r.GetOrdinal("id")),
                Title = r.GetString(r.GetOrdinal("title")),
                HasTotp = r.GetString(r.GetOrdinal("totp_secret_enc")).Length > 0,
            });
        return list;
    }

    public void TouchWKeepassLastUsed(string accountId, string id)
    {
        if (!IsWKeepassUnlocked(accountId)) return;
        WkExec(accountId, "UPDATE wkeepass_entries SET last_used_utc=$p1 WHERE id=$p0 AND account_id=$p2;",
            id, DateTime.UtcNow.ToString("O"), accountId);
    }

    /* ---------------- never-ask list (capture prompts) ---------------- */

    public IReadOnlyList<string> ListWKeepassNeverAskHosts(string accountId)
    {
        var list = new List<string>();
        if (!_sessions.TryGetValue(accountId, out var s)) return list;
        using var cmd = s.Conn.CreateCommand();
        cmd.CommandText = "SELECT host FROM wkeepass_never_ask ORDER BY host;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public bool IsWKeepassNeverAsk(string accountId, string host)
    {
        string h = NormalizeHost(host);
        return h.Length > 0 && ListWKeepassNeverAskHosts(accountId).Contains(h, StringComparer.Ordinal);
    }

    public void AddWKeepassNeverAsk(string accountId, string host)
    {
        string h = NormalizeHost(host);
        if (h.Length == 0) return;
        WkExec(accountId, "INSERT OR IGNORE INTO wkeepass_never_ask VALUES($p0,$p1);",
            h, DateTime.UtcNow.ToString("O"));
    }

    public void RemoveWKeepassNeverAsk(string accountId, string host)
    {
        string h = NormalizeHost(host);
        if (h.Length == 0) return;
        WkExec(accountId, "DELETE FROM wkeepass_never_ask WHERE host=$p0;", h);
    }

    /* ---------------- encrypted export / import (.wkeepass) ---------------- */

    // Serializes the decrypted entries + never-ask hosts to the encrypted
    // exchange envelope. The export password is independent of the master
    // password (the page defaults its hint to it; the store never sees or
    // keeps the master password itself).
    public string ExportWKeepassEntries(string accountId, string exportPassword)
    {
        if (!IsWKeepassUnlocked(accountId)) throw new InvalidOperationException("WKeepass is locked");
        if (exportPassword.Length < 8) throw new ArgumentException("Password too short");
        var payload = new
        {
            entries = ListWKeepassEntries(accountId),
            neverAsk = ListWKeepassNeverAskHosts(accountId),
        };
        return WKeepassCrypto.EncryptExport(JsonSerializer.Serialize(payload), exportPassword);
    }

    public (List<WKeepassEntry> Entries, List<string> NeverAsk) ReadWKeepassExport(
        string envelopeJson, string exportPassword)
    {
        string json = WKeepassCrypto.DecryptExport(envelopeJson, exportPassword);
        using var doc = JsonDocument.Parse(json);
        var entries = new List<WKeepassEntry>();
        if (doc.RootElement.TryGetProperty("entries", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var el in arr.EnumerateArray())
            {
                var e = JsonSerializer.Deserialize<WKeepassEntry>(el.GetRawText());
                if (e is not null) entries.Add(e);
            }
        var neverAsk = new List<string>();
        if (doc.RootElement.TryGetProperty("neverAsk", out var na) && na.ValueKind == JsonValueKind.Array)
            foreach (var el in na.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String) neverAsk.Add(el.GetString() ?? "");
        return (entries, neverAsk);
    }

    // Applies a decrypted export. A conflict is the same normalized
    // host + username: replaced (keeping the existing row's id, TOTP and
    // notes when the import carries none) or skipped per the caller's
    // choice. Never-ask hosts merge by union. Returns rows written.
    public int ImportWKeepassEntries(string accountId, IReadOnlyList<WKeepassEntry> entries,
        IReadOnlyList<string> neverAsk, bool replaceConflicts)
    {
        if (!IsWKeepassUnlocked(accountId)) throw new InvalidOperationException("WKeepass is locked");
        var existing = ListWKeepassEntries(accountId).ToList();
        string HostOf(WKeepassEntry x) => x.Host.Length > 0 ? NormalizeHost(x.Host) : NormalizeHost(x.Url);
        int imported = 0;
        foreach (var e in entries)
        {
            string host = NormalizeHost(e.Url.Length > 0 ? e.Url : e.Host);
            var conflict = existing.FirstOrDefault(x => host.Length > 0 && HostOf(x) == host
                && string.Equals(x.Username, e.Username, StringComparison.OrdinalIgnoreCase));
            if (conflict is not null)
            {
                if (!replaceConflicts) continue;
                e.Id = conflict.Id;
                if (e.TotpSecret.Length == 0) { e.TotpSecret = conflict.TotpSecret; e.TotpDigits = conflict.TotpDigits; e.TotpPeriod = conflict.TotpPeriod; e.TotpHash = conflict.TotpHash; }
                if (e.Notes.Length == 0) e.Notes = conflict.Notes;
                if (e.Tags.Length == 0) e.Tags = conflict.Tags;
                if (e.Title.Length == 0) e.Title = conflict.Title;
                existing.Remove(conflict);
            }
            else if (existing.Any(x => x.Id == e.Id))
            {
                e.Id = Guid.NewGuid().ToString("N");
            }
            if (e.Title.Length == 0) e.Title = host;
            SaveWKeepassEntry(accountId, e);
            existing.Add(e);
            imported++;
        }
        foreach (string h in neverAsk) AddWKeepassNeverAsk(accountId, h);
        return imported;
    }

    private string? WkMeta(string accountId, string key)
    {
        if (!_sessions.TryGetValue(accountId, out var s)) return null;
        using var cmd = s.Conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM wkeepass_meta WHERE key=$k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    // Runs one statement, then persists the account vault.
    private void WkExec(string accountId, string sql, params object[] args)
    {
        if (!_sessions.TryGetValue(accountId, out var s))
            throw new InvalidOperationException("Account vault is locked");
        using (var cmd = s.Conn.CreateCommand())
        {
            cmd.CommandText = sql;
            for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, args[i]);
            cmd.ExecuteNonQuery();
        }
        Schema.RefreshPublicCounts(s.Conn, s.Vault.Header);
        byte[] payload = SqliteMemoryImage.Serialize(s.Conn);
        try { s.Vault.Commit(payload, s.Vault.Header); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }
}
