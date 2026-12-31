using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Bookmarks side panel (the first sidebar button below the app icon).
// It is the pane of BookmarksSplitView (MainWindow.xaml) in Overlay mode:
// it floats above the page content instead of occupying a layout column,
// so opening it never resizes the content (WebView2 included).
// The root slide mirrors the bookmarks page folder tree (All bookmarks,
// account + shared scopes, Bookmarks outside folders, nested folders).
// Selecting a folder opens a new slide with its subfolders and bookmarks
// (slide animation); each drill-down slide carries a Back button that
// slides back in the opposite direction. The panel's right edge is a
// mouse-drag resize grip that sets SplitView.OpenPaneLength.
public sealed partial class MainWindow
{
    private const double BookmarksPanelMinWidth = 220;
    private const double BookmarksPanelMaxWidth = 560;
    private const double BookmarksPanelMinContentWidth = 320;
    private const int BookmarksPanelSlideMs = 260;

    private bool _bookmarksPanelOpen;
    private bool _bookmarksPanelAnimating;
    private double _bookmarksPanelWidth = 320;
    private string? _bookmarksPanelAccountId;
    private Storyboard? _bookmarksPanelStoryboard;
    private Grid _bookmarksPanelViewport = null!;
    private readonly List<BookmarksPanelSlide> _bookmarksPanelSlides = new();
    private readonly HashSet<string> _bookmarksPanelCollapsedNodes = new(StringComparer.Ordinal);

    private sealed class BookmarksPanelSlide
    {
        public required string FilterKey { get; init; }
        public required string Title { get; init; }
        public required FrameworkElement View { get; init; }
        public ScrollViewer? Scroll { get; init; }
    }

    // Panel exposing the protected UIElement.ProtectedCursor so the
    // resize grip shows the horizontal resize cursor on hover.
    private sealed class ResizeGripPanel : Panel
    {
        public void UseHorizontalResizeCursor() => UseResizeCursor(InputSystemCursorShape.SizeWestEast);

        public void UseResizeCursor(InputSystemCursorShape shape)
        {
            try
            {
                ProtectedCursor = InputSystemCursor.Create(shape);
            }
            catch { }
        }

        protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
        {
            foreach (UIElement child in Children) child.Measure(availableSize);
            return new Windows.Foundation.Size(
                double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
        }

        protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
        {
            foreach (UIElement child in Children)
                child.Arrange(new Windows.Foundation.Rect(0, 0, finalSize.Width, finalSize.Height));
            return finalSize;
        }
    }

    /* ------------------------------------------------------------ build */

    private void BuildBookmarksPanel()
    {
        _bookmarksPanelViewport = new Grid
        {
            Background = Pal.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _bookmarksPanelViewport.SizeChanged += (_, e) =>
        {
            _bookmarksPanelViewport.Clip = new RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height),
            };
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
        AutomationProperties.SetName(grip, "Resize bookmarks panel");
        ToolTipService.SetToolTip(grip, "Resize bookmarks panel");
        WireBookmarksPanelResize(grip);

        // Light-dismiss is off (the pane closes only through this code);
        // if the pane is ever closed externally, keep the open flag and
        // the sidebar button visual in sync with the SplitView.
        BookmarksSplitView.PaneClosed += (_, _) =>
        {
            if (!_bookmarksPanelOpen) return;
            _bookmarksPanelOpen = false;
            _bookmarksPanelAccountId = null;
            if (_bookmarksPanelViewport is not null)
            {
                _bookmarksPanelViewport.Children.Clear();
                _bookmarksPanelSlides.Clear();
            }
            ApplyBookmarksButtonVisual();
        };

        // LightDismissOverlayMode=Off only hides the dimming; a press
        // outside the pane still tries to light-dismiss it (the outer
        // dismiss popup even covers the sidebar strip, so a sidebar
        // press never reaches its button). When that press is over a
        // sidebar button, cancel the dismiss and queue the button's
        // toggle instead, so switching panels works in one click.
        // Presses elsewhere keep the normal light-dismiss close.
        // Programmatic closes clear _bookmarksPanelOpen first, so
        // they always pass through.
        BookmarksSplitView.PaneClosing += (_, args) =>
        {
            if (!_bookmarksPanelOpen) return;
            if (QueueSidebarToggleForCursor()) args.Cancel = true;
        };

        var root = new Grid();
        root.Children.Add(_bookmarksPanelViewport);
        root.Children.Add(grip);
        BookmarksPanelHost.Child = root;
        Localizer.Apply(root);
    }

    private void WireBookmarksPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = BookmarksSplitView.OpenPaneLength > 0
                ? BookmarksSplitView.OpenPaneLength : _bookmarksPanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // RTL: the pane opens from the right, so dragging left widens it.
            SetBookmarksPanelWidth(startWidth + (Localizer.IsArabic ? startX - x : x - startX));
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

    private double ClampBookmarksPanelWidth(double width)
    {
        // Overlay pane: it floats above the content and never shrinks it,
        // but keep at least MinContentWidth of the workspace uncovered
        // (matters on small 13" screens).
        double workspaceW = WorkspaceScreen.ActualWidth > 0 ? WorkspaceScreen.ActualWidth : 1280;
        double maxAvailable = workspaceW - BookmarksPanelMinContentWidth;
        double max = Math.Max(BookmarksPanelMinWidth, Math.Min(BookmarksPanelMaxWidth, maxAvailable));
        return Math.Clamp(width, BookmarksPanelMinWidth, max);
    }

    private void SetBookmarksPanelWidth(double width)
    {
        _bookmarksPanelWidth = ClampBookmarksPanelWidth(width);
        BookmarksSplitView.OpenPaneLength = _bookmarksPanelWidth;
    }

    private void ToggleBookmarksPanel()
    {
        if (_bookmarksPanelOpen) CloseBookmarksPanel();
        else OpenBookmarksPanel();
    }

    private void OpenBookmarksPanel()
    {
        if (ActiveAccount is null) return;
        // All panels share the left edge: show only one at a time.
        CloseAppsPanel();
        CloseSocialPanel();
        CloseAiPanel();
        CloseBackendPanel();
        CloseDeveloperPanel();
        CloseDesignPanel();
        CloseJobsPanel();
        CloseAccountPanel();
        if (_bookmarksPanelOpen)
        {
            RefreshBookmarksPanelAccount();
            return;
        }
        _bookmarksPanelOpen = true;
        _bookmarksPanelAccountId = ActiveAccount.Id;
        BookmarksSplitView.OpenPaneLength = ClampBookmarksPanelWidth(_bookmarksPanelWidth);
        BookmarksSplitView.IsPaneOpen = true;
        ApplyBookmarksButtonVisual();
        ResetBookmarksPanelToRoot();
    }

    private void CloseBookmarksPanel()
    {
        if (!_bookmarksPanelOpen && !BookmarksSplitView.IsPaneOpen) return;
        StopBookmarksPanelAnimation();
        // Clear the flag before closing the pane so the PaneClosed
        // handler above (external-close sync) stays a no-op here.
        _bookmarksPanelOpen = false;
        _bookmarksPanelAccountId = null;
        BookmarksSplitView.IsPaneOpen = false;
        if (_bookmarksPanelViewport is not null)
        {
            _bookmarksPanelViewport.Children.Clear();
            _bookmarksPanelSlides.Clear();
        }
        ApplyBookmarksButtonVisual();
    }

    private void ApplyBookmarksButtonVisual()
    {
        if (SidebarBookmarksBtn is null) return;
        bool selected = _bookmarksPanelOpen || IsSidebarPageActive("bookmarks");
        if (SidebarBookmarksBtn.Content is MaterialIcon icon)
            icon.Foreground = selected ? Pal.Accent : Pal.StrongText;
        SidebarBookmarksBtn.Background = selected ? Pal.SidebarSelected : Pal.Transparent;
        SidebarBookmarksBtn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        SidebarBookmarksBtn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
        RefreshCustomSidebarButtonVisuals();
    }

    /* ------------------------------------------------------------ refresh hooks */

    // Account switched while the panel is open: back to the tree of the
    // new account (its scope + shared bookmarks differ per account).
    private void RefreshBookmarksPanelAccount()
    {
        if (!_bookmarksPanelOpen) return;
        var account = ActiveAccount;
        if (account is null) { CloseBookmarksPanel(); return; }
        if (!string.Equals(_bookmarksPanelAccountId, account.Id, StringComparison.Ordinal))
        {
            _bookmarksPanelAccountId = account.Id;
            ResetBookmarksPanelToRoot();
        }
    }

    // Bookmark data changed (star toggle, form save, language switch):
    // rebuild the panel from the tree slide so counts and lists stay current.
    private void RefreshBookmarksPanelContent()
    {
        if (!_bookmarksPanelOpen) return;
        var account = ActiveAccount;
        if (account is null) { CloseBookmarksPanel(); return; }
        _bookmarksPanelAccountId = account.Id;
        ResetBookmarksPanelToRoot();
    }

    private void RefreshBookmarksPanelTheme()
    {
        if (BookmarksPanelHost is null) return;
        BookmarksPanelHost.Background = Pal.Surface;
        BookmarksPanelHost.BorderBrush = Pal.LineSoft;
        ApplyBookmarksButtonVisual();
        if (_bookmarksPanelOpen) ResetBookmarksPanelToRoot();
    }

    /* ------------------------------------------------------------ slides + animation */

    private void ResetBookmarksPanelToRoot()
    {
        StopBookmarksPanelAnimation();
        if (_bookmarksPanelViewport is null) return;
        _bookmarksPanelViewport.Children.Clear();
        _bookmarksPanelSlides.Clear();
        var account = ActiveAccount;
        if (account is null) { CloseBookmarksPanel(); return; }
        var slide = BuildBookmarksRootSlide(account);
        _bookmarksPanelSlides.Add(slide);
        slide.View.RenderTransform = new TranslateTransform();
        _bookmarksPanelViewport.Children.Add(slide.View);
    }

    private double BookmarksPanelSlideWidth()
    {
        double w = _bookmarksPanelViewport.ActualWidth;
        if (w <= 0) w = BookmarksSplitView.OpenPaneLength;
        if (w <= 0) w = _bookmarksPanelWidth;
        return Math.Max(1, w);
    }

    private void StopBookmarksPanelAnimation()
    {
        if (_bookmarksPanelStoryboard is not null)
        {
            try { _bookmarksPanelStoryboard.Stop(); } catch { }
            _bookmarksPanelStoryboard = null;
        }
        _bookmarksPanelAnimating = false;
    }

    private void RunBookmarksPanelSlide(TranslateTransform incoming, double incomingFrom,
        TranslateTransform outgoing, double outgoingTo, Action completed)
    {
        _bookmarksPanelAnimating = true;
        incoming.X = incomingFrom;
        outgoing.X = 0;
        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(BookmarksPanelSlideMs));
        var incomingAnim = new DoubleAnimation
        {
            From = incomingFrom,
            To = 0,
            Duration = duration,
            EasingFunction = ease,
        };
        var outgoingAnim = new DoubleAnimation
        {
            From = 0,
            To = outgoingTo,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(incomingAnim, incoming);
        Storyboard.SetTargetProperty(incomingAnim, "X");
        Storyboard.SetTarget(outgoingAnim, outgoing);
        Storyboard.SetTargetProperty(outgoingAnim, "X");
        var sb = new Storyboard();
        sb.Children.Add(incomingAnim);
        sb.Children.Add(outgoingAnim);
        sb.Completed += (_, _) =>
        {
            if (ReferenceEquals(_bookmarksPanelStoryboard, sb)) _bookmarksPanelStoryboard = null;
            _bookmarksPanelAnimating = false;
            incoming.X = 0;
            outgoing.X = 0;
            completed();
        };
        _bookmarksPanelStoryboard = sb;
        sb.Begin();
    }

    private BookmarksPanelSlide BuildBookmarksPanelSlide(string filterKey, string title,
        bool canGoBack, FrameworkElement body, ScrollViewer? scroll = null)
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

        if (canGoBack)
        {
            var back = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Back, 14, Pal.Ink), null, 30,
                "Back", () => GoBackBookmarksPanelSlide());
            back.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(back, 0);
            header.Children.Add(back);
        }
        else
        {
            var icon = UiFactory.Icon(Glyphs.Bookmark, 16, Pal.Accent);
            icon.Margin = new Thickness(7, 0, 7, 0);
            icon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(icon, 0);
            header.Children.Add(icon);
        }

        var titleText = UiFactory.Text(title, 14, Pal.Ink, UiWeight.SemiBold, trim: true);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.Margin = new Thickness(4, 0, 4, 0);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var close = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 13, Pal.Ink), null, 30,
            "Close", () => CloseBookmarksPanel());
        close.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(close, 2);
        header.Children.Add(close);

        root.Children.Add(header);

        var divider = new Border { Height = 1, Background = Pal.LineSoft };
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        if (scroll is null)
        {
            scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
        }
        scroll.Content = body;
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        Localizer.Apply(root);
        return new BookmarksPanelSlide
        {
            FilterKey = filterKey,
            Title = title,
            View = root,
            Scroll = scroll,
        };
    }

    private void NavigateBookmarksPanelForward(string filterKey, string title, FrameworkElement body,
        ScrollViewer? scroll = null)
    {
        if (_bookmarksPanelAnimating || !_bookmarksPanelOpen) return;
        var slide = BuildBookmarksPanelSlide(filterKey, title, true, body, scroll);
        BookmarksPanelSlide? previous = _bookmarksPanelSlides.Count > 0 ? _bookmarksPanelSlides[^1] : null;
        _bookmarksPanelSlides.Add(slide);
        double width = BookmarksPanelSlideWidth();
        var incomingT = new TranslateTransform { X = width };
        slide.View.RenderTransform = incomingT;
        _bookmarksPanelViewport.Children.Add(slide.View);
        if (previous is null)
        {
            incomingT.X = 0;
            return;
        }
        var previousT = previous.View.RenderTransform as TranslateTransform;
        if (previousT is null)
        {
            previousT = new TranslateTransform();
            previous.View.RenderTransform = previousT;
        }
        RunBookmarksPanelSlide(incomingT, width, previousT, -width, () =>
        {
            _bookmarksPanelViewport.Children.Remove(previous.View);
        });
    }

    private void GoBackBookmarksPanelSlide()
    {
        if (_bookmarksPanelAnimating || !_bookmarksPanelOpen || _bookmarksPanelSlides.Count <= 1) return;
        var current = _bookmarksPanelSlides[^1];
        _bookmarksPanelSlides.RemoveAt(_bookmarksPanelSlides.Count - 1);
        var target = _bookmarksPanelSlides[^1];
        double width = BookmarksPanelSlideWidth();

        var incomingT = new TranslateTransform { X = -width };
        target.View.RenderTransform = incomingT;
        _bookmarksPanelViewport.Children.Add(target.View);

        var currentT = current.View.RenderTransform as TranslateTransform;
        if (currentT is null)
        {
            currentT = new TranslateTransform();
            current.View.RenderTransform = currentT;
        }
        RunBookmarksPanelSlide(incomingT, -width, currentT, width, () =>
        {
            _bookmarksPanelViewport.Children.Remove(current.View);
        });
    }

    /* ------------------------------------------------------------ root slide (folder tree) */

    private BookmarksPanelSlide BuildBookmarksRootSlide(Account account)
    {
        var scopes = new[]
        {
            (AccountId: account.Id, Label: account.Name),
            (AccountId: AppStore.GeneralBookmarksAccountId, Label: "Shared (all accounts)"),
        };
        var treeHost = new StackPanel
        {
            Spacing = 2,
            Padding = new Thickness(8, 8, 8, 12),
        };
        var treeScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        void RebuildTree()
        {
            double offset = treeScroll.VerticalOffset;
            treeHost.Children.Clear();
            int totalAll = scopes.Sum(s => _store.Data.Bookmarks.Count(b => b.AccountId == s.AccountId));
            treeHost.Children.Add(BookmarksPanelTreeRow(
                Localizer.T("All bookmarks"), Glyphs.StarFill, Pal.StarGold, totalAll, 0, false, true,
                () => OpenBookmarksPanelAllBookmarksSlide(account), null));

            foreach (var (scopeId, scopeLabel) in scopes)
            {
                var scopeFolders = _store.Data.BookmarkFolders
                    .Where(f => f.AccountId == scopeId).ToList();
                var scopeFolderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
                var scopeItems = _store.Data.Bookmarks
                    .Where(b => b.AccountId == scopeId).ToList();
                string ScopeFolderKeyOf(BookmarkItem b) =>
                    !string.IsNullOrEmpty(b.FolderId) && scopeFolderIds.Contains(b.FolderId) ? b.FolderId : "";
                var directCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var b in scopeItems)
                {
                    string k = ScopeFolderKeyOf(b);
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

                string shownScope = scopeId == AppStore.GeneralBookmarksAccountId
                    ? Localizer.T(scopeLabel) : scopeLabel;
                bool scopeHasChildren = scopeFolders.Count > 0 || directCounts.GetValueOrDefault("") > 0;
                bool scopeExpanded = !scopeHasChildren || !_bookmarksPanelCollapsedNodes.Contains(scopeId);
                string capturedScopeId = scopeId;
                string capturedShownScope = shownScope;
                treeHost.Children.Add(BookmarksPanelTreeRow(
                    shownScope,
                    scopeId == AppStore.GeneralBookmarksAccountId ? Glyphs.People : MaterialIconKind.Account,
                    Pal.Accent, scopeItems.Count, 0, scopeHasChildren, scopeExpanded,
                    () => OpenBookmarksPanelScopeSlide(capturedScopeId, capturedShownScope),
                    () =>
                    {
                        ToggleBookmarksPanelNode(scopeId);
                        RebuildTree();
                    }));
                if (!scopeExpanded) continue;

                treeHost.Children.Add(BookmarksPanelTreeRow(
                    Localizer.T("Bookmarks outside folders"), Glyphs.FolderOpen, Pal.Muted,
                    directCounts.GetValueOrDefault(""), 1, false, true,
                    () => OpenBookmarksPanelFolderSlide(capturedScopeId, ""), null));

                void AddFolderNode(BookmarkFolder folder, int depth, HashSet<string> visiting)
                {
                    if (!visiting.Add(folder.Id)) return;
                    var kids = childrenByParent.TryGetValue(folder.Id, out var k)
                        ? k : new List<BookmarkFolder>();
                    string key = scopeId + "|" + folder.Id;
                    bool expanded = kids.Count == 0 || !_bookmarksPanelCollapsedNodes.Contains(key);
                    var capturedFolder = folder;
                    treeHost.Children.Add(BookmarksPanelTreeRow(
                        folder.Name, MaterialIconKind.Folder, Pal.Accent,
                        RecursiveCount(folder.Id, new HashSet<string>(StringComparer.Ordinal)),
                        depth, kids.Count > 0, expanded,
                        () => OpenBookmarksPanelFolderSlide(capturedScopeId, capturedFolder.Id),
                        () =>
                        {
                            ToggleBookmarksPanelNode(key);
                            RebuildTree();
                        }));
                    if (expanded)
                        foreach (var kid in kids) AddFolderNode(kid, depth + 1, visiting);
                    visiting.Remove(folder.Id);
                }

                if (childrenByParent.TryGetValue("", out var topFolders))
                    foreach (var top in topFolders)
                        AddFolderNode(top, 1, new HashSet<string>(StringComparer.Ordinal));
            }
            Localizer.Apply(treeHost);
            if (offset > 0)
                RootGrid.DispatcherQueue.TryEnqueue(() => treeScroll.ChangeView(0, offset, null, true));
        }

        RebuildTree();
        return BuildBookmarksPanelSlide("@tree", Localizer.T("Bookmarks"), false, treeHost, treeScroll);
    }

    private void ToggleBookmarksPanelNode(string key)
    {
        if (!_bookmarksPanelCollapsedNodes.Remove(key))
            _bookmarksPanelCollapsedNodes.Add(key);
    }

    private FrameworkElement BookmarksPanelTreeRow(string label, MaterialIconKind iconKind, Brush iconBrush,
        int count, int depth, bool hasChildren, bool expanded, Action? onOpen, Action? onToggleCollapse)
    {
        var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(depth * 12 + 2, 0, 2, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (onToggleCollapse is not null && hasChildren)
        {
            var chevron = BmMakeButton(false, true,
                UiFactory.Icon(expanded ? MaterialIconKind.ChevronDown : Glyphs.ChevronRight, 13, Pal.Muted),
                null, 22, expanded ? "Collapse folder" : "Expand folder", onToggleCollapse);
            chevron.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(chevron);
        }
        else
        {
            row.Children.Add(new Border
            {
                Width = 22,
                Height = 22,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var icon = UiFactory.Icon(iconKind, 15, iconBrush);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 1);
        row.Children.Add(icon);

        var labelText = UiFactory.Text(label, 13, Pal.Ink, UiWeight.Medium, trim: true);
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
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Transparent,
            Child = row,
        };
        AutomationProperties.SetName(surface, label);
        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Transparent;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
            onOpen?.Invoke();
        };
        return surface;
    }

    /* ------------------------------------------------------------ slide builders */

    private void OpenBookmarksPanelAllBookmarksSlide(Account account)
    {
        var body = BuildBookmarksPanelAllBookmarksBody(account);
        NavigateBookmarksPanelForward("@all", Localizer.T("All bookmarks"), body);
    }

    private void OpenBookmarksPanelScopeSlide(string scopeId, string title)
    {
        var body = BuildBookmarksPanelScopeBody(scopeId);
        NavigateBookmarksPanelForward(scopeId, title, body);
    }

    private void OpenBookmarksPanelFolderSlide(string scopeId, string folderId)
    {
        if (_bookmarksPanelAnimating || !_bookmarksPanelOpen) return;
        string title;
        if (folderId.Length == 0)
        {
            title = Localizer.T("Bookmarks outside folders");
        }
        else
        {
            var folder = _store.Data.BookmarkFolders.FirstOrDefault(f =>
                f.AccountId == scopeId && f.Id == folderId);
            if (folder is null) return;
            title = folder.Name;
        }
        var body = BuildBookmarksPanelFolderBody(scopeId, folderId);
        NavigateBookmarksPanelForward(scopeId + "|" + folderId, title, body);
    }

    private FrameworkElement BuildBookmarksPanelAllBookmarksBody(Account account)
    {
        var panel = new StackPanel { Spacing = 2, Padding = new Thickness(8, 8, 8, 12) };
        void AddScope(string scopeId, string label)
        {
            var items = _store.Data.Bookmarks.Where(b => b.AccountId == scopeId).ToList();
            var heading = UiFactory.Text(label, 11, Pal.Muted, UiWeight.SemiBold, trim: true);
            heading.Margin = new Thickness(8, 8, 8, 2);
            panel.Children.Add(heading);
            if (items.Count == 0)
            {
                var empty = UiFactory.Text(Localizer.T("No bookmarks"), 12, Pal.Muted);
                empty.Margin = new Thickness(8, 2, 8, 4);
                panel.Children.Add(empty);
                return;
            }
            foreach (var item in items)
                panel.Children.Add(BookmarksPanelBookmarkRow(item));
        }
        AddScope(account.Id, account.Name);
        AddScope(AppStore.GeneralBookmarksAccountId, Localizer.T("Shared (all accounts)"));
        Localizer.Apply(panel);
        return panel;
    }

    private FrameworkElement BuildBookmarksPanelScopeBody(string scopeId)
    {
        var panel = new StackPanel { Spacing = 2, Padding = new Thickness(8, 8, 8, 12) };
        var items = _store.Data.Bookmarks.Where(b => b.AccountId == scopeId).ToList();
        if (items.Count == 0)
        {
            panel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 6, 0, 0),
                Child = UiFactory.Text(Localizer.T("No bookmarks"), 12, Pal.Muted),
            });
        }
        else
        {
            foreach (var item in items)
                panel.Children.Add(BookmarksPanelBookmarkRow(item));
        }
        Localizer.Apply(panel);
        return panel;
    }

    private FrameworkElement BuildBookmarksPanelFolderBody(string scopeId, string folderId)
    {
        var panel = new StackPanel { Spacing = 2, Padding = new Thickness(8, 8, 8, 12) };
        var scopeFolders = _store.Data.BookmarkFolders
            .Where(f => f.AccountId == scopeId).ToList();
        var folderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
        string FolderKeyOf(BookmarkItem b) =>
            !string.IsNullOrEmpty(b.FolderId) && folderIds.Contains(b.FolderId) ? b.FolderId : "";

        if (folderId.Length > 0)
        {
            var children = scopeFolders
                .Where(f => (folderIds.Contains(f.ParentId ?? "") ? f.ParentId! : "") == folderId)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Id, StringComparer.Ordinal)
                .ToList();
            if (children.Count > 0)
            {
                var heading = UiFactory.Text(Localizer.T("Subfolders"), 11, Pal.Muted, UiWeight.SemiBold);
                heading.Margin = new Thickness(8, 4, 8, 2);
                panel.Children.Add(heading);
                foreach (var child in children)
                {
                    int count = BookmarksPanelRecursiveCount(scopeId, scopeFolders, child.Id);
                    panel.Children.Add(BookmarksPanelSubfolderRow(scopeId, child, count));
                }
                panel.Children.Add(new Border
                {
                    Height = 1,
                    Background = Pal.LineSoft,
                    Margin = new Thickness(8, 6, 8, 6),
                });
            }
        }

        var items = _store.Data.Bookmarks
            .Where(b => b.AccountId == scopeId && FolderKeyOf(b) == folderId)
            .ToList();
        if (items.Count == 0)
        {
            panel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 6, 0, 0),
                Child = UiFactory.Text(Localizer.T("Empty folder"), 12, Pal.Muted),
            });
        }
        else
        {
            foreach (var item in items)
                panel.Children.Add(BookmarksPanelBookmarkRow(item));
        }
        Localizer.Apply(panel);
        return panel;
    }

    private int BookmarksPanelRecursiveCount(string scopeId, List<BookmarkFolder> scopeFolders, string folderId)
    {
        var folderIds = new HashSet<string>(scopeFolders.Select(f => f.Id), StringComparer.Ordinal);
        string KeyOf(BookmarkItem b) =>
            !string.IsNullOrEmpty(b.FolderId) && folderIds.Contains(b.FolderId) ? b.FolderId : "";
        var descendants = new HashSet<string>(StringComparer.Ordinal) { folderId };
        var queue = new Queue<string>();
        queue.Enqueue(folderId);
        while (queue.Count > 0)
        {
            string parent = queue.Dequeue();
            foreach (var f in scopeFolders)
            {
                string parentKey = folderIds.Contains(f.ParentId ?? "") ? f.ParentId! : "";
                if (parentKey == parent && descendants.Add(f.Id)) queue.Enqueue(f.Id);
            }
        }
        return _store.Data.Bookmarks.Count(b =>
            b.AccountId == scopeId && descendants.Contains(KeyOf(b)));
    }

    private FrameworkElement BookmarksPanelSubfolderRow(string scopeId, BookmarkFolder folder, int count)
    {
        var tile = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Hover,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = UiFactory.Icon(Glyphs.FolderOpen, 15, Pal.Accent),
        };
        var texts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        var nameText = UiFactory.Text(folder.Name, 13, Pal.Ink, UiWeight.SemiBold, trim: true);
        texts.Children.Add(nameText);
        var countText = UiFactory.Text(
            Localizer.F(count == 1 ? "{0} bookmark" : "{0} bookmarks", count), 11, Pal.Muted, trim: true);
        texts.Children.Add(countText);
        var chevron = UiFactory.Icon(Glyphs.ChevronRight, 14, Pal.Muted);
        chevron.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(tile);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(chevron);

        var surface = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Pal.Transparent,
            Padding = new Thickness(6, 5, 6, 5),
            Child = grid,
        };
        AutomationProperties.SetName(surface, Localizer.F("Open folder {0}", folder.Name));
        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Transparent;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
            OpenBookmarksPanelFolderSlide(scopeId, folder.Id);
        };
        return surface;
    }

    private FrameworkElement BookmarksPanelBookmarkRow(BookmarkItem item)
    {
        string url = item.Url;
        string title = string.IsNullOrWhiteSpace(item.Title) ? item.Url : item.Title;
        string host = ServiceCatalog.HostOf(url);

        string initial = "\u2022";
        foreach (var ch in title)
            if (char.IsLetterOrDigit(ch)) { initial = char.ToUpperInvariant(ch).ToString(); break; }
        var tileHost = new Grid();
        var initialText = new TextBlock
        {
            Text = initial,
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Pal.Accent,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tileHost.Children.Add(initialText);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            var favicon = new BitmapImage
            {
                UriSource = new Uri(
                    $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(uri.Host)}&sz=64"),
                DecodePixelWidth = 32,
            };
            var faviconImage = new Image
            {
                Source = favicon,
                Width = 16,
                Height = 16,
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
        var tile = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Hover,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = tileHost,
        };

        var texts = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(UiFactory.Text(title, 13, Pal.Ink, UiWeight.SemiBold, trim: true));
        if (!string.IsNullOrEmpty(host))
            texts.Children.Add(UiFactory.Text(host, 11, Pal.Muted, trim: true));

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(tile);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var surface = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = Pal.Transparent,
            Padding = new Thickness(6, 5, 6, 5),
            Child = grid,
        };
        AutomationProperties.SetName(surface, title);
        surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
        surface.PointerExited += (_, _) => surface.Background = Pal.Transparent;
        surface.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource) || IsFromCheckBox(e.OriginalSource)) return;
            NavigateFromAddressInput(url);
            CloseBookmarksPanel();
        };
        return surface;
    }
}
