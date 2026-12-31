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
    private void RefreshToolbar()
    {
        var tab = ActiveTab;
        var isWeb = tab is { IsInternal: false };

        // The Url dependency property ignores updates while the omnibox is
        // focused, so it is safe to assign unconditionally here.
        NavBar.Url = isWeb ? tab!.Url : "";
        NavBar.CanGoBack = tab?.CanGoBack == true;
        NavBar.CanGoForward = tab?.CanGoForward == true;
        NavBar.IsLoading = isWeb && tab!.IsLoading;
        NavBar.SiteIcon = tab?.Favicon;

        var currentAccount = ActiveAccount;
        // Shared bookmarks are bookmarked in every account too.
        NavBar.IsBookmarked = isWeb && currentAccount is not null &&
            _store.Data.Bookmarks.Any(b =>
                (b.AccountId == currentAccount.Id || b.AccountId == AppStore.GeneralBookmarksAccountId) &&
                b.Url == tab!.Url);
        NavBar.CanInstallAsApp = isWeb && !IsGoogleHomeUrl(tab!.Url);
        NavBar.CanWKeepass = isWeb;
        NavBar.IsInstalledAsApp = isWeb && currentAccount is not null &&
            IsInstalledAsApp(currentAccount.Id, tab!.Url);
        NavBar.IsInstalledExternal = isWeb && currentAccount is not null &&
            _store.Data.Apps.Any(a => a.AccountId == currentAccount.Id && a.Url == tab!.Url && !a.ShowInApps);

        NavBar.SearchUrlTemplate = ServiceCatalog.SearchUrlTemplateFor(_store.Data.Settings.SearchEngine);
        NavBar.ShowGeminiButton = _store.Data.Settings.ShowGemini;
        NavBar.ShowChatGptButton = _store.Data.Settings.ShowChatGpt;
        Localizer.Apply(NavBar);
    }

    private void RefreshContentVisibility()
    {
        var active = ActiveTab;
        if (_fullScreenActive && ActiveTab?.View?.CoreWebView2?.ContainsFullScreenElement != true)
            UpdateFullscreen(false);
        foreach (var tab in _tabs)
        {
            if (tab.View is not null)
                tab.View.Visibility = (tab == active && !tab.IsInternal) ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_contentOverlay is not null)
        {
            ContentHost.Children.Remove(_contentOverlay);
            _contentOverlay = null;
        }

        if (active is null) return;
        if (!active.IsInternal && active.OfflineFailed)
        {
            _contentOverlay = BuildOfflinePage(active);
            ContentHost.Children.Add(_contentOverlay);
        }
        else if (!active.IsInternal && active.Crashed)
        {
            _contentOverlay = BuildCrashPanel(active);
            ContentHost.Children.Add(_contentOverlay);
        }
        else if (active.IsInternal)
        {
            _contentOverlay = BuildInternalPage(active);
            ContentHost.Children.Add(_contentOverlay);
        }
        if (_contentOverlay is not null) Localizer.Apply(_contentOverlay);
        // The sidebar highlight follows the page actually shown.
        RefreshSidebarActiveVisuals();
    }

    private Border BuildCrashPanel(BrowserTab tab)
    {
        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12,
        };
        var heading = UiFactory.Text("This tab crashed", 17, Pal.Ink, UiWeight.SemiBold);
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        var body = UiFactory.Text("The page process stopped unexpectedly. Your account session is unaffected — reload the tab to continue.", 13, Pal.Muted);
        body.TextWrapping = TextWrapping.Wrap;
        body.MaxWidth = 380;
        body.TextAlignment = TextAlignment.Center;
        var btn = MediumCommandCard(Glyphs.Refresh, "Reload tab", "Reload this tab to continue", () =>
        {
            tab.Crashed = false;
            RefreshContentVisibility();
            tab.View?.CoreWebView2?.Reload();
        });
        btn.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(heading);
        panel.Children.Add(body);
        panel.Children.Add(btn);
        return new Border { Background = Pal.Surface, Child = panel };
    }

    private void ReloadActiveTab()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        tab.Crashed = false;
        tab.OfflineFailed = false;
        if (tab.ViewCreated)
        {
            tab.View?.CoreWebView2?.Reload();
            RefreshContentVisibility();
        }
        else
        {
            _ = EnsureAndShowAsync(tab);
        }
    }

}
