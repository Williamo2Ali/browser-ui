using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.Storage.Pickers;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using ChromeControls;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Single-window shell. Screen builders and tab logic live in the partial
// controllers under Controllers/ (PagesController, WorkspaceController,
// OverlaysController), mirroring the original core/*.tsx split.
public sealed partial class MainWindow : Window
{
    private readonly AppStore _store = new();

    // Current palette (recreated when the theme setting changes).
    private ShellColors Pal { get; set; } = new(false);

    // "accounts" (the PageAccountsSelection screen) | "workspace"
    private string _screen = "accounts";

    private Microsoft.UI.Windowing.AppWindow? _appWindow;
    private IntPtr _hwnd;

    public MainWindow(bool startHidden = false)
    {
        InitializeComponent();

        _store.Load();
        // One-shot upgrade: stored profile pictures become exactly
        // 128x128 (opaque content filling the square) so older padded
        // pictures no longer show the avatar background around them.
        _ = NormalizeStoredProfilePicturesAsync();
        // Download history (SQLite) into the shared in-memory list; rows
        // left "inProgress" by a previous exit were reloaded as paused.
        try { _downloads.AddRange(_store.LoadDownloads()); } catch { }
        WireDownloadEngine();
        // Refresh the malicious-site blocklist in the background when
        // stale (results persist in global.db; failures are silent).
        _ = _store.RefreshBlocklistsIfStaleAsync();
        Localizer.SetLanguage(_store.Data.Settings.Language);
        Pal = new ShellColors(_store.Data.Settings.Theme == "dark");
        RootGrid.RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light;
        SyncApplicationTheme();
        // Whole-window direction from the stored language (RTL in Arabic):
        // set before the sidebar/panels are built so the first layout is
        // already mirrored instead of flashing LTR.
        ApplyShellDirection();

        // Left sidebar strip lives in Controllers/SideBar.cs.
        BuildSidebar();
        // Bookmarks side panel (tree + sliding folder/bookmark slides).
        BuildBookmarksPanel();
        // Apps side panel (two app cards per row, Overlay SplitView).
        BuildAppsPanel();
        // Social media side panel (two platform cards per row, same way).
        BuildSocialPanel();
        // AI apps/sites side panel (two service cards per row, same way).
        BuildAiPanel();
        // Back-end / Developer sites side panels (database-backed, same way).
        BuildBackendPanel();
        BuildDeveloperPanel();
        BuildDesignPanel();
        BuildJobsPanel();
        // Current-account side panel (provider mail WebView2, same way).
        BuildAccountPanel();
        // Account-info panel (end-edge overlay exactly like the Gemini /
        // ChatGPT chat panels, opened from the Chrome menu's "Autofill
        // profile" row; no sidebar button). Built in ProfileAutofill.cs.
        BuildProfilePanel();
        // Per-tab Gemini chat panel (end-edge SplitView, Overlay/Inline).
        BuildGeminiPanel();
        // Per-tab ChatGPT chat panel (same overlay idea, own host).
        BuildChatGptPanel();
        // Shared Snipping-Tool region picker for the chat panels'
        // screenshot buttons (folded-panel selection over the page).
        BuildScreenSnipOverlay();

        WireChromeNavBar();
        // Localize the static XAML shell (find bar, tooltips, automation
        // names) and the sidebar before the first screen is shown.
        Localizer.Apply(RootGrid);

        InitWindowChrome();
        WireCaptionButtons();
        // XAML button contents (icons) must not steal the pointer from
        // their buttons: hit transitions inside a button toggle its
        // hover state at every inner boundary (rapid flicker).
        var xamlButtons = new List<Button>();
        CollectButtons(RootGrid, xamlButtons);
        foreach (var xamlButton in xamlButtons)
        {
            if (xamlButton.Content is DependencyObject buttonContent)
                UiFactory.DisableHitTest(buttonContent);
        }
        StandaloneIconButton.Background = Pal.Transparent;
        StandaloneIconButton.Resources["ButtonBackgroundPointerOver"] = Pal.Transparent;
        StandaloneIconButton.Resources["ButtonBackgroundPressed"] = Pal.Transparent;

        AppWin.Closing += (_, _) =>
        {
            // Close any open download modal windows first (their Closed
            // handlers must not reopen queued info windows while exiting).
            _downloadWindowsClosing = true;
            foreach (var modalWin in _downloadModalWindows.ToList())
            {
                try { modalWin.Close(); } catch { }
            }
            SaveWindowBounds();
            SaveSessionNow();
            // Persist final download states (running ones reload paused).
            foreach (var download in _downloads)
            {
                try { _store.SaveDownload(download); } catch { }
            }
            _store.Save();
        };

        StartSuspendTimer();

        // Opened from a .wbpage file: stay hidden (only its app window shows).
        // The startup screen is built later if the main window is shown
        // (Controllers/WebPageFileHost.cs).
        _headless = startHidden;
        if (!startHidden) RunStartupScreen();
    }

    // Startup screen (moved verbatim from the constructor): reopen the account that was active at close,
    // without a password prompt, when it can be opened silently (plain
    // vault, or its password is stored DPAPI-protected for this Windows
    // user). Settings > On startup > Account on startup can turn this
    // off (StartupOpenLastAccount=false): every launch then shows the
    // accounts page to pick an account, and the first pick still
    // honors the On-startup tab behavior below. ExitToAccountsSelection
    // also clears the active account, so going to the accounts page is
    // the explicit opt-out for that launch. A locked account with no
    // stored password (for example on first launch after this feature
    // was added) falls back to the accounts page, where opening it
    // prompts once and stores the password.
    private void RunStartupScreen()
    {
        var activeAccountId = _store.Data.ActiveAccountId;
        if (_store.Data.Settings.StartupOpenLastAccount &&
            activeAccountId is not null &&
            _store.AccountById(activeAccountId) is not null &&
            (!_store.IsAccountLocked(activeAccountId) ||
             _store.TryUnlockAccountWithStoredPassword(activeAccountId)))
        {
            // Initial launch only: honor Settings > On startup.
            EnterAccount(activeAccountId, applyStartupBehavior: true);
        }
        else
        {
            // The first account entered from the selection still honors
            // the On-startup setting (consumed in EnterAccount).
            _pendingStartupBehavior = true;
            ShowAccountsSelection();
        }
    }

    /* ------------------------------------------------------------ window chrome */

    private IntPtr Hwnd => _hwnd == IntPtr.Zero
        ? _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this)
        : _hwnd;

    private Microsoft.UI.Windowing.AppWindow AppWin =>
        _appWindow ??= Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
            Microsoft.UI.Win32Interop.GetWindowIdFromWindow(Hwnd));

    private OverlappedPresenter? Presenter => AppWin.Presenter as OverlappedPresenter;

    private void InitWindowChrome()
    {
        AppWin.Title = "Browser UI";
        // Window/taskbar icon from the app icon file next to the exe
        // (same file as the exe ApplicationIcon; fall back silently).
        try
        {
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "browser.ico");
            if (System.IO.File.Exists(iconPath)) AppWin.SetIcon(iconPath);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Window icon failed {ex.GetType().Name}");
        }
        RestoreWindowBounds();
        // Hide the system title bar + caption buttons: the custom buttons
        // in the headers replace them (border stays for resizing). No
        // SetTitleBar mapping is registered; dragging is provided by
        // InputNonClientPointerSource caption regions (see below), which
        // require ExtendsContentIntoTitleBar on the AppWindow title bar.
        AppWin.TitleBar.ExtendsContentIntoTitleBar = true;
        Presenter?.SetBorderAndTitleBar(true, false);
        AppWin.Changed += (_, _) => UpdateTitleBarRegions();
        StandaloneHeader.SizeChanged += (_, _) => UpdateTitleBarRegions();
        WorkspaceHeader.SizeChanged += (_, _) => UpdateTitleBarRegions();
        TabsHost.SizeChanged += (_, _) => { UpdateTitleBarRegions(); TabsHostWidthChanged(); };
        // A window resize that merely shrinks/grows the tabs cell must
        // also re-lay the strip (TabsHostWidthChanged measures the cell).
        WorkspaceTabsCell.SizeChanged += (_, _) => TabsHostWidthChanged();
        UpdateMaximizeGlyphs();
        UpdateTitleBarRegions();
    }

    // Restore the bounds saved on the last close. A saved size under
    // 300px on either side (or a rect no longer on any display) falls
    // back to the default size at the system position.
    private void RestoreWindowBounds()
    {
        if (_store.WindowBounds is { } b && b.Width >= 300 && b.Height >= 300)
        {
            var rect = new Windows.Graphics.RectInt32(b.X, b.Y, b.Width, b.Height);
            if (IsOnVisibleDisplay(rect))
            {
                AppWin.MoveAndResize(rect);
                return;
            }
        }
        AppWin.Resize(new Windows.Graphics.SizeInt32(1280, 800));
    }

    private static bool IsOnVisibleDisplay(Windows.Graphics.RectInt32 rect)
    {
        try
        {
            foreach (var area in DisplayArea.FindAll())
            {
                var work = area.WorkArea;
                int overlapW = Math.Min(rect.X + rect.Width, work.X + work.Width) - Math.Max(rect.X, work.X);
                int overlapH = Math.Min(rect.Y + rect.Height, work.Y + work.Height) - Math.Max(rect.Y, work.Y);
                if (overlapW >= 100 && overlapH >= 40) return true;
            }
            return false;
        }
        catch { return true; } // check unavailable: trust the saved bounds
    }

    // Capture bounds for the next launch. Only Normal counts: Maximized/
    // Minimized report the work area / off-screen rect, so closing in
    // those states keeps the previously saved Normal bounds. Fullscreen
    // reports the display; save its pre-fullscreen rect instead.
    private void SaveWindowBounds()
    {
        Windows.Graphics.PointInt32 pos;
        Windows.Graphics.SizeInt32 size;
        if (_fullScreenActive)
        {
            pos = _fsPrevPos;
            size = _fsPrevSize;
        }
        else if (Presenter?.State == OverlappedPresenterState.Restored)
        {
            pos = AppWin.Position;
            size = AppWin.Size;
        }
        else return;
        _store.WindowBounds = (pos.X, pos.Y, size.Width, size.Height);
    }

    private void WireCaptionButtons()
    {
        // No PointerEntered/Exited handlers: the template PointerOver/
        // Pressed states (pointed at our colors in SetCaptionButtonResources)
        // own hover/leave. Handler-driven Background toggling flickers
        // when the pointer crosses inner elements (icon/text) in a button.
        SetCaptionButtonResources();
    }

    // Per-button template-state colors for the caption buttons: the
    // handlers' Background assignments are overridden by the default
    // PointerOver/Pressed states, so point those states at our colors
    // (header-line tint, red for close) via button-local resources.
    private void SetCaptionButtonResources()
    {
        (Button Btn, bool IsClose)[] caption =
        {
            (MinBtnW, false), (MaxBtnW, false), (MinBtnS, false), (MaxBtnS, false),
            (CloseBtnW, true), (CloseBtnS, true),
        };
        foreach (var (btn, isClose) in caption)
        {
            var hover = isClose ? Pal.Brush("#E7000F") : Pal.TabHover;
            btn.Resources["ButtonBackgroundPointerOver"] = hover;
            btn.Resources["ButtonBackgroundPressed"] = hover;
            if (isClose) btn.Resources["ButtonForegroundPointerOver"] = Pal.White;
        }
    }

    private void UpdateMaximizeGlyphs()
    {
        // Segoe MDL2 caption glyphs (same set as the download modal):
        // E922 = maximize, E923 = restore (un-maximize).
        var glyph = Presenter?.State == OverlappedPresenterState.Maximized ? "\uE923" : "\uE922";
        if (MaxBtnW.Content is FontIcon a) a.Glyph = glyph;
        if (MaxBtnS.Content is FontIcon b) b.Glyph = glyph;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => Presenter?.Minimize();

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        SaveWindowBounds();
        SaveSessionNow();
        _store.Save();
        AppWin.Hide();
        Application.Current.Exit();
    }

    private void ToggleMaximize()
    {
        var p = Presenter;
        if (p is null) return;
        if (p.State == OverlappedPresenterState.Maximized) p.Restore(); else p.Maximize();
        UpdateMaximizeGlyphs();
    }

    private void Header_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsFromButton(e.OriginalSource)) return;
        ToggleMaximize();
    }

    // System drag regions: with the title bar hidden, the empty header
    // area is registered as a caption (drag) region and every interactive
    // element in it as passthrough, so Windows moves the window itself
    // (smooth native drag, including restore-on-drag when maximized).
    private Microsoft.UI.Input.InputNonClientPointerSource? _nonClientInput;

    private void UpdateTitleBarRegions()
    {
        if (RootGrid.DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(UpdateTitleBarRegions);
            return;
        }
        var source = _nonClientInput ??=
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWin.Id);
        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1d;
        var header = WorkspaceHeader.Visibility == Visibility.Visible ? WorkspaceHeader : StandaloneHeader;
        double headerDip = header.ActualHeight > 0 ? header.ActualHeight : 40;
        int headerPx = (int)Math.Round(headerDip * scale);
        int widthPx = Math.Max(AppWin.Size.Width, 0);
        source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption,
            new[] { new Windows.Graphics.RectInt32(0, 0, widthPx, headerPx) });

        var passthrough = new List<Windows.Graphics.RectInt32>();
        var buttons = new List<Button>();
        CollectButtons(header, buttons);
        // Tab headers are ChromeTabs, not Buttons: without their
        // rects here the caption region above swallows tab presses
        // and a tab drag moves the window instead of reordering.
        // Register each strip item as passthrough, and skip buttons
        // inside a tab (its close X) whose rects the tab rect covers.
        buttons.RemoveAll(b => IsInsideTabBorder(b));
        var passthroughElements = new List<FrameworkElement>(buttons);
        if (header == WorkspaceHeader)
            passthroughElements.AddRange(TabsHost.StripTabItems());
        // The sidebar spans the full window height, so its top app icon
        // sits inside the 40dp caption row but outside the headers:
        // register it as passthrough too or clicks would drag the window.
        if (!passthroughElements.Contains(SidebarAppIconBtn) &&
            SidebarAppIconBtn is { Visibility: Visibility.Visible, ActualWidth: > 0 })
            passthroughElements.Add(SidebarAppIconBtn);
        foreach (var element in passthroughElements)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;
            try
            {
                var bounds = element.TransformToVisual(RootGrid)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                int x = Math.Clamp((int)Math.Round(bounds.X * scale), 0, widthPx);
                int y = Math.Clamp((int)Math.Round(bounds.Y * scale), 0, headerPx);
                int w = Math.Clamp((int)Math.Round(bounds.Width * scale), 0, Math.Max(0, widthPx - x));
                int h = Math.Clamp((int)Math.Round(bounds.Height * scale), 0, Math.Max(0, headerPx - y));
                if (w > 0 && h > 0)
                    passthrough.Add(new Windows.Graphics.RectInt32(x, y, w, h));
            }
            catch { /* element not yet in the visual tree */ }
        }
        source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, passthrough.ToArray());
    }

    // True when the element sits inside a tab header (a ChromeTab
    // of the strip, or the header Border RefreshTabs tags with the
    // tab id), e.g. a tab's close X.
    private static bool IsInsideTabBorder(DependencyObject? element)
    {
        var cur = element;
        while (cur is not null)
        {
            if (cur is ChromeTab) return true;
            if (cur is Border { Tag: string }) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static void CollectButtons(DependencyObject root, List<Button> into)
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is Button btn) into.Add(btn);
            CollectButtons(child, into);
        }
    }

    private static bool IsFromButton(object? source)
    {
        var cur = source as DependencyObject;
        while (cur is not null)
        {
            if (cur is Button) return true;
            cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void StandaloneIconButton_Click(object sender, RoutedEventArgs e)
    {
        // The standalone header only exists on the accounts page, so the
        // app icon simply (re)shows that one page.
        ShowAccountsSelection();
    }

    /* ------------------------------------------------------------ screen switching */

    // The single accounts page (PageAccountsSelection): pick an account
    // to enter its workspace, add a new one, or edit/delete existing
    // ones. There is deliberately no way back to the browser from here
    // without choosing an account first.
    private void ShowAccountsSelection()
    {
        _screen = "accounts";
        StandaloneTitle.Text = Localizer.T("Accounts");
        ApplyScreen();
        RefreshAccountsSelection();
        Localizer.Apply(RootGrid);
    }

    private void ShowWorkspaceScreen()
    {
        _screen = "workspace";
        ApplyScreen();
    }

    private void ApplyScreen()
    {
        bool ws = _screen == "workspace";
        WorkspaceScreen.Visibility = ws ? Visibility.Visible : Visibility.Collapsed;
        // Sidebar strip is part of the shell on every screen (flush with
        // the left/top/bottom edges): on the accounts page it stays
        // visible with its workspace-only buttons disabled, so that page
        // reads as the app's first page instead of a standalone window.
        UpdateSidebarForScreen(ws);
        // Translation popovers only make sense inside a workspace tab.
        if (!ws) CloseTranslatePopover();
        // Toolbar row exists only in the workspace.
        NavBar.Visibility = ws ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceHeader.Visibility = ws ? Visibility.Visible : Visibility.Collapsed;
        StandaloneHeader.Visibility = ws ? Visibility.Collapsed : Visibility.Visible;
        AccountsSelectionScreen.Visibility = _screen == "accounts" ? Visibility.Visible : Visibility.Collapsed;
        UpdateTitleBarRegions();
    }

    /* ------------------------------------------------------------ theme */

    // The in-app light/dark setting is also pushed to the application
    // level so other top-level windows (download modals, Dialog/WindowTemplate
    // instances with RequestedTheme=Default) inherit the app's theme
    // instead of the system theme.
    private void SyncApplicationTheme()
    {
        try
        {
            Application.Current.RequestedTheme =
                Pal.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        }
        catch { }
    }

    private void ApplyTheme()
    {
        Pal = new ShellColors(_store.Data.Settings.Theme == "dark");
        RootGrid.RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light;
        SyncApplicationTheme();
        StandaloneIconButton.Background = Pal.Transparent;
        StandaloneIconButton.Resources["ButtonBackgroundPointerOver"] = Pal.Transparent;
        StandaloneIconButton.Resources["ButtonBackgroundPressed"] = Pal.Transparent;
        SetCaptionButtonResources();
        ApplySidebarTheme();
        RefreshBookmarksPanelTheme();
        RefreshAppsPanelTheme();
        RefreshSocialPanelTheme();
        RefreshAiPanelTheme();
        RefreshBackendPanelTheme();
        RefreshDeveloperPanelTheme();
        RefreshDesignPanelTheme();
        RefreshJobsPanelTheme();
        RefreshGeminiPanelTheme();
        RefreshChatGptPanelTheme();
        RefreshAccountPanelTheme();
        RefreshProfilePanelTheme();
        RefreshAll();
        RefreshOpenDownloadModalThemes();
    }

    // Physical mirror state for the one-time caption-button order reversal.
    private bool _captionsMirrored;

    // Whole-window mirror for the current language. The static shell
    // elements (created from XAML) do not re-mirror when FlowDirection
    // changes at runtime, so the shell layout is swapped physically here:
    // sidebar column <-> content column, header caption clusters to the
    // opposite end (with their button order reversed), side panels open
    // from the right in Arabic, popovers anchor at the end side. The shell
    // grid itself stays LTR (its columns are the physical swap); content
    // subtrees take the shell direction so freshly built pages flow RTL.
    private void ApplyShellDirection()
    {
        bool rtl = Localizer.IsArabic;

        RootGrid.FlowDirection = FlowDirection.LeftToRight;
        WorkspaceHeader.FlowDirection = FlowDirection.LeftToRight;
        StandaloneHeader.FlowDirection = FlowDirection.LeftToRight;
        // The TabView strip mirrors itself with the shell direction
        // (RefreshTabs no longer reverses children physically); it
        // stretches over the whole tabs cell, whose margin mirrors
        // with it (4dp at the start edge).
        TabsHost.FlowDirection = Localizer.ShellFlowDirection;
        WorkspaceTabsCell.Margin = rtl ? new Thickness(8, 6, 4, 0) : new Thickness(4, 6, 8, 0);
        WorkspaceScreen.FlowDirection = Localizer.ShellFlowDirection;
        AccountsSelectionScreen.FlowDirection = Localizer.ShellFlowDirection;
        ContentHost.FlowDirection = Localizer.ShellFlowDirection;
        BannersHost.FlowDirection = Localizer.ShellFlowDirection;

        // Sidebar strip swaps sides with the content column.
        int contentCol = rtl ? 0 : 2;
        int sidebarCol = rtl ? 2 : 0;
        Grid.SetColumn(WorkspaceHeader, contentCol);
        Grid.SetColumn(StandaloneHeader, contentCol);
        Grid.SetColumn(NavBar, contentCol);
        Grid.SetColumn(AccountsSelectionScreen, contentCol);
        Grid.SetColumn(WorkspaceScreen, contentCol);
        Grid.SetColumn(SidebarHost, sidebarCol);
        Grid.SetColumn(SuggestionsHost, contentCol);
        Grid.SetColumn(FindBarHost, contentCol);
        Grid.SetColumn(ChromeMenuHost, contentCol);
        Grid.SetColumn(DownloadsPopoverHost, contentCol);
        Grid.SetColumn(TranslatePopoverHost, contentCol);
        ApplyRootColumns(true);

        // Headers: caption buttons move to the opposite end, tabs/title
        // start from the other side (close button ends up at the far end).
        WorkspaceHeader.ColumnDefinitions[0].Width = rtl ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        WorkspaceHeader.ColumnDefinitions[1].Width = rtl ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        Grid.SetColumn(WorkspaceTabsCell, rtl ? 1 : 0);
        Grid.SetColumn(WorkspaceCaptionPanel, rtl ? 0 : 1);
        Grid.SetColumn(StandaloneCaptionPanel, rtl ? 0 : 2);
        // Accounts tab (icon + title inside it) sits at the start edge.
        Grid.SetColumn(AccountsTabBorder, rtl ? 2 : 0);
        AccountsTabBorder.HorizontalAlignment = rtl ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        AccountsTabBorder.Margin = rtl ? new Thickness(0, 8, 4, 0) : new Thickness(4, 8, 0, 0);
        if (rtl != _captionsMirrored)
        {
            _captionsMirrored = rtl;
            ReverseChildren(WorkspaceCaptionPanel);
            ReverseChildren(StandaloneCaptionPanel);
        }

        // Side panels open from the start edge (physical right in Arabic);
        // their content roots flow with the language inside the LTR panes.
        foreach (var split in new SplitView[] { AccountSplitView, JobsSplitView, DesignSplitView, DeveloperSplitView, BackendSplitView, AiSplitView, SocialSplitView, AppsSplitView, BookmarksSplitView })
        {
            split.FlowDirection = FlowDirection.LeftToRight;
            split.PanePlacement = rtl ? SplitViewPanePlacement.Right : SplitViewPanePlacement.Left;
        }
        foreach (var host in new FrameworkElement[] { ProfilePanelHost, AccountPanelHost, JobsPanelHost, DesignPanelHost, DeveloperPanelHost, BackendPanelHost, AiPanelHost, SocialPanelHost, AppsPanelHost, BookmarksPanelHost, GeminiPanelHost })
            host.FlowDirection = Localizer.ShellFlowDirection;

        // The Gemini chat overlay opens from the toolbar's end edge — the
        // opposite side of the sidebar panels above.
        GeminiPanelHost.HorizontalAlignment = rtl ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ChatGptPanelHost.HorizontalAlignment = rtl ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ProfilePanelHost.HorizontalAlignment = rtl ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        // End-anchored popovers sit at the window's end side.
        var endAlign = rtl ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        FindBarHost.HorizontalAlignment = endAlign;
        ChromeMenuHost.HorizontalAlignment = endAlign;
        DownloadsPopoverHost.HorizontalAlignment = endAlign;

        // Suggestions follow the shell direction and the omnibox pill's
        // own width (not a fixed almost-full-window margin); aligned
        // after the nav bar mirrors so its pill is in its final place.
        SuggestionsHost.FlowDirection = Localizer.ShellFlowDirection;
        NavBar.RefreshLayoutDirection();
        AlignSuggestionsToOmnibox();
    }

    // Root column widths for the current direction: sidebar strip (56/0)
    // and star content swap sides in Arabic; the gap column stays at 0
    // so the strip sits flush against the content.
    private void ApplyRootColumns(bool workspace)
    {
        bool rtl = Localizer.IsArabic;
        var sidebar = new GridLength(workspace ? 56 : 0);
        var gap = new GridLength(0);
        var star = new GridLength(1, GridUnitType.Star);
        SidebarColumn.Width = rtl ? star : sidebar;
        ContentColumn.Width = rtl ? sidebar : star;
        SidebarGapColumn.Width = gap;
    }

    private static void ReverseChildren(Panel panel)
    {
        var items = panel.Children.ToList();
        panel.Children.Clear();
        for (int i = items.Count - 1; i >= 0; i--) panel.Children.Add(items[i]);
    }

    // Instant language switch (no restart): switches the language, mirrors
    // the whole window in Arabic (or restores LTR in English), rebuilds
    // every shell screen/page in the new language and re-translates the
    // static XAML parts.
    private void ApplyLanguage()
    {
        var previousLanguage = Localizer.Language;
        Localizer.SetLanguage(_store.Data.Settings.Language);
        ApplyShellDirection();
        CloseTranslatePopover();

        // Web pages get a fresh translation offer in the new language; a
        // page translated into the previous UI language goes back to original.
        foreach (var tab in _tabs)
        {
            tab.TranslationOffered = false;
            tab.TranslationFailed = false;
            tab.TranslationBusy = false;
            if (tab.Translated && tab.TranslationLanguage == previousLanguage &&
                tab.View?.CoreWebView2 is { } core)
            {
                tab.Translated = false;
                tab.TranslationLanguage = "";
                tab.TranslationTarget = DefaultTranslationTarget();
                _ = PageTranslator.RestoreAsync(core);
            }
            else if (!tab.Translated)
            {
                tab.TranslationTarget = DefaultTranslationTarget();
            }
        }

        if (_screen != "workspace")
            StandaloneTitle.Text = Localizer.T("Accounts");
        RefreshAccountsSelection();
        if (_screen == "workspace") RefreshWorkspace();
        RefreshBookmarksPanelContent();
        RefreshAppsPanelContent();
        RefreshSocialPanelContent();
        RefreshAiPanelContent();
        RefreshBackendPanelContent();
        RefreshDeveloperPanelContent();
        RefreshDesignPanelContent();
        RefreshJobsPanelContent();
        RefreshGeminiPanelContent();
        RefreshChatGptPanelContent();
        RefreshAccountPanelContent();
        RefreshProfilePanelContent();
        RefreshSidebarAccountButton();
        Localizer.Apply(RootGrid);
    }

    private void RefreshAll()
    {
        switch (_screen)
        {
            case "accounts": RefreshAccountsSelection(); break;
            default: RefreshWorkspace(); break;
        }
    }

    /* ------------------------------------------------------------ keyboard */

    private void PaletteAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OpenCommandPalette();
    }

    private void NewTabAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace" && ActiveAccount is not null)
            CreateTab(ActiveAccount.Id, internalKind: "home");
    }

    private void CloseTabAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace" && ActiveTab is not null)
            CloseTab(ActiveTab.Id);
    }

    private void AddressAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace")
        {
            NavBar.FocusOmnibox();
        }
    }

    private void ReloadAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ReloadActiveTab();
    }

    private void FindAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace") OpenFindBar();
    }

    private void DownloadsAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace") OpenDownloads();
    }

    private void BookmarkAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        // Same path as the omnibox star; the store is the source of truth.
        if (_screen == "workspace") NavBar_BookmarkToggled(null, !NavBar.IsBookmarked);
    }

    private void PrintAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace") _ = PrintActiveTabAsync();
    }

    private void DevToolsAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace") _ = DevOpenNativeForCurrentAsync();
    }

    private void ScreenshotAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_screen == "workspace") _ = CapturePageScreenshotToClipboardAsync();
    }

    private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            if (_previewActive) { CancelScreenshotPreview(); e.Handled = true; }
            else if (_snipActive) { CancelScreenSnip(); e.Handled = true; }
            else if (ChromeMenuHost.Visibility == Visibility.Visible) CloseChromeMenu();
            else if (OverlayHost.Visibility == Visibility.Visible) CloseOverlay();
            else if (_profilePanelOpen) CloseProfilePanel();
            else if (FindBarHost.Visibility == Visibility.Visible) CloseFindBar();
            else if (SuggestionsHost.Visibility == Visibility.Visible) HideSuggestions();
        }
    }

    /* ------------------------------------------------------------ file pickers (unpackaged init) */

    private async Task<Windows.Storage.StorageFile?> PickOpenFileAsync(string extension, string label)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(extension);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            _ = label;
            return await picker.PickSingleFileAsync();
        }
        catch
        {
            return null;
        }
    }

    // Bookmark exports are .html normally, but the seed copy is .txt.
    private async Task<Windows.Storage.StorageFile?> PickBookmarkFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            picker.FileTypeFilter.Add(".txt");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSingleFileAsync();
        }
        catch
        {
            return null;
        }
    }

    // Profile-picture picker for the account form (image types only).
    private async Task<Windows.Storage.StorageFile?> PickImageFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".gif");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSingleFileAsync();
        }
        catch
        {
            return null;
        }
    }

    // Extension import: an unpacked folder (manifest.json at its root).
    private async Task<string?> PickExtensionFolderAsync()
    {
        try
        {
            var picker = new FolderPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch
        {
            return null;
        }
    }

    // Extension import: a packed .zip or .crx archive.
    private async Task<string?> PickExtensionArchiveAsync()
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(".zip");
            picker.FileTypeFilter.Add(".crx");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Windows.Storage.StorageFile?> PickSaveFileAsync(string suggestedName)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = suggestedName,
            };
            picker.FileTypeChoices.Add("JSON file", new List<string> { ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSaveFileAsync();
        }
        catch
        {
            return null;
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = Localizer.T(title),
                Content = new TextBlock { Text = Localizer.T(message), TextWrapping = TextWrapping.Wrap },
                CloseButtonText = Localizer.T("OK"),
                XamlRoot = RootGrid.XamlRoot,
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // A dialog must never crash the shell.
        }
    }
}
