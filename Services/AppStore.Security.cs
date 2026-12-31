using System.Diagnostics;
using System.Net.Http;
using Microsoft.Data.Sqlite;

namespace BrowserUI.Services;

// Web/download protection storage and checks (global.db only):
//  - malicious_hosts: domain indicators from public no-key feeds
//    (Phishing Army + malware-filter's URLhaus domains), refreshed into
//    SQLite and cached in memory for navigation checks.
//  - download scans: completed downloads with risky extensions are
//    scanned with Windows Defender's MpCmdRun when it is present; the
//    outcome is stored on the download row (scan_status).
// Feed contents and scanned file paths are never written to the log.
public sealed partial class AppStore
{
    private static readonly (string Name, string Url)[] BlocklistFeeds =
    {
        ("phishing-army", "https://phishing.army/download/phishing_army_blocklist.txt"),
        ("malware-filter-urlhaus", "https://malware-filter.gitlab.io/malware-filter/urlhaus-filter-domains.txt"),
    };

    private const string BlocklistMetaKey = "blocklist_updated_utc";
    private readonly object _blockedHostsLock = new();
    private HashSet<string>? _blockedHosts;

    private static readonly HashSet<string> RiskyDownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appinstaller", ".msp", ".msm", ".scr", ".com", ".pif",
        ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".jar", ".dll", ".sys", ".drv", ".cpl", ".inf", ".reg", ".lnk",
        ".zip", ".rar", ".7z", ".iso", ".img", ".tar", ".gz", ".tgz",
        ".docm", ".xlsm", ".pptm", ".dotm", ".xltm",
        ".apk", ".ipa", ".dmg", ".pkg", ".deb", ".rpm", ".run", ".bin",
    };

    public static bool IsRiskyDownload(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        return ext.Length > 0 && RiskyDownloadExtensions.Contains(ext);
    }

    /* ------------------------------------------------------------ meta */

    private string? GetGlobalMeta(string key)
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
        catch { return null; }
    }

    private void SetGlobalMeta(string key, string value)
    {
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "INSERT INTO meta(key, value) VALUES($k, $v) " +
            "ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    /* -------------------------------------------------------- blocklist */

    public (long Count, DateTimeOffset? UpdatedUtc) GetBlocklistInfo()
    {
        long count = 0;
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM malicious_hosts;";
            count = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }
        catch { }
        DateTimeOffset? updated = null;
        string? raw = GetGlobalMeta(BlocklistMetaKey);
        if (!string.IsNullOrEmpty(raw) &&
            DateTimeOffset.TryParse(raw, out var parsed))
            updated = parsed;
        return (count, updated);
    }

    public async Task RefreshBlocklistsIfStaleAsync()
    {
        try
        {
            var (_, updated) = GetBlocklistInfo();
            if (updated is { } lastUpdate && DateTimeOffset.UtcNow - lastUpdate < TimeSpan.FromHours(24))
                return;
            await RefreshBlocklistsAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Blocklist refresh failed {ex.GetType().Name}");
        }
    }

    public async Task RefreshBlocklistsAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BrowserUI-Blocklist/1.0");
        foreach (var (name, url) in BlocklistFeeds)
        {
            try
            {
                string body = await client.GetStringAsync(url);
                var hosts = ParseBlocklistHosts(body);
                if (hosts.Count < 100)
                {
                    AppLog.Write($"Blocklist feed {name} returned too few entries");
                    continue;
                }
                ReplaceBlocklistSource(name, hosts);
            }
            catch (Exception ex)
            {
                AppLog.Write($"Blocklist feed {name} failed {ex.GetType().Name}");
            }
        }
        try { SetGlobalMeta(BlocklistMetaKey, DateTimeOffset.UtcNow.ToString("o")); }
        catch { }
        lock (_blockedHostsLock) { _blockedHosts = null; }
    }

    private void ReplaceBlocklistSource(string source, HashSet<string> hosts)
    {
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);
        using var tx = conn.BeginTransaction();
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM malicious_hosts WHERE source = $s;";
            del.Parameters.AddWithValue("$s", source);
            del.ExecuteNonQuery();
        }
        string now = DateTimeOffset.UtcNow.ToString("o");
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText =
            "INSERT OR IGNORE INTO malicious_hosts(host, source, updated_at) " +
            "VALUES($h, $s, $u);";
        var hostParam = ins.Parameters.Add("$h", SqliteType.Text);
        var sourceParam = ins.Parameters.Add("$s", SqliteType.Text);
        var updatedParam = ins.Parameters.Add("$u", SqliteType.Text);
        sourceParam.Value = source;
        updatedParam.Value = now;
        foreach (string host in hosts)
        {
            hostParam.Value = host;
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static HashSet<string> ParseBlocklistHosts(string body)
    {
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawLine in body.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var tokens = line.Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;
            string token = tokens[0];
            // Hosts-file shape: "<ip> <host>".
            if (tokens.Length > 1 && token.All(c => char.IsDigit(c) || c == '.' || c == ':'))
                token = tokens[1];
            token = token.Trim();
            if (token.StartsWith("||", StringComparison.Ordinal)) token = token[2..];
            if (token.StartsWith("*.", StringComparison.Ordinal)) token = token[2..];
            token = token.TrimEnd('^', '$', '*', '/');
            if (token.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(token, UriKind.Absolute, out var uri)) continue;
                token = uri.Host;
            }
            else
            {
                token = token.Split('/')[0];
                if (!token.StartsWith('[')) token = token.Split(':')[0];
            }
            token = token.Trim().Trim('.').ToLowerInvariant();
            if (token.Length < 4 || !token.Contains('.')) continue;
            if (token is "localhost" or "amiprotected.it") continue;
            if (!token.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '.')) continue;
            if (token.Contains("..")) continue;
            hosts.Add(token);
        }
        return hosts;
    }

    private HashSet<string> LoadBlockedHosts()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT host FROM malicious_hosts;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) set.Add(reader.GetString(0));
        }
        catch { }
        return set;
    }

    // True when the URL's host (or any parent domain of it) is listed.
    // Fail-open on any error: SmartScreen remains the other layer.
    public bool IsBlockedUrl(string? url)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            string host = uri.Host.Trim().Trim('.').ToLowerInvariant();
            if (host.Length == 0 || host == "localhost" || host.EndsWith(".local", StringComparison.Ordinal))
                return false;
            HashSet<string> set;
            lock (_blockedHostsLock)
            {
                _blockedHosts ??= LoadBlockedHosts();
                set = _blockedHosts;
            }
            var labels = host.Split('.');
            for (int i = 0; i + 1 < labels.Length; i++)
            {
                string candidate = string.Join(".", labels[i..]);
                if (set.Contains(candidate)) return true;
            }
            return false;
        }
        catch { return false; }
    }

    /* ---------------------------------------------------- Defender scan */

    private static string? FindMpCmdRun()
    {
        try
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string classic = Path.Combine(programFiles, "Windows Defender", "MpCmdRun.exe");
            if (File.Exists(classic)) return classic;
            string platformRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Microsoft", "Windows Defender", "Platform");
            if (Directory.Exists(platformRoot))
            {
                foreach (string dir in Directory.GetDirectories(platformRoot)
                             .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(dir, "MpCmdRun.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch { }
        return null;
    }

    // Returns clean | infected | unavailable | error | skipped.
    // -DisableRemediation keeps an infected file in place so the caller
    // can block opening it and let the user delete it; nothing is
    // quarantined or deleted from here.
    public async Task<string> ScanFileAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "skipped";
        if (!IsRiskyDownload(path)) return "skipped";
        string? mpCmdRun = FindMpCmdRun();
        if (mpCmdRun is null) return "unavailable";
        try
        {
            int exitCode = await Task.Run(() =>
            {
                var start = new ProcessStartInfo
                {
                    FileName = mpCmdRun,
                    Arguments = $"-Scan -ScanType 3 -File \"{path}\" -DisableRemediation",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(start)
                    ?? throw new InvalidOperationException("MpCmdRun did not start");
                process.StandardOutput.ReadToEndAsync();
                process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120_000))
                {
                    try { process.Kill(); } catch { }
                    return -1;
                }
                return process.ExitCode;
            });
            string status = exitCode switch
            {
                0 => "clean",
                2 => "infected",
                _ => "error",
            };
            string ext = Path.GetExtension(path);
            AppLog.Write($"Download scan {status} ext={ext} code={exitCode}");
            return status;
        }
        catch (Exception ex)
        {
            AppLog.Write($"Download scan failed {ex.GetType().Name}");
            return "error";
        }
    }
}
