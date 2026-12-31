using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// The all-apps page (app://apps) as its own partial-class file, mirroring
// BookmarksPage.cs: the page UI lives here, while installing a page as an
// app (OpenAddApp / InstallUrlAsApp) and persistence (AppStore) stay in
// OverlaysController / WorkspaceController. The standalone Home/Manage
// overlay keeps using OverlaysController.BuildAllAppsGroups.
//
// This page's specialty is launching sites so they look like installed
// apps (Chrome's "Install page as app" / `--app` mode): clicking a card
// opens the site in its own small window with no tab strip and no address
// bar — just back/forward/reload and the page title — while sharing the
// owning account's isolated WebView2 profile, so sign-ins carry over.
// The card's secondary actions open the same site in a normal tab, pin
// the app to the top, or remove it. "Add app" (same form as the toolbar
// Install-as-app button) installs any URL as a new app here.
public sealed partial class MainWindow
{
    // One standalone window per launched app (app id -> window), so
    // clicking an already-open app just brings its window forward.
    private readonly Dictionary<string, Window> _appWindows = new();

    // Group sections the user collapsed on the apps page (key
    // "account|<id>" / "service|<key>"). Session-scoped, like the query.
    private readonly HashSet<string> _collapsedAppsSections = new(StringComparer.Ordinal);

    // All-apps page (app://apps): every account's installed apps grouped
    // by account or by service, searchable, each card launching its site
    // as an app window. The `account` argument is the workspace account
    // the page belongs to (used as the Add-app target, like the old page).
    private FrameworkElement BuildAppsPage(Account account)
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        int totalApps = _store.Data.Apps.Count(a => a.ShowInApps);
        int pinnedApps = _store.Data.Apps.Count(a => a.ShowInApps && a.Pinned);
        int accountCount = _store.Data.Apps.Where(a => a.ShowInApps).Select(a => a.AccountId).Distinct().Count();

        var root = new StackPanel { Spacing = 0 };

        /* ------------------------------------------------------------ Page header */
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text("All apps", 24, Pal.Ink, UiWeight.SemiBold));
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        chips.Children.Add(BmChip($"{totalApps} {(totalApps == 1 ? "app" : "apps")} installed"));
        chips.Children.Add(BmChip($"{pinnedApps} pinned"));
        chips.Children.Add(BmChip($"{accountCount} {(accountCount == 1 ? "account" : "accounts")}"));
        var chipHint = UiFactory.Text("Drag a card's grip to reorder · click to launch it in its own window", 12, Pal.Muted);
        chipHint.VerticalAlignment = VerticalAlignment.Center;
        chips.Children.Add(chipHint);
        titles.Children.Add(chips);
        header.Children.Add(titles);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        headerActions.Children.Add(BmMakeButton(true, false, UiFactory.Icon(Glyphs.Add, 14, white), "Add app", 38,
            "Add app (install any page as an app: name, URL, service)", () => OpenAddApp(account.Id)));
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);
        root.Children.Add(header);
        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 20, 0, 0) });

        /* ------------------------------------------------------------ Search + grouping */
        var searchBox = new AppTextBox
        {
            PlaceholderText = "Search apps, projects or accounts",
            Text = _allAppsQuery,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Pal.Ink,
            Background = Pal.Transparent,
        };
        // Neutralize the Windows TextBox chrome: the container draws everything.
        foreach (var key in new[]
        {
            "TextControlBackground", "TextControlBackgroundPointerOver",
            "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
            "TextControlBorderBrush", "TextControlBorderBrushPointerOver",
            "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled",
        })
            searchBox.Resources[key] = Pal.Transparent;
        searchBox.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        searchBox.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        AutomationProperties.SetName(searchBox, "Search apps");

        var searchIcon = new MaterialIcon
        {
            Kind = MaterialIconKind.Magnify,
            FontSize = 15,
            Foreground = Pal.Muted,
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var focusRing = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderBrush = Pal.Accent,
            BorderThickness = new Thickness(2),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var searchRow = new Grid { ColumnSpacing = 6 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.Children.Add(searchIcon);
        Grid.SetColumn(searchBox, 1);
        searchRow.Children.Add(searchBox);
        var searchField = new Grid { Height = 44 };
        searchField.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderBrush = Pal.Line,
            BorderThickness = new Thickness(1),
            Background = Pal.Surface,
        });
        searchField.Children.Add(focusRing);
        searchField.Children.Add(searchRow);
        searchBox.GotFocus += (_, _) => SwitcherAnimate(focusRing, "Opacity", 1, 180);
        searchBox.LostFocus += (_, _) => SwitcherAnimate(focusRing, "Opacity", 0, 220);

        var toggleHost = new Border
        {
            Background = Pal.Omnibox,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var toggleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var byAccountBtn = new Button
        {
            Content = new TextBlock { Text = "By account", FontSize = 12, IsHitTestVisible = false },
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
        };
        var byServiceBtn = new Button
        {
            Content = new TextBlock { Text = "By service", FontSize = 12, IsHitTestVisible = false },
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(byAccountBtn, "Group apps by account");
        AutomationProperties.SetName(byServiceBtn, "Group apps by service");
        toggleRow.Children.Add(byAccountBtn);
        toggleRow.Children.Add(byServiceBtn);
        toggleHost.Child = toggleRow;

        var searchBar = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 20, 0, 0) };
        searchBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchBar.Children.Add(searchField);
        Grid.SetColumn(toggleHost, 1);
        searchBar.Children.Add(toggleHost);
        root.Children.Add(searchBar);

        var groupsHost = new StackPanel { Spacing = 0, Margin = new Thickness(0, 4, 0, 0) };
        root.Children.Add(groupsHost);

        // Collapsible group sections, like the bookmarks folder sections:
        // each heading owns a body panel that is simply hidden when the
        // section is collapsed, without rebuilding the page.
        var sectionBodies = new Dictionary<string, StackPanel>(StringComparer.Ordinal);
        var sectionChevrons = new Dictionary<string, MaterialIcon>(StringComparer.Ordinal);
        var sectionSubTexts = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var sectionSubBases = new Dictionary<string, string>(StringComparer.Ordinal);
        var sectionLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        var sectionToggles = new Dictionary<string, Button>(StringComparer.Ordinal);

        // Card drag-to-reorder state + the move itself. Manual order
        // applies inside one group (account / service, per the current
        // grouping toggle) and one pinned segment — pinned apps stay
        // on top; list order in the vault is the within-segment order
        // and is persisted by AppStore.Save as sort_order.
        string? draggedAppId = null;

        string AppGroupKey(AppEntry app) =>
            _allAppsGroupBy == "account" ? app.AccountId : app.Service;

        void MoveAppCard(string draggedId, string targetId)
        {
            var draggedApp = _store.Data.Apps.FirstOrDefault(a => a.Id == draggedId);
            var targetApp = _store.Data.Apps.FirstOrDefault(a => a.Id == targetId);
            if (draggedApp is null || targetApp is null) return;
            if (draggedApp.Pinned != targetApp.Pinned) return;
            if (AppGroupKey(draggedApp) != AppGroupKey(targetApp)) return;
            if (!MoveCardInList(_store.Data.Apps, draggedId, targetId, a => a.Id)) return;
            _store.Save();
            RefreshAppsPanelContent();
            Rebuild();
        }

        /* ------------------------------------------------------------ App card */
        FrameworkElement AppCard(AppEntry app, string groupKey, string? prevId, string? nextId)
        {
            var capturedApp = app;
            var meta = ServiceCatalog.Meta(capturedApp.Service);
            string appName = string.IsNullOrWhiteSpace(capturedApp.Name) ? meta.Label : capturedApp.Name;

            // Actions: real Buttons (IsFromButton keeps working), hidden until hover.
            var launch = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Open, 14, Pal.Accent), null, 30,
                $"Launch {appName} as app", () => LaunchAppAsWindow(capturedApp));
            var openTab = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Globe, 14, Pal.Muted), null, 30,
                $"Open {appName} in a browser tab", () => OpenApp(capturedApp.Id));
            var exportFile = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Download, 14, Pal.Muted), null, 30,
                $"Save {appName} as .wbpage file", () => ExportAppAsWebPageFile(capturedApp));
            var hasShortcut = AppShortcut.Exists(capturedApp);
            var shortcutBtn = BmMakeButton(false, true,
                UiFactory.Icon(Glyphs.Install, 14, hasShortcut ? Pal.Accent : Pal.Muted), null, 30,
                hasShortcut ? $"Remove Windows shortcut for {appName}" : $"Create Windows shortcut for {appName}",
                async () =>
                {
                    if (AppShortcut.Exists(capturedApp))
                    {
                        AppShortcut.Delete(capturedApp);
                    }
                    else
                    {
                        var shortcutError = await AppShortcut.TryCreateAsync(capturedApp);
                        if (shortcutError is not null)
                        {
                            _ = ShowMessageAsync("Windows shortcut", shortcutError);
                            return;
                        }
                    }
                    Rebuild();
                });
            var rename = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Edit, 14, Pal.Muted), null, 30,
                $"Rename {appName}", () => OpenRenameApp(capturedApp));
            var moveUp = BmMakeButton(false, true, UiFactory.Icon(MaterialIconKind.ChevronUp, 14, Pal.Muted), null, 30,
                Localizer.F("Move {0} up", appName),
                () => { if (prevId is not null) MoveAppCard(capturedApp.Id, prevId); });
            moveUp.IsEnabled = prevId is not null;
            var moveDown = BmMakeButton(false, true, UiFactory.Icon(MaterialIconKind.ChevronDown, 14, Pal.Muted), null, 30,
                Localizer.F("Move {0} down", appName),
                () => { if (nextId is not null) MoveAppCard(capturedApp.Id, nextId); });
            moveDown.IsEnabled = nextId is not null;
            var pin = BmMakeButton(false, true,
                UiFactory.Icon(capturedApp.Pinned ? Glyphs.StarFill : Glyphs.Star, 14,
                    capturedApp.Pinned ? Pal.StarGold : Pal.Muted), null, 30,
                capturedApp.Pinned ? $"Unpin {appName}" : $"Pin {appName} to top", () =>
                {
                    capturedApp.Pinned = !capturedApp.Pinned;
                    _store.Save();
                    RefreshAppsPanelContent();
                    Rebuild();
                });
            var remove = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), null, 30,
                $"Remove {appName}", async () =>
                {
                    var choice = await ConfirmUninstallAsync(capturedApp);
                    ApplyUninstallChoice(capturedApp, choice);
                    if (choice != UninstallChoice.Cancel) Rebuild();
                });
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            actions.Children.Add(launch);
            actions.Children.Add(openTab);
            actions.Children.Add(exportFile);
            actions.Children.Add(shortcutBtn);
            actions.Children.Add(rename);
            actions.Children.Add(moveUp);
            actions.Children.Add(moveDown);
            actions.Children.Add(pin);
            actions.Children.Add(remove);

            // Right-click menu: the same actions as the hover buttons,
            // plus uninstall — discoverable without hovering the card.
            var cardFlyout = new MenuFlyout();
            MenuFlyoutItem FlyoutItem(string text, Action onClick, bool danger = false)
            {
                var item = new MenuFlyoutItem
                {
                    Text = text,
                    Foreground = danger ? Pal.Brush("#B3261E") : Pal.Ink,
                };
                item.Click += (_, _) => onClick();
                return item;
            }
            cardFlyout.Items.Add(FlyoutItem(Localizer.T("Open app"),
                () => LaunchAppAsWindow(capturedApp)));
            cardFlyout.Items.Add(FlyoutItem(Localizer.T("Open in tab"),
                () => OpenApp(capturedApp.Id)));
            cardFlyout.Items.Add(new MenuFlyoutSeparator());
            cardFlyout.Items.Add(FlyoutItem(
                hasShortcut
                    ? Localizer.F("Remove Windows shortcut for {0}", appName)
                    : Localizer.F("Create Windows shortcut for {0}", appName),
                async () =>
                {
                    if (AppShortcut.Exists(capturedApp))
                    {
                        AppShortcut.Delete(capturedApp);
                    }
                    else
                    {
                        var shortcutError = await AppShortcut.TryCreateAsync(capturedApp);
                        if (shortcutError is not null)
                        {
                            _ = ShowMessageAsync("Windows shortcut", shortcutError);
                            return;
                        }
                    }
                    Rebuild();
                }));
            cardFlyout.Items.Add(FlyoutItem(
                capturedApp.Pinned
                    ? Localizer.F("Unpin {0}", appName)
                    : Localizer.F("Pin {0} to top", appName),
                () =>
                {
                    capturedApp.Pinned = !capturedApp.Pinned;
                    _store.Save();
                    RefreshAppsPanelContent();
                    Rebuild();
                }));
            cardFlyout.Items.Add(FlyoutItem(Localizer.T("Refresh icon"), async () =>
            {
                if (await RefreshAppIconAsync(capturedApp)) Rebuild();
                else _ = ShowMessageAsync("Refresh icon", "Could not fetch a new icon for this app.");
            }));
            cardFlyout.Items.Add(FlyoutItem(Localizer.T("Rename app"),
                () => OpenRenameApp(capturedApp)));
            cardFlyout.Items.Add(FlyoutItem(Localizer.F("Save {0} as .wbpage file", appName),
                () => ExportAppAsWebPageFile(capturedApp)));
            cardFlyout.Items.Add(new MenuFlyoutSeparator());
            cardFlyout.Items.Add(FlyoutItem(Localizer.T("Uninstall app"), async () =>
            {
                var choice = await ConfirmUninstallAsync(capturedApp);
                ApplyUninstallChoice(capturedApp, choice);
                if (choice != UninstallChoice.Cancel) Rebuild();
            }, danger: true));

            // Icon tile + name (+ pinned star, like the bookmarks star) on
            // top; the service/host line and the actions on the bottom row.
            var tile = UiFactory.ServiceTile(Pal, capturedApp, 40);
            tile.VerticalAlignment = VerticalAlignment.Top;
            var nameText = UiFactory.Text(appName, 14, Pal.Ink, UiWeight.SemiBold);
            nameText.TextWrapping = TextWrapping.Wrap;
            nameText.MaxLines = 2;
            nameText.VerticalAlignment = VerticalAlignment.Center;

            var pinnedMark = capturedApp.Pinned ? UiFactory.Icon(Glyphs.StarFill, 14, Pal.StarGold) : null;
            var topRow = new Grid { ColumnSpacing = 10 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.Children.Add(CardDragHandle(appName,
                () => draggedAppId = capturedApp.Id,
                () => draggedAppId = null));
            Grid.SetColumn(tile, 1);
            topRow.Children.Add(tile);
            Grid.SetColumn(nameText, 2);
            topRow.Children.Add(nameText);
            if (pinnedMark is not null)
            {
                pinnedMark.VerticalAlignment = VerticalAlignment.Top;
                pinnedMark.Margin = new Thickness(0, 3, 0, 0);
                Grid.SetColumn(pinnedMark, 3);
                topRow.Children.Add(pinnedMark);
            }

            var subText = UiFactory.Text(
                string.IsNullOrWhiteSpace(capturedApp.Url)
                    ? meta.Label
                    : $"{meta.Label} · {ServiceCatalog.HostOf(capturedApp.Url)}",
                11, Pal.Muted, trim: true);
            subText.VerticalAlignment = VerticalAlignment.Center;
            var bottomRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 10, 0, 0), MinHeight = 30 };
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottomRow.Children.Add(subText);
            Grid.SetColumn(actions, 1);
            bottomRow.Children.Add(actions);

            var content = new StackPanel { Margin = new Thickness(14, 14, 14, 10) };
            content.Children.Add(topRow);
            content.Children.Add(bottomRow);

            // Layers (bottom -> top): surface, hover layer, content.
            var surface = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Background = Pal.Surface,
            };
            var hoverLayer = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.AccentHover,
                BorderThickness = new Thickness(1),
                Background = Pal.Hover,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            var lift = new TranslateTransform();
            var card = new Grid { RenderTransform = lift };
            card.Children.Add(surface);
            card.Children.Add(hoverLayer);
            card.Children.Add(content);

            // Slow, smooth hover: layer fades in, card rises 2px, actions fade in.
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            card.PointerEntered += (_, _) =>
            {
                SwitcherAnimate(hoverLayer, "Opacity", 1, BookmarkHoverMs, ease);
                SwitcherAnimate(lift, "Y", -2, BookmarkHoverMs, ease);
                SwitcherAnimate(actions, "Opacity", 1, BookmarkHoverMs, ease);
                actions.IsHitTestVisible = true;
            };
            card.PointerExited += (_, _) =>
            {
                SwitcherAnimate(hoverLayer, "Opacity", 0, BookmarkHoverMs, ease);
                SwitcherAnimate(lift, "Y", 0, BookmarkHoverMs, ease);
                SwitcherAnimate(actions, "Opacity", 0, BookmarkHoverMs, ease);
                actions.IsHitTestVisible = false;
            };

            AutomationProperties.SetName(card, appName);
            ToolTipService.SetToolTip(card,
                string.IsNullOrWhiteSpace(capturedApp.Url)
                    ? appName
                    : $"{appName} — launch as app · {capturedApp.Url}");
            card.ContextFlyout = cardFlyout;
            card.PointerPressed += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource)) return;
                // A press on the drag grip starts a reorder drag, not a launch.
                if (IsFromCardDragHandle(e.OriginalSource)) return;
                // Right-press belongs to the context flyout, not launch.
                if (e.GetCurrentPoint(card).Properties.IsRightButtonPressed) return;
                LaunchAppAsWindow(capturedApp);
            };
            WireCardDropTarget(card, hoverLayer, capturedApp.Id, () => draggedAppId, MoveAppCard,
                draggedId =>
                {
                    var draggedApp = _store.Data.Apps.FirstOrDefault(a => a.Id == draggedId);
                    return draggedApp is not null && draggedApp.Pinned == capturedApp.Pinned &&
                           AppGroupKey(draggedApp) == groupKey;
                });
            return card;
        }

        // App cards in chunked equal-Star rows (the same construction as
        // BookmarkRows / SocialRows): CardColumns cards per row — three
        // across on wide windows (15.6"), two on narrow ones (13") — so
        // they stretch with the page width instead of being squeezed. A
        // partial last row keeps the same card width, leaving its
        // remaining column(s) empty.
        FrameworkElement AppsRows(IEnumerable<FrameworkElement> cardsList)
        {
            var rows = new StackPanel { Spacing = 12, Margin = new Thickness(0, 12, 0, 0) };
            var cards = cardsList.ToList();
            int cols = CardColumns();
            for (int i = 0; i < cards.Count; i += cols)
            {
                var row = new Grid { ColumnSpacing = 12 };
                for (int c = 0; c < cols; c++)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int c = 0; c < cols && i + c < cards.Count; c++)
                {
                    Grid.SetColumn(cards[i + c], c);
                    row.Children.Add(cards[i + c]);
                }
                rows.Children.Add(row);
            }
            return rows;
        }

        // Applies the collapsed/expanded look to one already-built section.
        void StyleAppsSection(string collapseKey, bool collapsed)
        {
            if (sectionBodies.TryGetValue(collapseKey, out var body))
                body.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            if (sectionChevrons.TryGetValue(collapseKey, out var chevron))
                chevron.Kind = collapsed ? Glyphs.ChevronRight : BookmarkChevronDown;
            if (sectionSubTexts.TryGetValue(collapseKey, out var subText) &&
                sectionSubBases.TryGetValue(collapseKey, out var subBase))
                subText.Text = collapsed ? Localizer.F("{0} · collapsed", subBase) : subBase;
            if (sectionToggles.TryGetValue(collapseKey, out var toggle))
            {
                string label = sectionLabels.GetValueOrDefault(collapseKey, "");
                AutomationProperties.SetName(toggle,
                    Localizer.F(collapsed ? "Expand group {0}" : "Collapse group {0}", label));
                ToolTipService.SetToolTip(toggle,
                    Localizer.T(collapsed ? "Expand group" : "Collapse group"));
            }
        }

        void ToggleAppsSection(string collapseKey)
        {
            bool collapsed = !_collapsedAppsSections.Remove(collapseKey);
            if (collapsed) _collapsedAppsSections.Add(collapseKey);
            StyleAppsSection(collapseKey, collapsed);
        }

        /* ------------------------------------------------------------ Groups */
        void StyleToggle()
        {
            byAccountBtn.Background = _allAppsGroupBy == "account" ? Pal.Surface : Pal.Transparent;
            byAccountBtn.Foreground = _allAppsGroupBy == "account" ? Pal.Ink : Pal.Muted;
            byServiceBtn.Background = _allAppsGroupBy == "service" ? Pal.Surface : Pal.Transparent;
            byServiceBtn.Foreground = _allAppsGroupBy == "service" ? Pal.Ink : Pal.Muted;
        }

        void Rebuild()
        {
            StyleToggle();
            groupsHost.Children.Clear();
            sectionBodies.Clear();
            sectionChevrons.Clear();
            sectionSubTexts.Clear();
            sectionSubBases.Clear();
            sectionLabels.Clear();
            sectionToggles.Clear();

            var accountById = _store.Data.Accounts.ToDictionary(a => a.Id);
            string query = _allAppsQuery.Trim();

            var apps = _store.Data.Apps.Where(app =>
            {
                if (!app.ShowInApps) return false;
                var acc = accountById.GetValueOrDefault(app.AccountId);
                return query.Length == 0 ||
                    $"{app.Name} {app.Url} {ServiceCatalog.Meta(app.Service).Label} {acc?.Name} {acc?.Email}"
                        .Contains(query, StringComparison.OrdinalIgnoreCase);
            // Pinned first; within each pinned segment the stored
            // list order (the user's drag-to-reorder order) applies —
            // LINQ's OrderByDescending is stable, so no name tiebreak.
            }).OrderByDescending(a => a.Pinned).ToList();

            // Groups in first-appearance order; keyed by account id or service key.
            var groupOrder = new List<(string Key, string Label, Account? Account, List<AppEntry> Items)>();
            foreach (var app in apps)
            {
                var acc = accountById.GetValueOrDefault(app.AccountId);
                bool byAccount = _allAppsGroupBy == "account";
                string key = byAccount ? app.AccountId : app.Service;
                string label = byAccount ? acc?.Name ?? "Unknown account" : ServiceCatalog.Meta(app.Service).Label;
                int index = groupOrder.FindIndex(g => g.Key == key);
                if (index < 0)
                {
                    groupOrder.Add((key, label, byAccount ? acc : null, new List<AppEntry>()));
                    index = groupOrder.Count - 1;
                }
                groupOrder[index].Items.Add(app);
            }

            foreach (var (key, label, acc, items) in groupOrder)
            {
                string collapseKey = (_allAppsGroupBy == "account" ? "account|" : "service|") + key;
                bool collapsed = _collapsedAppsSections.Contains(collapseKey);
                bool isFirst = groupsHost.Children.Count == 0;
                if (!isFirst)
                {
                    groupsHost.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 32, 0, 0) });
                }

                var section = new StackPanel { Spacing = 0 };

                // Section heading: chevron + icon tile + name + count on the
                // left (the whole left side toggles the section, like the
                // bookmarks folder headings), actions on the right.
                var heading = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, isFirst ? 28 : 16, 0, 0) };
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var headingLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
                var chevron = UiFactory.Icon(collapsed ? Glyphs.ChevronRight : BookmarkChevronDown, 12, Pal.Muted);
                chevron.VerticalAlignment = VerticalAlignment.Center;
                headingLeft.Children.Add(chevron);
                FrameworkElement headingIcon;
                if (acc is not null)
                {
                    headingIcon = UiFactory.Icon(Glyphs.People, 16, Pal.Accent);
                }
                else
                {
                    var meta = ServiceCatalog.Meta(key);
                    headingIcon = UiFactory.Text(meta.Glyph, 13, Pal.White, UiWeight.SemiBold);
                }
                headingIcon.HorizontalAlignment = HorizontalAlignment.Center;
                headingIcon.VerticalAlignment = VerticalAlignment.Center;
                headingLeft.Children.Add(new Border
                {
                    Width = 34,
                    Height = 34,
                    CornerRadius = new CornerRadius(9),
                    Background = acc is not null ? Pal.Hover : Pal.Brush(ServiceCatalog.Meta(key).Color),
                    BorderBrush = acc is not null ? Pal.LineSoft : null,
                    BorderThickness = new Thickness(acc is not null ? 1 : 0),
                    Child = headingIcon,
                });
                var headingTexts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
                string labelText = acc is not null ? label : Localizer.T(label);
                headingTexts.Children.Add(UiFactory.Text(labelText, 15, Pal.Ink, UiWeight.SemiBold, trim: true));
                string subBase = Localizer.F(items.Count == 1 ? "{0} app" : "{0} apps", items.Count);
                var subText = UiFactory.Text(
                    collapsed ? Localizer.F("{0} · collapsed", subBase) : subBase, 12, Pal.Muted, trim: true);
                headingTexts.Children.Add(subText);
                headingLeft.Children.Add(headingTexts);

                // Real button (bare template) so the heading is pointer and
                // keyboard accessible without Windows hover visuals leaking in.
                var collapseButton = new Button
                {
                    Template = BmBareTemplate(),
                    Content = headingLeft,
                    Padding = new Thickness(0),
                    Background = Pal.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(collapseButton,
                    $"{(collapsed ? "Expand" : "Collapse")} group {labelText}");
                ToolTipService.SetToolTip(collapseButton, collapsed ? "Expand group" : "Collapse group");
                collapseButton.Click += (_, _) => ToggleAppsSection(collapseKey);
                heading.Children.Add(collapseButton);

                if (acc is not null)
                {
                    var groupAccount = acc;
                    var openAll = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Open, 14, Pal.Muted), "Open all in tabs", 32,
                        $"Open all apps of {groupAccount.Name} in tabs", () =>
                        {
                            EnterAccount(groupAccount.Id);
                            foreach (var app in _store.Data.Apps.Where(a => a.AccountId == groupAccount.Id && a.ShowInApps).ToList())
                                OpenApp(app.Id);
                        });
                    Grid.SetColumn(openAll, 1);
                    heading.Children.Add(openAll);
                }
                AutomationProperties.SetName(heading, $"Group {labelText}");
                section.Children.Add(heading);

                var body = new StackPanel
                {
                    Spacing = 0,
                    Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible,
                };
                var cards = new List<FrameworkElement>();
                for (int i = 0; i < items.Count; i++)
                {
                    // Visible neighbours inside the same pinned segment
                    // (the up/down fallback targets; null at segment ends).
                    string? prevId = i > 0 && items[i - 1].Pinned == items[i].Pinned ? items[i - 1].Id : null;
                    string? nextId = i + 1 < items.Count && items[i + 1].Pinned == items[i].Pinned ? items[i + 1].Id : null;
                    cards.Add(AppCard(items[i], key, prevId, nextId));
                }
                body.Children.Add(AppsRows(cards));
                section.Children.Add(body);
                sectionBodies[collapseKey] = body;
                sectionChevrons[collapseKey] = chevron;
                sectionSubTexts[collapseKey] = subText;
                sectionSubBases[collapseKey] = subBase;
                sectionLabels[collapseKey] = labelText;
                sectionToggles[collapseKey] = collapseButton;
                groupsHost.Children.Add(section);
            }

            if (apps.Count == 0)
            {
                var emptyBody = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var gridBig = UiFactory.Icon(Glyphs.Grid, 28, Pal.Muted);
                gridBig.HorizontalAlignment = HorizontalAlignment.Center;
                emptyBody.Children.Add(gridBig);
                var emptyText = UiFactory.Text(
                    query.Length > 0
                        ? $"Nothing matches \u201C{_allAppsQuery}\u201D."
                        : "No apps yet. Use Add app above — or Install as app on any page — to turn a site into an app.",
                    13, Pal.Muted);
                emptyText.TextAlignment = TextAlignment.Center;
                emptyText.TextWrapping = TextWrapping.Wrap;
                emptyText.MaxWidth = 520;
                emptyBody.Children.Add(emptyText);
                groupsHost.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(12),
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(24, 32, 24, 32),
                    Margin = new Thickness(0, 24, 0, 0),
                    // Full content width (the page stretches) and a comfortable
                    // height, so the empty state never looks like a tiny box.
                    MinHeight = 280,
                    Child = emptyBody,
                });
            }
            Localizer.Apply(groupsHost);
        }

        byAccountBtn.Click += (_, _) => { _allAppsGroupBy = "account"; Rebuild(); };
        byServiceBtn.Click += (_, _) => { _allAppsGroupBy = "service"; Rebuild(); };
        searchBox.TextChanged += (_, _) => { _allAppsQuery = searchBox.Text; Rebuild(); };

        Rebuild();
        return PageShell(PageScroll(root, 1360, new Thickness(32, 24, 32, 24)));
    }

    // Uninstall one installed app completely: close its window, delete
    // its Windows shortcut + generated icon, forget its saved window
    // bounds and remove the vault row. Used by the Apps-page card
    // (remove button and right-click menu), the Chrome menu and the
    // Settings "Installed apps" list — the latter two are the only
    // uninstall paths for shortcut-only apps (ShowInApps == false),
    // which intentionally have no card anywhere.
    private void UninstallApp(AppEntry app)
    {
        if (_appWindows.TryGetValue(app.Id, out var appWin))
        {
            try { appWin.Close(); } catch { }
        }
        AppShortcut.Delete(app);
        ForgetAppWindowState(app.Id);
        _store.Data.Apps.Remove(app);
        _store.Save();
        RefreshToolbar();
        RefreshAppsPanelContent();
        if (ActiveTab is { InternalKind: "apps" or "settings" or "home" or "bookmarks" })
            RefreshContentVisibility();
    }

    // Uninstall dialog outcome: cancel; remove only the Windows
    // shortcut (the app stays on the in-browser Apps page); or remove
    // the app everywhere (shortcut + Apps page row), the default when
    // the dialog's checkbox stays checked.
    private enum UninstallChoice { Cancel, KeepInList, RemoveEverywhere }

    private void ApplyUninstallChoice(AppEntry app, UninstallChoice choice)
    {
        if (choice == UninstallChoice.RemoveEverywhere) UninstallApp(app);
        else if (choice == UninstallChoice.KeepInList) RemoveShortcutKeepInList(app);
    }

    // "Uninstall" without the Apps-page removal (dialog checkbox
    // unchecked): close the app window and delete its Windows
    // shortcuts only — the vault row stays, so the app remains on
    // (or, for shortcut-only installs, returns to) the Apps page.
    private void RemoveShortcutKeepInList(AppEntry app)
    {
        if (_appWindows.TryGetValue(app.Id, out var appWin))
        {
            try { appWin.Close(); } catch { }
        }
        var name = string.IsNullOrWhiteSpace(app.Name) ? ServiceCatalog.HostOf(app.Url) : app.Name;
        AppShortcut.DeleteNamed(name);
        if (!app.ShowInApps)
        {
            app.ShowInApps = true;
            _store.Save();
        }
        RefreshToolbar();
        RefreshAppsPanelContent();
        if (ActiveTab is { InternalKind: "apps" or "settings" or "home" or "bookmarks" })
            RefreshContentVisibility();
    }

    private async Task<UninstallChoice> ConfirmUninstallAsync(AppEntry app, XamlRoot? xamlRoot = null)
    {
        var name = string.IsNullOrWhiteSpace(app.Name) ? ServiceCatalog.HostOf(app.Url) : app.Name;
        var removeFromList = new CheckBox
        {
            Content = Localizer.T("Remove this app from the in-app Apps page too"),
            IsChecked = true,
        };
        AutomationProperties.SetName(removeFromList, "UninstallRemoveFromAppsList");
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = Localizer.T("This removes the app's Windows shortcut and icon. The site itself and your sign-in for this account are not deleted."),
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(removeFromList);
        var dialog = new ContentDialog
        {
            Title = Localizer.F("Uninstall {0}?", name),
            Content = body,
            PrimaryButtonText = Localizer.T("Uninstall"),
            CloseButtonText = Localizer.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot ?? RootGrid.XamlRoot,
            // Pin the template to the live palette (Pal): a standalone
            // app window may still carry the theme it was created with.
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return UninstallChoice.Cancel;
        return removeFromList.IsChecked == true
            ? UninstallChoice.RemoveEverywhere
            : UninstallChoice.KeepInList;
    }

    // Re-fetch an installed app's icon from its site (Settings list and
    // the card menu): replaces the stored favicon, regenerates the
    // multi-size .ico and rewrites the shortcut so Explorer picks the
    // new icon. This repairs installs whose icon was fetched wrongly
    // (e.g. a generic service placeholder) without reinstalling.
    private async Task<bool> RefreshAppIconAsync(AppEntry app)
    {
        try
        {
            var best = await SiteFaviconFetcher.FetchBestAsync(app.Url);
            if (best is null) return false;
            var png = await AppShortcut.NormalizePngAsync(best);
            if (png is not null)
            {
                app.FaviconBase64 = Convert.ToBase64String(png);
            }
            else if (best.Length > 8 && best[0] == 0x89 && best[1] == 0x50)
            {
                app.FaviconBase64 = Convert.ToBase64String(best);
            }
            else
            {
                return false;
            }
            _store.Save();
            await AppShortcut.EnsureIconAsync(app);
            if (AppShortcut.Exists(app))
                await AppShortcut.TryCreateAsync(app);
            if (_appWindows.TryGetValue(app.Id, out var win))
            {
                try
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
                    var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                        Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
                    var iconPath = ResolveAppIconPath(app);
                    if (System.IO.File.Exists(iconPath)) appWin.SetIcon(iconPath);
                }
                catch { }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Rename an installed app (name + URL) from its card on the apps
    // page: a small transient form like OpenAddApp, prefilled with the
    // app's current values. Service, pin state and favicon are kept.
    private void OpenRenameApp(AppEntry app)
    {
        var nameBox = new AppTextBox { PlaceholderText = "e.g. client-x backend", Text = app.Name ?? "" };
        var urlBox = new AppTextBox { PlaceholderText = "https://…", Text = app.Url ?? "" };

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader("Rename app", app.Name ?? "", CloseOverlay));
        root.Children.Add(UiFactory.Field(Pal, "Project name", nameBox));
        root.Children.Add(UiFactory.Field(Pal, "URL", urlBox));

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
            string oldName = app.Name ?? "";
            app.Name = newName;
            string rawUrl = urlBox.Text.Trim();
            if (rawUrl.Length > 0)
            {
                string url = ServiceCatalog.NormalizeAddress(rawUrl, _store.Data.Settings.SearchEngine);
                if (ServiceCatalog.IsNavigableScheme(url)) app.Url = url;
            }
            _store.Save();
            // Keep a Windows shortcut in step with the rename (the link
            // itself points at --app=<id>, so only its name/icon refresh).
            if (AppShortcut.ExistsNamed(oldName))
            {
                AppShortcut.DeleteNamed(oldName);
                AppShortcut.TryCreate(app, out _);
            }
            CloseOverlay();
            RefreshAppsPanelContent();
            RefreshSocialPanelContent();
            RefreshAiPanelContent();
            RefreshBackendPanelContent();
            RefreshDeveloperPanelContent();
            RefreshDesignPanelContent();
            RefreshJobsPanelContent();
            if (ActiveTab is { InternalKind: "apps" or "social" or "ai" or "backend" or "developer" or "design" or "jobs" }) RefreshContentVisibility();
        };
        buttons.Children.Add(saveBtn);
        root.Children.Add(buttons);

        OpenOverlay("app-rename", OverlayCard(root, OverlayWidth(448)));
        nameBox.Focus(FocusState.Programmatic);
    }

    // One-time foreground focus for a freshly opened / reactivated app
    // window. Window.Activate() alone is not enough here: launches
    // happen on PointerPressed, and the still in-flight press then
    // completes on the main window (the panel closes right after),
    // which steals activation back and leaves the new window behind
    // the main one. So this merges the current thread's input queue
    // with the foreground thread's (the classic way past Windows'
    // foreground lock), briefly pulses the window topmost then drops
    // it straight back (top of the normal band — never left
    // always-on-top, so clicking the main window still brings it in
    // front), and sets it foreground. A second pass runs shortly
    // after (DelayedRefocusAsync) because the launching press /
    // instance activation completes after the launch handler returns
    // and can steal activation back to the main window.
    // Callers schedule it on the DispatcherQueue (QueueAppWindowFocus)
    // so it runs after the launching press has finished.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;

    private static void FocusAppWindow(Window win)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            if (hwnd == IntPtr.Zero) return;
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            var presenter = appWin.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
            try
            {
                if (presenter?.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                    presenter.Restore();
                else
                    appWin.Show();
            }
            catch { }

            uint current = GetCurrentThreadId();
            uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            bool attached = false;
            try
            {
                if (fgThread != 0 && fgThread != current)
                    attached = AttachThreadInput(current, fgThread, true);
                // Brief topmost pulse: lands the app window above the
                // main window in z-order even when Windows' foreground
                // lock rejects SetForegroundWindow (e.g. a
                // single-instance --app launch while the browser is
                // up). Dropping straight back to HWND_NOTOPMOST keeps
                // it at the top of the normal band — it does NOT stay
                // always-on-top.
                SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                SetWindowPos(hwnd, HwndNoTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
            }
            finally
            {
                if (attached) AttachThreadInput(current, fgThread, false);
            }
            win.Activate();
        }
        catch { }
    }

    private static void QueueAppWindowFocus(Window win)
    {
        try { win.DispatcherQueue?.TryEnqueue(() => FocusAppWindow(win)); }
        catch { }
        _ = DelayedRefocusAsync(win);
    }

    // Second one-time open pass, shortly after the launch settles:
    // the in-flight launching press (and, for --app/.wbpage launches
    // redirected to this running instance, the OS instance activation
    // of the main window) completes AFTER the launch handler returns
    // and can pull activation/z-order back to the main window, behind
    // which the new app window then stays. Re-running the focus once
    // ~150ms later wins that race. It only reclaims the foreground
    // from a window of this same process — if the user already
    // switched to another app, their foreground is left alone.
    private static async Task DelayedRefocusAsync(Window win)
    {
        try
        {
            await Task.Delay(150);
            win.DispatcherQueue?.TryEnqueue(() =>
            {
                _ = GetWindowThreadProcessId(GetForegroundWindow(), out uint fgProcess);
                if (fgProcess == (uint)Environment.ProcessId)
                    FocusAppWindow(win);
            });
        }
        catch { }
    }

    // Window icon resolution: each app window carries its OWN site
    // icon (Alt-Tab/thumbnail identity), resolved below. The main
    // window's taskbar button is protected separately by the explicit
    // process AUMID (BrowserUI.Main, set in App before any window):
    // grouped under that identity, the button keeps the exe
    // (browser.ico) icon even while an app window is open — the
    // per-window AUMID stamp (ApplyToWindow) is a no-op on builds
    // where the window property store is unavailable, so separate
    // taskbar buttons per app remain out of reach in-process.

    // Window/tray icon resolution: the site's generated .ico first
    // (installed apps), then the bundled brand icon for catalog
    // windows ("social:<key>" / "ai:<key>" / "design:<key>" /
    // "backend:<key>" / "jobs:<key>"), then the browser icon.
    private string ResolveAppIconPath(AppEntry app)
    {
        var generated = AppShortcut.EnsureIcon(app);
        if (!string.IsNullOrEmpty(generated)) return generated;

        string iconName = "browser.ico";
        var iconFolder = "SocialIcons";
        if (app.Id.StartsWith("social:", StringComparison.Ordinal))
        {
            iconName = app.Id["social:".Length..] + ".ico";
        }
        else if (app.Id.StartsWith("ai:", StringComparison.Ordinal))
        {
            iconName = app.Id["ai:".Length..] + ".ico";
            iconFolder = "AiIcons";
        }
        else if (app.Id.StartsWith("design:", StringComparison.Ordinal))
        {
            iconName = app.Id["design:".Length..] + ".ico";
            iconFolder = "DesignIcons";
        }
        else if (app.Id.StartsWith("backend:", StringComparison.Ordinal))
        {
            iconName = app.Id["backend:".Length..] + ".ico";
            iconFolder = "BackendIcons";
        }
        else if (app.Id.StartsWith("jobs:", StringComparison.Ordinal))
        {
            iconName = app.Id["jobs:".Length..] + ".ico";
            iconFolder = "JobIcons";
        }
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", iconFolder, iconName);
        return System.IO.File.Exists(path)
            ? path
            : System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "browser.ico");
    }

    // Tray-only resolution: the site's generated .ico first (the tray
    // icon and its right-click menu header are per-app surfaces that
    // do not share the main window's taskbar identity), then the
    // window resolution above.
    private string ResolveTrayIconPath(AppEntry app)
    {
        var generated = AppShortcut.EnsureIcon(app);
        return !string.IsNullOrEmpty(generated) ? generated : ResolveAppIconPath(app);
    }

    // One-shot background upgrade of the generated .ico to its
    // multi-size form (for the shortcut/tray and later launches).
    private static async Task UpgradeAppIconAsync(
        AppEntry app, Microsoft.UI.Windowing.AppWindow appWin)
    {
        try
        {
            await AppShortcut.EnsureIconAsync(app);
        }
        catch { }
    }

    /* ------------------------------------------------------------ launch as app
       Chrome-style app mode: the site in its own window headed by the
       brand-colored unified header of SocialAppHeader.cs (tile, Back /
       Forward / Reload, page title, icon-only "Open in tab", and the
       Windows caption buttons; no native title bar, tab strip or address
       bar). The WebView2 uses the
       same shared environment and the owning account's profile as the
       workspace tabs, so cookies/sign-ins are shared with the tab view
       of the same site, while popups navigate inside the app window
       instead of opening browser tabs. */

    // First-load skeleton for standalone (app/browser) windows: an
    // opaque placeholder (pulsing blocks/bars on the surface) shown
    // over the not-yet-loaded WebView2 from the moment the window is
    // activated, so the wait for the engine + first navigation reads
    // as loading instead of a blank surface. Hidden on the first
    // NavigationCompleted (success or failure — the page/error then
    // shows), on a cancelled navigation, and on engine-start failure.
    // Same pulse pattern as the chat panels' skeletons.
    private Grid BuildAppWindowSkeleton(out Storyboard storyboard)
    {
        Border Bar(double width, double height) => new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(height / 2),
            Background = Pal.Hover,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Border Block(double height) => new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(12),
            Background = Pal.Hover,
        };

        var content = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(20),
            VerticalAlignment = VerticalAlignment.Top,
        };
        content.Children.Add(Block(160));
        content.Children.Add(Bar(280, 18));
        content.Children.Add(Bar(300, 14));
        content.Children.Add(Bar(220, 14));
        var cards = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 8, 0, 0) };
        for (int i = 0; i < 3; i++)
        {
            cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var card = Block(110);
            Grid.SetColumn(card, i);
            cards.Children.Add(card);
        }
        content.Children.Add(cards);
        content.Children.Add(Bar(260, 14));
        content.Children.Add(Bar(190, 14));

        var pulse = new DoubleAnimation
        {
            From = 0.45,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(650)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Storyboard.SetTarget(pulse, content);
        Storyboard.SetTargetProperty(pulse, "Opacity");
        storyboard = new Storyboard();
        storyboard.Children.Add(pulse);

        var host = new Grid { Background = Pal.Surface };
        host.Children.Add(content);
        // Start the pulse once the host is in the visual tree. (Local
        // copy: an out parameter cannot be captured by a lambda.)
        var pulseStoryboard = storyboard;
        host.Loaded += (_, _) => { try { pulseStoryboard.Begin(); } catch { } };
        return host;
    }

    private static void HideAppWindowSkeleton(Grid? host, Storyboard? storyboard)
    {
        try { storyboard?.Stop(); } catch { }
        if (host is not null) host.Visibility = Visibility.Collapsed;
    }

    private void LaunchAppAsWindow(AppEntry app)
    {
        var account = _store.AccountById(app.AccountId);
        if (account is null || string.IsNullOrWhiteSpace(app.Url) || !ServiceCatalog.IsNavigableScheme(app.Url))
            return;

        if (_appWindows.TryGetValue(app.Id, out var existing))
        {
            try { QueueAppWindowFocus(existing); return; }
            catch { _appWindows.Remove(app.Id); }
        }

        // App-settings preference (installed apps only): with "Open as
        // window" off, launching the app opens it in a browser tab
        // instead of a standalone window.
        var vaultApp = _store.Data.Apps.FirstOrDefault(a => a.Id == app.Id);
        if (vaultApp is not null && !vaultApp.OpenAsWindow)
        {
            ShowMainWindow(runStartupScreen: true);
            OpenApp(vaultApp.Id);
            return;
        }

        string appName = string.IsNullOrWhiteSpace(app.Name) ? ServiceCatalog.HostOf(app.Url) : app.Name;
        var win = new Window { Title = appName };
        _appWindows[app.Id] = win;
        win.Closed += (_, _) =>
        {
            _appWindows.Remove(app.Id);
            ExitIfHeadlessWithoutAppWindows();
        };

        // Pin LTR explicitly: the app-window root flows RTL in Arabic,
        // and a WebView2 inheriting RightToLeft renders mirrored.
        var view = new WebView2 { FlowDirection = FlowDirection.LeftToRight };
        // Every app window gets the brand-colored unified header
        // (Controllers/SocialAppHeader.cs): social platforms by their
        // brand, installed apps by their service tile color and icon.
        var socialSite = SocialAppSiteFor(app) ?? AiAppSiteFor(app) ?? BackendAppSiteFor(app) ?? DeveloperAppSiteFor(app) ?? DesignAppSiteFor(app) ?? JobsAppSiteFor(app);
        var headerSite = socialSite ?? RegularAppHeaderSite(app);
        // Installed apps (a vault row exists) get the dedicated header:
        // no "Open in tab" — they are standalone apps, also launched from
        // their Windows shortcut. Transient panel/file entries keep it.
        var isInstalledApp = _store.Data.Apps.Any(a => a.Id == app.Id);
        // Gemini/ChatGPT panels inside this window (same profile, same
        // page-context flow as the main window's tab panels), so the
        // AI conversation is not lost when the app opens standalone.
        var aiPanel = new AppWindowAiPanel(this, view, account, appName);
        win.Closed += (_, _) => aiPanel.Dispose();
        var socialParts = BuildSocialAppHeader(win, app, headerSite, view,
            showOpenInTab: !isInstalledApp,
            onGeminiClick: () => aiPanel.ToggleGemini(),
            onChatGptClick: () => aiPanel.ToggleChatGpt());
        aiPanel.GeminiButton = socialParts.GeminiButton;
        aiPanel.ChatGptButton = socialParts.ChatGptButton;
        Button backBtn = socialParts.Back;
        Button fwdBtn = socialParts.Forward;
        TextBlock titleText = socialParts.Title;
        FrameworkElement barHost = socialParts.Header;

        var root = new Grid
        {
            Background = Pal.Surface,
            // Same whole-window direction as the main shell (RTL in Arabic):
            // the brand header's back/forward and caption buttons mirror.
            FlowDirection = Localizer.ShellFlowDirection,
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(barHost);
        // Skeleton over the view cell until the first navigation
        // completes (see BuildAppWindowSkeleton).
        var viewCell = new Grid();
        Grid.SetRow(viewCell, 1);
        viewCell.Children.Add(view);
        var skeleton = BuildAppWindowSkeleton(out var skeletonStoryboard);
        viewCell.Children.Add(skeleton);
        root.Children.Add(viewCell);
        aiPanel.Attach(root);
        win.Content = root;

        // First-open size for 13" / 15.6" laptop screens; afterwards each
        // window reopens at its saved bounds (AppWindowState.cs).
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            if (AppWindowStates.TryGetValue(app.Id, out var saved))
            {
                // Reopen where this window was last left: its saved
                // Normal bounds, clamped to the current display
                // (300px floor, work-area ceiling, pulled back inside
                // the visible area — see AppWindowState.cs).
                appWin.MoveAndResize(ClampAppWindowRect(new Windows.Graphics.RectInt32(saved.X, saved.Y, saved.Width, saved.Height)));
            }
            else if (socialSite is not null && AppWin.Size.Width > 0 && AppWin.Size.Height > 0)
            {
                // Social/AI/catalog windows open at ~90% of the main
                // window, centered over it (not exactly its size). They
                // are focused once on open (Activate below) so the new
                // window comes to the front, but stay normal windows —
                // never always-on-top. Reopening the same platform
                // reactivates this same window (stable "social:<key>" /
                // "ai:<key>" id above), keeping its WebView2 session.
                int newW = Math.Max(480, (int)(AppWin.Size.Width * 0.9));
                int newH = Math.Max(360, (int)(AppWin.Size.Height * 0.9));
                int x = AppWin.Position.X + (AppWin.Size.Width - newW) / 2;
                int y = AppWin.Position.Y + (AppWin.Size.Height - newH) / 2;
                appWin.MoveAndResize(new Windows.Graphics.RectInt32(x, y, newW, newH));
            }
            else
            {
                appWin.Resize(new Windows.Graphics.SizeInt32(1100, 750));
            }
            // Remember this window's Normal bounds from now on (saved
            // on move/resize debounce, on leaving Normal, and on close).
            WireAppWindowState(win, appWin, app.Id);
            var iconPath = ResolveAppIconPath(app);
            if (System.IO.File.Exists(iconPath)) appWin.SetIcon(iconPath);
            // Own taskbar identity (before Activate): without it this
            // window groups under the main Browser UI button and can
            // lend it this app's icon (e.g. Google's "G").
            AppUserModelId.ApplyToWindow(hwnd, AppUserModelId.ForApp(app.Id));
            // Upgrade the icon file to the multi-size build in the
            // background (first launch of a pre-wizard app) for the
            // shortcut/tray; the window icon already carries the
            // resolved app icon stamped above.
            _ = UpgradeAppIconAsync(app, appWin);
        }
        catch { }

        win.Activate();
        // All app windows: drop the native title bar, the brand header
        // (already the top row) carries the caption buttons and dragging.
        // The window is focused on open so it comes to the front as the
        // first window; re-activate after the wiring. It stays a normal
        // window (never always-on-top).
        WireSocialAppTitleBar(win, root, socialParts);
        try { win.Activate(); } catch { }
        // The launching press is still in flight (PointerPressed on the
        // panel card) and completes on the main window after this
        // returns, which would steal the activation back — so the real
        // foreground focus is queued to run after that press finishes.
        QueueAppWindowFocus(win);
        _ = InitAppWindowAsync(app, account, view, backBtn, fwdBtn, titleText, win,
            socialParts.RetintFromIconAsync, skeleton, skeletonStoryboard);
    }

    private async Task InitAppWindowAsync(AppEntry app, Account account, WebView2 view,
        Button backBtn, Button fwdBtn, TextBlock titleText, Window win,
        Func<Task>? retintFromIconAsync = null, Grid? skeleton = null,
        Storyboard? skeletonStoryboard = null)
    {
        try
        {
            var env = await GetEnvironmentAsync();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = account.WebViewProfileName;
            await view.EnsureCoreWebView2Async(env, options);
            var core = view.CoreWebView2!;
            try { core.Settings.IsReputationCheckingRequired = true; } catch { }
            await _store.ReconcileExtensionsOnceAsync(core, account.WebViewProfileName);
            await GoogleRailGuard.AttachAsync(core, _store.Data.Settings.HideGoogleRail);
            await PasskeyGuard.AttachAsync(core);
            await AttachWKeepassAsync(account.Id, core, view);

            view.NavigationStarting += (sender, e) =>
            {
                if (!ServiceCatalog.IsNavigableScheme(e.Uri))
                {
                    e.Cancel = true;
                    HideAppWindowSkeleton(skeleton, skeletonStoryboard);
                    return;
                }
                if (_store.IsBlockedUrl(e.Uri) && !_blockedUrlOverrides.Contains(e.Uri))
                {
                    e.Cancel = true;
                    HideAppWindowSkeleton(skeleton, skeletonStoryboard);
                    _ = WarnBlockedNavigationAsync(view, e.Uri);
                }
            };
            view.NavigationCompleted += (_, _) =>
            {
                // First load (success or failure) replaces the skeleton.
                HideAppWindowSkeleton(skeleton, skeletonStoryboard);
                backBtn.IsEnabled = core.CanGoBack;
                fwdBtn.IsEnabled = core.CanGoForward;
            };
            core.DocumentTitleChanged += (_, _) =>
            {
                // The header center shows the account identity; page
                // titles go to the window title only.
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                {
                    try { win.Title = core.DocumentTitle; } catch { }
                }
            };
            // Popups stay inside the app window (it has no tab strip),
            // unless the app-settings "Opening supported links"
            // preference sends them to a browser tab instead.
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (!ServiceCatalog.IsNavigableScheme(e.Uri)) return;
                bool linksInApp = _store.Data.Apps.FirstOrDefault(a => a.Id == app.Id)?.OpenLinksInApp ?? true;
                if (linksInApp) core.Navigate(e.Uri);
                else OpenTabInProfile(account.Id, e.Uri);
            };
            // A permission remembered in a normal tab carries over; app
            // mode has no prompt chrome, so anything else is denied.
            core.PermissionRequested += (_, e) =>
            {
                var origin = e.Uri;
                try { origin = new Uri(e.Uri).GetLeftPart(UriPartial.Authority); } catch { }
                var key = $"{account.WebViewProfileName}|{origin}|{e.PermissionKind}";
                e.State = _store.Data.Settings.Permissions.TryGetValue(key, out var saved) && saved == "allow"
                    ? CoreWebView2PermissionState.Allow
                    : CoreWebView2PermissionState.Deny;
            };
            core.FaviconChanged += async (_, _) =>
            {
                await CaptureAppFaviconAsync(app, core);
                // A favicon first captured during this session also
                // tints the header now (it was built before it existed).
                if (retintFromIconAsync is not null) await retintFromIconAsync();
            };
            // Downloads from app windows go through the same tracking
            // (engine handoff with this window's cookies) as tab downloads.
            core.DownloadStarting += (_, e) => RegisterDownload(null, core, e);

            core.Navigate(app.Url);
        }
        catch
        {
            HideAppWindowSkeleton(skeleton, skeletonStoryboard);
            titleText.Text = "Could not start browser engine";
        }
    }

    /* ------------------------------------------- standalone browser windows
       Chrome-menu tiles: "New window" opens a fresh browser window on
       the configured start page with the active account's profile (so
       sign-ins carry over); "Incognito" opens the same window backed
       by an in-private WebView2 profile (<profile>_incognito), whose
       cookies and cache live only in memory for the window's
       lifetime, with extensions, WKeepass autofill/capture and saved
       site permissions not applied. Neither window is a stored app:
       every click gets its own window (tracked in _appWindows under a
       transient key, removed on close) at ~90% of the main window,
       cascaded, with no saved-bounds row. */

    private void LaunchStandaloneBrowserWindow(Account account, bool incognito)
    {
        string startUrl = ServiceCatalog.SearchHomeUrlFor(_store.Data.Settings.SearchEngine);
        if (!ServiceCatalog.IsNavigableScheme(startUrl)) return;

        var entry = new AppEntry
        {
            Id = (incognito ? "incognito-window:" : "browser-window:") + Guid.NewGuid().ToString("N"),
            AccountId = account.Id,
            Service = "other",
            Name = incognito ? "Incognito" : "New window",
            Url = startUrl,
        };

        var win = new Window { Title = entry.Name };
        _appWindows[entry.Id] = win;
        win.Closed += (_, _) =>
        {
            _appWindows.Remove(entry.Id);
            ExitIfHeadlessWithoutAppWindows();
        };

        var view = new WebView2 { FlowDirection = FlowDirection.LeftToRight };
        // Same in-window Gemini/ChatGPT panels as app windows, except
        // incognito: no buttons there (a private page's context must
        // never enter the signed-in AI profile).
        AppWindowAiPanel? aiPanel = incognito
            ? null
            : new AppWindowAiPanel(this, view, account, entry.Name);
        if (aiPanel is not null)
            win.Closed += (_, _) => aiPanel.Dispose();
        var parts = BuildSocialAppHeader(win, entry, RegularAppHeaderSite(entry), view,
            showAiButtons: !incognito,
            onGeminiClick: aiPanel is null ? null : () => aiPanel.ToggleGemini(),
            onChatGptClick: aiPanel is null ? null : () => aiPanel.ToggleChatGpt());
        if (aiPanel is not null)
        {
            aiPanel.GeminiButton = parts.GeminiButton;
            aiPanel.ChatGptButton = parts.ChatGptButton;
        }
        if (incognito)
        {
            // No "open in a normal tab" from a private window: it would
            // move the page (and its URL) into the regular profile.
            foreach (var btn in parts.PassthroughButtons)
            {
                if (AutomationProperties.GetName(btn) == $"Open {entry.Name} in a browser tab")
                    btn.Visibility = Visibility.Collapsed;
            }
        }

        var root = new Grid
        {
            Background = Pal.Surface,
            FlowDirection = Localizer.ShellFlowDirection,
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(parts.Header);
        // Skeleton over the view cell until the first navigation
        // completes (see BuildAppWindowSkeleton).
        var viewCell = new Grid();
        Grid.SetRow(viewCell, 1);
        viewCell.Children.Add(view);
        var skeleton = BuildAppWindowSkeleton(out var skeletonStoryboard);
        viewCell.Children.Add(skeleton);
        root.Children.Add(viewCell);
        aiPanel?.Attach(root);
        win.Content = root;

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            int cascade = (_appWindows.Count % 6) * 32;
            if (AppWin.Size.Width > 0 && AppWin.Size.Height > 0)
            {
                int newW = Math.Max(480, (int)(AppWin.Size.Width * 0.9));
                int newH = Math.Max(360, (int)(AppWin.Size.Height * 0.9));
                int x = AppWin.Position.X + cascade;
                int y = AppWin.Position.Y + cascade;
                appWin.MoveAndResize(ClampAppWindowRect(new Windows.Graphics.RectInt32(x, y, newW, newH)));
            }
            else
            {
                appWin.Resize(new Windows.Graphics.SizeInt32(1100, 750));
            }
            var iconPath = ResolveAppIconPath(entry);
            if (System.IO.File.Exists(iconPath)) appWin.SetIcon(iconPath);
            // Own taskbar identity per standalone window (see
            // LaunchAppAsWindow) so it never groups under the main
            // Browser UI button.
            AppUserModelId.ApplyToWindow(hwnd, AppUserModelId.ForApp(entry.Id));
        }
        catch { }

        win.Activate();
        WireSocialAppTitleBar(win, root, parts);
        try { win.Activate(); } catch { }
        QueueAppWindowFocus(win);
        _ = InitStandaloneBrowserWindowAsync(entry, account, incognito, view,
            parts.Back, parts.Forward, parts.Title, win, skeleton, skeletonStoryboard);
    }

    private async Task InitStandaloneBrowserWindowAsync(AppEntry entry, Account account, bool incognito,
        WebView2 view, Button backBtn, Button fwdBtn, TextBlock titleText, Window win,
        Grid? skeleton = null, Storyboard? skeletonStoryboard = null)
    {
        try
        {
            var env = await GetEnvironmentAsync();
            var options = env.CreateCoreWebView2ControllerOptions();
            if (incognito)
            {
                options.IsInPrivateModeEnabled = true;
                options.ProfileName = account.WebViewProfileName + "_incognito";
            }
            else
            {
                options.ProfileName = account.WebViewProfileName;
            }
            await view.EnsureCoreWebView2Async(env, options);
            var core = view.CoreWebView2!;
            try { core.Settings.IsReputationCheckingRequired = true; } catch { }
            if (!incognito)
            {
                await _store.ReconcileExtensionsOnceAsync(core, account.WebViewProfileName);
                await AttachWKeepassAsync(account.Id, core, view);
            }
            await GoogleRailGuard.AttachAsync(core, _store.Data.Settings.HideGoogleRail);
            await PasskeyGuard.AttachAsync(core);

            view.NavigationStarting += (sender, e) =>
            {
                if (!ServiceCatalog.IsNavigableScheme(e.Uri))
                {
                    e.Cancel = true;
                    HideAppWindowSkeleton(skeleton, skeletonStoryboard);
                    return;
                }
                if (_store.IsBlockedUrl(e.Uri) && !_blockedUrlOverrides.Contains(e.Uri))
                {
                    e.Cancel = true;
                    HideAppWindowSkeleton(skeleton, skeletonStoryboard);
                    _ = WarnBlockedNavigationAsync(view, e.Uri);
                }
            };
            view.NavigationCompleted += (_, _) =>
            {
                // First load (success or failure) replaces the skeleton.
                HideAppWindowSkeleton(skeleton, skeletonStoryboard);
                backBtn.IsEnabled = core.CanGoBack;
                fwdBtn.IsEnabled = core.CanGoForward;
                // Keep the transient entry on the current page so the
                // header's "Open in tab" opens where the user ended up.
                if (ServiceCatalog.IsNavigableScheme(core.Source)) entry.Url = core.Source;
            };
            core.DocumentTitleChanged += (_, _) =>
            {
                // The header center shows the account identity; page
                // titles go to the window title only.
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                {
                    try { win.Title = core.DocumentTitle; } catch { }
                }
            };
            // Popups stay inside this window (it has no tab strip), so
            // an incognito popup never leaks into a normal profile.
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (ServiceCatalog.IsNavigableScheme(e.Uri)) core.Navigate(e.Uri);
            };
            core.PermissionRequested += (_, e) =>
            {
                if (incognito)
                {
                    e.State = CoreWebView2PermissionState.Deny;
                    return;
                }
                var origin = e.Uri;
                try { origin = new Uri(e.Uri).GetLeftPart(UriPartial.Authority); } catch { }
                var key = $"{account.WebViewProfileName}|{origin}|{e.PermissionKind}";
                e.State = _store.Data.Settings.Permissions.TryGetValue(key, out var saved) && saved == "allow"
                    ? CoreWebView2PermissionState.Allow
                    : CoreWebView2PermissionState.Deny;
            };
            core.DownloadStarting += (_, e) => RegisterDownload(null, core, e);

            core.Navigate(entry.Url);
        }
        catch
        {
            HideAppWindowSkeleton(skeleton, skeletonStoryboard);
            titleText.Text = "Could not start browser engine";
        }
    }

    // Largest side (px) of a stored favicon, for the no-downgrade guard
    // below: a high-resolution icon fetched at install time (256px) must
    // never be overwritten by the tab's tiny 16px favicon on first launch.
    private static int FaviconMaxDimension(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return 0;
        try { return FaviconMaxDimension(Convert.FromBase64String(base64)); }
        catch (FormatException) { return 0; }
    }

    private static int FaviconMaxDimension(byte[] bytes)
    {
        if (bytes.Length >= 24 && bytes[0] == 0x89 && bytes[1] == 0x50)
        {
            int w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            int h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            return Math.Max(w, h);
        }
        if (bytes.Length >= 6 && bytes[0] == 0x00 && bytes[1] == 0x01)
        {
            int count = bytes[4] | (bytes[5] << 8);
            var max = 0;
            for (var i = 0; i < count; i++)
            {
                int at = 6 + i * 16;
                if (at >= bytes.Length) break;
                max = Math.Max(max, bytes[at] == 0 ? 256 : bytes[at]);
            }
            return max;
        }
        return 0;
    }

    // Same decorative favicon backfill as the tab path (CaptureFaviconAsync):
    // a site first launched as an app still gets its icon on the card.
    private async Task CaptureAppFaviconAsync(AppEntry app, CoreWebView2 core)
    {
        try
        {
            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream is null || stream.Size == 0) return;
            using var ms = new MemoryStream();
            using (var pngStream = stream.AsStream())
                await pngStream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (FaviconMaxDimension(app.FaviconBase64) >= FaviconMaxDimension(bytes)) return;
            app.FaviconBase64 = Convert.ToBase64String(bytes);
            _store.Save();
            // A better icon also refreshes the generated .ico used by the
            // shortcut / taskbar / tray on the next launch.
            _ = AppShortcut.EnsureIconAsync(app);
        }
        catch
        {
            // Favicon is decorative; failures are ignored.
        }
    }
}
