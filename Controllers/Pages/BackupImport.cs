using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

public sealed partial class MainWindow
{
    /* --------------------------------------------------------------- backup / metadata / imports */

    private async Task ExportBackupAsync()
    {
        var file = await PickSaveFileAsync("browserui-backup.json");
        if (file is null) return;
        var json = JsonSerializer.Serialize(_store.Data, new JsonSerializerOptions { WriteIndented = true });
        await Windows.Storage.FileIO.WriteTextAsync(file, json);
        await ShowMessageAsync("Backup", "Backup saved. It contains accounts, apps, bookmarks, history and settings — no sign-in cookies.");
    }

    private async Task RestoreBackupAsync()
    {
        var confirm = new ContentDialog
        {
            Title = Localizer.T("Restore a backup?"),
            Content = new TextBlock { Text = Localizer.T("Current data will be replaced entirely by the backup file. All WKeepass passwords will be permanently erased; the backup does not contain them."), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Localizer.T("Restore"),
            CloseButtonText = Localizer.T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        var file = await PickOpenFileAsync(".json", "JSON backup");
        if (file is null) return;
        try
        {
            var text = await Windows.Storage.FileIO.ReadTextAsync(file);
            var data = JsonSerializer.Deserialize<AppData>(text);
            if (data is null) throw new InvalidOperationException("Not a Browser UI backup file.");
            foreach (var tab in _tabs.ToList())
            {
                if (tab.View is not null)
                {
                    try { ContentHost.Children.Remove(tab.View); } catch { }
                    try { tab.View.Close(); } catch { }
                    tab.View = null;
                }
            }
            _tabs.Clear();
            _activeTabId = null;
            _contentOverlay = null;
            _store.ReplaceData(data);
            _store.Save();
            // A restored backup may carry pre-128x128 (padded) pictures.
            await NormalizeStoredProfilePicturesAsync(refreshAccountsScreen: false);
            ApplyTheme();
            if (_store.AccountById(_store.Data.ActiveAccountId) is not null)
                EnterAccount(_store.Data.ActiveAccountId!);
            else
                ShowAccountsSelection();
            await ShowMessageAsync("Backup", "Backup restored.");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Restore failed", ex.Message);
        }
    }

    private async Task ExportMetadataAsync()
    {
        var meta = new MetadataFile
        {
            Accounts = _store.Data.Accounts.Select(a => new MetadataAccount
            {
                Name = a.Name,
                Email = a.Email,
                Provider = a.Provider,
                Color = a.Color,
                ProfileImageBase64 = a.ProfileImageBase64,
                Emoji = a.Emoji,
                Notes = a.Notes,
                FullName = a.FullName,
                Phone1 = a.Phone1,
                Phone2 = a.Phone2,
                Street = a.Street,
                City = a.City,
                Region = a.Region,
                PostalCode = a.PostalCode,
                Country = a.Country,
                Address = a.Address,
                Education = a.Education,
                Apps = _store.Data.Apps.Where(x => x.AccountId == a.Id)
                    .Select(x => new MetadataApp { Service = x.Service, Name = x.Name, Url = x.Url }).ToList(),
            }).ToList(),
        };
        var file = await PickSaveFileAsync("browserui-metadata.json");
        if (file is null) return;
        var json = JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });
        await Windows.Storage.FileIO.WriteTextAsync(file, json);
    }

    // CSV columns: account_name,email,provider,color,service,app_name,url
    private void ImportCsv(string csv)
    {
        var lines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return;
        var header = ParseCsvLine(lines[0]).Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Idx(string name, int fallback) { var i = header.IndexOf(name); return i >= 0 ? i : fallback; }
        int iName = Idx("account_name", 0), iEmail = Idx("email", 1), iProvider = Idx("provider", 2),
            iColor = Idx("color", 3), iService = Idx("service", 4), iApp = Idx("app_name", 5), iUrl = Idx("url", 6);

        string Get(List<string> cols, int i) => i < cols.Count ? cols[i].Trim() : "";

        foreach (var line in lines.Skip(1))
        {
            var cols = ParseCsvLine(line);
            var name = Get(cols, iName);
            if (string.IsNullOrEmpty(name)) continue;
            var email = Get(cols, iEmail);
            var account = _store.Data.Accounts.FirstOrDefault(a =>
                a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                a.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
            if (account is null)
            {
                var color = Get(cols, iColor);
                account = new Account
                {
                    Id = AppStore.NewId(),
                    Name = name,
                    Email = email,
                    Provider = Get(cols, iProvider),
                    Color = color.StartsWith("#") && color.Length == 7 ? color : "#5B3DF5",
                    WebViewProfileName = AppStore.NewProfileName(),
                };
                _store.Data.Accounts.Add(account);
            }
            var service = Get(cols, iService).ToLowerInvariant();
            var appName = Get(cols, iApp);
            var url = Get(cols, iUrl);
            if (service.Length > 0 && (appName.Length > 0 || url.Length > 0))
            {
                var meta = ServiceCatalog.All.FirstOrDefault(m => m.Key == service);
                _store.Data.Apps.Add(new AppEntry
                {
                    Id = AppStore.NewId(),
                    AccountId = account.Id,
                    Service = meta?.Key ?? "other",
                    Name = appName.Length > 0 ? appName : meta?.Label ?? "Other",
                    Url = url.Length > 0 ? url : meta?.DefaultUrl ?? "",
                });
            }
        }
        _store.Save();
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                    else inQuotes = false;
                }
                else current.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { result.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        result.Add(current.ToString());
        return result;
    }

    private void ImportMetadata(string json)
    {
        var meta = JsonSerializer.Deserialize<MetadataFile>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (meta is null) return;
        foreach (var ma in meta.Accounts)
        {
            if (string.IsNullOrWhiteSpace(ma.Name)) continue;
            var account = _store.Data.Accounts.FirstOrDefault(a =>
                a.Name.Equals(ma.Name, StringComparison.OrdinalIgnoreCase) &&
                a.Email.Equals(ma.Email ?? "", StringComparison.OrdinalIgnoreCase));
            if (account is null)
            {
                account = new Account
                {
                    Id = AppStore.NewId(),
                    Name = ma.Name,
                    Email = ma.Email ?? "",
                    Provider = ma.Provider ?? "",
                    Color = string.IsNullOrWhiteSpace(ma.Color) ? "#5B3DF5" : ma.Color,
                    ProfileImageBase64 = ma.ProfileImageBase64,
                    Emoji = ma.Emoji,
                    Notes = ma.Notes,
                    FullName = ma.FullName,
                    Phone1 = ma.Phone1,
                    Phone2 = ma.Phone2,
                    Street = ma.Street,
                    City = ma.City,
                    Region = ma.Region,
                    PostalCode = ma.PostalCode,
                    Country = ma.Country,
                    Address = ma.Address,
                    Education = ma.Education,
                    WebViewProfileName = AppStore.NewProfileName(),
                };
                _store.Data.Accounts.Add(account);
            }
            foreach (var app in ma.Apps)
            {
                var svc = ServiceCatalog.All.FirstOrDefault(m => m.Key == (app.Service ?? "").ToLowerInvariant());
                _store.Data.Apps.Add(new AppEntry
                {
                    Id = AppStore.NewId(),
                    AccountId = account.Id,
                    Service = svc?.Key ?? "other",
                    Name = string.IsNullOrWhiteSpace(app.Name) ? svc?.Label ?? "Other" : app.Name,
                    Url = app.Url ?? "",
                });
            }
        }
        _store.Save();
        // Imported pictures may predate the 128x128 normalization.
        _ = NormalizeStoredProfilePicturesAsync();
    }
}
