using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// The history page (app://history) in the shape of Chrome's history
// manager (chrome://history): a search field, a from/to date filter
// and a sort selector on top, then one page of visits as flat rows
// grouped by day (newest/oldest sorts) or as one flat list (title/site
// sorts) — with real pagination below (previous/next, page numbers and
// a page size), so the full history is never rendered at once. Every
// row opens its page on click and carries a ⋮ menu (Open / Copy URL /
// Remove from history); rows can be ticked for a bulk delete, and
// clearing by time range goes through its own modal. Search, sort,
// date range, page and selection live in fields so the list can
// rebuild in place around them (the search box keeps focus and caret);
// any filter/sort change returns to page 1.
public sealed partial class MainWindow
{
    private string _historyQuery = "";
    private string _historySort = "newest"; // newest|oldest|title-asc|title-desc|site-asc|site-desc
    // Pagination (session-scoped, like the query/sort): the page being
    // shown and how many entries it holds. Only that page's rows are
    // built, so a full history never renders at once.
    private int _historyPage = 1;
    private int _historyPageSize = 25;
    // Inclusive from/to day bounds for the date-range filter; null
    // bound = open side. Entries without a recorded instant cannot be
    // placed in a period, so any bound hides them.
    private DateTimeOffset? _historyFromDate;
    private DateTimeOffset? _historyToDate;
    // Rows ticked for "Delete selected" (session-scoped, like the
    // query/sort; pruned to this account's rows on every build).
    private readonly HashSet<string> _historySelectedIds = new(StringComparer.Ordinal);

    private static readonly (string Key, string Label)[] HistorySorts =
    {
        ("newest", "Newest first"),
        ("oldest", "Oldest first"),
        ("title-asc", "Title A-Z"),
        ("title-desc", "Title Z-A"),
        ("site-asc", "Site A-Z"),
        ("site-desc", "Site Z-A"),
    };

    // Clear-browsing-data ranges by age (null span = all time). Rows
    // recorded before visited_at_utc existed have no instant, so only
    // "All time" includes them.
    private static readonly (string Key, string Label, TimeSpan? Span)[] HistoryClearRanges =
    {
        ("last-hour", "Last hour", TimeSpan.FromHours(1)),
        ("last-day", "Last 24 hours", TimeSpan.FromDays(1)),
        ("last-week", "Last 7 days", TimeSpan.FromDays(7)),
        ("last-4-weeks", "Last 4 weeks", TimeSpan.FromDays(28)),
        ("all", "All time", null),
    };

    // Selection identity: the row id, with a URL-based fallback for
    // imported rows that carry none (URLs are de-duplicated per account).
    private static string HistoryKeyOf(RecentItem item) =>
        !string.IsNullOrWhiteSpace(item.Id)
            ? item.Id
            : "url\u001f" + item.AccountId + "\u001f" + item.Url;

    private static DateTimeOffset? HistoryVisitedAt(RecentItem item) =>
        DateTimeOffset.TryParse(item.VisitedAtUtc, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var visited)
            ? visited
            : null;

    private static CultureInfo HistoryCulture =>
        Localizer.IsArabic ? CultureInfo.GetCultureInfo("ar") : CultureInfo.InvariantCulture;

    // Day heading for one entry: Today / Yesterday / a full date from
    // its instant, or the legacy When label for older rows.
    private static string HistoryGroupLabel(RecentItem item, DateTimeOffset? visited)
    {
        if (visited is { } stamp)
        {
            var local = stamp.ToLocalTime().Date;
            var today = DateTime.Today;
            if (local == today) return Localizer.T("Today");
            if (local == today.AddDays(-1)) return Localizer.T("Yesterday");
            return local.ToString("dddd, MMMM d, yyyy", HistoryCulture);
        }
        return item.When is "Today" or "Yesterday" or "Last week"
            ? Localizer.T(item.When)
            : item.When;
    }

    // Right-hand time of a row: the visit time of day, or the legacy
    // When label for rows recorded before instants existed.
    private static string HistoryTimeLabel(RecentItem item, DateTimeOffset? visited)
    {
        if (visited is { } stamp)
            return stamp.ToLocalTime().ToString("h:mm tt", HistoryCulture);
        return item.When is "Today" or "Yesterday" or "Last week"
            ? Localizer.T(item.When)
            : item.When;
    }

    private FrameworkElement BuildHistoryPage(Account account)
    {
        // Prune ticks left over from another account / deleted rows.
        var ownKeys = new HashSet<string>(
            _store.Data.Recent.Where(r => r.AccountId == account.Id).Select(HistoryKeyOf),
            StringComparer.Ordinal);
        _historySelectedIds.RemoveWhere(k => !ownKeys.Contains(k));
        int total = ownKeys.Count;

        var root = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };

        // Declared up front: the local helpers below capture them, so
        // they must be assigned before the first handler using them.
        TextBox searchBox = null!;
        ComboBox sortCombo = null!;
        CalendarDatePicker fromPicker = null!;
        CalendarDatePicker toPicker = null!;
        Button clearDatesButton = null!;
        TextBlock dateRangeHint = null!;
        ScrollViewer? pageScroll = null;
        bool syncingDatePickers = false;
        CheckBox selectAllCheck = null!;
        TextBlock selectionCountText = null!;
        TextBlock visitsChipText = null!;
        Button deleteSelectedButton = null!;
        var listHost = new StackPanel { Spacing = 0, Margin = new Thickness(0, 16, 0, 0) };
        var cardChecks = new Dictionary<string, CheckBox>(StringComparer.Ordinal);
        bool syncingChecks = false;

        /* ------------------------------------------------------------ header */
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text("History", 24, Pal.Ink, UiWeight.SemiBold));
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        visitsChipText = UiFactory.Text(Localizer.F("{0} visits", total), 11, Pal.Muted);
        chips.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 2, 8, 3),
            Background = Pal.Hover,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = visitsChipText,
        });
        titles.Children.Add(chips);
        header.Children.Add(titles);
        var clearDataButton = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger),
            "Clear browsing data", 38, "Clear browsing data",
            () => ConfirmClearHistoryByRange(account.Id, RebuildList));
        Grid.SetColumn(clearDataButton, 1);
        clearDataButton.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(clearDataButton);
        root.Children.Add(header);
        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 16, 0, 0) });

        /* ------------------------------------------------------------ sorting/filtering */

        // This account's visits after the page query and sort choice.
        // Stored order is newest-first (RecordHistory inserts at 0), so
        // rows without an instant keep that order around stamped ones.
        List<(RecentItem Item, int Index, DateTimeOffset? Visited)> ListedEntries()
        {
            var entries = _store.Data.Recent
                .Where(r => r.AccountId == account.Id)
                .Select((r, i) => (Item: r, Index: i, Visited: HistoryVisitedAt(r)))
                .ToList();
            string query = _historyQuery.Trim();
            if (query.Length > 0)
                entries = entries.Where(e =>
                    $"{e.Item.Title} {e.Item.Url}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

            // From/to day filter (inclusive both ends, by local visit
            // day). Any bound hides unstamped legacy rows: they have no
            // day to compare against the period.
            if (_historyFromDate is not null || _historyToDate is not null)
            {
                entries = entries.Where(e =>
                {
                    if (e.Visited is not { } visited) return false;
                    var localDay = visited.ToLocalTime().Date;
                    if (_historyFromDate is not null && localDay < _historyFromDate.Value.Date) return false;
                    if (_historyToDate is not null && localDay > _historyToDate.Value.Date) return false;
                    return true;
                }).ToList();
            }

            string TitleOf((RecentItem Item, int Index, DateTimeOffset? Visited) e) =>
                string.IsNullOrWhiteSpace(e.Item.Title) ? ServiceCatalog.HostOf(e.Item.Url) : e.Item.Title;

            switch (_historySort)
            {
                case "oldest":
                    entries.Sort((a, b) =>
                    {
                        // Both stamped: by instant. Either unstamped: the
                        // stored order (newest-first) reversed, so legacy
                        // rows keep their real place among stamped ones.
                        if (a.Visited is { } av && b.Visited is { } bv)
                        {
                            int byTime = av.CompareTo(bv);
                            if (byTime != 0) return byTime;
                        }
                        return b.Index.CompareTo(a.Index);
                    });
                    break;
                case "title-asc":
                    entries = entries
                        .OrderBy(e => TitleOf(e), StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => e.Index).ToList();
                    break;
                case "title-desc":
                    entries = entries
                        .OrderByDescending(e => TitleOf(e), StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => e.Index).ToList();
                    break;
                case "site-asc":
                    entries = entries
                        .OrderBy(e => ServiceCatalog.HostOf(e.Item.Url), StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => TitleOf(e), StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => e.Index).ToList();
                    break;
                case "site-desc":
                    entries = entries
                        .OrderByDescending(e => ServiceCatalog.HostOf(e.Item.Url), StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => TitleOf(e), StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => e.Index).ToList();
                    break;
                default: // newest
                    entries.Sort((a, b) =>
                    {
                        if (a.Visited is { } av && b.Visited is { } bv)
                        {
                            int byTime = bv.CompareTo(av);
                            if (byTime != 0) return byTime;
                        }
                        return a.Index.CompareTo(b.Index);
                    });
                    break;
            }
            return entries;
        }

        int HistoryPageCount(int count) =>
            Math.Max(1, (count + _historyPageSize - 1) / _historyPageSize);

        // The slice of the filtered/sorted list the current page shows;
        // clamps the page back into range after deletions or a smaller
        // filter result (e.g. deleting the last rows of the last page).
        List<(RecentItem Item, int Index, DateTimeOffset? Visited)> PageSlice(
            List<(RecentItem Item, int Index, DateTimeOffset? Visited)> listed, out int totalPages)
        {
            totalPages = HistoryPageCount(listed.Count);
            _historyPage = Math.Clamp(_historyPage, 1, totalPages);
            return listed.Skip((_historyPage - 1) * _historyPageSize).Take(_historyPageSize).ToList();
        }

        void GoToHistoryPage(int page)
        {
            _historyPage = page;
            RebuildList();
            if (pageScroll is not null)
                RootGrid.DispatcherQueue.TryEnqueue(() => pageScroll?.ChangeView(0, 0, null, true));
        }

        void UpdateSelectionUi()
        {
            int selected = _historySelectedIds.Count;
            selectionCountText.Text = selected > 0 ? Localizer.F("{0} selected", selected) : "";
            selectionCountText.Visibility = selected > 0 ? Visibility.Visible : Visibility.Collapsed;
            deleteSelectedButton.IsEnabled = selected > 0;
            deleteSelectedButton.Opacity = selected > 0 ? 1 : 0.4;

            // "Select all" scopes to the page on screen (ticks on other
            // pages stay ticked and still count above). The header chip
            // counts the filtered list, so search/date filters show
            // their effect there too.
            var listed = ListedEntries();
            visitsChipText.Text = Localizer.F("{0} visits", listed.Count);
            var pageEntries = PageSlice(listed, out _);
            int pageSelected = pageEntries.Count(e => _historySelectedIds.Contains(HistoryKeyOf(e.Item)));
            syncingChecks = true;
            selectAllCheck.IsChecked = pageEntries.Count == 0 || pageSelected == 0 ? false
                : pageSelected == pageEntries.Count ? true : null;
            selectAllCheck.IsEnabled = pageEntries.Count > 0;
            syncingChecks = false;
        }

        // Removes rows (single tick, selection, or a clear range) and
        // rebuilds the list in place, keeping search/sort/selection UI.
        void DeleteHistoryItems(List<RecentItem> doomed)
        {
            if (doomed.Count == 0) return;
            var doomedObjects = new HashSet<RecentItem>(doomed);
            var doomedKeys = new HashSet<string>(doomed.Select(HistoryKeyOf), StringComparer.Ordinal);
            _store.Data.Recent.RemoveAll(r => doomedObjects.Contains(r));
            _historySelectedIds.RemoveWhere(doomedKeys.Contains);
            _store.Save();
            RebuildList();
        }

        MenuFlyout BuildRowMenu(RecentItem item)
        {
            var captured = item;
            var title = string.IsNullOrWhiteSpace(captured.Title) ? captured.Url : captured.Title;
            var flyout = new MenuFlyout();
            var open = new MenuFlyoutItem { Text = "Open" };
            open.Click += (_, _) => NavigateFromAddressInput(captured.Url);
            flyout.Items.Add(open);
            var copy = new MenuFlyoutItem { Text = "Copy URL" };
            copy.Click += (_, _) =>
            {
                var pkg = new DataPackage();
                pkg.SetText(captured.Url);
                Clipboard.SetContent(pkg);
            };
            flyout.Items.Add(copy);
            flyout.Items.Add(new MenuFlyoutSeparator());
            var remove = new MenuFlyoutItem { Text = "Remove from history", Foreground = Pal.Danger };
            remove.Click += (_, _) => DeleteHistoryItems(new List<RecentItem> { captured });
            flyout.Items.Add(remove);
            AutomationProperties.SetName(flyout, $"More actions for {title}");
            Localizer.Apply(flyout);
            return flyout;
        }

        // One Chrome-style row: tick, site icon, title over host, visit
        // time, and the ⋮ menu. Rows live inside one card per day group.
        FrameworkElement HistoryRow(RecentItem item, DateTimeOffset? visited)
        {
            var captured = item;
            var capturedUrl = item.Url;
            var title = string.IsNullOrWhiteSpace(item.Title) ? capturedUrl : item.Title;
            var host = ServiceCatalog.HostOf(capturedUrl);

            var selectCheck = BmMakeCheckBox(null);
            selectCheck.IsChecked = _historySelectedIds.Contains(HistoryKeyOf(captured));
            selectCheck.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(selectCheck, $"Select {title}");
            ToolTipService.SetToolTip(selectCheck, "Select history entry");
            selectCheck.Checked += (_, _) =>
            {
                if (syncingChecks) return;
                _historySelectedIds.Add(HistoryKeyOf(captured));
                UpdateSelectionUi();
            };
            selectCheck.Unchecked += (_, _) =>
            {
                if (syncingChecks) return;
                _historySelectedIds.Remove(HistoryKeyOf(captured));
                UpdateSelectionUi();
            };
            cardChecks[HistoryKeyOf(captured)] = selectCheck;

            // Site icon: the installed app's captured favicon for this
            // host when there is one, else the site's own favicon over
            // the title's initial letter (hidden once it has opened).
            string initial = "\u2022";
            foreach (var ch in title)
                if (char.IsLetterOrDigit(ch)) { initial = char.ToUpperInvariant(ch).ToString(); break; }
            var initialText = new TextBlock
            {
                Text = initial,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Pal.Accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var capturedApp = _store.Data.Apps.FirstOrDefault(a =>
                !string.IsNullOrEmpty(a.FaviconBase64) && ServiceCatalog.HostOf(a.Url) == host);
            FrameworkElement tile;
            if (capturedApp is not null)
            {
                tile = UiFactory.ServiceTile(Pal, capturedApp, 32);
                tile.VerticalAlignment = VerticalAlignment.Center;
            }
            else
            {
                var tileHost = new Grid();
                tileHost.Children.Add(initialText);
                if (Uri.TryCreate(capturedUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                {
                    var favicon = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
                    {
                        UriSource = new Uri($"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(host)}&sz=64"),
                        DecodePixelWidth = 64,
                    };
                    var faviconImage = new Image
                    {
                        Source = favicon,
                        Width = 18,
                        Height = 18,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0,
                        IsHitTestVisible = false,
                    };
                    favicon.ImageOpened += (_, _) =>
                    {
                        initialText.Visibility = Visibility.Collapsed;
                        faviconImage.Opacity = 1;
                    };
                    favicon.ImageFailed += (_, _) => faviconImage.Visibility = Visibility.Collapsed;
                    tileHost.Children.Add(faviconImage);
                }
                tile = new Border
                {
                    Width = 32,
                    Height = 32,
                    CornerRadius = new CornerRadius(8),
                    Background = Pal.Hover,
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = tileHost,
                };
            }

            var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(UiFactory.Text(title, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
            texts.Children.Add(UiFactory.Text(host, 12, Pal.Muted, trim: true));

            var timeText = UiFactory.Text(HistoryTimeLabel(captured, visited), 12, Pal.Muted, trim: true);
            timeText.VerticalAlignment = VerticalAlignment.Center;

            var moreButton = UiFactory.IconButton(Pal, MaterialIconKind.DotsVertical,
                $"More actions for {title}", 30, 16);
            moreButton.VerticalAlignment = VerticalAlignment.Center;
            moreButton.Flyout = BuildRowMenu(captured);

            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(8, 8, 4, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(selectCheck);
            Grid.SetColumn(tile, 1);
            row.Children.Add(tile);
            Grid.SetColumn(texts, 2);
            row.Children.Add(texts);
            Grid.SetColumn(timeText, 3);
            row.Children.Add(timeText);
            Grid.SetColumn(moreButton, 4);
            row.Children.Add(moreButton);

            var surface = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Pal.Transparent,
                Child = row,
            };
            surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
            surface.PointerExited += (_, _) => surface.Background = Pal.Transparent;
            AutomationProperties.SetName(surface, title);
            ToolTipService.SetToolTip(surface, title == capturedUrl ? capturedUrl : $"{title} · {capturedUrl}");
            surface.PointerPressed += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
                NavigateFromAddressInput(capturedUrl);
            };
            return surface;
        }

        Border HistoryCard(List<(RecentItem Item, int Index, DateTimeOffset? Visited)> entries)
        {
            var body = new StackPanel { Spacing = 0, Padding = new Thickness(6, 4, 6, 4) };
            for (int i = 0; i < entries.Count; i++)
            {
                body.Children.Add(HistoryRow(entries[i].Item, entries[i].Visited));
                if (i < entries.Count - 1)
                    body.Children.Add(new Border
                    {
                        Height = 1,
                        Background = Pal.LineSoft,
                        Margin = new Thickness(52, 0, 10, 0),
                    });
            }
            return new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = Pal.Surface,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = body,
            };
        }

        void AddHistoryEmptyState(string text)
        {
            var body = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var icon = UiFactory.Icon(Glyphs.History, 30, Pal.SoftText);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            body.Children.Add(icon);
            var label = UiFactory.Text(text, 13, Pal.Muted);
            label.TextWrapping = TextWrapping.Wrap;
            label.MaxWidth = 520;
            label.TextAlignment = TextAlignment.Center;
            label.HorizontalAlignment = HorizontalAlignment.Center;
            body.Children.Add(label);
            listHost.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = Pal.Surface,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                MinHeight = 240,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = body,
            });
        }

        // Pagination bar under the list: page info + page size on the
        // start side, previous/next and numbered buttons (windowed
        // around the current page when there are many) on the end side.
        FrameworkElement BuildPaginationBar(int totalPages)
        {
            var bar = new Grid { Margin = new Thickness(0, 18, 0, 0), ColumnSpacing = 12 };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var pageSizeCombo = new ComboBox
            {
                Width = 86,
                Height = 34,
                CornerRadius = new CornerRadius(10),
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                BorderBrush = Pal.Line,
                VerticalAlignment = VerticalAlignment.Center,
            };
            int[] pageSizes = { 25, 50, 100 };
            foreach (int size in pageSizes) pageSizeCombo.Items.Add(size.ToString());
            int sizeIndex = Array.IndexOf(pageSizes, _historyPageSize);
            if (sizeIndex < 0)
            {
                _historyPageSize = pageSizes[0];
                sizeIndex = 0;
            }
            pageSizeCombo.SelectedIndex = sizeIndex;
            AutomationProperties.SetName(pageSizeCombo, Localizer.T("Per page"));
            ToolTipService.SetToolTip(pageSizeCombo, Localizer.T("Per page"));
            pageSizeCombo.SelectionChanged += (_, _) =>
            {
                int selected = pageSizeCombo.SelectedIndex;
                if (selected < 0 || selected >= pageSizes.Length) return;
                if (pageSizes[selected] == _historyPageSize) return;
                _historyPageSize = pageSizes[selected];
                GoToHistoryPage(1);
            };

            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var info = UiFactory.Text(Localizer.F("Page {0} of {1}", _historyPage, totalPages), 12, Pal.Muted);
            info.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(info);
            var perPageLabel = UiFactory.Text("Per page", 12, Pal.Muted, UiWeight.Medium);
            perPageLabel.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(perPageLabel);
            left.Children.Add(pageSizeCombo);
            bar.Children.Add(left);

            Button PageNumberButton(int page)
            {
                bool current = page == _historyPage;
                var button = new Button
                {
                    Content = UiFactory.Text(page.ToString(), 12, current ? Pal.OnAccent : Pal.Ink, UiWeight.Medium),
                    MinWidth = 36,
                    Height = 32,
                    Padding = new Thickness(6, 0, 6, 0),
                    CornerRadius = new CornerRadius(16),
                    BorderThickness = new Thickness(0),
                    Background = current ? Pal.Accent : Pal.Omnibox,
                    Foreground = current ? Pal.OnAccent : Pal.Ink,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !current,
                };
                string name = Localizer.F("Go to page {0}", page);
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, name);
                button.Click += (_, _) => GoToHistoryPage(page);
                return button;
            }

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var prevButton = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Back, 14, Pal.Muted),
                "Previous", 32, "Previous", () => GoToHistoryPage(_historyPage - 1));
            prevButton.IsEnabled = _historyPage > 1;
            prevButton.Opacity = _historyPage > 1 ? 1 : 0.4;
            right.Children.Add(prevButton);

            IEnumerable<int> pageNumbers;
            if (totalPages <= 7)
            {
                pageNumbers = Enumerable.Range(1, totalPages);
            }
            else
            {
                var wanted = new SortedSet<int> { 1, totalPages, _historyPage - 1, _historyPage, _historyPage + 1 };
                wanted.RemoveWhere(p => p < 1 || p > totalPages);
                pageNumbers = wanted;
            }
            int? previousShown = null;
            foreach (int page in pageNumbers)
            {
                if (previousShown is { } before && page - before > 1)
                {
                    var ellipsis = UiFactory.Text("\u2026", 12, Pal.Muted);
                    ellipsis.Width = 20;
                    ellipsis.TextAlignment = TextAlignment.Center;
                    ellipsis.VerticalAlignment = VerticalAlignment.Center;
                    right.Children.Add(ellipsis);
                }
                right.Children.Add(PageNumberButton(page));
                previousShown = page;
            }

            var nextButton = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Forward, 14, Pal.Muted),
                "Next", 32, "Next", () => GoToHistoryPage(_historyPage + 1));
            nextButton.IsEnabled = _historyPage < totalPages;
            nextButton.Opacity = _historyPage < totalPages ? 1 : 0.4;
            right.Children.Add(nextButton);

            Grid.SetColumn(right, 1);
            bar.Children.Add(right);
            return bar;
        }

        // Rebuilds only the list under the (stable) header/search/tools,
        // so filtering and ticking never lose focus or scroll the page.
        void RebuildList()
        {
            listHost.Children.Clear();
            cardChecks.Clear();
            int accountTotal = _store.Data.Recent.Count(r => r.AccountId == account.Id);
            if (accountTotal == 0)
            {
                AddHistoryEmptyState(Localizer.T("No history yet for this account."));
                UpdateSelectionUi();
                return;
            }
            var listed = ListedEntries();
            if (listed.Count == 0)
            {
                // Say why it is empty: the search text, else the date
                // range (the only other filter that can empty the list).
                string emptyText = _historyQuery.Trim().Length > 0
                    ? Localizer.F("No history matches \u201C{0}\u201D.", _historyQuery.Trim())
                    : Localizer.T("No history in this date range.");
                AddHistoryEmptyState(emptyText);
                UpdateSelectionUi();
                return;
            }

            // Only the current page renders; the rest of the filtered
            // history stays unbuilt behind the pagination bar.
            var pageEntries = PageSlice(listed, out int totalPages);
            bool dateSort = _historySort is "newest" or "oldest";
            if (!dateSort)
            {
                listHost.Children.Add(HistoryCard(pageEntries));
            }
            else
            {
                // Day groups in the order their first entry appears
                // (the sort already ordered the entries inside them). A
                // day split by a page boundary repeats its heading on
                // the next page, with that page's share counted.
                var groups = new List<(string Label, List<(RecentItem Item, int Index, DateTimeOffset? Visited)> Entries)>();
                var byLabel = new Dictionary<string, List<(RecentItem Item, int Index, DateTimeOffset? Visited)>>(StringComparer.Ordinal);
                foreach (var entry in pageEntries)
                {
                    string label = HistoryGroupLabel(entry.Item, entry.Visited);
                    if (!byLabel.TryGetValue(label, out var groupEntries))
                    {
                        groupEntries = new List<(RecentItem Item, int Index, DateTimeOffset? Visited)>();
                        byLabel[label] = groupEntries;
                        groups.Add((label, groupEntries));
                    }
                    groupEntries.Add(entry);
                }
                foreach (var (label, groupEntries) in groups)
                {
                    var heading = new Grid { ColumnSpacing = 8, Margin = new Thickness(4, 18, 4, 8) };
                    heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    heading.Children.Add(UiFactory.Text(label, 14, Pal.Ink, UiWeight.SemiBold));
                    var count = UiFactory.Text(groupEntries.Count.ToString(), 11, Pal.Muted);
                    count.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(count, 1);
                    heading.Children.Add(count);
                    listHost.Children.Add(heading);
                    listHost.Children.Add(HistoryCard(groupEntries));
                }
                // The first heading sits right under the tools row.
                if (listHost.Children.Count > 0 && listHost.Children[0] is FrameworkElement first)
                    first.Margin = new Thickness(4, 0, 4, 8);
            }
            if (totalPages > 1)
            {
                listHost.Children.Add(new Border
                {
                    Height = 1,
                    Background = Pal.LineSoft,
                    Margin = new Thickness(0, 20, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                });
                listHost.Children.Add(BuildPaginationBar(totalPages));
            }
            // Rows are rebuilt in place (search/sort/delete), so the
            // fresh texts get their language here, like the Bookmarks list.
            Localizer.Apply(listHost);
            UpdateSelectionUi();
        }

        /* ------------------------------------------------------------ search */

        searchBox = new AppTextBox
        {
            PlaceholderText = "Search history",
            Text = _historyQuery,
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
        AutomationProperties.SetName(searchBox, "Search history");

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
        searchBox.TextChanged += (_, _) =>
        {
            _historyQuery = searchBox.Text;
            _historyPage = 1;
            RebuildList();
        };
        var searchArea = new Grid { Height = 44, Margin = new Thickness(0, 20, 0, 0) };
        searchArea.Children.Add(searchField);
        root.Children.Add(searchArea);

        /* ------------------------------------------------------------ tools row */

        selectAllCheck = BmMakeCheckBox("Select all");
        selectAllCheck.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(selectAllCheck, "Select all listed history");
        ToolTipService.SetToolTip(selectAllCheck, "Select or clear every history entry listed on this page.");
        selectAllCheck.Checked += (_, _) =>
        {
            if (syncingChecks) return;
            foreach (var entry in PageSlice(ListedEntries(), out _)) _historySelectedIds.Add(HistoryKeyOf(entry.Item));
            UpdateSelectionUi();
        };
        selectAllCheck.Unchecked += (_, _) =>
        {
            if (syncingChecks) return;
            foreach (var entry in PageSlice(ListedEntries(), out _)) _historySelectedIds.Remove(HistoryKeyOf(entry.Item));
            UpdateSelectionUi();
        };

        selectionCountText = UiFactory.Text("", 12, Pal.Muted);
        selectionCountText.VerticalAlignment = VerticalAlignment.Center;
        selectionCountText.Visibility = Visibility.Collapsed;

        deleteSelectedButton = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger),
            "Delete selected", 34, "Delete selected history", () =>
            {
                var doomed = _store.Data.Recent
                    .Where(r => r.AccountId == account.Id && _historySelectedIds.Contains(HistoryKeyOf(r)))
                    .ToList();
                if (doomed.Count == 0) return;
                ConfirmDeleteHistoryItems("Delete selected history",
                    Localizer.F("{0} selected", doomed.Count),
                    "The selected history entries are removed from this account. This cannot be undone.",
                    doomed, DeleteHistoryItems);
            });
        deleteSelectedButton.IsEnabled = false;
        deleteSelectedButton.Opacity = 0.4;

        var toolsLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        toolsLeft.Children.Add(selectAllCheck);
        toolsLeft.Children.Add(selectionCountText);
        toolsLeft.Children.Add(deleteSelectedButton);

        sortCombo = new ComboBox
        {
            Width = 200,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var sort in HistorySorts) sortCombo.Items.Add(Localizer.T(sort.Label));
        int sortIndex = Array.FindIndex(HistorySorts, s => s.Key == _historySort);
        if (sortIndex < 0)
        {
            _historySort = "newest";
            sortIndex = 0;
        }
        sortCombo.SelectedIndex = sortIndex;
        AutomationProperties.SetName(sortCombo, "Sort by");
        ToolTipService.SetToolTip(sortCombo, Localizer.T("Sort by"));
        sortCombo.SelectionChanged += (_, _) =>
        {
            int selected = sortCombo.SelectedIndex;
            _historySort = selected >= 0 && selected < HistorySorts.Length
                ? HistorySorts[selected].Key
                : "newest";
            _historyPage = 1;
            RebuildList();
        };

        var toolsRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        var sortLabel = UiFactory.Text("Sort by", 12, Pal.Muted, UiWeight.Medium);
        sortLabel.VerticalAlignment = VerticalAlignment.Center;
        toolsRight.Children.Add(sortLabel);
        toolsRight.Children.Add(sortCombo);

        /* ------------------------------------------------------------ date range */

        fromPicker = new CalendarDatePicker
        {
            Width = 170,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Surface,
            BorderBrush = Pal.Line,
            Foreground = Pal.Ink,
            PlaceholderText = Localizer.T("From"),
            Date = _historyFromDate,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(fromPicker, Localizer.T("From date"));
        ToolTipService.SetToolTip(fromPicker, Localizer.T("From date"));

        toPicker = new CalendarDatePicker
        {
            Width = 170,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Surface,
            BorderBrush = Pal.Line,
            Foreground = Pal.Ink,
            PlaceholderText = Localizer.T("To"),
            Date = _historyToDate,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toPicker, Localizer.T("To date"));
        ToolTipService.SetToolTip(toPicker, Localizer.T("To date"));

        // Keep from <= to: picking the later bound first swaps the pair
        // (under the syncing guard, so the pickers don't re-enter).
        void SyncDateOrder()
        {
            if (_historyFromDate is { } from && _historyToDate is { } to && from.Date > to.Date)
                (_historyFromDate, _historyToDate) = (to, from);
            syncingDatePickers = true;
            fromPicker.Date = _historyFromDate;
            toPicker.Date = _historyToDate;
            syncingDatePickers = false;
        }

        void UpdateDateRangeUi()
        {
            bool active = _historyFromDate is not null || _historyToDate is not null;
            clearDatesButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            dateRangeHint.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        fromPicker.DateChanged += (_, _) =>
        {
            if (syncingDatePickers) return;
            _historyFromDate = fromPicker.Date;
            SyncDateOrder();
            UpdateDateRangeUi();
            _historyPage = 1;
            RebuildList();
        };
        toPicker.DateChanged += (_, _) =>
        {
            if (syncingDatePickers) return;
            _historyToDate = toPicker.Date;
            SyncDateOrder();
            UpdateDateRangeUi();
            _historyPage = 1;
            RebuildList();
        };

        clearDatesButton = BmMakeButton(false, false,
            UiFactory.Icon(MaterialIconKind.FilterRemove, 14, Pal.Muted), "Clear dates", 34,
            "Clear dates", () =>
            {
                _historyFromDate = null;
                _historyToDate = null;
                syncingDatePickers = true;
                fromPicker.Date = null;
                toPicker.Date = null;
                syncingDatePickers = false;
                UpdateDateRangeUi();
                _historyPage = 1;
                RebuildList();
            });

        var fromLabel = UiFactory.Text("From", 12, Pal.Muted, UiWeight.Medium);
        fromLabel.VerticalAlignment = VerticalAlignment.Center;
        var fromStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        fromStack.Children.Add(fromLabel);
        fromStack.Children.Add(fromPicker);
        var toLabel = UiFactory.Text("To", 12, Pal.Muted, UiWeight.Medium);
        toLabel.VerticalAlignment = VerticalAlignment.Center;
        var toStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toStack.Children.Add(toLabel);
        toStack.Children.Add(toPicker);

        var dateRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(0, 12, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        dateRow.Children.Add(fromStack);
        dateRow.Children.Add(toStack);
        dateRow.Children.Add(clearDatesButton);

        dateRangeHint = UiFactory.Text(
            "Entries without a recorded date are hidden while a date range is set.", 11, Pal.Muted, trim: true);
        dateRangeHint.Margin = new Thickness(0, 6, 0, 0);
        dateRangeHint.Visibility = Visibility.Collapsed;

        UpdateDateRangeUi();
        root.Children.Add(dateRow);
        root.Children.Add(dateRangeHint);

        var toolsRow = new Grid { Margin = new Thickness(0, 14, 0, 0), ColumnSpacing = 12 };
        toolsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolsRow.Children.Add(toolsLeft);
        Grid.SetColumn(toolsRight, 1);
        toolsRow.Children.Add(toolsRight);
        root.Children.Add(toolsRow);

        root.Children.Add(listHost);
        RebuildList();

        Localizer.Apply(root);
        // Centered column (Chrome's list width) that still fills a 13"
        // window: the cap only bites on wide 15.6" windows. Kept in a
        // field so pagination can scroll back to the top of the list.
        pageScroll = PageScroll(root, 980, new Thickness(32, 24, 32, 24));
        return PageShell(pageScroll);
    }

    // Confirmation modal before deleting the selected history entries
    // (mirrors the Bookmarks/Downloads confirmations). The single-row
    // "Remove from history" deletes instantly, like Chrome.
    private void ConfirmDeleteHistoryItems(string title, string subtitle, string message,
        List<RecentItem> doomed, Action<List<RecentItem>>? afterDelete = null)
    {
        if (doomed.Count == 0) return;
        var captured = doomed.ToList();
        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader(title, subtitle, CloseOverlay));
        var body = UiFactory.Text(message, 13, Pal.Ink);
        body.TextWrapping = TextWrapping.Wrap;
        body.IsHitTestVisible = true;
        root.Children.Add(body);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, "Delete", true, 36);
        submitBtn.Click += (_, _) =>
        {
            var doomedObjects = new HashSet<RecentItem>(captured);
            var doomedKeys = new HashSet<string>(captured.Select(HistoryKeyOf), StringComparer.Ordinal);
            _store.Data.Recent.RemoveAll(r => doomedObjects.Contains(r));
            _historySelectedIds.RemoveWhere(doomedKeys.Contains);
            _store.Save();
            CloseOverlay();
            afterDelete?.Invoke(captured);
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay("history-delete", OverlayCard(root, OverlayWidth(448)));
    }

    // Chrome's "Clear browsing data" for history only: pick a time
    // range, see how many entries it covers, then confirm. Rows
    // without a recorded instant are covered by "All time" only.
    private void ConfirmClearHistoryByRange(string accountId, Action afterDelete)
    {
        string RangeKeyFor(int index) =>
            index >= 0 && index < HistoryClearRanges.Length ? HistoryClearRanges[index].Key : "all";

        List<RecentItem> InRange(string rangeKey)
        {
            var span = HistoryClearRanges.First(r => r.Key == rangeKey).Span;
            var mine = _store.Data.Recent.Where(r => r.AccountId == accountId).ToList();
            if (span is null) return mine;
            var cutoff = DateTimeOffset.UtcNow - span.Value;
            return mine.Where(r =>
            {
                var visited = HistoryVisitedAt(r);
                return visited is { } stamp && stamp >= cutoff;
            }).ToList();
        }

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader("Clear browsing data", "History", CloseOverlay));

        var rangeCombo = new ComboBox
        {
            Width = 240,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        foreach (var range in HistoryClearRanges) rangeCombo.Items.Add(Localizer.T(range.Label));
        rangeCombo.SelectedIndex = Array.FindIndex(HistoryClearRanges, r => r.Key == "all");
        AutomationProperties.SetName(rangeCombo, "Time range");
        ToolTipService.SetToolTip(rangeCombo, Localizer.T("Time range"));

        var rangeLabel = UiFactory.Text("Time range", 12, Pal.Muted, UiWeight.Medium);
        var rangeBlock = new StackPanel { Spacing = 6 };
        rangeBlock.Children.Add(rangeLabel);
        rangeBlock.Children.Add(rangeCombo);
        root.Children.Add(rangeBlock);

        var countText = UiFactory.Text("", 13, Pal.Ink);
        countText.TextWrapping = TextWrapping.Wrap;
        countText.IsHitTestVisible = true;
        root.Children.Add(countText);
        var hint = UiFactory.Text("Clearing history only — bookmarks, apps and downloads stay.", 12, Pal.Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(hint);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, "Delete", true, 36);
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        void UpdateCount()
        {
            int count = InRange(RangeKeyFor(rangeCombo.SelectedIndex)).Count;
            countText.Text = Localizer.F("Clear {0} history entries in the selected time range. This cannot be undone.", count);
            submitBtn.IsEnabled = count > 0;
            submitBtn.Opacity = count > 0 ? 1 : 0.4;
        }
        rangeCombo.SelectionChanged += (_, _) => UpdateCount();
        submitBtn.Click += (_, _) =>
        {
            var doomed = InRange(RangeKeyFor(rangeCombo.SelectedIndex));
            if (doomed.Count == 0) return;
            var doomedObjects = new HashSet<RecentItem>(doomed);
            var doomedKeys = new HashSet<string>(doomed.Select(HistoryKeyOf), StringComparer.Ordinal);
            _store.Data.Recent.RemoveAll(r => doomedObjects.Contains(r));
            _historySelectedIds.RemoveWhere(doomedKeys.Contains);
            _store.Save();
            CloseOverlay();
            afterDelete();
        };
        UpdateCount();

        OpenOverlay("history-clear", OverlayCard(root, OverlayWidth(448)));
    }
}
