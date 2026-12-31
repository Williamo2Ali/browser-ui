using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using System.Text.Json;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private void AlignSuggestionsToOmnibox()
    {
        var anchor = NavBar.OmniboxAnchor;
        if (anchor is null || anchor.ActualWidth <= 0 || NavBar.ActualWidth <= 0) return;
        Point pos;
        try { pos = anchor.TransformToVisual(NavBar).TransformPoint(new Point(0, 0)); }
        catch { return; }
        double left = Math.Max(0, pos.X);
        double top = Math.Max(0, pos.Y + anchor.ActualHeight + 2);
        double right = Math.Max(0, NavBar.ActualWidth - left - anchor.ActualWidth);
        SuggestionsHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        SuggestionsHost.Margin = new Thickness(left, top, right, 0);
    }

    private void NavBar_OmniboxTextChanged(object? sender, string text)
    {
        if (_suppressSuggestions)
        {
            // The submitted URL echoed back into the omnibox: keep the
            // dropdown closed. Genuine typing changes the text and clears
            // the suppression so suggestions show again.
            if (string.Equals(text, _suppressedUrl, StringComparison.OrdinalIgnoreCase))
            {
                HideSuggestions();
                return;
            }
            _suppressSuggestions = false;
            _suppressedUrl = null;
        }
        if (!_addressFocused) return;
        var account = ActiveAccount;
        if (account is null) { HideSuggestions(); return; }
        var query = text.Trim().ToLowerInvariant();
        SuggestionsList.Children.Clear();
        // Rows follow the app language: start side is the right in Arabic
        // and the left in English (freshly built rows mirror with it).
        bool rtl = Localizer.IsArabic;
        SuggestionsHost.FlowDirection = Localizer.ShellFlowDirection;
        SuggestionsList.FlowDirection = Localizer.ShellFlowDirection;

        // Candidates in priority order: history first (recorded searches
        // newest-first, then other recent visits), then bookmarks, then
        // apps. Search entries are labelled with the typed query itself,
        // including history recorded before queries were stored as titles.
        var items = new List<(string Label, string Url, string Source, string Match)>();
        var recentMine = _store.Data.Recent.Where(r => r.AccountId == account.Id).ToList();
        var orderedHistory = recentMine
            .Where(r => TryGetSearchQuery(r.Url, out _))
            .Concat(recentMine.Where(r => !TryGetSearchQuery(r.Url, out _)));
        foreach (var r in orderedHistory)
        {
            var label = TryGetSearchQuery(r.Url, out var searchQuery)
                ? searchQuery
                : (string.IsNullOrWhiteSpace(r.Title) ? ServiceCatalog.HostOf(r.Url) : r.Title);
            items.Add((label, r.Url, "History", $"{label} {r.Title} {r.Url}".ToLowerInvariant()));
        }
        foreach (var b in _store.Data.Bookmarks.Where(b =>
                     b.AccountId == account.Id || b.AccountId == AppStore.GeneralBookmarksAccountId))
            items.Add((b.Title, b.Url, "Bookmark", $"{b.Title} {b.Url}".ToLowerInvariant()));
        foreach (var a in _store.Data.Apps.Where(a => a.AccountId == account.Id && a.ShowInApps))
            items.Add((a.Name, a.Url, "App", $"{a.Name} {a.Url}".ToLowerInvariant()));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in items)
        {
            // Empty box: offer the history (searches first). Otherwise
            // only entries matching the typed text.
            bool matches = query.Length == 0
                ? s.Source == "History"
                : s.Match.Contains(query);
            if (!matches) continue;
            if (!seen.Add(s.Url) || SuggestionsList.Children.Count >= 8) continue;
            var source = s.Source;
            var glyph = source == "App" ? Glyphs.Grid : source == "Bookmark" ? Glyphs.Star : Glyphs.History;
            var glyphBrush = source == "Bookmark" ? Pal.StarGold : Pal.Muted;
            var row = new Grid
            {
                ColumnSpacing = 8,
                Padding = new Thickness(8, 6, 8, 6),
                FlowDirection = Localizer.ShellFlowDirection,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = UiFactory.Icon(glyph, 14, glyphBrush);
            icon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(icon, 0);
            var label = UiFactory.Text(s.Label, 13, Pal.Ink, trim: true);
            label.VerticalAlignment = VerticalAlignment.Center;
            label.HorizontalAlignment = HorizontalAlignment.Stretch;
            label.TextAlignment = rtl ? TextAlignment.Right : TextAlignment.Left;
            Grid.SetColumn(label, 1);
            var host = UiFactory.Text(ServiceCatalog.HostOf(s.Url), 12, Pal.Muted, trim: true);
            host.VerticalAlignment = VerticalAlignment.Center;
            host.TextAlignment = rtl ? TextAlignment.Right : TextAlignment.Left;
            Grid.SetColumn(host, 2);
            var badge = new Border
            {
                Background = Pal.Omnibox,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(8, 2, 8, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = UiFactory.Text(Localizer.T(source), 10, Pal.Muted, UiWeight.Medium),
            };
            Grid.SetColumn(badge, 3);
            row.Children.Add(icon); row.Children.Add(label); row.Children.Add(host); row.Children.Add(badge);
            UiFactory.DisableHitTest(row);

            // Keep the row out of the tab order and activate on
            // PointerPressed: taking focus on pointer-down would blur
            // the omnibox, whose LostFocus handler used to hide and
            // clear this list before the button's Click (pointer-up)
            // could fire. Restore the submitted address in the box like
            // Enter does (the Url property is ignored while focused).
            var btn = new Button
            {
                Content = row,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = Pal.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(0),
                IsTabStop = false,
            };
            AutomationProperties.SetName(btn, s.Label);
            var url = s.Url;
            bool activated = false;
            void ActivateSuggestion()
            {
                if (activated) return;
                activated = true;
                HideSuggestions();
                _suppressSuggestions = true;
                _suppressedUrl = url;
                NavigateFromAddressInput(url);
                NavBar.ShowSubmittedUrl(url);
                HideSuggestions();
                ActiveTab?.View?.Focus(FocusState.Programmatic);
            }
            btn.PointerPressed += (_, e) =>
            {
                var props = e.GetCurrentPoint(btn).Properties;
                if (props.IsRightButtonPressed || props.IsMiddleButtonPressed) return;
                e.Handled = true;
                ActivateSuggestion();
            };
            btn.Click += (_, _) => ActivateSuggestion();
            SuggestionsList.Children.Add(btn);
        }
        if (SuggestionsList.Children.Count > 0)
        {
            // Same width/position as the search box itself, not the window.
            AlignSuggestionsToOmnibox();
            SuggestionsHost.Visibility = Visibility.Visible;
        }
        else
        {
            SuggestionsHost.Visibility = Visibility.Collapsed;
        }
    }

    // Enter/Escape in the omnibox are handled inside ChromeNavigationBar;
    // Enter raises NavigateRequested, Escape raises FocusContentRequested.

    private void NavigateFromAddressInput(string input, string? searchEngine = null)
    {
        var account = ActiveAccount;
        if (account is null) return;
        // Everything is a page: app://<kind> addresses open internal pages.
        var trimmed = input.Trim();
        if (trimmed.StartsWith("app://", StringComparison.OrdinalIgnoreCase))
        {
            var kind = trimmed[6..].Trim('/').ToLowerInvariant();
            var queryAt = kind.IndexOf('?');
            if (queryAt >= 0) kind = kind[..queryAt];
            switch (kind)
            {
                case "home":
                    CreateTab(account.Id, internalKind: "home");
                    return;
                case "history" or "bookmarks" or "settings" or "sidebar" or "apps" or "downloads" or "tabs" or "social" or "ai" or "backend" or "developer" or "design" or "jobs" or "mysites" or "wkeepass" or "devtools" or "extensions":
                    OpenInternalPage(kind);
                    return;
                default:
                    _ = ShowMessageAsync("Unsupported address", "Use app://home, app://apps, app://social, app://ai, app://backend, app://developer, app://design, app://jobs, app://mysites, app://bookmarks, app://downloads, app://history, app://settings, app://sidebar, app://wkeepass, app://devtools, app://extensions or app://tabs.");
                    return;
            }
        }
        var url = ServiceCatalog.NormalizeAddress(input, searchEngine ?? _store.Data.Settings.SearchEngine);
        if (!ServiceCatalog.IsNavigableScheme(url))
        {
            _ = ShowMessageAsync("Unsupported address", "Only http:// and https:// addresses can be opened. File, script and data URLs are blocked.");
            return;
        }
        // Every submitted search (omnibox or home search box, both funnel
        // through here) joins the account history under its typed query,
        // so it is offered again by the suggestions dropdown.
        if (TryGetSearchQuery(url, out var submittedQuery))
            RecordSearchHistory(account.Id, submittedQuery, url);
        var tab = ActiveTab;
        if (tab is null)
        {
            CreateTab(account.Id, url);
            return;
        }
        if (tab.IsInternal)
        {
            // Open in the same page: convert the current built-in tab
            // (Home or any internal page) into a web tab in place
            // instead of opening a new tab, so picking a suggestion
            // from the omnibox dropdown (or pressing Enter) navigates
            // this tab itself, like Chrome's new-tab page. Its session
            // row follows from IsInternal, so it stays a web tab after
            // a restart too.
            tab.IsInternal = false;
            tab.Url = url;
            tab.Title = ServiceCatalog.HostOf(url);
            tab.Crashed = false;
            tab.OfflineFailed = false;
            RefreshWorkspace();
            _ = EnsureAndShowAsync(tab);
            SaveSessionNow();
            _store.Save();
            return;
        }
        tab.Url = url;
        tab.Crashed = false;
        tab.OfflineFailed = false;
        if (tab.ViewCreated)
        {
            tab.View?.CoreWebView2?.Navigate(url);
            RefreshToolbar();
        }
        else
        {
            _ = EnsureAndShowAsync(tab);
        }
    }

    private void HideSuggestions()
    {
        _pointerOverSuggestions = false;
        SuggestionsHost.Visibility = Visibility.Collapsed;
        SuggestionsList.Children.Clear();
    }

}
