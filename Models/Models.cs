namespace BrowserUI.Models;

// Mirrors react/core/model.ts (Account, AppEntry, TabInfo, SettingsInfo...).
// In-memory aggregate only: persistence lives in SQLite — accounts/settings/
// permissions in global.db, per-account rows (apps, bookmarks, recent, tabs)
// in each account's encrypted vault (see Services/AppStore.cs).

public sealed class Account
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Color { get; set; } = "#5B3DF5";
    // Optional profile picture (image bytes as Base64, like
    // AppEntry.FaviconBase64); shown instead of the initials avatar.
    public string? ProfileImageBase64 { get; set; }
    public string? Emoji { get; set; }
    public string? Notes { get; set; }
    public string? LastOpened { get; set; }
    // WebView2 profile folder name (p_<guid-N>), fixed at creation time.
    public string WebViewProfileName { get; set; } = "";
    // Application-profile details (job/application form autofill, manual
    // via the ⋮ menu for now): personal + address fields the user saves
    // once on this account and fills into web forms on demand. Email and
    // Name above are reused as-is; FullName falls back to Name when blank.
    public string? FullName { get; set; }
    public string? Phone1 { get; set; }
    public string? Phone2 { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Address { get; set; }
    public string? Education { get; set; }
}

public sealed class AppEntry
{
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Service { get; set; } = "other"; // cloudflare|supabase|vercel|firebase|gemini|github|other
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string? FaviconBase64 { get; set; } // PNG bytes, captured from tab favicon
    public string? Notes { get; set; }
    public bool Pinned { get; set; }
    // false = installed as a Windows shortcut only: hidden from the
    // in-browser Apps lists (apps page, home tiles, palette, omnibox
    // suggestions), but the row stays in the account vault so the
    // shortcut (--app=<id>) can resolve its URL, favicon and the
    // owning account's WebView2 profile.
    public bool ShowInApps { get; set; } = true;
    // App-settings dialog (Chrome PWA style): launch this app as its
    // own window (true, default) or in a browser tab (false).
    public bool OpenAsWindow { get; set; } = true;
    // App-settings dialog: supported links (new-window requests from
    // the page) open inside this app window (true, default) or in a
    // browser tab (false).
    public bool OpenLinksInApp { get; set; } = true;
}

public sealed class BookmarkItem
{
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string FolderId { get; set; } = ""; // "" = root (no folder)
}

// One node of a bookmark folder tree. AccountId is the owning account, or
// AppStore.GeneralBookmarksAccountId for shared folders; ParentId "" = root.
public sealed class BookmarkFolder
{
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string ParentId { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class RecentItem
{
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string When { get; set; } = "Today";
    // Visit instant (ISO 8601, UTC) for the Chrome-style date grouping,
    // time-of-day and clear-by-range on the history page; "" on rows
    // recorded before it existed (they fall back to When + list order).
    public string VisitedAtUtc { get; set; } = "";
}

public sealed class SettingsInfo
{
    public string DownloadFolder { get; set; } = ""; // blank = system Downloads
    public string SearchEngine { get; set; } = "google"; // google|bing|duckduckgo|brave (ServiceCatalog.SearchEngines)
    public string Theme { get; set; } = "light"; // light|dark
    // Stored for compatibility only: startup reopens the account
    // active at close when StartupOpenLastAccount is true (see
    // MainWindow); ExitToAccountsSelection clears it.
    // On startup: "continue" (restore last session's tabs; legacy
    // "dashboard" also means continue), "newtab" (fresh home tab only),
    // or "specific" (open StartupPageUrl). Applied only by the initial
    // RunStartupScreen launch, never on manual account switching.
    public string StartupBehavior { get; set; } = "continue";
    public string StartupPageUrl { get; set; } = ""; // used when StartupBehavior == "specific"
    // Account opened on launch: true (default) reopens the account
    // active at close automatically; false shows the accounts page
    // every launch so the user picks an account first (the On-startup
    // StartupBehavior above still applies to the picked account).
    public bool StartupOpenLastAccount { get; set; } = true;
    public bool LaunchAtWindowsStartup { get; set; }
    public int SuspendAfterMinutes { get; set; } // stored; enforcement deferred in v1
    // Hides Google's own left navigation rail on google.* search pages so it
    // does not duplicate the app sidebar (Services/GoogleRailGuard.cs).
    public bool HideGoogleRail { get; set; } = true;
    // AI chat panels (Gemini/ChatGPT): send the current page's context
    // automatically when the panel opens or the page navigates.
    // Off = context goes only via the panels' manual attach button.
    public bool AiAutoSendContext { get; set; } = true;
    // AI chat screenshot buttons (Gemini/ChatGPT): show a preview
    // modal after picking a region (Confirm / new screenshot /
    // Cancel). Off = the preview's "don't show again" choice:
    // captures go straight to the composer.
    public bool ShowScreenshotPreview { get; set; } = true;
    // Remembered permission decisions: "profile|origin|kind" -> "allow"|"deny".
    public Dictionary<string, string> Permissions { get; set; } = new();
    // UI display language: "ar" (Arabic, RTL) or "en" (English, LTR).
    public string Language { get; set; } = "ar";
    // Offer to translate each loaded web page to Arabic (in-page prompt).
    public bool AskTranslatePages { get; set; } = true;
    // Show the "Translate this page?" popover automatically when a page
    // in another language opens (the offer branch of
    // MaybeOfferOrAutoTranslateAsync). Off only suppresses that automatic
    // popover: manual translation from the toolbar stays available, and
    // the auto-translate language list above still translates silently.
    public bool ShowTranslatePromptAutomatically { get; set; } = true;
    // Install-as-app defaults (the install form's two checkboxes start
    // here; each install can still override them): show newly installed
    // apps on the in-browser Apps page, and create a Windows shortcut
    // (Desktop + Start menu) for them.
    public bool InstallShowInApps { get; set; } = true;
    public bool InstallCreateWindowsShortcut { get; set; } = true;
    // Address-bar buttons for the Gemini / ChatGPT chat panels.
    public bool ShowGemini { get; set; } = true;
    public bool ShowChatGpt { get; set; } = true;
    // WebView2 spellcheck (CoreWebView2Settings.IsSpellCheckEnabled).
    public bool SpellCheckEnabled { get; set; } = true;
    // Default page zoom (%) seeded into every new web tab (the ⋮ menu
    // zoom still adjusts the current tab on top of it), and the font
    // size preset (%) applied as an extra multiplier on top of zoom.
    public int DefaultZoomPercent { get; set; } = 100;
    public int FontSizePercent { get; set; } = 100;
    // Translation defaults: target language code ("" = follow the UI
    // language), page languages auto-translated without asking and page
    // languages never offered, both stored as comma-joined codes.
    public string TranslateTargetLanguage { get; set; } = "";
    public string TranslateAutoLanguages { get; set; } = "";
    public string TranslateNeverLanguages { get; set; } = "";
    // "Websites in your languages": ordered comma-joined codes sent as
    // Accept-Language ("" = UI language first).
    public string PreferredLanguages { get; set; } = "";
}

// One persisted tab row (session restore; WebView2 created lazily on activation).
public sealed class SessionTabRow
{
    public string AccountId { get; set; } = "";
    public string Kind { get; set; } = "web"; // web|internal
    public string Url { get; set; } = ""; // web URL or app://home|history|bookmarks|settings|apps|downloads|tabs
    public string Title { get; set; } = "";
    public bool Active { get; set; }
}

// One social media site in the general database (global.db, table
// global_social_sites): shared by every account, and fully editable —
// the seeded well-known platforms can be renamed or removed like any
// site the user adds. Icon is a MaterialIconKind name; IconForeground
// optionally overrides the white tile icon (null = auto from Color).
public sealed class SocialSiteEntry
{
    public string Id { get; set; } = ""; // stable key: "whatsapp", "custom-<slug>-<rand>", ...
    public string Label { get; set; } = "";
    public string Url { get; set; } = "";
    public string Color { get; set; } = "#5B3DF5";
    public string Icon { get; set; } = "Web";
    public string? IconForeground { get; set; }
}

// One AI app/site in the general database (global.db, table
// global_ai_sites): shared by every account, and fully editable —
// the seeded well-known AI services can be renamed, edited or
// removed like any site the user adds. Same shape as SocialSiteEntry,
// except Icon: seeded rows name their original brand asset
// ("<id>.png" in Assets/AiIcons) while user-added rows store a
// MaterialIconKind name chosen in the management page.
public sealed class AiSiteEntry
{
    public string Id { get; set; } = ""; // stable key: "gemini", "chatgpt", "custom-<slug>-<rand>", ...
    public string Label { get; set; } = "";
    public string Url { get; set; } = "";
    public string Color { get; set; } = "#5B3DF5";
    public string Icon { get; set; } = "Web"; // "<id>.png" brand asset, or a MaterialIconKind name
    public string? IconForeground { get; set; }
}

// One back-end / developer / design / jobs site in the general database
// (global.db, tables global_backend_sites / global_developer_sites /
// global_design_sites / global_jobs_sites): shared by
// every account, and fully editable — the seeded well-known services
// (Turso, Supabase, Firebase, Vercel, ... / GitHub, MDN, ...) can be
// renamed, edited or removed like any site the user adds. Same shape
// as SocialSiteEntry; the two lists are told apart by which table /
// AppData list holds them. The seeded design, back-end and job rows name
// their original brand asset ("<id>.png" in Assets/DesignIcons resp.
// Assets/BackendIcons resp. Assets/JobIcons) while developer rows and
// user-added rows store a MaterialIconKind name.
public sealed class CatalogSiteEntry
{
    public string Id { get; set; } = ""; // stable key: "turso", "supabase", "github", "custom-<slug>-<rand>", ...
    public string Label { get; set; } = "";
    public string Url { get; set; } = "";
    public string Color { get; set; } = "#5B3DF5";
    public string Icon { get; set; } = "Web"; // "<id>.png" brand asset (design/back-end/jobs seeds), or a MaterialIconKind name
    public string? IconForeground { get; set; }
}

// One user-added sidebar button (global.db, table global_sidebar_buttons):
// shared by every account like the catalog sites above. ActionKind is
// "web" (Target = site URL, opened in a tab), "page" (Target = an internal
// page kind such as "settings", opened via OpenInternalPage) or "panel"
// (Target = a built-in panel id such as "social", toggled like the matching
// built-in sidebar button). IconMode is "auto" (the site's own favicon,
// fetched by SiteFaviconFetcher into IconImageBase64 when the button is
// saved; the Material Icon is the fallback when the fetch fails), "material"
// (the chosen MaterialIconKind name in Icon), "image" (a user-picked picture
// in IconImageBase64) or "letter" (the label's initial on the Color tile).
public sealed class SidebarButtonEntry
{
    public string Id { get; set; } = ""; // "custom-<slug>-<rand>"
    public string Label { get; set; } = "";
    public string ActionKind { get; set; } = "web"; // web|page|panel
    public string Target { get; set; } = "";
    public bool Visible { get; set; } = true;
    public int SortOrder { get; set; }
    public string IconMode { get; set; } = "auto"; // auto|material|image|letter
    public string Icon { get; set; } = "Web"; // MaterialIconKind name (material mode / auto fallback)
    public string Color { get; set; } = "#5B3DF5"; // tile color (letter mode)
    public string? IconImageBase64 { get; set; } // fetched site favicon or picked image
}

// One manually added project link under an owner item (global.db, table
// global_owner_projects): a custom sidebar button ("sidebar") or a
// catalog site card ("social" / "ai" / "backend" / "developer" /
// "design" / "jobs"), identified by OwnerKind + the owner's stable Id
// (SidebarButtonEntry.Id / CatalogSiteEntry.Id / SocialSiteEntry.Id /
// AiSiteEntry.Id). Shown in the owner's Projects dialog; added and
// removed from the owner's management page modal. Orphan rows (owner
// deleted) are pruned by AppStore.Save.
public sealed class EntityProjectEntry
{
    public string Id { get; set; } = ""; // "project-<slug>-<rand>"
    public string OwnerKind { get; set; } = ""; // sidebar|social|ai|backend|developer|design|jobs
    public string OwnerId { get; set; } = "";
    public string Label { get; set; } = "";
    public string Url { get; set; } = "";
    public int SortOrder { get; set; }
}

public sealed class AppData
{
    public int SchemaVersion { get; set; } = 1;
    public List<Account> Accounts { get; set; } = new();
    public List<AppEntry> Apps { get; set; } = new();
    public List<SidebarButtonEntry> SidebarButtons { get; set; } = new();
    public List<EntityProjectEntry> EntityProjects { get; set; } = new();
    // Built-in sidebar buttons the user hid (ids from SideBar's built-in
    // definitions); persisted in global_sidebar_builtins. Empty = all shown.
    public List<string> HiddenSidebarButtons { get; set; } = new();
    public List<SocialSiteEntry> SocialSites { get; set; } = new();
    public List<AiSiteEntry> AiSites { get; set; } = new();
    public List<CatalogSiteEntry> BackendSites { get; set; } = new();
    public List<CatalogSiteEntry> DeveloperSites { get; set; } = new();
    public List<CatalogSiteEntry> DesignSites { get; set; } = new();
    public List<CatalogSiteEntry> JobsSites { get; set; } = new();
    public List<BookmarkItem> Bookmarks { get; set; } = new();
    public List<BookmarkFolder> BookmarkFolders { get; set; } = new();
    public List<RecentItem> Recent { get; set; } = new();
    public List<SessionTabRow> SessionTabs { get; set; } = new();
    public string? ActiveAccountId { get; set; }
    public SettingsInfo Settings { get; set; } = new();
}

// Metadata export/import shape (accounts + apps only, no sign-in data).
public sealed class MetadataFile
{
    public List<MetadataAccount> Accounts { get; set; } = new();
}

public sealed class MetadataAccount
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Color { get; set; } = "#5B3DF5";
    // Optional profile picture (image bytes as Base64, like
    // AppEntry.FaviconBase64); shown instead of the initials avatar.
    public string? ProfileImageBase64 { get; set; }
    public string? Emoji { get; set; }
    public string? Notes { get; set; }
    public string? FullName { get; set; }
    public string? Phone1 { get; set; }
    public string? Phone2 { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public string? Address { get; set; }
    public string? Education { get; set; }
    public List<MetadataApp> Apps { get; set; } = new();
}

public sealed class MetadataApp
{
    public string Service { get; set; } = "other";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}
