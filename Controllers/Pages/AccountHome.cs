using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using BrowserUI.Controllers.Home;
using BrowserUI.Models;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private FrameworkElement BuildAccountHome(Account account)
    {
        var apps = _store.Data.Apps.Where(a => a.AccountId == account.Id && a.ShowInApps).ToList();

        // ChromeHomePage design (Controllers/Home): a new-tab style home
        // with the account apps as circular shortcuts. Its branding and
        // search follow the configured search engine (Settings > Search
        // engine) via the central catalog in ServiceCatalog — the same
        // template the omnibox uses in WorkspaceController.RefreshToolbar.
        var homePage = new ChromeHomePage();
        homePage.ApplySearchEngine(_store.Data.Settings.SearchEngine);
        // Like Chrome's new-tab page, the search box takes focus as soon
        // as the home page shows.
        homePage.Loaded += (_, _) => homePage.FocusSearchBox();
        foreach (var app in apps)
        {
            var item = new ShortcutItem { Title = app.Name, Url = app.Url };
            item.Icon = FaviconImage(app, item);
            homePage.Shortcuts.Add(item);
        }
        // Chip starters submitted with Enter go to AI Mode instead of
        // the configured search engine (see RedirectChipSearchToAiMode).
        homePage.NavigateRequested += (_, url) => NavigateFromAddressInput(RedirectChipSearchToAiMode(url));
        // Shortcuts navigate this tab in place, like Chrome's new-tab
        // shortcuts, instead of opening/switching to another tab.
        homePage.ShortcutInvoked += (_, item) =>
        {
            if (!string.IsNullOrWhiteSpace(item.Url)) NavigateFromAddressInput(item.Url);
        };
        homePage.AddShortcutRequested += (_, _) => OpenAddApp(account.Id);
        homePage.PlusRequested += (_, _) => OpenAddApp(account.Id);
        // AI Mode is the Google Search AI view (udm=50); build the search
        // URL explicitly so a host-like query is searched, not navigated to.
        homePage.AiModeRequested += (_, query) =>
        {
            var q = query?.Trim() ?? "";
            var url = q.Length == 0
                ? "https://www.google.com/search?udm=50"
                : $"https://www.google.com/search?udm=50&q={Uri.EscapeDataString(q)}";
            NavigateFromAddressInput(url);
        };
        // Voice/image search have no direct endpoint (searchbyvoice
        // returns 404): open google.com / Lens upload in the tab, where
        // the page mic/upload works through the shell's existing
        // WebView2 permission prompt.
        homePage.MicRequested += (_, _) => NavigateFromAddressInput("https://www.google.com/");
        homePage.LensRequested += (_, _) => NavigateFromAddressInput("https://lens.google.com/upload");
        // Prompt chips insert a starter ahead of any typed text and focus
        // the box (Chrome behavior), ready to finish with Enter/AI Mode.
        // "Ask about files" first lets the user pick the file to ask about.
        homePage.ChipInvoked += async (_, chip) =>
        {
            var starter = chip switch
            {
                "Create images" => "Create an image of ",
                "Ask about files" => "Ask about this file: ",
                "Brainstorm" => "Help me brainstorm ideas for ",
                _ => "",
            };
            if (chip == "Ask about files")
            {
                var file = await PickHomeAttachmentAsync();
                if (file is null) return;
                starter = $"Ask about this file: {file.Name} ";
            }
            var existing = homePage.SearchText?.Trim() ?? "";
            homePage.SetSearchText(starter + existing);
        };
        return homePage;
    }

    // A submitted search whose query starts with a prompt-chip starter
    // ("Create an image of …", "Ask about this file: …", "Help me
    // brainstorm ideas for …") is an AI prompt, so send it to AI Mode
    // (udm=50) instead of the configured search engine.
    private static string RedirectChipSearchToAiMode(string url)
    {
        var qAt = url.IndexOf("?q=", StringComparison.Ordinal);
        if (qAt < 0) qAt = url.IndexOf("&q=", StringComparison.Ordinal);
        if (qAt < 0) return url;
        var start = qAt + 3;
        var end = url.IndexOf('&', start);
        var rawQuery = end < 0 ? url[start..] : url[start..end];
        var query = Uri.UnescapeDataString(rawQuery);
        string[] starters = { "Create an image of ", "Ask about this file: ", "Help me brainstorm ideas for " };
        return starters.Any(s => query.StartsWith(s, StringComparison.OrdinalIgnoreCase))
            ? $"https://www.google.com/search?udm=50&q={rawQuery}"
            : url;
    }

    // File picker for the "Ask about files" chip: common document and
    // image types a user would ask AI about. Null when cancelled/failed.
    private async Task<StorageFile?> PickHomeAttachmentAsync()
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            foreach (var ext in new[] { ".pdf", ".txt", ".md", ".docx", ".png", ".jpg", ".jpeg" })
                picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSingleFileAsync();
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? FaviconImage(AppEntry app, ShortcutItem item)
    {
        if (string.IsNullOrEmpty(app.FaviconBase64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(app.FaviconBase64);
            var ms = new MemoryStream(bytes);
            var ras = ms.AsRandomAccessStream();
            item.IconStream = ras; // keep alive during async decode (see UiFactory.ServiceTile)
            var bmp = new BitmapImage();
            bmp.SetSource(ras);
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
