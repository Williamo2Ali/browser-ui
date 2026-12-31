using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using System.Text.Json;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private readonly List<BrowserTab> _tabs = new();
    private string? _activeTabId;
    private Task<CoreWebView2Environment>? _envTask;
    private readonly HashSet<string> _dismissedWrong = new();
    private readonly List<DownloadRecord> _downloads = new();
    private bool _addressFocused;
    private bool _pointerOverSuggestions;
    // After picking a suggestion (or pressing Enter) the submitted URL is
    // written back into the still-focused omnibox; its deferred TextChanged
    // must not reopen the dropdown for that same text.
    private bool _suppressSuggestions;
    private string? _suppressedUrl;
    private bool _fullScreenActive;
    private DispatcherTimer? _suspendTimer;

    // Last tabs-cell width the tab strip was laid out for (bucketed, so a
    // window resize re-renders tabs only on a meaningful width change).
    // Measured on WorkspaceTabsCell (the cell the strip lives in).
    private double _lastTabStripWidth = -1;
    // True when the strip was last built before layout (cell width 0):
    // inactive tabs then keep their natural width instead of the shared
    // per-tab width, so the next size change must rebuild even when the
    // cell width itself is unchanged (the bucket below would skip it).
    private bool _tabsLaidOutAtZeroWidth;
    // TabView strip sync (see TabStrip.cs): true while RefreshTabs
    // rebuilds the TabView items so SelectionChanged does not loop
    // back into ActivateTab, plus the once-only event wiring flag.
    private bool _syncingTabStrip;
    private bool _tabStripWired;

    private FrameworkElement? _contentOverlay;

    private sealed class WrongAccountState
    {
        public required string TabId { get; init; }
        public required string Service { get; init; }
        public required string ExpectedAccountId { get; init; }
        public required string ExpectedName { get; init; }
        public required string Host { get; init; }
    }

    private WrongAccountState? _wrongWarning;

    private Account? ActiveAccount => _store.AccountById(_store.Data.ActiveAccountId);

    private List<BrowserTab> TabsOf(string? accountId) =>
        accountId is null ? new List<BrowserTab>() : _tabs.Where(t => t.AccountId == accountId).ToList();

    private BrowserTab? ActiveTab =>
        _tabs.FirstOrDefault(t => t.Id == _activeTabId) ?? TabsOf(ActiveAccount?.Id).FirstOrDefault();

    /* --------------------------------------------------------------- accounts / tabs */

    // Unlocks the account's encrypted vault first when it has a password and
    // was not unlocked yet this session; cancelling/wrong password aborts.
    private async Task<string?> PromptVaultPasswordAsync(string accountName)
    {
        var box = new PasswordBox { PlaceholderText = Localizer.T("Account data password") };
        AutomationProperties.SetName(box, "VaultPasswordUnlock");
        ToolTipService.SetToolTip(box, Localizer.T("Decrypts this account's stored apps, bookmarks and history."));
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = Localizer.F("Enter the data password for {0}.", accountName),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(box);
        var dialog = new ContentDialog
        {
            Title = Localizer.T("Account locked"),
            Content = content,
            PrimaryButtonText = Localizer.T("Unlock"),
            CloseButtonText = Localizer.T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
            return box.Password;
        }
        catch
        {
            return null;
        }
    }

    // Set by RunStartupScreen when the initial launch fell back to the
    // accounts selection (locked account, no stored password): the
    // first successful EnterAccount afterwards still honors the
    // On-startup setting, then the flag is consumed.
    private bool _pendingStartupBehavior;

    // http(s) link received while no workspace was entered yet (see
    // OpenExternalUrl in WebPageFileHost): EnterAccount opens it in a
    // new tab at its end, then the field is consumed.
    private string? _pendingExternalUrl;

    private async void EnterAccount(string accountId, bool closePreviousTabs = false, bool applyStartupBehavior = false)
    {
        var account = _store.AccountById(accountId);
        if (account is null) return;
        _store.LockAllWKeepass();
        if (_store.IsAccountLocked(accountId) &&
            !_store.TryUnlockAccountWithStoredPassword(accountId))
        {
            var password = await PromptVaultPasswordAsync(account.Name);
            if (password is null) return;
            if (!_store.TryUnlockAccount(accountId, password, out var error))
            {
                _ = ShowMessageAsync("Account locked", error ?? "Incorrect account data password.");
                return;
            }
        }
        // Switcher only: once the target is unlocked, save the outgoing
        // account's addresses and close its tabs before switching. A
        // cancelled/wrong vault password above leaves everything intact.
        var previousAccountId = _store.Data.ActiveAccountId;
        if (closePreviousTabs && previousAccountId is not null && previousAccountId != accountId)
            CloseAndSaveTabsOf(previousAccountId);
        DisposeAllGeminiChats();
        DisposeAllChatGptChats();
        DisposeAccountPanelView();
        _store.Data.ActiveAccountId = accountId;
        account.LastOpened = "Today";
        bool applyStartup = applyStartupBehavior || _pendingStartupBehavior;
        _pendingStartupBehavior = false;
        RestoreTabsForAccountIfNeeded(accountId, applyStartup);
        if (!TabsOf(accountId).Any(t => t.Id == _activeTabId))
            _activeTabId = TabsOf(accountId).FirstOrDefault()?.Id;
        ShowWorkspaceScreen();
        CloseTranslatePopover();
        RefreshWorkspace();
        RefreshBookmarksPanelAccount();
        RefreshAppsPanelContent();
        if (ActiveTab is not null) ActiveTab.LastActiveUtc = DateTime.UtcNow;
        var tab = ActiveTab;
        if (tab is not null && !tab.IsInternal)
            _ = EnsureAndShowAsync(tab);
        SaveSessionNow();
        _store.Save();
        // An http(s) link that arrived before this workspace existed
        // (default-browser launch while locked / on the accounts
        // screen) opens now, in a new tab, exactly once.
        if (_pendingExternalUrl is not null)
        {
            var pendingUrl = _pendingExternalUrl;
            _pendingExternalUrl = null;
            CreateTab(accountId, pendingUrl);
        }
    }

    // Persist the outgoing account's session rows, then close every
    // runtime tab of that account (views disposed). SessionTabRow
    // carries only kind/url/title/active - no passwords or page
    // content; sign-ins remain in the account's WebView2 profile.
    // Returning later rebuilds the tabs from those rows.
    private void CloseAndSaveTabsOf(string accountId)
    {
        SaveSessionNow();
        _store.Save();
        foreach (var tab in TabsOf(accountId))
        {
            if (tab.View is not null)
            {
                try { ContentHost.Children.Remove(tab.View); } catch { }
                try { tab.View.Close(); } catch { }
                tab.View = null;
            }
            _tabs.Remove(tab);
            DisposeGeminiChat(tab.Id);
            DisposeChatGptChat(tab.Id);
        }
        if (_tabs.All(t => t.Id != _activeTabId)) _activeTabId = null;
    }

    private void ExitToAccountsSelection()
    {
        DisposeAllGeminiChats();
        DisposeAllChatGptChats();
        DisposeAccountPanelView();
        _store.Data.ActiveAccountId = null;
        SaveSessionNow();
        _store.Save();
        ShowAccountsSelection();
    }

    private void RestoreTabsForAccountIfNeeded(string accountId, bool applyStartupBehavior = false)
    {
        if (TabsOf(accountId).Count > 0) return;
        // Settings > On startup (initial launch only): open a fresh
        // home tab, or the configured page, instead of restoring the
        // previous session's tabs.
        if (applyStartupBehavior)
        {
            var startup = _store.Data.Settings;
            if (startup.StartupBehavior == "newtab")
            {
                CreateTabCore(accountId, internalKind: "home");
                return;
            }
            if (startup.StartupBehavior == "specific")
            {
                if (string.IsNullOrWhiteSpace(startup.StartupPageUrl))
                {
                    // Specific page selected but left blank: open a
                    // fresh home tab instead of silently restoring.
                    CreateTabCore(accountId, internalKind: "home");
                    return;
                }
                var url = ServiceCatalog.NormalizeAddress(startup.StartupPageUrl, startup.SearchEngine);
                if (url.StartsWith("app://", StringComparison.OrdinalIgnoreCase))
                    CreateTabCore(accountId, internalKind: InternalKindFromUrl(url));
                else
                    CreateTabCore(accountId, url: url);
                return;
            }
        }
        var rows = _store.Data.SessionTabs.Where(r => r.AccountId == accountId).ToList();
        if (rows.Count == 0)
        {
            CreateTabCore(accountId, internalKind: "home");
            return;
        }
        BrowserTab? active = null;
        foreach (var row in rows)
        {
            var kind = row.Kind == "internal" ? InternalKindFromUrl(row.Url) : null;
            // The built-in home is an internal page: internal rows
            // (including legacy app://home) restore as-is, and a saved
            // real-Google home tab converts back to the built-in home.
            bool isGoogleHome = kind is null &&
                string.Equals(row.Url.TrimEnd('/'), "https://www.google.com", StringComparison.OrdinalIgnoreCase);
            var tab = kind is not null || isGoogleHome
                ? new BrowserTab
                {
                    AccountId = accountId,
                    IsInternal = true,
                    InternalKind = kind ?? "home",
                    Title = isGoogleHome || string.IsNullOrEmpty(row.Title) ? "Home" : row.Title,
                    Url = isGoogleHome ? "app://home" : row.Url,
                }
                : new BrowserTab
                {
                    AccountId = accountId,
                    Url = row.Url,
                    Title = row.Title,
                    Zoom = _store.Data.Settings.DefaultZoomPercent / 100.0,
                };
            _tabs.Add(tab);
            if (row.Active) active = tab;
        }
        _activeTabId = (active ?? _tabs.First(t => t.AccountId == accountId)).Id;
    }

    private static string InternalKindFromUrl(string url)
    {
        var kind = url.Replace("app://", "", StringComparison.OrdinalIgnoreCase);
        return kind is "history" or "bookmarks" or "settings" or "sidebar" or "apps" or "downloads" or "tabs" or "social" or "ai" or "backend" or "developer" or "design" or "jobs" or "mysites" or "wkeepass" or "devtools" or "extensions" ? kind : "home";
    }

    private BrowserTab CreateTabCore(string accountId, string? url = null, string? internalKind = null)
    {
        // The home tab is the built-in ChromeHomePage (Controllers/Home):
        // the account's own home page, whose search box follows the
        // configured search engine (Google by default). It is also the
        // default for a bare new tab (no url and no explicit kind).
        var tab = internalKind is not null || string.IsNullOrEmpty(url)
            ? new BrowserTab
            {
                AccountId = accountId,
                IsInternal = true,
                InternalKind = internalKind ?? "home",
                Title = "Home",
                Url = $"app://{internalKind ?? "home"}",
            }
            : new BrowserTab
            {
                AccountId = accountId,
                Url = url,
                Title = ServiceCatalog.HostOf(url),
                Zoom = _store.Data.Settings.DefaultZoomPercent / 100.0,
            };
        _tabs.Add(tab);
        _activeTabId = tab.Id;
        return tab;
    }

    private BrowserTab CreateTab(string accountId, string? url = null, string? internalKind = null)
    {
        var tab = CreateTabCore(accountId, url, internalKind);
        RefreshWorkspace();
        if (!tab.IsInternal) _ = EnsureAndShowAsync(tab);
        SaveSessionNow();
        _store.Save();
        return tab;
    }

    private void OpenInternalPage(string kind)
    {
        var account = ActiveAccount;
        if (account is null) return;
        var existing = TabsOf(account.Id).FirstOrDefault(t => t.IsInternal && t.InternalKind == kind);
        var tab = existing ?? CreateTabCore(account.Id, internalKind: kind);
        if (existing is null)
        {
            tab.Title = kind switch
            {
                "history" => "History",
                "bookmarks" => "Bookmarks",
                "settings" => "Settings",
                "sidebar" => "Manage sidebar",
                "apps" => "All apps",
                "downloads" => "Downloads",
                "social" => "Social media",
                "ai" => "AI apps",
                "backend" => "Back-end",
                "developer" => "Developer",
                "design" => "Design",
                "jobs" => "Jobs",
                "mysites" => "My sites",
                "wkeepass" => "WKeepass",
                "devtools" => "Developer tools",
                "extensions" => "Extensions",
                "tabs" => "All tabs",
                _ => tab.Title,
            };
        }
        ActivateTab(tab);
    }

    private void ActivateTab(BrowserTab tab)
    {
        CloseTranslatePopover();
        _activeTabId = tab.Id;
        tab.LastActiveUtc = DateTime.UtcNow;
        RefreshWorkspace();
        if (!tab.IsInternal) _ = EnsureAndShowAsync(tab);
        RefreshGeminiPanelForActiveTab();
        RefreshChatGptPanelForActiveTab();
        SaveSessionNow();
        _store.Save();
    }

    private void CloseTab(string tabId)
    {
        if (_translatePopoverTabId == tabId) CloseTranslatePopover();
        var tab = _tabs.FirstOrDefault(t => t.Id == tabId);
        if (tab is null) return;
        if (tab.View is not null)
        {
            try { ContentHost.Children.Remove(tab.View); } catch { }
            try { tab.View.Close(); } catch { }
            tab.View = null;
        }
        _tabs.Remove(tab);
        DisposeGeminiChat(tabId);
        DisposeChatGptChat(tabId);
        var remaining = TabsOf(tab.AccountId);
        if (remaining.Count == 0)
        {
            CreateTabCore(tab.AccountId, internalKind: "home");
        }
        else if (_activeTabId == tabId)
        {
            _activeTabId = remaining[^1].Id;
        }
        RefreshWorkspace();
        var active = ActiveTab;
        if (active is not null && !active.IsInternal) _ = EnsureAndShowAsync(active);
        RefreshGeminiPanelForActiveTab();
        RefreshChatGptPanelForActiveTab();
        SaveSessionNow();
        _store.Save();
    }

    // Closes every tab of one account (views disposed), then opens a
    // fresh home tab so the workspace is never left tab-less - same
    // fallback CloseTab uses for the last remaining tab.
    private void CloseAllTabs(string accountId)
    {
        var tabs = TabsOf(accountId);
        if (tabs.Count == 0) return;
        if (_translatePopoverTabId is not null &&
            tabs.Any(t => t.Id == _translatePopoverTabId))
        {
            CloseTranslatePopover();
        }
        foreach (var tab in tabs)
        {
            if (tab.View is not null)
            {
                try { ContentHost.Children.Remove(tab.View); } catch { }
                try { tab.View.Close(); } catch { }
                tab.View = null;
            }
            _tabs.Remove(tab);
            DisposeGeminiChat(tab.Id);
            DisposeChatGptChat(tab.Id);
        }
        CreateTabCore(accountId, internalKind: "home");
        RefreshWorkspace();
        RefreshGeminiPanelForActiveTab();
        RefreshChatGptPanelForActiveTab();
        SaveSessionNow();
        _store.Save();
    }

    // Right-click menu on a tab header in the strip: close just this
    // tab, or close every tab of its account.
    private MenuFlyout BuildTabContextMenu(BrowserTab tab)
    {
        var captured = tab;
        var flyout = new MenuFlyout();
        var closeItem = new MenuFlyoutItem { Text = "Close tab" };
        AutomationProperties.SetName(closeItem, "Close tab");
        closeItem.Click += (_, _) => CloseTab(captured.Id);
        flyout.Items.Add(closeItem);
        var closeAllItem = new MenuFlyoutItem { Text = "Close all tabs" };
        AutomationProperties.SetName(closeAllItem, "Close all tabs");
        closeAllItem.Click += (_, _) => CloseAllTabs(captured.AccountId);
        flyout.Items.Add(closeAllItem);
        Localizer.Apply(flyout);
        return flyout;
    }

    private void OpenApp(string appId)
    {
        var app = _store.Data.Apps.FirstOrDefault(a => a.Id == appId);
        if (app is null) return;
        var existing = _tabs.FirstOrDefault(t => t.AccountId == app.AccountId && !t.IsInternal && t.Url == app.Url);
        if (existing is not null)
        {
            if (_store.Data.ActiveAccountId != app.AccountId) EnterAccount(app.AccountId);
            ActivateTab(existing);
            return;
        }
        if (_store.Data.ActiveAccountId != app.AccountId) EnterAccount(app.AccountId);
        CreateTab(app.AccountId, string.IsNullOrEmpty(app.Url) ? null : app.Url);
    }

    private void OpenTabInProfile(string targetAccountId, string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            EnterAccount(targetAccountId);
            return;
        }
        EnterAccount(targetAccountId);
        CreateTab(targetAccountId, url);
    }

    private void SaveSessionNow()
    {
        // Live tabs win for their accounts; the saved rows of accounts
        // whose tabs were closed (switcher) are preserved so their
        // addresses survive until the user returns to that account.
        // Only kind/url/title/active are stored - never passwords.
        var liveAccountIds = new HashSet<string>(_tabs.Select(t => t.AccountId));
        var preserved = _store.Data.SessionTabs
            .Where(r => !liveAccountIds.Contains(r.AccountId)).ToList();
        var current = _tabs.Select(t => new SessionTabRow
        {
            AccountId = t.AccountId,
            Kind = t.IsInternal ? "internal" : "web",
            Url = t.IsInternal ? $"app://{t.InternalKind}" : t.Url,
            Title = t.Title,
            Active = t.Id == _activeTabId,
        }).ToList();
        _store.Data.SessionTabs = preserved.Concat(current).ToList();
    }

}
