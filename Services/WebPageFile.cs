using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BrowserUI.Models;

namespace BrowserUI.Services;

// A ".wbpage" file = "installed web page" interchange file (like a shortcut
// that carries its own name/icon). It is an EXCHANGE format, so System.Text.Json
// is allowed here by AGENTS.md (storage stays SQLite). Double-clicking it opens
// the page in a standalone app window (MainWindow.LaunchAppAsWindow).
//
// The file never contains cookies, passwords or tokens: only name, URL,
// service key, an optional PNG favicon and a hint about the owning account.
public sealed class WebPageFile
{
    public const string Extension = ".wbpage";
    public const string FormatId = "BrowserUI.WebPage";
    public const int CurrentVersion = 1;

    private const long MaxFileBytes = 1024 * 1024;
    private const int MaxFaviconBase64Chars = 300_000;
    private const int MaxNameLength = 120;
    private const int MaxUrlLength = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyName("format")] public string Format { get; set; } = "";
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("service")] public string Service { get; set; } = "other";
    [JsonPropertyName("faviconPng")] public string? FaviconPng { get; set; } // base64 PNG
    [JsonPropertyName("accountId")] public string? AccountId { get; set; }
    [JsonPropertyName("accountEmail")] public string? AccountEmail { get; set; }
    [JsonPropertyName("accountName")] public string? AccountName { get; set; }
    [JsonPropertyName("createdUtc")] public string? CreatedUtc { get; set; }

    /* ------------------------------------------------------------ create / save */

    public static WebPageFile Create(string name, string url, string service, string? faviconBase64, Account? account)
    {
        url = url.Trim();
        // AccountName is not written: ResolveAccount never uses it, and
        // writing it would only leak it when the file is shared. The
        // property stays so files created by older builds still parse.
        return new WebPageFile
        {
            Format = FormatId,
            Version = CurrentVersion,
            Name = CleanName(name, url),
            Url = url,
            Service = ServiceCatalog.All.Any(m => m.Key == service) ? service : "other",
            FaviconPng = ValidFavicon(faviconBase64),
            AccountId = NullIfBlank(account?.Id),
            AccountEmail = NullIfBlank(account?.Email),
            CreatedUtc = DateTime.UtcNow.ToString("o"),
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    // File-name friendly version of a page title (no extension).
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
            sb.Append(Array.IndexOf(invalid, c) >= 0 || char.IsControl(c) ? '_' : c);
        var result = sb.ToString().Trim(' ', '.');
        if (result.Length > 60) result = result[..60].TrimEnd(' ', '.');
        return result.Length == 0 ? "page" : result;
    }

    /* ------------------------------------------------------------ load + validate */

    // Reads and validates a .wbpage file. The URL must be http(s): a file
    // received from someone else can never navigate to file:, javascript:,
    // data: or app:// addresses.
    public static bool TryLoad(string path, out WebPageFile? page, out string? error)
    {
        page = null;
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { error = "The file was not found."; return false; }
            if (info.Length > MaxFileBytes) { error = "The file is too large to be a web page file."; return false; }

            var parsed = JsonSerializer.Deserialize<WebPageFile>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (parsed is null || !string.Equals(parsed.Format, FormatId, StringComparison.Ordinal))
            {
                error = "This is not a Browser UI web page file.";
                return false;
            }
            if (parsed.Version > CurrentVersion)
            {
                error = "This file was created by a newer version of Browser UI.";
                return false;
            }

            var url = (parsed.Url ?? "").Trim();
            if (url.Length == 0 || url.Length > MaxUrlLength || !IsHttpUrl(url))
            {
                error = "The file does not contain a valid http(s) address.";
                return false;
            }

            parsed.Url = url;
            parsed.Name = CleanName(parsed.Name, url);
            parsed.Service = ServiceCatalog.All.Any(m => m.Key == parsed.Service) ? parsed.Service : "other";
            parsed.FaviconPng = ValidFavicon(parsed.FaviconPng);
            page = parsed;
            return true;
        }
        catch (JsonException)
        {
            error = "The file is damaged or is not valid JSON.";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "The file could not be read.";
            return false;
        }
    }

    // Account that should own the app window (its WebView2 profile = its
    // sign-ins): same id, else same e-mail (file made on another machine),
    // else the active account, else the first account.
    public Account? ResolveAccount(AppStore store)
    {
        var accounts = store.Data.Accounts;
        if (accounts.Count == 0) return null;

        if (!string.IsNullOrEmpty(AccountId))
        {
            var byId = accounts.FirstOrDefault(a => a.Id == AccountId);
            if (byId is not null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(AccountEmail))
        {
            var byEmail = accounts.FirstOrDefault(a =>
                string.Equals(a.Email, AccountEmail, StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null) return byEmail;
        }
        return store.AccountById(store.Data.ActiveAccountId) ?? accounts[0];
    }

    // In-memory app entry (never added to the account's saved apps) used to
    // launch the standalone window for a file whose page is not installed.
    public AppEntry ToTransientApp(string accountId) => new()
    {
        Id = $"wbpage:{accountId}:{Url.ToLowerInvariant()}",
        AccountId = accountId,
        Service = Service,
        Name = Name,
        Url = Url,
        FaviconBase64 = FaviconPng,
    };

    /* ------------------------------------------------------------ command line */

    // First existing .wbpage path among already-tokenized args
    // (Environment.GetCommandLineArgs().Skip(1)).
    public static string? FindInArgs(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (arg.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(arg))
                return Path.GetFullPath(arg);
        }
        return null;
    }

    // Same, for a raw command-line string (ILaunchActivatedEventArgs.Arguments
    // of a redirected activation). Tolerates a leading exe path and an
    // unquoted path containing spaces.
    public static string? FindInCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;

        var found = FindInArgs(SplitCommandLine(commandLine));
        if (found is not null) return found;

        foreach (Match m in PathRegex.Matches(commandLine))
        {
            if (File.Exists(m.Value)) return Path.GetFullPath(m.Value);
        }
        return null;
    }

    private static readonly Regex PathRegex = new(
        @"(?:[A-Za-z]:\\|\\\\)[^""<>|*?\r\n]*?\.wbpage",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static IEnumerable<string> SplitCommandLine(string commandLine)
    {
        var sb = new StringBuilder();
        bool inQuotes = false;
        foreach (var c in commandLine)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /* ------------------------------------------------------------ helpers */

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) &&
        !string.IsNullOrEmpty(u.Host) &&
        string.IsNullOrEmpty(u.UserInfo);

    private static string CleanName(string? name, string url)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? "").Trim())
            if (!char.IsControl(c)) sb.Append(c);
        var clean = sb.ToString().Trim();
        if (clean.Length == 0) clean = ServiceCatalog.HostOf(url);
        return clean.Length > MaxNameLength ? clean[..MaxNameLength] : clean;
    }

    // Keep only a real, reasonably small PNG (checked by its signature).
    private static string? ValidFavicon(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > MaxFaviconBase64Chars) return null;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            bool png = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 &&
                       bytes[2] == 0x4E && bytes[3] == 0x47;
            return png ? base64 : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
