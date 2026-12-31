using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

// .wbpage support for the main window (partial class, like the other
// controllers). Two directions:
//
//  * OPEN  : a .wbpage file (double-click / "Open with") is launched as a
//            standalone app window via the existing LaunchAppAsWindow
//            (no tab strip, no address bar, same account WebView2 profile).
//            When the process was started only to open such a file, the
//            main window stays hidden (_headless) and the process exits
//            when the last app window closes.
//  * EXPORT: the current page / an installed app is saved as a .wbpage file.
public sealed partial class MainWindow
{
    // true = this process was started by opening a .wbpage and the main
    // window has not been shown yet (no startup screen was built either).
    private bool _headless;

    /* ------------------------------------------------------------ open */

    // Must be called on the UI thread.
    public void OpenWebPageFile(string path)
    {
        if (!WebPageFile.TryLoad(path, out var page, out var error) || page is null)
        {
            ShowMainWindow(runStartupScreen: true);
            _ = ShowMessageWhenReadyAsync("Cannot open page file", error ?? "The file is not a valid .wbpage file.");
            return;
        }

        var account = page.ResolveAccount(_store);
        if (account is null)
        {
            ShowMainWindow(runStartupScreen: true);
            _ = ShowMessageWhenReadyAsync("No account", "Create an account first, then open the .wbpage file again.");
            return;
        }

        // Locked vault: try the silent DPAPI unlock first. This also lets
        // the installed-app match below see the vault rows (a locked vault
        // holds none in memory). If it is still locked, do not bypass the
        // vault password through the signed-in WebView2 profile: show the
        // main window and ask to unlock the account first.
        if (_store.IsAccountLocked(account.Id) &&
            !_store.TryUnlockAccountWithStoredPassword(account.Id))
        {
            ShowMainWindow(runStartupScreen: true);
            _ = ShowMessageWhenReadyAsync("Account locked",
                $"Unlock the {account.Name} account in Browser UI first, then open the page file again.");
            return;
        }

        // Prefer the installed app of that account (same address) so the
        // window is shared with the Apps page; otherwise a transient entry
        // that is never saved to the account.
        var app = _store.Data.Apps.FirstOrDefault(a =>
                      a.AccountId == account.Id &&
                      string.Equals(a.Url, page.Url, StringComparison.OrdinalIgnoreCase))
                  ?? page.ToTransientApp(account.Id);

        LaunchAppAsWindow(app);

        // Nothing could be launched (e.g. unsupported address): never leave an
        // invisible process behind.
        if (_appWindows.Count == 0) ShowMainWindow(runStartupScreen: true);
    }

    // Windows shortcut for an installed app ("BrowserUI.exe --app=<id>"):
    // resolve the stored app and open its standalone window, exactly like
    // a .wbpage launch — same silent DPAPI unlock attempt, same rule
    // that a still-locked vault is never bypassed through the signed-in
    // WebView2 profile.
    public void OpenInstalledApp(string appId)
    {
        var app = _store.Data.Apps.FirstOrDefault(a => a.Id == appId);
        var account = app is null ? null : _store.AccountById(app.AccountId);
        if (app is null || account is null)
        {
            ShowMainWindow(runStartupScreen: true);
            _ = ShowMessageWhenReadyAsync("App not found",
                "This installed app no longer exists. Remove its shortcut from the Desktop or Start menu.");
            return;
        }

        if (_store.IsAccountLocked(account.Id) &&
            !_store.TryUnlockAccountWithStoredPassword(account.Id))
        {
            ShowMainWindow(runStartupScreen: true);
            _ = ShowMessageWhenReadyAsync("Account locked",
                $"Unlock the {account.Name} account in Browser UI first, then open the shortcut again.");
            return;
        }

        LaunchAppAsWindow(app);

        // Nothing could be launched: never leave an invisible process behind.
        if (_appWindows.Count == 0) ShowMainWindow(runStartupScreen: true);
    }

    // Called when a second launch (no file) redirects to this instance.
    public void BringToFront() => ShowMainWindow(runStartupScreen: true);

    // External http(s) link handed over by Windows because Browser UI is
    // the default browser (the registered open command passes the clicked
    // link as %1): open it in a NEW tab of the active account, like
    // Chrome, never by hijacking the current tab. When no workspace is
    // entered yet (locked vault / accounts selection) the link stays
    // pending; EnterAccount opens it once the workspace exists.
    // Must be called on the UI thread.
    public void OpenExternalUrl(string url)
    {
        var normalized = ServiceCatalog.NormalizeAddress(url, _store.Data.Settings.SearchEngine);
        if (!ServiceCatalog.IsNavigableScheme(normalized)) return;
        ShowMainWindow(runStartupScreen: true);
        var account = ActiveAccount;
        if (account is null || _screen != "workspace")
        {
            _pendingExternalUrl = normalized;
            return;
        }
        _pendingExternalUrl = null;
        CreateTab(account.Id, normalized);
    }

    // Re-seat the taskbar group's representative window to this main
    // window. Explorer takes the grouped button's icon from the
    // representative (the first window that made the button visible);
    // in a headless launch (--app=/​.wbpage with the browser closed)
    // that is the app window, so the button keeps that app's icon
    // even after the main window is shown. Hiding the app windows
    // for one synchronous turn (main already visible) and showing
    // them again afterwards leaves the main window as the only
    // visible one at reseat time, so Explorer re-represents the
    // group with the main window (globe icon). Runs only on the
    // headless -> visible transition, before any of it paints.
    private void ReseatTaskbarRepresentativeToMainWindow()
    {
        if (_appWindows.Count == 0) return;
        var apps = _appWindows.Values.ToList();
        foreach (var win in apps)
        {
            try
            {
                Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                    Microsoft.UI.Win32Interop.GetWindowIdFromWindow(
                        WinRT.Interop.WindowNative.GetWindowHandle(win))).Hide();
            }
            catch { }
        }
        try { Activate(); } catch { }
        foreach (var win in apps)
        {
            try { win.Activate(); } catch { }
        }
        try { Activate(); } catch { }
    }

    private void ShowMainWindow(bool runStartupScreen)
    {
        bool wasHeadless = _headless;
        if (_headless)
        {
            _headless = false;
            if (runStartupScreen) RunStartupScreen();
        }
        try
        {
            var presenter = Presenter;
            if (presenter?.State == OverlappedPresenterState.Minimized) presenter.Restore();
        }
        catch { }
        Activate();
        if (wasHeadless) ReseatTaskbarRepresentativeToMainWindow();
    }

    // The process was started for a .wbpage only: leave when the last app
    // window is closed (an unshown main window does not keep it alive).
    private void ExitIfHeadlessWithoutAppWindows()
    {
        if (!_headless || _appWindows.Count > 0 || _downloadModalWindows.Count > 0) return;
        try { _store.Save(); } catch { }
        Application.Current.Exit();
    }

    // "Open in tab" from an app window: works for installed apps and for
    // transient (file-launched) ones, and brings the main window up first.
    // (Download modal windows also count as live windows: closing the
    // last app window while an IDM-style download window is open must
    // not exit under it — OnDownloadModalWindowClosed re-checks.)
    private void OpenAppEntryInTab(AppEntry app)
    {
        ShowMainWindow(runStartupScreen: false);
        if (_store.Data.Apps.Any(a => a.Id == app.Id))
            OpenApp(app.Id);
        else
            OpenTabInProfile(app.AccountId, app.Url);
    }

    // A dialog needs a live XamlRoot; right after the first Activate() of a
    // window that was hidden it may not exist yet.
    private async Task ShowMessageWhenReadyAsync(string title, string message)
    {
        if (RootGrid.XamlRoot is null)
        {
            var loaded = new TaskCompletionSource();
            void OnLoaded(object s, RoutedEventArgs e)
            {
                RootGrid.Loaded -= OnLoaded;
                loaded.TrySetResult();
            }
            RootGrid.Loaded += OnLoaded;
            await Task.WhenAny(loaded.Task, Task.Delay(3000));
        }
        await ShowMessageAsync(title, message);
    }

    /* ------------------------------------------------------------ export */

    // Chrome menu: "Save page as .wbpage file" for the current web tab.
    private void ExportActiveTabAsWebPageFile()
    {
        var tab = ActiveTab;
        var account = ActiveAccount;
        if (tab is null || account is null || tab.IsInternal || IsGoogleHomeUrl(tab.Url)) return;

        var name = string.IsNullOrWhiteSpace(tab.Title) ? ServiceCatalog.HostOf(tab.Url) : tab.Title;
        var service = ServiceCatalog.MatchService(ServiceCatalog.HostOf(tab.Url)) ?? "other";
        string? favicon = tab.FaviconPng is { Length: > 0 } ? Convert.ToBase64String(tab.FaviconPng) : null;
        _ = ExportWebPageFileAsync(account.Id, name, tab.Url, service, favicon);
    }

    // Apps page card: save an installed app as a .wbpage file.
    private void ExportAppAsWebPageFile(AppEntry app)
    {
        if (string.IsNullOrWhiteSpace(app.Url)) return;
        var name = string.IsNullOrWhiteSpace(app.Name) ? ServiceCatalog.HostOf(app.Url) : app.Name;
        _ = ExportWebPageFileAsync(app.AccountId, name, app.Url, app.Service, app.FaviconBase64);
    }

    private async Task ExportWebPageFileAsync(string accountId, string name, string url, string service, string? faviconBase64)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            await ShowMessageAsync("Cannot save page", "Only http(s) pages can be saved as a .wbpage file.");
            return;
        }

        var page = WebPageFile.Create(name, url, service, faviconBase64, _store.AccountById(accountId));
        var file = await PickSaveWebPageFileAsync(WebPageFile.SafeFileName(page.Name));
        if (file is null) return;

        try
        {
            await Windows.Storage.FileIO.WriteTextAsync(file, page.ToJson());
        }
        catch (Exception ex)
        {
            AppLog.Write($"wbpage export failed {ex.GetType().Name}");
            await ShowMessageAsync("Could not save file", "The page file could not be written to that location.");
        }
    }

    private async Task<Windows.Storage.StorageFile?> PickSaveWebPageFileAsync(string suggestedName)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.Desktop,
                SuggestedFileName = suggestedName,
            };
            picker.FileTypeChoices.Add("Browser UI web page", new List<string> { WebPageFile.Extension });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSaveFileAsync();
        }
        catch
        {
            return null;
        }
    }
}
