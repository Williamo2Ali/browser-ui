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
    /* ------------------------------------------------------------ navigation bar */

    // Wires the ChromeNavigationBar (Controllers/TextNavigate) events to the
    // existing tab/webview actions. Its menu button opens the Chrome menu
    // (⋮, OverlaysController); the command palette stays on Ctrl+K
    // (and as a menu entry).
    private void WireChromeNavBar()
    {
        NavBar.NavigateRequested += (_, url) => NavigateFromAddressInput(url);
        NavBar.BackRequested += (_, _) => ActiveTab?.View?.CoreWebView2?.GoBack();
        NavBar.ForwardRequested += (_, _) => ActiveTab?.View?.CoreWebView2?.GoForward();
        NavBar.ReloadRequested += (_, _) => ReloadActiveTab();
        NavBar.StopRequested += (_, _) => ActiveTab?.View?.CoreWebView2?.Stop();
        NavBar.BookmarkToggled += NavBar_BookmarkToggled;
        NavBar.InstallAsAppRequested += (_, _) => InstallActiveTabAsApp();
        NavBar.LanguageRequested += (_, anchor) => ToggleLanguagePopover(anchor);
        NavBar.WKeepassRequested += (_, anchor) => ToggleWKeepassFlyout(anchor);
        NavBar.DownloadsRequested += (_, _) => ToggleDownloadsPopover();
        NavBar.MenuRequested += (_, _) => ToggleChromeMenu();
        NavBar.GeminiRequested += (_, _) => ToggleGeminiPanel();
        NavBar.ChatGptRequested += (_, _) => ToggleChatGptPanel();
        NavBar.SiteInfoRequested += NavBar_SiteInfoRequested;
        NavBar.OmniboxTextChanged += NavBar_OmniboxTextChanged;
        NavBar.OmniboxFocusChanged += NavBar_OmniboxFocusChanged;
        // Keep the open dropdown exactly as wide as the omnibox pill when
        // the window (and therefore the pill) is resized.
        NavBar.SizeChanged += (_, _) =>
        {
            if (SuggestionsHost.Visibility == Visibility.Visible) AlignSuggestionsToOmnibox();
        };
        NavBar.FocusContentRequested += (_, _) =>
        {
            _suppressSuggestions = true;
            _suppressedUrl = NavBar.Url;
            HideSuggestions();
            ActiveTab?.View?.Focus(FocusState.Programmatic);
        };
        // While the pointer is over the dropdown, the omnibox losing
        // focus (pressing a row) must not clear the list mid-press:
        // NavBar_OmniboxFocusChanged checks _pointerOverSuggestions,
        // and the press resolves here on release or pointer exit.
        SuggestionsHost.PointerEntered += (_, _) => _pointerOverSuggestions = true;
        SuggestionsHost.PointerExited += (_, _) =>
        {
            _pointerOverSuggestions = false;
            if (!_addressFocused) HideSuggestions();
        };
        SuggestionsHost.PointerReleased += (_, _) =>
        {
            if (!_addressFocused) HideSuggestions();
        };
    }

    private void NavBar_BookmarkToggled(object? sender, bool bookmarked)
    {
        _ = bookmarked; // the store is the source of truth; RefreshToolbar re-syncs the star
        var tab = ActiveTab;
        var account = ActiveAccount;
        if (tab is null || account is null || tab.IsInternal) { RefreshToolbar(); return; }
        var existing = _store.Data.Bookmarks.FirstOrDefault(b => b.AccountId == account.Id && b.Url == tab.Url);
        if (existing is not null)
        {
            _store.Data.Bookmarks.RemoveAll(b => b.AccountId == account.Id && b.Url == tab.Url);
        }
        else if (_store.Data.Bookmarks.Any(b => b.AccountId == AppStore.GeneralBookmarksAccountId && b.Url == tab.Url))
        {
            // Only a shared copy exists: unstarring removes it everywhere.
            _store.Data.Bookmarks.RemoveAll(b => b.AccountId == AppStore.GeneralBookmarksAccountId && b.Url == tab.Url);
        }
        else
        {
            _store.Data.Bookmarks.Add(new BookmarkItem
            {
                Id = AppStore.NewId(),
                AccountId = account.Id,
                Title = string.IsNullOrWhiteSpace(tab.Title) ? ServiceCatalog.HostOf(tab.Url) : tab.Title,
                Url = tab.Url,
            });
        }
        _store.Save();
        RefreshToolbar();
        if (ActiveTab is { InternalKind: "bookmarks" }) RefreshContentVisibility();
        RefreshBookmarksPanelContent();
    }

    /* ------------------------------------------------------------ install as app */

    private bool IsInstalledAsApp(string accountId, string url) =>
        _store.Data.Apps.Any(a => a.AccountId == accountId && a.Url == url);

    // Install-as-app for any page: the current web tab, or a bookmark row.
    // Already installed -> open its app window directly (the address-bar
    // button shows the Open glyph) instead of duplicating the install.
    // Otherwise open the Add-app form prefilled (name/url/service/favicon).
    private void InstallUrlAsApp(string accountId, string name, string url, byte[]? faviconPng = null)
    {
        var existing = _store.Data.Apps.FirstOrDefault(a => a.AccountId == accountId && a.Url == url);
        if (existing is not null)
        {
            LaunchAppAsWindow(existing);
            return;
        }
        var service = ServiceCatalog.MatchService(ServiceCatalog.HostOf(url)) ?? "other";
        OpenAddApp(accountId, name, url, service, faviconPng);
    }

    private void InstallActiveTabAsApp()
    {
        var tab = ActiveTab;
        var account = ActiveAccount;
        if (tab is null || account is null || tab.IsInternal || IsGoogleHomeUrl(tab.Url)) return;
        var name = string.IsNullOrWhiteSpace(tab.Title) ? ServiceCatalog.HostOf(tab.Url) : tab.Title;
        InstallUrlAsApp(account.Id, name, tab.Url, tab.FaviconPng);
    }

    // No site-info panel in this shell: the omnibox icon button copies the
    // current URL (the old toolbar's copy-url button).
    private void NavBar_SiteInfoRequested(object? sender, EventArgs e)
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        var pkg = new DataPackage();
        pkg.SetText(tab.Url);
        Clipboard.SetContent(pkg);
    }

    private void NavBar_OmniboxFocusChanged(object? sender, bool focused)
    {
        _addressFocused = focused;
        if (!focused)
        {
            _suppressSuggestions = false;
            _suppressedUrl = null;
            // Pressing a suggestion row blurs the omnibox first; clearing
            // the list here would swallow that press before it activates.
            // The host pointer handlers hide the list on release/exit.
            if (!_pointerOverSuggestions) HideSuggestions();
            RefreshToolbar();
        }
        else
        {
            // Opening the omnibox (Ctrl+L / click) offers the current
            // matches right away — recent search history when it is empty.
            NavBar_OmniboxTextChanged(sender, NavBar.OmniboxText);
        }
    }

    // Sizes/positions the suggestions dropdown to the omnibox pill itself:
    // same left edge and width as the pill, just under the toolbar row.
    // NavBar and SuggestionsHost share the same grid cell (row 1, content
    // column in either direction), so the pill's bounds relative to
    // NavBar map straight onto the dropdown's margins. No-op before the
    // first layout (actual widths still 0).
}
