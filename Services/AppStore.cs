using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using BrowserUI.Models;
using BrowserUI.Services.Vault;

namespace BrowserUI.Services;

// SQLite storage (no JSON storage any more):
//  - global.db           plain SQLite: account registry, settings, permissions, active account,
//                        shared (general) bookmarks not tied to any single account
//  - vaults\<id>\repo.dcrepo
//                        this account's own encrypted vault (apps, bookmarks,
//                        recent history, session tabs), password optional
//  - webview-data\       WebView2 profiles, never copied into either database
//  - app.json            legacy only: migrated on first run, then archived to app.json.bak
//
// The in-memory AppData aggregate remains the controllers' single facade
// (Load/Save/AccountById/ReplaceData surface is unchanged); Save() syncs it
// fully into global.db and into each open account vault, exactly as the old
// JSON Save() rewrote app.json. Locked vaults that have not been unlocked
// this session hold no rows in memory and are left untouched by Save().
// A successfully unlocked vault password is also kept DPAPI-protected
// (CurrentUser scope, see DpapiPasswordProtector) in global.db so the
// account active at close reopens on the next launch without a prompt on
// this machine; plain (unlocked) vaults store nothing.
public sealed partial class AppStore
{
    private sealed class VaultSession
    {
        public required EncryptedSqliteVault Vault { get; init; }
        public required SqliteConnection Conn { get; init; }
        public string? Password { get; set; } // session copy; stored only DPAPI-protected in global.db
    }

    private static readonly BrowserUiVaultSchema Schema = new();

    // Shared bookmarks live in global.db (table global_bookmarks), not in any
    // account vault. In the aggregate they ride along as BookmarkItems with
    // this sentinel AccountId; per-account customization comes later.
    public const string GeneralBookmarksAccountId = "__general__";

    private const string GeneralBookmarksImportedMetaKey = "global_bookmarks_imported";
    // v2 seed import: same file, but folder-aware. On a database that v1
    // already imported (flat, no folders), the v2 pass only assigns the
    // existing shared bookmarks to their folders — it never resurrects
    // bookmarks the user deleted in between.
    private const string GeneralBookmarksImportedV2MetaKey = "global_bookmarks_imported_v2";
    // Social sites seed (the well-known platforms) into global.db once;
    // afterwards the table belongs to the user — deletions never come
    // back, because this flag stays set even when the table is emptied.
    private const string SocialSitesSeededMetaKey = "social_sites_seeded";
    // AI sites seed (the well-known AI services, Gemini and ChatGPT
    // first) into global.db once; afterwards the table belongs to the
    // user — deletions never come back, because this flag stays set
    // even when the table is emptied.
    private const string AiSitesSeededMetaKey = "ai_sites_seeded";
    // One-time migration: seeded AI rows switch from the generic
    // Material glyphs they were first seeded with to their original
    // brand-icon assets (Assets/AiIcons/<id>.png).
    private const string AiIconsPngMetaKey = "ai_icons_png";
    // Back-end / developer sites seed the same way (Turso, Supabase,
    // Firebase, Vercel first / GitHub first): seeded into global.db
    // once, then the tables belong to the user.
    private const string BackendSitesSeededMetaKey = "backend_sites_seeded";
    private const string DeveloperSitesSeededMetaKey = "developer_sites_seeded";
    private const string DesignSitesSeededMetaKey = "design_sites_seeded";
    private const string JobsSitesSeededMetaKey = "jobs_sites_seeded";
    // One-time migration: seeded design rows switch from the generic
    // Material glyphs they were first seeded with to their original
    // brand-icon assets (Assets/DesignIcons/<id>.png).
    private const string DesignIconsPngMetaKey = "design_icons_png";
    // Same one-time migration for the seeded back-end rows
    // (Assets/BackendIcons/<id>.png).
    private const string BackendIconsPngMetaKey = "backend_icons_png";
    // Same one-time migration for the seeded job rows
    // (Assets/JobIcons/<id>.png).
    private const string JobsIconsPngMetaKey = "jobs_icons_png";
    // One-time correction: the Naukrigulf / Tanqeeb seed colors were
    // first guessed orange, but both brands are green / blue (their
    // shipped icon assets); rows still carrying the guessed colors
    // are corrected once, user-edited colors are kept.
    private const string JobsColorsMetaKey = "jobs_colors_v1";
    // One-time cleanup: the demo accounts seeded by older builds on
    // first launch (a1..a5) are removed once — untouched seed rows
    // only (see RemoveDemoAccountsIfNeeded). The flag stays set even
    // when nothing matched, so accounts created later are never
    // touched by it.
    private const string DemoAccountsRemovedMetaKey = "demo_accounts_removed_v1";

    private readonly Dictionary<string, VaultSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _pendingPasswords = new(StringComparer.OrdinalIgnoreCase);
    // DPAPI-protected vault passwords by account id (loaded from global.db;
    // blobs only, never plaintext passwords).
    private readonly Dictionary<string, byte[]> _protectedVaultPasswords = new(StringComparer.OrdinalIgnoreCase);
    private bool _rebuildVaultsOnNextSave;
    private bool _selfTestDone;

    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrowserUI");

    // Legacy JSON file: migration source only, never written any more.
    public static string DataFile => Path.Combine(DataDir, "app.json");
    public static string GlobalDbFile => Path.Combine(DataDir, "global.db");
    public static string VaultsDir => Path.Combine(DataDir, "vaults");
    public static string WebViewDataDir => Path.Combine(DataDir, "webview-data");

    public static string VaultPathForAccount(string accountId)
    {
        var safe = new StringBuilder();
        foreach (char c in accountId)
            safe.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        string folder = safe.Length == 0 ? "account" : safe.ToString();
        return Path.Combine(VaultsDir, folder, "repo.dcrepo");
    }

    public AppData Data { get; private set; } = new();

    // Last Normal-state window bounds (physical px) from global.db meta;
    // set by MainWindow on close, never while maximized. Null = no save yet.
    public (int X, int Y, int Width, int Height)? WindowBounds { get; set; }

    // Last switcher modal size/position (DIP; offsets from the centered
    // host) from global.db meta; set by the switcher on close.
    // Null = no save yet. Validity (minimum size) is the caller's guard.
    public (double Width, double Height, double OffsetX, double OffsetY)? SwitcherBounds { get; set; }

    // Last add/edit-account dialog size/position (DIP; offsets from the
    // centered host) from global.db meta; set by that dialog on close,
    // move or resize. Null = no save yet. Same guard as SwitcherBounds.
    public (double Width, double Height, double OffsetX, double OffsetY)? AccountFormBounds { get; set; }

    public void Load()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(WebViewDataDir);
            Directory.CreateDirectory(VaultsDir);

            if (!File.Exists(GlobalDbFile) && File.Exists(DataFile))
            {
                MigrateLegacyJson();
            }
            else if (!File.Exists(GlobalDbFile))
            {
                Data = SeedEmpty();
                Save();
            }
            else
            {
                ReadGlobal();
                OpenPlainVaults();
            }
            RemoveDemoAccountsIfNeeded();
            ImportGeneralBookmarksIfNeeded();
            SeedSocialSitesIfNeeded();
            SeedAiSitesIfNeeded();
            SeedBackendSitesIfNeeded();
            SeedDeveloperSitesIfNeeded();
            SeedDesignSitesIfNeeded();
            SeedJobsSitesIfNeeded();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Load failed {ex.GetType().Name}");
            if (Data.Accounts.Count == 0)
            {
                try { Data = SeedEmpty(); Save(); } catch { }
            }
        }
        RunSelfTestOnce();
    }

    public void Save()
    {
        try
        {
            SaveCore();
        }
        catch (Exception ex)
        {
            // Persistence must never crash browsing; data stays in memory.
            AppLog.Write($"Save failed {ex.GetType().Name}");
        }
    }

    public Account? AccountById(string? id) => Data.Accounts.FirstOrDefault(a => a.Id == id);

    // Used by Settings → Restore backup. The next Save() rebuilds every
    // vault from the restored aggregate (restored accounts start unlocked).
    public void ReplaceData(AppData data)
    {
        CloseAllSessions();
        _pendingPasswords.Clear();
        ClearStoredVaultPasswords();
        var existingSidebarButtons = Data.SidebarButtons;
        var existingHiddenSidebarButtons = Data.HiddenSidebarButtons;
        var existingSocialSites = Data.SocialSites;
        var existingAiSites = Data.AiSites;
        var existingBackendSites = Data.BackendSites;
        var existingDeveloperSites = Data.DeveloperSites;
        var existingDesignSites = Data.DesignSites;
        var existingJobsSites = Data.JobsSites;
        var existingEntityProjects = Data.EntityProjects;
        Data = data ?? new AppData();
        // Restored aggregates (metadata backups) carry no social/AI
        // sites; keep the current general lists instead of wiping the
        // tables.
        if (Data.SidebarButtons is null || Data.SidebarButtons.Count == 0)
            Data.SidebarButtons = existingSidebarButtons;
        if (Data.HiddenSidebarButtons is null)
            Data.HiddenSidebarButtons = existingHiddenSidebarButtons;
        if (Data.SocialSites is null || Data.SocialSites.Count == 0)
            Data.SocialSites = existingSocialSites;
        if (Data.AiSites is null || Data.AiSites.Count == 0)
            Data.AiSites = existingAiSites;
        if (Data.BackendSites is null || Data.BackendSites.Count == 0)
            Data.BackendSites = existingBackendSites;
        if (Data.DeveloperSites is null || Data.DeveloperSites.Count == 0)
            Data.DeveloperSites = existingDeveloperSites;
        if (Data.DesignSites is null || Data.DesignSites.Count == 0)
            Data.DesignSites = existingDesignSites;
        if (Data.JobsSites is null || Data.JobsSites.Count == 0)
            Data.JobsSites = existingJobsSites;
        if (Data.EntityProjects is null || Data.EntityProjects.Count == 0)
            Data.EntityProjects = existingEntityProjects;
        EnsureNotNull(Data);
        _rebuildVaultsOnNextSave = true;
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    public static string NewProfileName() => "p_" + Guid.NewGuid().ToString("N");

    /* ------------------------------------------------------- vault passwords */

    // Called when an account is created with a vault password (empty = no lock).
    public void RegisterVaultPassword(string accountId, string? password)
    {
        if (string.IsNullOrEmpty(password))
            _pendingPasswords.Remove(accountId);
        else
            _pendingPasswords[accountId] = password;
    }

    public bool IsAccountLocked(string accountId)
    {
        if (_sessions.ContainsKey(accountId)) return false;
        string path = VaultPathForAccount(accountId);
        if (!File.Exists(path)) return false;
        try { return EncryptedSqliteVault.IsLocked(path); }
        catch { return false; }
    }

    public bool IsAccountUnlocked(string accountId) => _sessions.ContainsKey(accountId);

    public bool TryUnlockAccount(string accountId, string? password, out string? error)
    {
        error = null;
        if (_sessions.ContainsKey(accountId)) return true;
        string path = VaultPathForAccount(accountId);
        if (!File.Exists(path))
        {
            error = "Account data not found.";
            return false;
        }
        try
        {
            OpenVaultSession(accountId, password, replaceData: true);
            return true;
        }
        catch (VaultPasswordException)
        {
            error = "Incorrect account data password.";
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Write($"Vault unlock failed {ex.GetType().Name}");
            error = ex.Message;
            return false;
        }
    }

    // Silent unlock with the DPAPI-protected password stored for this
    // account (this machine, this Windows user only). Used so the account
    // active at close reopens on launch without a password prompt. Returns
    // false when nothing usable is stored; a stale blob (password changed
    // elsewhere) is discarded so the next manual unlock replaces it.
    public bool TryUnlockAccountWithStoredPassword(string accountId)
    {
        if (_sessions.ContainsKey(accountId)) return true;
        if (!IsAccountLocked(accountId))
            return TryUnlockAccount(accountId, null, out _);
        string? password = GetStoredVaultPassword(accountId);
        if (string.IsNullOrEmpty(password)) return false;
        if (TryUnlockAccount(accountId, password, out _)) return true;
        ForgetVaultPassword(accountId);
        return false;
    }

    // Change/remove a vault password: re-wraps the master key only (instant).
    public bool SetVaultPassword(string accountId, string? currentPassword, string? newPassword, out string? error)
    {
        error = null;
        try
        {
            if (!TryUnlockAccount(accountId, currentPassword, out error)) return false;
            var session = _sessions[accountId];
            session.Vault.Rewrap(newPassword, session.Vault.Header);
            session.Password = newPassword;
            RememberUnlockedVaultPassword(accountId, newPassword, session.Vault.Locked);
            Save();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"Vault rewrap failed {ex.GetType().Name}");
            error = ex.Message;
            return false;
        }
    }

    /* ------------------------------------------- stored vault passwords */

    // After any successful vault open: locked vaults remember their password
    // (DPAPI-protected) for silent reopen; plain vaults keep nothing stored.
    private void RememberUnlockedVaultPassword(string accountId, string? password, bool locked)
    {
        if (!locked || string.IsNullOrEmpty(password))
            ForgetVaultPassword(accountId);
        else
            RememberVaultPassword(accountId, password);
    }

    private void RememberVaultPassword(string accountId, string password)
    {
        try
        {
            if (_protectedVaultPasswords.TryGetValue(accountId, out var existing) &&
                string.Equals(DpapiPasswordProtector.Unprotect(accountId, existing), password, StringComparison.Ordinal))
            {
                return; // already stored for this account
            }
            byte[] blob = DpapiPasswordProtector.Protect(accountId, password);
            _protectedVaultPasswords[accountId] = blob;
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "INSERT INTO vault_auto_unlock(account_id, protected_password) VALUES(@id, @pw) " +
                "ON CONFLICT(account_id) DO UPDATE SET protected_password=excluded.protected_password;";
            AddParam(cmd, "@id", accountId);
            AddParam(cmd, "@pw", blob);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            // Remembering must never block an otherwise successful unlock;
            // the next launch simply falls back to the password prompt.
            AppLog.Write($"Vault password store failed {ex.GetType().Name}");
        }
    }

    private void ForgetVaultPassword(string accountId)
    {
        if (!_protectedVaultPasswords.Remove(accountId)) return;
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM vault_auto_unlock WHERE account_id=@id;";
            AddParam(cmd, "@id", accountId);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Vault password forget failed {ex.GetType().Name}");
        }
    }

    private void ClearStoredVaultPasswords()
    {
        _protectedVaultPasswords.Clear();
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM vault_auto_unlock;";
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Vault password clear failed {ex.GetType().Name}");
        }
    }

    private string? GetStoredVaultPassword(string accountId)
    {
        if (!_protectedVaultPasswords.TryGetValue(accountId, out var blob)) return null;
        try { return DpapiPasswordProtector.Unprotect(accountId, blob); }
        catch (Exception ex)
        {
            AppLog.Write($"Vault password unprotect failed {ex.GetType().Name}");
            return null;
        }
    }

    /* ------------------------------------------------------------- internals */

    private void SaveCore()
    {
        EnsureNotNull(Data);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(VaultsDir);
        Directory.CreateDirectory(WebViewDataDir);

        bool rebuild = _rebuildVaultsOnNextSave;
        _rebuildVaultsOnNextSave = false;

        var currentIds = new HashSet<string>(Data.Accounts.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        var existingIds = new List<string>();

        using (var conn = OpenGlobalConnection())
        {
            EnsureGlobalSchema(conn);
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id FROM accounts_registry;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) existingIds.Add(reader.GetString(0));
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO settings(id, download_folder, search_engine, theme, startup_behavior, suspend_after_minutes, hide_google_rail, language, ask_translate_pages, install_show_in_apps, install_create_shortcut, startup_page_url, launch_at_startup, spell_check_enabled, default_zoom_percent, font_size_percent, show_gemini, show_chatgpt, translate_target_language, translate_auto_languages, translate_never_languages, preferred_languages, startup_open_last_account, show_translate_prompt_automatically, show_screenshot_preview) " +
                    "VALUES(1, @folder, @engine, @theme, @startup, @suspend, @rail, @lang, @asktranslate, @installshow, @installshortcut, @startupurl, @launchstartup, @spellcheck, @defzoom, @fontsize, @showgemini, @showchatgpt, @transtarget, @transauto, @transnever, @preferredlangs, @startupaccount, @showtranslateprompt, @showscreenshotpreview) " +
                    "ON CONFLICT(id) DO UPDATE SET download_folder=excluded.download_folder, " +
                    "search_engine=excluded.search_engine, theme=excluded.theme, " +
                    "startup_behavior=excluded.startup_behavior, suspend_after_minutes=excluded.suspend_after_minutes, " +
                    "hide_google_rail=excluded.hide_google_rail, language=excluded.language, " +
                    "ask_translate_pages=excluded.ask_translate_pages, " +
                    "install_show_in_apps=excluded.install_show_in_apps, " +
                    "install_create_shortcut=excluded.install_create_shortcut, " +
                    "startup_page_url=excluded.startup_page_url, launch_at_startup=excluded.launch_at_startup, " +
                    "spell_check_enabled=excluded.spell_check_enabled, default_zoom_percent=excluded.default_zoom_percent, " +
                    "font_size_percent=excluded.font_size_percent, show_gemini=excluded.show_gemini, " +
                    "show_chatgpt=excluded.show_chatgpt, translate_target_language=excluded.translate_target_language, " +
                    "translate_auto_languages=excluded.translate_auto_languages, " +
                    "translate_never_languages=excluded.translate_never_languages, " +
                    "preferred_languages=excluded.preferred_languages, " +
                    "startup_open_last_account=excluded.startup_open_last_account, " +
                    "show_translate_prompt_automatically=excluded.show_translate_prompt_automatically, " +
                    "show_screenshot_preview=excluded.show_screenshot_preview;";
                AddParam(cmd, "@folder", Data.Settings.DownloadFolder);
                AddParam(cmd, "@engine", Data.Settings.SearchEngine);
                AddParam(cmd, "@theme", Data.Settings.Theme);
                AddParam(cmd, "@startup", Data.Settings.StartupBehavior);
                AddParam(cmd, "@suspend", Data.Settings.SuspendAfterMinutes);
                AddParam(cmd, "@rail", Data.Settings.HideGoogleRail ? 1 : 0);
                AddParam(cmd, "@lang", Data.Settings.Language);
                AddParam(cmd, "@asktranslate", Data.Settings.AskTranslatePages ? 1 : 0);
                AddParam(cmd, "@installshow", Data.Settings.InstallShowInApps ? 1 : 0);
                AddParam(cmd, "@installshortcut", Data.Settings.InstallCreateWindowsShortcut ? 1 : 0);
                AddParam(cmd, "@startupurl", Data.Settings.StartupPageUrl);
                AddParam(cmd, "@launchstartup", Data.Settings.LaunchAtWindowsStartup ? 1 : 0);
                AddParam(cmd, "@spellcheck", Data.Settings.SpellCheckEnabled ? 1 : 0);
                AddParam(cmd, "@defzoom", Data.Settings.DefaultZoomPercent);
                AddParam(cmd, "@fontsize", Data.Settings.FontSizePercent);
                AddParam(cmd, "@showgemini", Data.Settings.ShowGemini ? 1 : 0);
                AddParam(cmd, "@showchatgpt", Data.Settings.ShowChatGpt ? 1 : 0);
                AddParam(cmd, "@transtarget", Data.Settings.TranslateTargetLanguage);
                AddParam(cmd, "@transauto", Data.Settings.TranslateAutoLanguages);
                AddParam(cmd, "@transnever", Data.Settings.TranslateNeverLanguages);
                AddParam(cmd, "@preferredlangs", Data.Settings.PreferredLanguages);
                AddParam(cmd, "@startupaccount", Data.Settings.StartupOpenLastAccount ? 1 : 0);
                AddParam(cmd, "@showtranslateprompt", Data.Settings.ShowTranslatePromptAutomatically ? 1 : 0);
                AddParam(cmd, "@showscreenshotpreview", Data.Settings.ShowScreenshotPreview ? 1 : 0);
                cmd.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO meta(key, value) VALUES('active_account_id', @v) " +
                    "ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                AddParam(cmd, "@v", Data.ActiveAccountId);
                cmd.ExecuteNonQuery();
            }

            if (WindowBounds is { } wb)
            {
                foreach (var (key, value) in new[]
                {
                    ("window_x", wb.X), ("window_y", wb.Y),
                    ("window_width", wb.Width), ("window_height", wb.Height),
                })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO meta(key, value) VALUES(@k, @v) " +
                        "ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                    AddParam(cmd, "@k", key);
                    AddParam(cmd, "@v", value.ToString(CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            }

            if (SwitcherBounds is { } sbo)
            {
                foreach (var (key, value) in new[]
                {
                    ("switcher_width", sbo.Width), ("switcher_height", sbo.Height),
                    ("switcher_offset_x", sbo.OffsetX), ("switcher_offset_y", sbo.OffsetY),
                })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO meta(key, value) VALUES(@k, @v) " +
                        "ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                    AddParam(cmd, "@k", key);
                    AddParam(cmd, "@v", value.ToString(CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            }

            if (AccountFormBounds is { } afb)
            {
                foreach (var (key, value) in new[]
                {
                    ("account_form_width", afb.Width), ("account_form_height", afb.Height),
                    ("account_form_offset_x", afb.OffsetX), ("account_form_offset_y", afb.OffsetY),
                })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO meta(key, value) VALUES(@k, @v) " +
                        "ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                    AddParam(cmd, "@k", key);
                    AddParam(cmd, "@v", value.ToString(CultureInfo.InvariantCulture));
                    cmd.ExecuteNonQuery();
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM permissions;";
                cmd.ExecuteNonQuery();
            }
            foreach (var entry in Data.Settings.Permissions)
            {
                int first = entry.Key.IndexOf('|');
                int last = entry.Key.LastIndexOf('|');
                if (first <= 0 || last <= first || last >= entry.Key.Length - 1) continue;
                string profile = entry.Key[..first];
                string origin = entry.Key[(first + 1)..last];
                string kind = entry.Key[(last + 1)..];
                if (origin.Length == 0) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO permissions(profile_name, origin, kind, decision) VALUES(@p, @o, @k, @d);";
                AddParam(cmd, "@p", profile);
                AddParam(cmd, "@o", origin);
                AddParam(cmd, "@k", kind);
                AddParam(cmd, "@d", entry.Value);
                cmd.ExecuteNonQuery();
            }

            foreach (string id in existingIds.Where(id => !currentIds.Contains(id)).ToList())
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM accounts_registry WHERE id=@id;";
                AddParam(cmd, "@id", id);
                cmd.ExecuteNonQuery();

                using var unlockCmd = conn.CreateCommand();
                unlockCmd.Transaction = tx;
                unlockCmd.CommandText = "DELETE FROM vault_auto_unlock WHERE account_id=@id;";
                AddParam(unlockCmd, "@id", id);
                unlockCmd.ExecuteNonQuery();
            }

            for (int i = 0; i < Data.Accounts.Count; i++)
            {
                var a = Data.Accounts[i];
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO accounts_registry(id, sort_order, name, email, provider, color, emoji, notes, last_opened, webview_profile_name, profile_image, full_name, phone1, phone2, street, city, region, postal_code, country, address, education) " +
                    "VALUES(@id, @ord, @name, @email, @provider, @color, @emoji, @notes, @last, @profile, @pic, @full_name, @phone1, @phone2, @street, @city, @region, @postal_code, @country, @address, @education) " +
                    "ON CONFLICT(id) DO UPDATE SET sort_order=excluded.sort_order, name=excluded.name, " +
                    "email=excluded.email, provider=excluded.provider, color=excluded.color, " +
                    "emoji=excluded.emoji, notes=excluded.notes, last_opened=excluded.last_opened, " +
                    "webview_profile_name=excluded.webview_profile_name, profile_image=excluded.profile_image, " +
                    "full_name=excluded.full_name, phone1=excluded.phone1, phone2=excluded.phone2, " +
                    "street=excluded.street, city=excluded.city, region=excluded.region, " +
                    "postal_code=excluded.postal_code, country=excluded.country, " +
                    "address=excluded.address, education=excluded.education;";
                AddParam(cmd, "@id", a.Id);
                AddParam(cmd, "@ord", i);
                AddParam(cmd, "@name", a.Name);
                AddParam(cmd, "@email", a.Email);
                AddParam(cmd, "@provider", a.Provider);
                AddParam(cmd, "@color", a.Color);
                AddParam(cmd, "@emoji", a.Emoji);
                AddParam(cmd, "@notes", a.Notes);
                AddParam(cmd, "@last", a.LastOpened);
                AddParam(cmd, "@profile", a.WebViewProfileName);
                AddParam(cmd, "@pic", a.ProfileImageBase64);
                AddParam(cmd, "@full_name", a.FullName);
                AddParam(cmd, "@phone1", a.Phone1);
                AddParam(cmd, "@phone2", a.Phone2);
                AddParam(cmd, "@street", a.Street);
                AddParam(cmd, "@city", a.City);
                AddParam(cmd, "@region", a.Region);
                AddParam(cmd, "@postal_code", a.PostalCode);
                AddParam(cmd, "@country", a.Country);
                AddParam(cmd, "@address", a.Address);
                AddParam(cmd, "@education", a.Education);
                cmd.ExecuteNonQuery();
            }

            // Shared bookmarks always ride in Data.Bookmarks (loaded by
            // ReadGlobal even for locked accounts), so rewriting the table
            // here is safe and keeps deletions persisted.
            var generalFolderIds = new HashSet<string>(StringComparer.Ordinal);
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_bookmark_folders;";
                del.ExecuteNonQuery();
            }
            int generalFolderOrder = 0;
            foreach (var f in Data.BookmarkFolders.Where(f => f.AccountId == GeneralBookmarksAccountId))
            {
                if (!string.IsNullOrWhiteSpace(f.Id)) generalFolderIds.Add(f.Id);
            }
            var insertedGeneralFolderIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in Data.BookmarkFolders.Where(f => f.AccountId == GeneralBookmarksAccountId))
            {
                if (string.IsNullOrWhiteSpace(f.Id) || !insertedGeneralFolderIds.Add(f.Id)) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO global_bookmark_folders(id, sort_order, parent_id, name) " +
                    "VALUES(@id, @ord, @parent, @name);";
                AddParam(cmd, "@id", f.Id);
                AddParam(cmd, "@ord", generalFolderOrder++);
                AddParam(cmd, "@parent", generalFolderIds.Contains(f.ParentId ?? "") ? f.ParentId ?? "" : "");
                AddParam(cmd, "@name", f.Name);
                cmd.ExecuteNonQuery();
            }
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_bookmarks;";
                del.ExecuteNonQuery();
            }
            // One entry per (folder, URL): Chrome allows the same URL in
            // different folders, so folder-less duplicates collapse but
            // cross-folder ones are kept.
            var seenGeneral = new HashSet<string>(StringComparer.Ordinal);
            int generalOrder = 0;
            foreach (var b in Data.Bookmarks.Where(b => b.AccountId == GeneralBookmarksAccountId))
            {
                string folderId = generalFolderIds.Contains(b.FolderId ?? "") ? b.FolderId! : "";
                if (string.IsNullOrWhiteSpace(b.Url) || !seenGeneral.Add(folderId + "\u001f" + b.Url)) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO global_bookmarks(id, sort_order, title, url, folder_id) " +
                    "VALUES(@id, @ord, @title, @url, @folder);";
                AddParam(cmd, "@id", string.IsNullOrWhiteSpace(b.Id) ? NewId() : b.Id);
                AddParam(cmd, "@ord", generalOrder++);
                AddParam(cmd, "@title", string.IsNullOrWhiteSpace(b.Title) ? b.Url : b.Title);
                AddParam(cmd, "@url", b.Url);
                AddParam(cmd, "@folder", folderId);
                cmd.ExecuteNonQuery();
            }

            // Social sites ride in Data.SocialSites like shared bookmarks
            // (loaded by ReadGlobal for every account, locked or not), so
            // rewriting the table here persists renames and deletions.
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_social_sites;";
                del.ExecuteNonQuery();
            }
            int socialOrder = 0;
            var seenSocial = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in Data.SocialSites)
            {
                if (string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Url) ||
                    !seenSocial.Add(s.Id)) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO global_social_sites(id, sort_order, label, url, color, icon, icon_foreground) " +
                    "VALUES(@id, @ord, @label, @url, @color, @icon, @fg);";
                AddParam(cmd, "@id", s.Id);
                AddParam(cmd, "@ord", socialOrder++);
                AddParam(cmd, "@label", string.IsNullOrWhiteSpace(s.Label) ? s.Url : s.Label);
                AddParam(cmd, "@url", s.Url);
                AddParam(cmd, "@color", string.IsNullOrWhiteSpace(s.Color) ? "#5B3DF5" : s.Color);
                AddParam(cmd, "@icon", string.IsNullOrWhiteSpace(s.Icon) ? "Web" : s.Icon);
                AddParam(cmd, "@fg", s.IconForeground);
                cmd.ExecuteNonQuery();
            }

            // AI sites ride in Data.AiSites the same way (table
            // global_ai_sites), so rewriting it here persists edits
            // (rename / URL / color / icon) and deletions.
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_ai_sites;";
                del.ExecuteNonQuery();
            }
            int aiOrder = 0;
            var seenAi = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in Data.AiSites)
            {
                if (string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Url) ||
                    !seenAi.Add(s.Id)) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO global_ai_sites(id, sort_order, label, url, color, icon, icon_foreground) " +
                    "VALUES(@id, @ord, @label, @url, @color, @icon, @fg);";
                AddParam(cmd, "@id", s.Id);
                AddParam(cmd, "@ord", aiOrder++);
                AddParam(cmd, "@label", string.IsNullOrWhiteSpace(s.Label) ? s.Url : s.Label);
                AddParam(cmd, "@url", s.Url);
                AddParam(cmd, "@color", string.IsNullOrWhiteSpace(s.Color) ? "#5B3DF5" : s.Color);
                AddParam(cmd, "@icon", string.IsNullOrWhiteSpace(s.Icon) ? "Web" : s.Icon);
                AddParam(cmd, "@fg", s.IconForeground);
                cmd.ExecuteNonQuery();
            }

            // Back-end / developer / design sites ride in
            // Data.BackendSites / Data.DeveloperSites /
            // Data.DesignSites the same way (tables
            // global_backend_sites / global_developer_sites /
            // global_design_sites), so rewriting them here persists
            // edits and deletions.
            foreach (var (table, sites) in new (string, List<CatalogSiteEntry>)[]
            {
                ("global_backend_sites", Data.BackendSites),
                ("global_developer_sites", Data.DeveloperSites),
                ("global_design_sites", Data.DesignSites),
                ("global_jobs_sites", Data.JobsSites),
            })
            {
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = $"DELETE FROM {table};";
                    del.ExecuteNonQuery();
                }
                int order = 0;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var s in sites)
                {
                    if (string.IsNullOrWhiteSpace(s.Id) || string.IsNullOrWhiteSpace(s.Url) ||
                        !seen.Add(s.Id)) continue;
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        $"INSERT INTO {table}(id, sort_order, label, url, color, icon, icon_foreground) " +
                        "VALUES(@id, @ord, @label, @url, @color, @icon, @fg);";
                    AddParam(cmd, "@id", s.Id);
                    AddParam(cmd, "@ord", order++);
                    AddParam(cmd, "@label", string.IsNullOrWhiteSpace(s.Label) ? s.Url : s.Label);
                    AddParam(cmd, "@url", s.Url);
                    AddParam(cmd, "@color", string.IsNullOrWhiteSpace(s.Color) ? "#5B3DF5" : s.Color);
                    AddParam(cmd, "@icon", string.IsNullOrWhiteSpace(s.Icon) ? "Web" : s.Icon);
                    AddParam(cmd, "@fg", s.IconForeground);
                    cmd.ExecuteNonQuery();
                }
            }

            // Custom sidebar buttons ride in Data.SidebarButtons the same
            // way (table global_sidebar_buttons), and the hidden built-in
            // sidebar buttons in Data.HiddenSidebarButtons (one
            // visible=0 row per hidden built-in id in
            // global_sidebar_builtins), so the sidebar page's edits
            // (add / edit / remove / reorder / show-hide) persist.
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_sidebar_buttons;";
                del.ExecuteNonQuery();
            }
            int sidebarOrder = 0;
            var seenSidebar = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in Data.SidebarButtons.OrderBy(b => b.SortOrder).ThenBy(b => b.Id, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(b.Id) || string.IsNullOrWhiteSpace(b.Target) ||
                    !seenSidebar.Add(b.Id)) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO global_sidebar_buttons(id, sort_order, label, action_kind, target, icon_mode, icon, color, icon_image, visible) " +
                    "VALUES(@id, @ord, @label, @kind, @target, @mode, @icon, @color, @img, @vis);";
                AddParam(cmd, "@id", b.Id);
                AddParam(cmd, "@ord", sidebarOrder++);
                AddParam(cmd, "@label", string.IsNullOrWhiteSpace(b.Label) ? b.Target : b.Label);
                AddParam(cmd, "@kind", string.IsNullOrWhiteSpace(b.ActionKind) ? "web" : b.ActionKind);
                AddParam(cmd, "@target", b.Target);
                AddParam(cmd, "@mode", string.IsNullOrWhiteSpace(b.IconMode) ? "auto" : b.IconMode);
                AddParam(cmd, "@icon", string.IsNullOrWhiteSpace(b.Icon) ? "Web" : b.Icon);
                AddParam(cmd, "@color", string.IsNullOrWhiteSpace(b.Color) ? "#5B3DF5" : b.Color);
                AddParam(cmd, "@img", b.IconImageBase64);
                AddParam(cmd, "@vis", b.Visible ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_sidebar_builtins;";
                del.ExecuteNonQuery();
            }
            var seenHidden = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in Data.HiddenSidebarButtons)
            {
                if (string.IsNullOrWhiteSpace(id) || !seenHidden.Add(id)) continue;
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    "INSERT INTO global_sidebar_builtins(id, visible) VALUES(@id, 0);";
                AddParam(cmd, "@id", id);
                cmd.ExecuteNonQuery();
            }

            // Manually added projects under sidebar buttons / site cards
            // (table global_owner_projects) ride in Data.EntityProjects
            // the same way. Rows whose owner no longer exists (the
            // button/site was removed on its management page) are
            // pruned here so every deletion path cleans them up.
            {
                var validOwners = new HashSet<string>(StringComparer.Ordinal);
                foreach (var s in Data.SocialSites) validOwners.Add("social\0" + s.Id);
                foreach (var s in Data.AiSites) validOwners.Add("ai\0" + s.Id);
                foreach (var s in Data.BackendSites) validOwners.Add("backend\0" + s.Id);
                foreach (var s in Data.DeveloperSites) validOwners.Add("developer\0" + s.Id);
                foreach (var s in Data.DesignSites) validOwners.Add("design\0" + s.Id);
                foreach (var s in Data.JobsSites) validOwners.Add("jobs\0" + s.Id);
                foreach (var b in Data.SidebarButtons) validOwners.Add("sidebar\0" + b.Id);
                Data.EntityProjects.RemoveAll(p =>
                    string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.Url) ||
                    !validOwners.Contains(p.OwnerKind + "\0" + p.OwnerId));
            }
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM global_owner_projects;";
                del.ExecuteNonQuery();
            }
            {
                int projectOrder = 0;
                var seenProjects = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in Data.EntityProjects
                             .OrderBy(p => p.OwnerKind, StringComparer.Ordinal)
                             .ThenBy(p => p.OwnerId, StringComparer.Ordinal)
                             .ThenBy(p => p.SortOrder).ThenBy(p => p.Label, StringComparer.OrdinalIgnoreCase))
                {
                    if (!seenProjects.Add(p.Id)) continue;
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO global_owner_projects(id, owner_kind, owner_id, sort_order, label, url) " +
                        "VALUES(@id, @kind, @owner, @ord, @label, @url);";
                    AddParam(cmd, "@id", p.Id);
                    AddParam(cmd, "@kind", p.OwnerKind);
                    AddParam(cmd, "@owner", p.OwnerId);
                    AddParam(cmd, "@ord", projectOrder++);
                    AddParam(cmd, "@label", string.IsNullOrWhiteSpace(p.Label) ? p.Url : p.Label);
                    AddParam(cmd, "@url", p.Url);
                    cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }

        foreach (string id in existingIds.Where(id => !currentIds.Contains(id)).ToList())
        {
            CloseSession(id);
            DeleteVaultFiles(id);
            _pendingPasswords.Remove(id);
            _protectedVaultPasswords.Remove(id);
        }

        foreach (var account in Data.Accounts.ToList())
            SyncAccountVault(account, rebuild);
    }

    private void SyncAccountVault(Account account, bool rebuild)
    {
        string path = VaultPathForAccount(account.Id);

        if (rebuild && File.Exists(path))
        {
            CloseSession(account.Id);
            DeleteVaultFiles(account.Id);
        }

        if (!_sessions.ContainsKey(account.Id))
        {
            if (File.Exists(path))
            {
                // Locked and never unlocked this session: leave its stored
                // data completely untouched (memory holds no rows for it).
                if (EncryptedSqliteVault.IsLocked(path)) return;
                OpenVaultSession(account.Id, null, replaceData: false);
            }
            else
            {
                CreateVaultSession(account);
            }
        }

        var session = _sessions[account.Id];
        session.Vault.Header.Id = account.Id;
        session.Vault.Header.Name = Truncate(account.Name, 255);
        Schema.StoreAccountData(session.Conn, account.Id, Data);
        Schema.RefreshPublicCounts(session.Conn, session.Vault.Header);
        byte[] payload = SqliteMemoryImage.Serialize(session.Conn);
        try { session.Vault.Commit(payload, session.Vault.Header); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private void CreateVaultSession(Account account)
    {
        string path = VaultPathForAccount(account.Id);
        string? password = _pendingPasswords.TryGetValue(account.Id, out var p) ? p : null;
        var header = new VaultHeader { Id = account.Id, Name = Truncate(account.Name, 255) };
        try
        {
            using var conn = Schema.CreateEmptyDatabase();
            Schema.StoreAccountData(conn, account.Id, Data);
            Schema.RefreshPublicCounts(conn, header);
            byte[] payload = SqliteMemoryImage.Serialize(conn);
            try
            {
                var created = EncryptedSqliteVault.Create(path, header, password, payload);
                created.Dispose(); // reopened below as the session instance
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }
        catch
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            throw;
        }
        _pendingPasswords.Remove(account.Id);
        OpenVaultSession(account.Id, password, replaceData: false);
    }

    private void OpenVaultSession(string accountId, string? password, bool replaceData)
    {
        string path = VaultPathForAccount(accountId);
        var vault = EncryptedSqliteVault.Open(path, password);
        SqliteConnection? conn = null;
        bool transferred = false;
        try
        {
            byte[] payload = vault.ReadDb();
            try { conn = SqliteMemoryImage.OpenFromBytes(payload); }
            finally { CryptographicOperations.ZeroMemory(payload); }

            int version;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA user_version;";
                version = Convert.ToInt32(cmd.ExecuteScalar());
            }
            if (version < Schema.CurrentVersion)
            {
                using var tx = conn.BeginTransaction();
                Schema.Migrate(conn, version);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"PRAGMA user_version = {Schema.CurrentVersion};";
                cmd.ExecuteNonQuery();
                tx.Commit();
            }
            if (!SqliteMemoryImage.HasTables(conn, Schema.RequiredTables))
                throw new InvalidDataException("Account vault is missing required tables.");

            if (replaceData) Schema.LoadAccountData(conn, accountId, Data);

            CloseSession(accountId);
            _sessions[accountId] = new VaultSession { Vault = vault, Conn = conn, Password = password };
            transferred = true;
            RememberUnlockedVaultPassword(accountId, password, vault.Locked);
        }
        catch
        {
            if (!transferred)
            {
                conn?.Dispose();
                vault.Dispose();
            }
            throw;
        }
    }

    private void CloseSession(string accountId)
    {
        LockWKeepass(accountId);
        if (_sessions.TryGetValue(accountId, out var session))
        {
            _sessions.Remove(accountId);
            session.Conn.Dispose();   // frees the deserialize buffer; DB leaves memory
            session.Vault.Dispose();  // zeroes the master key copy
        }
    }

    private void CloseAllSessions()
    {
        foreach (string id in _sessions.Keys.ToList()) CloseSession(id);
    }

    private static void DeleteVaultFiles(string accountId)
    {
        try
        {
            string path = VaultPathForAccount(accountId);
            if (File.Exists(path)) File.Delete(path);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Vault delete failed {ex.GetType().Name}");
        }
    }

    /* ------------------------------------------------------------ global.db */

    private static SqliteConnection OpenGlobalConnection()
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = GlobalDbFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true,
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        return conn;
    }

    private static void EnsureGlobalSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS meta(
                key TEXT PRIMARY KEY,
                value TEXT
            );
            CREATE TABLE IF NOT EXISTS accounts_registry(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                name TEXT NOT NULL,
                email TEXT NOT NULL,
                provider TEXT NOT NULL,
                color TEXT NOT NULL,
                emoji TEXT,
                notes TEXT,
                last_opened TEXT,
                webview_profile_name TEXT NOT NULL,
                profile_image TEXT,
                full_name TEXT,
                phone1 TEXT,
                phone2 TEXT,
                street TEXT,
                city TEXT,
                region TEXT,
                postal_code TEXT,
                country TEXT,
                address TEXT,
                education TEXT
            );
            CREATE TABLE IF NOT EXISTS settings(
                id INTEGER PRIMARY KEY CHECK(id=1),
                download_folder TEXT NOT NULL,
                search_engine TEXT NOT NULL,
                theme TEXT NOT NULL,
                startup_behavior TEXT NOT NULL,
                suspend_after_minutes INTEGER NOT NULL,
                hide_google_rail INTEGER NOT NULL DEFAULT 1,
                language TEXT NOT NULL DEFAULT 'ar',
                ask_translate_pages INTEGER NOT NULL DEFAULT 1,
                install_show_in_apps INTEGER NOT NULL DEFAULT 1,
                install_create_shortcut INTEGER NOT NULL DEFAULT 1,
                startup_page_url TEXT NOT NULL DEFAULT '',
                launch_at_startup INTEGER NOT NULL DEFAULT 0,
                spell_check_enabled INTEGER NOT NULL DEFAULT 1,
                default_zoom_percent INTEGER NOT NULL DEFAULT 100,
                font_size_percent INTEGER NOT NULL DEFAULT 100,
                show_gemini INTEGER NOT NULL DEFAULT 1,
                show_chatgpt INTEGER NOT NULL DEFAULT 1,
                translate_target_language TEXT NOT NULL DEFAULT '',
                translate_auto_languages TEXT NOT NULL DEFAULT '',
                translate_never_languages TEXT NOT NULL DEFAULT '',
                preferred_languages TEXT NOT NULL DEFAULT '',
                startup_open_last_account INTEGER NOT NULL DEFAULT 1,
                show_translate_prompt_automatically INTEGER NOT NULL DEFAULT 1,
                show_screenshot_preview INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS permissions(
                profile_name TEXT NOT NULL,
                origin TEXT NOT NULL,
                kind TEXT NOT NULL,
                decision TEXT NOT NULL,
                PRIMARY KEY(profile_name, origin, kind)
            );
            CREATE TABLE IF NOT EXISTS vault_auto_unlock(
                account_id TEXT PRIMARY KEY,
                protected_password BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS global_bookmarks(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                title TEXT NOT NULL,
                url TEXT NOT NULL,
                folder_id TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS global_bookmark_folders(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                parent_id TEXT NOT NULL,
                name TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS global_social_sites(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL,
                color TEXT NOT NULL,
                icon TEXT NOT NULL,
                icon_foreground TEXT
            );
            CREATE TABLE IF NOT EXISTS global_ai_sites(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL,
                color TEXT NOT NULL,
                icon TEXT NOT NULL,
                icon_foreground TEXT
            );
            CREATE TABLE IF NOT EXISTS global_backend_sites(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL,
                color TEXT NOT NULL,
                icon TEXT NOT NULL,
                icon_foreground TEXT
            );
            CREATE TABLE IF NOT EXISTS global_developer_sites(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL,
                color TEXT NOT NULL,
                icon TEXT NOT NULL,
                icon_foreground TEXT
            );
            CREATE TABLE IF NOT EXISTS global_design_sites(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL,
                color TEXT NOT NULL,
                icon TEXT NOT NULL,
                icon_foreground TEXT
            );
            CREATE TABLE IF NOT EXISTS global_jobs_sites(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL,
                color TEXT NOT NULL,
                icon TEXT NOT NULL,
                icon_foreground TEXT
            );
            CREATE TABLE IF NOT EXISTS global_sidebar_buttons(
                id TEXT PRIMARY KEY,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                action_kind TEXT NOT NULL,
                target TEXT NOT NULL,
                icon_mode TEXT NOT NULL,
                icon TEXT NOT NULL,
                color TEXT NOT NULL,
                icon_image TEXT,
                visible INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS global_sidebar_builtins(
                id TEXT PRIMARY KEY,
                visible INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS global_owner_projects(
                id TEXT PRIMARY KEY,
                owner_kind TEXT NOT NULL,
                owner_id TEXT NOT NULL,
                sort_order INTEGER NOT NULL,
                label TEXT NOT NULL,
                url TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS app_window_states(
                app_id TEXT PRIMARY KEY,
                x INTEGER NOT NULL,
                y INTEGER NOT NULL,
                width INTEGER NOT NULL,
                height INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS downloads(
                id TEXT PRIMARY KEY,
                file_name TEXT NOT NULL,
                url TEXT NOT NULL,
                result_path TEXT NOT NULL,
                state TEXT NOT NULL,
                bytes_received INTEGER NOT NULL DEFAULT 0,
                total_bytes INTEGER,
                source TEXT NOT NULL DEFAULT 'engine',
                error TEXT,
                created_at TEXT NOT NULL,
                scan_status TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS malicious_hosts(
                host TEXT PRIMARY KEY,
                source TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS browser_extensions(
                key TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                version TEXT NOT NULL,
                manifest_version INTEGER NOT NULL DEFAULT 3,
                scope TEXT NOT NULL,
                profile_name TEXT NOT NULL DEFAULT '',
                folder_name TEXT NOT NULL,
                desired_enabled INTEGER NOT NULL DEFAULT 1,
                source_id TEXT NOT NULL DEFAULT '',
                warnings TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS browser_extension_profiles(
                extension_key TEXT NOT NULL,
                profile_name TEXT NOT NULL,
                resolved_id TEXT NOT NULL,
                PRIMARY KEY(extension_key, profile_name)
            );
            """;
        cmd.ExecuteNonQuery();

        // v1 databases have no folder_id column and a URL-only unique
        // index; upgrade in place (idempotent, checked on every call).
        bool hasFolderId = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(global_bookmarks);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "folder_id", StringComparison.OrdinalIgnoreCase))
                    hasFolderId = true;
            }
        }
        if (!hasFolderId)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText =
                "ALTER TABLE global_bookmarks ADD COLUMN folder_id TEXT NOT NULL DEFAULT '';";
            alter.ExecuteNonQuery();
        }

        // Accounts added profile pictures later: same in-place upgrade.
        bool hasProfileImage = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(accounts_registry);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "profile_image", StringComparison.OrdinalIgnoreCase))
                    hasProfileImage = true;
            }
        }
        if (!hasProfileImage)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText =
                "ALTER TABLE accounts_registry ADD COLUMN profile_image TEXT;";
            alter.ExecuteNonQuery();
        }

        // Application-profile (autofill) fields added after profile_image:
        // same in-place upgrade, one ALTER per missing column.
        var accountColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(accounts_registry);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read()) accountColumns.Add(reader.GetString(1));
        }
        foreach (string column in new[]
                 {
                     "full_name", "phone1", "phone2", "street", "city",
                     "region", "postal_code", "country", "address", "education",
                 })
        {
            if (accountColumns.Contains(column)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE accounts_registry ADD COLUMN {column} TEXT;";
            alter.ExecuteNonQuery();
        }

        // Settings added after v1: hide_google_rail (GoogleRailGuard toggle).
        bool hasHideGoogleRail = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(settings);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "hide_google_rail", StringComparison.OrdinalIgnoreCase))
                    hasHideGoogleRail = true;
            }
        }
        if (!hasHideGoogleRail)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText =
                "ALTER TABLE settings ADD COLUMN hide_google_rail INTEGER NOT NULL DEFAULT 1;";
            alter.ExecuteNonQuery();
        }

        // Downloads gained an antivirus scan status after v1.
        bool hasScanStatus = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(downloads);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "scan_status", StringComparison.OrdinalIgnoreCase))
                    hasScanStatus = true;
            }
        }
        if (!hasScanStatus)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText =
                "ALTER TABLE downloads ADD COLUMN scan_status TEXT NOT NULL DEFAULT '';";
            alter.ExecuteNonQuery();
        }

        // Settings added after v1: display language (ar|en) and the
        // "ask before translating pages" toggle.
        var settingsColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(settings);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read()) settingsColumns.Add(reader.GetString(1));
        }
        if (!settingsColumns.Contains("language"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE settings ADD COLUMN language TEXT NOT NULL DEFAULT 'ar';";
            alter.ExecuteNonQuery();
        }
        if (!settingsColumns.Contains("ask_translate_pages"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE settings ADD COLUMN ask_translate_pages INTEGER NOT NULL DEFAULT 1;";
            alter.ExecuteNonQuery();
        }
        // Install-as-app defaults added later: show installed apps in the
        // in-browser Apps page, and create a Windows shortcut on install.
        if (!settingsColumns.Contains("install_show_in_apps"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE settings ADD COLUMN install_show_in_apps INTEGER NOT NULL DEFAULT 1;";
            alter.ExecuteNonQuery();
        }
        if (!settingsColumns.Contains("install_create_shortcut"))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE settings ADD COLUMN install_create_shortcut INTEGER NOT NULL DEFAULT 1;";
            alter.ExecuteNonQuery();
        }
        // Startup / languages / display options added later (same
        // add-if-missing pattern as the columns above).
        foreach (var (column, ddl) in new[]
        {
            ("startup_page_url", "TEXT NOT NULL DEFAULT ''"),
            ("launch_at_startup", "INTEGER NOT NULL DEFAULT 0"),
            ("spell_check_enabled", "INTEGER NOT NULL DEFAULT 1"),
            ("default_zoom_percent", "INTEGER NOT NULL DEFAULT 100"),
            ("font_size_percent", "INTEGER NOT NULL DEFAULT 100"),
            ("show_gemini", "INTEGER NOT NULL DEFAULT 1"),
            ("show_chatgpt", "INTEGER NOT NULL DEFAULT 1"),
            ("translate_target_language", "TEXT NOT NULL DEFAULT ''"),
            ("translate_auto_languages", "TEXT NOT NULL DEFAULT ''"),
            ("translate_never_languages", "TEXT NOT NULL DEFAULT ''"),
            ("preferred_languages", "TEXT NOT NULL DEFAULT ''"),
            ("startup_open_last_account", "INTEGER NOT NULL DEFAULT 1"),
            ("show_translate_prompt_automatically", "INTEGER NOT NULL DEFAULT 1"),
            ("show_screenshot_preview", "INTEGER NOT NULL DEFAULT 1"),
        })
        {
            if (settingsColumns.Contains(column)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE settings ADD COLUMN {column} {ddl};";
            alter.ExecuteNonQuery();
        }
        using (var idx = conn.CreateCommand())
        {
            idx.CommandText = """
                DROP INDEX IF EXISTS idx_global_bookmarks_url;
                CREATE UNIQUE INDEX IF NOT EXISTS idx_global_bookmarks_url_folder
                    ON global_bookmarks(url, folder_id);
                """;
            idx.ExecuteNonQuery();
        }
    }

    /* ------------------------------------------------------------ downloads
       Download history lives in global.db (table downloads), one row per
       started download, newest first. Progress ticks are NOT persisted
       (the in-memory record is authoritative while running); rows are
       written on enqueue and on every state change, so a row left
       "inProgress" by an app exit is reloaded as "paused" — its segment
       sidecars are gone with the session, and Resume restarts it from
       the stored URL. Cookies used for a handoff are session-only and
       are never written here. */

    public List<DownloadRecord> LoadDownloads()
    {
        var list = new List<DownloadRecord>();
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT id, file_name, url, result_path, state, bytes_received, total_bytes, source, error, created_at, scan_status " +
                "FROM downloads ORDER BY created_at DESC, id DESC;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long bytes = reader.GetInt64(5);
                long? total = reader.IsDBNull(6) ? null : reader.GetInt64(6);
                string state = reader.GetString(4);
                if (state == "inProgress") state = "paused";
                list.Add(new DownloadRecord
                {
                    Id = reader.GetString(0),
                    FileName = reader.GetString(1),
                    Url = reader.GetString(2),
                    ResultFilePath = reader.GetString(3),
                    State = state,
                    BytesReceived = bytes,
                    TotalBytes = total,
                    Progress = total is > 0 ? Math.Min(1.0, (double)bytes / total.Value) : null,
                    Source = reader.GetString(7),
                    Error = reader.IsDBNull(8) ? null : reader.GetString(8),
                    CreatedAt = reader.GetString(9),
                    ScanStatus = reader.FieldCount > 10 && !reader.IsDBNull(10) ? reader.GetString(10) : "",
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"LoadDownloads failed {ex.GetType().Name}");
        }
        return list;
    }

    public void SaveDownload(DownloadRecord rec)
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO downloads(id, file_name, url, result_path, state, bytes_received, total_bytes, source, error, created_at, scan_status)
                VALUES($id, $file_name, $url, $result_path, $state, $bytes_received, $total_bytes, $source, $error, $created_at, $scan_status)
                ON CONFLICT(id) DO UPDATE SET
                    file_name = excluded.file_name,
                    url = excluded.url,
                    result_path = excluded.result_path,
                    state = excluded.state,
                    bytes_received = excluded.bytes_received,
                    total_bytes = excluded.total_bytes,
                    source = excluded.source,
                    error = excluded.error,
                    created_at = excluded.created_at,
                    scan_status = excluded.scan_status;
                """;
            cmd.Parameters.AddWithValue("$id", rec.Id);
            cmd.Parameters.AddWithValue("$file_name", rec.FileName);
            cmd.Parameters.AddWithValue("$url", rec.Url ?? "");
            cmd.Parameters.AddWithValue("$result_path", rec.ResultFilePath ?? "");
            cmd.Parameters.AddWithValue("$state", rec.State);
            cmd.Parameters.AddWithValue("$bytes_received", rec.BytesReceived);
            cmd.Parameters.AddWithValue("$total_bytes", rec.TotalBytes is { } t ? (object)t : DBNull.Value);
            cmd.Parameters.AddWithValue("$source", rec.Source);
            cmd.Parameters.AddWithValue("$error", rec.Error is not null ? (object)rec.Error : DBNull.Value);
            cmd.Parameters.AddWithValue("$created_at", rec.CreatedAt);
            cmd.Parameters.AddWithValue("$scan_status", rec.ScanStatus ?? "");
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"SaveDownload failed {ex.GetType().Name}");
        }
    }

    public void DeleteDownload(string id)
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM downloads WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"DeleteDownload failed {ex.GetType().Name}");
        }
    }

    /* ------------------------------------------ app window states
       Each launched app window (social platforms and installed apps)
       remembers its own Normal-mode bounds in global.db, keyed by app
       id, written directly (no full Save) so a drag/resize never syncs
       every vault. Callers only persist Restored (Normal) geometry;
       SaveAppWindowState additionally refuses anything under 300px. */

    public Dictionary<string, (int X, int Y, int Width, int Height)> LoadAppWindowStates()
    {
        var states = new Dictionary<string, (int X, int Y, int Width, int Height)>(StringComparer.Ordinal);
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT app_id, x, y, width, height FROM app_window_states;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                states[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"LoadAppWindowStates failed {ex.GetType().Name}");
        }
        return states;
    }

    public void SaveAppWindowState(string appId, int x, int y, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(appId) || width < 300 || height < 300) return;
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_window_states(app_id, x, y, width, height)
                VALUES($app_id, $x, $y, $width, $height)
                ON CONFLICT(app_id) DO UPDATE SET
                    x = excluded.x,
                    y = excluded.y,
                    width = excluded.width,
                    height = excluded.height;
                """;
            cmd.Parameters.AddWithValue("$app_id", appId);
            cmd.Parameters.AddWithValue("$x", x);
            cmd.Parameters.AddWithValue("$y", y);
            cmd.Parameters.AddWithValue("$width", width);
            cmd.Parameters.AddWithValue("$height", height);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"SaveAppWindowState failed {ex.GetType().Name}");
        }
    }

    public void DeleteAppWindowState(string appId)
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM app_window_states WHERE app_id = $app_id;";
            cmd.Parameters.AddWithValue("$app_id", appId);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            AppLog.Write($"DeleteAppWindowState failed {ex.GetType().Name}");
        }
    }

    private void ReadGlobal()
    {
        using var conn = OpenGlobalConnection();
        EnsureGlobalSchema(conn);

        var accounts = new List<Account>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, name, email, provider, color, emoji, notes, last_opened, webview_profile_name, profile_image, full_name, phone1, phone2, street, city, region, postal_code, country, address, education " +
                "FROM accounts_registry ORDER BY sort_order, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                accounts.Add(new Account
                {
                    Id = reader.GetString(0),
                    Name = reader.GetString(1),
                    Email = reader.GetString(2),
                    Provider = reader.GetString(3),
                    Color = reader.GetString(4),
                    Emoji = reader.IsDBNull(5) ? null : reader.GetString(5),
                    Notes = reader.IsDBNull(6) ? null : reader.GetString(6),
                    LastOpened = reader.IsDBNull(7) ? null : reader.GetString(7),
                    WebViewProfileName = reader.GetString(8),
                    ProfileImageBase64 = reader.IsDBNull(9) ? null : reader.GetString(9),
                    FullName = reader.IsDBNull(10) ? null : reader.GetString(10),
                    Phone1 = reader.IsDBNull(11) ? null : reader.GetString(11),
                    Phone2 = reader.IsDBNull(12) ? null : reader.GetString(12),
                    Street = reader.IsDBNull(13) ? null : reader.GetString(13),
                    City = reader.IsDBNull(14) ? null : reader.GetString(14),
                    Region = reader.IsDBNull(15) ? null : reader.GetString(15),
                    PostalCode = reader.IsDBNull(16) ? null : reader.GetString(16),
                    Country = reader.IsDBNull(17) ? null : reader.GetString(17),
                    Address = reader.IsDBNull(18) ? null : reader.GetString(18),
                    Education = reader.IsDBNull(19) ? null : reader.GetString(19),
                });
            }
        }

        var settings = new SettingsInfo();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT download_folder, search_engine, theme, startup_behavior, suspend_after_minutes, hide_google_rail, language, ask_translate_pages, install_show_in_apps, install_create_shortcut, startup_page_url, launch_at_startup, spell_check_enabled, default_zoom_percent, font_size_percent, show_gemini, show_chatgpt, translate_target_language, translate_auto_languages, translate_never_languages, preferred_languages, startup_open_last_account, show_translate_prompt_automatically, show_screenshot_preview " +
                "FROM settings WHERE id=1;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                settings.DownloadFolder = reader.GetString(0);
                settings.SearchEngine = reader.GetString(1);
                settings.Theme = reader.GetString(2);
                settings.StartupBehavior = reader.GetString(3);
                settings.SuspendAfterMinutes = reader.GetInt32(4);
                settings.HideGoogleRail = reader.GetInt32(5) != 0;
                settings.Language = reader.GetString(6);
                settings.AskTranslatePages = reader.GetInt32(7) != 0;
                settings.InstallShowInApps = reader.GetInt32(8) != 0;
                settings.InstallCreateWindowsShortcut = reader.GetInt32(9) != 0;
                settings.StartupPageUrl = reader.GetString(10);
                settings.LaunchAtWindowsStartup = reader.GetInt32(11) != 0;
                settings.SpellCheckEnabled = reader.GetInt32(12) != 0;
                settings.DefaultZoomPercent = reader.GetInt32(13);
                settings.FontSizePercent = reader.GetInt32(14);
                settings.ShowGemini = reader.GetInt32(15) != 0;
                settings.ShowChatGpt = reader.GetInt32(16) != 0;
                settings.TranslateTargetLanguage = reader.GetString(17);
                settings.TranslateAutoLanguages = reader.GetString(18);
                settings.TranslateNeverLanguages = reader.GetString(19);
                settings.PreferredLanguages = reader.GetString(20);
                settings.StartupOpenLastAccount = reader.GetInt32(21) != 0;
                settings.ShowTranslatePromptAutomatically = reader.GetInt32(22) != 0;
                settings.ShowScreenshotPreview = reader.GetInt32(23) != 0;
                // Legacy rows stored "dashboard" for startup; it meant
                // reopening the active account, i.e. "continue" now.
                if (settings.StartupBehavior is not ("continue" or "newtab" or "specific"))
                    settings.StartupBehavior = "continue";
            }
        }

        var permissions = new Dictionary<string, string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT profile_name, origin, kind, decision FROM permissions;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string key = $"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetString(2)}";
                permissions[key] = reader.GetString(3);
            }
        }
        settings.Permissions = permissions;

        string? activeAccountId = null;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM meta WHERE key='active_account_id';";
            var v = cmd.ExecuteScalar();
            activeAccountId = v as string;
        }

        _protectedVaultPasswords.Clear();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT account_id, protected_password FROM vault_auto_unlock;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1) && reader.GetValue(1) is byte[] blob)
                    _protectedVaultPasswords[reader.GetString(0)] = blob;
            }
        }

        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT key, value FROM meta WHERE key IN " +
                "('window_x', 'window_y', 'window_width', 'window_height'," +
                "'switcher_width', 'switcher_height', 'switcher_offset_x', 'switcher_offset_y'," +
                "'account_form_width', 'account_form_height', 'account_form_offset_x', 'account_form_offset_y');";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                    meta[reader.GetString(0)] = reader.GetString(1);
            }
        }
        WindowBounds =
            meta.TryGetValue("window_x", out var wx) && int.TryParse(wx, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) &&
            meta.TryGetValue("window_y", out var wy) && int.TryParse(wy, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) &&
            meta.TryGetValue("window_width", out var ww) && int.TryParse(ww, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) &&
            meta.TryGetValue("window_height", out var wh) && int.TryParse(wh, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)
                ? (x, y, w, h)
                : null;

        SwitcherBounds =
            meta.TryGetValue("switcher_width", out var sww) && double.TryParse(sww, NumberStyles.Float, CultureInfo.InvariantCulture, out double sw) &&
            meta.TryGetValue("switcher_height", out var swh) && double.TryParse(swh, NumberStyles.Float, CultureInfo.InvariantCulture, out double sh) &&
            meta.TryGetValue("switcher_offset_x", out var sox) && double.TryParse(sox, NumberStyles.Float, CultureInfo.InvariantCulture, out double soxd) &&
            meta.TryGetValue("switcher_offset_y", out var soy) && double.TryParse(soy, NumberStyles.Float, CultureInfo.InvariantCulture, out double soyd)
                ? (sw, sh, soxd, soyd)
                : null;

        AccountFormBounds =
            meta.TryGetValue("account_form_width", out var afw) && double.TryParse(afw, NumberStyles.Float, CultureInfo.InvariantCulture, out double afwd) &&
            meta.TryGetValue("account_form_height", out var afh) && double.TryParse(afh, NumberStyles.Float, CultureInfo.InvariantCulture, out double afhd) &&
            meta.TryGetValue("account_form_offset_x", out var afox) && double.TryParse(afox, NumberStyles.Float, CultureInfo.InvariantCulture, out double afoxd) &&
            meta.TryGetValue("account_form_offset_y", out var afoy) && double.TryParse(afoy, NumberStyles.Float, CultureInfo.InvariantCulture, out double afoyd)
                ? (afwd, afhd, afoxd, afoyd)
                : null;

        var generalBookmarks = new List<BookmarkItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, title, url, folder_id FROM global_bookmarks ORDER BY sort_order, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                generalBookmarks.Add(new BookmarkItem
                {
                    Id = reader.GetString(0),
                    AccountId = GeneralBookmarksAccountId,
                    Title = reader.GetString(1),
                    Url = reader.GetString(2),
                    FolderId = reader.IsDBNull(3) ? "" : reader.GetString(3),
                });
            }
        }

        var generalFolders = new List<BookmarkFolder>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, parent_id, name FROM global_bookmark_folders ORDER BY sort_order, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                generalFolders.Add(new BookmarkFolder
                {
                    Id = reader.GetString(0),
                    AccountId = GeneralBookmarksAccountId,
                    ParentId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    Name = reader.GetString(2),
                });
            }
        }

        var generalSocialSites = new List<SocialSiteEntry>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, label, url, color, icon, icon_foreground FROM global_social_sites ORDER BY sort_order, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                generalSocialSites.Add(new SocialSiteEntry
                {
                    Id = reader.GetString(0),
                    Label = reader.GetString(1),
                    Url = reader.GetString(2),
                    Color = reader.GetString(3),
                    Icon = reader.GetString(4),
                    IconForeground = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }
        }

        var generalAiSites = new List<AiSiteEntry>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, label, url, color, icon, icon_foreground FROM global_ai_sites ORDER BY sort_order, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                generalAiSites.Add(new AiSiteEntry
                {
                    Id = reader.GetString(0),
                    Label = reader.GetString(1),
                    Url = reader.GetString(2),
                    Color = reader.GetString(3),
                    Icon = reader.GetString(4),
                    IconForeground = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }
        }

        var generalBackendSites = ReadCatalogSites(conn, "global_backend_sites");
        var generalDeveloperSites = ReadCatalogSites(conn, "global_developer_sites");
        var generalDesignSites = ReadCatalogSites(conn, "global_design_sites");
        var generalJobsSites = ReadCatalogSites(conn, "global_jobs_sites");

        var sidebarButtons = new List<SidebarButtonEntry>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, label, action_kind, target, icon_mode, icon, color, icon_image, visible, sort_order " +
                "FROM global_sidebar_buttons ORDER BY sort_order, id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                sidebarButtons.Add(new SidebarButtonEntry
                {
                    Id = reader.GetString(0),
                    Label = reader.GetString(1),
                    ActionKind = reader.GetString(2),
                    Target = reader.GetString(3),
                    IconMode = reader.GetString(4),
                    Icon = reader.GetString(5),
                    Color = reader.GetString(6),
                    IconImageBase64 = reader.IsDBNull(7) ? null : reader.GetString(7),
                    Visible = reader.GetInt32(8) != 0,
                    SortOrder = reader.GetInt32(9),
                });
            }
        }

        var hiddenSidebarButtons = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM global_sidebar_builtins WHERE visible=0 ORDER BY id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                hiddenSidebarButtons.Add(reader.GetString(0));
            }
        }

        var entityProjects = new List<EntityProjectEntry>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT id, owner_kind, owner_id, label, url, sort_order " +
                "FROM global_owner_projects ORDER BY owner_kind, owner_id, sort_order, label;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                entityProjects.Add(new EntityProjectEntry
                {
                    Id = reader.GetString(0),
                    OwnerKind = reader.GetString(1),
                    OwnerId = reader.GetString(2),
                    Label = reader.GetString(3),
                    Url = reader.GetString(4),
                    SortOrder = reader.GetInt32(5),
                });
            }
        }

        Data = new AppData
        {
            SchemaVersion = 1,
            Accounts = accounts,
            Bookmarks = generalBookmarks,
            BookmarkFolders = generalFolders,
            SidebarButtons = sidebarButtons,
            EntityProjects = entityProjects,
            HiddenSidebarButtons = hiddenSidebarButtons,
            SocialSites = generalSocialSites,
            AiSites = generalAiSites,
            BackendSites = generalBackendSites,
            DeveloperSites = generalDeveloperSites,
            DesignSites = generalDesignSites,
            JobsSites = generalJobsSites,
            ActiveAccountId = activeAccountId,
            Settings = settings,
        };
    }

    /* ------------------------------------------ social sites seed
       The well-known platforms are seeded into global.db on first use
       (meta flag), after which the rows belong to the user: anything
       may be renamed, removed or added in the management page, and an
       emptied table stays empty. Icon is a MaterialIconKind name; the
       last field overrides the white tile icon where needed. */

    private static readonly (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] DefaultSocialSites =
    {
        ("whatsapp", "WhatsApp", "https://web.whatsapp.com", "#25D366", "Whatsapp", null),
        ("facebook", "Facebook", "https://www.facebook.com", "#1877F2", "Facebook", null),
        ("tiktok", "TikTok", "https://www.tiktok.com", "#161823", "MusicNote", null),
        ("instagram", "Instagram", "https://www.instagram.com", "#E4405F", "Instagram", null),
        ("messenger", "Messenger", "https://www.messenger.com", "#0084FF", "FacebookMessenger", null),
        ("telegram", "Telegram", "https://web.telegram.org", "#229ED9", "Send", null),
        ("x", "X", "https://x.com", "#14171A", "Twitter", null),
        ("youtube", "YouTube", "https://www.youtube.com", "#FF0000", "Youtube", null),
        ("snapchat", "Snapchat", "https://web.snapchat.com", "#FFFC00", "Snapchat", "#17171C"),
        ("linkedin", "LinkedIn", "https://www.linkedin.com", "#0A66C2", "Linkedin", null),
        ("reddit", "Reddit", "https://www.reddit.com", "#FF4500", "Reddit", null),
        ("pinterest", "Pinterest", "https://www.pinterest.com", "#E60023", "Pinterest", null),
        ("twitch", "Twitch", "https://www.twitch.tv", "#9146FF", "Twitch", null),
        ("discord", "Discord", "https://discord.com/app", "#5865F2", "Forum", null),
        ("threads", "Threads", "https://www.threads.net", "#000000", "Chat", null),
        ("bluesky", "Bluesky", "https://bsky.app", "#0285FF", "ShareVariant", null),
        ("mastodon", "Mastodon", "https://mastodon.social", "#6364FF", "Mastodon", null),
    };

    private void SeedSocialSitesIfNeeded()
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", SocialSitesSeededMetaKey);
                if (cmd.ExecuteScalar() as string == "1") return;
            }
            if (Data.SocialSites.Count == 0)
            {
                foreach (var d in DefaultSocialSites)
                    Data.SocialSites.Add(new SocialSiteEntry
                    {
                        Id = d.Id, Label = d.Label, Url = d.Url,
                        Color = d.Color, Icon = d.Icon, IconForeground = d.IconFg,
                    });
            }
            using (var up = conn.CreateCommand())
            {
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", SocialSitesSeededMetaKey);
                up.ExecuteNonQuery();
            }
            Save();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Social sites seed failed {ex.GetType().Name}");
        }
    }

    /* ------------------------------------------ AI sites seed
       The well-known AI services are seeded into global.db on first
       use (meta flag), Gemini and ChatGPT first, after which the
       rows belong to the user: anything may be renamed, edited,
       removed or added in the management page, and an emptied table
       stays empty. Icon names the service's original brand asset
       (Assets/AiIcons/<id>.png, shipped with the app); user-added
       rows store a MaterialIconKind name instead. The last field
       overrides the white glyph-tile icon where needed. */

    private static readonly (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] DefaultAiSites =
    {
        ("gemini", "Gemini", "https://gemini.google.com", "#4796E3", "gemini.png", null),
        ("chatgpt", "ChatGPT", "https://chatgpt.com", "#10A37F", "chatgpt.png", null),
        ("claude", "Claude", "https://claude.ai", "#D97757", "claude.png", null),
        ("copilot", "Copilot", "https://copilot.microsoft.com", "#2564CF", "copilot.png", null),
        ("deepseek", "DeepSeek", "https://chat.deepseek.com", "#4D6BFE", "deepseek.png", null),
        ("grok", "Grok", "https://grok.com", "#14171A", "grok.png", null),
        ("perplexity", "Perplexity", "https://www.perplexity.ai", "#20808D", "perplexity.png", null),
        ("meta-ai", "Meta AI", "https://www.meta.ai", "#0064D1", "meta-ai.png", null),
        ("lechat", "Le Chat", "https://chat.mistral.ai", "#FF7000", "lechat.png", null),
        ("poe", "Poe", "https://poe.com", "#5B5BD6", "poe.png", null),
        ("qwen", "Qwen", "https://chat.qwen.ai", "#615CED", "qwen.png", null),
        ("kimi", "Kimi", "https://www.kimi.com", "#16191D", "kimi.png", null),
        ("huggingchat", "HuggingChat", "https://huggingface.co/chat", "#FFD21E", "huggingchat.png", "#17171C"),
        ("you", "You.com", "https://you.com", "#2C5CC5", "you.png", null),
    };

    private void SeedAiSitesIfNeeded()
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            bool MetaIsSet(string key)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", key);
                return cmd.ExecuteScalar() as string == "1";
            }
            bool seeded = MetaIsSet(AiSitesSeededMetaKey);
            bool iconsMigrated = MetaIsSet(AiIconsPngMetaKey);
            if (seeded && iconsMigrated) return;
            if (!seeded && Data.AiSites.Count == 0)
            {
                foreach (var d in DefaultAiSites)
                    Data.AiSites.Add(new AiSiteEntry
                    {
                        Id = d.Id, Label = d.Label, Url = d.Url,
                        Color = d.Color, Icon = d.Icon, IconForeground = d.IconFg,
                    });
            }
            // One-time migration: point the seeded rows at their
            // original brand-icon assets instead of the generic
            // Material glyphs they were first seeded with. Rows the
            // user added keep their chosen glyph icon.
            bool iconsChanged = false;
            foreach (var d in DefaultAiSites)
            {
                var row = Data.AiSites.FirstOrDefault(s => s.Id == d.Id);
                if (row is null) continue;
                string icon = d.Id + ".png";
                if (!string.Equals(row.Icon, icon, StringComparison.Ordinal))
                {
                    row.Icon = icon;
                    row.IconForeground = d.IconFg;
                    iconsChanged = true;
                }
            }
            void SetMeta(string key)
            {
                using var up = conn.CreateCommand();
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", key);
                up.ExecuteNonQuery();
            }
            if (!seeded) SetMeta(AiSitesSeededMetaKey);
            if (!iconsMigrated) SetMeta(AiIconsPngMetaKey);
            if (!seeded || iconsChanged || !iconsMigrated) Save();
        }
        catch (Exception ex)
        {
            AppLog.Write($"AI sites seed failed {ex.GetType().Name}");
        }
    }

    /* ------------------------------------------ back-end / developer
       sites seed. The well-known services are seeded into global.db
       on first use (meta flag; Turso, Supabase, Firebase and Vercel
       first in the back-end panel, GitHub first in the developer
       panel), after which the rows belong to the user: anything may
       be renamed, edited, removed or added in the management pages,
       and an emptied table stays empty. Back-end Icon names the
       site's brand asset; developer Icon is a MaterialIconKind
       name. The last field overrides the white tile icon where
       needed. The lists live in the database, never in code at
       runtime — these defaults only seed a fresh database once. */

    // Icon is the site's original brand asset
    // (Assets/BackendIcons/<id>.png, shipped with the app) for the
    // back-end seeds; the developer seeds below keep their
    // MaterialIconKind names.
    private static readonly (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] DefaultBackendSites =
    {
        ("turso", "Turso", "https://app.turso.tech", "#00C389", "turso.png", null),
        ("supabase", "Supabase", "https://supabase.com/dashboard", "#3ECF8E", "supabase.png", null),
        ("firebase", "Firebase", "https://console.firebase.google.com", "#FFCA28", "firebase.png", "#17171C"),
        ("vercel", "Vercel", "https://vercel.com/dashboard", "#000000", "vercel.png", null),
        ("planetscale", "PlanetScale", "https://app.planetscale.com", "#1F2937", "planetscale.png", null),
        ("neon", "Neon", "https://console.neon.tech", "#00D084", "neon.png", null),
        ("mongodb-atlas", "MongoDB Atlas", "https://cloud.mongodb.com", "#47A248", "mongodb-atlas.png", null),
        ("appwrite", "Appwrite", "https://cloud.appwrite.io", "#FD366E", "appwrite.png", null),
        ("render", "Render", "https://dashboard.render.com", "#25D0A4", "render.png", null),
        ("railway", "Railway", "https://railway.com/dashboard", "#6425C9", "railway.png", null),
        ("fly-io", "Fly.io", "https://fly.io/apps", "#9866F8", "fly-io.png", null),
        ("heroku", "Heroku", "https://dashboard.heroku.com", "#430098", "heroku.png", null),
        ("aws", "AWS Console", "https://console.aws.amazon.com", "#FF9900", "aws.png", null),
        ("azure", "Azure Portal", "https://portal.azure.com", "#0078D4", "azure.png", null),
        ("google-cloud", "Google Cloud", "https://console.cloud.google.com", "#4285F4", "google-cloud.png", null),
        ("cloudflare", "Cloudflare", "https://dash.cloudflare.com", "#F48120", "cloudflare.png", null),
        ("digitalocean", "DigitalOcean", "https://cloud.digitalocean.com", "#0069FF", "digitalocean.png", null),
    };

    private static readonly (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] DefaultDeveloperSites =
    {
        ("github", "GitHub", "https://github.com", "#181717", "Github", null),
        ("gitlab", "GitLab", "https://gitlab.com", "#FC6D26", "Gitlab", null),
        ("stackoverflow", "Stack Overflow", "https://stackoverflow.com", "#F58025", "StackOverflow", null),
        ("mdn", "MDN Web Docs", "https://developer.mozilla.org", "#1B1B1B", "LanguageHtml5", null),
        ("npm", "npm", "https://www.npmjs.com", "#CB3837", "Npm", null),
        ("docker-hub", "Docker Hub", "https://hub.docker.com", "#2496ED", "Docker", null),
        ("codepen", "CodePen", "https://codepen.io", "#000000", "CodeTags", null),
        ("codesandbox", "CodeSandbox", "https://codesandbox.io", "#040404", "CodeBraces", null),
        ("jsfiddle", "JSFiddle", "https://jsfiddle.net", "#2E9BD6", "Xml", null),
        ("replit", "Replit", "https://replit.com", "#F26207", "CodeArray", null),
        ("w3schools", "W3Schools", "https://www.w3schools.com", "#04AA6D", "Web", null),
        ("caniuse", "Can I Use", "https://caniuse.com", "#E85D00", "Search", null),
        ("postman", "Postman", "https://web.postman.co", "#FF6C37", "Send", null),
        ("figma", "Figma", "https://www.figma.com", "#F24E1E", "Palette", null),
        ("devto", "DEV Community", "https://dev.to", "#0A0A0A", "Forum", null),
        ("hacker-news", "Hacker News", "https://news.ycombinator.com", "#FF6600", "Chat", null),
        ("roadmap", "roadmap.sh", "https://roadmap.sh", "#8B5CF6", "SourceBranch", null),
    };

    // First-run seed only: the panel and the management page read
    // global_design_sites from global.db, never this list, so the
    // seeded rows can be renamed, edited, removed or extended there
    // (and an emptied table stays empty). Icon names the site's
    // original brand asset (Assets/DesignIcons/<id>.png, shipped with
    // the app); user-added rows store a MaterialIconKind name instead.
    private static readonly (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] DefaultDesignSites =
    {
        ("figma", "Figma", "https://www.figma.com", "#F24E1E", "figma.png", null),
        ("canva", "Canva", "https://www.canva.com", "#00C4CC", "canva.png", null),
        ("adobe-express", "Adobe Express", "https://www.adobe.com/express/", "#ED1C24", "adobe-express.png", null),
        ("framer", "Framer", "https://www.framer.com/", "#0055FF", "framer.png", null),
        ("webflow", "Webflow", "https://webflow.com/", "#146EF5", "webflow.png", null),
        ("photopea", "Photopea", "https://www.photopea.com/", "#0177C8", "photopea.png", null),
        ("pixlr", "Pixlr", "https://pixlr.com/", "#0EA5E9", "pixlr.png", null),
        ("photoshop", "Photoshop", "https://www.photoshop.com/", "#31A8FF", "photoshop.png", "#17171C"),
        ("remove-bg", "remove.bg", "https://www.remove.bg/", "#6C47FF", "remove-bg.png", null),
        ("dribbble", "Dribbble", "https://dribbble.com/", "#EA4C89", "dribbble.png", null),
        ("behance", "Behance", "https://www.behance.net/", "#1769FF", "behance.png", null),
        ("unsplash", "Unsplash", "https://unsplash.com/", "#000000", "unsplash.png", null),
        ("pexels", "Pexels", "https://www.pexels.com/", "#05A081", "pexels.png", null),
        ("coolors", "Coolors", "https://coolors.co/", "#FF6B6B", "coolors.png", "#17171C"),
        ("google-fonts", "Google Fonts", "https://fonts.google.com/", "#4285F4", "google-fonts.png", null),
        ("miro", "Miro", "https://miro.com/", "#4262FF", "miro.png", null),
        ("excalidraw", "Excalidraw", "https://excalidraw.com/", "#6965DB", "excalidraw.png", null),
        ("capcut", "CapCut", "https://www.capcut.com/", "#000000", "capcut.png", null),
    };

    // Job sites seed (popular boards worldwide and across Saudi
    // Arabia / the UAE / the Gulf): LinkedIn and Indeed first, then
    // the regional boards (Bayt, Naukrigulf, GulfTalent, Jadarat for
    // Saudi, Tanqeeb, Foundit Gulf, Glassdoor, Akhtaboot, Dubizzle
    // Jobs and the UAE government job-search guide). Seeded into
    // global.db once like the other catalogs, then owned by the user.
    // Icon names the site's original brand asset
    // (Assets/JobIcons/<id>.png, shipped with the app); user-added rows
    // store a MaterialIconKind name instead.
    private static readonly (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] DefaultJobsSites =
    {
        ("linkedin", "LinkedIn", "https://www.linkedin.com/jobs/", "#0A66C2", "linkedin.png", null),
        ("indeed-saudi", "Indeed Saudi", "https://sa.indeed.com/", "#2164F3", "indeed-saudi.png", null),
        ("bayt", "Bayt.com", "https://www.bayt.com/", "#0090D4", "bayt.png", null),
        ("naukrigulf", "Naukrigulf", "https://www.naukrigulf.com/", "#019529", "naukrigulf.png", null),
        ("gulftalent", "GulfTalent", "https://www.gulftalent.com/", "#004B8D", "gulftalent.png", null),
        ("jadarat", "Jadarat", "https://jadarat.sa/", "#006C35", "jadarat.png", null),
        ("tanqeeb", "Tanqeeb", "https://www.tanqeeb.com/en", "#0000FF", "tanqeeb.png", null),
        ("foundit-gulf", "Foundit Gulf", "https://www.founditgulf.com/", "#6C2BD9", "foundit-gulf.png", null),
        ("glassdoor", "Glassdoor", "https://www.glassdoor.com/", "#0D9D58", "glassdoor.png", null),
        ("akhtaboot", "Akhtaboot", "https://www.akhtaboot.com/en/the-middle-east/jobs", "#00579F", "akhtaboot.png", null),
        ("dubizzle-jobs", "Dubizzle Jobs", "https://dubizzle.com/jobs", "#E4012F", "dubizzle-jobs.png", null),
        ("uae-gov-jobs", "UAE Government Jobs", "https://u.ae/en/information-and-services/jobs/searching-for-a-job", "#00732F", "uae-gov-jobs.png", null),
    };

    // Table names here and in ReadCatalogSites are internal literals
    // only (never user input), like the global_* tables above.
    private static List<CatalogSiteEntry> ReadCatalogSites(SqliteConnection conn, string table)
    {
        var sites = new List<CatalogSiteEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT id, label, url, color, icon, icon_foreground FROM {table} ORDER BY sort_order, id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            sites.Add(new CatalogSiteEntry
            {
                Id = reader.GetString(0),
                Label = reader.GetString(1),
                Url = reader.GetString(2),
                Color = reader.GetString(3),
                Icon = reader.GetString(4),
                IconForeground = reader.IsDBNull(5) ? null : reader.GetString(5),
            });
        }
        return sites;
    }

    private void SeedBackendSitesIfNeeded()
    {
        SeedCatalogSitesIfNeeded(BackendSitesSeededMetaKey, DefaultBackendSites, Data.BackendSites, "Back-end sites");
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            bool MetaIsSet(string key)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", key);
                return cmd.ExecuteScalar() as string == "1";
            }
            if (MetaIsSet(BackendIconsPngMetaKey)) return;
            // One-time migration: point the seeded rows at their
            // original brand-icon assets instead of the generic
            // Material glyphs they were first seeded with. Rows the
            // user added keep their chosen glyph icon, and sites the
            // user removed stay removed.
            bool iconsChanged = false;
            foreach (var d in DefaultBackendSites)
            {
                var row = Data.BackendSites.FirstOrDefault(s => s.Id == d.Id);
                if (row is null) continue;
                string icon = d.Id + ".png";
                if (!string.Equals(row.Icon, icon, StringComparison.Ordinal))
                {
                    row.Icon = icon;
                    row.IconForeground = d.IconFg;
                    iconsChanged = true;
                }
            }
            using (var up = conn.CreateCommand())
            {
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", BackendIconsPngMetaKey);
                up.ExecuteNonQuery();
            }
            if (iconsChanged) Save();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Back-end sites icons migration failed {ex.GetType().Name}");
        }
    }

    private void SeedDeveloperSitesIfNeeded() =>
        SeedCatalogSitesIfNeeded(DeveloperSitesSeededMetaKey, DefaultDeveloperSites, Data.DeveloperSites, "Developer sites");

    private void SeedJobsSitesIfNeeded()
    {
        SeedCatalogSitesIfNeeded(JobsSitesSeededMetaKey, DefaultJobsSites, Data.JobsSites, "Job sites");
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            bool MetaIsSet(string key)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", key);
                return cmd.ExecuteScalar() as string == "1";
            }
            if (!MetaIsSet(JobsIconsPngMetaKey))
            {
            // One-time migration: point the seeded rows at their
            // original brand-icon assets instead of the generic
            // Material glyphs they were first seeded with. Rows the
            // user added keep their chosen glyph icon, and sites the
            // user removed stay removed.
            bool iconsChanged = false;
            foreach (var d in DefaultJobsSites)
            {
                var row = Data.JobsSites.FirstOrDefault(s => s.Id == d.Id);
                if (row is null) continue;
                string icon = d.Id + ".png";
                if (!string.Equals(row.Icon, icon, StringComparison.Ordinal))
                {
                    row.Icon = icon;
                    row.IconForeground = d.IconFg;
                    iconsChanged = true;
                }
            }
            using (var up = conn.CreateCommand())
            {
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", JobsIconsPngMetaKey);
                up.ExecuteNonQuery();
            }
            if (iconsChanged) Save();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Job sites icons migration failed {ex.GetType().Name}");
        }
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            bool MetaIsSet(string key)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", key);
                return cmd.ExecuteScalar() as string == "1";
            }
            if (!MetaIsSet(JobsColorsMetaKey))
            {
            // One-time correction of the two seed colors that were
            // guessed orange (the app-window header is tinted by
            // this color). Only rows still carrying the guessed
            // value are corrected, so a color the user changed in
            // the management page is kept.
            var corrections = new (string Id, string OldColor, string NewColor)[]
            {
                ("naukrigulf", "#E86A17", "#019529"),
                ("tanqeeb", "#F26522", "#0000FF"),
            };
            bool colorsChanged = false;
            foreach (var (id, oldColor, newColor) in corrections)
            {
                var row = Data.JobsSites.FirstOrDefault(s => s.Id == id);
                if (row is null) continue;
                if (string.Equals(row.Color, oldColor, StringComparison.OrdinalIgnoreCase))
                {
                    row.Color = newColor;
                    colorsChanged = true;
                }
            }
            using (var up = conn.CreateCommand())
            {
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", JobsColorsMetaKey);
                up.ExecuteNonQuery();
            }
            if (colorsChanged) Save();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Job sites colors migration failed {ex.GetType().Name}");
        }
    }

    private void SeedDesignSitesIfNeeded()
    {
        SeedCatalogSitesIfNeeded(DesignSitesSeededMetaKey, DefaultDesignSites, Data.DesignSites, "Design sites");
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            bool MetaIsSet(string key)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", key);
                return cmd.ExecuteScalar() as string == "1";
            }
            if (MetaIsSet(DesignIconsPngMetaKey)) return;
            // One-time migration: point the seeded rows at their
            // original brand-icon assets instead of the generic
            // Material glyphs they were first seeded with. Rows the
            // user added keep their chosen glyph icon, and sites the
            // user removed stay removed.
            bool iconsChanged = false;
            foreach (var d in DefaultDesignSites)
            {
                var row = Data.DesignSites.FirstOrDefault(s => s.Id == d.Id);
                if (row is null) continue;
                string icon = d.Id + ".png";
                if (!string.Equals(row.Icon, icon, StringComparison.Ordinal))
                {
                    row.Icon = icon;
                    row.IconForeground = d.IconFg;
                    iconsChanged = true;
                }
            }
            using (var up = conn.CreateCommand())
            {
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", DesignIconsPngMetaKey);
                up.ExecuteNonQuery();
            }
            if (iconsChanged) Save();
        }
        catch (Exception ex)
        {
            AppLog.Write($"Design sites icons migration failed {ex.GetType().Name}");
        }
    }

    private void SeedCatalogSitesIfNeeded(
        string metaKey,
        (string Id, string Label, string Url, string Color, string Icon, string? IconFg)[] defaults,
        List<CatalogSiteEntry> target,
        string logLabel)
    {
        try
        {
            using var conn = OpenGlobalConnection();
            EnsureGlobalSchema(conn);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", metaKey);
                if (cmd.ExecuteScalar() as string == "1") return;
            }
            if (target.Count == 0)
            {
                foreach (var d in defaults)
                    target.Add(new CatalogSiteEntry
                    {
                        Id = d.Id, Label = d.Label, Url = d.Url,
                        Color = d.Color, Icon = d.Icon, IconForeground = d.IconFg,
                    });
            }
            using (var up = conn.CreateCommand())
            {
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", metaKey);
                up.ExecuteNonQuery();
            }
            Save();
        }
        catch (Exception ex)
        {
            AppLog.Write($"{logLabel} seed failed {ex.GetType().Name}");
        }
    }

    /* ------------------------------------------ bookmark folders + import */

    public sealed record BookmarkImportResult(int Added, int FoldersAssigned, int FoldersCreated);

    // Display path ("A/B/C") of a folder by id, "" for the root. Resolved
    // against the in-memory aggregate (ids are unique across scopes).
    public string BookmarkFolderPath(string? folderId)
    {
        if (string.IsNullOrEmpty(folderId)) return "";
        var byId = new Dictionary<string, BookmarkFolder>(StringComparer.Ordinal);
        foreach (var f in Data.BookmarkFolders)
            if (!string.IsNullOrEmpty(f.Id)) byId.TryAdd(f.Id, f);
        var names = new List<string>();
        string current = folderId;
        for (int i = 0; i < 32 && byId.TryGetValue(current, out var folder); i++)
        {
            names.Add(folder.Name);
            current = folder.ParentId ?? "";
        }
        names.Reverse();
        return string.Join("/", names);
    }

    // Finds or creates the folder chain named by a "/"-separated path
    // ("A/B") inside one scope and returns the leaf folder id ("" = root).
    public string EnsureBookmarkFolderPath(string accountId, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        if (trimmed.Equals("(root)", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals(BrowserUI.Common.Localizer.T("(root)"), StringComparison.OrdinalIgnoreCase)) return "";
        string parentId = "";
        foreach (string segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var existing = Data.BookmarkFolders.FirstOrDefault(f =>
                f.AccountId == accountId &&
                string.Equals(f.ParentId ?? "", parentId, StringComparison.Ordinal) &&
                string.Equals(f.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new BookmarkFolder
                {
                    Id = NewId(),
                    AccountId = accountId,
                    ParentId = parentId,
                    Name = segment,
                };
                Data.BookmarkFolders.Add(existing);
            }
            parentId = existing.Id;
        }
        return parentId;
    }

    private sealed class BookmarkImportPlan
    {
        public List<BookmarkFolder> NewFolders { get; } = new();
        public List<BookmarkItem> NewBookmarks { get; } = new();
        public List<(BookmarkItem Bookmark, string FolderId)> FolderAssignments { get; } = new();
    }

    // Plans an import into one scope without mutating Data: missing folder
    // chains become NewFolders, existing bookmarks keep their title but
    // adopt the imported folder, and genuinely new (folder, URL) pairs
    // become NewBookmarks when insertNew is set.
    private BookmarkImportPlan PlanBookmarkImport(
        IReadOnlyList<BookmarksHtmlImporter.ImportedBookmark> parsed,
        IReadOnlyList<IReadOnlyList<string>> folderPaths,
        string accountId, bool insertNew)
    {
        var plan = new BookmarkImportPlan();
        var folders = Data.BookmarkFolders.Where(f => f.AccountId == accountId).ToList();
        string ResolveFolder(IReadOnlyList<string> path)
        {
            string parentId = "";
            foreach (string segment in path)
            {
                var existing = folders.FirstOrDefault(f =>
                    string.Equals(f.ParentId ?? "", parentId, StringComparison.Ordinal) &&
                    string.Equals(f.Name, segment, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    existing = new BookmarkFolder
                    {
                        Id = NewId(),
                        AccountId = accountId,
                        ParentId = parentId,
                        Name = segment,
                    };
                    folders.Add(existing);
                    plan.NewFolders.Add(existing);
                }
                parentId = existing.Id;
            }
            return parentId;
        }

        // Empty folders first (they have no bookmark to carry their path).
        foreach (var folderPath in folderPaths)
            ResolveFolder(folderPath);

        var existingBookmarks = Data.Bookmarks.Where(b => b.AccountId == accountId).ToList();
        var knownKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in existingBookmarks)
            knownKeys.Add((b.FolderId ?? "") + "\u001f" + b.Url);
        var assignedIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in parsed)
        {
            string folderId = ResolveFolder(item.FolderPath);
            string key = folderId + "\u001f" + item.Url;
            if (knownKeys.Contains(key)) continue;

            var candidate = existingBookmarks.FirstOrDefault(b =>
                b.Url == item.Url && !assignedIds.Contains(b.Id));
            if (candidate is not null)
            {
                plan.FolderAssignments.Add((candidate, folderId));
                assignedIds.Add(candidate.Id);
                knownKeys.Add(key);
                continue;
            }
            if (!insertNew) continue;

            plan.NewBookmarks.Add(new BookmarkItem
            {
                Id = NewId(),
                AccountId = accountId,
                Title = item.Title,
                Url = item.Url,
                FolderId = folderId,
            });
            knownKeys.Add(key);
        }
        return plan;
    }

    private void ApplyBookmarkImportPlan(BookmarkImportPlan plan)
    {
        Data.BookmarkFolders.AddRange(plan.NewFolders);
        foreach (var (bookmark, folderId) in plan.FolderAssignments)
            bookmark.FolderId = folderId;
        Data.Bookmarks.AddRange(plan.NewBookmarks);
    }

    // Imports a Chrome/Firefox HTML bookmark export into one scope
    // (an account id, or GeneralBookmarksAccountId for shared). Mutates
    // Data only — the caller saves.
    public BookmarkImportResult ImportBookmarks(string html, string accountId)
    {
        var parsed = BookmarksHtmlImporter.Parse(html);
        if (parsed.Count == 0 && BookmarksHtmlImporter.ParseFolders(html).Count == 0)
            return new BookmarkImportResult(0, 0, 0);
        var plan = PlanBookmarkImport(parsed, BookmarksHtmlImporter.ParseFolders(html), accountId, insertNew: true);
        ApplyBookmarkImportPlan(plan);
        return new BookmarkImportResult(
            plan.NewBookmarks.Count, plan.FolderAssignments.Count, plan.NewFolders.Count);
    }

    // One-time import of the exported bookmarks file into the shared
    // global tables (general bookmarks, not any account's: per-account
    // customization comes later). The v2 meta marker keeps deleted shared
    // bookmarks from being resurrected on the next launch; when the seed
    // file is not next to the app there is simply nothing to import yet
    // and the markers stay unset. A database the flat v1 import already
    // ran on gets the upgrade pass only (folders assigned, nothing new).
    private void ImportGeneralBookmarksIfNeeded()
    {
        try
        {
            string? seedFile = BookmarksHtmlImporter.FindSeedFile();
            if (seedFile is null) return;

            string seedText = File.ReadAllText(seedFile);
            var parsed = BookmarksHtmlImporter.Parse(seedText);
            if (parsed.Count == 0) return;

            BookmarkImportPlan? plan = null;
            using (var conn = OpenGlobalConnection())
            {
                EnsureGlobalSchema(conn);
                string? GetMeta(string key)
                {
                    using var check = conn.CreateCommand();
                    check.CommandText = "SELECT value FROM meta WHERE key=@k;";
                    AddParam(check, "@k", key);
                    return check.ExecuteScalar() as string;
                }
                if (GetMeta(GeneralBookmarksImportedV2MetaKey) == "1") return;
                bool upgradeOnly = GetMeta(GeneralBookmarksImportedMetaKey) == "1";

                plan = PlanBookmarkImport(parsed, BookmarksHtmlImporter.ParseFolders(seedText),
                    GeneralBookmarksAccountId, insertNew: !upgradeOnly);

                int baseFolderOrder = Data.BookmarkFolders.Count(f => f.AccountId == GeneralBookmarksAccountId);
                int baseOrder = Data.Bookmarks.Count(b => b.AccountId == GeneralBookmarksAccountId);
                using var tx = conn.BeginTransaction();
                for (int i = 0; i < plan.NewFolders.Count; i++)
                {
                    var f = plan.NewFolders[i];
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO global_bookmark_folders(id, sort_order, parent_id, name) " +
                        "VALUES(@id, @ord, @parent, @name);";
                    AddParam(cmd, "@id", f.Id);
                    AddParam(cmd, "@ord", baseFolderOrder + i);
                    AddParam(cmd, "@parent", f.ParentId ?? "");
                    AddParam(cmd, "@name", f.Name);
                    cmd.ExecuteNonQuery();
                }
                for (int i = 0; i < plan.NewBookmarks.Count; i++)
                {
                    var b = plan.NewBookmarks[i];
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO global_bookmarks(id, sort_order, title, url, folder_id) " +
                        "VALUES(@id, @ord, @title, @url, @folder);";
                    AddParam(cmd, "@id", b.Id);
                    AddParam(cmd, "@ord", baseOrder + i);
                    AddParam(cmd, "@title", b.Title);
                    AddParam(cmd, "@url", b.Url);
                    AddParam(cmd, "@folder", b.FolderId ?? "");
                    cmd.ExecuteNonQuery();
                }
                foreach (var (bookmark, folderId) in plan.FolderAssignments)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "UPDATE global_bookmarks SET folder_id=@folder WHERE id=@id;";
                    AddParam(cmd, "@folder", folderId);
                    AddParam(cmd, "@id", bookmark.Id);
                    cmd.ExecuteNonQuery();
                }
                foreach (string key in new[] { GeneralBookmarksImportedMetaKey, GeneralBookmarksImportedV2MetaKey })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                        "ON CONFLICT(key) DO UPDATE SET value='1';";
                    AddParam(cmd, "@k", key);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }

            if (plan is null) return;
            ApplyBookmarkImportPlan(plan);
            AppLog.Write(
                $"Shared bookmarks import: {plan.NewBookmarks.Count} added, " +
                $"{plan.FolderAssignments.Count} filed into folders, {plan.NewFolders.Count} folders created");
        }
        catch (Exception ex)
        {
            AppLog.Write($"Shared bookmarks import failed {ex.GetType().Name}");
        }
    }

    private void OpenPlainVaults()
    {
        foreach (var account in Data.Accounts.ToList())
        {
            string path = VaultPathForAccount(account.Id);
            if (!File.Exists(path)) continue;
            try
            {
                if (EncryptedSqliteVault.IsLocked(path)) continue; // unlocked on demand
                OpenVaultSession(account.Id, null, replaceData: true);
            }
            catch (Exception ex)
            {
                AppLog.Write($"Vault open failed {ex.GetType().Name}");
            }
        }
    }

    /* ------------------------------------------------------- legacy migration */

    private void MigrateLegacyJson()
    {
        var loaded = JsonSerializer.Deserialize<AppData>(File.ReadAllText(DataFile));
        if (loaded is null) throw new InvalidDataException("Legacy app.json is empty.");
        Data = loaded;
        EnsureNotNull(Data);
        SaveCore(); // creates global.db + one plain vault per account
        try
        {
            File.Move(DataFile, DataFile + ".bak", overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Archive legacy app.json failed {ex.GetType().Name}");
        }
    }

    /* ------------------------------------------------------------------ misc */

    private void RunSelfTestOnce()
    {
        if (_selfTestDone) return;
        _selfTestDone = true;
        try { SqliteMemoryImage.SelfTestSerializeRoundtrip(); }
        catch (Exception ex)
        {
            AppLog.Write($"SQLite serialize self-test {ex.GetType().Name}");
        }
    }

    private static void EnsureNotNull(AppData data)
    {
        if (data.Accounts is null) data.Accounts = new List<Account>();
        if (data.Apps is null) data.Apps = new List<AppEntry>();
        if (data.Bookmarks is null) data.Bookmarks = new List<BookmarkItem>();
        if (data.BookmarkFolders is null) data.BookmarkFolders = new List<BookmarkFolder>();
        if (data.Recent is null) data.Recent = new List<RecentItem>();
        if (data.SessionTabs is null) data.SessionTabs = new List<SessionTabRow>();
        if (data.SidebarButtons is null) data.SidebarButtons = new List<SidebarButtonEntry>();
        if (data.EntityProjects is null) data.EntityProjects = new List<EntityProjectEntry>();
        if (data.HiddenSidebarButtons is null) data.HiddenSidebarButtons = new List<string>();
        if (data.SocialSites is null) data.SocialSites = new List<SocialSiteEntry>();
        if (data.AiSites is null) data.AiSites = new List<AiSiteEntry>();
        if (data.BackendSites is null) data.BackendSites = new List<CatalogSiteEntry>();
        if (data.DeveloperSites is null) data.DeveloperSites = new List<CatalogSiteEntry>();
        if (data.DesignSites is null) data.DesignSites = new List<CatalogSiteEntry>();
        if (data.JobsSites is null) data.JobsSites = new List<CatalogSiteEntry>();
        if (data.Settings is null) data.Settings = new SettingsInfo();
        if (data.Settings.Permissions is null) data.Settings.Permissions = new Dictionary<string, string>();
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static void AddParam(SqliteCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    // Fresh database: no accounts at all. The accounts page then shows
    // only the "Add account" card until the user creates a real account.
    private static AppData SeedEmpty() => new() { Settings = new SettingsInfo() };

    // The demo accounts older builds seeded on first launch. Kept only
    // so RemoveDemoAccountsIfNeeded can recognize (and drop) untouched
    // copies in databases created before the seed was removed.
    private static readonly (string Id, string Name, string Email)[] DemoAccounts =
    {
        ("a1", "Personal", "personal@example.com"),
        ("a2", "Client Atlas", "dev@atlas.example"),
        ("a3", "Side Projects", "side@example.com"),
        ("a4", "Studio", "studio@example.com"),
        ("a5", "Archive", "old@example.com"),
    };

    // One-time cleanup: remove untouched demo seed accounts from
    // databases created by older builds. "Untouched" means the seed's
    // id, name and e-mail are unchanged, no picture/emoji/notes were
    // added, and the vault is not password-locked (a locked vault's
    // contents cannot be checked here, so it is always kept). A removed
    // account takes its apps, bookmarks, folders, history and session
    // tabs with it, and Save() deletes its registry row and vault file.
    // The meta flag is set only after the removal, and the check is
    // idempotent: a crash in between simply reruns it next launch with
    // nothing left to remove.
    private void RemoveDemoAccountsIfNeeded()
    {
        try
        {
            using (var conn = OpenGlobalConnection())
            {
                EnsureGlobalSchema(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key=@k;";
                AddParam(cmd, "@k", DemoAccountsRemovedMetaKey);
                if (cmd.ExecuteScalar() as string == "1") return;
            }

            var demoIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var demoProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var account in Data.Accounts.ToList())
            {
                bool untouched = DemoAccounts.Any(d =>
                    string.Equals(account.Id, d.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(account.Name, d.Name, StringComparison.Ordinal) &&
                    string.Equals(account.Email, d.Email, StringComparison.OrdinalIgnoreCase));
                if (!untouched) continue;
                if (!string.IsNullOrWhiteSpace(account.ProfileImageBase64) ||
                    !string.IsNullOrWhiteSpace(account.Emoji) ||
                    !string.IsNullOrWhiteSpace(account.Notes)) continue;
                string vaultPath = VaultPathForAccount(account.Id);
                if (File.Exists(vaultPath) && EncryptedSqliteVault.IsLocked(vaultPath)) continue;
                demoIds.Add(account.Id);
                if (!string.IsNullOrWhiteSpace(account.WebViewProfileName))
                    demoProfiles.Add(account.WebViewProfileName);
            }

            if (demoIds.Count > 0)
            {
                foreach (string id in demoIds)
                {
                    Data.Accounts.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
                    Data.Apps.RemoveAll(a => string.Equals(a.AccountId, id, StringComparison.OrdinalIgnoreCase));
                    Data.Bookmarks.RemoveAll(b => string.Equals(b.AccountId, id, StringComparison.OrdinalIgnoreCase));
                    Data.BookmarkFolders.RemoveAll(f => string.Equals(f.AccountId, id, StringComparison.OrdinalIgnoreCase));
                    Data.Recent.RemoveAll(r => string.Equals(r.AccountId, id, StringComparison.OrdinalIgnoreCase));
                    Data.SessionTabs.RemoveAll(r => string.Equals(r.AccountId, id, StringComparison.OrdinalIgnoreCase));
                }
                if (Data.ActiveAccountId is not null && demoIds.Contains(Data.ActiveAccountId))
                    Data.ActiveAccountId = null;
                foreach (string key in Data.Settings.Permissions.Keys.ToList())
                {
                    if (demoProfiles.Contains(key.Split('|')[0]))
                        Data.Settings.Permissions.Remove(key);
                }
                Save();
            }

            using (var conn = OpenGlobalConnection())
            {
                EnsureGlobalSchema(conn);
                using var up = conn.CreateCommand();
                up.CommandText =
                    "INSERT INTO meta(key, value) VALUES(@k, '1') " +
                    "ON CONFLICT(key) DO UPDATE SET value='1';";
                AddParam(up, "@k", DemoAccountsRemovedMetaKey);
                up.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Demo accounts cleanup failed {ex.GetType().Name}");
        }
    }
}
