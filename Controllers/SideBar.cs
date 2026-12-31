using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using BrowserUI.Common;
using BrowserUI.Models;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Left sidebar strip (app icon at the top, Settings pinned at the
// bottom). The markup used to live inline in MainWindow.xaml; it is now
// built here in code and attached to the SidebarHost grid, while the
// root-grid columns (SidebarColumn / SidebarGapColumn) stay in
// MainWindow.xaml. Shown on every screen (UpdateSidebarForScreen);
// workspace-only buttons are disabled on the accounts page.
public sealed partial class MainWindow
{
    // Same names as the former XAML fields so the shell code
    // (UpdateTitleBarRegions, ApplyScreen) keeps working unchanged.
    private Border Sidebar = null!;
    private Button SidebarAppIconBtn = null!;
    // Current-account avatar button directly under the app icon; its
    // content (avatar + provider badge) is rebuilt by
    // RefreshSidebarAccountButton (Controllers/AccountPanel.cs).
    private Button SidebarAccountBtn = null!;
    private Button SidebarBookmarksBtn = null!;
    private Button SidebarAppsBtn = null!;
    private Button SidebarSocialBtn = null!;
    private Button SidebarAiBtn = null!;
    private Button SidebarBackendBtn = null!;
    private Button SidebarDeveloperBtn = null!;
    private Button SidebarDesignBtn = null!;
    private Button SidebarJobsBtn = null!;
    private Button SidebarMySitesBtn = null!;
    private Button SidebarBracesBtn = null!;
    private Border SidebarTopDivider = null!;
    private Border SidebarBottomDivider = null!;
    private StackPanel _sidebarTopPanel = null!;
    private StackPanel _sidebarBottomPanel = null!;
    // Host for the user-added buttons, appended after the built-in top
    // buttons; rebuilt by RefreshSidebarCustomButtons whenever the custom
    // list or its visibility/order changes.
    private StackPanel _sidebarCustomPanel = null!;
    private readonly Dictionary<string, Button> _customSidebarButtons = new(StringComparer.Ordinal);

    // The built-in buttons the sidebar page (app://sidebar) can show/hide.
    // Ids are the persisted keys (AppData.HiddenSidebarButtons); Label and
    // Description are the English source strings the localizer translates.
    // The app icon on top is deliberately absent: it stays pinned so
    // the strip is never unreachable.
    private sealed record BuiltinSidebarDef(string Id, string Label, MaterialIconKind Glyph, bool Bottom, string Description);

    private static readonly BuiltinSidebarDef[] BuiltinSidebarDefs =
    {
        new("bookmarks", "Bookmarks", Glyphs.Bookmark, false, "Opens the bookmarks panel"),
        new("apps", "Apps", Glyphs.Grid, false, "Opens the apps panel"),
        new("social", "Social media", MaterialIconKind.Forum, false, "Opens the social media panel"),
        new("ai", "AI apps", MaterialIconKind.AutoAwesome, false, "Opens the AI apps panel"),
        new("backend", "Back-end", MaterialIconKind.Database, false, "Opens the back-end panel"),
        new("developer", "Developer", MaterialIconKind.CodeBraces, false, "Opens the developer panel"),
        new("design", "Design", MaterialIconKind.Palette, false, "Opens the design panel"),
        new("jobs", "Jobs", MaterialIconKind.Briefcase, false, "Opens the jobs panel"),
        new("mysites", "My sites", MaterialIconKind.Web, false, "Opens the My sites page"),
        new("settings", "Settings", Glyphs.Settings, true, "Opens the settings page"),
    };

    private static MaterialIconKind SidebarIconKind(string? name) =>
        Enum.TryParse<MaterialIconKind>(name, ignoreCase: true, out var kind)
            ? kind
            : MaterialIconKind.Web;
    // Sidebar button already toggled by its PointerPressed (see
    // OnSidebarPointerPressed); its following Click is swallowed so the
    // toggle does not run twice.
    private Button? _sidebarPointerToggleButton;

    /* ------------------------------------------------------------ build */

    private void BuildSidebar()
    {
        SidebarAppIconBtn = new Button
        {
            Width = 40,
            Height = 40,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Content = new Image
            {
                Source = new BitmapImage(new Uri("ms-appx:///Assets/browser.png")),
                Width = 30,
                Height = 30,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false,
            },
        };
        ToolTipService.SetToolTip(SidebarAppIconBtn, "Home");
        AutomationProperties.SetName(SidebarAppIconBtn, "Home");
        SidebarAppIconBtn.Click += SidebarAppIcon_Click;

        SidebarAccountBtn = new Button
        {
            Width = 40,
            Height = 40,
            Margin = new Thickness(0, 4, 0, 4),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            Foreground = Pal.StrongText,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            // Center the avatar at its natural square size: the default
            // Stretch content alignment lets the button template stretch
            // the content slot and deform the profile picture.
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        SidebarAccountBtn.Click += SidebarAccount_Click;
        RefreshSidebarAccountButton();

        SidebarBookmarksBtn = SidebarGlyphButton(Glyphs.Bookmark, "Bookmarks", SidebarBookmarks_Click);
        SidebarAppsBtn = SidebarGlyphButton(Glyphs.Grid, "Apps", SidebarApps_Click);
        SidebarSocialBtn = SidebarGlyphButton(MaterialIconKind.Forum, "Social media", SidebarSocial_Click);
        SidebarAiBtn = SidebarGlyphButton(MaterialIconKind.AutoAwesome, "AI apps", SidebarAi_Click);
        SidebarBackendBtn = SidebarGlyphButton(MaterialIconKind.Database, "Back-end", SidebarBackend_Click);
        SidebarDeveloperBtn = SidebarGlyphButton(MaterialIconKind.CodeBraces, "Developer", SidebarDeveloper_Click);
        SidebarDesignBtn = SidebarGlyphButton(MaterialIconKind.Palette, "Design", SidebarDesign_Click);
        SidebarJobsBtn = SidebarGlyphButton(MaterialIconKind.Briefcase, "Jobs", SidebarJobs_Click);
        SidebarMySitesBtn = SidebarGlyphButton(MaterialIconKind.Web, "My sites", SidebarMySites_Click);
        SidebarBracesBtn = SidebarGlyphButton(Glyphs.Settings, "Settings", SidebarBraces_Click);

        var top = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8,
            Padding = new Thickness(0, 8, 0, 8),
        };
        top.Children.Add(SidebarBookmarksBtn);
        top.Children.Add(SidebarAppsBtn);
        top.Children.Add(SidebarSocialBtn);
        top.Children.Add(SidebarAiBtn);
        top.Children.Add(SidebarBackendBtn);
        top.Children.Add(SidebarDeveloperBtn);
        top.Children.Add(SidebarDesignBtn);
        top.Children.Add(SidebarJobsBtn);
        top.Children.Add(SidebarMySitesBtn);
        _sidebarCustomPanel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8,
        };
        top.Children.Add(_sidebarCustomPanel);
        _sidebarTopPanel = top;

        SidebarTopDivider = new Border
        {
            Width = 32,
            Height = 1,
            Background = Pal.Divider,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        SidebarBottomDivider = new Border
        {
            Width = 32,
            Height = 1,
            Background = Pal.Divider,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var bottom = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8,
            Padding = new Thickness(0, 8, 0, 8),
        };
        bottom.Children.Add(SidebarBracesBtn);
        _sidebarBottomPanel = bottom;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(SidebarAppIconBtn, 0);
        grid.Children.Add(SidebarAppIconBtn);
        Grid.SetRow(SidebarAccountBtn, 1);
        grid.Children.Add(SidebarAccountBtn);
        Grid.SetRow(SidebarTopDivider, 2);
        grid.Children.Add(SidebarTopDivider);
        Grid.SetRow(top, 3);
        grid.Children.Add(top);
        Grid.SetRow(SidebarBottomDivider, 5);
        grid.Children.Add(SidebarBottomDivider);
        Grid.SetRow(bottom, 6);
        grid.Children.Add(bottom);

        Sidebar = new Border
        {
            CornerRadius = new CornerRadius(0, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = grid,
        };
        ApplySidebarTheme();
        SidebarHost.Children.Add(Sidebar);
        // User-added buttons + the saved show/hide choices. Panels are built
        // after the sidebar (see the MainWindow constructor), so this first
        // pass only sets visibility — hiding a button whose panel is open is
        // handled by ApplySidebarVisibility once the panels exist.
        RefreshSidebarCustomButtons();
        ApplySidebarVisibility(closePanels: false);
        // Toggle on press, not only on Click: while a SplitView pane is
        // open, the press on a sidebar button is consumed as a light
        // dismiss of that pane (LightDismissOverlayMode=Off only hides
        // the dimming, it does not disable the dismiss), so the button
        // never receives its Click and the requested panel never opens.
        // handledEventsToo lets this run even when the press was already
        // handled by the light-dismiss logic. The Click handlers below
        // swallow the Click that follows a press toggle; keyboard and
        // automation activation (no press) still go through Click.
        SidebarHost.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSidebarPointerPressed), handledEventsToo: true);
        SidebarHost.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnSidebarPointerReleased), handledEventsToo: true);
        SidebarHost.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnSidebarPointerReleased), handledEventsToo: true);
    }

    private Button SidebarGlyphButton(MaterialIconKind glyph, string label, RoutedEventHandler onClick)
    {
        var btn = new Button
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            Foreground = Pal.StrongText,
            Content = UiFactory.Icon(glyph, 20, Pal.StrongText),
        };
        btn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        btn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        ToolTipService.SetToolTip(btn, label);
        AutomationProperties.SetName(btn, label);
        btn.Click += onClick;
        return btn;
    }

    /* ------------------------------------------------------------ theme + layout */

    // The strip used ThemeResource brushes in XAML; built in code it takes
    // the same palette value (Header) and is repainted whenever
    // ApplyTheme recreates the palette.
    private void ApplySidebarTheme()
    {
        Sidebar.Background = Pal.Header;
        SidebarTopDivider.Background = Pal.Divider;
        SidebarBottomDivider.Background = Pal.Divider;
        foreach (var btn in new[] { SidebarBookmarksBtn, SidebarAppsBtn, SidebarSocialBtn, SidebarAiBtn, SidebarBackendBtn, SidebarDeveloperBtn, SidebarDesignBtn, SidebarJobsBtn, SidebarMySitesBtn, SidebarBracesBtn })
        {
            btn.Foreground = Pal.StrongText;
            if (btn.Content is MaterialIcon icon) icon.Foreground = Pal.StrongText;
        }
        foreach (var btn in _customSidebarButtons.Values)
        {
            btn.Foreground = Pal.StrongText;
            if (btn.Content is MaterialIcon icon) icon.Foreground = Pal.StrongText;
        }
        RefreshCustomSidebarButtonVisuals();
        RefreshSidebarAccountButton();
        ApplyBookmarksButtonVisual();
        ApplyAppsButtonVisual();
        ApplySocialButtonVisual();
        ApplyAiButtonVisual();
        ApplyBackendButtonVisual();
        ApplyDeveloperButtonVisual();
        ApplyDesignButtonVisual();
        ApplyJobsButtonVisual();
        // The loop above resets glyph colors; re-dim if on accounts page.
        SetSidebarWorkspaceButtonsEnabled(_screen == "workspace");
    }

    /* ------------------------------------------ visibility + custom buttons
       The sidebar management page (app://sidebar) drives these: built-in
       buttons are shown/hidden by id (AppData.HiddenSidebarButtons), and
       the user-added buttons (AppData.SidebarButtons) are rebuilt into
       _sidebarCustomPanel exactly like the built-in glyph buttons. */

    private bool IsBuiltinSidebarVisible(string id) =>
        !_store.Data.HiddenSidebarButtons.Contains(id);

    private void SetBuiltinSidebarVisible(string id, bool visible)
    {
        if (visible) _store.Data.HiddenSidebarButtons.RemoveAll(h => h == id);
        else if (!_store.Data.HiddenSidebarButtons.Contains(id))
            _store.Data.HiddenSidebarButtons.Add(id);
    }

    // Reflects the saved show/hide choices on the strip. Hiding a panel
    // button also closes its panel (services unaffected). The app icon
    // always stays.
    private void ApplySidebarVisibility(bool closePanels = true)
    {
        void Apply(string id, Button btn)
        {
            if (btn is null) return;
            btn.Visibility = IsBuiltinSidebarVisible(id) ? Visibility.Visible : Visibility.Collapsed;
        }
        Apply("bookmarks", SidebarBookmarksBtn);
        Apply("apps", SidebarAppsBtn);
        Apply("social", SidebarSocialBtn);
        Apply("ai", SidebarAiBtn);
        Apply("backend", SidebarBackendBtn);
        Apply("developer", SidebarDeveloperBtn);
        Apply("design", SidebarDesignBtn);
        Apply("jobs", SidebarJobsBtn);
        Apply("mysites", SidebarMySitesBtn);
        Apply("settings", SidebarBracesBtn);
        if (closePanels)
        {
            if (!IsBuiltinSidebarVisible("bookmarks")) CloseBookmarksPanel();
            if (!IsBuiltinSidebarVisible("apps")) CloseAppsPanel();
            if (!IsBuiltinSidebarVisible("social")) CloseSocialPanel();
            if (!IsBuiltinSidebarVisible("ai")) CloseAiPanel();
            if (!IsBuiltinSidebarVisible("backend")) CloseBackendPanel();
            if (!IsBuiltinSidebarVisible("developer")) CloseDeveloperPanel();
            if (!IsBuiltinSidebarVisible("design")) CloseDesignPanel();
            if (!IsBuiltinSidebarVisible("jobs")) CloseJobsPanel();
        }
        // The top divider only makes sense above a non-empty top section.
        bool topAnyVisible = BuiltinSidebarDefs.Where(d => !d.Bottom).Any(d => IsBuiltinSidebarVisible(d.Id))
            || _customSidebarButtons.Count > 0;
        SidebarTopDivider.Visibility = topAnyVisible ? Visibility.Visible : Visibility.Collapsed;
        RefreshCustomSidebarButtonVisuals();
    }

    private void RefreshSidebarCustomButtons()
    {
        if (_sidebarCustomPanel is null) return;
        _customSidebarButtons.Clear();
        _sidebarCustomPanel.Children.Clear();
        foreach (var entry in _store.Data.SidebarButtons
                     .OrderBy(b => b.SortOrder).ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase))
        {
            if (!entry.Visible) continue;
            var btn = BuildCustomSidebarButton(entry);
            _customSidebarButtons[entry.Id] = btn;
            _sidebarCustomPanel.Children.Add(btn);
        }
        bool topAnyVisible = BuiltinSidebarDefs.Where(d => !d.Bottom).Any(d => IsBuiltinSidebarVisible(d.Id))
            || _customSidebarButtons.Count > 0;
        if (SidebarTopDivider is not null)
            SidebarTopDivider.Visibility = topAnyVisible ? Visibility.Visible : Visibility.Collapsed;
        RefreshCustomSidebarButtonVisuals();
        // Freshly built custom buttons start enabled; re-apply the
        // accounts-page disabled state if applicable.
        SetSidebarWorkspaceButtonsEnabled(_screen == "workspace");
    }

    // Same construction as SidebarGlyphButton, so a custom button is
    // indistinguishable from a built-in one in the strip (40x40, radius 10,
    // label as the tooltip/automation name); only the content differs
    // (site favicon / picked image / material glyph / letter tile).
    private Button BuildCustomSidebarButton(SidebarButtonEntry entry)
    {
        string id = entry.Id;
        var btn = new Button
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            Foreground = Pal.StrongText,
            Content = SidebarButtonContent(entry),
        };
        btn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        btn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        // Right-click menu (custom buttons only, and only once the
        // button actually has projects): Projects opens the display
        // dialog for this button's own project links.
        if (ProjectsForOwner(OwnerKindSidebar, id).Count > 0)
        {
            var flyout = new MenuFlyout();
            var projectsItem = new MenuFlyoutItem
            {
                Text = Localizer.T("Projects"),
                Foreground = Pal.Ink,
            };
            projectsItem.Click += (_, _) => ShowOwnerProjectsDialog(OwnerKindSidebar, id, entry.Label);
            flyout.Items.Add(projectsItem);
            AutomationProperties.SetName(flyout, $"More actions for {entry.Label}");
            btn.ContextFlyout = flyout;
        }
        ToolTipService.SetToolTip(btn, entry.Label);
        AutomationProperties.SetName(btn, entry.Label);
        btn.Click += (_, _) =>
        {
            if (ConsumeSidebarPointerToggle(btn)) return;
            InvokeCustomSidebarButton(id);
        };
        return btn;
    }

    // The visual content of a sidebar button (also used for the previews
    // and rows on the management page). Resolution order: stored image
    // (auto-fetched favicon or picked picture) -> letter tile (letter
    // mode) -> material glyph (material mode, and the auto fallback).
    private FrameworkElement SidebarButtonContent(SidebarButtonEntry entry)
    {
        string mode = string.IsNullOrWhiteSpace(entry.IconMode) ? "auto" : entry.IconMode;
        if ((mode is "auto" or "image") && !string.IsNullOrWhiteSpace(entry.IconImageBase64))
        {
            try
            {
                var bytes = Convert.FromBase64String(entry.IconImageBase64!);
                var bmp = new BitmapImage();
                // Keep the stream alive via Tag (same as UiFactory.ServiceTile).
                var ms = new MemoryStream(bytes);
                var ras = ms.AsRandomAccessStream();
                bmp.SetSource(ras);
                var img = new Image
                {
                    Source = bmp,
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                };
                img.Tag = ras;
                return img;
            }
            catch { /* fall through to the glyph / letter below */ }
        }
        if (mode == "letter")
        {
            string initial = "?";
            foreach (char ch in entry.Label ?? "")
            {
                if (char.IsLetterOrDigit(ch)) { initial = char.ToUpperInvariant(ch).ToString(); break; }
            }
            string color = string.IsNullOrWhiteSpace(entry.Color) ? "#5B3DF5" : entry.Color;
            var text = UiFactory.Text(initial, 13, Pal.White, UiWeight.SemiBold);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            var tile = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(8),
                Background = Pal.Brush(color),
                Child = text,
            };
            UiFactory.DisableHitTest(tile);
            return tile;
        }
        return UiFactory.Icon(SidebarIconKind(entry.Icon), 20, Pal.StrongText);
    }

    private void InvokeCustomSidebarButton(string id)
    {
        var entry = _store.Data.SidebarButtons.FirstOrDefault(b => b.Id == id);
        if (entry is null) return;
        switch (entry.ActionKind)
        {
            case "page":
                if (ActiveAccount is not null) OpenInternalPage(entry.Target);
                break;
            case "panel":
                TogglePanelBySidebarId(entry.Target);
                break;
            default: // "web": open the site in a tab of the active account
                var account = ActiveAccount;
                if (account is null || string.IsNullOrWhiteSpace(entry.Target)) return;
                var existing = TabsOf(account.Id)
                    .FirstOrDefault(t => !t.IsInternal && t.Url == entry.Target);
                if (existing is not null) ActivateTab(existing);
                else CreateTab(account.Id, entry.Target);
                break;
        }
    }

    private void TogglePanelBySidebarId(string panelId)
    {
        switch (panelId)
        {
            case "bookmarks": ToggleBookmarksPanel(); break;
            case "apps": ToggleAppsPanel(); break;
            case "social": ToggleSocialPanel(); break;
            case "ai": ToggleAiPanel(); break;
            case "backend": ToggleBackendPanel(); break;
            case "developer": ToggleDeveloperPanel(); break;
            case "design": ToggleDesignPanel(); break;
            case "jobs": ToggleJobsPanel(); break;
        }
    }

    private bool PanelOpenBySidebarId(string panelId) => panelId switch
    {
        "bookmarks" => _bookmarksPanelOpen,
        "apps" => _appsPanelOpen,
        "social" => _socialPanelOpen,
        "ai" => _aiPanelOpen,
        "backend" => _backendPanel?.IsOpen == true,
        "developer" => _developerPanel?.IsOpen == true,
        "design" => _designPanel?.IsOpen == true,
        "jobs" => _jobsPanel?.IsOpen == true,
        _ => false,
    };

    // True when the active tab is the internal page behind a sidebar
    // button (app://<kind>): the button reads selected on its page just
    // like it does while its panel is open.
    private bool IsSidebarPageActive(string? kind) =>
        !string.IsNullOrWhiteSpace(kind) &&
        ActiveTab is { IsInternal: true } tab && tab.InternalKind == kind;

    // Shared sidebar selected/hover paint for the buttons without their
    // own Apply*ButtonVisual (My sites / Settings pages).
    private void ApplySidebarButtonVisual(Button? btn, bool selected)
    {
        if (btn is null) return;
        if (btn.Content is MaterialIcon icon)
            icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        btn.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
        btn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        btn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
    }

    // Re-paints every built-in sidebar button from its current state
    // (panel open or its internal page active). Called on every tab /
    // content switch (RefreshContentVisibility) so the highlight follows
    // the page the user is actually on.
    private void RefreshSidebarActiveVisuals()
    {
        ApplyBookmarksButtonVisual();
        ApplyAppsButtonVisual();
        ApplySocialButtonVisual();
        ApplyAiButtonVisual();
        ApplyBackendButtonVisual();
        ApplyDeveloperButtonVisual();
        ApplyDesignButtonVisual();
        ApplyJobsButtonVisual();
        ApplySidebarButtonVisual(SidebarMySitesBtn, IsSidebarPageActive("mysites"));
        ApplySidebarButtonVisual(SidebarBracesBtn, IsSidebarPageActive("settings"));
        RefreshCustomSidebarButtonVisuals();
    }

    // Custom buttons highlight like their built-in twins: panel-target
    // ones while the panel is open, page-target ones while their page is
    // active, web-target ones while that exact site tab is active. Called
    // from every built-in Apply*ButtonVisual (and ApplySidebarTheme) so
    // the highlight always follows the current state.
    private void RefreshCustomSidebarButtonVisuals()
    {
        if (_customSidebarButtons.Count == 0) return;
        foreach (var (id, btn) in _customSidebarButtons)
        {
            var entry = _store.Data.SidebarButtons.FirstOrDefault(b => b.Id == id);
            if (entry is null) continue;
            bool selected = entry.ActionKind switch
            {
                "panel" => PanelOpenBySidebarId(entry.Target),
                "page" => IsSidebarPageActive(entry.Target),
                "web" => ActiveTab is { IsInternal: false } tab &&
                    string.Equals(tab.Url, entry.Target, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
            btn.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
            btn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
            btn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
            if (btn.Content is MaterialIcon icon)
                icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        }
    }

    // Sidebar strip is part of the shell on every screen, flush with the
    // start edge (left in English, right in Arabic — ApplyRootColumns
    // swaps the columns) and against the content. On the accounts page
    // (the app's first page, before any account workspace exists) the
    // strip stays visible but its workspace-only buttons are disabled —
    // an account must be picked first — while the app icon stays
    // enabled. Panels are closed either way when leaving it.
    private void UpdateSidebarForScreen(bool workspace)
    {
        Sidebar.Visibility = Visibility.Visible;
        ApplyRootColumns(true);
        RefreshSidebarAccountButton();
        SetSidebarWorkspaceButtonsEnabled(workspace);
        if (!workspace)
        {
            CloseAccountPanel();
            CloseBookmarksPanel();
            CloseAppsPanel();
            CloseSocialPanel();
            CloseAiPanel();
            CloseBackendPanel();
            CloseDeveloperPanel();
            CloseDesignPanel();
            CloseJobsPanel();
        }
    }

    // Enable/disable the workspace-only sidebar buttons (panels, settings
    // page and user-added buttons). Disabled ones also dim their glyph so
    // the strip reads as "pick an account first" on the accounts page.
    // The app icon always stays enabled.
    private void SetSidebarWorkspaceButtonsEnabled(bool enabled)
    {
        foreach (var btn in new[]
        {
            SidebarBookmarksBtn, SidebarAppsBtn, SidebarSocialBtn, SidebarAiBtn,
            SidebarBackendBtn, SidebarDeveloperBtn, SidebarDesignBtn, SidebarJobsBtn,
            SidebarMySitesBtn, SidebarBracesBtn,
        })
        {
            if (btn is null) continue;
            btn.IsEnabled = enabled;
            if (btn.Content is MaterialIcon icon)
                icon.Foreground = enabled ? Pal.StrongText : Pal.Faint;
        }
        foreach (var btn in _customSidebarButtons.Values)
        {
            if (btn is null) continue;
            btn.IsEnabled = enabled;
            if (btn.Content is MaterialIcon icon)
                icon.Foreground = enabled ? Pal.StrongText : Pal.Faint;
        }
        // The account avatar under the app icon is workspace-only too:
        // dim the whole button (its content is an avatar, not a glyph).
        if (SidebarAccountBtn is not null)
        {
            SidebarAccountBtn.IsEnabled = enabled;
            SidebarAccountBtn.Opacity = enabled ? 1 : 0.5;
        }
    }

    /* ------------------------------------------------------------ actions */

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    // Called from a panel's PaneClosing when an external (light-dismiss)
    // close is attempted while the panel is open. The press that caused
    // it landed on the SplitView's outer dismiss popup (which covers
    // the whole sidebar strip), so no sidebar button ever sees it. If
    // the cursor is over a sidebar button, queue that button's toggle
    // for after the press finishes and return true so the caller
    // cancels the dismiss close (the queued toggle then closes the
    // old panel programmatically and opens the requested one).
    // Presses elsewhere return false and light-dismiss proceeds.
    private bool QueueSidebarToggleForCursor()
    {
        // A right press is a context-menu press on the button under the
        // cursor, never a toggle: let the light dismiss proceed.
        if ((GetAsyncKeyState(0x02) & 0x8000) != 0) return false;
        if (!GetCursorPos(out var pt)) return false;
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (!ScreenToClient(hwnd, ref pt)) return false;
        double scale = RootGrid.XamlRoot.RasterizationScale;
        var candidates = new List<Button>
        {
            SidebarAppIconBtn, SidebarAccountBtn, SidebarBookmarksBtn, SidebarAppsBtn, SidebarSocialBtn,
            SidebarAiBtn, SidebarBackendBtn, SidebarDeveloperBtn, SidebarDesignBtn, SidebarJobsBtn, SidebarMySitesBtn, SidebarBracesBtn,
        };
        candidates.AddRange(_customSidebarButtons.Values);
        foreach (var btn in candidates)
        {
            if (btn is null) continue;
            // Hidden (sidebar page) buttons have no bounds to hit.
            if (btn.Visibility != Visibility.Visible || btn.ActualWidth <= 0 || btn.ActualHeight <= 0) continue;
            var origin = btn.TransformToVisual(null)
                .TransformPoint(new Windows.Foundation.Point(0, 0));
            double x0 = origin.X * scale, y0 = origin.Y * scale;
            double x1 = x0 + btn.ActualWidth * scale, y1 = y0 + btn.ActualHeight * scale;
            if (pt.X < x0 || pt.X > x1 || pt.Y < y0 || pt.Y > y1) continue;
            var target = btn;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => InvokeSidebarButton(target));
            return true;
        }
        return false;
    }

    private void OnSidebarPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Right press: leave it to the button's ContextFlyout.
        if (e.GetCurrentPoint(SidebarHost).Properties.IsRightButtonPressed) return;
        var btn = FindSidebarButton(e.OriginalSource as DependencyObject);
        if (btn is null) return;
        _sidebarPointerToggleButton = btn;
        InvokeSidebarButton(btn);
    }

    private void OnSidebarPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var btn = _sidebarPointerToggleButton;
        if (btn is null) return;
        // The button's Click (raised on release, when it is not
        // swallowed by the light dismiss) runs before this queued
        // callback; clear the marker afterwards either way so a later
        // keyboard/automation Click is not suppressed.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_sidebarPointerToggleButton == btn) _sidebarPointerToggleButton = null;
        });
    }

    private bool ConsumeSidebarPointerToggle(Button btn)
    {
        if (_sidebarPointerToggleButton != btn) return false;
        _sidebarPointerToggleButton = null;
        return true;
    }

    private static Button? FindSidebarButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Button btn) return btn;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void InvokeSidebarButton(Button btn)
    {
        // Pointer-press path bypasses IsEnabled: on the accounts page only
        // the app icon does anything (it guards on an active account);
        // workspace actions stay inert there.
        if (_screen != "workspace" && btn != SidebarAppIconBtn) return;
        if (btn == SidebarBookmarksBtn) ToggleBookmarksPanel();
        else if (btn == SidebarAppsBtn) ToggleAppsPanel();
        else if (btn == SidebarSocialBtn) ToggleSocialPanel();
        else if (btn == SidebarAiBtn) ToggleAiPanel();
        else if (btn == SidebarBackendBtn) ToggleBackendPanel();
        else if (btn == SidebarDeveloperBtn) ToggleDeveloperPanel();
        else if (btn == SidebarDesignBtn) ToggleDesignPanel();
        else if (btn == SidebarJobsBtn) ToggleJobsPanel();
        else if (btn == SidebarMySitesBtn)
        {
            if (ActiveAccount is not null) OpenInternalPage("mysites");
        }
        else if (btn == SidebarAccountBtn) ToggleAccountPanel();
        else if (btn == SidebarAppIconBtn)
        {
            if (ActiveAccount is not null) OpenInternalPage("home");
        }
        else if (btn == SidebarBracesBtn)
        {
            if (ActiveAccount is not null) OpenInternalPage("settings");
        }
        else
        {
            var custom = _customSidebarButtons.FirstOrDefault(kv => kv.Value == btn);
            if (custom.Value is not null) InvokeCustomSidebarButton(custom.Key);
        }
    }

    private void SidebarAppIcon_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarAppIconBtn)) return;
        if (ActiveAccount is not null) OpenInternalPage("home");
    }

    private void SidebarBookmarks_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarBookmarksBtn)) return;
        ToggleBookmarksPanel();
    }

    private void SidebarApps_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarAppsBtn)) return;
        ToggleAppsPanel();
    }

    private void SidebarSocial_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarSocialBtn)) return;
        ToggleSocialPanel();
    }

    private void SidebarAi_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarAiBtn)) return;
        ToggleAiPanel();
    }

    private void SidebarBackend_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarBackendBtn)) return;
        ToggleBackendPanel();
    }

    private void SidebarDeveloper_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarDeveloperBtn)) return;
        ToggleDeveloperPanel();
    }

    private void SidebarDesign_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarDesignBtn)) return;
        ToggleDesignPanel();
    }

    private void SidebarJobs_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarJobsBtn)) return;
        ToggleJobsPanel();
    }

    private void SidebarMySites_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarMySitesBtn)) return;
        if (ActiveAccount is not null) OpenInternalPage("mysites");
    }

    private void SidebarAccount_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarAccountBtn)) return;
        ToggleAccountPanel();
    }

    private void SidebarBraces_Click(object sender, RoutedEventArgs e)
    {
        if (ConsumeSidebarPointerToggle(SidebarBracesBtn)) return;
        if (ActiveAccount is not null) OpenInternalPage("settings");
    }

}
