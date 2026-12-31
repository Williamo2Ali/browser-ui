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
    /* --------------------------------------------------------------- history + service banners */

    // Search-engine results URL (Google/Bing/DuckDuckGo) -> the typed query
    // it carries ("q"); false for ordinary page URLs. Search operations
    // are recorded in history under the query text itself so the omnibox
    // dropdown can offer them back as typed.
    private static bool TryGetSearchQuery(string? url, out string query)
    {
        query = string.Empty;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath.ToLowerInvariant();
        bool isSearch =
            (host.Contains("google.") && path.StartsWith("/search", StringComparison.Ordinal)) ||
            ((host == "bing.com" || host == "www.bing.com") && path.StartsWith("/search", StringComparison.Ordinal)) ||
            (host.Contains("duckduckgo.com") && (path == "/" || path.StartsWith("/html", StringComparison.Ordinal)));
        if (!isSearch) return false;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && string.Equals(kv[0], "q", StringComparison.OrdinalIgnoreCase))
            {
                var value = Uri.UnescapeDataString(kv[1].Replace("+", " ")).Trim();
                if (value.Length == 0) continue;
                query = value;
                return true;
            }
        }
        return false;
    }

    // Records one submitted search (omnibox/home search box) in the same
    // per-account history (recent_items), newest first, de-duplicated by
    // URL and capped like RecordHistory.
    private void RecordSearchHistory(string accountId, string query, string url)
    {
        var text = query.Trim();
        if (text.Length == 0 || string.IsNullOrWhiteSpace(url)) return;
        _store.Data.Recent.RemoveAll(r =>
            r.AccountId == accountId && string.Equals(r.Url, url, StringComparison.OrdinalIgnoreCase));
        _store.Data.Recent.Insert(0, new RecentItem
        {
            Id = AppStore.NewId(),
            AccountId = accountId,
            Title = text,
            Url = url,
            When = "Today",
            VisitedAtUtc = DateTimeOffset.UtcNow.ToString("o"),
        });
        var mine = _store.Data.Recent.Where(r => r.AccountId == accountId).ToList();
        foreach (var old in mine.Skip(300))
            _store.Data.Recent.Remove(old);
    }

    private void RecordHistory(BrowserTab tab)
    {
        // The Google home tab is the new-tab page, not a visit to record.
        if (IsGoogleHomeUrl(tab.Url)) return;
        var title = string.IsNullOrWhiteSpace(tab.Title) ? ServiceCatalog.HostOf(tab.Url) : tab.Title;
        // A search-results page is recorded under its typed query, so
        // in-page searches join the same search history as omnibox ones.
        if (TryGetSearchQuery(tab.Url, out var searchQuery)) title = searchQuery;
        _store.Data.Recent.RemoveAll(r => r.AccountId == tab.AccountId && r.Url == tab.Url);
        _store.Data.Recent.Insert(0, new RecentItem
        {
            Id = AppStore.NewId(),
            AccountId = tab.AccountId,
            Title = title,
            Url = tab.Url,
            When = "Today",
            VisitedAtUtc = DateTimeOffset.UtcNow.ToString("o"),
        });
        var mine = _store.Data.Recent.Where(r => r.AccountId == tab.AccountId).ToList();
        foreach (var old in mine.Skip(300))
            _store.Data.Recent.Remove(old);
    }

    private static bool IsGoogleHomeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("google.com", StringComparison.OrdinalIgnoreCase))
        && uri.AbsolutePath == "/";

    private void CheckServiceBanners(BrowserTab tab)
    {
        _wrongWarning = null;
        var host = ServiceCatalog.HostOf(tab.Url);
        var service = ServiceCatalog.MatchService(host);
        if (service is null) return;

        bool HasApp(string accountId) => _store.Data.Apps.Any(a =>
            a.AccountId == accountId && a.Service == service && ServiceCatalog.HostOf(a.Url) == host);

        if (!HasApp(tab.AccountId))
        {
            var other = _store.Data.Accounts.FirstOrDefault(a => a.Id != tab.AccountId && HasApp(a.Id));
            var wrongKey = $"{tab.Id}|{service}|{host}";
            if (other is not null)
            {
                if (!_dismissedWrong.Contains(wrongKey))
                {
                    _wrongWarning = new WrongAccountState
                    {
                        TabId = tab.Id,
                        Service = service,
                        ExpectedAccountId = other.Id,
                        ExpectedName = other.Name,
                        Host = host,
                    };
                }
                return;
            }
        }
    }

    // Page translation: manual from the toolbar Language button (or the
    // Chrome menu), plus the optional automatic offer/auto-translate for
    // foreign pages (MaybeOfferOrAutoTranslateAsync, Settings-gated).
    private async Task TranslateActiveTabAsync(BrowserTab tab)
    {
        if (tab.IsInternal || tab.TranslationBusy) return;
        var core = tab.View?.CoreWebView2;
        if (core is null) return;
        var version = tab.NavigationVersion;
        var target = string.IsNullOrEmpty(tab.TranslationTarget)
            ? DefaultTranslationTarget()
            : tab.TranslationTarget;
        tab.TranslationTarget = target;
        bool wasTranslated = tab.Translated;
        tab.TranslationOffered = false;
        tab.TranslationFailed = false;
        tab.Translated = false;
        tab.TranslationLanguage = "";
        tab.TranslationBusy = true;
        if (ActiveTab == tab) RefreshTranslatePopover(tab);
        bool ok;
        try
        {
            // Translating again into another language starts from the
            // original text, not from the previous translation.
            if (wasTranslated) await PageTranslator.RestoreAsync(core);
            ok = await PageTranslator.TranslateAsync(core, target);
        }
        catch { ok = false; }
        if (tab.NavigationVersion != version) return; // navigated meanwhile; state was reset
        tab.TranslationBusy = false;
        if (ok)
        {
            tab.Translated = true;
            tab.TranslationFailed = false;
            tab.TranslationLanguage = target;
        }
        else
        {
            tab.Translated = false;
            tab.TranslationFailed = true;
        }
        if (ActiveTab == tab) RefreshTranslatePopover(tab);
    }

    // Automatic translation (Settings > Languages and translation):
    // reads the loaded document's declared language; when it differs
    // from the target, either auto-translates (language in the auto
    // list), offers via the popover (AskTranslatePages on,
    // ShowTranslatePromptAutomatically on, language not in the
    // never-offer list), or does nothing. Manual translation
    // from the toolbar Language button always stays available.
    private async Task MaybeOfferOrAutoTranslateAsync(BrowserTab tab)
    {
        try
        {
            var settings = _store.Data.Settings;
            if (tab.IsInternal || tab.Translated || tab.TranslationBusy) return;
            // "Use Google Translate" off disables offers and
            // auto-translate alike (Chrome semantics for the toggle).
            if (!settings.AskTranslatePages) return;
            var core = tab.View?.CoreWebView2;
            if (core is null) return;
            if (!ServiceCatalog.IsNavigableScheme(tab.Url)) return;
            var version = tab.NavigationVersion;
            var raw = await core.ExecuteScriptAsync("(document.documentElement.lang || '')");
            if (tab.NavigationVersion != version || tab.Translated) return;
            var detected = PrimaryLanguage(raw.Trim().Trim('"'));
            if (detected.Length == 0) return;
            var target = PrimaryLanguage(
                string.IsNullOrEmpty(tab.TranslationTarget) ? DefaultTranslationTarget() : tab.TranslationTarget);
            if (detected == target) return;
            if (ParseLanguageCodes(settings.TranslateAutoLanguages)
                    .Select(PrimaryLanguage).Contains(detected))
            {
                await TranslateActiveTabAsync(tab);
                return;
            }
            if (ParseLanguageCodes(settings.TranslateNeverLanguages)
                    .Select(PrimaryLanguage).Contains(detected)) return;
            if (ActiveTab != tab) return;
            // The automatic "Translate this page?" popover itself is
            // gated here; turning it off leaves manual translation (and
            // the auto-translate list above) untouched.
            if (!settings.ShowTranslatePromptAutomatically) return;
            tab.TranslationOffered = true;
            OpenTranslatePopover(tab);
        }
        catch { }
    }

    private async Task RestoreActiveTabAsync(BrowserTab tab)
    {
        var core = tab.View?.CoreWebView2;
        tab.Translated = false;
        tab.TranslationFailed = false;
        tab.TranslationOffered = false;
        tab.TranslationLanguage = "";
        if (core is not null) await PageTranslator.RestoreAsync(core);
        if (ActiveTab == tab) RefreshTranslatePopover(tab);
    }

}
