using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using Windows.System;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private string? _overlayKind;
    // True while the install wizard's step 2 is running: the overlay
    // cannot be dismissed mid-install (NSIS-style), only finished.
    private bool _installWizardRunning;
    private TextBox? _downloadsSearchBox;
    private StackPanel? _downloadsPopoverList;
    private readonly Dictionary<string, Button> _downloadsFilterChips = new();
    private string _downloadsPopoverQuery = "";
    private string _downloadsPopoverFilter = "all";
    private string _allAppsQuery = "";
    private string _allAppsGroupBy = "account";
    private string _paletteQuery = "";
    private readonly List<Action> _paletteActions = new();
    private TaskCompletionSource<(bool Allow, bool Remember)>? _permissionTcs;

    // Live add/edit-account dialog parts (like the switcher): kept so
    // CloseOverlay can persist the final size/position however it closed.
    private Grid? _accountFormFrame;
    private Border? _accountFormCard;

    private const double AccountFormMinDimension = 200;

    private bool IsAccountFormOverlay => _overlayKind is "account-new" or "account-edit";

    // Persist the account dialog's size + drag offset (DIP) to global.db
    // meta, unless either dimension is under the absurdly-small guard.
    private void SaveAccountFormBoundsNow()
    {
        if (_accountFormFrame is null || _accountFormCard is null) return;
        double w = _accountFormCard.Width > 0 ? _accountFormCard.Width : _accountFormFrame.ActualWidth;
        double h = _accountFormCard.Height > 0 ? _accountFormCard.Height : _accountFormFrame.ActualHeight;
        var t = _accountFormFrame.RenderTransform as TranslateTransform;
        double ox = t?.X ?? 0;
        double oy = t?.Y ?? 0;
        if (!double.IsFinite(w) || !double.IsFinite(h) || !double.IsFinite(ox) || !double.IsFinite(oy)) return;
        if (w < AccountFormMinDimension || h < AccountFormMinDimension) return;
        _store.AccountFormBounds = (w, h, ox, oy);
        _store.Save();
    }

    /* --------------------------------------------------------------- overlay plumbing */

    private void OpenOverlay(string kind, FrameworkElement card)
    {
        CloseChromeMenu();
        CloseDownloadsPopover();
        CloseTranslatePopover();
        _overlayKind = kind;
        OverlayCardBorder.Child = card;
        OverlayHost.Visibility = Visibility.Visible;
        Localizer.Apply(card);
    }

    private void CloseOverlay()
    {
        if (_overlayKind == "permission") return; // must be answered explicitly
        if (_installWizardRunning) return; // install in progress: finish or fail first
        if (_overlayKind == "switcher") SaveSwitcherBoundsNow();
        if (IsAccountFormOverlay) SaveAccountFormBoundsNow();
        OverlayHost.Visibility = Visibility.Collapsed;
        OverlayCardBorder.Child = null;
        _overlayKind = null;
    }

    // The add/edit-account dialog is a proper dialog: tapping the dimmed
    // backdrop must not dismiss it (only Close/Cancel buttons do). Every
    // other overlay keeps the tap-outside-to-close behavior.
    private void OverlayBackdrop_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsAccountFormOverlay) return;
        CloseOverlay();
    }

    private double OverlayWidth(double preferred)
    {
        var avail = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth - 48 : preferred;
        return Math.Min(preferred, Math.Max(280, avail));
    }

    private double OverlayMaxHeight(double fraction = 0.80)
    {
        var avail = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight * fraction : 560;
        return Math.Max(240, avail);
    }

    private Border OverlayCard(UIElement child, double width)
    {
        return new Border
        {
            Width = width,
            CornerRadius = new CornerRadius(16),
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Child = child,
        };
    }

    private Grid OverlayHeader(string title, string? subtitle, Action onClose, bool showClose = true)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var texts = new StackPanel { Spacing = 2 };
        texts.Children.Add(UiFactory.Text(title, 17, Pal.Ink, UiWeight.SemiBold));
        if (!string.IsNullOrEmpty(subtitle))
            texts.Children.Add(UiFactory.Text(subtitle, 12, Pal.Muted));
        Grid.SetColumn(texts, 0);
        grid.Children.Add(texts);
        if (showClose)
        {
            var closeBtn = UiFactory.IconButton(Pal, Glyphs.Close, "Close", 32, 16);
            closeBtn.Click += (_, _) => onClose();
            Grid.SetColumn(closeBtn, 1);
            grid.Children.Add(closeBtn);
        }
        return grid;
    }

    private Button OverlayRowButton(UIElement content, Action onClick)
    {
        UiFactory.DisableHitTest(content);
        var btn = new Button
        {
            Content = content,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Pal.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /* --------------------------------------------------------------- All apps panel */

    private void OpenAllApps()
    {
        // Everything is a page: inside a workspace All apps opens the
        // app://apps tab page. The overlay below remains only for the
        // standalone Home/Manage screens (no workspace shown; a locked
        // account id can still be stored as active there).
        if (_screen == "workspace" && ActiveAccount is not null)
        {
            OpenInternalPage("apps");
            return;
        }
        var root = new StackPanel { Spacing = 0 };
        var groupsHost = new StackPanel { Spacing = 0 };

        var header = new Grid { ColumnSpacing = 10, Padding = new Thickness(16, 12, 8, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var searchIcon = UiFactory.Icon(Glyphs.Search, 16, Pal.Muted);
        searchIcon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(searchIcon, 0);
        header.Children.Add(searchIcon);

        var searchBox = new AppTextBox
        {
            PlaceholderText = "Search apps, projects or accounts",
            Text = _allAppsQuery,
            Background = Pal.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Pal.Ink,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(searchBox, 1);
        header.Children.Add(searchBox);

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
        toggleRow.Children.Add(byAccountBtn);
        toggleRow.Children.Add(byServiceBtn);
        toggleHost.Child = toggleRow;
        Grid.SetColumn(toggleHost, 2);
        header.Children.Add(toggleHost);

        var closeBtn = UiFactory.IconButton(Pal, Glyphs.Close, "Close", 32, 16);
        closeBtn.Click += (_, _) => CloseOverlay();
        Grid.SetColumn(closeBtn, 3);
        header.Children.Add(closeBtn);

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
            foreach (var el in BuildAllAppsGroups()) groupsHost.Children.Add(el);
            if (groupsHost.Children.Count == 0)
            {
                var empty = UiFactory.Text($"Nothing matches \u201C{_allAppsQuery}\u201D.", 13, Pal.Muted);
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                empty.Margin = new Thickness(0, 32, 0, 32);
                groupsHost.Children.Add(empty);
            }
            Localizer.Apply(groupsHost);
        }
        byAccountBtn.Click += (_, _) => { _allAppsGroupBy = "account"; Rebuild(); };
        byServiceBtn.Click += (_, _) => { _allAppsGroupBy = "service"; Rebuild(); };
        searchBox.TextChanged += (_, _) => { _allAppsQuery = searchBox.Text; Rebuild(); };
        searchBox.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) CloseOverlay(); };

        var bottomBorder = new Border { BorderBrush = Pal.LineSoft, BorderThickness = new Thickness(0, 0, 0, 1) };
        var scroll = new ScrollViewer
        {
            Content = groupsHost,
            MaxHeight = OverlayMaxHeight(0.72),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(8),
        };
        root.Children.Add(header);
        root.Children.Add(bottomBorder);
        root.Children.Add(scroll);

        Rebuild();
        OpenOverlay("allapps", OverlayCard(root, OverlayWidth(768)));
        searchBox.Focus(FocusState.Programmatic);
    }

    private List<UIElement> BuildAllAppsGroups()
    {
        var result = new List<UIElement>();
        var accountById = _store.Data.Accounts.ToDictionary(a => a.Id);
        var q = _allAppsQuery.Trim().ToLowerInvariant();
        var apps = _store.Data.Apps.Where(app =>
        {
            if (!app.ShowInApps) return false;
            var acc = accountById.GetValueOrDefault(app.AccountId);
            return q.Length == 0 || $"{app.Name} {ServiceCatalog.Meta(app.Service).Label} {acc?.Name} {acc?.Email}"
                .ToLowerInvariant().Contains(q);
        }).OrderByDescending(a => a.Pinned).ToList(); // stable: stored (manual) order within pinned segments

        var groups = new Dictionary<string, List<AppEntry>>();
        foreach (var app in apps)
        {
            var key = _allAppsGroupBy == "account"
                ? accountById.GetValueOrDefault(app.AccountId)?.Name ?? "Unknown"
                : ServiceCatalog.Meta(app.Service).Label;
            if (!groups.TryGetValue(key, out var list)) { list = new List<AppEntry>(); groups[key] = list; }
            list.Add(app);
        }

        foreach (var (group, items) in groups)
        {
            var section = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 12) };
            var headRow = new Grid();
            headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var head = UiFactory.Text(group, 13, Pal.Muted, UiWeight.SemiBold);
            Grid.SetColumn(head, 0);
            headRow.Children.Add(head);
            if (_allAppsGroupBy == "account")
            {
                var acc = _store.Data.Accounts.FirstOrDefault(a => a.Name == group);
                if (acc is not null)
                {
                    var openAll = new Button
                    {
                        Content = new TextBlock { Text = "Open all apps", FontSize = 11, IsHitTestVisible = false },
                        FontSize = 11,
                        Foreground = Pal.Accent,
                        Background = Pal.Transparent,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(8, 2, 8, 2),
                        CornerRadius = new CornerRadius(10),
                    };
                    var accId = acc.Id;
                    openAll.Click += (_, _) =>
                    {
                        CloseOverlay();
                        EnterAccount(accId);
                        foreach (var app in _store.Data.Apps.Where(a => a.AccountId == accId && a.ShowInApps).ToList())
                            OpenApp(app.Id);
                    };
                    Grid.SetColumn(openAll, 1);
                    headRow.Children.Add(openAll);
                }
            }
            section.Children.Add(headRow);

            var grid = MediumCardsGrid();
            grid.Margin = new Thickness(0, 4, 0, 0);
            section.Children.Add(grid);

            foreach (var app in items)
            {
                var acc = accountById.GetValueOrDefault(app.AccountId);
                var meta = ServiceCatalog.Meta(app.Service);
                var capturedApp = app;

                var pinBtn = UiFactory.IconButton(Pal, capturedApp.Pinned ? Glyphs.StarFill : Glyphs.Star,
                    capturedApp.Pinned ? "Unpin" : "Pin to top", 32, 14);
                if (pinBtn.Content is MaterialIcon pinIcon)
                    pinIcon.Foreground = capturedApp.Pinned ? Pal.StarGold : Pal.Faint;
                pinBtn.HorizontalAlignment = HorizontalAlignment.Right;
                pinBtn.VerticalAlignment = VerticalAlignment.Top;
                pinBtn.Visibility = Visibility.Collapsed;
                pinBtn.Click += (_, _) =>
                {
                    capturedApp.Pinned = !capturedApp.Pinned;
                    _store.Save();
                    OpenAllApps();
                };

                var body = new StackPanel { Spacing = 4, Padding = new Thickness(12, 10, 12, 10), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var tile = UiFactory.ServiceTile(Pal, capturedApp, 44);
                tile.HorizontalAlignment = HorizontalAlignment.Center;
                body.Children.Add(tile);
                var nameText = UiFactory.Text(capturedApp.Name, 14, Pal.Ink, UiWeight.SemiBold, trim: true);
                nameText.HorizontalAlignment = HorizontalAlignment.Center;
                nameText.TextAlignment = TextAlignment.Center;
                body.Children.Add(nameText);
                var subText = UiFactory.Text(
                    _allAppsGroupBy == "account" ? meta.Label : acc?.Email ?? "", 11, Pal.Muted, trim: true);
                subText.HorizontalAlignment = HorizontalAlignment.Center;
                subText.TextAlignment = TextAlignment.Center;
                body.Children.Add(subText);
                if (acc is not null)
                {
                    var dot = new Border
                    {
                        Width = 10,
                        Height = 10,
                        CornerRadius = new CornerRadius(5),
                        Background = Pal.Brush(acc.Color),
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    ToolTipService.SetToolTip(dot, acc.Name);
                    body.Children.Add(dot);
                }
                UiFactory.DisableHitTest(body);

                var cardGrid = new Grid();
                cardGrid.Children.Add(body);
                cardGrid.Children.Add(pinBtn);

                var card = MediumCardShell(cardGrid);
                // Pin appears only on hover (the "..." corner pattern).
                AttachCardHover(card,
                    () => pinBtn.Visibility = Visibility.Visible,
                    () => pinBtn.Visibility = Visibility.Collapsed);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, capturedApp.Name);
                ToolTipService.SetToolTip(card, capturedApp.Name);

                // Right-click menu: open as app / in a tab, rename,
                // uninstall — the same actions as the apps page card.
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
                    CloseOverlay();
                    LaunchAppAsWindow(capturedApp);
                }));
                cardFlyout.Items.Add(FlyoutItem(Localizer.T("Open in tab"), () =>
                {
                    CloseOverlay();
                    OpenApp(capturedApp.Id);
                }));
                cardFlyout.Items.Add(new MenuFlyoutSeparator());
                cardFlyout.Items.Add(FlyoutItem(Localizer.T("Rename app"),
                    () => OpenRenameApp(capturedApp)));
                cardFlyout.Items.Add(FlyoutItem(Localizer.T("Uninstall app"), async () =>
                {
                    var choice = await ConfirmUninstallAsync(capturedApp);
                    ApplyUninstallChoice(capturedApp, choice);
                    if (choice != UninstallChoice.Cancel) OpenAllApps();
                }, danger: true));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cardFlyout, $"More actions for {capturedApp.Name}");
                card.ContextFlyout = cardFlyout;

                card.PointerPressed += (_, e) =>
                {
                    if (IsFromButton(e.OriginalSource)) return;
                    // Right-press belongs to the context flyout, not launch.
                    if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
                    CloseOverlay();
                    OpenApp(capturedApp.Id);
                };
                grid.Children.Add(card);
            }
            result.Add(section);
        }
        return result;
    }

    /* --------------------------------------------------------------- Downloads panel */

    private void OpenDownloads()
    {
        // Everything is a page, and the engine's page is the only
        // downloads surface: there is no fallback panel any more.
        if (_screen == "workspace" && ActiveAccount is not null)
            OpenInternalPage("downloads");
    }

    private static void OpenDownloadedFile(DownloadRecord rec)
    {
        try { Process.Start(new ProcessStartInfo(rec.ResultFilePath) { UseShellExecute = true }); }
        catch { }
    }

    private static void OpenDownloadFolder(DownloadRecord rec)
    {
        try { Process.Start("explorer.exe", $"/select,\"{rec.ResultFilePath}\""); }
        catch { }
    }

    private void OpenDownloadsFolder()
    {
        try { Process.Start("explorer.exe", $"\"{DownloadsFolderPath()}\""); }
        catch { }
    }

    /* --------------------------------------------------------------- Downloads popover */

    // Chrome-style downloads bubble anchored under the toolbar download
    // button (DownloadsPopoverHost in MainWindow.xaml): search box, filter
    // chips with counts, and one row per download with a ⋯ menu (open file,
    // show in folder, cancel, delete). Content is built by code here.
    private void DownloadsPopoverBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseDownloadsPopover();

    private void ToggleDownloadsPopover()
    {
        if (DownloadsPopoverHost.Visibility == Visibility.Visible) CloseDownloadsPopover();
        else OpenDownloadsPopover();
    }

    private void OpenDownloadsPopover()
    {
        CloseChromeMenu();
        CloseTranslatePopover();
        DownloadsPopoverContent.Children.Clear();
        _downloadsFilterChips.Clear();
        DownloadsPopoverCard.Width = Math.Min(400, Math.Max(320, (RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 400) - 16));

        var root = new StackPanel { Spacing = 10 };
        var searchBox = new AppTextBox
        {
            PlaceholderText = "Search downloads",
            Text = _downloadsPopoverQuery,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderBrush = Pal.Line,
            Background = Pal.Omnibox,
            Foreground = Pal.Ink,
        };
        AutomationProperties.SetName(searchBox, "Search downloads");
        _downloadsSearchBox = searchBox;
        searchBox.TextChanged += (_, _) =>
        {
            _downloadsPopoverQuery = searchBox.Text ?? "";
            RefreshDownloadsPopoverRows();
        };
        root.Children.Add(searchBox);

        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (string key in new[] { "all", "running", "done", "failed" })
        {
            var chip = DownloadsFilterChip(key);
            _downloadsFilterChips[key] = chip;
            chips.Children.Add(chip);
        }
        root.Children.Add(chips);

        _downloadsPopoverList = new StackPanel { Spacing = 2 };
        // Only the first 8 matching rows are built (see
        // RefreshDownloadsPopoverRows); cap the list height so the search
        // box, chips and the footer button below stay on screen even in a
        // short window on the 13"/15.6" targets.
        double listMaxHeight = Math.Min(OverlayMaxHeight(0.62),
            Math.Max(160, (RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720) - 200));
        root.Children.Add(new ScrollViewer
        {
            Content = _downloadsPopoverList,
            MaxHeight = listMaxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });

        // Footer (outside the scroll area, always visible): opens the
        // full Downloads page tab (app://downloads), whose cards carry
        // Open file / Show in folder for every finished download.
        var openPageBtn = UiFactory.PillButton(Pal, "Open Downloads page", false, 36);
        openPageBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(openPageBtn, "Open Downloads page");
        ToolTipService.SetToolTip(openPageBtn, "Open Downloads page");
        openPageBtn.Click += (_, _) =>
        {
            CloseDownloadsPopover();
            OpenDownloads();
        };
        root.Children.Add(openPageBtn);
        DownloadsPopoverContent.Children.Add(root);

        DownloadsPopoverBackdrop.Visibility = Visibility.Visible;
        DownloadsPopoverHost.Visibility = Visibility.Visible;
        RefreshDownloadsPopover();
        _downloadsSearchBox?.Focus(FocusState.Programmatic);
    }

    private void CloseDownloadsPopover()
    {
        DownloadsPopoverHost.Visibility = Visibility.Collapsed;
        DownloadsPopoverBackdrop.Visibility = Visibility.Collapsed;
        DownloadsPopoverContent.Children.Clear();
        _downloadsPopoverList = null;
        _downloadsSearchBox = null;
        _downloadsFilterChips.Clear();
    }

    private void RefreshDownloadsPopover()
    {
        if (_downloadsPopoverList is null || DownloadsPopoverHost.Visibility != Visibility.Visible) return;
        foreach (var (key, chip) in _downloadsFilterChips)
        {
            bool selected = key == _downloadsPopoverFilter;
            chip.Background = selected ? Pal.Accent : Pal.Omnibox;
            chip.Foreground = selected ? Pal.OnAccent : Pal.Ink;
            if (chip.Content is TextBlock label)
            {
                label.Text = DownloadsFilterLabel(key);
                label.Foreground = selected ? Pal.OnAccent : Pal.Ink;
                AutomationProperties.SetName(chip, label.Text);
            }
        }
        RefreshDownloadsPopoverRows();
        Localizer.Apply(DownloadsPopoverContent);
    }

    private void RefreshDownloadsPopoverRows()
    {
        if (_downloadsPopoverList is null) return;
        ClearLiveDownloads(LiveSurface.Popover);
        var list = _downloadsPopoverList;
        list.Children.Clear();
        string query = _downloadsPopoverQuery.Trim();
        var filtered = _downloads.Where(d =>
            (_downloadsPopoverFilter == "all" ||
             (_downloadsPopoverFilter == "running" && d.State == "inProgress") ||
             (_downloadsPopoverFilter == "done" && d.State == "completed") ||
             (_downloadsPopoverFilter == "failed" && (d.State is "cancelled" or "interrupted"))) &&
            (query.Length == 0 || d.FileName.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        if (filtered.Count == 0)
        {
            var empty = UiFactory.Text(_downloads.Count == 0 ? "No downloads yet." : "No downloads match.", 12, Pal.Muted);
            empty.Margin = new Thickness(8, 16, 8, 16);
            list.Children.Add(empty);
            Localizer.Apply(list);
            return;
        }
        // The popover is a preview only: at most 8 rows. The footer button
        // outside this list opens the full Downloads page for the rest.
        foreach (var d in filtered.Take(8))
            list.Children.Add(BuildDownloadsPopoverRow(d));
        Localizer.Apply(list);
    }

    private Button DownloadsFilterChip(string key)
    {
        var label = new TextBlock { Text = DownloadsFilterLabel(key), FontSize = 12, IsHitTestVisible = false };
        var chip = new Button
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(0),
            Background = Pal.Omnibox,
            Foreground = Pal.Ink,
        };
        AutomationProperties.SetName(chip, DownloadsFilterLabel(key));
        chip.Click += (_, _) =>
        {
            _downloadsPopoverFilter = key;
            RefreshDownloadsPopover();
        };
        return chip;
    }

    private string DownloadsFilterLabel(string key) => key switch
    {
        "running" => $"Running {_downloads.Count(d => d.State == "inProgress")}",
        "done" => $"Done {_downloads.Count(d => d.State == "completed")}",
        "failed" => $"Failed {_downloads.Count(d => d.State is "cancelled" or "interrupted")}",
        _ => $"All {_downloads.Count}",
    };

    private FrameworkElement BuildDownloadsPopoverRow(DownloadRecord d)
    {
        var captured = d;
        var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(8, 6, 8, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = UiFactory.Icon(Glyphs.Download, 18, Pal.Muted);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(UiFactory.Text(d.FileName, 13, Pal.Ink, UiWeight.Medium, trim: true));
        var status = UiFactory.Text(DownloadStatusText(d), 11,
            d.State == "completed" && File.Exists(d.ResultFilePath) ? Pal.Success : Pal.Muted, trim: true);
        texts.Children.Add(status);
        ProgressBar? bar = null;
        if (d.State is "inProgress" or "paused")
        {
            bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = d.Progress is { } prog ? prog * 100 : 0,
                IsIndeterminate = d.Progress is null,
                Height = 5,
                Margin = new Thickness(0, 4, 0, 0),
                Foreground = Pal.Accent,
                Background = Pal.Omnibox,
            };
            texts.Children.Add(bar);
        }
        RegisterLiveDownload(d.Id, LiveSurface.Popover, bar, status);
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        // Direct pause/resume icon beside the open-location (folder)
        // icon, for downloads that can still be paused (running) or
        // resumed (paused). The click only talks to the engine; the
        // queued state handler rebuilds this popover afterwards.
        if (d.State is "inProgress" or "paused" or "queued")
        {
            bool running = d.State == "inProgress";
            bool queued = d.State == "queued";
            var toggleBtn = UiFactory.IconButton(Pal,
                running ? Glyphs.Pause : Glyphs.Play,
                running ? "Pause download" : queued ? "Download Now" : "Resume download", 28, 14);
            toggleBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(toggleBtn, 2);
            toggleBtn.Click += (_, _) =>
            {
                if (running) PauseDownload(captured);
                else if (queued) StartQueuedDownload(captured);
                else ResumeDownload(captured);
            };
            row.Children.Add(toggleBtn);
        }

        var folderBtn = UiFactory.IconButton(Pal, Glyphs.FolderOpen, "Show in folder", 28, 15);
        folderBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(folderBtn, 3);
        folderBtn.Click += (_, _) =>
        {
            OpenDownloadFolder(captured);
            CloseDownloadsPopover();
        };
        row.Children.Add(folderBtn);

        var moreBtn = UiFactory.IconButton(Pal, MaterialIconKind.DotsVertical, $"More actions for {d.FileName}", 28, 14);
        moreBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(moreBtn, 4);
        moreBtn.Flyout = BuildDownloadMenu(captured);
        row.Children.Add(moreBtn);

        return new Border { CornerRadius = new CornerRadius(10), Background = Pal.Transparent, Child = row };
    }

    private MenuFlyout BuildDownloadMenu(DownloadRecord d)
    {
        var captured = d;
        var flyout = new MenuFlyout();
        if (captured.State == "completed")
        {
            var open = new MenuFlyoutItem { Text = "Open file" };
            open.Click += (_, _) =>
            {
                _ = OpenDownloadedFileGuardedAsync(captured);
                CloseDownloadsPopover();
            };
            flyout.Items.Add(open);
        }
        var folder = new MenuFlyoutItem { Text = "Show in folder" };
        folder.Click += (_, _) =>
        {
            OpenDownloadFolder(captured);
            CloseDownloadsPopover();
        };
        flyout.Items.Add(folder);
        flyout.Items.Add(new MenuFlyoutSeparator());
        if (captured.State == "inProgress")
        {
            var pause = new MenuFlyoutItem { Text = "Pause download" };
            pause.Click += (_, _) => PauseDownload(captured);
            flyout.Items.Add(pause);
        }
        if (captured.State == "paused")
        {
            var resume = new MenuFlyoutItem { Text = "Resume download" };
            resume.Click += (_, _) => ResumeDownload(captured);
            flyout.Items.Add(resume);
        }
        if (captured.State == "queued")
        {
            var downloadNow = new MenuFlyoutItem { Text = "Download Now" };
            downloadNow.Click += (_, _) => StartQueuedDownload(captured);
            flyout.Items.Add(downloadNow);
        }
        if ((captured.State is "cancelled" or "interrupted") && IsHttpUrl(captured.Url))
        {
            var retry = new MenuFlyoutItem { Text = "Retry download" };
            retry.Click += (_, _) => RetryDownload(captured);
            flyout.Items.Add(retry);
        }
        if (captured.State is "inProgress" or "paused")
        {
            var cancel = new MenuFlyoutItem { Text = "Cancel download" };
            cancel.Click += (_, _) => CancelDownload(captured);
            flyout.Items.Add(cancel);
        }
        var delete = new MenuFlyoutItem { Text = "Delete", Foreground = Pal.Danger };
        delete.Click += (_, _) => DeleteDownload(captured);
        flyout.Items.Add(delete);
        Localizer.Apply(flyout);
        return flyout;
    }

    // Shared by the page card and the popover row:
    // "42% • 450 MB of 1.1 GB • 12.4 MB/s • 3m left" while running.
    private static string DownloadStatusText(DownloadRecord d)
    {
        switch (d.State)
        {
            case "inProgress":
            {
                var parts = new List<string>
                {
                    EffectiveProgress(d) is { } p ? $"{Math.Round(p * 100)}%" : Localizer.T("Downloading…"),
                };
                if (d.TotalBytes is { } total && total > 0)
                    parts.Add(Localizer.F("{0} of {1}", FormatBytes(d.BytesReceived), FormatBytes(total)));
                else if (d.BytesReceived > 0)
                    parts.Add(FormatBytes(d.BytesReceived));
                string speed = FormatSpeed(d.SpeedBps);
                if (speed.Length > 0) parts.Add(speed);
                string eta = FormatEta(d.EtaSeconds);
                if (eta.Length > 0) parts.Add(eta);
                return string.Join(" • ", parts);
            }
            case "queued":
                return d.TotalBytes is { } qt && qt > 0
                    ? $"{Localizer.T("Download later")} • {FormatBytes(qt)}"
                    : Localizer.T("Download later");
            case "paused":
                return EffectiveProgress(d) is { } pct
                    ? Localizer.F("Paused • {0}%", Math.Round(pct * 100))
                    : Localizer.T("Paused");
            case "completed":
                return File.Exists(d.ResultFilePath) ? Localizer.T("Downloaded successfully") : Localizer.T("File deleted or moved");
            case "cancelled":
                return Localizer.T("Cancelled");
            default:
                return string.IsNullOrEmpty(d.Error)
                    ? Localizer.T("Failed")
                    : Localizer.F("Failed: {0}", d.Error);
        }
    }

    private void CancelDownload(DownloadRecord rec)
    {
        // Engine only, and no synchronous rebuild: the engine reports
        // "cancelled" through its queued state handler, which refreshes
        // after this click (or flyout item) has fully dispatched.
        // Rebuilding the clicked element's own tree mid-click is what
        // crashed the shell with COMException E_FAIL.
        _downloadEngine.Cancel(rec);
    }

    private void DeleteDownload(DownloadRecord rec)
    {
        try { _downloadEngine.Cancel(rec); } catch { }
        try
        {
            if (!string.IsNullOrWhiteSpace(rec.ResultFilePath) && File.Exists(rec.ResultFilePath))
                File.Delete(rec.ResultFilePath);
        }
        catch { }
        _downloads.Remove(rec);
        RemoveLiveDownload(rec.Id);
        _store.DeleteDownload(rec.Id);
        DeferRefreshDownloadSurfaces();
    }

    /* --------------------------------------------------------------- Chrome menu (⋮) */

    // Chrome-style main menu anchored under the navigation bar's menu
    // button (ChromeMenuHost in MainWindow.xaml). Adapted to this app:
    // entries without a real counterpart here (passwords / tab groups /
    // Gemini / Lens) are not shown; the New window and Incognito tiles
    // open standalone windows (LaunchStandaloneBrowserWindow).
    private void ChromeMenuBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseChromeMenu();

    private void ToggleChromeMenu()
    {
        if (ChromeMenuHost.Visibility == Visibility.Visible) CloseChromeMenu();
        else OpenChromeMenu();
    }

    private void CloseChromeMenu()
    {
        ChromeMenuHost.Visibility = Visibility.Collapsed;
        ChromeMenuBackdrop.Visibility = Visibility.Collapsed;
        ChromeMenuContent.Children.Clear();
        NavBar.SetMenuOpen(false);
    }

    private void OpenChromeMenu()
    {
        CloseDownloadsPopover();
        CloseTranslatePopover();
        var account = ActiveAccount;
        bool hasWebTab = ActiveTab is { IsInternal: false };
        ChromeMenuContent.Children.Clear();
        // Flat single list (no nested section cards): rows and the
        // quick-action tiles row sit directly in the content stack, whose
        // XAML spacing (10) was tuned for the old card sections — tighten
        // it here and let the dividers below provide the grouping gaps.
        ChromeMenuContent.Spacing = 2;
        ChromeMenuCard.Width = Math.Min(368, Math.Max(280, (RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 368) - 16));
        // The menu never exceeds the internal page height (ContentHost,
        // below the toolbar): longer content scrolls inside that height
        // instead of extending past the page.
        ChromeMenuScroll.MaxHeight = ContentHost.ActualHeight > 0
            ? Math.Max(240, ContentHost.ActualHeight - 30)
            : OverlayMaxHeight(0.88);

        // Active-account header row (opens the account switcher).
        ChromeMenuContent.Children.Add(ChromeMenuAccountRow(account));
        ChromeMenuContent.Children.Add(ChromeMenuDivider());

        // Quick-action tiles: a redesign of the top of the menu. All
        // three tiles are real actions: "New tab" keeps the original
        // New tab action, and "New window" / "Incognito" open
        // standalone browser windows (normal / in-private profile).
        ChromeMenuContent.Children.Add(ChromeMenuTilesRow());

        ChromeMenuContent.Children.Add(ChromeMenuDivider());

        // Second section: the reference rows without "Tab groups",
        // carrying the original actions of their equivalent commands.
        ChromeMenuContent.Children.Add(ChromeMenuRow(MaterialIconKind.Key, "Passwords and autofill", null, account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("wkeepass"); }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.History, "History", null, account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("history"); }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Download, "Downloads", "Ctrl+J", true,
            () => { CloseChromeMenu(); OpenDownloads(); }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Star, "Bookmarks and lists", null, account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("bookmarks"); }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Extension, "Extensions and skills", null, account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("extensions"); }));

        ChromeMenuContent.Children.Add(ChromeMenuDivider());

        // Developer tools / All tabs / Close tab: the original rows that
        // followed the redesigned sections, restored in place with their
        // original actions.
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Console, "Developer tools", "F12", account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("devtools"); }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Tab, "All tabs", null, account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("tabs"); }));
        var activeTabToClose = ActiveTab;
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Close, "Close tab", "Ctrl+W",
            account is not null && activeTabToClose is not null,
            () =>
            {
                CloseChromeMenu();
                if (activeTabToClose is not null) CloseTab(activeTabToClose.Id);
            }));

        ChromeMenuContent.Children.Add(ChromeMenuRow(MaterialIconKind.CloseCircle, "Close all tabs", null,
            account is not null && TabsOf(account.Id).Count > 0,
            () =>
            {
                CloseChromeMenu();
                if (account is not null) CloseAllTabs(account.Id);
            }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Apps, "All apps", null, true,
            () => { CloseChromeMenu(); OpenAllApps(); }));
        ChromeMenuContent.Children.Add(ChromeMenuRow(MaterialIconKind.DockLeft, "Manage sidebar", null, account is not null,
            () => { CloseChromeMenu(); OpenInternalPage("sidebar"); }));
        // Command palette entry suspended for now (the palette itself is
        // kept for later use via Ctrl+K; restore this row to show it again):
        // ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Console, "Command palette", "Ctrl+K", true,
        //     () => { CloseChromeMenu(); OpenCommandPalette(); }));

        // Current-page actions: only meaningful with a real web tab open,
        // so the whole group is hidden instead of shown disabled.
        if (hasWebTab)
        {
            ChromeMenuContent.Children.Add(ChromeMenuDivider());
            ChromeMenuContent.Children.Add(ChromeMenuZoomRow(true));
            var canInstall = ActiveTab is not null && !IsGoogleHomeUrl(ActiveTab.Url);
            var installed = canInstall && account is not null && IsInstalledAsApp(account.Id, ActiveTab!.Url);
            // Print / Save as .wbpage / Install as app: one row of icon
            // buttons at the zoom step-button size (28x28), instead of
            // three full-width text rows further down the menu.
            ChromeMenuContent.Children.Add(ChromeMenuPageActionsRow(canInstall, installed));
            if (installed)
            {
                var installedApp = _store.Data.Apps.FirstOrDefault(a => a.AccountId == account!.Id && a.Url == ActiveTab!.Url);
                ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Delete, "Uninstall app", null, true, async () =>
                {
                    CloseChromeMenu();
                    if (installedApp is not null)
                        ApplyUninstallChoice(installedApp, await ConfirmUninstallAsync(installedApp));
                }));
            }
            var activeWebTab = ActiveTab;
            if (activeWebTab is not null)
            {
                if (activeWebTab.TranslationBusy)
                {
                    ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Globe, "Translating…", null, false, () => { }));
                }
                else if (activeWebTab.Translated)
                {
                    ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Globe, "Show original", null, true,
                        () => { CloseChromeMenu(); _ = RestoreActiveTabAsync(activeWebTab); }));
                    ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Globe, "Translation options", null, true,
                        () => { CloseChromeMenu(); OpenTranslatePopover(activeWebTab); }));
                }
                else
                {
                    ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Globe, "Translate page", null, true,
                        () => { CloseChromeMenu(); OpenTranslatePopover(activeWebTab); }));
                }
            }
            ChromeMenuContent.Children.Add(ChromeMenuRow(Glyphs.Search, "Find in page", "Ctrl+F", true,
                () => { CloseChromeMenu(); OpenFindBar(); }));
            // Account-info panel (job/application forms): read-only
            // account profile values with copy buttons for manual pasting
            // into the page beside it, plus the automatic fill on demand.
            // Automatic filling on page load comes later.
            var autofillTab = ActiveTab;
            ChromeMenuContent.Children.Add(ChromeMenuRow(MaterialIconKind.CardAccountDetails, "Autofill profile", null, account is not null,
                () => { CloseChromeMenu(); OpenProfileInfoOverlay(autofillTab, account); }));
            // "Install as app" / "Save page as .wbpage file" moved up into
            // the icon row under Zoom (ChromeMenuPageActionsRow); the old
            // "Open DevTools" row is removed - the "Developer tools" row
            // above and F12 already open DevTools.
        }

        ChromeMenuContent.Children.Add(ChromeMenuDivider());

        // Bottom row (Chrome: Exit / Settings / Help — no Help here).
        var bottom = new Grid { ColumnSpacing = 8 };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var exitBtn = ChromeMenuFlatButton(Glyphs.Close, "Exit", Pal.Ink, () =>
        {
            CloseChromeMenu();
            SaveWindowBounds();
            SaveSessionNow();
            _store.Save();
            AppWin.Hide();
            Application.Current.Exit();
        });
        Grid.SetColumn(exitBtn, 0);
        bottom.Children.Add(exitBtn);
        var settingsBtn = ChromeMenuFlatButton(Glyphs.Settings, "Settings", Pal.Accent,
            () => { CloseChromeMenu(); OpenInternalPage("settings"); });
        Grid.SetColumn(settingsBtn, 1);
        bottom.Children.Add(settingsBtn);
        ChromeMenuContent.Children.Add(bottom);

        ChromeMenuHost.Visibility = Visibility.Visible;
        ChromeMenuBackdrop.Visibility = Visibility.Visible;
        NavBar.SetMenuOpen(true);
        Localizer.Apply(ChromeMenuContent);
    }

    private Border ChromeMenuDivider()
    {
        return new Border
        {
            Height = 1,
            Background = Pal.LineSoft,
            Margin = new Thickness(8, 4, 8, 4),
        };
    }

    private Button ChromeMenuAccountRow(Account? account)
    {
        // Fixed 32px first column (same as ChromeMenuRow) so the account
        // name starts on the same text column as every other row label.
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(4, 0, 8, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (account is not null)
        {
            var avatar = UiFactory.Avatar(Pal, account, 32);
            avatar.HorizontalAlignment = HorizontalAlignment.Center;
            avatar.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(avatar);
        }
        else
        {
            var icon = UiFactory.Icon(Glyphs.People, 18, Pal.Muted);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(icon);
        }
        var texts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(UiFactory.Text(account?.Name ?? "No active account", 13, Pal.Ink, UiWeight.SemiBold, trim: true));
        if (!string.IsNullOrWhiteSpace(account?.Email))
            texts.Children.Add(UiFactory.Text(account!.Email, 11, Pal.Muted, trim: true));
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        var chevron = UiFactory.Icon(Glyphs.ChevronRight, 12, Pal.Muted);
        chevron.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(chevron, 2);
        row.Children.Add(chevron);
        var btn = OverlayRowButton(row, () => { CloseChromeMenu(); OpenSwitcher(); });
        btn.Height = 44;
        btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(btn, "Switch account");
        ToolTipService.SetToolTip(btn, "Switch account");
        return btn;
    }

    private Button ChromeMenuRow(MaterialIconKind glyph, string label, string? shortcut, bool enabled, Action onClick)
    {
        // Fixed 32px icon column (icon centered in it) + star label column
        // + right-aligned shortcut column; the button stretches explicitly
        // so the columns span the full menu width instead of shrink-wrapping
        // the content in the middle of the card.
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(4, 0, 8, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = UiFactory.Icon(glyph, 18, enabled ? Pal.Muted : Pal.Faint);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);
        var text = UiFactory.Text(label, 13, enabled ? Pal.Ink : Pal.Faint);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        if (!string.IsNullOrEmpty(shortcut))
        {
            var hint = UiFactory.Text(shortcut!, 12, Pal.Muted);
            hint.MinWidth = 54;
            hint.TextAlignment = TextAlignment.Right;
            hint.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(hint, 2);
            row.Children.Add(hint);
        }
        var btn = OverlayRowButton(row, onClick);
        btn.Height = 36;
        btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        btn.IsEnabled = enabled;
        AutomationProperties.SetName(btn, label);
        ToolTipService.SetToolTip(btn, label);
        return btn;
    }

    private FrameworkElement ChromeMenuZoomRow(bool enabled)
    {
        var zoom = ActiveTab?.Zoom ?? 1.0;
        // Same fixed 32px icon column and 36px rhythm as ChromeMenuRow; the
        // 8px left padding compensates for the 4px button padding those rows
        // carry (4 + 4 here), keeping every icon on the same column.
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 0, 8, 0), Height = 36 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = UiFactory.Icon(Glyphs.ZoomIn, 18, enabled ? Pal.Muted : Pal.Faint);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);
        var label = UiFactory.Text("Zoom", 13, enabled ? Pal.Ink : Pal.Faint);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        var percent = UiFactory.Text($"{Math.Round(zoom * 100)}%", 13, enabled ? Pal.Ink : Pal.Faint);
        percent.Width = 48;
        percent.TextAlignment = TextAlignment.Center;
        percent.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(percent, 3);
        row.Children.Add(percent);

        Button StepButton(string caption, string name)
        {
            var b = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                Background = Pal.Omnibox,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Content = UiFactory.Text(caption, 15, Pal.Ink),
                IsEnabled = enabled,
                VerticalAlignment = VerticalAlignment.Center,
            };
            b.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
            b.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
            AutomationProperties.SetName(b, name);
            ToolTipService.SetToolTip(b, name);
            return b;
        }

        var minusBtn = StepButton("-", "Zoom out");
        minusBtn.Click += (_, _) => percent.Text = $"{Math.Round(AdjustActiveTabZoom(-0.1) * 100)}%";
        Grid.SetColumn(minusBtn, 2);
        row.Children.Add(minusBtn);
        var plusBtn = StepButton("+", "Zoom in");
        plusBtn.Click += (_, _) => percent.Text = $"{Math.Round(AdjustActiveTabZoom(0.1) * 100)}%";
        Grid.SetColumn(plusBtn, 4);
        row.Children.Add(plusBtn);

        var divider = new Border { Width = 1, Height = 20, Background = Pal.LineSoft, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 4, 0) };
        Grid.SetColumn(divider, 5);
        row.Children.Add(divider);
        var fullBtn = UiFactory.IconButton(Pal, Glyphs.FullScreen, "Full screen", 32, 16);
        fullBtn.IsEnabled = enabled;
        fullBtn.Click += (_, _) => { CloseChromeMenu(); UpdateFullscreen(!_fullScreenActive); };
        Grid.SetColumn(fullBtn, 6);
        row.Children.Add(fullBtn);
        return row;
    }

    // Print / Save as .wbpage / Install as app as three equal rectangles
    // spanning the full menu row (same arrangement as the three tiles at
    // the top of the menu, ChromeMenuTilesRow), but at the 28px height of
    // the old circular buttons. The full labels stay as tooltips and
    // automation names.
    private Grid ChromeMenuPageActionsRow(bool canInstall, bool installed)
    {
        var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(2, 0, 2, 0), Height = 36 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var printBtn = ChromeMenuIconActionButton(Glyphs.Print, "Print", true,
            () => { CloseChromeMenu(); _ = PrintActiveTabAsync(); });
        Grid.SetColumn(printBtn, 0);
        row.Children.Add(printBtn);

        var saveBtn = ChromeMenuIconActionButton(Glyphs.Save, "Save page as .wbpage file", canInstall,
            () => { CloseChromeMenu(); ExportActiveTabAsWebPageFile(); });
        Grid.SetColumn(saveBtn, 1);
        row.Children.Add(saveBtn);

        var installBtn = ChromeMenuIconActionButton(Glyphs.Install, installed ? "Installed as app" : "Install as app", canInstall,
            () => { CloseChromeMenu(); InstallActiveTabAsApp(); });
        Grid.SetColumn(installBtn, 2);
        row.Children.Add(installBtn);
        return row;
    }

    // Tile-style rectangle (Surface fill, LineSoft border, Accent border +
    // Hover fill on hover, Accent icon) stretched to its row cell, at the
    // fixed 28px height.
    private Button ChromeMenuIconActionButton(MaterialIconKind glyph, string name, bool enabled, Action onClick)
    {
        var b = new Button
        {
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Content = UiFactory.Icon(glyph, 16, enabled ? Pal.Accent : Pal.Faint),
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
        b.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
        b.Click += (_, _) => onClick();
        if (enabled)
        {
            b.PointerEntered += (_, _) => b.BorderBrush = Pal.Accent;
            b.PointerExited += (_, _) => b.BorderBrush = Pal.LineSoft;
        }
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, name);
        return b;
    }

    private Button ChromeMenuFlatButton(MaterialIconKind glyph, string label, Brush fg, Action onClick)
    {
        var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(4, 0, 8, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = UiFactory.Icon(glyph, 16, fg);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);
        var text = UiFactory.Text(label, 13, fg, UiWeight.Medium);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var btn = OverlayRowButton(row, onClick);
        btn.Height = 36;
        btn.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(btn, label);
        ToolTipService.SetToolTip(btn, label);
        return btn;
    }

    // Quick-action tile with the same theme treatment as the app's
    // command cards (Surface fill, LineSoft border, Hover fill and
    // Accent border on hover). No scale-up on hover: in this narrow
    // menu it pushed the edge tiles past the scroll viewport and
    // clipped their sides.
    private Button ChromeMenuTile(MaterialIconKind glyph, string label, Action? onClick = null, bool enabled = true)
    {
        var body = new StackPanel { Spacing = 6, Padding = new Thickness(8, 12, 8, 12), VerticalAlignment = VerticalAlignment.Center };
        var icon = UiFactory.Icon(glyph, 24, enabled ? Pal.Accent : Pal.Faint);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(icon);
        var text = UiFactory.Text(label, 12, enabled ? Pal.Ink : Pal.Faint, UiWeight.SemiBold, trim: true);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.TextAlignment = TextAlignment.Center;
        body.Children.Add(text);
        UiFactory.DisableHitTest(body);

        var btn = new Button
        {
            Height = 76,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(16),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Surface,
            Padding = new Thickness(0),
            Content = body,
        };
        btn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
        btn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
        btn.Resources["ButtonForegroundPointerOver"] = Pal.Ink;
        btn.Resources["ButtonForegroundPressed"] = Pal.Ink;
        btn.IsEnabled = enabled;
        if (onClick is not null)
            btn.Click += (_, _) => onClick();
        if (enabled)
        {
            btn.PointerEntered += (_, _) => btn.BorderBrush = Pal.Accent;
            btn.PointerExited += (_, _) => btn.BorderBrush = Pal.LineSoft;
        }
        AutomationProperties.SetName(btn, label);
        ToolTipService.SetToolTip(btn, label);
        return btn;
    }

    private Grid ChromeMenuTilesRow()
    {
        var row = new Grid { ColumnSpacing = 8, Margin = new Thickness(2, 0, 2, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // Capture the account when the menu is built (same capture as
        // the "+" button in the tab strip) so the tile creates its tab
        // for that account whatever CloseChromeMenu does afterwards.
        var newTabAccountId = ActiveAccount?.Id;
        var newTab = ChromeMenuTile(Glyphs.Tab, "New tab",
            () =>
            {
                CloseChromeMenu();
                if (newTabAccountId is not null)
                    CreateTab(newTabAccountId, internalKind: "home");
            },
            newTabAccountId is not null);
        Grid.SetColumn(newTab, 0);
        row.Children.Add(newTab);
        // Standalone windows with the account captured above: a normal
        // one on the active profile, and an incognito one on an
        // in-private profile that discards its data on close.
        var tileAccount = ActiveAccount;
        var newWindow = ChromeMenuTile(MaterialIconKind.TabPlus, "New window",
            () => { CloseChromeMenu(); if (tileAccount is not null) LaunchStandaloneBrowserWindow(tileAccount, incognito: false); },
            tileAccount is not null);
        Grid.SetColumn(newWindow, 1);
        row.Children.Add(newWindow);
        var incognito = ChromeMenuTile(MaterialIconKind.Incognito, "Incognito",
            () => { CloseChromeMenu(); if (tileAccount is not null) LaunchStandaloneBrowserWindow(tileAccount, incognito: true); },
            tileAccount is not null);
        Grid.SetColumn(incognito, 2);
        row.Children.Add(incognito);
        return row;
    }

    /* --------------------------------------------------------------- Command palette (Ctrl+K) */

    private void OpenCommandPalette()
    {
        _paletteQuery = "";
        var root = new StackPanel { Spacing = 0 };
        var listHost = new StackPanel { Spacing = 0, Padding = new Thickness(8) };
        _paletteActions.Clear();

        var searchBox = new AppTextBox
        {
            PlaceholderText = "Type an app, account, tab, bookmark or site…",
            Height = 48,
            FontSize = 15,
            Background = Pal.Transparent,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Foreground = Pal.Ink,
            Padding = new Thickness(16, 0, 16, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        void Rebuild()
        {
            listHost.Children.Clear();
            _paletteActions.Clear();
            var q = _paletteQuery.Trim().ToLowerInvariant();
            bool Match(string s)
            {
                if (q.Length == 0) return true;
                int i = 0;
                foreach (char c in s.ToLowerInvariant())
                {
                    if (i < q.Length && c == q[i]) i++;
                }
                return i == q.Length;
            }

            void Heading(string text) =>
                listHost.Children.Add(UiFactory.Text(text.ToUpperInvariant(), 11, Pal.Muted, UiWeight.SemiBold));

            Action AddRow(Brush? dotBrush, string label, string? sub, Action action)
            {
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 6, 8, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (dotBrush is not null)
                {
                    var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = dotBrush, VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(dot, 0);
                    row.Children.Add(dot);
                }
                var texts = new StackPanel { Spacing = 0 };
                texts.Children.Add(UiFactory.Text(label, 13, Pal.Ink, trim: true));
                if (!string.IsNullOrEmpty(sub))
                    texts.Children.Add(UiFactory.Text(sub, 11, Pal.Muted, trim: true));
                Grid.SetColumn(texts, dotBrush is not null ? 1 : 0);
                if (dotBrush is null) { row.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star); }
                row.Children.Add(texts);
                var btn = OverlayRowButton(row, action);
                listHost.Children.Add(btn);
                _paletteActions.Add(action);
                return action;
            }

            Heading("Apps");
            foreach (var app in _store.Data.Apps.Where(a => a.ShowInApps))
            {
                var acc = _store.AccountById(app.AccountId);
                if (!Match($"app {app.Name} {ServiceCatalog.Meta(app.Service).Label} {acc?.Name} {acc?.Email}")) continue;
                var id = app.Id;
                AddRow(acc is null ? null : Pal.Brush(acc.Color), app.Name,
                    $"{ServiceCatalog.Meta(app.Service).Label} · {acc?.Name}",
                    () => { CloseOverlay(); OpenApp(id); });
            }

            Heading("Accounts");
            foreach (var a in _store.Data.Accounts)
            {
                if (!Match($"account {a.Name} {a.Email} {a.Provider}")) continue;
                var id = a.Id;
                AddRow(Pal.Brush(a.Color), a.Name, a.Email, () => { CloseOverlay(); EnterAccount(id); });
            }

            Heading("Open tabs");
            foreach (var t in _tabs)
            {
                var acc = _store.AccountById(t.AccountId);
                if (!Match($"tab {t.Title} {t.Url} {acc?.Name}")) continue;
                var tabId = t.Id;
                AddRow(acc is null ? null : Pal.Brush(acc.Color), string.IsNullOrEmpty(t.Title) ? t.Url : t.Title, acc?.Name,
                    () =>
                    {
                        CloseOverlay();
                        var tab = _tabs.FirstOrDefault(x => x.Id == tabId);
                        if (tab is null) return;
                        if (_store.Data.ActiveAccountId != tab.AccountId) EnterAccount(tab.AccountId);
                        ActivateTab(tab);
                    });
            }

            Heading("Bookmarks");
            foreach (var b in _store.Data.Bookmarks.Take(30))
            {
                if (!Match($"bookmark {b.Title} {b.Url}")) continue;
                var accId = b.AccountId;
                var url = b.Url;
                AddRow(null, b.Title, b.Url, () =>
                {
                    CloseOverlay();
                    EnterAccount(accId);
                    CreateTab(accId, url);
                });
            }

            Heading("History");
            foreach (var h in _store.Data.Recent.Take(30))
            {
                if (!Match($"history {h.Title} {h.Url}")) continue;
                var accId = h.AccountId;
                var url = h.Url;
                AddRow(null, h.Title, h.Url, () =>
                {
                    CloseOverlay();
                    EnterAccount(accId);
                    CreateTab(accId, url);
                });
            }

            if (_paletteActions.Count == 0)
            {
                var empty = UiFactory.Text("No matches.", 13, Pal.Muted);
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                empty.Margin = new Thickness(0, 24, 0, 24);
                listHost.Children.Add(empty);
            }
            Localizer.Apply(listHost);
        }

        searchBox.TextChanged += (_, _) => { _paletteQuery = searchBox.Text; Rebuild(); };
        searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _paletteActions.Count > 0)
            {
                e.Handled = true;
                _paletteActions[0]();
            }
            else if (e.Key == VirtualKey.Escape)
            {
                CloseOverlay();
            }
        };

        var scroll = new ScrollViewer
        {
            Content = listHost,
            MaxHeight = OverlayMaxHeight(0.55),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        root.Children.Add(searchBox);
        root.Children.Add(scroll);

        Rebuild();
        OpenOverlay("palette", OverlayCard(root, OverlayWidth(576)));
        searchBox.Focus(FocusState.Programmatic);
    }

    /* --------------------------------------------------------------- Permission prompt */

    private async Task<(bool Allow, bool Remember)> AskPermissionAsync(string origin, string kind)
    {
        _permissionTcs = new TaskCompletionSource<(bool, bool)>();
        var card = new Border
        {
            Width = OverlayWidth(480),
            CornerRadius = new CornerRadius(16),
            Background = Pal.Brush("#2D2E33"),
            Padding = new Thickness(20, 16, 20, 16),
        };
        var body = new StackPanel { Spacing = 10 };
        var text = new TextBlock { FontSize = 13, Foreground = Pal.White, TextWrapping = TextWrapping.Wrap };
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = origin, FontWeight = FontWeights.SemiBold });
        text.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = $" wants to use {kind}." });
        body.Children.Add(text);
        var remember = new CheckBox
        {
            Content = new TextBlock { Text = "Remember this choice for this site and account", IsHitTestVisible = false },
            FontSize = 12,
            Foreground = Pal.Brush("#E8EAED"),
        };
        body.Children.Add(remember);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var blockBtn = new Button
        {
            Content = new TextBlock { Text = "Block", FontSize = 13, IsHitTestVisible = false },
            Height = 32,
            Padding = new Thickness(16, 0, 16, 0),
            CornerRadius = new CornerRadius(16),
            Foreground = Pal.White,
            Background = new SolidColorBrush(Pal.Parse("#FFFFFF")) { Opacity = 0.12 },
            BorderThickness = new Thickness(0),
            FontSize = 13,
        };
        var allowBtn = UiFactory.PillButton(Pal, "Allow", true, 32);
        allowBtn.Click += (_, _) => CompletePermission(true, remember.IsChecked == true);
        blockBtn.Click += (_, _) => CompletePermission(false, remember.IsChecked == true);
        buttons.Children.Add(blockBtn);
        buttons.Children.Add(allowBtn);
        body.Children.Add(buttons);
        card.Child = body;

        // Bypass CloseOverlay's permission guard by opening directly.
        _overlayKind = "permission";
        OverlayCardBorder.Child = card;
        OverlayHost.Visibility = Visibility.Visible;
        Localizer.Apply(card);
        allowBtn.Focus(FocusState.Programmatic);

        return await _permissionTcs.Task;
    }

    private void CompletePermission(bool allow, bool remember)
    {
        var tcs = _permissionTcs;
        _permissionTcs = null;
        _overlayKind = null;
        OverlayHost.Visibility = Visibility.Collapsed;
        OverlayCardBorder.Child = null;
        tcs?.TrySetResult((allow, remember));
    }

    /* ------------------------------------------- profile picture (128x128) */

    // One-shot upgrade of stored pictures: a picture picked before the
    // 128x128 normalization (e.g. a 512x512 circular avatar with
    // transparent padding around the circle) shows the avatar
    // background through its transparent margin. Re-normalizing the
    // stored bytes fixes existing accounts with no re-pick needed.
    private async Task NormalizeStoredProfilePicturesAsync(bool refreshAccountsScreen = true)
    {
        try
        {
            var changed = false;
            foreach (var account in _store.Data.Accounts.ToList())
            {
                if (string.IsNullOrWhiteSpace(account.ProfileImageBase64)) continue;
                byte[] source;
                try { source = Convert.FromBase64String(account.ProfileImageBase64); }
                catch { continue; }
                var normalized = await NormalizeProfilePictureAsync(source);
                if (normalized is null || normalized.AsSpan().SequenceEqual(source)) continue;
                account.ProfileImageBase64 = Convert.ToBase64String(normalized);
                changed = true;
            }
            if (!changed) return;
            _store.Save();
            if (refreshAccountsScreen && _screen == "accounts")
            {
                try { RefreshAccountsSelection(); } catch { }
            }
        }
        catch { }
    }

    // Normalizes a picked profile picture to exactly 128x128 PNG bytes:
    // the opaque content is cropped to a square first (so a circular
    // avatar exported with transparent padding fills the preview edge
    // to edge instead of letting any background show around it), then
    // area-averaged to 128x128. Returns the source bytes unchanged when
    // they already are a full-frame 128x128 picture, or null when the
    // bytes cannot be decoded (or contain no opaque pixel).
    private static async Task<byte[]?> NormalizeProfilePictureAsync(byte[] sourceBytes)
    {
        try
        {
            var stream = new InMemoryRandomAccessStream();
            using (var fs = stream.AsStream())
            {
                await fs.WriteAsync(sourceBytes);
                await fs.FlushAsync();
                fs.Seek(0, SeekOrigin.Begin);

                var decoder = await BitmapDecoder.CreateAsync(stream);
                var frame = await decoder.GetFrameAsync(0);
                using var bitmap = await frame.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);
                int width = (int)bitmap.PixelWidth, height = (int)bitmap.PixelHeight;
                if (width <= 0 || height <= 0) return null;
                int stride;
                using (var locked = bitmap.LockBuffer(BitmapBufferAccessMode.Read))
                    stride = locked.GetPlaneDescription(0).Stride;
                if (stride <= 0) return null;

                var buffer = new Windows.Storage.Streams.Buffer((uint)(stride * height))
                {
                    Length = (uint)(stride * height),
                };
                bitmap.CopyToBuffer(buffer);
                CryptographicBuffer.CopyToByteArray(buffer, out var bgra);

                // The decoder returns unrotated pixels; apply the JPEG
                // EXIF orientation so a phone photo is not stored sideways.
                int orientation = JpegExifOrientation(sourceBytes);
                if (orientation != 1)
                {
                    bgra = OrientProfilePicturePixels(bgra, stride, width, height, orientation,
                        out width, out height);
                    stride = width * 4;
                }

                // Bounding box of the opaque content.
                int minX = width, minY = height, maxX = -1, maxY = -1;
                for (var y = 0; y < height; y++)
                {
                    var row = y * stride;
                    for (var x = 0; x < width; x++)
                    {
                        int at = row + x * 4;
                        if (at + 3 >= bgra.Length || bgra[at + 3] == 0) continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
                if (maxX < 0) return null;
                int bboxW = maxX - minX + 1, bboxH = maxY - minY + 1;
                if (width == 128 && height == 128 &&
                    minX == 0 && minY == 0 && maxX == width - 1 && maxY == height - 1)
                    return sourceBytes;

                // Square crop centered on the opaque content, clamped
                // inside the picture, resized to exactly 128x128.
                int side = Math.Min(Math.Max(bboxW, bboxH), Math.Min(width, height));
                int cropX = Math.Clamp(minX + (bboxW - side) / 2, 0, width - side);
                int cropY = Math.Clamp(minY + (bboxH - side) / 2, 0, height - side);
                var resized = ResizeProfilePictureCrop(bgra, stride, cropX, cropY, side, 128);

                using var outBitmap = new SoftwareBitmap(
                    BitmapPixelFormat.Bgra8, 128, 128, BitmapAlphaMode.Straight);
                outBitmap.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(resized));
                using var outStream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
                encoder.SetSoftwareBitmap(outBitmap);
                await encoder.FlushAsync();
                outStream.Seek(0);
                using var memory = new MemoryStream();
                using (var pngStream = outStream.AsStream())
                    await pngStream.CopyToAsync(memory);
                return memory.ToArray();
            }
        }
        catch
        {
            return null;
        }
    }

    // Area-averages the square crop to dstSize x dstSize, premultiplied
    // by alpha so transparent edges do not bleed black (same approach
    // as AppShortcut.ResizeCrop).
    private static byte[] ResizeProfilePictureCrop(byte[] bgra, int stride, int ox, int oy, int side, int dstSize)
    {
        var output = new byte[dstSize * dstSize * 4];
        for (var y = 0; y < dstSize; y++)
        {
            int sy0 = oy + y * side / dstSize;
            int sy1 = Math.Min(Math.Max(sy0 + 1, oy + (y + 1) * side / dstSize), oy + side);
            for (var x = 0; x < dstSize; x++)
            {
                int sx0 = ox + x * side / dstSize;
                int sx1 = Math.Min(Math.Max(sx0 + 1, ox + (x + 1) * side / dstSize), ox + side);

                double sumA = 0, sumR = 0, sumG = 0, sumB = 0;
                var count = 0;
                for (var sy = sy0; sy < sy1; sy++)
                {
                    var row = sy * stride;
                    for (var sx = sx0; sx < sx1; sx++)
                    {
                        int at = row + sx * 4;
                        if (at + 3 >= bgra.Length) continue;
                        double a = bgra[at + 3];
                        sumB += bgra[at] * a;
                        sumG += bgra[at + 1] * a;
                        sumR += bgra[at + 2] * a;
                        sumA += a;
                        count++;
                    }
                }
                int dst = (y * dstSize + x) * 4;
                if (count == 0 || sumA <= 0) continue;
                output[dst] = (byte)Math.Round(sumB / sumA);
                output[dst + 1] = (byte)Math.Round(sumG / sumA);
                output[dst + 2] = (byte)Math.Round(sumR / sumA);
                output[dst + 3] = (byte)Math.Round(sumA / count);
            }
        }
        return output;
    }

    // Applies a JPEG EXIF orientation (1-8) to decoded BGRA pixels,
    // returning a tight (stride = width*4) buffer.
    private static byte[] OrientProfilePicturePixels(byte[] src, int stride, int width, int height,
        int orientation, out int outWidth, out int outHeight)
    {
        bool swap = orientation >= 5;
        outWidth = swap ? height : width;
        outHeight = swap ? width : height;
        var dst = new byte[outWidth * outHeight * 4];
        for (var dy = 0; dy < outHeight; dy++)
        {
            for (var dx = 0; dx < outWidth; dx++)
            {
                int sx, sy;
                switch (orientation)
                {
                    case 2: sx = width - 1 - dx; sy = dy; break;
                    case 3: sx = width - 1 - dx; sy = height - 1 - dy; break;
                    case 4: sx = dx; sy = height - 1 - dy; break;
                    case 5: sx = dy; sy = dx; break;
                    case 6: sx = dy; sy = height - 1 - dx; break;
                    case 7: sx = width - 1 - dy; sy = height - 1 - dx; break;
                    case 8: sx = width - 1 - dy; sy = dx; break;
                    default: sx = dx; sy = dy; break;
                }
                int s = sy * stride + sx * 4;
                if (s < 0 || s + 3 >= src.Length) continue;
                int d = (dy * outWidth + dx) * 4;
                System.Buffer.BlockCopy(src, s, dst, d, 4);
            }
        }
        return dst;
    }

    // EXIF orientation tag (0x0112) from a JPEG APP1 segment; 1 when
    // absent or unparsable.
    private static int JpegExifOrientation(byte[] bytes)
    {
        try
        {
            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) return 1;
            int at = 2;
            while (at + 4 <= bytes.Length)
            {
                if (bytes[at] != 0xFF) break;
                byte marker = bytes[at + 1];
                if (marker == 0xDA) break;
                int len = (bytes[at + 2] << 8) | bytes[at + 3];
                if (len < 2 || at + 2 + len > bytes.Length) break;
                if (marker != 0xE1) { at += 2 + len; continue; }

                int p = at + 4;
                if (len < 8 ||
                    bytes[p] != (byte)'E' || bytes[p + 1] != (byte)'x' ||
                    bytes[p + 2] != (byte)'i' || bytes[p + 3] != (byte)'f' ||
                    bytes[p + 4] != 0 || bytes[p + 5] != 0) return 1;
                p += 6;
                bool le = bytes[p] == (byte)'I' && bytes[p + 1] == (byte)'I';
                bool be = bytes[p] == (byte)'M' && bytes[p + 1] == (byte)'M';
                if (!le && !be) return 1;
                ushort U16(int o) => le
                    ? (ushort)(bytes[o] | (bytes[o + 1] << 8))
                    : (ushort)((bytes[o] << 8) | bytes[o + 1]);
                uint U32(int o) => le
                    ? (uint)(bytes[o] | (bytes[o + 1] << 8) | (bytes[o + 2] << 16) | (bytes[o + 3] << 24))
                    : (uint)((bytes[o] << 24) | (bytes[o + 1] << 16) | (bytes[o + 2] << 8) | bytes[o + 3]);
                if (p + 8 > at + 2 + len || U16(p + 2) != 42) return 1;
                long ifd = p + (long)U32(p + 4);
                if (ifd < 0 || ifd + 2 > bytes.Length) return 1;
                int count = U16((int)ifd);
                for (var i = 0; i < count; i++)
                {
                    long entry = ifd + 2 + i * 12L;
                    if (entry + 12 > bytes.Length) break;
                    if (U16((int)entry) != 0x0112) continue;
                    int value = U16((int)entry + 8);
                    return value >= 1 && value <= 8 ? value : 1;
                }
                return 1;
            }
        }
        catch { }
        return 1;
    }

    /* --------------------------------------------------------------- Add / Edit account form */

    private void OpenAddAccount() => OpenAccountForm(null);

    private void OpenEditAccount(string accountId) => OpenAccountForm(_store.AccountById(accountId));

    private void OpenAccountForm(Account? existing)
    {
        bool create = existing is null;
        var nameBox = new AppTextBox { PlaceholderText = "e.g. Client Atlas", Text = existing?.Name ?? "" };
        var emailBox = new AppTextBox { PlaceholderText = "dev@example.com", Text = existing?.Email ?? "" };
        var providerBox = new AppTextBox { PlaceholderText = "Google, Microsoft, GitHub…", Text = existing?.Provider ?? "" };
        var colorBox = new AppTextBox { PlaceholderText = "#5B3DF5", Text = existing?.Color ?? "#5B3DF5" };
        var emojiBox = new AppTextBox { PlaceholderText = "Avatar emoji (optional)", Text = existing?.Emoji ?? "" };
        var notesBox = new AppTextBox { PlaceholderText = "Anything to remember", Text = existing?.Notes ?? "" };
        // Application-profile (autofill) fields: saved once per account and
        // filled into job/application forms by the ⋮ menu's Autofill row.
        var fullNameBox = new AppTextBox { PlaceholderText = "e.g. William Alali", Text = existing?.FullName ?? "" };
        var phone1Box = new AppTextBox { PlaceholderText = "+48 600 000 000", Text = existing?.Phone1 ?? "" };
        var phone2Box = new AppTextBox { PlaceholderText = "Second phone (optional)", Text = existing?.Phone2 ?? "" };
        var streetBox = new AppTextBox { PlaceholderText = "Street and number", Text = existing?.Street ?? "" };
        var cityBox = new AppTextBox { PlaceholderText = "City", Text = existing?.City ?? "" };
        var postalCodeBox = new AppTextBox { PlaceholderText = "00-000", Text = existing?.PostalCode ?? "" };
        var addressBox = new AppTextBox { PlaceholderText = "Full address (flat, building…)", Text = existing?.Address ?? "" };
        var countryBox = new AppTextBox { PlaceholderText = "Country", Text = existing?.Country ?? "" };
        var regionBox = new AppTextBox { PlaceholderText = "Region / state (optional)", Text = existing?.Region ?? "" };
        var educationBox = new AppTextBox { PlaceholderText = "e.g. BSc Computer Science", Text = existing?.Education ?? "" };
        // Profile picture bytes (Base64); null = initials/emoji avatar.
        string? pickedImageBase64 = existing?.ProfileImageBase64;
        Action? refreshPicturePreview = null;
        // The email is the account identity: fixed once created.
        if (!create)
        {
            emailBox.IsReadOnly = true;
            ToolTipService.SetToolTip(emailBox, "The email is the account identity and cannot be changed.");
        }

        // The dialog shell (header / side tabs / footer) is assembled at
        // the end of this method; the sections below only build the four
        // tab panes (account fields, picture, autofill profile, vault
        // password, services + imports on create).
        Action<int>? selectAccountTab = null;

        var fields = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void AddField(FrameworkElement el, int row, int col) { Grid.SetRow(el, row); Grid.SetColumn(el, col); fields.Children.Add(el); }
        AddField(UiFactory.Field(Pal, "Account name *", nameBox), 0, 0);
        AddField(UiFactory.Field(Pal, create ? "Email" : "Email (cannot be changed)", emailBox), 0, 1);
        AddField(UiFactory.Field(Pal, "Provider", providerBox), 0, 2);
        var colorField = UiFactory.Field(Pal, "Color (hex)", colorBox);
        var colorCell = new StackPanel { Spacing = 6 };
        colorCell.Children.Add(colorField);
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var hex in new[] { "#6D4AFF", "#0E9F8E", "#F2711C", "#E5457A", "#2F7DE1", "#5B3DF5" })
        {
            var dot = new Button
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = Pal.Brush(hex),
                BorderBrush = Pal.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
            };
            var h = hex;
            dot.Click += (_, _) => { colorBox.Text = h; refreshPicturePreview?.Invoke(); };
            swatches.Children.Add(dot);
        }
        colorCell.Children.Add(swatches);
        AddField(colorCell, 1, 0);
        AddField(UiFactory.Field(Pal, "Emoji (optional avatar)", emojiBox), 1, 1);
        AddField(UiFactory.Field(Pal, "Notes (optional)", notesBox), 1, 2);

        // Application profile: details job/application forms ask for,
        // filled later by the ⋮ menu's "Autofill profile" action.
        var profileSection = new StackPanel { Spacing = 8 };
        profileSection.Children.Add(UiFactory.Text("Application profile (autofill)", 13, Pal.Ink, UiWeight.Medium));
        var profileHint = UiFactory.Text(
            "Saved once and filled into application forms with Autofill profile in the ⋮ menu. Leave blank anything a site should not receive.",
            11, Pal.Muted);
        profileHint.TextWrapping = TextWrapping.Wrap;
        profileSection.Children.Add(profileHint);
        var profileGrid = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        for (int c = 0; c < 3; c++)
            profileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 4; r++)
            profileGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void AddProfileField(FrameworkElement el, int row, int col, int span = 1)
        {
            Grid.SetRow(el, row);
            Grid.SetColumn(el, col);
            if (span > 1) Grid.SetColumnSpan(el, span);
            profileGrid.Children.Add(el);
        }
        AddProfileField(UiFactory.Field(Pal, "Full name", fullNameBox), 0, 0);
        AddProfileField(UiFactory.Field(Pal, "Phone 1", phone1Box), 0, 1);
        AddProfileField(UiFactory.Field(Pal, "Phone 2", phone2Box), 0, 2);
        AddProfileField(UiFactory.Field(Pal, "Street", streetBox), 1, 0);
        AddProfileField(UiFactory.Field(Pal, "City", cityBox), 1, 1);
        AddProfileField(UiFactory.Field(Pal, "Postal code", postalCodeBox), 1, 2);
        AddProfileField(UiFactory.Field(Pal, "Address", addressBox), 2, 0);
        AddProfileField(UiFactory.Field(Pal, "Country", countryBox), 2, 1);
        AddProfileField(UiFactory.Field(Pal, "Region", regionBox), 2, 2);
        AddProfileField(UiFactory.Field(Pal, "Education", educationBox), 3, 0, 3);
        profileSection.Children.Add(profileGrid);

        // Optional profile picture (shown instead of the initials avatar).
        var pictureStatus = UiFactory.Text(pickedImageBase64 is not null ? "Profile picture set" : "No picture chosen", 12, Pal.Muted, trim: true);
        var picturePreviewHost = new Grid { Width = 56, Height = 56, VerticalAlignment = VerticalAlignment.Center };
        var removePictureBtn = UiFactory.PillButton(Pal, "Remove picture", false, 36);
        removePictureBtn.IsEnabled = pickedImageBase64 is not null;
        AutomationProperties.SetName(removePictureBtn, "Remove picture");
        ToolTipService.SetToolTip(removePictureBtn, "Remove picture");
        refreshPicturePreview = () =>
        {
            picturePreviewHost.Children.Clear();
            var previewAccount = new Account
            {
                Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "?" : nameBox.Text.Trim(),
                Color = colorBox.Text.Trim(),
                Emoji = string.IsNullOrWhiteSpace(emojiBox.Text) ? null : emojiBox.Text.Trim(),
                ProfileImageBase64 = pickedImageBase64,
            };
            picturePreviewHost.Children.Add(UiFactory.Avatar(Pal, previewAccount, 56));
            removePictureBtn.IsEnabled = pickedImageBase64 is not null;
        };
        refreshPicturePreview();

        var choosePictureBtn = UiFactory.PillButton(Pal, "Choose picture\u2026", false, 36);
        AutomationProperties.SetName(choosePictureBtn, "Choose picture\u2026");
        ToolTipService.SetToolTip(choosePictureBtn, "Choose picture\u2026");
        choosePictureBtn.Click += async (_, _) =>
        {
            var file = await PickImageFileAsync();
            if (file is null) return;
            try
            {
                using var stream = await file.OpenReadAsync();
                using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync((uint)stream.Size);
                var bytes = new byte[(int)stream.Size];
                reader.ReadBytes(bytes);
                // Stored at exactly 128x128 with its opaque content
                // filling the square (no transparent padding kept).
                var normalized = await NormalizeProfilePictureAsync(bytes);
                if (normalized is null)
                {
                    pictureStatus.Text = Localizer.T("Could not read that picture.");
                    return;
                }
                pickedImageBase64 = Convert.ToBase64String(normalized);
                pictureStatus.Text = file.Name;
                refreshPicturePreview?.Invoke();
            }
            catch
            {
                pictureStatus.Text = Localizer.T("Could not read that picture.");
            }
        };
        removePictureBtn.Click += (_, _) =>
        {
            pickedImageBase64 = null;
            pictureStatus.Text = Localizer.T("No picture chosen");
            refreshPicturePreview?.Invoke();
        };

        var pictureButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pictureButtons.Children.Add(choosePictureBtn);
        pictureButtons.Children.Add(removePictureBtn);
        var pictureTexts = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        pictureTexts.Children.Add(pictureStatus);
        pictureTexts.Children.Add(pictureButtons);
        var pictureLine = new Grid { ColumnSpacing = 12 };
        pictureLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pictureLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(picturePreviewHost, 0);
        pictureLine.Children.Add(picturePreviewHost);
        Grid.SetColumn(pictureTexts, 1);
        pictureLine.Children.Add(pictureTexts);
        var pictureRow = new StackPanel { Spacing = 8 };
        pictureRow.Children.Add(UiFactory.Text("Profile picture", 13, Pal.Ink, UiWeight.Medium));
        pictureRow.Children.Add(pictureLine);

        // Optional per-account vault password: encrypts this account's own
        // database (plan: PBKDF2 + AES-256-GCM key wrap); empty at creation
        // means the vault is stored unlocked. On edit, changing/removing it
        // re-wraps the master key instantly (AppStore.SetVaultPassword).
        PasswordBox? vaultPasswordBox = null;
        PasswordBox? vaultConfirmBox = null;
        PasswordBox? vaultCurrentBox = null;
        PasswordBox? vaultNewBox = null;
        PasswordBox? vaultNewConfirmBox = null;
        CheckBox? removeLockBox = null;
        TextBlock? passwordErrorText = null;
        var passwordSection = new StackPanel { Spacing = 8 };
        if (create)
        {
            vaultPasswordBox = new PasswordBox { PlaceholderText = "Optional — leave empty for no lock" };
            AutomationProperties.SetName(vaultPasswordBox, "AccountVaultPassword");
            ToolTipService.SetToolTip(vaultPasswordBox,
                "Encrypts this account's stored apps, bookmarks and history with a password. This is not the sign-in password.");
            passwordSection.Children.Add(UiFactory.Field(Pal, "Account data password (optional)", vaultPasswordBox));
            vaultConfirmBox = new PasswordBox { PlaceholderText = "Repeat the password above" };
            AutomationProperties.SetName(vaultConfirmBox, "AccountVaultPasswordConfirm");
            ToolTipService.SetToolTip(vaultConfirmBox,
                "Repeat the account data password to confirm it.");
            passwordSection.Children.Add(UiFactory.Field(Pal, "Confirm account data password", vaultConfirmBox));
            var vaultHint = UiFactory.Text(
                "Stored in this account's own encrypted database. Leave empty and the database is stored unlocked.",
                11, Pal.Muted);
            vaultHint.TextWrapping = TextWrapping.Wrap;
            passwordSection.Children.Add(vaultHint);
        }
        else
        {
            bool lockedNow = _store.IsAccountLocked(existing!.Id);
            var sectionTitle = UiFactory.Text("Account data password", 13, Pal.Ink, UiWeight.Medium);
            passwordSection.Children.Add(sectionTitle);
            var vaultHint = UiFactory.Text(
                lockedNow
                    ? "This account's data is password-protected. Enter the current password to change or remove the lock."
                    : "Leave all password fields empty to keep things as they are.",
                11, Pal.Muted);
            vaultHint.TextWrapping = TextWrapping.Wrap;
            passwordSection.Children.Add(vaultHint);
            vaultCurrentBox = new PasswordBox { PlaceholderText = "Current password (if locked)" };
            AutomationProperties.SetName(vaultCurrentBox, "AccountVaultCurrentPassword");
            ToolTipService.SetToolTip(vaultCurrentBox,
                "The account's current data password. Required to change or remove the lock.");
            passwordSection.Children.Add(UiFactory.Field(Pal, "Current password", vaultCurrentBox));
            vaultNewBox = new PasswordBox { PlaceholderText = "New password (leave empty to keep)" };
            AutomationProperties.SetName(vaultNewBox, "AccountVaultNewPassword");
            ToolTipService.SetToolTip(vaultNewBox,
                "New data password for this account's encrypted database (minimum 4 characters).");
            passwordSection.Children.Add(UiFactory.Field(Pal, "New password", vaultNewBox));
            vaultNewConfirmBox = new PasswordBox { PlaceholderText = "Repeat the new password" };
            AutomationProperties.SetName(vaultNewConfirmBox, "AccountVaultNewPasswordConfirm");
            ToolTipService.SetToolTip(vaultNewConfirmBox,
                "Repeat the new data password to confirm it.");
            passwordSection.Children.Add(UiFactory.Field(Pal, "Confirm new password", vaultNewConfirmBox));
            removeLockBox = new CheckBox { Content = "Remove password lock", FontSize = 13, Foreground = Pal.Ink };
            AutomationProperties.SetName(removeLockBox, "AccountVaultRemoveLock");
            ToolTipService.SetToolTip(removeLockBox,
                "Store this account's database unlocked (no password). Anyone with the file can read it.");
            removeLockBox.Checked += (_, _) =>
            {
                if (vaultNewBox is not null) vaultNewBox.IsEnabled = false;
                if (vaultNewConfirmBox is not null) vaultNewConfirmBox.IsEnabled = false;
            };
            removeLockBox.Unchecked += (_, _) =>
            {
                if (vaultNewBox is not null) vaultNewBox.IsEnabled = true;
                if (vaultNewConfirmBox is not null) vaultNewConfirmBox.IsEnabled = true;
            };
            passwordSection.Children.Add(removeLockBox);
            passwordErrorText = UiFactory.Text("", 12, Pal.Danger);
            passwordErrorText.TextWrapping = TextWrapping.Wrap;
            passwordErrorText.Visibility = Visibility.Collapsed;
            passwordSection.Children.Add(passwordErrorText);
        }

        var picked = new List<(ServiceCatalog.ServiceMeta Meta, CheckBox Check, TextBox AppName, TextBox Url, StackPanel Panel)>();
        StackPanel? servicesSection = null;
        Grid? importsGrid = null;
        if (create)
        {
            var servicesLabel = UiFactory.Text("Services this account uses", 13, Pal.Ink, UiWeight.Medium);
            var servicesGrid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
            servicesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            servicesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foreach (var meta in ServiceCatalog.All)
            {
                var check = new CheckBox { Content = meta.Label, FontSize = 13, Foreground = Pal.Ink };
                var appNameBox = new AppTextBox { PlaceholderText = "Project name (optional)" };
                var urlBox = new AppTextBox { PlaceholderText = "URL (optional)", Text = meta.DefaultUrl };
                var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
                var inner = new Grid { ColumnSpacing = 8 };
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var f1 = UiFactory.Field(Pal, "Project name", appNameBox);
                var f2 = UiFactory.Field(Pal, "URL", urlBox);
                Grid.SetColumn(f1, 0); Grid.SetColumn(f2, 1);
                inner.Children.Add(f1); inner.Children.Add(f2);
                panel.Children.Add(inner);
                check.Checked += (_, _) => panel.Visibility = Visibility.Visible;
                check.Unchecked += (_, _) => panel.Visibility = Visibility.Collapsed;
                var box = new StackPanel { Spacing = 0 };
                box.Children.Add(check);
                box.Children.Add(panel);
                var serviceCard = new Border
                {
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(12, 8, 12, 8),
                    Child = box,
                };
                int serviceRow = picked.Count / 2;
                while (servicesGrid.RowDefinitions.Count <= serviceRow)
                    servicesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(serviceCard, serviceRow);
                Grid.SetColumn(serviceCard, picked.Count % 2);
                servicesGrid.Children.Add(serviceCard);
                picked.Add((meta, check, appNameBox, urlBox, panel));
            }
            servicesSection = new StackPanel { Spacing = 8 };
            servicesSection.Children.Add(servicesLabel);
            servicesSection.Children.Add(servicesGrid);

            // CSV import
            var csvText = "";
            var csvStatus = UiFactory.Text("No file chosen", 12, Pal.Muted, trim: true);
            var csvPanel = ImportPanel(Pal, "Import many accounts at once (CSV)",
                "Columns: account_name,email,provider,color,service,app_name,url",
                "Choose CSV…", ".csv", csvStatus,
                async text => { csvText = text; },
                () => { if (!string.IsNullOrWhiteSpace(csvText)) { ImportCsv(csvText); CloseOverlay(); RefreshAll(); } });
            Grid.SetColumn(csvPanel, 0);

            var jsonText = "";
            var jsonStatus = UiFactory.Text("No file chosen", 12, Pal.Muted, trim: true);
            var jsonPanel = ImportPanel(Pal, "Import metadata JSON (exported earlier)",
                "Profiles + apps metadata only — no cookies or sign-in data.",
                "Choose JSON…", ".json", jsonStatus,
                async text => { jsonText = text; },
                () => { if (!string.IsNullOrWhiteSpace(jsonText)) { ImportMetadata(jsonText); CloseOverlay(); RefreshAll(); } });
            Grid.SetColumn(jsonPanel, 1);
            importsGrid = new Grid { ColumnSpacing = 16 };
            importsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            importsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            importsGrid.Children.Add(csvPanel);
            importsGrid.Children.Add(jsonPanel);
        }

        // pictureRow joins the Account tab and passwordSection the
        // Security tab; services/imports join the Linked-accounts tab
        // (see the shell assembled below).

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, create ? "Create account" : "Save changes", true, 36);
        submitBtn.Click += (_, _) =>
        {
            var name = nameBox.Text.Trim();
            if (name.Length == 0)
            {
                selectAccountTab?.Invoke(0);
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }
            if (create && vaultPasswordBox is not null &&
                vaultPasswordBox.Password.Length > 0 && vaultPasswordBox.Password.Length < 4)
            {
                selectAccountTab?.Invoke(2);
                vaultPasswordBox.BorderBrush = Pal.Brush("#B3261E");
                vaultPasswordBox.Focus(FocusState.Programmatic);
                return;
            }
            if (create && vaultPasswordBox is not null && vaultConfirmBox is not null &&
                !string.Equals(vaultPasswordBox.Password, vaultConfirmBox.Password, StringComparison.Ordinal))
            {
                selectAccountTab?.Invoke(2);
                vaultConfirmBox.BorderBrush = Pal.Brush("#B3261E");
                vaultConfirmBox.Focus(FocusState.Programmatic);
                return;
            }
            var hexColor = colorBox.Text.Trim();
            if (!(hexColor.StartsWith("#") && hexColor.Length == 7)) hexColor = "#5B3DF5";
            if (create)
            {
                var account = new Account
                {
                    Id = AppStore.NewId(),
                    Name = name,
                    Email = emailBox.Text.Trim(),
                    Provider = providerBox.Text.Trim(),
                    Color = hexColor,
                    ProfileImageBase64 = pickedImageBase64,
                    Emoji = string.IsNullOrWhiteSpace(emojiBox.Text) ? null : emojiBox.Text.Trim(),
                    Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim(),
                    WebViewProfileName = AppStore.NewProfileName(),
                    FullName = string.IsNullOrWhiteSpace(fullNameBox.Text) ? null : fullNameBox.Text.Trim(),
                    Phone1 = string.IsNullOrWhiteSpace(phone1Box.Text) ? null : phone1Box.Text.Trim(),
                    Phone2 = string.IsNullOrWhiteSpace(phone2Box.Text) ? null : phone2Box.Text.Trim(),
                    Street = string.IsNullOrWhiteSpace(streetBox.Text) ? null : streetBox.Text.Trim(),
                    City = string.IsNullOrWhiteSpace(cityBox.Text) ? null : cityBox.Text.Trim(),
                    Region = string.IsNullOrWhiteSpace(regionBox.Text) ? null : regionBox.Text.Trim(),
                    PostalCode = string.IsNullOrWhiteSpace(postalCodeBox.Text) ? null : postalCodeBox.Text.Trim(),
                    Country = string.IsNullOrWhiteSpace(countryBox.Text) ? null : countryBox.Text.Trim(),
                    Address = string.IsNullOrWhiteSpace(addressBox.Text) ? null : addressBox.Text.Trim(),
                    Education = string.IsNullOrWhiteSpace(educationBox.Text) ? null : educationBox.Text.Trim(),
                };
                _store.Data.Accounts.Add(account);
                _store.RegisterVaultPassword(account.Id, vaultPasswordBox?.Password);
                foreach (var p in picked.Where(p => p.Check.IsChecked == true))
                {
                    _store.Data.Apps.Add(new AppEntry
                    {
                        Id = AppStore.NewId(),
                        AccountId = account.Id,
                        Service = p.Meta.Key,
                        Name = string.IsNullOrWhiteSpace(p.AppName.Text) ? p.Meta.Label : p.AppName.Text.Trim(),
                        Url = string.IsNullOrWhiteSpace(p.Url.Text) ? p.Meta.DefaultUrl : p.Url.Text.Trim(),
                    });
                }
                _store.Save();
                CloseOverlay();
                RefreshAll();
                RefreshSidebarAccountButton();
                RefreshAccountPanelContent();
            }
            else
            {
                // Password change first: re-wraps the vault master key only
                // (instant) and proves the current password before anything
                // of the profile is saved. No intent = keep password as is.
                bool wantsRemove = removeLockBox?.IsChecked == true;
                bool wantsNew = vaultNewBox is not null && vaultNewBox.Password.Length > 0;
                if (wantsRemove || wantsNew)
                {
                    if (passwordErrorText is not null)
                    {
                        passwordErrorText.Text = "";
                        passwordErrorText.Visibility = Visibility.Collapsed;
                    }
                    if (!wantsRemove && vaultNewBox!.Password.Length < 4)
                    {
                        selectAccountTab?.Invoke(2);
                        vaultNewBox.BorderBrush = Pal.Brush("#B3261E");
                        vaultNewBox.Focus(FocusState.Programmatic);
                        return;
                    }
                    if (!wantsRemove && vaultNewConfirmBox is not null &&
                        !string.Equals(vaultNewBox!.Password, vaultNewConfirmBox.Password, StringComparison.Ordinal))
                    {
                        selectAccountTab?.Invoke(2);
                        vaultNewConfirmBox.BorderBrush = Pal.Brush("#B3261E");
                        vaultNewConfirmBox.Focus(FocusState.Programmatic);
                        return;
                    }
                    string? nextPassword = wantsRemove ? null : vaultNewBox!.Password;
                    if (!_store.SetVaultPassword(existing!.Id, vaultCurrentBox?.Password, nextPassword, out var pwError))
                    {
                        if (passwordErrorText is not null)
                        {
                            passwordErrorText.Text = pwError ?? "Could not change the account data password.";
                            passwordErrorText.Visibility = Visibility.Visible;
                            Localizer.Apply(passwordErrorText);
                        }
                        selectAccountTab?.Invoke(2);
                        vaultCurrentBox?.Focus(FocusState.Programmatic);
                        return;
                    }
                }
                existing!.Name = name;
                // Email stays as created (identity) - never overwritten.
                existing.Provider = providerBox.Text.Trim();
                existing.Color = hexColor;
                existing.ProfileImageBase64 = pickedImageBase64;
                existing.Emoji = string.IsNullOrWhiteSpace(emojiBox.Text) ? null : emojiBox.Text.Trim();
                existing.Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim();
                existing.FullName = string.IsNullOrWhiteSpace(fullNameBox.Text) ? null : fullNameBox.Text.Trim();
                existing.Phone1 = string.IsNullOrWhiteSpace(phone1Box.Text) ? null : phone1Box.Text.Trim();
                existing.Phone2 = string.IsNullOrWhiteSpace(phone2Box.Text) ? null : phone2Box.Text.Trim();
                existing.Street = string.IsNullOrWhiteSpace(streetBox.Text) ? null : streetBox.Text.Trim();
                existing.City = string.IsNullOrWhiteSpace(cityBox.Text) ? null : cityBox.Text.Trim();
                existing.Region = string.IsNullOrWhiteSpace(regionBox.Text) ? null : regionBox.Text.Trim();
                existing.PostalCode = string.IsNullOrWhiteSpace(postalCodeBox.Text) ? null : postalCodeBox.Text.Trim();
                existing.Country = string.IsNullOrWhiteSpace(countryBox.Text) ? null : countryBox.Text.Trim();
                existing.Address = string.IsNullOrWhiteSpace(addressBox.Text) ? null : addressBox.Text.Trim();
                existing.Education = string.IsNullOrWhiteSpace(educationBox.Text) ? null : educationBox.Text.Trim();
                _store.Save();
                CloseOverlay();
                RefreshAll();
                RefreshSidebarAccountButton();
                RefreshAccountPanelContent();
            }
        };
        buttons.Children.Add(submitBtn);

        /* -------------------------------------------------- dialog shell */
        // Proper dialog (like the switcher modal): fixed header (title +
        // close, also the drag surface) and footer (Cancel / Save) around
        // a body split into a side tab panel + the active tab's pane.
        // The frame moves by its header and resizes from every edge/
        // corner; size + offset persist in global.db meta and are
        // restored (clamped to the current window) on the next open.
        const double HostTopMargin = 40;
        double winW0 = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
        double winH0 = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
        double modalWidth = OverlayWidth(1080);
        double modalHeight = Math.Min(OverlayMaxHeight(0.94), modalWidth * 0.62);
        modalHeight = Math.Clamp(modalHeight, Math.Min(360, Math.Max(280, winH0 - 64)), Math.Max(280, winH0 - 64));
        double offsetX = 0, offsetY = 0;
        if (_store.AccountFormBounds is { } savedAf &&
            double.IsFinite(savedAf.Width) && double.IsFinite(savedAf.Height) &&
            double.IsFinite(savedAf.OffsetX) && double.IsFinite(savedAf.OffsetY) &&
            savedAf.Width >= AccountFormMinDimension && savedAf.Height >= AccountFormMinDimension)
        {
            modalWidth = Math.Clamp(savedAf.Width, AccountFormMinDimension, Math.Max(AccountFormMinDimension, winW0 - 48));
            modalHeight = Math.Clamp(savedAf.Height, AccountFormMinDimension, Math.Max(AccountFormMinDimension, winH0 - 64));
            double baseLeft0 = Math.Max(0, (winW0 - modalWidth) / 2);
            double minOx0 = -(baseLeft0 + modalWidth - 100);
            offsetX = Math.Clamp(savedAf.OffsetX, minOx0, Math.Max(minOx0, winW0 - 100 - baseLeft0));
            offsetY = Math.Clamp(savedAf.OffsetY, -40, Math.Max(-40, winH0 - 96));
        }
        double resizeMinW = Math.Min(680, Math.Max(280, winW0 - 48));
        double resizeMinH = Math.Min(460, Math.Max(280, winH0 - 64));

        var shell = new Grid();
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        /* Header: title + subtitle, close (X) at the right, divider below. */
        var header = new SwitcherHeaderGrid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(20, 16, 16, 14),
            Background = Pal.Transparent,
        };
        header.UseMoveCursor();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headerTexts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        headerTexts.Children.Add(UiFactory.Text(create ? "Add an account" : "Edit account", 17, Pal.Ink, UiWeight.SemiBold));
        var headerSubtitle = new TextBlock
        {
            Text = "No password needed — sign-ins stay inside this account's own browser profile. Keep passwords in your password manager.",
            FontSize = 12,
            Foreground = Pal.Muted,
            TextWrapping = TextWrapping.Wrap,
        };
        headerTexts.Children.Add(headerSubtitle);
        Grid.SetColumn(headerTexts, 0);
        header.Children.Add(headerTexts);
        var closeBtn = UiFactory.IconButton(Pal, Glyphs.Close, "Close", 32, 16);
        closeBtn.Click += (_, _) => CloseOverlay();
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        ToolTipService.SetToolTip(header, "Drag to move");
        var headerBlock = new StackPanel();
        headerBlock.Children.Add(header);
        headerBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        Grid.SetRow(headerBlock, 0);
        shell.Children.Add(headerBlock);

        /* Body panes: Account | Personal information | Security */
        var accountTab = new StackPanel { Spacing = 16 };
        accountTab.Children.Add(fields);
        accountTab.Children.Add(pictureRow);

        var personalTab = new StackPanel { Spacing = 8 };
        personalTab.Children.Add(profileSection);

        var securityTab = new StackPanel { Spacing = 8 };
        securityTab.Children.Add(passwordSection);

        // No separate "linked accounts" tab: picking a service never
        // connects or signs in to it - on create it only adds the site
        // as an app of the new account (sign-in happens later inside
        // the site, in that account's own WebView2 profile). So the
        // service picker + imports sit at the bottom of the Account
        // tab on create only; edit shows no dead tab (the account's
        // apps are managed from the Apps page).
        if (create)
        {
            var servicesNote = UiFactory.Text(
                "Choosing a service does not connect it: no sign-in happens here. It only adds that site as an app of this account; you sign in later inside the site, in this account's own browser profile.",
                11, Pal.Muted);
            servicesNote.TextWrapping = TextWrapping.Wrap;
            accountTab.Children.Add(servicesNote);
            if (servicesSection is not null) accountTab.Children.Add(servicesSection);
            if (importsGrid is not null) accountTab.Children.Add(importsGrid);
        }

        var tabPanes = new FrameworkElement[] { accountTab, personalTab, securityTab };
        var tabTitles = new[] { "Account", "Personal information", "Security" };
        var tabGlyphs = new[]
        {
            Glyphs.People,
            MaterialIconKind.AccountCard,
            Glyphs.Lock,
        };
        var tabHost = new Grid();
        var navButtons = new Button[tabPanes.Length];
        void SelectTab(int index)
        {
            tabHost.Children.Clear();
            var pane = tabPanes[index];
            tabHost.Children.Add(pane);
            // Panes are added to the tree only on first show, so they
            // missed the whole-dialog Localizer.Apply; translate now.
            Localizer.Apply(pane);
            for (int i = 0; i < navButtons.Length; i++)
            {
                if (navButtons[i] is { } navBtn)
                    navBtn.Background = i == index ? Pal.Hover : Pal.Transparent;
            }
        }
        selectAccountTab = SelectTab;

        Button MakeNavButton(int index)
        {
            var bodyStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            bodyStack.Children.Add(UiFactory.Icon(tabGlyphs[index], 18, Pal.Accent));
            bodyStack.Children.Add(UiFactory.Text(tabTitles[index], 13, Pal.Ink, UiWeight.Medium));
            UiFactory.DisableHitTest(bodyStack);
            var btn = new Button
            {
                Content = bodyStack,
                Background = Pal.Transparent,
                BorderBrush = Pal.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            btn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
            btn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
            btn.Resources["ButtonForegroundPointerOver"] = Pal.Ink;
            btn.Resources["ButtonForegroundPressed"] = Pal.Ink;
            AutomationProperties.SetName(btn, tabTitles[index]);
            ToolTipService.SetToolTip(btn, tabTitles[index]);
            btn.Click += (_, _) => SelectTab(index);
            navButtons[index] = btn;
            return btn;
        }

        var navStack = new StackPanel { Spacing = 2, Padding = new Thickness(12) };
        for (int i = 0; i < tabPanes.Length; i++) navStack.Children.Add(MakeNavButton(i));
        var sidePanel = new Border
        {
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = navStack,
        };
        Grid.SetColumn(sidePanel, 0);

        var bodyScroll = new ScrollViewer
        {
            Content = tabHost,
            Padding = new Thickness(20, 16, 20, 16),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetColumn(bodyScroll, 1);

        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(208) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bodyGrid.Children.Add(sidePanel);
        bodyGrid.Children.Add(bodyScroll);
        Grid.SetRow(bodyGrid, 1);
        shell.Children.Add(bodyGrid);
        SelectTab(0);

        /* Footer: divider, then Cancel + Save pinned at the bottom. */
        var footerRow = new Grid { Padding = new Thickness(20, 12, 20, 16), ColumnSpacing = 12 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(buttons, 1);
        footerRow.Children.Add(buttons);
        var footerBlock = new StackPanel();
        footerBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        footerBlock.Children.Add(footerRow);
        Grid.SetRow(footerBlock, 2);
        shell.Children.Add(footerBlock);

        /* Frame: move by the header, resize from every edge/corner. */
        var cardBorder = OverlayCard(shell, modalWidth);
        cardBorder.Height = modalHeight;
        var frame = new Grid
        {
            Width = modalWidth,
            Height = modalHeight,
            RenderTransform = new TranslateTransform { X = offsetX, Y = offsetY },
        };
        frame.Children.Add(cardBorder);
        _accountFormFrame = frame;
        _accountFormCard = cardBorder;

        void ApplyFrameSize(double w, double h, double ox, double oy)
        {
            frame.Width = w;
            frame.Height = h;
            cardBorder.Width = w;
            cardBorder.Height = h;
            var t = (TranslateTransform)frame.RenderTransform;
            t.X = ox;
            t.Y = oy;
        }

        bool dragging = false;
        double dragStartX = 0, dragStartY = 0, transStartX = 0, transStartY = 0;
        header.PointerPressed += (s, e) =>
        {
            if (SwitcherIsInside(e.OriginalSource as DependencyObject, closeBtn)) return;
            header.CapturePointer(e.Pointer);
            var p = e.GetCurrentPoint(RootGrid);
            dragStartX = p.Position.X;
            dragStartY = p.Position.Y;
            var t = (TranslateTransform)frame.RenderTransform;
            transStartX = t.X;
            transStartY = t.Y;
            dragging = true;
        };
        header.PointerMoved += (s, e) =>
        {
            if (!dragging) return;
            var p = e.GetCurrentPoint(RootGrid);
            double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
            double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
            double cardW = frame.ActualWidth > 0 ? frame.ActualWidth : modalWidth;
            double baseLeft = Math.Max(0, (winW - cardW) / 2);
            var t = (TranslateTransform)frame.RenderTransform;
            t.X = Math.Clamp(transStartX + (p.Position.X - dragStartX), -(baseLeft + cardW - 100), winW - 100 - baseLeft);
            t.Y = Math.Clamp(transStartY + (p.Position.Y - dragStartY), -40, winH - 96);
            e.Handled = true;
        };
        header.PointerReleased += (s, e) =>
        {
            if (!dragging) return;
            dragging = false;
            SaveAccountFormBoundsNow();
            e.Handled = true;
        };
        header.PointerCanceled += (s, e) => { dragging = false; };
        header.PointerCaptureLost += (s, e) => { dragging = false; };

        bool resizing = false;
        bool rWest = false, rEast = false, rNorth = false, rSouth = false;
        double resizeStartX = 0, resizeStartY = 0;
        double edgeLeft0 = 0, edgeTop0 = 0, edgeRight0 = 0, edgeBottom0 = 0;

        void WireGrip(ResizeGripPanel g, bool west, bool east, bool north, bool south)
        {
            g.PointerPressed += (s, e) =>
            {
                if (!e.GetCurrentPoint(g).Properties.IsLeftButtonPressed) return;
                g.CapturePointer(e.Pointer);
                var p = e.GetCurrentPoint(RootGrid);
                resizeStartX = p.Position.X;
                resizeStartY = p.Position.Y;
                rWest = west;
                rEast = east;
                rNorth = north;
                rSouth = south;
                double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
                double w0 = frame.ActualWidth > 0 ? frame.ActualWidth : modalWidth;
                double h0 = frame.ActualHeight > 0 ? frame.ActualHeight : modalHeight;
                var t = (TranslateTransform)frame.RenderTransform;
                edgeLeft0 = (winW - w0) / 2 + t.X;
                edgeTop0 = HostTopMargin + t.Y;
                edgeRight0 = edgeLeft0 + w0;
                edgeBottom0 = edgeTop0 + h0;
                // RTL mirrors Left/Right alignment, so trust the grip's
                // physical side (its center vs the card center).
                try
                {
                    var origin = g.TransformToVisual(RootGrid)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    double gripCenterX = origin.X + g.ActualWidth / 2;
                    double gripCenterY = origin.Y + g.ActualHeight / 2;
                    if (west || east)
                    {
                        bool physWest = gripCenterX < (edgeLeft0 + edgeRight0) / 2;
                        rWest = physWest;
                        rEast = !physWest;
                    }
                    if (north || south)
                    {
                        bool physNorth = gripCenterY < (edgeTop0 + edgeBottom0) / 2;
                        rNorth = physNorth;
                        rSouth = !physNorth;
                    }
                }
                catch { }
                resizing = true;
                e.Handled = true;
            };
            g.PointerMoved += (s, e) =>
            {
                if (!resizing) return;
                var p = e.GetCurrentPoint(RootGrid);
                double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
                double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
                double minW = Math.Min(resizeMinW, Math.Max(280, winW - 48));
                double minH = Math.Min(resizeMinH, Math.Max(280, winH - 64));
                double dx = p.Position.X - resizeStartX;
                double dy = p.Position.Y - resizeStartY;
                double left = edgeLeft0, right = edgeRight0, top = edgeTop0, bottom = edgeBottom0;
                if (rWest) left = Math.Clamp(edgeLeft0 + dx, 8, Math.Max(8, right - minW));
                if (rEast) right = Math.Clamp(edgeRight0 + dx, left + minW, Math.Max(left + minW, winW - 8));
                if (rNorth) top = Math.Clamp(edgeTop0 + dy, 8, Math.Max(8, bottom - minH));
                if (rSouth) bottom = Math.Clamp(edgeBottom0 + dy, top + minH, Math.Max(top + minH, winH - 8));
                double newW = Math.Max(minW, right - left);
                double newH = Math.Max(minH, bottom - top);
                double newOx = left - (winW - newW) / 2;
                double newOy = top - HostTopMargin;
                ApplyFrameSize(newW, newH, newOx, newOy);
                e.Handled = true;
            };
            g.PointerReleased += (s, e) =>
            {
                if (!resizing) return;
                resizing = false;
                SaveAccountFormBoundsNow();
                e.Handled = true;
            };
            g.PointerCanceled += (s, e) => { resizing = false; };
            g.PointerCaptureLost += (s, e) => { resizing = false; };
        }

        ResizeGripPanel MakeGrip(double width, double height, HorizontalAlignment ha,
            VerticalAlignment va, InputSystemCursorShape shape, string name, bool west,
            bool east, bool north, bool south)
        {
            var g = new ResizeGripPanel
            {
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                Background = Pal.Transparent,
            };
            if (width > 0) g.Width = width;
            if (height > 0) g.Height = height;
            g.Children.Add(new Border { Background = Pal.Transparent });
            g.UseResizeCursor(shape);
            AutomationProperties.SetName(g, name);
            ToolTipService.SetToolTip(g, "Resize account dialog");
            frame.Children.Add(g);
            WireGrip(g, west, east, north, south);
            return g;
        }

        MakeGrip(8, 0, HorizontalAlignment.Left, VerticalAlignment.Stretch,
            InputSystemCursorShape.SizeWestEast, "Resize account dialog west", true, false, false, false);
        MakeGrip(8, 0, HorizontalAlignment.Right, VerticalAlignment.Stretch,
            InputSystemCursorShape.SizeWestEast, "Resize account dialog east", false, true, false, false);
        MakeGrip(0, 8, HorizontalAlignment.Stretch, VerticalAlignment.Top,
            InputSystemCursorShape.SizeNorthSouth, "Resize account dialog north", false, false, true, false);
        MakeGrip(0, 8, HorizontalAlignment.Stretch, VerticalAlignment.Bottom,
            InputSystemCursorShape.SizeNorthSouth, "Resize account dialog south", false, false, false, true);
        MakeGrip(16, 16, HorizontalAlignment.Left, VerticalAlignment.Top,
            InputSystemCursorShape.SizeNorthwestSoutheast, "Resize account dialog northwest", true, false, true, false);
        MakeGrip(16, 16, HorizontalAlignment.Right, VerticalAlignment.Top,
            InputSystemCursorShape.SizeNortheastSouthwest, "Resize account dialog northeast", false, true, true, false);
        MakeGrip(16, 16, HorizontalAlignment.Left, VerticalAlignment.Bottom,
            InputSystemCursorShape.SizeNortheastSouthwest, "Resize account dialog southwest", true, false, false, true);

        var gripMark = new TextBlock
        {
            Text = "\u2198",
            FontSize = 14,
            Foreground = Pal.Muted,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 5, 4),
            IsHitTestVisible = false,
        };
        var seGrip = new ResizeGripPanel
        {
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Pal.Transparent,
        };
        seGrip.Children.Add(new Border { Background = Pal.Transparent });
        seGrip.Children.Add(gripMark);
        seGrip.UseResizeCursor(InputSystemCursorShape.SizeNorthwestSoutheast);
        AutomationProperties.SetName(seGrip, "Resize account dialog");
        ToolTipService.SetToolTip(seGrip, "Resize account dialog");
        frame.Children.Add(seGrip);
        WireGrip(seGrip, false, true, false, true);

        OpenOverlay(create ? "account-new" : "account-edit", frame);
        nameBox.Focus(FocusState.Programmatic);
    }

    private Border ImportPanel(ShellColors pal, string title, string subtitle, string chooseLabel, string extension,
        TextBlock status, Func<string, Task> onText, Action onImport)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(UiFactory.Text(title, 13, Pal.Ink, UiWeight.SemiBold));
        var sub = UiFactory.Text(subtitle, 11, Pal.Muted);
        sub.TextWrapping = TextWrapping.Wrap;
        stack.Children.Add(sub);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var chooseBtn = UiFactory.PillButton(pal, chooseLabel, false, 36);
        chooseBtn.Click += async (_, _) =>
        {
            var file = await PickOpenFileAsync(extension, chooseLabel);
            if (file is null) return;
            var text = await Windows.Storage.FileIO.ReadTextAsync(file);
            await onText(text);
            status.Text = file.Name;
        };
        row.Children.Add(chooseBtn);
        status.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(status);
        var importBtn = UiFactory.PillButton(pal, "Import", false, 36);
        importBtn.Click += (_, _) => onImport();
        row.Children.Add(importBtn);
        stack.Children.Add(row);
        return new Border
        {
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 14, 0, 4),
            Child = stack,
        };
    }

    /* --------------------------------------------------------------- Add app form */

    // Add-app form; the optional parameters prefill it for Install-as-app
    // (current page or bookmark), like Chrome's install dialog.
    private void OpenAddApp(string accountId, string? name = null, string? url = null, string? service = null, byte[]? faviconPng = null)
    {
        var account = _store.AccountById(accountId);
        var serviceCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        foreach (var m in ServiceCatalog.All) serviceCombo.Items.Add(Localizer.T(m.Label));
        var serviceIndex = service is null ? -1 : Array.FindIndex(ServiceCatalog.All, m => m.Key == service);
        serviceCombo.SelectedIndex = serviceIndex >= 0 ? serviceIndex : service is not null ? ServiceCatalog.All.Length - 1 : 5; // GitHub default, like the original form
        var nameBox = new AppTextBox { PlaceholderText = "e.g. client-x backend", Text = name ?? "" };
        var urlBox = new AppTextBox { PlaceholderText = "https://…", Text = url ?? "" };
        var notesBox = new AppTextBox { PlaceholderText = "Notes (optional)" };

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        var installing = url is not null;
        root.Children.Add(OverlayHeader(installing ? "Install as app" : "Add app", account is null ? "" : $"for {account.Name}", CloseOverlay));

        // Wizard step 1 (installs) / the whole manual Add-app form.
        var formPanel = new StackPanel { Spacing = 12 };
        var wrap1 = new StackPanel { Spacing = 4 };
        wrap1.Children.Add(UiFactory.Text("Service", 12, Pal.Muted, UiWeight.Medium));
        wrap1.Children.Add(serviceCombo);
        formPanel.Children.Add(wrap1);
        formPanel.Children.Add(UiFactory.Field(Pal, "Project name", nameBox));
        formPanel.Children.Add(UiFactory.Field(Pal, "URL", urlBox));
        formPanel.Children.Add(UiFactory.Field(Pal, "Notes (optional)", notesBox));

        // Install only: where this app lives — on the in-browser Apps page
        // and/or as a Windows shortcut. Both start at the Settings
        // defaults and can be overridden per install; at least one must
        // stay checked (enforced on submit below).
        CheckBox? showInAppsCheck = null;
        CheckBox? windowsShortcutCheck = null;
        if (installing)
        {
            showInAppsCheck = new CheckBox
            {
                Content = "Show in the in-app Apps page",
                IsChecked = _store.Data.Settings.InstallShowInApps,
                FontSize = 13,
                Foreground = Pal.Ink,
            };
            AutomationProperties.SetName(showInAppsCheck, "InstallShowInApps");
            ToolTipService.SetToolTip(showInAppsCheck,
                "Add this app to the Apps page inside Browser UI.");
            windowsShortcutCheck = new CheckBox
            {
                Content = "Create a Windows shortcut (Desktop and Start menu)",
                IsChecked = _store.Data.Settings.InstallCreateWindowsShortcut,
                FontSize = 13,
                Foreground = Pal.Ink,
            };
            AutomationProperties.SetName(windowsShortcutCheck, "InstallCreateWindowsShortcut");
            ToolTipService.SetToolTip(windowsShortcutCheck,
                "Create a Windows shortcut that opens this site in its own app window, without the main Browser UI window.");
            formPanel.Children.Add(showInAppsCheck);
            formPanel.Children.Add(windowsShortcutCheck);
        }

        // Wizard step 3 (installs only): determinate progress over the
        // REAL operations below (fetch icon, save vault row, build the
        // .ico, create the shortcut), each row flipping ○ → ✓/⚠ as its
        // operation completes. A failed icon/shortcut step warns but
        // never rolls back the saved app.
        AppEntry? createdEntry = null;
        var progressPanel = new StackPanel { Spacing = 10, Visibility = Visibility.Collapsed };
        var progressTitle = UiFactory.Text("Installing app", 14, Pal.Ink, UiWeight.SemiBold);
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 6,
            Foreground = Pal.Accent,
            Background = Pal.Omnibox,
        };
        AutomationProperties.SetName(progressBar, "Install progress");
        progressPanel.Children.Add(progressTitle);
        progressPanel.Children.Add(progressBar);
        var stepGlyphs = new List<TextBlock>();
        var stepLabels = new List<TextBlock>();
        foreach (var stepText in new[]
        {
            "Fetching the site icon in high quality",
            "Saving the app to the account vault",
            "Generating the app icon file",
            "Creating the Windows shortcut",
        })
        {
            var glyph = UiFactory.Text("○", 14, Pal.Muted, UiWeight.SemiBold);
            var label = UiFactory.Text(stepText, 13, Pal.Ink);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(glyph);
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            progressPanel.Children.Add(row);
            stepGlyphs.Add(glyph);
            stepLabels.Add(label);
        }
        var finishPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 6, 0, 0),
        };
        var openInstalledBtn = UiFactory.PillButton(Pal, "Open installed app", true, 36);
        openInstalledBtn.Click += (_, _) =>
        {
            var entry = createdEntry;
            CloseOverlay();
            if (entry is not null) LaunchAppAsWindow(entry);
        };
        var doneBtn = UiFactory.PillButton(Pal, "Done", false, 36);
        doneBtn.Click += (_, _) => CloseOverlay();
        finishPanel.Children.Add(openInstalledBtn);
        finishPanel.Children.Add(doneBtn);
        progressPanel.Children.Add(finishPanel);

        // Wizard step 2 (installs only): confirmation screen — laptop
        // illustration, title + explanation, the app identity (live
        // icon/name/host), what will be created, and Back. The main
        // buttons row below stays the Cancel/Install pair.
        var wizardStep = 0;
        Button? submitBtnLive = null;
        var previewEntry = new AppEntry
        {
            AccountId = accountId,
            Service = ServiceCatalog.MatchService(ServiceCatalog.HostOf(url ?? "")) ?? "other",
            Name = name ?? "",
            Url = url ?? "",
            FaviconBase64 = faviconPng is { Length: > 0 } ? Convert.ToBase64String(faviconPng) : null,
        };
        var confirmPanel = new StackPanel { Spacing = 10, Visibility = Visibility.Collapsed };
        var laptop = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Width = 230,
            Height = 108,
            Margin = new Thickness(0, 2, 0, 4),
        };
        var screenBorder = new Border
        {
            Width = 176,
            Height = 94,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Omnibox,
            BorderBrush = Pal.Line,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var screenGrid = new Grid();
        var downloadIcon = UiFactory.Icon(Glyphs.Download, 26, Pal.Accent);
        downloadIcon.HorizontalAlignment = HorizontalAlignment.Center;
        downloadIcon.VerticalAlignment = VerticalAlignment.Center;
        downloadIcon.Margin = new Thickness(0, 0, 0, 14);
        screenGrid.Children.Add(downloadIcon);
        var dock = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
        };
        for (var i = 0; i < 5; i++)
        {
            dock.Children.Add(new Border
            {
                Width = 16,
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Background = i == 2 ? Pal.Accent : Pal.Line,
            });
        }
        screenGrid.Children.Add(dock);
        screenBorder.Child = screenGrid;
        laptop.Children.Add(screenBorder);
        laptop.Children.Add(new Border
        {
            Width = 214,
            Height = 7,
            CornerRadius = new CornerRadius(3),
            Background = Pal.Accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 3),
        });
        confirmPanel.Children.Add(laptop);
        confirmPanel.Children.Add(UiFactory.Text("Install app", 20, Pal.Ink, UiWeight.SemiBold));
        confirmPanel.Children.Add(UiFactory.Text(
            "Access this site in a dedicated window on your computer", 13, Pal.Muted));

        var confirmTileHost = new Border
        {
            Width = 28,
            Height = 28,
            VerticalAlignment = VerticalAlignment.Center,
            Child = UiFactory.ServiceTile(Pal, previewEntry, 28),
        };
        var confirmNameText = UiFactory.Text(previewEntry.Name, 14, Pal.Ink, UiWeight.SemiBold, trim: true);
        var confirmHostText = UiFactory.Text(ServiceCatalog.HostOf(previewEntry.Url), 12, Pal.Muted, trim: true);
        var identityTexts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        identityTexts.Children.Add(confirmNameText);
        identityTexts.Children.Add(confirmHostText);
        var identityRow = new Grid { ColumnSpacing = 10 };
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identityRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        identityRow.Children.Add(confirmTileHost);
        Grid.SetColumn(identityTexts, 1);
        identityRow.Children.Add(identityTexts);
        confirmPanel.Children.Add(identityRow);

        var expTexts = new List<TextBlock>();
        foreach (var line in new[]
        {
            "A shortcut will be created on the Desktop and in the Start menu.",
            "The app will appear on the in-app Apps page.",
            "You can uninstall it any time from Settings, under Installed apps.",
        })
        {
            var check = UiFactory.Text("✓", 13, Pal.Accent, UiWeight.SemiBold);
            var lineText = UiFactory.Text(line, 12, Pal.Muted);
            var expRow = new Grid { ColumnSpacing = 8 };
            expRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            expRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            expRow.Children.Add(check);
            Grid.SetColumn(lineText, 1);
            expRow.Children.Add(lineText);
            confirmPanel.Children.Add(expRow);
            expTexts.Add(lineText);
        }
        var expShortcutText = expTexts[0];
        var expAppsText = expTexts[1];

        var backBtn = UiFactory.PillButton(Pal, "Back", false, 36);
        backBtn.Click += (_, _) =>
        {
            wizardStep = 0;
            confirmPanel.Visibility = Visibility.Collapsed;
            formPanel.Visibility = Visibility.Visible;
            if (submitBtnLive is not null) submitBtnLive.Content = Localizer.T("Next");
        };
        var backRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        backRow.Children.Add(backBtn);
        confirmPanel.Children.Add(backRow);

        root.Children.Add(formPanel);
        root.Children.Add(confirmPanel);
        root.Children.Add(progressPanel);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, installing ? "Next" : "Add app", true, 36);
        submitBtnLive = submitBtn;
        submitBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text) && string.IsNullOrWhiteSpace(urlBox.Text))
            {
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }
            var meta = ServiceCatalog.All[Math.Clamp(serviceCombo.SelectedIndex, 0, ServiceCatalog.All.Length - 1)];
            var rawUrl = urlBox.Text.Trim();
            var normalizedUrl = rawUrl.Length == 0
                ? ""
                : ServiceCatalog.NormalizeAddress(rawUrl, _store.Data.Settings.SearchEngine);

            // Manual "Add app": the quick form, unchanged.
            if (!installing)
            {
                var manualEntry = new AppEntry
                {
                    Id = AppStore.NewId(),
                    AccountId = accountId,
                    Service = meta.Key,
                    Name = string.IsNullOrWhiteSpace(nameBox.Text) ? meta.Label : nameBox.Text.Trim(),
                    Url = normalizedUrl,
                    FaviconBase64 = faviconPng is { Length: > 0 } ? Convert.ToBase64String(faviconPng) : null,
                    Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim(),
                    ShowInApps = true,
                };
                _store.Data.Apps.Add(manualEntry);
                _store.Save();
                CloseOverlay();
                RefreshToolbar();
                RefreshAppsPanelContent();
                if (ActiveTab is { InternalKind: "apps" or "bookmarks" or "home" }) RefreshContentVisibility();
                return;
            }

            if (showInAppsCheck?.IsChecked != true && windowsShortcutCheck?.IsChecked != true)
            {
                showInAppsCheck!.Foreground = Pal.Brush("#B3261E");
                windowsShortcutCheck!.Foreground = Pal.Brush("#B3261E");
                showInAppsCheck.Focus(FocusState.Programmatic);
                return;
            }

            // ---- wizard step 1 -> 2: confirmation screen (identity and
            // consequences refreshed from the current form values).
            if (wizardStep == 0)
            {
                var confirmEntry = new AppEntry
                {
                    AccountId = accountId,
                    Service = meta.Key,
                    Name = string.IsNullOrWhiteSpace(nameBox.Text) ? meta.Label : nameBox.Text.Trim(),
                    Url = normalizedUrl,
                    FaviconBase64 = faviconPng is { Length: > 0 } ? Convert.ToBase64String(faviconPng) : null,
                };
                confirmTileHost.Child = UiFactory.ServiceTile(Pal, confirmEntry, 28);
                confirmNameText.Text = confirmEntry.Name;
                confirmHostText.Text = ServiceCatalog.HostOf(normalizedUrl);
                expShortcutText.Text = windowsShortcutCheck?.IsChecked == true
                    ? Localizer.T("A shortcut will be created on the Desktop and in the Start menu.")
                    : Localizer.T("No Windows shortcut will be created.");
                expAppsText.Text = showInAppsCheck?.IsChecked == true
                    ? Localizer.T("The app will appear on the in-app Apps page.")
                    : Localizer.T("The app will not appear on the in-app Apps page (shortcut only).");
                formPanel.Visibility = Visibility.Collapsed;
                confirmPanel.Visibility = Visibility.Visible;
                wizardStep = 1;
                submitBtn.Content = Localizer.T("Install");
                return;
            }

            // ---- wizard step 3: run the real install operations in
            // order, moving the progress bar only when a step really
            // completes (the short delays just let the UI paint).
            formPanel.Visibility = Visibility.Collapsed;
            confirmPanel.Visibility = Visibility.Collapsed;
            buttons.Visibility = Visibility.Collapsed;
            progressPanel.Visibility = Visibility.Visible;
            _installWizardRunning = true;
            var wantShortcut = windowsShortcutCheck?.IsChecked == true;
            var completedSteps = 0;
            void MarkStep(int index, string glyph, Brush brush)
            {
                stepGlyphs[index].Text = glyph;
                stepGlyphs[index].Foreground = brush;
            }
            async Task AdvanceAsync()
            {
                completedSteps++;
                progressBar.Value = completedSteps * 100.0 / 4;
                await Task.Delay(180);
            }

            // 1) High-resolution site icon (falls back to the tab favicon).
            MarkStep(0, "◐", Pal.Accent);
            string? fetchedFavicon = null;
            try
            {
                var best = await SiteFaviconFetcher.FetchBestAsync(normalizedUrl);
                if (best is not null)
                {
                    var png = await AppShortcut.NormalizePngAsync(best);
                    if (png is not null) fetchedFavicon = Convert.ToBase64String(png);
                    else if (best.Length > 8 && best[0] == 0x89 && best[1] == 0x50)
                        fetchedFavicon = Convert.ToBase64String(best);
                }
            }
            catch { }
            MarkStep(0, fetchedFavicon is not null ? "✓" : "⚠",
                fetchedFavicon is not null ? Pal.Accent : Pal.Brush("#B3261E"));
            await AdvanceAsync();

            // 2) Save the app to the account vault.
            MarkStep(1, "◐", Pal.Accent);
            var entry = new AppEntry
            {
                Id = AppStore.NewId(),
                AccountId = accountId,
                Service = meta.Key,
                Name = string.IsNullOrWhiteSpace(nameBox.Text) ? meta.Label : nameBox.Text.Trim(),
                Url = normalizedUrl,
                FaviconBase64 = fetchedFavicon
                    ?? (faviconPng is { Length: > 0 } ? Convert.ToBase64String(faviconPng) : null),
                Notes = string.IsNullOrWhiteSpace(notesBox.Text) ? null : notesBox.Text.Trim(),
                ShowInApps = showInAppsCheck?.IsChecked == true,
            };
            createdEntry = entry;
            _store.Data.Apps.Add(entry);
            _store.Save();
            MarkStep(1, "✓", Pal.Accent);
            await AdvanceAsync();

            // 3) Multi-size .ico for shortcut / taskbar / tray.
            MarkStep(2, "◐", Pal.Accent);
            string? iconPath = null;
            try { iconPath = await AppShortcut.EnsureIconAsync(entry); } catch { }
            MarkStep(2, iconPath is not null ? "✓" : "⚠",
                iconPath is not null ? Pal.Accent : Pal.Brush("#B3261E"));
            await AdvanceAsync();

            // 4) Windows shortcut (Desktop + Start menu), unless skipped.
            if (wantShortcut)
            {
                MarkStep(3, "◐", Pal.Accent);
                var shortcutOk = false;
                try { shortcutOk = await AppShortcut.TryCreateAsync(entry) is null; } catch { }
                MarkStep(3, shortcutOk ? "✓" : "⚠",
                    shortcutOk ? Pal.Accent : Pal.Brush("#B3261E"));
            }
            else
            {
                stepLabels[3].Text = Localizer.T("Windows shortcut (skipped)");
                MarkStep(3, "✓", Pal.Muted);
            }
            await AdvanceAsync();

            progressBar.Value = 100;
            progressTitle.Text = Localizer.T("Installed");
            finishPanel.Visibility = Visibility.Visible;
            _installWizardRunning = false;
            RefreshToolbar();
            RefreshAppsPanelContent();
            if (entry.ShowInApps && ActiveTab is { InternalKind: "apps" or "bookmarks" or "home" })
                RefreshContentVisibility();
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay("app-new", OverlayCard(root, OverlayWidth(448)));
        nameBox.Focus(FocusState.Programmatic);
    }

    /* --------------------------------------------------- bookmark manager forms */

    private ComboBox BookmarkScopeCombo(Account account, string selectedScopeId, out List<string> scopeIds)
    {
        scopeIds = new List<string> { AppStore.GeneralBookmarksAccountId, account.Id };
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        combo.Items.Add(Localizer.T("Shared (all accounts)"));
        combo.Items.Add(Localizer.F("{0} (this account)", account.Name));
        int index = scopeIds.IndexOf(selectedScopeId);
        combo.SelectedIndex = index >= 0 ? index : 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(combo, "Bookmark scope");
        return combo;
    }

    // Add/edit bookmark form (transient overlay, like OpenAddApp). The
    // folder combo is editable: typing a new "A/B" path creates that
    // folder chain on save. Scope decides where the bookmark lives:
    // shared (global.db, every account) or this account's vault.
    private void OpenBookmarkForm(Account account, BookmarkItem? existing = null,
        string? presetScopeId = null, string? presetFolderId = null)
    {
        string initialScope = existing?.AccountId ?? presetScopeId ?? AppStore.GeneralBookmarksAccountId;
        var scopeCombo = BookmarkScopeCombo(account, initialScope, out var scopeIds);

        var folderEntries = new List<(string Display, string Id)>();
        var folderCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
            IsEditable = true,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(folderCombo, "Bookmark folder");

        string? ResolveExistingFolder(string scopeId, string text)
        {
            string trimmed = text.Trim();
            if (trimmed.Length == 0 || trimmed.Equals("(root)", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals(Localizer.T("(root)"), StringComparison.OrdinalIgnoreCase)) return "";
            // Typed text is a path from the root ("A/B"); dropdown picks are
            // resolved by SelectedIndex at submit (their display is the
            // folder name only, and names can repeat at different depths).
            // Walk an existing chain segment by segment without creating.
            string parentId = "";
            foreach (string segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var match = _store.Data.BookmarkFolders.FirstOrDefault(f =>
                    f.AccountId == scopeId &&
                    string.Equals(f.ParentId ?? "", parentId, StringComparison.Ordinal) &&
                    string.Equals(f.Name, segment, StringComparison.OrdinalIgnoreCase));
                if (match is null) return null;
                parentId = match.Id;
            }
            return parentId;
        }

        void RebuildFolderItems(string scopeId, string keepText)
        {
            folderEntries.Clear();
            folderEntries.Add((Localizer.T("(root)"), ""));
            foreach (var f in _store.Data.BookmarkFolders.Where(f => f.AccountId == scopeId))
                folderEntries.Add((f.Name, f.Id));
            folderCombo.Items.Clear();
            foreach (var (display, _) in folderEntries) folderCombo.Items.Add(display);
            folderCombo.Text = folderEntries.Any(e => string.Equals(e.Display, keepText, StringComparison.OrdinalIgnoreCase))
                ? keepText
                : Localizer.T("(root)");
        }

        string initialFolderId = existing?.FolderId ?? presetFolderId ?? "";
        string initialFolderText = Localizer.T("(root)");
        if (!string.IsNullOrEmpty(initialFolderId))
        {
            var initialFolder = _store.Data.BookmarkFolders.FirstOrDefault(f => f.Id == initialFolderId);
            if (initialFolder is not null) initialFolderText = initialFolder.Name;
        }
        RebuildFolderItems(initialScope, initialFolderText);
        int initialIndex = folderEntries.FindIndex(e => e.Id == initialFolderId);
        if (initialIndex >= 0) folderCombo.SelectedIndex = initialIndex;

        scopeCombo.SelectionChanged += (_, _) =>
        {
            if (scopeCombo.SelectedIndex < 0) return;
            RebuildFolderItems(scopeIds[scopeCombo.SelectedIndex], folderCombo.Text);
        };

        var titleBox = new AppTextBox { PlaceholderText = "Bookmark title", Text = existing?.Title ?? "" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(titleBox, "Bookmark title");
        var urlBox = new AppTextBox { PlaceholderText = "https://…", Text = existing?.Url ?? "" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(urlBox, "Bookmark URL");

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader(existing is null ? "Add bookmark" : "Edit bookmark",
            "Shared = visible in every account", CloseOverlay));
        root.Children.Add(UiFactory.Field(Pal, "Title", titleBox));
        root.Children.Add(UiFactory.Field(Pal, "URL", urlBox));
        var scopeWrap = new StackPanel { Spacing = 4 };
        scopeWrap.Children.Add(UiFactory.Text("Scope", 12, Pal.Muted, UiWeight.Medium));
        scopeWrap.Children.Add(scopeCombo);
        root.Children.Add(scopeWrap);
        var folderWrap = new StackPanel { Spacing = 4 };
        folderWrap.Children.Add(UiFactory.Text("Folder (type a new path like A/B to create it)", 12, Pal.Muted, UiWeight.Medium));
        folderWrap.Children.Add(folderCombo);
        root.Children.Add(folderWrap);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, existing is null ? "Add bookmark" : "Save bookmark", true, 36);
        submitBtn.Click += (_, _) =>
        {
            string scopeId = scopeIds[Math.Clamp(scopeCombo.SelectedIndex, 0, scopeIds.Count - 1)];
            string url = urlBox.Text.Trim();
            if (url.Length > 0 && !url.Contains("://")) url = "https://" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                urlBox.BorderBrush = Pal.Brush("#B3261E");
                urlBox.Focus(FocusState.Programmatic);
                return;
            }

            string? existingFolderId = null;
            int pickedIndex = folderCombo.SelectedIndex;
            if (pickedIndex >= 0 && pickedIndex < folderEntries.Count &&
                string.Equals(folderEntries[pickedIndex].Display.Trim(), folderCombo.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                existingFolderId = folderEntries[pickedIndex].Id;
            }
            else
            {
                existingFolderId = ResolveExistingFolder(scopeId, folderCombo.Text);
            }
            if (existingFolderId is not null &&
                _store.Data.Bookmarks.Any(b =>
                    b.AccountId == scopeId &&
                    (b.FolderId ?? "") == existingFolderId &&
                    b.Url == url &&
                    (existing is null || b.Id != existing.Id)))
            {
                folderCombo.BorderBrush = Pal.Brush("#B3261E");
                folderCombo.Focus(FocusState.Programmatic);
                return;
            }
            string folderId = existingFolderId ?? _store.EnsureBookmarkFolderPath(scopeId, folderCombo.Text);

            string title = titleBox.Text.Trim();
            if (title.Length == 0) title = ServiceCatalog.HostOf(url);

            if (existing is null)
            {
                _store.Data.Bookmarks.Add(new BookmarkItem
                {
                    Id = AppStore.NewId(),
                    AccountId = scopeId,
                    Title = title,
                    Url = url,
                    FolderId = folderId,
                });
            }
            else
            {
                existing.AccountId = scopeId;
                existing.Title = title;
                existing.Url = url;
                existing.FolderId = folderId;
            }
            _store.Save();
            CloseOverlay();
            RefreshContentVisibility();
            RefreshToolbar();
            RefreshBookmarksPanelContent();
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay(existing is null ? "bookmark-new" : "bookmark-edit", OverlayCard(root, OverlayWidth(448)));
        titleBox.Focus(FocusState.Programmatic);
    }

    // Create/rename folder form. Renaming changes only this folder's name
    // (children and bookmarks follow through their parent ids).
    private void OpenBookmarkFolderForm(Account account, BookmarkFolder? existing = null)
    {
        bool creating = existing is null;
        string scopeId = existing?.AccountId ?? AppStore.GeneralBookmarksAccountId;
        var scopeCombo = BookmarkScopeCombo(account, scopeId, out var scopeIds);
        scopeCombo.IsEnabled = creating;

        var parentEntries = new List<(string Display, string Id)>();
        var parentCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
            IsEnabled = creating,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(parentCombo, "Parent folder");

        void RebuildParents(string forScope)
        {
            parentEntries.Clear();
            parentEntries.Add((Localizer.T("(root)"), ""));
            foreach (var f in _store.Data.BookmarkFolders.Where(f => f.AccountId == forScope))
                parentEntries.Add((f.Name, f.Id));
            parentCombo.Items.Clear();
            foreach (var (display, _) in parentEntries) parentCombo.Items.Add(display);
            parentCombo.SelectedIndex = 0;
        }
        RebuildParents(scopeId);
        scopeCombo.SelectionChanged += (_, _) =>
        {
            if (scopeCombo.SelectedIndex >= 0) RebuildParents(scopeIds[scopeCombo.SelectedIndex]);
        };

        var nameBox = new AppTextBox { PlaceholderText = "Folder name", Text = existing?.Name ?? "" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(nameBox, "Folder name");

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader(creating ? "New folder" : "Rename folder",
            creating ? "Shared = visible in every account" : existing!.Name, CloseOverlay));
        root.Children.Add(UiFactory.Field(Pal, "Name", nameBox));
        if (creating)
        {
            var scopeWrap = new StackPanel { Spacing = 4 };
            scopeWrap.Children.Add(UiFactory.Text("Scope", 12, Pal.Muted, UiWeight.Medium));
            scopeWrap.Children.Add(scopeCombo);
            root.Children.Add(scopeWrap);
            var parentWrap = new StackPanel { Spacing = 4 };
            parentWrap.Children.Add(UiFactory.Text("Parent folder", 12, Pal.Muted, UiWeight.Medium));
            parentWrap.Children.Add(parentCombo);
            root.Children.Add(parentWrap);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, creating ? "Create folder" : "Rename folder", true, 36);
        submitBtn.Click += (_, _) =>
        {
            string name = nameBox.Text.Trim();
            if (name.Length == 0 || name.Contains('/') || name.Contains('\\'))
            {
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }
            string targetScope = creating
                ? scopeIds[Math.Clamp(scopeCombo.SelectedIndex, 0, scopeIds.Count - 1)]
                : scopeId;
            string parentId = creating
                ? parentEntries[Math.Clamp(parentCombo.SelectedIndex, 0, parentEntries.Count - 1)].Id
                : existing!.ParentId ?? "";
            bool clash = _store.Data.BookmarkFolders.Any(f =>
                f.AccountId == targetScope &&
                string.Equals(f.ParentId ?? "", parentId, StringComparison.Ordinal) &&
                string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) &&
                (existing is null || f.Id != existing.Id));
            if (clash)
            {
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }

            if (creating)
            {
                _store.Data.BookmarkFolders.Add(new BookmarkFolder
                {
                    Id = AppStore.NewId(),
                    AccountId = targetScope,
                    ParentId = parentId,
                    Name = name,
                });
            }
            else
            {
                existing!.Name = name;
            }
            _store.Save();
            CloseOverlay();
            RefreshContentVisibility();
            RefreshBookmarksPanelContent();
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay(creating ? "bookmark-folder-new" : "bookmark-folder-edit", OverlayCard(root, OverlayWidth(448)));
        nameBox.Focus(FocusState.Programmatic);
        if (!creating)
        {
            nameBox.SelectAll();
        }
    }

    private void ConfirmDeleteBookmarkFolder(Account account, BookmarkFolder folder)
    {
        var all = _store.Data.BookmarkFolders.Where(f => f.AccountId == folder.AccountId).ToList();
        var doomed = new HashSet<string>(StringComparer.Ordinal) { folder.Id };
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var f in all)
            {
                if (!doomed.Contains(f.Id) && doomed.Contains(f.ParentId ?? "")) { doomed.Add(f.Id); grew = true; }
            }
        }
        int bookmarkCount = _store.Data.Bookmarks.Count(b =>
            b.AccountId == folder.AccountId && doomed.Contains(b.FolderId ?? ""));
        int subCount = doomed.Count - 1;
        string name = folder.Name;

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader("Delete folder", name, CloseOverlay));
        var body = UiFactory.Text(
            $"Delete \u201C{name}\u201D and everything in it " +
            $"({bookmarkCount} {(bookmarkCount == 1 ? "bookmark" : "bookmarks")}, " +
            $"{subCount} {(subCount == 1 ? "subfolder" : "subfolders")})? This cannot be undone.",
            13, Pal.Ink);
        body.TextWrapping = TextWrapping.Wrap;
        body.IsHitTestVisible = true;
        root.Children.Add(body);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, "Delete folder", true, 36);
        submitBtn.Click += (_, _) =>
        {
            _store.Data.BookmarkFolders.RemoveAll(f => doomed.Contains(f.Id));
            _store.Data.Bookmarks.RemoveAll(b =>
                b.AccountId == folder.AccountId && doomed.Contains(b.FolderId ?? ""));
            _store.Save();
            CloseOverlay();
            RefreshContentVisibility();
            RefreshToolbar();
            RefreshBookmarksPanelContent();
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay("bookmark-folder-delete", OverlayCard(root, OverlayWidth(448)));
    }
}
