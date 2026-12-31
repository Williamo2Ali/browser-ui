using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BrowserUI.Models;

namespace BrowserUI;

public sealed partial class MainWindow
{
    /* --------------------------------------------------------------- internal pages */

    // Card grids (apps / bookmarks / social): three cards across on
    // wide windows (15.6" screens), two across on narrow ones (13"),
    // so cards are never squeezed. The switch is on the content width
    // in DIP: 1476 on a maximized 15.6" window at 125%, 1220 on a 13"
    // at 150%. Crossing the threshold in either direction rebuilds the
    // active grid page (see WireCardGridResize).
    private const double WideCardGridWidth = 1400;
    private bool _cardGridWide = true;
    private bool _cardGridResizeWired;

    private int CardColumns()
    {
        double w = ContentHost.ActualWidth > 0 ? ContentHost.ActualWidth : RootGrid.ActualWidth;
        return w <= 0 || w >= WideCardGridWidth ? 3 : 2;
    }

    private void WireCardGridResize()
    {
        if (_cardGridResizeWired) return;
        _cardGridResizeWired = true;
        _cardGridWide = CardColumns() == 3;
        ContentHost.SizeChanged += (_, _) =>
        {
            double w = ContentHost.ActualWidth;
            if (w <= 0) return;
            bool wide = w >= WideCardGridWidth;
            if (wide == _cardGridWide) return;
            _cardGridWide = wide;
            if (ActiveTab is { InternalKind: "apps" or "bookmarks" or "social" or "ai" or "backend" or "developer" or "design" or "jobs" or "mysites" })
                RefreshContentVisibility();
        };
    }

    private FrameworkElement BuildInternalPage(BrowserTab tab)
    {
        WireCardGridResize();
        var account = _store.AccountById(tab.AccountId) ?? ActiveAccount;
        if (account is null) return new Border { Background = Pal.Surface };
        return tab.InternalKind switch
        {
            "history" => BuildHistoryPage(account),
            "bookmarks" => BuildBookmarksPage(account),
            "settings" => BuildSettingsPage(),
            "sidebar" => BuildSidebarManagePage(account),
            "apps" => BuildAppsPage(account),
            "social" => BuildSocialPage(account),
            "ai" => BuildAiPage(account),
            "backend" => BuildBackendPage(account),
            "developer" => BuildDeveloperPage(account),
            "design" => BuildDesignPage(account),
            "jobs" => BuildJobsPage(account),
            "mysites" => BuildMySitesPage(account),
            "downloads" => BuildDownloadsPage(),
            "wkeepass" => BuildWKeepassPage(account),
            "extensions" => BuildExtensionsPage(account),
            "devtools" => BuildDevToolsPage(account),
            "tabs" => BuildTabsOverviewPage(account),
            _ => BuildAccountHome(account),
        };
    }

    private Border PageShell(UIElement content)
    {
        return new Border { Background = Pal.Surface, Child = content };
    }

    // Page column: capped at maxWidth and centered in the tab, with the
    // stack filling the column. The intermediate Grid is the
    // ScrollViewer's content (it fills the viewport, like the home
    // page's ScrollViewer > Grid > StackPanel), so the stack's
    // MaxWidth+Stretch centering runs through normal Grid layout. A
    // MaxWidth+Stretch stack directly in the ScrollViewer is
    // mis-arranged by WinUI (shifted right, overflowing the tab), and
    // Center alone shrinks the stack to its widest natural child
    // instead of filling the capped column.
    private ScrollViewer PageScroll(StackPanel content, double maxWidth, Thickness padding)
    {
        content.MaxWidth = maxWidth;
        content.HorizontalAlignment = HorizontalAlignment.Stretch;
        content.Padding = padding;
        var host = new Grid();
        host.Children.Add(content);
        return new ScrollViewer
        {
            Content = host,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }
}
