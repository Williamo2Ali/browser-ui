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

// AI apps/sites side panel (the sidebar button under Social media).
// It is the pane of AiSplitView (MainWindow.xaml) in Overlay mode,
// exactly like the social media panel: it floats above the page
// content instead of occupying a layout column, so opening it never
// resizes the content (WebView2 included). The panels share the left
// edge, so opening one closes the others. The panel lists the AI
// services, two cards per row (Gemini and ChatGPT first, in database
// order); each card shows the service's brand tile and clicking it
// launches the site as a standalone app window, like a card on the
// social panel. The right edge is a mouse-drag resize grip that sets
// SplitView.OpenPaneLength.
// The site list itself lives in the general database (global_ai_sites,
// seeded once by AppStore) and is projected to the same SocialSite
// tile shape the social panel and the app-window header already use,
// so every entry can be renamed, edited or removed in the management
// page (app://ai, Controllers/AiManagePage.cs).
public sealed partial class MainWindow
{
    private const double AiPanelMinWidth = 260;
    private const double AiPanelMaxWidth = 560;
    private const double AiPanelMinContentWidth = 320;

    private bool _aiPanelOpen;
    // Header toggle: false = cards launch separate windows (default),
    // true = cards open browser tabs instead. Session-scoped.
    private bool _aiPanelOpenInTabs;
    private double _aiPanelWidth = 360;
    private Grid _aiPanelContentHost = null!;

    // Every AI site in the general list (global.db), in stored order.
    private List<SocialSite> EffectiveAiSites()
    {
        return _store.Data.AiSites.Select(AiSiteFromEntry).ToList();
    }

    private SocialSite AiSiteFromEntry(AiSiteEntry entry)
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
        // App-window header tile: the service's original brand icon
        // when the row names a shipped asset, else the header
        // builder's own glyph tile. Entry stays null; the stored row
        // is re-read by key where the management page needs it.
        var tile = AiBrandTile(entry.Icon, 28, 20);
        return new SocialSite(entry.Id, label, entry.Url, color, icon, iconFg, null, tile);
    }

    // Brand-icon tile for an AI row whose Icon names a shipped asset
    // (Assets/AiIcons/<id>.png — the service's original icon): the
    // image on a white rounded tile. Null when the row uses a
    // Material glyph (user-added sites, or a glyph chosen in the
    // editor) or the asset is missing, so callers fall back to the
    // glyph tile in the row's brand color.
    private Border? AiBrandTile(string? iconName, double tileSize, double imageSize)
    {
        if (string.IsNullOrWhiteSpace(iconName) ||
            !iconName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        string path = System.IO.Path.Combine(
            AppContext.BaseDirectory, "Assets", "AiIcons", iconName);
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

    // Card tile for the panel / management page: original brand icon
    // when the stored row names one, else the brand-color glyph tile.
    private FrameworkElement AiSiteTile(SocialSite site, double tileSize)
    {
        string? iconName = _store.Data.AiSites.FirstOrDefault(a => a.Id == site.Key)?.Icon;
        var brand = AiBrandTile(iconName, tileSize, tileSize * 0.7);
        if (brand is not null) return brand;
        return UiFactory.BorderTile(Pal, site.Color,
            UiFactory.Icon(site.Icon, tileSize * 0.55,
                site.IconForeground is null ? Pal.White : Pal.Brush(site.IconForeground)), tileSize);
    }

    // The AI service behind an app entry ("ai:<key>" ids from the
    // panel), or null for other apps. AI sites live in the general
    // database; a window whose site was since removed falls back to
    // the entry's own URL/name.
    private SocialSite? AiAppSiteFor(AppEntry app)
    {
        if (!app.Id.StartsWith("ai:", StringComparison.Ordinal)) return null;
        string key = app.Id["ai:".Length..];
        var row = _store.Data.AiSites.FirstOrDefault(s => s.Id == key);
        if (row is not null) return AiSiteFromEntry(row);
        return string.IsNullOrWhiteSpace(app.Url) ? null : AiSiteFromEntry(new AiSiteEntry
        {
            Id = key,
            Label = app.Name,
            Url = app.Url,
            Color = "#5B3DF5",
            Icon = "Web",
        });
    }

    /* ------------------------------------------------------------ build */

    private void BuildAiPanel()
    {
        _aiPanelContentHost = new Grid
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
        AutomationProperties.SetName(grip, "Resize AI apps panel");
        ToolTipService.SetToolTip(grip, "Resize AI apps panel");
        WireAiPanelResize(grip);

        // Light-dismiss is off (the pane closes only through this code);
        // if the pane is ever closed externally, keep the open flag and
        // the sidebar button visual in sync with the SplitView.
        AiSplitView.PaneClosed += (_, _) =>
        {
            if (!_aiPanelOpen) return;
            _aiPanelOpen = false;
            if (_aiPanelContentHost is not null)
                _aiPanelContentHost.Children.Clear();
            ApplyAiButtonVisual();
        };

        // LightDismissOverlayMode=Off only hides the dimming; a press
        // outside the pane still tries to light-dismiss it (the outer
        // dismiss popup even covers the sidebar strip, so a sidebar
        // press never reaches its button). When that press is over a
        // sidebar button, cancel the dismiss and queue the button's
        // toggle instead, so switching panels works in one click.
        // Presses elsewhere keep the normal light-dismiss close.
        // Programmatic closes clear _aiPanelOpen first, so they
        // always pass through.
        AiSplitView.PaneClosing += (_, args) =>
        {
            if (!_aiPanelOpen) return;
            if (QueueSidebarToggleForCursor()) args.Cancel = true;
        };

        var root = new Grid();
        root.Children.Add(_aiPanelContentHost);
        root.Children.Add(grip);
        AiPanelHost.Child = root;
        Localizer.Apply(root);
    }

    private void WireAiPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = AiSplitView.OpenPaneLength > 0
                ? AiSplitView.OpenPaneLength : _aiPanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // RTL: the pane opens from the right, so dragging left widens it.
            SetAiPanelWidth(startWidth + (Localizer.IsArabic ? startX - x : x - startX));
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

    private double ClampAiPanelWidth(double width)
    {
        // Overlay pane: it floats above the content and never shrinks it,
        // but keep at least MinContentWidth of the workspace uncovered
        // (matters on small 13" screens).
        double workspaceW = WorkspaceScreen.ActualWidth > 0 ? WorkspaceScreen.ActualWidth : 1280;
        double maxAvailable = workspaceW - AiPanelMinContentWidth;
        double max = Math.Max(AiPanelMinWidth, Math.Min(AiPanelMaxWidth, maxAvailable));
        return Math.Clamp(width, AiPanelMinWidth, max);
    }

    private void SetAiPanelWidth(double width)
    {
        _aiPanelWidth = ClampAiPanelWidth(width);
        AiSplitView.OpenPaneLength = _aiPanelWidth;
    }

    private void ToggleAiPanel()
    {
        if (_aiPanelOpen) CloseAiPanel();
        else OpenAiPanel();
    }

    private void OpenAiPanel()
    {
        if (ActiveAccount is null) return;
        // All panels share the left edge: show only one at a time.
        CloseBookmarksPanel();
        CloseAppsPanel();
        CloseSocialPanel();
        CloseBackendPanel();
        CloseDeveloperPanel();
        CloseDesignPanel();
        CloseJobsPanel();
        CloseAccountPanel();
        if (_aiPanelOpen)
        {
            RefreshAiPanelContent();
            return;
        }
        _aiPanelOpen = true;
        AiSplitView.OpenPaneLength = ClampAiPanelWidth(_aiPanelWidth);
        AiSplitView.IsPaneOpen = true;
        ApplyAiButtonVisual();
        RefreshAiPanelContent();
    }

    private void CloseAiPanel()
    {
        if (!_aiPanelOpen && !AiSplitView.IsPaneOpen) return;
        // Clear the flag before closing the pane so the PaneClosed
        // handler above (external-close sync) stays a no-op here.
        _aiPanelOpen = false;
        AiSplitView.IsPaneOpen = false;
        if (_aiPanelContentHost is not null)
            _aiPanelContentHost.Children.Clear();
        ApplyAiButtonVisual();
    }

    private void ApplyAiButtonVisual()
    {
        if (SidebarAiBtn is null) return;
        bool selected = _aiPanelOpen || IsSidebarPageActive("ai");
        if (SidebarAiBtn.Content is MaterialIcon icon)
            icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        SidebarAiBtn.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
        SidebarAiBtn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        SidebarAiBtn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        RefreshCustomSidebarButtonVisuals();
    }

    /* ------------------------------------------------------------ refresh hooks */

    // Language switch / data change: rebuild the card list in place so
    // the panel title and tooltips follow the new UI language.
    private void RefreshAiPanelContent()
    {
        if (!_aiPanelOpen) return;
        if (ActiveAccount is null) { CloseAiPanel(); return; }
        if (_aiPanelContentHost is null) return;
        _aiPanelContentHost.Children.Clear();
        _aiPanelContentHost.Children.Add(BuildAiPanelBody());
    }

    private void RefreshAiPanelTheme()
    {
        if (AiPanelHost is null) return;
        AiPanelHost.Background = Pal.Surface;
        AiPanelHost.BorderBrush = Pal.LineSoft;
        ApplyAiButtonVisual();
        RefreshAiPanelContent();
    }

    /* ------------------------------------------------------------ body */

    private FrameworkElement BuildAiPanelBody()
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

        var headerIcon = UiFactory.Icon(MaterialIconKind.AutoAwesome, 16, Pal.Accent);
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titleText = UiFactory.Text(Localizer.T("AI apps"), 14, Pal.Ink, UiWeight.SemiBold, trim: true);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.Margin = new Thickness(4, 0, 4, 0);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var toggleOpenMode = BmMakeButton(false, true,
            UiFactory.Icon(_aiPanelOpenInTabs
                    ? MaterialIconKind.TabPlus : MaterialIconKind.WindowOpen,
                14, _aiPanelOpenInTabs ? Pal.Accent : Pal.Ink), null, 30,
            _aiPanelOpenInTabs
                ? "Open in tabs — click to switch to separate windows"
                : "Open in separate windows — click to switch to tabs",
            () => { _aiPanelOpenInTabs = !_aiPanelOpenInTabs; RefreshAiPanelContent(); });
        toggleOpenMode.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(toggleOpenMode, 2);
        header.Children.Add(toggleOpenMode);

        var manage = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Settings, 14, Pal.Ink), null, 30,
            "Manage AI apps", () => { CloseAiPanel(); OpenInternalPage("ai"); });
        manage.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(manage, 3);
        header.Children.Add(manage);

        var close = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 13, Pal.Ink), null, 30,
            "Close", () => CloseAiPanel());
        close.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(close, 4);
        header.Children.Add(close);
        root.Children.Add(header);

        var divider = new Border { Height = 1, Background = Pal.LineSoft };
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        var body = new StackPanel { Spacing = 8, Padding = new Thickness(8, 8, 8, 12) };
        // Exactly two site cards per row (database order: Gemini and
        // ChatGPT first): each row is a Grid with two equal Star
        // columns, so the cards stretch with the pane width
        // (resizable, and the same on 13" / 15.6" screens). A partial
        // last row keeps the same half-width card.
        var sites = EffectiveAiSites();
        if (sites.Count == 0)
        {
            body.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Child = UiFactory.Text(
                    Localizer.T("No AI sites yet. Add one from Manage AI apps."), 12, Pal.Muted),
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
                    var card = AiPanelSiteCard(sites[i + c]);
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

    // One AI service as a card: the service's brand tile on top, then
    // the name and the host line. Clicking launches the site in its
    // own app window, like a card on the social panel (the stable
    // "ai:<key>" id makes a second click activate the open window).
    private FrameworkElement AiPanelSiteCard(SocialSite site)
    {
        var capturedSite = site;

        var tile = AiSiteTile(capturedSite, 40);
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
                Id = "ai:" + capturedSite.Key,
                AccountId = account.Id,
                Service = "other",
                Name = capturedSite.Label,
                Url = capturedSite.Url,
            };
        }

        // Right-click menu: open as app / in a tab, edit, remove —
        // the actions from the AI management page.
        surface.ContextFlyout = BuildSiteCardMenu(capturedSite.Label,
            () =>
            {
                var entry = LaunchEntry();
                if (entry is null) return;
                LaunchAppAsWindow(entry);
                CloseAiPanel();
            },
            () =>
            {
                var entry = LaunchEntry();
                if (entry is null) return;
                OpenAppEntryInTab(entry);
                CloseAiPanel();
            },
            () =>
            {
                var stored = _store.Data.AiSites.FirstOrDefault(s => s.Id == capturedSite.Key);
                if (stored is null) return;
                OpenSiteCardEditForm(stored.Label, stored.Url, stored.Color, (newLabel, newUrl, newColor) =>
                {
                    if (!string.Equals(stored.Color, newColor, StringComparison.OrdinalIgnoreCase))
                        stored.IconForeground = null;
                    stored.Label = newLabel;
                    stored.Url = newUrl;
                    stored.Color = newColor;
                    _store.Save();
                    RefreshAiPanelContent();
                });
            },
            () =>
            {
                var stored = _store.Data.AiSites.FirstOrDefault(s => s.Id == capturedSite.Key);
                if (stored is null) return;
                if (_appWindows.TryGetValue("ai:" + capturedSite.Key, out var appWin))
                {
                    try { appWin.Close(); } catch { }
                }
                _store.Data.AiSites.Remove(stored);
                ForgetAppWindowState("ai:" + capturedSite.Key);
                _store.Save();
                RefreshAiPanelContent();
            },
            () => ShowOwnerProjectsDialog(OwnerKindAi, capturedSite.Key, capturedSite.Label,
                () => CloseAiPanel()),
            OwnerKindAi, capturedSite.Key);
        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Chrome;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            // Right-press belongs to the context flyout, not launch.
            if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
            var entry = LaunchEntry();
            if (entry is null) return;
            if (_aiPanelOpenInTabs)
            {
                OpenAppEntryInTab(entry);
                CloseAiPanel();
            }
            else
            {
                LaunchAppAsWindow(entry);
                CloseAiPanel();
            }
        };
        return surface;
    }
}
