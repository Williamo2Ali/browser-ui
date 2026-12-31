using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// The bookmarks page (app://bookmarks) as its own partial-class file:
// the manager UI lives here, while its transient add/edit/delete
// forms stay in OverlaysController and persistence in AppStore.
//
// Web-style redesign (logic unchanged):
//  - Page header: title + stats chips on the left, action buttons on the
//    right (Import / New folder / Add bookmark), divider below.
//  - Two full-height columns, Chrome Bookmark Manager style: a folder
//    tree column on the left spanning the whole page height (All bookmarks,
//    then one branch per scope with its nested folders, each row showing
//    its bookmark count and expanding/collapsing independently) and
//    everything else (header/search/tools, then the bookmark cards) in
//    the column on its right. The tree scrolls on its own and
//    replaces the old folder ComboBox: picking a node filters the
//    right pane ("" = everything, a bare scope id = that scope only,
//    "scopeId|folderId" = one folder, its root when folderId is "").
//    A selected folder also lists its subfolders as navigation cards
//    above its own bookmark cards, like Chrome's folder rows.
//  - Search: one rounded field with a search icon and an animated focus ring.
//  - Folder sections: collapsible heading (chevron) with icon tile + name +
//    count, with small icon actions. Cards are built in batches as the page
//    is scrolled, so a big bookmark list opens fast.
//  - Bookmark cards: flat 12px cards in a responsive grid. Hover is slow and
//    smooth (layer fade + 2px lift + actions fade in). It only animates
//    Opacity / RenderTransform on dedicated layers, so it never changes
//    layout and never mutates shared Pal brushes.
//  - Buttons are real Buttons (so IsFromButton keeps working) with a bare
//    template, so no Windows hover/pressed visuals leak through.
// Depends on SwitcherAnimate (SwitchAccountModal.cs, same partial class).
public sealed partial class MainWindow
{
    private string _bookmarksQuery = "";
    // Folder chosen in the page's folder tree: "" = all folders, a bare
    // scope id = that scope only, "scopeId|folderId" = one folder (folderId
    // "" = that scope's root). The first build defaults it to the active
    // account's own scope (personal bookmarks), not to all scopes.
    // Session-scoped, like the query.
    private string _bookmarksFolderFilter = "";
    private bool _bookmarksFolderFilterInitialized;
    // Tree branches the user collapsed (key: scope id for a scope branch,
    // "scopeId|folderId" for a folder) and the sections the user collapsed
    // (key "scopeId|folderId"). Session-scoped, like the query.
    private readonly HashSet<string> _collapsedBookmarkTreeNodes = new(StringComparer.Ordinal);
    private bool _bookmarkTreeSeeded;
    // Quick filter chosen in the page's second ComboBox ("" = none): shows
    // only the folders/bookmarks matching a quick rule (empty folders, one
    // bookmark, duplicates...). Session-scoped like the folder filter.
    private string _bookmarksQuickFilter = "";
    private readonly HashSet<string> _collapsedBookmarkSections = new(StringComparer.Ordinal);
    // Bookmark cards ticked for "Delete selected" (session-scoped, like the query).
    private readonly HashSet<string> _selectedBookmarkIds = new(StringComparer.Ordinal);

    private const int BookmarkHoverMs = 280;
    private const int BookmarkBatchSize = 24;
    private const MaterialIconKind BookmarkChevronDown = MaterialIconKind.ChevronDown;
    private const MaterialIconKind BookmarkChevronUp = MaterialIconKind.ChevronUp;
    private const string BookmarkQuickFilterEmptyFolders = "empty-folders";
    private const string BookmarkQuickFilterSingleFolders = "single-folders";
    private const string BookmarkQuickFilterLargeFolders = "large-folders";
    private const string BookmarkQuickFilterRoot = "root";
    private const string BookmarkQuickFilterDuplicates = "duplicates";
    private const int BookmarkLargeFolderThreshold = 10;

    private static readonly (string Key, string Label)[] BookmarkQuickFilters =
    {
        ("", "No quick filter"),
        (BookmarkQuickFilterEmptyFolders, "Empty folders"),
        (BookmarkQuickFilterSingleFolders, "Folders with 1 bookmark"),
        (BookmarkQuickFilterLargeFolders, $"Large folders ({BookmarkLargeFolderThreshold}+)"),
        (BookmarkQuickFilterRoot, "Bookmarks outside folders"),
        (BookmarkQuickFilterDuplicates, "Duplicate URLs"),
    };

    // URL comparison key for the "Duplicate URLs" quick filter: trimmed,
    // case-insensitive, ignoring a trailing slash.
    private static string NormalizeBookmarkUrl(string url) =>
        url.Trim().TrimEnd('/').ToLowerInvariant();

    private static ControlTemplate? _bmBareTemplate;
    private static ControlTemplate? _bmCheckTemplate;

    // Same idea as BmBareTemplate, for CheckBox: only a ContentPresenter (with
    // a transparent hit area), so the box + label built by BmMakeCheckBox own
    // all visuals and stay vertically aligned (no Windows default layout in
    // which the label drifts up against the box).
    private static ControlTemplate BmCheckTemplate() => _bmCheckTemplate ??= (ControlTemplate)XamlReader.Load(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='CheckBox'>" +
        "<ContentPresenter Background='{TemplateBinding Background}' Content='{TemplateBinding Content}' " +
        "HorizontalContentAlignment='{TemplateBinding HorizontalContentAlignment}' " +
        "VerticalContentAlignment='{TemplateBinding VerticalContentAlignment}' " +
        "Padding='{TemplateBinding Padding}'/></ControlTemplate>");

    // Flat web-style checkbox: an 18px rounded box with a centered check mark
    // (or dash when indeterminate) and an optional label centered beside it.
    private CheckBox BmMakeCheckBox(string? label)
    {
        var box = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            BorderBrush = Pal.Line,
            BorderThickness = new Thickness(1.5),
            Background = Pal.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var glyph = new MaterialIcon
        {
            Kind = Glyphs.Check,
            FontSize = 12,
            Foreground = Pal.OnAccent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        box.Child = glyph;

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        row.Children.Add(box);
        if (!string.IsNullOrEmpty(label))
        {
            var text = UiFactory.Text(label, 13, Pal.Ink);
            text.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(text);
        }

        var check = new CheckBox
        {
            Template = BmCheckTemplate(),
            Content = row,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        void SyncVisual()
        {
            bool? state = check.IsChecked;
            bool filled = state != false;
            box.Background = filled ? Pal.Accent : Pal.Transparent;
            box.BorderBrush = filled ? Pal.Accent : Pal.Line;
            glyph.Kind = state is null ? MaterialIconKind.Minus : Glyphs.Check;
            glyph.Visibility = state == false ? Visibility.Collapsed : Visibility.Visible;
        }
        check.RegisterPropertyChangedCallback(
            Microsoft.UI.Xaml.Controls.Primitives.ToggleButton.IsCheckedProperty, (_, _) => SyncVisual());
        check.IsEnabledChanged += (_, _) => check.Opacity = check.IsEnabled ? 1 : 0.4;
        check.PointerEntered += (_, _) =>
        {
            if (check.IsChecked == false) box.BorderBrush = Pal.Accent;
        };
        check.PointerExited += (_, _) =>
        {
            if (check.IsChecked == false) box.BorderBrush = Pal.Line;
        };
        SyncVisual();
        return check;
    }

    // A Button template with only a ContentPresenter: no built-in
    // hover / pressed / disabled visuals, everything is drawn by us.
    private static ControlTemplate BmBareTemplate() => _bmBareTemplate ??= (ControlTemplate)XamlReader.Load(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
        "<ContentPresenter Content='{TemplateBinding Content}' " +
        "HorizontalContentAlignment='{TemplateBinding HorizontalContentAlignment}' " +
        "VerticalContentAlignment='{TemplateBinding VerticalContentAlignment}' " +
        "Padding='{TemplateBinding Padding}'/></ControlTemplate>");

    // Flat web-style button.
    //   primary: solid accent   |  outlined: border only   |  ghost: icon-only, no border
    // Hover fades a dedicated overlay; press scales to 0.97.
    private Button BmMakeButton(bool primary, bool ghost, FrameworkElement? icon, string? text,
        double height, string automationName, Action onClick)
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        bool outlined = !primary && !ghost;

        var surface = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = primary ? Pal.Accent : Pal.Transparent,
            BorderBrush = outlined ? Pal.Line : null,
            BorderThickness = new Thickness(outlined ? 1 : 0),
        };
        var overlay = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = primary ? white : Pal.Hover,
            BorderBrush = outlined ? Pal.AccentHover : null,
            BorderThickness = new Thickness(outlined ? 1 : 0),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        double hoverTarget = primary ? 0.16 : 1;

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(ghost ? 0 : 16, 0, ghost ? 0 : 16, 0),
            IsHitTestVisible = false,
        };
        if (icon is not null) row.Children.Add(icon);
        if (!string.IsNullOrEmpty(text))
        {
            row.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primary ? white : Pal.Ink,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var host = new Grid();
        host.Children.Add(surface);
        host.Children.Add(overlay);
        host.Children.Add(row);

        var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        var button = new Button
        {
            Template = BmBareTemplate(),
            Content = host,
            Height = height,
            MinWidth = ghost ? height : 0,
            Width = ghost ? height : double.NaN,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = scale,
        };

        button.PointerEntered += (_, _) => SwitcherAnimate(overlay, "Opacity", hoverTarget, 220);
        button.PointerExited += (_, _) =>
        {
            SwitcherAnimate(overlay, "Opacity", 0, 220);
            SwitcherAnimate(scale, "ScaleX", 1, 140);
            SwitcherAnimate(scale, "ScaleY", 1, 140);
        };
        // Button marks pointer press/release as handled, so listen with handledEventsToo.
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            SwitcherAnimate(scale, "ScaleX", 0.97, 90);
            SwitcherAnimate(scale, "ScaleY", 0.97, 90);
        }), true);
        var release = new PointerEventHandler((_, _) =>
        {
            SwitcherAnimate(scale, "ScaleX", 1, 160);
            SwitcherAnimate(scale, "ScaleY", 1, 160);
        });
        button.AddHandler(UIElement.PointerReleasedEvent, release, true);
        button.AddHandler(UIElement.PointerCanceledEvent, release, true);
        button.AddHandler(UIElement.PointerCaptureLostEvent, release, true);

        button.Click += (_, _) => onClick();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, automationName);
        ToolTipService.SetToolTip(button, automationName);
        return button;
    }

    private Border BmChip(string text)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 2, 8, 3),
            Background = Pal.Hover,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = UiFactory.Text(text, 11, Pal.Muted),
        };
    }

    // One folder section of the bookmarks page: its heading plus the
    // bookmarks that pass the current search/filter, rendered lazily.
    private sealed record BookmarkSectionData(
        string Key, string ScopeId, string ScopeLabel, string FolderKey,
        string Heading, string Sub, BookmarkFolder? Folder, List<BookmarkItem> Items);

    // Bookmark manager (app://bookmarks): the account's own bookmarks and
    // the shared ones (global.db, shown for every account) grouped by
    // folder, with add/edit/delete for bookmarks and create/rename/delete
    // for folders. Imports land in the shared scope; the star in the
    // address bar still adds to the current account.
    private FrameworkElement BuildBookmarksPage(Account account)
    {
        var scopes = new[]
        {
            (AccountId: account.Id, Label: account.Name),
            (AccountId: AppStore.GeneralBookmarksAccountId, Label: "Shared (all accounts)"),
        };

        // Default view: this account's own (personal) bookmarks, not all
        // scopes. If the active account changed since the filter was picked
        // for another account, fall back to the new account's own scope.
        if (!_bookmarksFolderFilterInitialized)
        {
            _bookmarksFolderFilterInitialized = true;
            _bookmarksFolderFilter = account.Id;
        }
        if (_bookmarksFolderFilter.Length > 0)
        {
            int filterSep = _bookmarksFolderFilter.IndexOf('|');
            string filterScope = filterSep >= 0
                ? _bookmarksFolderFilter[..filterSep] : _bookmarksFolderFilter;
            if (!string.Equals(filterScope, account.Id, StringComparison.Ordinal) &&
                !string.Equals(filterScope, AppStore.GeneralBookmarksAccountId, StringComparison.Ordinal))
                _bookmarksFolderFilter = account.Id;
        }
        int totalBookmarks = scopes.Sum(s => _store.Data.Bookmarks.Count(b => b.AccountId == s.AccountId));
        int totalFolders = scopes.Sum(s => _store.Data.BookmarkFolders.Count(f => f.AccountId == s.AccountId));
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);

        // Top block (header / search / tools) at the top of the right
        // column; the folder tree column beside it spans the full height.
        var topBlock = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };

        // Paged rendering state: every section owns a body panel that gets
        // its cards in batches, so a large bookmark list opens fast and a
        // collapsed section can hide its body without rebuilding the page.
        var sections = new List<BookmarkSectionData>();
        var sectionBodies = new Dictionary<string, StackPanel>(StringComparer.Ordinal);
        var renderedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var sectionChevrons = new Dictionary<string, MaterialIcon>(StringComparer.Ordinal);
        var sectionSubTexts = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var sectionToggles = new Dictionary<string, Button>(StringComparer.Ordinal);
        var cardChecks = new Dictionary<string, CheckBox>(StringComparer.Ordinal);
        bool syncingSelectAll = false;
        bool syncingCardChecks = false;
        Button? loadMoreButton = null;

        // Captured by the local helpers below, so every one of them must be
        // definitely assigned before the first handler that captures the
        // closure is created. They get their real values in place further down.
        Button clearSortButton = null!;
        StackPanel groupsHost = null!;
        CheckBox selectAllCheck = null!;
        TextBlock selectionCountText = null!;
        Button deleteSelectedButton = null!;
        Button deleteAllButton = null!;
        TextBox searchBox = null!;
        bool clearingFilters = false;

        // Declared with the rest of the page state: the local render helpers
        // below (SetAllCollapsed -> UpdateLoadMore, RebuildGroups) capture
        // them, so they must be assigned before the first handler that uses
        // those helpers is created.
        var quickCombo = new ComboBox
        {
            Width = 230,
            Height = 44,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var quick in BookmarkQuickFilters) quickCombo.Items.Add(Localizer.T(quick.Label));
        int quickIndex = Array.FindIndex(BookmarkQuickFilters, q => q.Key == _bookmarksQuickFilter);
        if (quickIndex < 0)
        {
            _bookmarksQuickFilter = "";
            quickIndex = 0;
        }
        quickCombo.SelectedIndex = quickIndex;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(quickCombo, "Quick filter");
        ToolTipService.SetToolTip(quickCombo, "Quickly narrow the listed folders and bookmarks");
        groupsHost = new StackPanel { Spacing = 0, Margin = new Thickness(0, 4, 0, 0) };

        // The two page columns: the folder tree (its own ScrollViewer, so it
        // stays put while the cards scroll) and the content column beside
        // it (subfolder navigation cards, then the groups).
        var treeHost = new StackPanel { Spacing = 2 };
        var treeScroll = new ScrollViewer
        {
            Content = treeHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var subfoldersHost = new StackPanel { Spacing = 0 };
        var rightStack = new StackPanel
        {
            Spacing = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(16, 8, 16, 16),
        };
        rightStack.Children.Add(subfoldersHost);
        rightStack.Children.Add(groupsHost);
        var rightScroll = new ScrollViewer
        {
            Content = rightStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        // Selection + bulk actions bar (under the search row).
        selectAllCheck = BmMakeCheckBox("Select all");
        selectAllCheck.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selectAllCheck, "Select all listed bookmarks");
        ToolTipService.SetToolTip(selectAllCheck, "Select or clear every bookmark listed on this page");
        selectionCountText = UiFactory.Text("", 12, Pal.Muted);
        selectionCountText.VerticalAlignment = VerticalAlignment.Center;
        deleteSelectedButton = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), "Delete selected", 34,
            "Delete selected bookmarks", () => DeleteSelectedBookmarks());
        deleteAllButton = BmMakeButton(false, false, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), "Delete all", 34,
            "Delete all bookmarks in this account and shared bookmarks", () => DeleteAllBookmarks());
        var toolsLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        toolsLeft.Children.Add(selectAllCheck);
        toolsLeft.Children.Add(selectionCountText);
        var toolsRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toolsRight.Children.Add(BmMakeButton(false, false, UiFactory.Icon(BookmarkChevronUp, 12, Pal.Muted), "Collapse all", 34,
            "Collapse all folders", () => SetAllCollapsed(true)));
        toolsRight.Children.Add(BmMakeButton(false, false, UiFactory.Icon(BookmarkChevronDown, 12, Pal.Muted), "Expand all", 34,
            "Expand all folders", () => SetAllCollapsed(false)));
        toolsRight.Children.Add(deleteSelectedButton);
        toolsRight.Children.Add(deleteAllButton);
        var toolsRow = new Grid { Margin = new Thickness(0, 16, 0, 0), ColumnSpacing = 12 };
        toolsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolsRow.Children.Add(toolsLeft);
        Grid.SetColumn(toolsRight, 1);
        toolsRow.Children.Add(toolsRight);

        /* ------------------------------------------------------------ Page header */
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text("Bookmarks", 24, Pal.Ink, UiWeight.SemiBold));
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        chips.Children.Add(BmChip($"{totalBookmarks} {(totalBookmarks == 1 ? "bookmark" : "bookmarks")}"));
        chips.Children.Add(BmChip($"{totalFolders} {(totalFolders == 1 ? "folder" : "folders")}"));
        var chipHint = UiFactory.Text("Shared ones are visible in every account", 12, Pal.Muted);
        chipHint.VerticalAlignment = VerticalAlignment.Center;
        chips.Children.Add(chipHint);
        titles.Children.Add(chips);
        header.Children.Add(titles);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        headerActions.Children.Add(BmMakeButton(false, false, UiFactory.Icon(Glyphs.Download, 14, Pal.Muted), "Import", 38,
            "Import bookmarks (Chrome HTML export, into shared bookmarks)", () => _ = ImportBookmarksFileAsync()));
        headerActions.Children.Add(BmMakeButton(false, false, UiFactory.Icon(MaterialIconKind.TrayArrowUp, 14, Pal.Muted), "Export", 38,
            "Export bookmarks (Chrome HTML file)", () => _ = ExportBookmarksFileAsync(account)));
        headerActions.Children.Add(BmMakeButton(false, false, UiFactory.Icon(Glyphs.FolderOpen, 14, Pal.Muted), "New folder", 38,
            "New folder (this account or shared bookmarks)", () => OpenBookmarkFolderForm(account)));
        headerActions.Children.Add(BmMakeButton(true, false, UiFactory.Icon(Glyphs.Add, 14, white), "Add bookmark", 38,
            "Add bookmark (title, URL, folder and scope)", () => OpenBookmarkForm(account)));
        Grid.SetColumn(headerActions, 1);
        header.Children.Add(headerActions);
        topBlock.Children.Add(header);
        topBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 20, 0, 0) });

        /* ------------------------------------------------------------ Search */
        searchBox = new AppTextBox
        {
            PlaceholderText = "Search bookmarks, URLs or folders",
            Text = _bookmarksQuery,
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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(searchBox, "Search bookmarks");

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

        // Folder tree (left pane): picking a node sets _bookmarksFolderFilter
        // and rebuilds the right pane ("" = all scopes, a bare scope id = one
        // scope, "scopeId|folderId" = one folder, "" folderId = its root).
        // Cancels every filter/sort on the bookmarks page (search, folder and quick filter).
        clearSortButton = BmMakeButton(false, false, UiFactory.Icon(MaterialIconKind.FilterRemove, 14, Pal.Muted), "Clear filters", 44,
            "Cancel sorting and clear all bookmark filters and search", () => ClearBookmarkFilters());

        // Removes scope/folder and every ancestor of a folder from the
        // collapsed set, so the selected node stays visible in the tree.
        void ExpandBookmarkTreeAncestors(string scopeId, string folderId)
        {
            _collapsedBookmarkTreeNodes.Remove(scopeId);
            var byId = new Dictionary<string, BookmarkFolder>(StringComparer.Ordinal);
            foreach (var f in _store.Data.BookmarkFolders)
                if (f.AccountId == scopeId && !string.IsNullOrEmpty(f.Id)) byId.TryAdd(f.Id, f);
            string current = folderId;
            for (int i = 0; i < 32 && byId.TryGetValue(current, out var folder); i++)
            {
                _collapsedBookmarkTreeNodes.Remove(scopeId + "|" + current);
                current = folder.ParentId ?? "";
            }
        }

        // First tree build of the session: scopes and top-level folders are
        // expanded, deeper branches start collapsed (like Chrome's manager).
        void SeedBookmarkTreeCollapsed()
        {
            if (_bookmarkTreeSeeded) return;
            _bookmarkTreeSeeded = true;
            foreach (var (scopeId, _) in scopes)
            {
                var folders = _store.Data.BookmarkFolders.Where(f => f.AccountId == scopeId).ToList();
                var folderIds = new HashSet<string>(folders.Select(f => f.Id), StringComparer.Ordinal);
                var parentsWithChildren = new HashSet<string>(
                    folders.Select(f => folderIds.Contains(f.ParentId ?? "") ? f.ParentId! : ""),
                    StringComparer.Ordinal);
                foreach (var folder in folders)
                {
                    int level = _store.BookmarkFolderPath(folder.Id).Split('/').Length - 1;
                    if (level >= 1 && parentsWithChildren.Contains(folder.Id))
                        _collapsedBookmarkTreeNodes.Add(scopeId + "|" + folder.Id);
                }
            }
            int sep = _bookmarksFolderFilter.IndexOf('|');
            if (sep > 0) ExpandBookmarkTreeAncestors(
                _bookmarksFolderFilter[..sep], _bookmarksFolderFilter[(sep + 1)..]);
        }

        void SelectBookmarkTreeNode(string filterKey)
        {
            _bookmarksFolderFilter = filterKey;
            int sep = filterKey.IndexOf('|');
            if (sep > 0) ExpandBookmarkTreeAncestors(filterKey[..sep], filterKey[(sep + 1)..]);
            else if (filterKey.Length > 0) _collapsedBookmarkTreeNodes.Remove(filterKey);
            RebuildTreePreservingScroll();
            RebuildGroups();
            rightScroll.ChangeView(0, 0, null, true);
        }

        // Rebuilds the tree and restores its scroll offset afterwards, so
        // picking or folding a deep node does not jump the pane to the top.
        void RebuildTreePreservingScroll()
        {
            double offset = treeScroll.VerticalOffset;
            RebuildTree();
            if (offset > 0)
                RootGrid.DispatcherQueue.TryEnqueue(() => treeScroll.ChangeView(0, offset, null, true));
        }

        // One tree row: chevron (when the node has children), icon, name and
        // a muted count. The selected node gets the filled pill background.
        FrameworkElement BookmarkTreeRow(string filterKey, string? collapseKey, string label,
            MaterialIconKind iconKind, Brush iconBrush, int count, int depth, bool hasChildren, bool expanded)
        {
            bool selected = string.Equals(_bookmarksFolderFilter, filterKey, StringComparison.Ordinal);
            var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(depth * 16 + 4, 0, 4, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (collapseKey is not null && hasChildren)
            {
                var toggleKey = collapseKey;
                var chevron = BmMakeButton(false, true,
                    UiFactory.Icon(expanded ? BookmarkChevronDown : Glyphs.ChevronRight, 14, Pal.Muted),
                    null, 24, expanded ? "Collapse folder" : "Expand folder", () =>
                    {
                        if (!_collapsedBookmarkTreeNodes.Remove(toggleKey))
                            _collapsedBookmarkTreeNodes.Add(toggleKey);
                        RebuildTreePreservingScroll();
                    });
                chevron.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(chevron);
            }
            else
            {
                row.Children.Add(new Border { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center });
            }

            var icon = UiFactory.Icon(iconKind, 16, iconBrush);
            icon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(icon, 1);
            row.Children.Add(icon);

            var labelText = UiFactory.Text(label, 13, Pal.Ink,
                selected ? UiWeight.SemiBold : UiWeight.Normal, trim: true);
            labelText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(labelText, 2);
            row.Children.Add(labelText);

            var countText = UiFactory.Text(count.ToString(), 11, Pal.Muted);
            countText.VerticalAlignment = VerticalAlignment.Center;
            countText.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(countText, 3);
            row.Children.Add(countText);

            var surface = new Border
            {
                Height = 38,
                CornerRadius = new CornerRadius(8),
                Background = selected ? Pal.HoverStrong : Pal.Transparent,
                Child = row,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(surface, label);
            ToolTipService.SetToolTip(surface, label);
            surface.PointerEntered += (_, _) => { if (!selected) surface.Background = Pal.Hover; };
            surface.PointerExited += (_, _) =>
                surface.Background = selected ? Pal.HoverStrong : Pal.Transparent;
            surface.PointerPressed += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
                SelectBookmarkTreeNode(filterKey);
            };
            return surface;
        }

        void RebuildTree()
        {
            treeHost.Children.Clear();
            int totalAll = scopes.Sum(s => _store.Data.Bookmarks.Count(b => b.AccountId == s.AccountId));
            treeHost.Children.Add(BookmarkTreeRow("", null, Localizer.T("All bookmarks"),
                Glyphs.StarFill, Pal.StarGold, totalAll, 0, false, true));

            foreach (var (scopeId, scopeLabel) in scopes)
            {
                var scopeFolders = _store.Data.BookmarkFolders.Where(f => f.AccountId == scopeId).ToList();
                var scopeFolderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
                var scopeItems = _store.Data.Bookmarks.Where(b => b.AccountId == scopeId).ToList();
                string ScopeFolderKeyOf(BookmarkItem b) =>
                    !string.IsNullOrEmpty(b.FolderId) && scopeFolderIds.Contains(b.FolderId) ? b.FolderId : "";
                var directCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var b in scopeItems)
                {
                    var k = ScopeFolderKeyOf(b);
                    directCounts[k] = directCounts.GetValueOrDefault(k) + 1;
                }
                var childrenByParent = scopeFolders
                    .GroupBy(f => scopeFolderIds.Contains(f.ParentId ?? "") ? f.ParentId! : "")
                    .ToDictionary(g => g.Key, g => g
                        .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(f => f.Id, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);

                var recursiveCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                int RecursiveCount(string folderId, HashSet<string> visiting)
                {
                    if (recursiveCounts.TryGetValue(folderId, out var cached)) return cached;
                    if (!visiting.Add(folderId)) return 0;
                    int total = directCounts.GetValueOrDefault(folderId);
                    if (childrenByParent.TryGetValue(folderId, out var kids))
                        foreach (var kid in kids) total += RecursiveCount(kid.Id, visiting);
                    visiting.Remove(folderId);
                    recursiveCounts[folderId] = total;
                    return total;
                }

                string shownScope = scopeId == AppStore.GeneralBookmarksAccountId ? Localizer.T(scopeLabel) : scopeLabel;
                bool scopeHasChildren = scopeFolders.Count > 0 || directCounts.GetValueOrDefault("") > 0;
                bool scopeExpanded = !scopeHasChildren || !_collapsedBookmarkTreeNodes.Contains(scopeId);
                treeHost.Children.Add(BookmarkTreeRow(scopeId, scopeId, shownScope,
                    scopeId == AppStore.GeneralBookmarksAccountId ? Glyphs.People : MaterialIconKind.Account,
                    Pal.Accent, scopeItems.Count, 0, scopeHasChildren, scopeExpanded));
                if (!scopeExpanded) continue;

                treeHost.Children.Add(BookmarkTreeRow(scopeId + "|", null,
                    Localizer.T("Bookmarks outside folders"), Glyphs.FolderOpen, Pal.Muted,
                    directCounts.GetValueOrDefault(""), 1, false, true));

                void AddFolderNode(BookmarkFolder folder, int depth, HashSet<string> visiting)
                {
                    if (!visiting.Add(folder.Id)) return;
                    var kids = childrenByParent.TryGetValue(folder.Id, out var k)
                        ? k : new List<BookmarkFolder>();
                    string key = scopeId + "|" + folder.Id;
                    bool expanded = kids.Count == 0 || !_collapsedBookmarkTreeNodes.Contains(key);
                    treeHost.Children.Add(BookmarkTreeRow(key, key, folder.Name,
                        MaterialIconKind.Folder, Pal.Accent,
                        RecursiveCount(folder.Id, new HashSet<string>(StringComparer.Ordinal)),
                        depth, kids.Count > 0, expanded));
                    if (expanded)
                        foreach (var kid in kids) AddFolderNode(kid, depth + 1, visiting);
                    visiting.Remove(folder.Id);
                }

                if (childrenByParent.TryGetValue("", out var topFolders))
                    foreach (var top in topFolders)
                        AddFolderNode(top, 1, new HashSet<string>(StringComparer.Ordinal));
            }
            Localizer.Apply(treeHost);
        }

        SeedBookmarkTreeCollapsed();
        RebuildTree();

        var searchFilters = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        searchFilters.Children.Add(quickCombo);
        searchFilters.Children.Add(clearSortButton);

        var searchArea = new Grid { Height = 44, Margin = new Thickness(0, 20, 0, 0), ColumnSpacing = 12 };
        searchArea.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        searchArea.Children.Add(searchField);
        Grid.SetColumn(searchFilters, 1);
        searchArea.Children.Add(searchFilters);
        topBlock.Children.Add(searchArea);
        topBlock.Children.Add(toolsRow);

        /* ------------------------------------------------------------ Bookmark card */
        FrameworkElement BookmarkCard(BookmarkItem item)
        {
            var bookmarkUrl = item.Url;
            var bookmarkTitle = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title;

            // Actions: real Buttons (IsFromButton keeps working), hidden until hover.
            var install = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Download, 14, Pal.Accent), null, 30,
                $"Install {bookmarkTitle} as app", () => InstallUrlAsApp(account.Id, bookmarkTitle, bookmarkUrl));
            var edit = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Edit, 14, Pal.Muted), null, 30,
                $"Edit {bookmarkTitle}", () => OpenBookmarkForm(account, item));
            var remove = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), null, 30,
                $"Remove {bookmarkTitle}", () =>
                {
                    _store.Data.Bookmarks.Remove(item);
                    _store.Save();
                    RebuildGroups();
                    RebuildTreePreservingScroll();
                    RefreshToolbar();
                    RefreshBookmarksPanelContent();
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
            actions.Children.Add(install);
            actions.Children.Add(edit);
            actions.Children.Add(remove);

            // Site icon tile + title + star. Icon first: the installed app's
            // captured favicon for this host when there is one (the Apps
            // page tile), else the site's own favicon (Google's favicon
            // service, 64px) layered over the initial letter. The letter
            // stays underneath as the offline/load-failure fallback and
            // hides once the icon has opened.
            string initial = "\u2022";
            foreach (var ch in bookmarkTitle)
                if (char.IsLetterOrDigit(ch)) { initial = char.ToUpperInvariant(ch).ToString(); break; }
            var initialText = new TextBlock
            {
                Text = initial,
                FontSize = 17,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Pal.Accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var bookmarkHost = ServiceCatalog.HostOf(bookmarkUrl);
            var capturedApp = _store.Data.Apps.FirstOrDefault(a =>
                !string.IsNullOrEmpty(a.FaviconBase64) &&
                ServiceCatalog.HostOf(a.Url) == bookmarkHost);
            FrameworkElement tile;
            if (capturedApp is not null)
            {
                tile = UiFactory.ServiceTile(Pal, capturedApp, 40);
                tile.VerticalAlignment = VerticalAlignment.Top;
            }
            else
            {
                var tileHost = new Grid();
                tileHost.Children.Add(initialText);
                if (Uri.TryCreate(bookmarkUrl, UriKind.Absolute, out var bookmarkUri) &&
                    !string.IsNullOrEmpty(bookmarkUri.Host))
                {
                    var favicon = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
                    {
                        UriSource = new Uri(
                            $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(bookmarkHost)}&sz=64"),
                        DecodePixelWidth = 64,
                    };
                    var faviconImage = new Image
                    {
                        Source = favicon,
                        Width = 22,
                        Height = 22,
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
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(10),
                    Background = Pal.Hover,
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = tileHost,
                };
            }
            var selectCheck = BmMakeCheckBox(null);
            selectCheck.VerticalAlignment = VerticalAlignment.Top;
            selectCheck.Margin = new Thickness(0, 4, 0, 0);
            selectCheck.IsChecked = _selectedBookmarkIds.Contains(item.Id);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selectCheck, $"Select {bookmarkTitle}");
            ToolTipService.SetToolTip(selectCheck, "Select bookmark");
            selectCheck.Checked += (_, _) =>
            {
                if (syncingCardChecks) return;
                _selectedBookmarkIds.Add(item.Id);
                UpdateSelectionUi();
            };
            selectCheck.Unchecked += (_, _) =>
            {
                if (syncingCardChecks) return;
                _selectedBookmarkIds.Remove(item.Id);
                UpdateSelectionUi();
            };
            cardChecks[item.Id] = selectCheck;

            var titleText = UiFactory.Text(bookmarkTitle, 14, Pal.Ink, UiWeight.SemiBold);
            titleText.TextWrapping = TextWrapping.Wrap;
            titleText.MaxLines = 2;
            titleText.VerticalAlignment = VerticalAlignment.Center;
            var star = UiFactory.Icon(Glyphs.Star, 14, Pal.StarGold);
            star.VerticalAlignment = VerticalAlignment.Top;
            star.Margin = new Thickness(0, 3, 0, 0);

            var topRow = new Grid { ColumnSpacing = 10 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.Children.Add(selectCheck);
            Grid.SetColumn(tile, 1);
            topRow.Children.Add(tile);
            Grid.SetColumn(titleText, 2);
            topRow.Children.Add(titleText);
            Grid.SetColumn(star, 3);
            topRow.Children.Add(star);

            var hostText = UiFactory.Text(ServiceCatalog.HostOf(bookmarkUrl), 11, Pal.Muted, trim: true);
            hostText.VerticalAlignment = VerticalAlignment.Center;
            var bottomRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 10, 0, 0), MinHeight = 30 };
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottomRow.Children.Add(hostText);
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

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, bookmarkTitle);
            ToolTipService.SetToolTip(card, $"{bookmarkTitle} · {bookmarkUrl}");
            card.PointerPressed += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
                NavigateFromAddressInput(bookmarkUrl);
            };
            return card;
        }

        // Bookmark cards in chunked equal-Star rows: CardColumns cards
        // per row — three across on wide windows (15.6"), two on narrow
        // ones (13") — so they are never squeezed. (UniformGridLayout +
        // MinItemWidth column math proved unreliable in this
        // StackPanel/ScrollViewer layout, so the count is decided here
        // by construction, not by layout.) A partial last row keeps the
        // same card width, leaving its remaining column(s) empty.
        FrameworkElement BookmarkRows(IEnumerable<FrameworkElement> cardsList)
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

        // Navigation card for a subfolder of the selected folder (Chrome's
        // folder rows in the manager's right pane): folder tile, name, its
        // recursive bookmark count and subfolder count. Clicking it selects
        // that folder in the tree.
        FrameworkElement SubfolderCard(BookmarkFolder folder, string scopeId, List<BookmarkFolder> scopeFolders)
        {
            var folderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
            string ParentKeyOf(BookmarkFolder f) => folderIds.Contains(f.ParentId ?? "") ? f.ParentId! : "";
            int subCount = scopeFolders.Count(f => ParentKeyOf(f) == folder.Id);

            var descendantIds = new HashSet<string>(StringComparer.Ordinal) { folder.Id };
            var frontier = new Stack<string>();
            frontier.Push(folder.Id);
            while (frontier.Count > 0)
            {
                string parent = frontier.Pop();
                foreach (var child in scopeFolders.Where(f => ParentKeyOf(f) == parent))
                    if (descendantIds.Add(child.Id)) frontier.Push(child.Id);
            }
            int recursiveCount = _store.Data.Bookmarks.Count(b =>
                b.AccountId == scopeId && descendantIds.Contains(b.FolderId ?? ""));
            string subText = Localizer.F(recursiveCount == 1 ? "{0} bookmark" : "{0} bookmarks", recursiveCount);
            if (subCount > 0)
                subText += " \u00B7 " + Localizer.F(subCount == 1 ? "{0} subfolder" : "{0} subfolders", subCount);

            var tile = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Background = Pal.Hover,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = UiFactory.Icon(Glyphs.FolderOpen, 18, Pal.Accent),
            };
            var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var nameText = UiFactory.Text(folder.Name, 14, Pal.Ink, UiWeight.SemiBold);
            nameText.TextWrapping = TextWrapping.Wrap;
            nameText.MaxLines = 2;
            texts.Children.Add(nameText);
            texts.Children.Add(UiFactory.Text(subText, 11, Pal.Muted, trim: true));
            var chevron = UiFactory.Icon(Glyphs.ChevronRight, 16, Pal.Muted);
            chevron.VerticalAlignment = VerticalAlignment.Center;

            var topRow = new Grid { ColumnSpacing = 10 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.Children.Add(tile);
            Grid.SetColumn(texts, 1);
            topRow.Children.Add(texts);
            Grid.SetColumn(chevron, 2);
            topRow.Children.Add(chevron);
            var content = new StackPanel { Margin = new Thickness(14, 14, 14, 10) };
            content.Children.Add(topRow);

            // Same hover treatment as the bookmark cards: dedicated layers.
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
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            card.PointerEntered += (_, _) =>
            {
                SwitcherAnimate(hoverLayer, "Opacity", 1, BookmarkHoverMs, ease);
                SwitcherAnimate(lift, "Y", -2, BookmarkHoverMs, ease);
            };
            card.PointerExited += (_, _) =>
            {
                SwitcherAnimate(hoverLayer, "Opacity", 0, BookmarkHoverMs, ease);
                SwitcherAnimate(lift, "Y", 0, BookmarkHoverMs, ease);
            };

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, Localizer.F("Open folder {0}", folder.Name));
            ToolTipService.SetToolTip(card, folder.Name);
            string childKey = scopeId + "|" + folder.Id;
            card.PointerPressed += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
                SelectBookmarkTreeNode(childKey);
            };
            return card;
        }

        // Subfolder navigation cards above the selected folder's own cards.
        // Shown only in plain folder browsing (a specific folder selected,
        // no search text and no quick filter), so search results stay clean.
        void RebuildSubfolderCards()
        {
            subfoldersHost.Children.Clear();
            if (_bookmarksQuery.Trim().Length > 0 || _bookmarksQuickFilter.Length > 0) return;
            string filterKey = _bookmarksFolderFilter;
            int sep = filterKey.IndexOf('|');
            if (sep <= 0) return;
            string scopeId = filterKey[..sep];
            string folderId = filterKey[(sep + 1)..];
            if (folderId.Length == 0) return;
            var scopeFolders = _store.Data.BookmarkFolders.Where(f => f.AccountId == scopeId).ToList();
            if (!scopeFolders.Any(f => f.Id == folderId)) return;
            var folderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
            var children = scopeFolders
                .Where(f => (folderIds.Contains(f.ParentId ?? "") ? f.ParentId! : "") == folderId)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Id, StringComparer.Ordinal)
                .ToList();
            if (children.Count == 0) return;

            var heading = UiFactory.Text(Localizer.T("Subfolders"), 13, Pal.Muted, UiWeight.SemiBold);
            heading.Margin = new Thickness(0, 20, 0, 0);
            subfoldersHost.Children.Add(heading);
            subfoldersHost.Children.Add(BookmarkRows(
                children.Select(f => SubfolderCard(f, scopeId, scopeFolders))));
            Localizer.Apply(subfoldersHost);
        }

        void RebuildGroups()
        {
            groupsHost.Children.Clear();
            loadMoreButton = null;
            sections.Clear();
            sectionBodies.Clear();
            renderedCounts.Clear();
            sectionChevrons.Clear();
            sectionSubTexts.Clear();
            sectionToggles.Clear();
            cardChecks.Clear();

            // The account's own scope is the default view, not a filter to clear.
            bool filterActive = (_bookmarksFolderFilter.Length > 0 &&
                    !string.Equals(_bookmarksFolderFilter, account.Id, StringComparison.Ordinal)) ||
                _bookmarksQuickFilter.Length > 0 || _bookmarksQuery.Trim().Length > 0;
            clearSortButton.IsEnabled = filterActive;
            clearSortButton.Opacity = filterActive ? 1 : 0.4;

            string query = _bookmarksQuery.Trim();
            string filterKey = _bookmarksFolderFilter;
            string quickFilter = _bookmarksQuickFilter;
            // Tree selection forms: "" = everything, a bare scope id = that
            // scope's sections only, "scopeId|folderId" = one folder.
            bool filterIsScopeOnly = filterKey.Length > 0 && !filterKey.Contains('|');
            bool filterIsSpecific = filterKey.Contains('|');
            bool filterExists = false;

            // URLs that occur more than once across both scopes (account +
            // shared), used by the "Duplicate URLs" quick filter.
            var duplicateUrls = new HashSet<string>(StringComparer.Ordinal);
            if (quickFilter == BookmarkQuickFilterDuplicates)
            {
                var allBookmarks = new List<BookmarkItem>();
                foreach (var (scopeId, _) in scopes)
                    allBookmarks.AddRange(_store.Data.Bookmarks.Where(b => b.AccountId == scopeId));
                foreach (var group in allBookmarks
                    .Where(b => !string.IsNullOrWhiteSpace(b.Url))
                    .GroupBy(b => NormalizeBookmarkUrl(b.Url), StringComparer.Ordinal))
                {
                    if (group.Count() > 1) duplicateUrls.Add(group.Key);
                }
            }

            foreach (var (scopeId, scopeLabel) in scopes)
            {
                var scopeFolders = _store.Data.BookmarkFolders.Where(f => f.AccountId == scopeId).ToList();
                var scopeFolderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
                var scopeItems = _store.Data.Bookmarks.Where(b => b.AccountId == scopeId).ToList();
                // A bookmark whose folder no longer exists counts as root.
                string FolderKeyOf(BookmarkItem b) =>
                    !string.IsNullOrEmpty(b.FolderId) && scopeFolderIds.Contains(b.FolderId) ? b.FolderId : "";

                // Folders are ordered by name (full path, so nested folders
                // stay grouped); the root section always comes first.
                var orderedFolders = scopeFolders
                    .OrderBy(f => _store.BookmarkFolderPath(f.Id), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(f => f.Id, StringComparer.Ordinal)
                    .ToList();
                var candidates = new List<(BookmarkFolder? Folder, string FolderKey)> { (null, "") };
                candidates.AddRange(orderedFolders.Select(f => ((BookmarkFolder?)f, f.Id)));

                foreach (var (folder, folderKey) in candidates)
                {
                    string key = scopeId + "|" + folderKey;
                    if (filterIsSpecific)
                    {
                        if (!string.Equals(filterKey, key, StringComparison.Ordinal)) continue;
                        filterExists = true;
                    }
                    else if (filterIsScopeOnly)
                    {
                        if (!string.Equals(filterKey, scopeId, StringComparison.Ordinal)) continue;
                        filterExists = true;
                    }

                    var items = scopeItems.Where(b => FolderKeyOf(b) == folderKey).ToList();
                    int directCount = items.Count;

                    // Quick filter: picks which folder sections (or which of
                    // their bookmarks) are listed. Root is never an empty-folder
                    // / one-bookmark / large-folder candidate.
                    switch (quickFilter)
                    {
                        case BookmarkQuickFilterEmptyFolders:
                            if (folder is null || directCount > 0) continue;
                            break;
                        case BookmarkQuickFilterSingleFolders:
                            if (folder is null || directCount != 1) continue;
                            break;
                        case BookmarkQuickFilterLargeFolders:
                            if (folder is null || directCount < BookmarkLargeFolderThreshold) continue;
                            break;
                        case BookmarkQuickFilterRoot:
                            if (folder is not null || directCount == 0) continue;
                            break;
                        case BookmarkQuickFilterDuplicates:
                            items = items.Where(b =>
                                !string.IsNullOrWhiteSpace(b.Url) &&
                                duplicateUrls.Contains(NormalizeBookmarkUrl(b.Url))).ToList();
                            if (items.Count == 0) continue;
                            break;
                    }

                    if (query.Length > 0)
                    {
                        string folderPath = folder is null ? scopeLabel : _store.BookmarkFolderPath(folder.Id);
                        items = items.Where(b =>
                            $"{b.Title} {b.Url} {folderPath}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (items.Count == 0) continue;
                    }
                    else if (folder is null && items.Count == 0)
                    {
                        continue; // an empty root section adds only noise
                    }

                    // Folder name only — never the full path; the scope stays
                    // in the muted sub line so root sections remain distinct.
                    string headingText = folder is null ? Localizer.T("(root)") : folder.Name;
                    string countText = Localizer.F(items.Count == 1 ? "{0} bookmark" : "{0} bookmarks", items.Count);
                    string shownScope = scopeId == AppStore.GeneralBookmarksAccountId ? Localizer.T(scopeLabel) : scopeLabel;
                    sections.Add(new BookmarkSectionData(
                        key, scopeId, shownScope, folderKey, headingText,
                        $"{shownScope} · {countText}", folder, items));
                }
            }

            if (sections.Count == 0)
            {
                if (filterIsSpecific && !filterExists)
                {
                    // The filtered folder no longer exists: fall back to this
                    // account's own (personal) bookmarks.
                    _bookmarksFolderFilter = account.Id;
                    RebuildTree();
                    RebuildGroups();
                    return;
                }
                AddEmptyState(query);
                RebuildSubfolderCards();
                UpdateSelectionUi();
                Localizer.Apply(groupsHost);
                return;
            }

            // Every folder heading is built up front (cheap), so all folders
            // are visible at once; only the cards are paged in.
            foreach (var sec in sections) AddSectionHeading(sec);
            RenderMore(BookmarkBatchSize);
            RebuildSubfolderCards();
            UpdateSelectionUi();
            Localizer.Apply(groupsHost);
        }

        // Heading row of a folder section: chevron + folder tile + name and
        // count on the left (the whole left side toggles the section),
        // actions on the right. Each heading is followed by the section body,
        // a panel that receives the cards in batches and is simply hidden
        // when the section is collapsed.
        void AddSectionHeading(BookmarkSectionData sec)
        {
            bool collapsed = _collapsedBookmarkSections.Contains(sec.Key);
            bool isFirst = groupsHost.Children.Count == 0;
            if (!isFirst)
            {
                groupsHost.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 32, 0, 0) });
            }

            var heading = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, isFirst ? 28 : 16, 0, 0) };
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var headingLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            var chevron = UiFactory.Icon(collapsed ? Glyphs.ChevronRight : BookmarkChevronDown, 12, Pal.Muted);
            chevron.VerticalAlignment = VerticalAlignment.Center;
            headingLeft.Children.Add(chevron);
            var folderIcon = UiFactory.Icon(Glyphs.FolderOpen, 16, Pal.Accent);
            folderIcon.HorizontalAlignment = HorizontalAlignment.Center;
            folderIcon.VerticalAlignment = VerticalAlignment.Center;
            headingLeft.Children.Add(new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(9),
                Background = Pal.Hover,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Child = folderIcon,
            });
            var headingTexts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            headingTexts.Children.Add(UiFactory.Text(sec.Heading, 15, Pal.Ink, UiWeight.SemiBold, trim: true));
            var subText = UiFactory.Text(
                collapsed ? $"{sec.Sub} · collapsed" : sec.Sub, 12, Pal.Muted, trim: true);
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
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(collapseButton,
                $"{(collapsed ? "Expand" : "Collapse")} folder {sec.ScopeLabel} / {sec.Heading}");
            ToolTipService.SetToolTip(collapseButton, collapsed ? "Expand folder" : "Collapse folder");
            collapseButton.Click += (_, _) => ToggleSection(sec.Key);
            heading.Children.Add(collapseButton);

            var headingActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            headingActions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Add, 14, Pal.Muted), null, 32,
                $"Add bookmark in {sec.ScopeLabel} / {sec.Heading}",
                () => OpenBookmarkForm(account, presetScopeId: sec.ScopeId, presetFolderId: sec.FolderKey)));
            if (sec.Folder is not null)
            {
                var capturedFolder = sec.Folder;
                headingActions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Edit, 14, Pal.Muted), null, 32,
                    $"Rename folder {capturedFolder.Name}",
                    () => OpenBookmarkFolderForm(account, capturedFolder)));
                headingActions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), null, 32,
                    $"Delete folder {capturedFolder.Name}",
                    () => ConfirmDeleteBookmarkFolder(account, capturedFolder)));
            }
            Grid.SetColumn(headingActions, 1);
            heading.Children.Add(headingActions);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(heading, $"Folder {sec.ScopeLabel} / {sec.Heading}");

            var body = new StackPanel
            {
                Spacing = 0,
                Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible,
            };
            // In plain folder browsing the subfolder cards above already say
            // where this folder's content lives, so an "Empty folder" box
            // under the heading would only repeat them.
            bool hasSubfolderCards = sec.Folder is not null &&
                _bookmarksQuery.Trim().Length == 0 && _bookmarksQuickFilter.Length == 0 &&
                _store.Data.BookmarkFolders.Any(f =>
                    f.AccountId == sec.ScopeId && (f.ParentId ?? "") == sec.FolderKey);
            if (sec.Items.Count == 0 && !hasSubfolderCards)
            {
                body.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(12),
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(16, 14, 16, 14),
                    Margin = new Thickness(0, 12, 0, 0),
                    Child = UiFactory.Text("Empty folder", 13, Pal.Muted),
                });
            }
            sectionBodies[sec.Key] = body;
            renderedCounts[sec.Key] = 0;
            sectionChevrons[sec.Key] = chevron;
            sectionSubTexts[sec.Key] = subText;
            sectionToggles[sec.Key] = collapseButton;

            groupsHost.Children.Add(heading);
            groupsHost.Children.Add(body);
        }

        // Applies the collapsed/expanded look to one already-built section.
        void StyleSection(BookmarkSectionData sec, bool collapsed)
        {
            if (sectionBodies.TryGetValue(sec.Key, out var body))
                body.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            if (sectionChevrons.TryGetValue(sec.Key, out var chevron))
                chevron.Kind = collapsed ? Glyphs.ChevronRight : BookmarkChevronDown;
            if (sectionSubTexts.TryGetValue(sec.Key, out var subText))
                subText.Text = collapsed ? Localizer.F("{0} · collapsed", sec.Sub) : sec.Sub;
            if (sectionToggles.TryGetValue(sec.Key, out var toggle))
            {
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle,
                    Localizer.F(collapsed ? "Expand folder {0} / {1}" : "Collapse folder {0} / {1}",
                        sec.ScopeLabel, sec.Heading));
                ToolTipService.SetToolTip(toggle,
                    Localizer.T(collapsed ? "Expand folder" : "Collapse folder"));
            }
        }

        void ToggleSection(string key)
        {
            bool collapsed = !_collapsedBookmarkSections.Remove(key);
            if (collapsed) _collapsedBookmarkSections.Add(key);

            var sec = sections.FirstOrDefault(s => s.Key == key);
            if (sec is not null) StyleSection(sec, collapsed);

            // Expanding brings back the cards skipped while the section was
            // closed; collapsing only hides what is already built.
            if (collapsed) UpdateLoadMore();
            else RenderMore(BookmarkBatchSize);
        }

        // Collapse all / Expand all: every section on the page at once.
        void SetAllCollapsed(bool collapsed)
        {
            foreach (var sec in sections)
            {
                if (collapsed) _collapsedBookmarkSections.Add(sec.Key);
                else _collapsedBookmarkSections.Remove(sec.Key);
                StyleSection(sec, collapsed);
            }
            if (collapsed) UpdateLoadMore();
            else RenderMore(BookmarkBatchSize);
        }

        // Builds the next batch of cards. Chunks stay aligned to rows of
        // three so the grid never breaks.
        void RenderMore(int cardBudget)
        {
            int budget = Math.Max(3, cardBudget);
            foreach (var sec in sections)
            {
                if (_collapsedBookmarkSections.Contains(sec.Key)) continue;
                if (sec.Items.Count == 0) continue;
                var body = sectionBodies[sec.Key];
                int done = renderedCounts[sec.Key];
                int remaining = sec.Items.Count - done;
                if (remaining <= 0) continue;
                int take = Math.Min(budget, remaining);
                if (take < remaining) take -= take % 3;
                if (take <= 0) take = Math.Min(3, remaining);
                var chunk = sec.Items.GetRange(done, take);
                body.Children.Add(BookmarkRows(chunk.Select(BookmarkCard)));
                renderedCounts[sec.Key] = done + take;
                budget -= take;
                if (budget <= 0) break;
            }
            UpdateLoadMore();
        }

        // True while some visible section still has cards waiting to be built.
        bool HasPendingCards() => sections.Any(sec =>
            !_collapsedBookmarkSections.Contains(sec.Key) &&
            renderedCounts.TryGetValue(sec.Key, out int done) && done < sec.Items.Count);

        void UpdateLoadMore()
        {
            bool pending = HasPendingCards();
            if (loadMoreButton is null)
            {
                if (!pending) return;
                var button = BmMakeButton(false, false, UiFactory.Icon(BookmarkChevronDown, 12, Pal.Muted), "Load more", 38,
                    "Load more bookmarks", () => RenderMore(BookmarkBatchSize));
                button.HorizontalAlignment = HorizontalAlignment.Center;
                button.Margin = new Thickness(0, 20, 0, 0);
                loadMoreButton = button;
                groupsHost.Children.Add(button);
            }
            loadMoreButton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        }

        // Syncs the Select all box, the "N selected" counter and the delete
        // buttons with the current selection (pruning ids that no longer exist).
        void UpdateSelectionUi()
        {
            var existingIds = new HashSet<string>(_store.Data.Bookmarks.Select(b => b.Id), StringComparer.Ordinal);
            _selectedBookmarkIds.RemoveWhere(id => !existingIds.Contains(id));

            var listed = new List<string>();
            foreach (var sec in sections)
                foreach (var b in sec.Items)
                    listed.Add(b.Id);
            int listedSelected = listed.Count(id => _selectedBookmarkIds.Contains(id));

            syncingSelectAll = true;
            selectAllCheck.IsEnabled = listed.Count > 0;
            selectAllCheck.IsChecked = listed.Count == 0 || listedSelected == 0
                ? false
                : listedSelected == listed.Count ? true : null;
            syncingSelectAll = false;

            int selectedCount = _selectedBookmarkIds.Count;
            selectionCountText.Text = Localizer.F("{0} selected", selectedCount);
            selectionCountText.Visibility = selectedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

            bool hasAny = scopes.Any(s => _store.Data.Bookmarks.Any(b => b.AccountId == s.AccountId));
            deleteSelectedButton.IsEnabled = selectedCount > 0;
            deleteSelectedButton.Opacity = selectedCount > 0 ? 1 : 0.4;
            deleteAllButton.IsEnabled = hasAny;
            deleteAllButton.Opacity = hasAny ? 1 : 0.4;
        }

        // Select all box: ticks/clears every bookmark currently listed
        // (search + folder filter applied) and mirrors it on built cards.
        void SetAllListedSelected(bool selected)
        {
            if (syncingSelectAll) return;
            foreach (var sec in sections)
                foreach (var b in sec.Items)
                {
                    if (selected) _selectedBookmarkIds.Add(b.Id);
                    else _selectedBookmarkIds.Remove(b.Id);
                }
            syncingCardChecks = true;
            foreach (var (id, check) in cardChecks)
                check.IsChecked = selected && _selectedBookmarkIds.Contains(id);
            syncingCardChecks = false;
            UpdateSelectionUi();
        }

        void DeleteSelectedBookmarks()
        {
            var scopeIds = new HashSet<string>(scopes.Select(s => s.AccountId), StringComparer.Ordinal);
            var doomed = _store.Data.Bookmarks
                .Where(b => scopeIds.Contains(b.AccountId) && _selectedBookmarkIds.Contains(b.Id))
                .Select(b => b.Id).ToList();
            if (doomed.Count == 0) return;
            string subtitle = doomed.Count == 1 ? "1 selected bookmark" : $"{doomed.Count} selected bookmarks";
            ConfirmDeleteBookmarks("Delete selected bookmarks", subtitle,
                "The selected bookmarks are removed from this account and shared bookmarks. This cannot be undone.",
                doomed);
        }

        void DeleteAllBookmarks()
        {
            var scopeIds = new HashSet<string>(scopes.Select(s => s.AccountId), StringComparer.Ordinal);
            var doomed = _store.Data.Bookmarks.Where(b => scopeIds.Contains(b.AccountId)).Select(b => b.Id).ToList();
            if (doomed.Count == 0) return;
            string subtitle = doomed.Count == 1 ? "1 bookmark" : $"{doomed.Count} bookmarks";
            ConfirmDeleteBookmarks("Delete all bookmarks", subtitle,
                "All bookmarks in this account and shared bookmarks are removed. Folders and installed apps stay. This cannot be undone.",
                doomed);
        }

        void AddEmptyState(string query)
        {
            var emptyBody = new StackPanel
            {
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var starBig = UiFactory.Icon(Glyphs.Star, 28, Pal.StarGold);
            starBig.HorizontalAlignment = HorizontalAlignment.Center;
            emptyBody.Children.Add(starBig);
            string quickLabel = Array.Find(BookmarkQuickFilters, q => q.Key == _bookmarksQuickFilter).Label ?? "";
            var emptyText = UiFactory.Text(
                query.Length > 0
                    ? $"Nothing matches \u201C{_bookmarksQuery}\u201D."
                    : _bookmarksQuickFilter.Length > 0
                        ? Localizer.F("Nothing matches the quick filter \u201C{0}\u201D.", Localizer.T(quickLabel))
                        : Localizer.T("No bookmarks yet. Use the star in the address bar, or Add bookmark above."),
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

        // Cancel sorting: clears the search text and the quick filter and
        // returns the tree to this account's own (personal) bookmarks.
        void ClearBookmarkFilters()
        {
            if (clearingFilters) return;
            clearingFilters = true;
            _bookmarksQuery = "";
            searchBox.Text = "";
            _bookmarksFolderFilter = account.Id;
            _bookmarksQuickFilter = "";
            if (quickCombo.SelectedIndex != 0) quickCombo.SelectedIndex = 0;
            clearingFilters = false;
            RebuildTree();
            RebuildGroups();
        }

        searchBox.TextChanged += (_, _) =>
        {
            if (clearingFilters) return;
            _bookmarksQuery = searchBox.Text;
            RebuildGroups();
        };
        quickCombo.SelectionChanged += (_, _) =>
        {
            if (clearingFilters) return;
            int selected = quickCombo.SelectedIndex;
            _bookmarksQuickFilter = selected >= 0 && selected < BookmarkQuickFilters.Length
                ? BookmarkQuickFilters[selected].Key
                : "";
            RebuildGroups();
        };
        selectAllCheck.Checked += (_, _) => SetAllListedSelected(true);
        selectAllCheck.Unchecked += (_, _) => SetAllListedSelected(false);

        // The page is split into two full-height columns: the folder tree
        // (280px, stretching from the top of the page to the bottom, with
        // its own scroll) on the left, and everything else on the right --
        // the header/search/tools block on top and the scrolling cards
        // below it in the remaining height.
        var treeBorder = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = Pal.Chrome,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 10, 8, 10),
            Child = treeScroll,
        };
        // Right column split into two bubble cards with borders: the top
        // card holds every filter/control component (title and actions,
        // search, quick filter, clear, selection tools), and the card
        // below it holds the bookmarks themselves (subfolder cards and
        // bookmark cards, scrolling inside the card).
        var filtersCard = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Pal.Chrome,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14),
            Child = topBlock,
        };
        var bookmarksCard = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Pal.Chrome,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Child = rightScroll,
        };
        var rightPane = new Grid { RowSpacing = 16 };
        rightPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rightPane.Children.Add(filtersCard);
        Grid.SetRow(bookmarksCard, 1);
        rightPane.Children.Add(bookmarksCard);

        var pageRoot = new Grid
        {
            Margin = new Thickness(20, 20, 20, 20),
            ColumnSpacing = 20,
        };
        pageRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
        pageRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pageRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        pageRoot.Children.Add(treeBorder);
        Grid.SetColumn(rightPane, 1);
        pageRoot.Children.Add(rightPane);

        // Lazy loading: pull the next batch when the end of the cards pane
        // comes into view, and keep topping up while a batch fills less
        // than the viewport (short lists then behave like a normal page).
        rightScroll.ViewChanged += (_, _) =>
        {
            if (HasPendingCards() &&
                rightScroll.ScrollableHeight - (rightScroll.VerticalOffset + rightScroll.ViewportHeight) < 240)
                RenderMore(BookmarkBatchSize);
        };
        groupsHost.SizeChanged += (_, _) => RootGrid.DispatcherQueue.TryEnqueue(() =>
        {
            if (HasPendingCards() &&
                rightScroll.ScrollableHeight < rightScroll.ViewportHeight + 240)
                RenderMore(BookmarkBatchSize);
        });

        RebuildGroups();
        return PageShell(pageRoot);
    }

    private static bool IsFromCheckBox(object? source)
    {
        var cur = source as DependencyObject;
        while (cur is not null)
        {
            if (cur is CheckBox) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    // Confirmation modal before deleting bookmarks (selected or all).
    private void ConfirmDeleteBookmarks(string title, string subtitle, string message, IReadOnlyCollection<string> ids)
    {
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
            var doomed = new HashSet<string>(ids, StringComparer.Ordinal);
            _store.Data.Bookmarks.RemoveAll(b => doomed.Contains(b.Id));
            _selectedBookmarkIds.RemoveWhere(doomed.Contains);
            _store.Save();
            CloseOverlay();
            RefreshContentVisibility();
            RefreshToolbar();
            RefreshBookmarksPanelContent();
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay("bookmarks-delete", OverlayCard(root, OverlayWidth(448)));
    }

    private async Task<Windows.Storage.StorageFile?> PickBookmarkSaveFileAsync(string suggestedName)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = suggestedName,
            };
            picker.FileTypeChoices.Add("HTML file", new List<string> { ".html" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSaveFileAsync();
        }
        catch
        {
            return null;
        }
    }

    private async Task ExportBookmarksFileAsync(Account account)
    {
        try
        {
            var file = await PickBookmarkSaveFileAsync("bookmarks");
            if (file is null) return;
            var scopeIds = new HashSet<string>(StringComparer.Ordinal)
            {
                AppStore.GeneralBookmarksAccountId,
                account.Id,
            };
            int count = _store.Data.Bookmarks.Count(b => scopeIds.Contains(b.AccountId));
            string html = BuildBookmarksHtml(account);
            await Windows.Storage.FileIO.WriteTextAsync(file, html, Windows.Storage.Streams.UnicodeEncoding.Utf8);
            await ShowMessageAsync("Export bookmarks",
                $"Exported {count} {(count == 1 ? "bookmark" : "bookmarks")} to {file.Name}.");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Export failed", ex.Message);
        }
    }

    // Builds a Chrome-compatible Netscape bookmark file (the format the
    // Import button reads): the shared folders at the top level and, when
    // they hold anything, this account's own folders under a folder named
    // after the account so the two scopes stay apart after a re-import.
    private string BuildBookmarksHtml(Account account)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<!-- This is an automatically generated file. -->");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine("<TITLE>Bookmarks</TITLE>");
        sb.AppendLine("<H1>Bookmarks</H1>");
        sb.AppendLine("<DL><p>");
        AppendBookmarkScopeHtml(sb, AppStore.GeneralBookmarksAccountId, 1);
        if (!string.Equals(account.Id, AppStore.GeneralBookmarksAccountId, StringComparison.Ordinal))
        {
            bool hasOwnFolders = _store.Data.BookmarkFolders.Any(f => f.AccountId == account.Id);
            bool hasOwnBookmarks = _store.Data.Bookmarks.Any(b => b.AccountId == account.Id);
            if (hasOwnFolders || hasOwnBookmarks)
            {
                sb.AppendLine($"    <DT><H3>{System.Net.WebUtility.HtmlEncode(account.Name)}</H3>");
                sb.AppendLine("    <DL><p>");
                AppendBookmarkScopeHtml(sb, account.Id, 2);
                sb.AppendLine("    </DL><p>");
            }
        }
        sb.AppendLine("</DL><p>");
        return sb.ToString();
    }

    private void AppendBookmarkScopeHtml(StringBuilder sb, string scopeId, int depth)
    {
        var folders = _store.Data.BookmarkFolders.Where(f => f.AccountId == scopeId).ToList();
        var folderIds = new HashSet<string>(folders.Select(f => f.Id), StringComparer.Ordinal);
        var bookmarks = _store.Data.Bookmarks.Where(b => b.AccountId == scopeId).ToList();
        string FolderKeyOf(BookmarkItem b) =>
            !string.IsNullOrEmpty(b.FolderId) && folderIds.Contains(b.FolderId) ? b.FolderId : "";

        void WriteNodes(string parentId, int level)
        {
            if (level - depth > 32) return; // malformed cyclic folders: never hang
            string indent = new string(' ', level * 4);
            foreach (var b in bookmarks.Where(b => FolderKeyOf(b) == parentId))
            {
                string title = string.IsNullOrWhiteSpace(b.Title) ? b.Url : b.Title;
                sb.AppendLine($"{indent}<DT><A HREF=\"{System.Net.WebUtility.HtmlEncode(b.Url)}\">{System.Net.WebUtility.HtmlEncode(title)}</A>");
            }
            foreach (var f in folders
                .Where(f => (folderIds.Contains(f.ParentId ?? "") ? f.ParentId! : "") == parentId)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Id, StringComparer.Ordinal))
            {
                sb.AppendLine($"{indent}<DT><H3>{System.Net.WebUtility.HtmlEncode(f.Name)}</H3>");
                sb.AppendLine($"{indent}<DL><p>");
                WriteNodes(f.Id, level + 1);
                sb.AppendLine($"{indent}</DL><p>");
            }
        }
        WriteNodes("", depth);
    }

    private async Task ImportBookmarksFileAsync()
    {
        var file = await PickBookmarkFileAsync();
        if (file is null) return;
        try
        {
            var text = await Windows.Storage.FileIO.ReadTextAsync(file);
            var result = _store.ImportBookmarks(text, AppStore.GeneralBookmarksAccountId);
            _store.Save();
            RefreshContentVisibility();
            RefreshToolbar();
            RefreshBookmarksPanelContent();
            await ShowMessageAsync("Import bookmarks",
                result.Added == 0 && result.FoldersCreated == 0 && result.FoldersAssigned == 0
                    ? "No new bookmarks in that file (everything is already in Shared bookmarks)."
                    : $"Imported {result.Added} new bookmarks into Shared bookmarks ({result.FoldersCreated} folders created, {result.FoldersAssigned} filed into their folders).");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Import failed", ex.Message);
        }
    }
}