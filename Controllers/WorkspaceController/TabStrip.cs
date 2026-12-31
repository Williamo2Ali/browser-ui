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
using ChromeControls;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // A RefreshTabs requested while a tab drag is captured is deferred
    // to the drop (syncing mid-drag would renumber the component's
    // drag state under the captured pointer).
    private bool _tabStripRefreshPending;

    /* --------------------------------------------------------------- refresh: tabs / toolbar / content */

    private void RefreshWorkspace()
    {
        var account = ActiveAccount;
        if (account is null) return;

        RefreshTabs();
        RefreshToolbar();
        RefreshBanners();
        RefreshContentVisibility();
        HideSuggestions();
    }

    /* --------------------------------------------------------------- tab strip (ChromeTabControl)

       The strip itself is the ChromeTabControl component
       (Controllers/ChromeTabs/ChromeTabControl.cs) in StripOnly
       mode: its ChromeTab items are synced from the account's
       BrowserTabs below, and selection / close / add requests come
       back to this class. The single navigation bar and ContentHost
       stay where they always were, under the strip. */

    // Subscribe to the strip component's events exactly once (the cell
    // outlives every rebuild, while the ChromeTab items inside it are
    // synced per RefreshTabs).
    private void WireTabStripOnce()
    {
        if (_tabStripWired) return;
        _tabStripWired = true;

        TabsHost.StripSelectionChanged += (_, tab) =>
        {
            if (_syncingTabStrip || tab?.Tag is not string id) return;
            var browserTab = _tabs.FirstOrDefault(t => t.Id == id);
            if (browserTab is not null && browserTab.Id != _activeTabId) ActivateTab(browserTab);
        };
        TabsHost.StripTabCloseRequested += (_, tab) =>
        {
            if (tab.Tag is string id) CloseTab(id);
        };
        TabsHost.AddTabRequested += (_, _) =>
        {
            var account = ActiveAccount;
            if (account is not null) CreateTab(account.Id, internalKind: "home");
        };
        TabsHost.StripTabsReordered += (_, _) => ApplyTabStripReorder();
    }

    // The component's own drag already reordered its items; mirror
    // that order into _tabs (keeping other accounts' tabs where they
    // were) and persist it.
    private void ApplyTabStripReorder()
    {
        var account = ActiveAccount;
        if (account is null) return;
        var ordered = new List<BrowserTab>();
        foreach (var item in TabsHost.StripTabItems())
        {
            if (item.Tag is not string id) continue;
            var tab = _tabs.FirstOrDefault(t => t.Id == id && t.AccountId == account.Id);
            if (tab is not null) ordered.Add(tab);
        }
        // أي تبويب لم يظهر في الشريط بعد (سباق إنشاء) يحتفظ بموضعه النسبي
        // بدل إهمال الترتيب الجديد كلياً وإرجاعه في المزامنة التالية.
        foreach (var t in TabsOf(account.Id))
            if (!ordered.Contains(t)) ordered.Add(t);
        int first = _tabs.FindIndex(t => t.AccountId == account.Id);
        _tabs.RemoveAll(t => t.AccountId == account.Id);
        if (first < 0) first = _tabs.Count;
        _tabs.InsertRange(first, ordered);
        SaveSessionNow();
        _store.Save();
        TabsHost.DispatcherQueue?.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTitleBarRegions);
        if (_tabStripRefreshPending)
        {
            _tabStripRefreshPending = false;
            RefreshTabs();
        }
    }

    // Re-lays the tab strip when the window width changes enough to
    // alter tab widths. Bucketed by 32dp so a resize drag does not
    // rebuild the strip on every tick; the very first layout (avail
    // was 0) always re-renders. (The component also re-measures its
    // own tab widths on its own SizeChanged.)
    private void TabsHostWidthChanged()
    {
        if (_screen != "workspace") return;
        double w = WorkspaceTabsCell.ActualWidth;
        if (_lastTabStripWidth >= 0 && Math.Abs(w - _lastTabStripWidth) < 32
            && !_tabsLaidOutAtZeroWidth) return;
        _lastTabStripWidth = w;
        RefreshTabs();
    }

    // Sync the ChromeTabControl strip with the active account's tabs:
    // reuse the item of every surviving tab (fresh title and icon),
    // drop the stale ones, add the new ones at their position, and
    // select the active tab. Tab widths, titles trimming and the
    // close-button visibility are the component's own job.
    private void RefreshTabs()
    {
        WireTabStripOnce();
        // Never sync under a captured tab drag: the component's drag
        // indices would shift under the pointer (see ApplyTabStripReorder,
        // which flushes this after the drop).
        if (TabsHost.IsStripDragging)
        {
            _tabStripRefreshPending = true;
            return;
        }
        var account = ActiveAccount;
        var tabs = account is null ? new List<BrowserTab>() : TabsOf(account.Id);

        // Strip room math, kept for the overflow decision below: split
        // the cell width evenly between the tabs (preferred 220,
        // icon-only floor 38). avail is 0 on the very first render,
        // before layout: fall back and let the SizeChanged hook
        // re-render with real widths.
        const double reservedForNewTab = 110, minTabW = 38, maxTabW = 220;
        double avail = WorkspaceTabsCell.ActualWidth;
        _tabsLaidOutAtZeroWidth = avail <= 0;
        double perTabW = maxTabW;
        if (avail > 0 && tabs.Count > 0)
        {
            double room = avail - reservedForNewTab - 4 * tabs.Count;
            perTabW = room / tabs.Count;
        }
        bool doesNotFit = avail > 0 && perTabW < minTabW;
        var activeId = ActiveTab?.Id;

        _syncingTabStrip = true;
        try
        {
            var wanted = new HashSet<string>(tabs.Select(t => t.Id));
            foreach (var stale in TabsHost.StripTabItems()
                .Where(i => i.Tag is not string id || !wanted.Contains(id)).ToList())
                TabsHost.RemoveStripTab(stale);

            int insertAt = 0;
            foreach (var tab in tabs)
            {
                bool isActive = tab.Id == activeId;
                string displayTitle = string.IsNullOrEmpty(tab.Title) ? "New tab" : tab.Title;
                var icon = BuildStripIcon(tab, isActive);
                var item = TabsHost.FindStripTab(tab.Id);
                if (item is null)
                    item = TabsHost.AddStripTab(tab.Id, displayTitle);
                else
                    item.Title = displayTitle;
                SetStripTabIcon(item, icon);
                AutomationProperties.SetName(item, displayTitle);
                // Right-click on the tab header: Close tab / Close all tabs.
                item.ContextFlyout = BuildTabContextMenu(tab);
                int cur = TabsHost.StripTabItems().IndexOf(item);
                if (cur >= 0 && cur != insertAt) TabsHost.MoveStripTab(item, insertAt);
                insertAt++;
            }

            var activeItem = activeId is null ? null : TabsHost.FindStripTab(activeId);
            if (activeItem is not null && TabsHost.SelectedTab != activeItem)
                TabsHost.SelectStripTab(activeItem);

            // Past ten tabs (or when even the icon-only floor
            // overflows) the strip's search button lists every tab,
            // like Chrome's list.
            TabsHost.ShowTabsMenu = tabs.Count > 10 || doesNotFit;
            ApplyTabStripColors();
        }
        finally
        {
            _syncingTabStrip = false;
        }

        // Tab widths/positions changed with this rebuild: refresh the
        // caption/passthrough regions after layout so a press on a tab
        // reaches the tab instead of the window-move drag region.
        TabsHost.DispatcherQueue?.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTitleBarRegions);
    }

    // Point the component's palette at the shell colors: the strip
    // sits on the header brush and the selected tab takes the
    // toolbar brush, so it merges into the navigation row below
    // exactly like the app's own tab shape did.
    private void ApplyTabStripColors()
    {
        ChromeTabControl.SelectedFill = Pal.Toolbar;
        ChromeTabControl.HoverFill = Pal.TabHover;
        ChromeTabControl.SeparatorFill = Pal.LineSoft;
        ChromeTabControl.TitleSelectedBrush = Pal.Ink;
        ChromeTabControl.TitleNormalBrush = Pal.Muted;
        ChromeTabControl.StripBackground = Pal.Header;
        ChromeTabControl.ChromeButtonFill = Pal.Hover;
        TabsHost.RefreshStripColors();
    }

    // Swap a ChromeTab's built-in FontIcon for the host-built icon
    // element (favicon / loading ring / Material glyph): the tab's
    // content grid is its last Grid child and the icon its first
    // child, so this needs no change inside the component itself.
    private static void SetStripTabIcon(ChromeTab tab, FrameworkElement icon)
    {
        var content = tab.Children.OfType<Grid>().LastOrDefault();
        if (content is null || content.Children.Count == 0) return;
        content.Children.RemoveAt(0);
        Grid.SetColumn(icon, 0);
        content.Children.Insert(0, icon);
    }

    // One tab's icon inside its ChromeTab: loading ring, favicon
    // tile, or the internal-page glyph (same mapping as the sidebar
    // buttons / Chrome menu / TabsOverview).
    private FrameworkElement BuildStripIcon(BrowserTab tab, bool isActive)
    {
        FrameworkElement iconEl;
        if (tab.IsLoading)
        {
            iconEl = new ProgressRing { Width = 16, Height = 16, IsActive = true, Foreground = isActive ? Pal.Ink : Pal.Muted };
        }
        else if (tab.IsInternal)
        {
            var glyph = tab.InternalKind switch
            {
                "history" => Glyphs.History,
                "bookmarks" => Glyphs.Bookmark,
                "settings" => Glyphs.Settings,
                "sidebar" => MaterialIconKind.DockLeft,
                "apps" => Glyphs.Grid,
                "downloads" => Glyphs.Download,
                "tabs" => Glyphs.Tab,
                "social" => MaterialIconKind.Forum,
                "ai" => MaterialIconKind.AutoAwesome,
                "backend" => MaterialIconKind.Database,
                "developer" => MaterialIconKind.CodeBraces,
                "design" => MaterialIconKind.Palette,
                "jobs" => MaterialIconKind.Briefcase,
                "mysites" => MaterialIconKind.Web,
                "wkeepass" => Glyphs.Lock,
                "devtools" => Glyphs.Console,
                "extensions" => Glyphs.Extension,
                _ => Glyphs.Home,
            };
            iconEl = UiFactory.Icon(glyph, 16, isActive ? Pal.Ink : Pal.Muted);
        }
        else if (tab.Favicon is not null)
        {
            // Backing matches the surface behind the icon (active-tab
            // fill / strip color, see ApplyTabStripColors) so the tile
            // itself stays invisible in both themes; the old fixed dark
            // backing showed as a black square in the light theme.
            iconEl = new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = isActive ? Pal.Toolbar : Pal.Header,
                Padding = new Thickness(1),
                Child = new Image { Source = tab.Favicon, Stretch = Stretch.Uniform },
            };
        }
        else
        {
            iconEl = UiFactory.Icon(Glyphs.Globe, 16, isActive ? Pal.Ink : Pal.Muted);
        }
        UiFactory.DisableHitTest(iconEl);
        iconEl.VerticalAlignment = VerticalAlignment.Center;
        return iconEl;
    }
}
