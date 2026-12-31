using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;

namespace BrowserUI;

// Navigation/download guard UI glue: blocked-site confirmation (with a
// per-URL session override), Defender scan orchestration for finished
// downloads, and the guarded "open file" used by every downloads
// surface so an infected file is never launched from the app.
public sealed partial class MainWindow
{
    private readonly HashSet<string> _blockedUrlOverrides = new(StringComparer.OrdinalIgnoreCase);

    private async Task WarnBlockedNavigationAsync(WebView2 view, string uri)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = Localizer.T("Blocked dangerous site"),
                Content = new TextBlock
                {
                    Text = Localizer.F(
                        "This site is on a known phishing or malware list and was blocked before it loaded: {0} Go back, or open it anyway only if you are sure it is safe.",
                        uri),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = Localizer.T("Open anyway"),
                CloseButtonText = Localizer.T("Go back"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = view.XamlRoot ?? RootGrid.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            _blockedUrlOverrides.Add(uri);
            try { view.CoreWebView2?.Navigate(uri); } catch { }
        }
        catch { }
    }

    private async Task ScanDownloadAsync(DownloadRecord rec)
    {
        if (rec.State != "completed") return;
        if (string.IsNullOrWhiteSpace(rec.ResultFilePath) || !File.Exists(rec.ResultFilePath)) return;
        if (rec.ScanStatus is "scanning" or "clean" or "infected" or "skipped" or "unavailable") return;
        try
        {
            rec.ScanStatus = "scanning";
            _store.SaveDownload(rec);
            DeferRefreshDownloadSurfaces();
            string status = await _store.ScanFileAsync(rec.ResultFilePath);
            rec.ScanStatus = status;
            _store.SaveDownload(rec);
            DeferRefreshDownloadSurfaces();
        }
        catch (Exception ex)
        {
            LogDownloadUiFailure("scan", ex);
        }
    }

    private async Task OpenDownloadedFileGuardedAsync(DownloadRecord rec)
    {
        if (string.IsNullOrWhiteSpace(rec.ResultFilePath) || !File.Exists(rec.ResultFilePath))
        {
            OpenDownloadedFile(rec);
            return;
        }
        // A completion scan may still be running: give it a bounded
        // chance to finish before deciding.
        if (rec.ScanStatus == "scanning")
        {
            for (int i = 0; i < 600 && rec.ScanStatus == "scanning"; i++)
                await Task.Delay(200);
        }
        if (rec.ScanStatus is "" or "error")
            await ScanDownloadAsync(rec);
        if (rec.ScanStatus == "infected")
        {
            await ShowMessageAsync(
                "Threat detected",
                "Windows Defender found a threat in this file. It was not opened. Delete this download instead of running it.");
            return;
        }
        OpenDownloadedFile(rec);
    }

    private static string DownloadScanLabel(DownloadRecord rec) => rec.ScanStatus switch
    {
        "clean" => Localizer.T("Scanned - no threats found"),
        "infected" => Localizer.T("Threat found - do not open this file"),
        "scanning" => Localizer.T("Scanning for threats..."),
        "unavailable" => Localizer.T("Virus scanner unavailable on this PC"),
        "error" => Localizer.T("Virus scan could not finish"),
        "skipped" => Localizer.T("Not scanned (this file type is not scanned)"),
        _ => "",
    };
}
