using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using BrowserUI.Common;
using BrowserUI.Models;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Social media side panel (the sidebar button under Apps). It is the pane
// of SocialSplitView (MainWindow.xaml) in Overlay mode, exactly like the
// apps panel: it floats above the page content instead of occupying a
// layout column, so opening it never resizes the content (WebView2
// included). The panels share the left edge, so opening one closes the
// others. The panel lists the well-known social platforms, two cards per
// row; each card shows the platform's brand tile and clicking it launches
// the site as a standalone app window, like a card on the apps panel.
// The right edge is a mouse-drag resize grip that sets
// SplitView.OpenPaneLength.
public sealed partial class MainWindow
{
    private const double SocialPanelMinWidth = 260;
    private const double SocialPanelMaxWidth = 560;
    private const double SocialPanelMinContentWidth = 320;

    private bool _socialPanelOpen;
    // Header toggle: false = cards launch separate windows (default),
    // true = cards open browser tabs instead. Session-scoped.
    private bool _socialPanelOpenInTabs;
    private double _socialPanelWidth = 360;
    private Grid _socialPanelContentHost = null!;

    // One social site as shown/launched: a row of the general database
    // projected to a typed icon. Icon is the brand glyph when
    // Material.Icons has one, else the closest generic glyph; Color is
    // the brand color (IconForeground overrides the white tile icon
    // where white would vanish, e.g. Snapchat's yellow). Tile carries
    // the site's own shipped brand icon (Assets/SocialIcons/<key>.png)
    // for the app-window header, like the AI rows; the panel and the
    // management page build their own tile via SocialSiteTile.
    private sealed record SocialSite(string Key, string Label, string Url, string Color,
        MaterialIconKind Icon, string? IconForeground = null, SocialSiteEntry? Entry = null,
        FrameworkElement? Tile = null);

    // (The platform list itself lives in the general database —
    // global_social_sites, seeded once by AppStore — not in this
    // file any more, so every entry can be renamed or removed.)

    // Every site in the general list (global.db), migrated from the
    // legacy per-account "social:custom-*" app entries on first read.
    private List<SocialSite> EffectiveSocialSites()
    {
        MigrateLegacySocialSites();
        return _store.Data.SocialSites.Select(SocialSiteFromEntry).ToList();
    }

    private SocialSite SocialSiteFromEntry(SocialSiteEntry entry)
    {
        string color = entry.Color.Length == 7 && entry.Color.StartsWith('#')
            ? entry.Color : "#5B3DF5";
        var icon = Enum.TryParse<MaterialIconKind>(entry.Icon, false, out var parsed)
            ? parsed : MaterialIconKind.Web;
        string? iconFg = entry.IconForeground;
        if (string.IsNullOrWhiteSpace(iconFg) && color.Length == 7 &&
            int.TryParse(color[1..], System.Globalization.NumberStyles.HexNumber, null, out int rgb))
        {
            double lum = (0.299 * ((rgb >> 16) & 0xFF) + 0.587 * ((rgb >> 8) & 0xFF) + 0.114 * (rgb & 0xFF)) / 255.0;
            if (lum > 0.85) iconFg = "#202124";
        }
        string label = string.IsNullOrWhiteSpace(entry.Label)
            ? Services.ServiceCatalog.HostOf(entry.Url) : entry.Label;
        return new SocialSite(entry.Id, label, entry.Url, color, icon, iconFg, entry,
            SocialBrandTile(entry.Id, 28, 20));
    }

    // Brand-icon tile for a seeded social row: the site's own icon asset
    // (Assets/SocialIcons/<key>.png, extracted from the site's .ico) on a
    // white rounded tile, like the AI rows. Null for user-added sites
    // (no shipped asset), so callers fall back to the brand-color glyph
    // tile in the row's Color.
    private Border? SocialBrandTile(string key, double tileSize, double imageSize)
    {
        if (string.IsNullOrWhiteSpace(key) ||
            key.IndexOfAny(new[] { '/', '\\' }) >= 0) return null;
        string path = System.IO.Path.Combine(
            AppContext.BaseDirectory, "Assets", "SocialIcons", key + ".png");
        if (!System.IO.File.Exists(path)) return null;
        var image = new Image
        {
            Source = new BitmapImage(new Uri(path)),
            Width = imageSize,
            Height = imageSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var host = new Grid();
        host.Children.Add(image);
        var tile = UiFactory.BorderTile(Pal, "#FFFFFF", host, tileSize);
        tile.BorderBrush = Pal.LineSoft;
        tile.BorderThickness = new Thickness(1);
        return tile;
    }

    // Card tile for the panel / management page: the site's own brand
    // icon when a shipped asset exists, else the brand-color glyph tile.
    private FrameworkElement SocialSiteTile(SocialSite site, double tileSize)
    {
        var brand = SocialBrandTile(site.Key, tileSize, tileSize * 0.7);
        if (brand is not null) return brand;
        return UiFactory.BorderTile(Pal, site.Color,
            UiFactory.Icon(site.Icon, tileSize * 0.55,
                site.IconForeground is null ? Pal.White : Pal.Brush(site.IconForeground)), tileSize);
    }

    // Right-click menu for a site card in the social / AI / catalog
    // panels: the same open actions as a left click (app window or
    // browser tab) plus the edit/remove actions from the matching
    // management page, so a right press never launches the site.
    private MenuFlyout BuildSiteCardMenu(string label, Action openApp, Action openTab,
        Action edit, Action remove, Action? openProjects = null,
        string? projectsOwnerKind = null, string? projectsOwnerId = null)
    {
        var flyout = new MenuFlyout();
        MenuFlyoutItem Item(string text, Action onClick, bool danger = false)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Foreground = danger ? Pal.Danger : Pal.Ink,
            };
            item.Click += (_, _) => onClick();
            return item;
        }
        flyout.Items.Add(Item(Localizer.T("Open app"), openApp));
        flyout.Items.Add(Item(Localizer.T("Open in tab"), openTab));
        // Projects appears only for owners that actually have projects.
        if (openProjects is not null && projectsOwnerKind is not null &&
            ProjectsForOwner(projectsOwnerKind, projectsOwnerId ?? "").Count > 0)
            flyout.Items.Add(Item(Localizer.T("Projects"), openProjects));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(Item(Localizer.T("Edit"), edit));
        flyout.Items.Add(Item(Localizer.T("Remove"), remove, danger: true));
        AutomationProperties.SetName(flyout, $"More actions for {label}");
        return flyout;
    }

    // Edit form for a catalog site (social / AI / back-end / developer /
    // design / jobs) opened from a panel card's right-click menu: the
    // same fields the management pages edit inline (name / URL / brand
    // color), in a transient overlay like OpenRenameApp. The stored
    // icon is kept as-is (a shipped "<id>.png" brand asset or the glyph
    // chosen in the management page); validated values go to onSave.
    private void OpenSiteCardEditForm(string label, string url, string color,
        Action<string, string, string> onSave)
    {
        var nameBox = new AppTextBox { PlaceholderText = "e.g. My site", Text = label };
        var urlBox = new AppTextBox { PlaceholderText = "https://…", Text = url };
        var colorBox = new AppTextBox { PlaceholderText = "#5B3DF5", Text = color };

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader(Localizer.T("Edit"), label, CloseOverlay));
        root.Children.Add(UiFactory.Field(Pal, "Site name", nameBox));
        root.Children.Add(UiFactory.Field(Pal, "Site URL", urlBox));
        root.Children.Add(UiFactory.Field(Pal, "Brand color (hex, optional)", colorBox));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var saveBtn = UiFactory.PillButton(Pal, "Save", true, 36);
        saveBtn.Click += (_, _) =>
        {
            string newName = nameBox.Text.Trim();
            if (newName.Length == 0)
            {
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }
            string newUrl = url;
            string rawUrl = urlBox.Text.Trim();
            if (rawUrl.Length > 0)
            {
                newUrl = Services.ServiceCatalog.NormalizeAddress(rawUrl, _store.Data.Settings.SearchEngine);
                if (!Services.ServiceCatalog.IsNavigableScheme(newUrl))
                {
                    urlBox.BorderBrush = Pal.Brush("#B3261E");
                    urlBox.Focus(FocusState.Programmatic);
                    return;
                }
            }
            string newColor = colorBox.Text.Trim();
            if (newColor.Length == 0) newColor = color;
            else
            {
                if (!newColor.StartsWith('#') && newColor.Length == 6) newColor = "#" + newColor;
                if (newColor.Length != 7 || !newColor.StartsWith('#') ||
                    !int.TryParse(newColor[1..], System.Globalization.NumberStyles.HexNumber, null, out _))
                {
                    colorBox.BorderBrush = Pal.Brush("#B3261E");
                    colorBox.Focus(FocusState.Programmatic);
                    return;
                }
            }
            onSave(newName, newUrl, newColor);
            CloseOverlay();
        };
        buttons.Children.Add(saveBtn);
        root.Children.Add(buttons);

        OpenOverlay("site-edit", OverlayCard(root, OverlayWidth(448)));
        nameBox.Focus(FocusState.Programmatic);
    }

    // Sites added before the general table existed live as
    // "social:custom-*" app entries in account vaults (color|icon in
    // Notes). Move any currently in memory into the general list once,
    // so the management page can rename/remove them like the rest.
    private void MigrateLegacySocialSites()
    {
        var legacy = _store.Data.Apps
            .Where(a => a.Id.StartsWith("social:custom-", StringComparison.Ordinal))
            .ToList();
        if (legacy.Count == 0) return;
        bool migrated = false;
        foreach (var app in legacy)
        {
            string id = app.Id["social:".Length..];
            if (_store.Data.SocialSites.All(s => s.Id != id))
            {
                var parts = (app.Notes ?? "").Split('|');
                string color = parts.Length > 0 && parts[0].Trim().Length == 7 &&
                               parts[0].Trim().StartsWith('#') ? parts[0].Trim() : "#5B3DF5";
                string icon = parts.Length > 1 && Enum.TryParse<MaterialIconKind>(parts[1].Trim(), false, out _)
                    ? parts[1].Trim() : "Web";
                _store.Data.SocialSites.Add(new SocialSiteEntry
                {
                    Id = id,
                    Label = string.IsNullOrWhiteSpace(app.Name) ? Services.ServiceCatalog.HostOf(app.Url) : app.Name,
                    Url = app.Url,
                    Color = color,
                    Icon = icon,
                });
                migrated = true;
            }
            _store.Data.Apps.Remove(app);
        }
        if (migrated) _store.Save();
    }

    /* ------------------------------------------------------------ build */

    private void BuildSocialPanel()
    {
        _socialPanelContentHost = new Grid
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
        AutomationProperties.SetName(grip, "Resize social media panel");
        ToolTipService.SetToolTip(grip, "Resize social media panel");
        WireSocialPanelResize(grip);

        // Light-dismiss is off (the pane closes only through this code);
        // if the pane is ever closed externally, keep the open flag and
        // the sidebar button visual in sync with the SplitView.
        SocialSplitView.PaneClosed += (_, _) =>
        {
            if (!_socialPanelOpen) return;
            _socialPanelOpen = false;
            if (_socialPanelContentHost is not null)
                _socialPanelContentHost.Children.Clear();
            ApplySocialButtonVisual();
        };

        // LightDismissOverlayMode=Off only hides the dimming; a press
        // outside the pane still tries to light-dismiss it (the outer
        // dismiss popup even covers the sidebar strip, so a sidebar
        // press never reaches its button). When that press is over a
        // sidebar button, cancel the dismiss and queue the button's
        // toggle instead, so switching panels works in one click.
        // Presses elsewhere keep the normal light-dismiss close.
        // Programmatic closes clear _socialPanelOpen first, so they
        // always pass through.
        SocialSplitView.PaneClosing += (_, args) =>
        {
            if (!_socialPanelOpen) return;
            if (QueueSidebarToggleForCursor()) args.Cancel = true;
        };

        var root = new Grid();
        root.Children.Add(_socialPanelContentHost);
        root.Children.Add(grip);
        SocialPanelHost.Child = root;
        Localizer.Apply(root);
    }

    private void WireSocialPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = SocialSplitView.OpenPaneLength > 0
                ? SocialSplitView.OpenPaneLength : _socialPanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // RTL: the pane opens from the right, so dragging left widens it.
            SetSocialPanelWidth(startWidth + (Localizer.IsArabic ? startX - x : x - startX));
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

    private double ClampSocialPanelWidth(double width)
    {
        // Overlay pane: it floats above the content and never shrinks it,
        // but keep at least MinContentWidth of the workspace uncovered
        // (matters on small 13" screens).
        double workspaceW = WorkspaceScreen.ActualWidth > 0 ? WorkspaceScreen.ActualWidth : 1280;
        double maxAvailable = workspaceW - SocialPanelMinContentWidth;
        double max = Math.Max(SocialPanelMinWidth, Math.Min(SocialPanelMaxWidth, maxAvailable));
        return Math.Clamp(width, SocialPanelMinWidth, max);
    }

    private void SetSocialPanelWidth(double width)
    {
        _socialPanelWidth = ClampSocialPanelWidth(width);
        SocialSplitView.OpenPaneLength = _socialPanelWidth;
    }

    private void ToggleSocialPanel()
    {
        if (_socialPanelOpen) CloseSocialPanel();
        else OpenSocialPanel();
    }

    private void OpenSocialPanel()
    {
        if (ActiveAccount is null) return;
        // All panels share the left edge: show only one at a time.
        CloseBookmarksPanel();
        CloseAppsPanel();
        CloseAiPanel();
        CloseBackendPanel();
        CloseDeveloperPanel();
        CloseDesignPanel();
        CloseJobsPanel();
        CloseAccountPanel();
        if (_socialPanelOpen)
        {
            RefreshSocialPanelContent();
            return;
        }
        _socialPanelOpen = true;
        SocialSplitView.OpenPaneLength = ClampSocialPanelWidth(_socialPanelWidth);
        SocialSplitView.IsPaneOpen = true;
        ApplySocialButtonVisual();
        RefreshSocialPanelContent();
    }

    private void CloseSocialPanel()
    {
        if (!_socialPanelOpen && !SocialSplitView.IsPaneOpen) return;
        // Clear the flag before closing the pane so the PaneClosed
        // handler above (external-close sync) stays a no-op here.
        _socialPanelOpen = false;
        SocialSplitView.IsPaneOpen = false;
        if (_socialPanelContentHost is not null)
            _socialPanelContentHost.Children.Clear();
        ApplySocialButtonVisual();
    }

    private void ApplySocialButtonVisual()
    {
        if (SidebarSocialBtn is null) return;
        bool selected = _socialPanelOpen || IsSidebarPageActive("social");
        if (SidebarSocialBtn.Content is MaterialIcon icon)
            icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        SidebarSocialBtn.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
        SidebarSocialBtn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        SidebarSocialBtn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        RefreshCustomSidebarButtonVisuals();
    }

    /* ------------------------------------------------------------ refresh hooks */

    // Language switch: rebuild the card list in place so the panel title
    // and tooltips follow the new UI language.
    private void RefreshSocialPanelContent()
    {
        if (!_socialPanelOpen) return;
        if (ActiveAccount is null) { CloseSocialPanel(); return; }
        if (_socialPanelContentHost is null) return;
        _socialPanelContentHost.Children.Clear();
        _socialPanelContentHost.Children.Add(BuildSocialPanelBody());
    }

    private void RefreshSocialPanelTheme()
    {
        if (SocialPanelHost is null) return;
        SocialPanelHost.Background = Pal.Surface;
        SocialPanelHost.BorderBrush = Pal.LineSoft;
        ApplySocialButtonVisual();
        RefreshSocialPanelContent();
    }

    /* ------------------------------------------------------------ body */

    private FrameworkElement BuildSocialPanelBody()
    {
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

        var headerIcon = UiFactory.Icon(MaterialIconKind.Forum, 16, Pal.Accent);
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titleText = UiFactory.Text(Localizer.T("Social media"), 14, Pal.Ink, UiWeight.SemiBold, trim: true);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.Margin = new Thickness(4, 0, 4, 0);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var toggleOpenMode = BmMakeButton(false, true,
            UiFactory.Icon(_socialPanelOpenInTabs
                    ? MaterialIconKind.TabPlus : MaterialIconKind.WindowOpen,
                14, _socialPanelOpenInTabs ? Pal.Accent : Pal.Ink), null, 30,
            _socialPanelOpenInTabs
                ? "Open in tabs — click to switch to separate windows"
                : "Open in separate windows — click to switch to tabs",
            () => { _socialPanelOpenInTabs = !_socialPanelOpenInTabs; RefreshSocialPanelContent(); });
        toggleOpenMode.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(toggleOpenMode, 2);
        header.Children.Add(toggleOpenMode);

        var manage = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Settings, 14, Pal.Ink), null, 30,
            "Manage social media", () => { CloseSocialPanel(); OpenInternalPage("social"); });
        manage.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(manage, 3);
        header.Children.Add(manage);

        var close = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 13, Pal.Ink), null, 30,
            "Close", () => CloseSocialPanel());
        close.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(close, 4);
        header.Children.Add(close);
        root.Children.Add(header);

        var divider = new Border { Height = 1, Background = Pal.LineSoft };
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(8, 8, 8, 12) };
        // Exactly two site cards per row: each row is a Grid with two
        // equal Star columns, so the cards stretch with the pane width
        // (resizable, and the same on 13" / 15.6" screens). A partial
        // last row keeps the same half-width card.
        var sites = EffectiveSocialSites();
        for (int i = 0; i < sites.Count; i += 2)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int c = 0; c < 2 && i + c < sites.Count; c++)
            {
                var card = SocialPanelSiteCard(sites[i + c]);
                Grid.SetColumn(card, c);
                row.Children.Add(card);
            }
            body.Children.Add(row);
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

    // One social platform as a card: the platform's brand tile on top,
    // then the name and the host line. Clicking launches the site in its
    // own app window, like a card on the apps panel (the stable
    // "social:<key>" id makes a second click activate the open window).
    private FrameworkElement SocialPanelSiteCard(SocialSite site)
    {
        var capturedSite = site;

        var tile = SocialSiteTile(capturedSite, 40);
        tile.HorizontalAlignment = HorizontalAlignment.Center;

        var nameText = UiFactory.Text(capturedSite.Label, 13, Pal.Ink, UiWeight.SemiBold, trim: true);
        nameText.TextWrapping = TextWrapping.Wrap;
        nameText.MaxLines = 2;
        nameText.TextAlignment = TextAlignment.Center;
        nameText.HorizontalAlignment = HorizontalAlignment.Center;

        var subText = UiFactory.Text(Services.ServiceCatalog.HostOf(capturedSite.Url), 11, Pal.Muted, trim: true);
        subText.TextAlignment = TextAlignment.Center;
        subText.HorizontalAlignment = HorizontalAlignment.Center;

        var texts = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        texts.Children.Add(nameText);
        texts.Children.Add(subText);

        var content = new StackPanel { Margin = new Thickness(10, 12, 10, 10), Spacing = 8 };
        content.Children.Add(tile);
        content.Children.Add(texts);

        var surface = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Chrome,
            Child = content,
        };
        AutomationProperties.SetName(surface, capturedSite.Label);

        AppEntry? LaunchEntry()
        {
            var account = ActiveAccount;
            if (account is null) return null;
            return new AppEntry
            {
                Id = "social:" + capturedSite.Key,
                AccountId = account.Id,
                Service = "other",
                Name = capturedSite.Label,
                Url = capturedSite.Url,
            };
        }

        // Right-click menu: open as app / in a tab, edit, remove —
        // the actions from the social management page.
        surface.ContextFlyout = BuildSiteCardMenu(capturedSite.Label,
            () =>
            {
                var entry = LaunchEntry();
                if (entry is null) return;
                LaunchAppAsWindow(entry);
                CloseSocialPanel();
            },
            () =>
            {
                var entry = LaunchEntry();
                if (entry is null) return;
                OpenAppEntryInTab(entry);
                CloseSocialPanel();
            },
            () =>
            {
                var stored = _store.Data.SocialSites.FirstOrDefault(s => s.Id == capturedSite.Key);
                if (stored is null) return;
                OpenSiteCardEditForm(stored.Label, stored.Url, stored.Color, (newLabel, newUrl, newColor) =>
                {
                    if (!string.Equals(stored.Color, newColor, StringComparison.OrdinalIgnoreCase))
                        stored.IconForeground = null;
                    stored.Label = newLabel;
                    stored.Url = newUrl;
                    stored.Color = newColor;
                    _store.Save();
                    RefreshSocialPanelContent();
                });
            },
            () =>
            {
                var stored = _store.Data.SocialSites.FirstOrDefault(s => s.Id == capturedSite.Key);
                if (stored is null) return;
                if (_appWindows.TryGetValue("social:" + capturedSite.Key, out var appWin))
                {
                    try { appWin.Close(); } catch { }
                }
                _store.Data.SocialSites.Remove(stored);
                ForgetAppWindowState("social:" + capturedSite.Key);
                _store.Save();
                RefreshSocialPanelContent();
            },
            () => ShowOwnerProjectsDialog(OwnerKindSocial, capturedSite.Key, capturedSite.Label,
                () => CloseSocialPanel()),
            OwnerKindSocial, capturedSite.Key);
        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Chrome;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            // Right-press belongs to the context flyout, not launch.
            if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
            var entry = LaunchEntry();
            if (entry is null) return;
            if (_socialPanelOpenInTabs)
            {
                OpenAppEntryInTab(entry);
                CloseSocialPanel();
            }
            else
            {
                LaunchAppAsWindow(entry);
                CloseSocialPanel();
            }
        };
        return surface;
    }
}
