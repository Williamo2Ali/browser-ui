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
    /* --------------------------------------------------------------- WebView2 lifecycle */

    private Task<CoreWebView2Environment> GetEnvironmentAsync()
    {
        _envTask ??= CreateEnvironmentAsync();
        return _envTask;
    }

    private async Task<CoreWebView2Environment> CreateEnvironmentAsync() =>
        await CoreWebView2Environment.CreateWithOptionsAsync(null, AppStore.WebViewDataDir,
            // Browser extensions stay disabled unless the environment
            // opts in at creation time (a running environment cannot be
            // reconnected with a different value). The spellcheck
            // toggle has no Settings API in this WebView2 projection, so
            // it rides the disable-spellchecking switch — environment
            // options only apply when the process starts.
            new CoreWebView2EnvironmentOptions
            {
                AreBrowserExtensionsEnabled = true,
                AdditionalBrowserArguments = _store.Data.Settings.SpellCheckEnabled
                    ? string.Empty
                    : "--disable-spellchecking",
            });

    private async Task EnsureAndShowAsync(BrowserTab tab)
    {
        await EnsureTabViewAsync(tab);
        if (ActiveTab == tab) RefreshContentVisibility();
    }

    private async Task EnsureTabViewAsync(BrowserTab tab)
    {
        if (!tab.IsInternal && tab.ViewCreated && tab.Suspended)
        {
            try { tab.View?.CoreWebView2?.Resume(); } catch { }
            tab.Suspended = false;
        }
        if (tab.ViewCreated || tab.IsInternal) return;
        var account = _store.AccountById(tab.AccountId);
        if (account is null) return;

        // Pin LTR explicitly: ContentHost flows RTL in Arabic, and a
        // WebView2 inheriting RightToLeft renders its page mirrored
        // (the HWND host gets a negative-X mirror transform).
        var view = new WebView2 { Visibility = Visibility.Collapsed, FlowDirection = FlowDirection.LeftToRight };
        tab.View = view;
        ContentHost.Children.Add(view);

        view.NavigationStarting += (sender, e) =>
        {
            if (!ServiceCatalog.IsNavigableScheme(e.Uri)) { e.Cancel = true; return; }
            if (_store.IsBlockedUrl(e.Uri) && !_blockedUrlOverrides.Contains(e.Uri))
            {
                e.Cancel = true;
                _ = WarnBlockedNavigationAsync(view, e.Uri);
                return;
            }
            tab.IsLoading = true;
            // A new document starts with a fresh translation state.
            tab.NavigationVersion++;
            tab.TranslationOffered = false;
            tab.Translated = false;
            tab.TranslationBusy = false;
            tab.TranslationFailed = false;
            tab.TranslationLanguage = "";
            tab.TranslationTarget = DefaultTranslationTarget();
            // A fresh attempt hides any offline page until its outcome is known.
            if (tab.OfflineFailed)
            {
                tab.OfflineFailed = false;
                if (ActiveTab == tab) RefreshContentVisibility();
            }
            if (ActiveTab == tab) RefreshToolbar();
            if (ActiveTab == tab) CloseTranslatePopover();
        };
        view.NavigationCompleted += (sender, e) =>
        {
            var core = view.CoreWebView2;
            if (core is null) return;
            tab.IsLoading = false;
            if (ActiveTab == tab) tab.LastActiveUtc = DateTime.UtcNow;
            tab.Url = core.Source;
            tab.Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? ServiceCatalog.HostOf(core.Source) : core.DocumentTitle;
            tab.CanGoBack = core.CanGoBack;
            tab.CanGoForward = core.CanGoForward;
            // Offline page (Google home tab only): a network failure with no
            // HTTP response on the home URL swaps the engine error page for
            // the in-app offline page. HttpStatusCode == 0 keeps a manual
            // Stop (ConnectionAborted after a 200) from triggering it.
            tab.OfflineFailed = !e.IsSuccess
                && e.HttpStatusCode == 0
                && IsGoogleHomeUrl(core.Source)
                && (e.WebErrorStatus is CoreWebView2WebErrorStatus.Disconnected
                    or CoreWebView2WebErrorStatus.HostNameNotResolved
                    or CoreWebView2WebErrorStatus.CannotConnect
                    or CoreWebView2WebErrorStatus.ConnectionAborted
                    or CoreWebView2WebErrorStatus.ConnectionReset
                    or CoreWebView2WebErrorStatus.Timeout
                    or CoreWebView2WebErrorStatus.ServerUnreachable);
            if (e.IsSuccess && ServiceCatalog.IsNavigableScheme(core.Source))
            {
                RecordHistory(tab);
                CheckServiceBanners(tab);
                // Automatic translation offer/auto-translate for foreign
                // pages (Settings-gated; manual translation remains).
                _ = MaybeOfferOrAutoTranslateAsync(tab);
                // Zoom lives in page CSS, so re-apply it after each
                // navigation (the new document starts unzoomed). The
                // effective value includes the font size preset.
                _ = ApplyZoomAsync(tab);
                // Refresh the tab's screenshot preview (overview page).
                if (ActiveTab == tab) _ = CaptureThumbnailAsync(tab);
            }
            if (ActiveTab == tab)
            {
                RefreshTabs();
                RefreshToolbar();
                RefreshBanners();
                // Show/clear the offline page overlay for this outcome.
                RefreshContentVisibility();
                // A fresh document makes any attached Gemini context stale;
                // with the panel open the new page's context then goes
                // to this tab's Gemini chat automatically.
                RefreshGeminiPanelHeader();
                _ = MaybeAutoAttachGeminiContextAsync(tab.Id);
                _ = MaybeAutoAttachChatGptContextAsync(tab.Id);
            }
            SaveSessionNow();
            _store.Save();
        };
        try
        {
            var env = await GetEnvironmentAsync();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = account.WebViewProfileName;
            await view.EnsureCoreWebView2Async(env, options);
            var core = view.CoreWebView2!;
            tab.ViewCreated = true;
            // SmartScreen reputation checks stay explicitly ON for this
            // shared user-data folder (also disclosed in Settings).
            try { core.Settings.IsReputationCheckingRequired = true; } catch { }
            // Settings > Languages: the preferred website languages
            // (Accept-Language + locale override). Spellcheck is an
            // environment switch (see CreateEnvironmentAsync).
            await ApplyPreferredLanguagesAsync(core);
            await _store.ReconcileExtensionsOnceAsync(core, account.WebViewProfileName);
            await GoogleRailGuard.AttachAsync(core, _store.Data.Settings.HideGoogleRail);
            await PasskeyGuard.AttachAsync(core);
            await AttachWKeepassAsync(tab.AccountId, core, RootGrid);

            core.SourceChanged += (_, _) =>
            {
                tab.Url = core.Source;
                if (ActiveTab == tab) RefreshToolbar();
            };
            core.DocumentTitleChanged += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(core.DocumentTitle))
                {
                    tab.Title = core.DocumentTitle;
                    if (ActiveTab == tab) RefreshTabs();
                }
            };
            core.NewWindowRequested += async (_, e) => await OnNewWindowRequestedAsync(tab, e);
            core.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited)
                {
                    tab.Crashed = true;
                    if (ActiveTab == tab) RefreshContentVisibility();
                }
            };
            core.PermissionRequested += (_, e) => OnPermissionRequested(tab, e);
            core.DownloadStarting += (_, e) => RegisterDownload(tab, core, e);
            core.FaviconChanged += async (_, _) => await CaptureFaviconAsync(tab);
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                if (ActiveTab == tab) UpdateFullscreen(core.ContainsFullScreenElement);
            };

            if (!string.IsNullOrEmpty(tab.Url) && ServiceCatalog.IsNavigableScheme(tab.Url))
            {
                tab.IsLoading = true;
                core.Navigate(tab.Url);
            }
            if (ActiveTab == tab) RefreshTabs();
        }
        catch
        {
            tab.Crashed = true;
            tab.Title = "Could not start browser engine";
            if (ActiveTab == tab) RefreshContentVisibility();
        }
    }

    private async Task OnNewWindowRequestedAsync(BrowserTab source, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            if (ServiceCatalog.IsNavigableScheme(e.Uri))
            {
                var tab = CreateTab(source.AccountId, e.Uri);
                await EnsureTabViewAsync(tab);
                if (tab.View?.CoreWebView2 is not null)
                    e.NewWindow = tab.View.CoreWebView2;
            }
        }
        catch
        {
            // Popup blocked on any failure; the opener tab is unaffected.
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnPermissionRequested(BrowserTab tab, CoreWebView2PermissionRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        _ = ResolvePermissionAsync(tab, e, () => deferral.Complete());
    }

    private async Task ResolvePermissionAsync(BrowserTab tab, CoreWebView2PermissionRequestedEventArgs e, Action completeDeferral)
    {
        try
        {
            var account = _store.AccountById(tab.AccountId);
            var origin = e.Uri;
            try { origin = new Uri(e.Uri).GetLeftPart(UriPartial.Authority); } catch { }
            var key = $"{account?.WebViewProfileName}|{origin}|{e.PermissionKind}";
            if (_store.Data.Settings.Permissions.TryGetValue(key, out var saved))
            {
                e.State = saved == "allow" ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            }
            else
            {
                var (allow, remember) = await AskPermissionAsync(origin, e.PermissionKind.ToString());
                if (remember)
                {
                    _store.Data.Settings.Permissions[key] = allow ? "allow" : "deny";
                    _store.Save();
                }
                e.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            }
        }
        catch
        {
            try { e.State = CoreWebView2PermissionState.Deny; } catch { }
        }
        finally
        {
            completeDeferral();
        }
    }

    private async Task CaptureFaviconAsync(BrowserTab tab)
    {
        try
        {
            var core = tab.View?.CoreWebView2;
            if (core is null) return;
            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (stream is null || stream.Size == 0) return;
            using var ms = new MemoryStream();
            using (var pngStream = stream.AsStream())
                await pngStream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            tab.FaviconPng = bytes;

            var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var outStream = ras.GetOutputStreamAt(0))
            using (var writer = new Windows.Storage.Streams.DataWriter(outStream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);
            tab.Favicon = bmp;

            // Backfill matching apps of this account (same host), like the
            // original shell did with cached favicons.
            var host = ServiceCatalog.HostOf(tab.Url);
            var changed = false;
            var newDim = FaviconMaxDimension(bytes);
            foreach (var app in _store.Data.Apps.Where(a => a.AccountId == tab.AccountId &&
                                                           ServiceCatalog.HostOf(a.Url) == host))
            {
                // Never downgrade an install-fetched high-resolution icon
                // with this tab's small favicon.
                if (FaviconMaxDimension(app.FaviconBase64) >= newDim) continue;
                app.FaviconBase64 = Convert.ToBase64String(bytes);
                changed = true;
            }
            if (changed)
            {
                _store.Save();
            }
            if (ActiveTab == tab) RefreshTabs();
        }
        catch
        {
            // Favicon is decorative; failures are ignored.
        }
    }

    // Screenshot preview via CDP (WebView2 has no capture API of its own):
    // a small JPEG of the viewport, decoded like the favicon above and
    // kept in memory only. Runs shortly after the page finishes loading
    // so the first paint is included; skipped if the tab is no longer
    // the visible one (a collapsed view would capture blank).
    private async Task CaptureThumbnailAsync(BrowserTab tab)
    {
        try
        {
            if (tab.IsInternal || tab.Crashed) return;
            await Task.Delay(300);
            if (ActiveTab != tab) return;
            var core = tab.View?.CoreWebView2;
            if (core is null) return;
            var json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
                "{\"format\":\"jpeg\",\"quality\":45,\"captureBeyondViewport\":false}");
            if (string.IsNullOrWhiteSpace(json)) return;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) return;
            var bytes = Convert.FromBase64String(data.GetString() ?? "");
            if (bytes.Length == 0) return;

            var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var outStream = ras.GetOutputStreamAt(0))
            using (var writer = new Windows.Storage.Streams.DataWriter(outStream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);
            tab.ThumbnailJpeg = bytes;
            tab.Thumbnail = bmp;
        }
        catch
        {
            // Thumbnails are decorative; failures are ignored.
        }
    }

}
