using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using BrowserUI.Services;

namespace BrowserUI;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        // Process taskbar identity before any window exists, so the
        // main window keeps its own (exe) icon instead of grouping
        // under the last opened installed-app window's icon.
        AppUserModelId.SetProcessExplicitAumid("BrowserUI.Main");

        // Activate the e_sqlite3 provider once at startup, before any
        // SQLite connection exists (serialize/deserialize depend on it).
        SQLitePCL.Batteries_V2.Init();

        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            // Log type/HResult/stack frames only: never browsing content
            // or URLs (exception messages can embed them, so they are
            // deliberately not logged).
            string stack = (e.Exception.StackTrace ?? "").Replace("\r", " ").Replace("\n", " <= ");
            AppLog.Write($"Unhandled exception {e.Exception.GetType().Name} 0x{e.Exception.HResult:X8} | {stack}");
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Single instance: a second launch redirects activation to the
        // running instance and exits (mirrors the original shell).
        AppInstance instance;
        try
        {
            instance = AppInstance.FindOrRegisterForKey("BrowserUI-main");
        }
        catch
        {
            instance = AppInstance.GetCurrent();
        }

        if (!instance.IsCurrent)
        {
            _ = RedirectToExistingInstanceAsync(instance);
            return;
        }

        instance.Activated += OnInstanceActivated;

        // Per-user .wbpage registration (HKCU); idempotent and cheap.
        FileAssociation.EnsureRegistered();

        // Started by opening a .wbpage file, a Windows shortcut for an
        // installed app (--app=<id>), or an http(s) link from Windows
        // (Browser UI is the default browser, the link arrives as %1)?
        var launchArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
        var file = WebPageFile.FindInArgs(launchArgs);
        var installedAppId = file is null ? AppShortcut.FindAppId(launchArgs) : null;
        var externalUrl = file is null && installedAppId is null
            ? FindExternalUrl(launchArgs)
            : null;
        _window = new MainWindow(startHidden: file is not null || installedAppId is not null);
        if (file is not null) _window.OpenWebPageFile(file);
        else if (installedAppId is not null) _window.OpenInstalledApp(installedAppId);
        else if (externalUrl is not null)
        {
            _window.OpenExternalUrl(externalUrl);
            _window.Activate();
        }
        else _window.Activate();
    }

    private async Task RedirectToExistingInstanceAsync(AppInstance instance)
    {
        try
        {
            await instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
        }
        catch (Exception ex)
        {
            AppLog.Write($"Single-instance redirect failed: {ex.GetType().Name}");
        }
        Application.Current.Exit();
    }

    // Raised on a background thread: parse the arguments here, touch the
    // window on its UI thread.
    private void OnInstanceActivated(object? sender, AppActivationArguments args)
    {
        string? file = null;
        string? installedAppId = null;
        string? externalUrl = null;
        try
        {
            if (args.Kind == ExtendedActivationKind.Launch &&
                args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch)
            {
                file = WebPageFile.FindInCommandLine(launch.Arguments);
                if (file is null)
                    installedAppId = AppShortcut.FindAppId(
                        (launch.Arguments ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries));
                if (file is null && installedAppId is null)
                    externalUrl = FindExternalUrl(launch.Arguments);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Activation args failed: {ex.GetType().Name}");
        }

        var window = _window;
        if (window is null) return;
        window.DispatcherQueue.TryEnqueue(() =>
        {
            if (file is not null) window.OpenWebPageFile(file);
            else if (installedAppId is not null) window.OpenInstalledApp(installedAppId);
            else if (externalUrl is not null) window.OpenExternalUrl(externalUrl);
            else window.BringToFront();
        });
    }

    /* ------------------------------------------------------------ default-browser link */

    // First absolute http(s) URL among already-tokenized launch args
    // (a fresh launch hands the clicked link over as one %1 token).
    private static string? FindExternalUrl(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            var url = ExtractExternalUrl(arg);
            if (url is not null) return url;
        }
        return null;
    }

    // Same for the raw command line of a redirected activation.
    private static string? FindExternalUrl(string? commandLine) =>
        ExtractExternalUrl(commandLine);

    private static string? ExtractExternalUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim().Trim('"', '\'');
        var httpAt = trimmed.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
        var httpsAt = trimmed.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        var start = httpAt < 0 ? httpsAt : httpsAt < 0 ? httpAt : Math.Min(httpAt, httpsAt);
        if (start < 0) return null;
        var candidate = trimmed[start..];
        var end = candidate.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '"' });
        if (end >= 0) candidate = candidate[..end];
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;
    }
}
