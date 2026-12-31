using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Apps side panel (the second sidebar button below the app icon, under
// Bookmarks). It is the pane of AppsSplitView (MainWindow.xaml) in Overlay
// mode, exactly like the bookmarks panel: it floats above the page
// content instead of occupying a layout column, so opening it never
// resizes the content (WebView2 included). The two panels share the left
// edge, so opening one closes the other. The panel lists every page saved
// as an app (pinned first), two app cards per row; each card shows the
// app's own icon (UiFactory.ServiceTile: captured favicon, else the
// service glyph tile) and clicking it launches the site as a standalone
// app window, like a card on the apps page. The right edge is a
// mouse-drag resize grip that sets SplitView.OpenPaneLength.
public sealed partial class MainWindow
{
    private const double AppsPanelMinWidth = 260;
    private const double AppsPanelMaxWidth = 560;
    private const double AppsPanelMinContentWidth = 320;

    private bool _appsPanelOpen;
    // Header toggle: false = cards launch separate windows (default),
    // true = cards open browser tabs instead. Session-scoped.
    private bool _appsPanelOpenInTabs;
    private double _appsPanelWidth = 360;
    private Grid _appsPanelContentHost = null!;

    /* ------------------------------------------------------------ build */

    private void BuildAppsPanel()
    {
        _appsPanelContentHost = new Grid
        {
            Background = Pal.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        var grip = new ResizeGripPanel
        {
            Width = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        // Transparent child so the whole 6px strip is hit-testable.
        grip.Children.Add(new Border { Background = Pal.Transparent });
        grip.UseHorizontalResizeCursor();
        AutomationProperties.SetName(grip, "Resize apps panel");
        ToolTipService.SetToolTip(grip, "Resize apps panel");
        WireAppsPanelResize(grip);

        // Light-dismiss is off (the pane closes only through this code);
        // if the pane is ever closed externally, keep the open flag and
        // the sidebar button visual in sync with the SplitView.
        AppsSplitView.PaneClosed += (_, _) =>
        {
            if (!_appsPanelOpen) return;
            _appsPanelOpen = false;
            if (_appsPanelContentHost is not null)
                _appsPanelContentHost.Children.Clear();
            ApplyAppsButtonVisual();
        };

        // LightDismissOverlayMode=Off only hides the dimming; a press
        // outside the pane still tries to light-dismiss it (the outer
        // dismiss popup even covers the sidebar strip, so a sidebar
        // press never reaches its button). When that press is over a
        // sidebar button, cancel the dismiss and queue the button's
        // toggle instead, so switching panels works in one click.
        // Presses elsewhere keep the normal light-dismiss close.
        // Programmatic closes clear _appsPanelOpen first, so they
        // always pass through.
        AppsSplitView.PaneClosing += (_, args) =>
        {
            if (!_appsPanelOpen) return;
            if (QueueSidebarToggleForCursor()) args.Cancel = true;
        };

        var root = new Grid();
        root.Children.Add(_appsPanelContentHost);
        root.Children.Add(grip);
        AppsPanelHost.Child = root;
        Localizer.Apply(root);
    }

    private void WireAppsPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = AppsSplitView.OpenPaneLength > 0
                ? AppsSplitView.OpenPaneLength : _appsPanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // RTL: the pane opens from the right, so dragging left widens it.
            SetAppsPanelWidth(startWidth + (Localizer.IsArabic ? startX - x : x - startX));
            e.Handled = true;
        };
        grip.PointerReleased += (_, e) =>
        {
            if (!resizing) return;
            resizing = false;
            try { grip.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
        };
        grip.PointerCanceled += (_, _) => resizing = false;
        grip.PointerCaptureLost += (_, _) => resizing = false;
    }

    /* ------------------------------------------------------------ open / close / width */

    private double ClampAppsPanelWidth(double width)
    {
        // Overlay pane: it floats above the content and never shrinks it,
        // but keep at least MinContentWidth of the workspace uncovered
        // (matters on small 13" screens).
        double workspaceW = WorkspaceScreen.ActualWidth > 0 ? WorkspaceScreen.ActualWidth : 1280;
        double maxAvailable = workspaceW - AppsPanelMinContentWidth;
        double max = Math.Max(AppsPanelMinWidth, Math.Min(AppsPanelMaxWidth, maxAvailable));
        return Math.Clamp(width, AppsPanelMinWidth, max);
    }

    private void SetAppsPanelWidth(double width)
    {
        _appsPanelWidth = ClampAppsPanelWidth(width);
        AppsSplitView.OpenPaneLength = _appsPanelWidth;
    }

    private void ToggleAppsPanel()
    {
        if (_appsPanelOpen) CloseAppsPanel();
        else OpenAppsPanel();
    }

    private void OpenAppsPanel()
    {
        if (ActiveAccount is null) return;
        // All panels share the left edge: show only one at a time.
        CloseBookmarksPanel();
        CloseSocialPanel();
        CloseAiPanel();
        CloseBackendPanel();
        CloseDeveloperPanel();
        CloseDesignPanel();
        CloseJobsPanel();
        CloseAccountPanel();
        if (_appsPanelOpen)
        {
            RefreshAppsPanelContent();
            return;
        }
        _appsPanelOpen = true;
        AppsSplitView.OpenPaneLength = ClampAppsPanelWidth(_appsPanelWidth);
        AppsSplitView.IsPaneOpen = true;
        ApplyAppsButtonVisual();
        RefreshAppsPanelContent();
    }

    private void CloseAppsPanel()
    {
        if (!_appsPanelOpen && !AppsSplitView.IsPaneOpen) return;
        // Clear the flag before closing the pane so the PaneClosed
        // handler above (external-close sync) stays a no-op here.
        _appsPanelOpen = false;
        AppsSplitView.IsPaneOpen = false;
        if (_appsPanelContentHost is not null)
            _appsPanelContentHost.Children.Clear();
        ApplyAppsButtonVisual();
    }

    private void ApplyAppsButtonVisual()
    {
        if (SidebarAppsBtn is null) return;
        bool selected = _appsPanelOpen || IsSidebarPageActive("apps");
        if (SidebarAppsBtn.Content is MaterialIcon icon)
            icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        SidebarAppsBtn.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
        SidebarAppsBtn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        SidebarAppsBtn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        RefreshCustomSidebarButtonVisuals();
    }

    /* ------------------------------------------------------------ refresh hooks */

    // App data changed (installed, pinned, removed, language switch):
    // rebuild the card list in place so a panel left open behind a form
    // or the apps page stays current.
    private void RefreshAppsPanelContent()
    {
        if (!_appsPanelOpen) return;
        if (ActiveAccount is null) { CloseAppsPanel(); return; }
        if (_appsPanelContentHost is null) return;
        _appsPanelContentHost.Children.Clear();
        _appsPanelContentHost.Children.Add(BuildAppsPanelBody());
    }

    private void RefreshAppsPanelTheme()
    {
        if (AppsPanelHost is null) return;
        AppsPanelHost.Background = Pal.Surface;
        AppsPanelHost.BorderBrush = Pal.LineSoft;
        ApplyAppsButtonVisual();
        RefreshAppsPanelContent();
    }

    /* ------------------------------------------------------------ body */

    private FrameworkElement BuildAppsPanelBody()
    {
        var accountById = _store.Data.Accounts.ToDictionary(a => a.Id);
        // Pinned first, then the stored (drag-to-reorder) list order.
        var apps = _store.Data.Apps
            .Where(a => a.ShowInApps)
            .OrderByDescending(a => a.Pinned)
            .ToList();

        var root = new Grid { Background = Pal.Surface };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid
        {
            ColumnSpacing = 4,
            Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerIcon = UiFactory.Icon(Glyphs.Grid, 16, Pal.Accent);
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titleText = UiFactory.Text(Localizer.T("Apps"), 14, Pal.Ink, UiWeight.SemiBold, trim: true);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.Margin = new Thickness(4, 0, 4, 0);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var toggleOpenMode = BmMakeButton(false, true,
            UiFactory.Icon(_appsPanelOpenInTabs
                    ? Material.Icons.MaterialIconKind.TabPlus : Material.Icons.MaterialIconKind.WindowOpen,
                14, _appsPanelOpenInTabs ? Pal.Accent : Pal.Ink), null, 30,
            _appsPanelOpenInTabs
                ? "Open in tabs — click to switch to separate windows"
                : "Open in separate windows — click to switch to tabs",
            () => { _appsPanelOpenInTabs = !_appsPanelOpenInTabs; RefreshAppsPanelContent(); });
        toggleOpenMode.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(toggleOpenMode, 2);
        header.Children.Add(toggleOpenMode);

        var manage = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Settings, 14, Pal.Ink), null, 30,
            "Manage apps", () => { CloseAppsPanel(); OpenInternalPage("apps"); });
        manage.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(manage, 3);
        header.Children.Add(manage);

        var close = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 13, Pal.Ink), null, 30,
            "Close", () => CloseAppsPanel());
        close.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(close, 4);
        header.Children.Add(close);
        root.Children.Add(header);

        var divider = new Border { Height = 1, Background = Pal.LineSoft };
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(8, 8, 8, 12) };
        if (apps.Count == 0)
        {
            body.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Child = UiFactory.Text(
                    Localizer.T("No apps yet. Install any page as an app to see it here."), 12, Pal.Muted),
            });
        }
        else
        {
            // Exactly two app cards per row: each row is a Grid with two
            // equal Star columns, so the cards stretch with the pane
            // width (resizable, and the same on 13" / 15.6" screens). A
            // partial last row keeps the same half-width card.
            for (int i = 0; i < apps.Count; i += 2)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int c = 0; c < 2 && i + c < apps.Count; c++)
                {
                    var card = AppsPanelAppCard(apps[i + c], accountById);
                    Grid.SetColumn(card, c);
                    row.Children.Add(card);
                }
                body.Children.Add(row);
            }
        }

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body,
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        Localizer.Apply(root);
        return root;
    }

    // One saved-as-app page as a card: the app icon on top (captured
    // favicon when present, else the service glyph tile), then the name
    // and the host line (plus a pinned star). Clicking launches the site
    // in its own app window, like a card on the apps page.
    private FrameworkElement AppsPanelAppCard(AppEntry app, Dictionary<string, Account> accountById)
    {
        var capturedApp = app;
        var meta = ServiceCatalog.Meta(capturedApp.Service);
        string appName = string.IsNullOrWhiteSpace(capturedApp.Name) ? meta.Label : capturedApp.Name;
        string host = ServiceCatalog.HostOf(capturedApp.Url);

        var tile = UiFactory.ServiceTile(Pal, capturedApp, 40);
        tile.HorizontalAlignment = HorizontalAlignment.Center;

        var nameText = UiFactory.Text(appName, 13, Pal.Ink, UiWeight.SemiBold, trim: true);
        nameText.TextWrapping = TextWrapping.Wrap;
        nameText.MaxLines = 2;
        nameText.TextAlignment = TextAlignment.Center;
        nameText.HorizontalAlignment = HorizontalAlignment.Center;

        string sub = string.IsNullOrEmpty(host) ? meta.Label : host;
        var account = accountById.GetValueOrDefault(capturedApp.AccountId);
        if (account is not null && ActiveAccount is not null && account.Id != ActiveAccount.Id)
            sub = $"{sub} · {account.Name}";
        var subText = UiFactory.Text(sub, 11, Pal.Muted, trim: true);
        subText.TextAlignment = TextAlignment.Center;
        subText.HorizontalAlignment = HorizontalAlignment.Center;

        var texts = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        texts.Children.Add(nameText);
        texts.Children.Add(subText);

        var content = new StackPanel { Margin = new Thickness(10, 12, 10, 10), Spacing = 8 };
        content.Children.Add(tile);
        content.Children.Add(texts);

        var cardBody = new Grid();
        cardBody.Children.Add(content);
        if (capturedApp.Pinned)
        {
            var pinnedMark = UiFactory.Icon(Glyphs.StarFill, 14, Pal.StarGold);
            pinnedMark.HorizontalAlignment = HorizontalAlignment.Right;
            pinnedMark.VerticalAlignment = VerticalAlignment.Top;
            pinnedMark.Margin = new Thickness(0, 6, 6, 0);
            cardBody.Children.Add(pinnedMark);
        }

        var surface = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Chrome,
            Child = cardBody,
        };
        AutomationProperties.SetName(surface, appName);

        // Right-click menu: the same open/edit/remove actions as the
        // apps page card (rename form, uninstall dialog).
        var cardFlyout = new MenuFlyout();
        MenuFlyoutItem FlyoutItem(string text, Action onClick, bool danger = false)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Foreground = danger ? Pal.Danger : Pal.Ink,
            };
            item.Click += (_, _) => onClick();
            return item;
        }
        cardFlyout.Items.Add(FlyoutItem(Localizer.T("Open app"), () =>
        {
            LaunchAppAsWindow(capturedApp);
            CloseAppsPanel();
        }));
        cardFlyout.Items.Add(FlyoutItem(Localizer.T("Open in tab"), () =>
        {
            OpenAppEntryInTab(capturedApp);
            CloseAppsPanel();
        }));
        cardFlyout.Items.Add(new MenuFlyoutSeparator());
        cardFlyout.Items.Add(FlyoutItem(Localizer.T("Rename app"),
            () => OpenRenameApp(capturedApp)));
        cardFlyout.Items.Add(FlyoutItem(Localizer.T("Uninstall app"), async () =>
        {
            var choice = await ConfirmUninstallAsync(capturedApp);
            ApplyUninstallChoice(capturedApp, choice);
            if (choice != UninstallChoice.Cancel) RefreshAppsPanelContent();
        }, danger: true));
        AutomationProperties.SetName(cardFlyout, $"More actions for {appName}");
        surface.ContextFlyout = cardFlyout;

        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Chrome;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            // Right-press belongs to the context flyout, not launch.
            if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
            if (_appsPanelOpenInTabs)
            {
                OpenAppEntryInTab(capturedApp);
                CloseAppsPanel();
            }
            else
            {
                LaunchAppAsWindow(capturedApp);
                CloseAppsPanel();
            }
        };
        return surface;
    }
}
