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

// Back-end, Developer, Design and Jobs sites side panels (the sidebar
// buttons under AI apps). Each is the pane of its SplitView in
// MainWindow.xaml (BackendSplitView / DeveloperSplitView /
// DesignSplitView / JobsSplitView) in Overlay mode, exactly
// like the social media and AI panels: it floats above the page
// content instead of occupying a layout column, so opening it never
// resizes the content (WebView2 included). The panels share the left
// edge, so opening one closes the others. Each panel lists its sites
// two cards per row in database order (Turso, Supabase, Firebase and
// Vercel first for back-end; GitHub first for developer); clicking a
// card launches the site as a standalone app window, like a card on
// the social panel. The right edge is a mouse-drag resize grip that
// sets SplitView.OpenPaneLength.
// The site lists themselves live in the general database
// (global_backend_sites / global_developer_sites /
// global_design_sites / global_jobs_sites, seeded once by AppStore) and are projected to
// the same SocialSite tile shape the social panel and the app-window
// header already use, so every entry can be renamed, edited or
// removed in the management pages (app://backend / app://developer /
// app://design / app://jobs, Controllers/SiteCatalogManagePage.cs).
public sealed partial class MainWindow
{
    private const double SiteCatalogPanelMinWidth = 260;
    private const double SiteCatalogPanelMaxWidth = 560;
    private const double SiteCatalogPanelMinContentWidth = 320;

    // One catalog panel (back-end, developer, design or jobs): its
    // SplitView / host / sidebar button plus its session state. The
    // panels differ only in these fields, so all panel logic below
    // is shared.
    private sealed class SiteCatalogPanelDef
    {
        public required SplitView View { get; init; }
        public required Border Host { get; init; }
        public required Button Button { get; init; }
        public required string PageKind { get; init; } // "backend" | "developer" | "design" | "jobs"
        public required string Prefix { get; init; } // "backend:" | "developer:" | "design:" | "jobs:"
        public required string TitleKey { get; init; } // "Back-end" | "Developer" | "Design" | "Jobs"
        public required string ManageTooltipKey { get; init; }
        public required string ResizeNameKey { get; init; }
        public required string EmptyTextKey { get; init; }
        public required MaterialIconKind HeaderIcon { get; init; }
        public required Func<List<CatalogSiteEntry>> Entries { get; init; }

        public bool IsOpen { get; set; }
        // Header toggle: false = cards launch separate windows
        // (default), true = cards open browser tabs instead.
        // Session-scoped.
        public bool OpenInTabs { get; set; }
        public double Width { get; set; } = 360;
        public Grid ContentHost { get; set; } = null!;
    }

    private SiteCatalogPanelDef? _backendPanel;
    private SiteCatalogPanelDef? _developerPanel;
    private SiteCatalogPanelDef? _designPanel;
    private SiteCatalogPanelDef? _jobsPanel;

    // Every site of the general list (global.db), in stored order.
    private List<SocialSite> EffectiveBackendSites() =>
        _store.Data.BackendSites.Select(CatalogSiteFromEntry).ToList();

    private List<SocialSite> EffectiveDeveloperSites() =>
        _store.Data.DeveloperSites.Select(CatalogSiteFromEntry).ToList();

    private List<SocialSite> EffectiveDesignSites() =>
        _store.Data.DesignSites.Select(CatalogSiteFromEntry).ToList();

    private List<SocialSite> EffectiveJobsSites() =>
        _store.Data.JobsSites.Select(CatalogSiteFromEntry).ToList();

    private SocialSite CatalogSiteFromEntry(CatalogSiteEntry entry)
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
        // App-window header tile: the site's original brand icon
        // when the row names a shipped asset (seeded design /
        // back-end / job rows), else null and the header builder shows
        // its own glyph tile. Entry stays null; the stored row is
        // re-read by key where the management page needs it.
        var tile = CatalogBrandTile(entry.Icon, 28, 20);
        return new SocialSite(entry.Id, label, entry.Url, color, icon, iconFg, null, tile);
    }

    // Brand-icon tile for a catalog row whose Icon names a shipped
    // asset (Assets/DesignIcons/<id>.png, Assets/BackendIcons/<id>.png
    // or Assets/JobIcons/<id>.png — the site's original icon): the
    // image on a white rounded tile. Null when the row uses a
    // Material glyph (developer / user-added rows, or a glyph
    // chosen in the editor) or the asset is missing, so callers
    // fall back to the glyph tile in the row's brand color.
    private Border? CatalogBrandTile(string? iconName, double tileSize, double imageSize)
    {
        if (string.IsNullOrWhiteSpace(iconName) ||
            !iconName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        string? path = null;
        foreach (string folder in new[] { "DesignIcons", "BackendIcons", "JobIcons" })
        {
            string candidate = System.IO.Path.Combine(
                AppContext.BaseDirectory, "Assets", folder, iconName);
            if (System.IO.File.Exists(candidate)) { path = candidate; break; }
        }
        if (path is null) return null;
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

    // Card/row tile for a catalog site: the site's original brand
    // icon when the stored row names one, else the brand-color
    // glyph tile.
    private FrameworkElement CatalogSiteTile(string? iconName, SocialSite site, double tileSize)
    {
        var brand = CatalogBrandTile(iconName, tileSize, tileSize * 0.7);
        if (brand is not null) return brand;
        return UiFactory.BorderTile(Pal, site.Color,
            UiFactory.Icon(site.Icon, tileSize * 0.55,
                site.IconForeground is null ? Pal.White : Pal.Brush(site.IconForeground)), tileSize);
    }

    // The catalog service behind an app entry ("backend:<key>" /
    // "developer:<key>" ids from the panels), or null for other apps.
    // Catalog sites live in the general database; a window whose site
    // was since removed falls back to the entry's own URL/name.
    private SocialSite? BackendAppSiteFor(AppEntry app) =>
        CatalogAppSiteFor(app, "backend:", () => _store.Data.BackendSites);

    private SocialSite? DeveloperAppSiteFor(AppEntry app) =>
        CatalogAppSiteFor(app, "developer:", () => _store.Data.DeveloperSites);

    private SocialSite? DesignAppSiteFor(AppEntry app) =>
        CatalogAppSiteFor(app, "design:", () => _store.Data.DesignSites);

    private SocialSite? JobsAppSiteFor(AppEntry app) =>
        CatalogAppSiteFor(app, "jobs:", () => _store.Data.JobsSites);

    private SocialSite? CatalogAppSiteFor(AppEntry app, string prefix,
        Func<List<CatalogSiteEntry>> entries)
    {
        if (!app.Id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string key = app.Id[prefix.Length..];
        var row = entries().FirstOrDefault(s => s.Id == key);
        if (row is not null) return CatalogSiteFromEntry(row);
        return string.IsNullOrWhiteSpace(app.Url) ? null : CatalogSiteFromEntry(new CatalogSiteEntry
        {
            Id = key,
            Label = app.Name,
            Url = app.Url,
            Color = "#5B3DF5",
            Icon = "Web",
        });
    }

    /* ------------------------------------------------------------ build */

    private void BuildBackendPanel()
    {
        _backendPanel = new SiteCatalogPanelDef
        {
            View = BackendSplitView,
            Host = BackendPanelHost,
            Button = SidebarBackendBtn,
            PageKind = "backend",
            Prefix = "backend:",
            TitleKey = "Back-end",
            ManageTooltipKey = "Manage Back-end",
            ResizeNameKey = "Resize Back-end panel",
            EmptyTextKey = "No back-end sites yet. Add one from Manage Back-end.",
            HeaderIcon = MaterialIconKind.Database,
            Entries = () => _store.Data.BackendSites,
        };
        BuildSiteCatalogPanel(_backendPanel);
    }

    private void BuildDeveloperPanel()
    {
        _developerPanel = new SiteCatalogPanelDef
        {
            View = DeveloperSplitView,
            Host = DeveloperPanelHost,
            Button = SidebarDeveloperBtn,
            PageKind = "developer",
            Prefix = "developer:",
            TitleKey = "Developer",
            ManageTooltipKey = "Manage Developer",
            ResizeNameKey = "Resize Developer panel",
            EmptyTextKey = "No developer sites yet. Add one from Manage Developer.",
            HeaderIcon = MaterialIconKind.CodeBraces,
            Entries = () => _store.Data.DeveloperSites,
        };
        BuildSiteCatalogPanel(_developerPanel);
    }

    private void BuildDesignPanel()
    {
        _designPanel = new SiteCatalogPanelDef
        {
            View = DesignSplitView,
            Host = DesignPanelHost,
            Button = SidebarDesignBtn,
            PageKind = "design",
            Prefix = "design:",
            TitleKey = "Design",
            ManageTooltipKey = "Manage Design",
            ResizeNameKey = "Resize Design panel",
            EmptyTextKey = "No design sites yet. Add one from Manage Design.",
            HeaderIcon = MaterialIconKind.Palette,
            Entries = () => _store.Data.DesignSites,
        };
        BuildSiteCatalogPanel(_designPanel);
    }

    private void BuildJobsPanel()
    {
        _jobsPanel = new SiteCatalogPanelDef
        {
            View = JobsSplitView,
            Host = JobsPanelHost,
            Button = SidebarJobsBtn,
            PageKind = "jobs",
            Prefix = "jobs:",
            TitleKey = "Jobs",
            ManageTooltipKey = "Manage Jobs",
            ResizeNameKey = "Resize Jobs panel",
            EmptyTextKey = "No job sites yet. Add one from Manage Jobs.",
            HeaderIcon = MaterialIconKind.Briefcase,
            Entries = () => _store.Data.JobsSites,
        };
        BuildSiteCatalogPanel(_jobsPanel);
    }

    private void BuildSiteCatalogPanel(SiteCatalogPanelDef def)
    {
        def.ContentHost = new Grid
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
        AutomationProperties.SetName(grip, def.ResizeNameKey);
        ToolTipService.SetToolTip(grip, def.ResizeNameKey);
        WireSiteCatalogPanelResize(def, grip);

        // Light-dismiss is off (the pane closes only through this code);
        // if the pane is ever closed externally, keep the open flag and
        // the sidebar button visual in sync with the SplitView.
        def.View.PaneClosed += (_, _) =>
        {
            if (!def.IsOpen) return;
            def.IsOpen = false;
            if (def.ContentHost is not null)
                def.ContentHost.Children.Clear();
            ApplySiteCatalogButtonVisual(def);
        };

        // LightDismissOverlayMode=Off only hides the dimming; a press
        // outside the pane still tries to light-dismiss it (the outer
        // dismiss popup even covers the sidebar strip, so a sidebar
        // press never reaches its button). When that press is over a
        // sidebar button, cancel the dismiss and queue the button's
        // toggle instead, so switching panels works in one click.
        // Presses elsewhere keep the normal light-dismiss close.
        // Programmatic closes clear def.IsOpen first, so they always
        // pass through.
        def.View.PaneClosing += (_, args) =>
        {
            if (!def.IsOpen) return;
            if (QueueSidebarToggleForCursor()) args.Cancel = true;
        };

        var root = new Grid();
        root.Children.Add(def.ContentHost);
        root.Children.Add(grip);
        def.Host.Child = root;
        Localizer.Apply(root);
    }

    private void WireSiteCatalogPanelResize(SiteCatalogPanelDef def, ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = def.View.OpenPaneLength > 0
                ? def.View.OpenPaneLength : def.Width;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // RTL: the pane opens from the right, so dragging left widens it.
            SetSiteCatalogPanelWidth(def, startWidth + (Localizer.IsArabic ? startX - x : x - startX));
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

    private double ClampSiteCatalogPanelWidth(double width)
    {
        // Overlay pane: it floats above the content and never shrinks it,
        // but keep at least MinContentWidth of the workspace uncovered
        // (matters on small 13" screens).
        double workspaceW = WorkspaceScreen.ActualWidth > 0 ? WorkspaceScreen.ActualWidth : 1280;
        double maxAvailable = workspaceW - SiteCatalogPanelMinContentWidth;
        double max = Math.Max(SiteCatalogPanelMinWidth, Math.Min(SiteCatalogPanelMaxWidth, maxAvailable));
        return Math.Clamp(width, SiteCatalogPanelMinWidth, max);
    }

    private void SetSiteCatalogPanelWidth(SiteCatalogPanelDef def, double width)
    {
        def.Width = ClampSiteCatalogPanelWidth(width);
        def.View.OpenPaneLength = def.Width;
    }

    private void ToggleBackendPanel()
    {
        if (_backendPanel is null) return;
        if (_backendPanel.IsOpen) CloseBackendPanel();
        else OpenBackendPanel();
    }

    private void ToggleDeveloperPanel()
    {
        if (_developerPanel is null) return;
        if (_developerPanel.IsOpen) CloseDeveloperPanel();
        else OpenDeveloperPanel();
    }

    private void ToggleDesignPanel()
    {
        if (_designPanel is null) return;
        if (_designPanel.IsOpen) CloseDesignPanel();
        else OpenDesignPanel();
    }

    private void ToggleJobsPanel()
    {
        if (_jobsPanel is null) return;
        if (_jobsPanel.IsOpen) CloseJobsPanel();
        else OpenJobsPanel();
    }

    private void OpenBackendPanel()
    {
        if (_backendPanel is not null) OpenSiteCatalogPanel(_backendPanel);
    }

    private void OpenDeveloperPanel()
    {
        if (_developerPanel is not null) OpenSiteCatalogPanel(_developerPanel);
    }

    private void OpenDesignPanel()
    {
        if (_designPanel is not null) OpenSiteCatalogPanel(_designPanel);
    }

    private void OpenJobsPanel()
    {
        if (_jobsPanel is not null) OpenSiteCatalogPanel(_jobsPanel);
    }

    private void OpenSiteCatalogPanel(SiteCatalogPanelDef def)
    {
        if (ActiveAccount is null) return;
        // All panels share the left edge: show only one at a time.
        CloseBookmarksPanel();
        CloseAppsPanel();
        CloseSocialPanel();
        CloseAiPanel();
        CloseAccountPanel();
        foreach (var other in new[] { _backendPanel, _developerPanel, _designPanel, _jobsPanel })
        {
            if (other is not null && other != def) CloseSiteCatalogPanel(other);
        }
        if (def.IsOpen)
        {
            RefreshSiteCatalogPanelContent(def);
            return;
        }
        def.IsOpen = true;
        def.View.OpenPaneLength = ClampSiteCatalogPanelWidth(def.Width);
        def.View.IsPaneOpen = true;
        ApplySiteCatalogButtonVisual(def);
        RefreshSiteCatalogPanelContent(def);
    }

    private void CloseBackendPanel()
    {
        if (_backendPanel is not null) CloseSiteCatalogPanel(_backendPanel);
    }

    private void CloseDeveloperPanel()
    {
        if (_developerPanel is not null) CloseSiteCatalogPanel(_developerPanel);
    }

    private void CloseDesignPanel()
    {
        if (_designPanel is not null) CloseSiteCatalogPanel(_designPanel);
    }

    private void CloseJobsPanel()
    {
        if (_jobsPanel is not null) CloseSiteCatalogPanel(_jobsPanel);
    }

    private void CloseSiteCatalogPanel(SiteCatalogPanelDef def)
    {
        if (!def.IsOpen && !def.View.IsPaneOpen) return;
        // Clear the flag before closing the pane so the PaneClosed
        // handler above (external-close sync) stays a no-op here.
        def.IsOpen = false;
        def.View.IsPaneOpen = false;
        if (def.ContentHost is not null)
            def.ContentHost.Children.Clear();
        ApplySiteCatalogButtonVisual(def);
    }

    private void ApplyBackendButtonVisual()
    {
        if (_backendPanel is not null) ApplySiteCatalogButtonVisual(_backendPanel);
    }

    private void ApplyDeveloperButtonVisual()
    {
        if (_developerPanel is not null) ApplySiteCatalogButtonVisual(_developerPanel);
    }

    private void ApplyDesignButtonVisual()
    {
        if (_designPanel is not null) ApplySiteCatalogButtonVisual(_designPanel);
    }

    private void ApplyJobsButtonVisual()
    {
        if (_jobsPanel is not null) ApplySiteCatalogButtonVisual(_jobsPanel);
    }

    private void ApplySiteCatalogButtonVisual(SiteCatalogPanelDef def)
    {
        if (def.Button is null) return;
        bool selected = def.IsOpen || IsSidebarPageActive(def.PageKind);
        if (def.Button.Content is MaterialIcon icon)
            icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        def.Button.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
        def.Button.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        def.Button.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        RefreshCustomSidebarButtonVisuals();
    }

    /* ------------------------------------------------------------ refresh hooks */

    // Language switch / data change: rebuild the card list in place so
    // the panel title and tooltips follow the new UI language.
    private void RefreshBackendPanelContent()
    {
        if (_backendPanel is not null) RefreshSiteCatalogPanelContent(_backendPanel);
    }

    private void RefreshDeveloperPanelContent()
    {
        if (_developerPanel is not null) RefreshSiteCatalogPanelContent(_developerPanel);
    }

    private void RefreshDesignPanelContent()
    {
        if (_designPanel is not null) RefreshSiteCatalogPanelContent(_designPanel);
    }

    private void RefreshJobsPanelContent()
    {
        if (_jobsPanel is not null) RefreshSiteCatalogPanelContent(_jobsPanel);
    }

    private void RefreshSiteCatalogPanelContent(SiteCatalogPanelDef def)
    {
        if (!def.IsOpen) return;
        if (ActiveAccount is null) { CloseSiteCatalogPanel(def); return; }
        if (def.ContentHost is null) return;
        def.ContentHost.Children.Clear();
        def.ContentHost.Children.Add(BuildSiteCatalogPanelBody(def));
    }

    private void RefreshBackendPanelTheme()
    {
        if (_backendPanel is null) return;
        RefreshSiteCatalogPanelTheme(_backendPanel);
    }

    private void RefreshDeveloperPanelTheme()
    {
        if (_developerPanel is null) return;
        RefreshSiteCatalogPanelTheme(_developerPanel);
    }

    private void RefreshDesignPanelTheme()
    {
        if (_designPanel is null) return;
        RefreshSiteCatalogPanelTheme(_designPanel);
    }

    private void RefreshJobsPanelTheme()
    {
        if (_jobsPanel is null) return;
        RefreshSiteCatalogPanelTheme(_jobsPanel);
    }

    private void RefreshSiteCatalogPanelTheme(SiteCatalogPanelDef def)
    {
        def.Host.Background = Pal.Surface;
        def.Host.BorderBrush = Pal.LineSoft;
        ApplySiteCatalogButtonVisual(def);
        RefreshSiteCatalogPanelContent(def);
    }

    /* ------------------------------------------------------------ body */

    private FrameworkElement BuildSiteCatalogPanelBody(SiteCatalogPanelDef def)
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

        var headerIcon = UiFactory.Icon(def.HeaderIcon, 16, Pal.Accent);
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titleText = UiFactory.Text(Localizer.T(def.TitleKey), 14, Pal.Ink, UiWeight.SemiBold, trim: true);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.Margin = new Thickness(4, 0, 4, 0);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var toggleOpenMode = BmMakeButton(false, true,
            UiFactory.Icon(def.OpenInTabs
                    ? MaterialIconKind.TabPlus : MaterialIconKind.WindowOpen,
                14, def.OpenInTabs ? Pal.Accent : Pal.Ink), null, 30,
            def.OpenInTabs
                ? "Open in tabs — click to switch to separate windows"
                : "Open in separate windows — click to switch to tabs",
            () => { def.OpenInTabs = !def.OpenInTabs; RefreshSiteCatalogPanelContent(def); });
        toggleOpenMode.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(toggleOpenMode, 2);
        header.Children.Add(toggleOpenMode);

        var manage = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Settings, 14, Pal.Ink), null, 30,
            def.ManageTooltipKey, () => { CloseSiteCatalogPanel(def); OpenInternalPage(def.PageKind); });
        manage.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(manage, 3);
        header.Children.Add(manage);

        var close = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 13, Pal.Ink), null, 30,
            "Close", () => CloseSiteCatalogPanel(def));
        close.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(close, 4);
        header.Children.Add(close);
        root.Children.Add(header);

        var divider = new Border { Height = 1, Background = Pal.LineSoft };
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(8, 8, 8, 12) };
        // Exactly two site cards per row (database order: the seeded
        // flagships first): each row is a Grid with two equal Star
        // columns, so the cards stretch with the pane width
        // (resizable, and the same on 13" / 15.6" screens). A partial
        // last row keeps the same half-width card.
        var sites = def.Entries().Select(CatalogSiteFromEntry).ToList();
        if (sites.Count == 0)
        {
            body.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Child = UiFactory.Text(Localizer.T(def.EmptyTextKey), 12, Pal.Muted),
            });
        }
        else
        {
            for (int i = 0; i < sites.Count; i += 2)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int c = 0; c < 2 && i + c < sites.Count; c++)
                {
                    var card = SiteCatalogPanelSiteCard(def, sites[i + c]);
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

    // One catalog site as a card: the service's brand tile on top,
    // then the name and the host line. Clicking launches the site in
    // its own app window, like a card on the social panel (the stable
    // "backend:<key>" / "developer:<key>" / "design:<key>" / "jobs:<key>" id makes a
    // second click activate the open window).
    private FrameworkElement SiteCatalogPanelSiteCard(SiteCatalogPanelDef def, SocialSite site)
    {
        var capturedSite = site;

        string? iconName = def.Entries().FirstOrDefault(s => s.Id == capturedSite.Key)?.Icon;
        var tile = CatalogSiteTile(iconName, capturedSite, 40);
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
                Id = def.Prefix + capturedSite.Key,
                AccountId = account.Id,
                Service = "other",
                Name = capturedSite.Label,
                Url = capturedSite.Url,
            };
        }

        // Right-click menu: open as app / in a tab, edit, remove —
        // the actions from the catalog management page.
        surface.ContextFlyout = BuildSiteCardMenu(capturedSite.Label,
            () =>
            {
                var entry = LaunchEntry();
                if (entry is null) return;
                LaunchAppAsWindow(entry);
                CloseSiteCatalogPanel(def);
            },
            () =>
            {
                var entry = LaunchEntry();
                if (entry is null) return;
                OpenAppEntryInTab(entry);
                CloseSiteCatalogPanel(def);
            },
            () =>
            {
                var stored = def.Entries().FirstOrDefault(s => s.Id == capturedSite.Key);
                if (stored is null) return;
                OpenSiteCardEditForm(stored.Label, stored.Url, stored.Color, (newLabel, newUrl, newColor) =>
                {
                    if (!string.Equals(stored.Color, newColor, StringComparison.OrdinalIgnoreCase))
                        stored.IconForeground = null;
                    stored.Label = newLabel;
                    stored.Url = newUrl;
                    stored.Color = newColor;
                    _store.Save();
                    RefreshSiteCatalogPanelContent(def);
                });
            },
            () =>
            {
                var stored = def.Entries().FirstOrDefault(s => s.Id == capturedSite.Key);
                if (stored is null) return;
                if (_appWindows.TryGetValue(def.Prefix + capturedSite.Key, out var appWin))
                {
                    try { appWin.Close(); } catch { }
                }
                def.Entries().Remove(stored);
                ForgetAppWindowState(def.Prefix + capturedSite.Key);
                _store.Save();
                RefreshSiteCatalogPanelContent(def);
            },
            () => ShowOwnerProjectsDialog(def.PageKind, capturedSite.Key, capturedSite.Label,
                () => CloseSiteCatalogPanel(def)),
            def.PageKind, capturedSite.Key);
        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Chrome;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            // Right-press belongs to the context flyout, not launch.
            if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
            var entry = LaunchEntry();
            if (entry is null) return;
            if (def.OpenInTabs)
            {
                OpenAppEntryInTab(entry);
                CloseSiteCatalogPanel(def);
            }
            else
            {
                LaunchAppAsWindow(entry);
                CloseSiteCatalogPanel(def);
            }
        };
        return surface;
    }
}
