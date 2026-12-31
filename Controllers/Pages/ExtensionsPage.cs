using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

// Extensions page (app://extensions): the registry of browser
// extensions with a per-extension scope chosen by the user — "for all
// profiles" or "only this account". Adding/toggling/changing scope
// updates the desired state in global.db and reconciles the current
// profile immediately; every other profile plants on its next open.
public sealed partial class MainWindow
{
    private FrameworkElement BuildExtensionsPage(Account account)
    {
        var root = new StackPanel { Spacing = 0 };
        root.Children.Add(UiFactory.Text("Extensions", 20, Pal.Ink, UiWeight.SemiBold));
        var intro = UiFactory.Text(
            "Extensions run code from their publishers inside this account's pages. Only install extensions you trust. Add an unpacked folder or a .zip/.crx file, and choose whether it is for all profiles or only this account.",
            13, Pal.Muted);
        intro.TextWrapping = TextWrapping.Wrap;
        intro.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(intro);

        CoreWebView2? CurrentProfileCore() => TabsOf(account.Id)
            .Where(t => !t.IsInternal)
            .Select(t => t.View?.CoreWebView2)
            .FirstOrDefault(core => core is not null);

        async Task ReconcileCurrentProfileAsync()
        {
            var core = CurrentProfileCore();
            if (core is not null)
                await _store.ReconcileExtensionsAsync(core, account.WebViewProfileName);
        }

        void RefreshExtensionsPage()
        {
            if (ActiveTab is { InternalKind: "extensions" }) RefreshContentVisibility();
        }

        async Task ConfirmRemoveExtensionAsync(BrowserExtensionEntry entry)
        {
            var dialog = new ContentDialog
            {
                Title = Localizer.T("Remove extension?"),
                Content = new TextBlock
                {
                    Text = Localizer.F(
                        "Remove \"{0}\" from the registry and delete its local copy? Profiles that already have it will drop it the next time they open.",
                        entry.Name),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = Localizer.T("Remove"),
                CloseButtonText = Localizer.T("Cancel"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot,
            };
            try
            {
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            catch { return; }
            _store.RemoveExtension(entry.Key);
            await ReconcileCurrentProfileAsync();
            RefreshExtensionsPage();
        }

        Border ExtensionCard(BrowserExtensionEntry entry)
        {
            var body = new StackPanel { Spacing = 4 };
            var name = UiFactory.Text(entry.Name, 15, Pal.Ink, UiWeight.SemiBold, trim: true);
            ToolTipService.SetToolTip(name, entry.Name);
            body.Children.Add(name);
            body.Children.Add(UiFactory.Text(
                Localizer.F("Version {0} - Manifest V{1}", entry.Version, entry.ManifestVersion),
                12, Pal.Muted));
            body.Children.Add(UiFactory.Text(
                string.Equals(entry.Scope, AppStore.ExtensionScopeGlobal, StringComparison.Ordinal)
                    ? Localizer.T("For all profiles")
                    : Localizer.T("Only this account"),
                12, Pal.Accent, UiWeight.Medium));
            var warningParts = new List<string>();
            foreach (string warning in entry.Warnings.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                warningParts.Add(warning switch
                {
                    "Manifest V2" => Localizer.T("Manifest V2 extensions may not work"),
                    "nativeMessaging" => Localizer.T("Needs a companion program (native messaging) and may not work in this app"),
                    _ => warning,
                });
            }
            if (warningParts.Count > 0)
            {
                var warningText = UiFactory.Text(string.Join(" - ", warningParts), 12, Pal.Danger);
                warningText.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(warningText);
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
            var enabledToggle = new ToggleSwitch
            {
                IsOn = entry.DesiredEnabled,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(enabledToggle, $"Enabled {entry.Name}");
            ToolTipService.SetToolTip(enabledToggle, Localizer.T("Enabled"));
            enabledToggle.Toggled += async (_, _) =>
            {
                _store.SetExtensionEnabled(entry.Key, enabledToggle.IsOn);
                await ReconcileCurrentProfileAsync();
            };
            actions.Children.Add(enabledToggle);

            bool isGlobal = string.Equals(entry.Scope, AppStore.ExtensionScopeGlobal, StringComparison.Ordinal);
            var scopeBtn = UiFactory.PillButton(Pal,
                isGlobal ? "Make this account only" : "Make for all profiles", false, 32);
            AutomationProperties.SetName(scopeBtn, $"Scope {entry.Name}");
            ToolTipService.SetToolTip(scopeBtn, isGlobal
                ? Localizer.T("Keep this extension only in the current account")
                : Localizer.T("Plant this extension in every profile"));
            scopeBtn.Click += async (_, _) =>
            {
                _store.SetExtensionScope(
                    entry.Key,
                    isGlobal ? AppStore.ExtensionScopeProfile : AppStore.ExtensionScopeGlobal,
                    account.WebViewProfileName);
                await ReconcileCurrentProfileAsync();
                RefreshExtensionsPage();
            };
            actions.Children.Add(scopeBtn);

            var removeBtn = UiFactory.PillButton(Pal, "Remove", false, 32);
            AutomationProperties.SetName(removeBtn, $"Remove {entry.Name}");
            ToolTipService.SetToolTip(removeBtn, Localizer.T("Remove"));
            removeBtn.Click += (_, _) => _ = ConfirmRemoveExtensionAsync(entry);
            actions.Children.Add(removeBtn);
            body.Children.Add(actions);

            var card = new Border
            {
                Background = Pal.Surface,
                CornerRadius = new CornerRadius(16),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 12),
                Child = body,
            };
            AutomationProperties.SetName(card, entry.Name);
            return card;
        }

        // Current-profile status line (planted right now vs deferred).
        var status = UiFactory.Text(Localizer.T("Checking this profile..."), 13, Pal.Muted);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0, 16, 0, 0);
        AutomationProperties.SetName(status, "Extension profile status");
        root.Children.Add(status);
        _ = RefreshExtensionStatusAsync(status);
        async Task RefreshExtensionStatusAsync(TextBlock statusText)
        {
            try
            {
                var core = CurrentProfileCore();
                if (core is null)
                {
                    statusText.Text = Localizer.T(
                        "Open any website tab and this account's extensions will be planted automatically.");
                    return;
                }
                var installed = await core.Profile.GetBrowserExtensionsAsync();
                statusText.Text = Localizer.F(
                    "{0} extension(s) are planted in this profile right now.",
                    installed.Count);
            }
            catch
            {
                statusText.Text = Localizer.T("Extension status could not be read for this profile.");
            }
        }

        // Add controls: scope choice + source pickers.
        var addCardBody = new StackPanel { Spacing = 10 };
        var scopeCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 220,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        scopeCombo.Items.Add(Localizer.T("For all profiles"));
        scopeCombo.Items.Add(Localizer.T("Only this account"));
        scopeCombo.SelectedIndex = 0;
        AutomationProperties.SetName(scopeCombo, "Extension scope");
        ToolTipService.SetToolTip(scopeCombo, Localizer.T("Choose who gets this extension"));
        addCardBody.Children.Add(scopeCombo);

        async Task AddExtensionAsync(bool archive)
        {
            bool profileOnly = scopeCombo.SelectedIndex == 1;
            string scope = profileOnly ? AppStore.ExtensionScopeProfile : AppStore.ExtensionScopeGlobal;
            string profileName = profileOnly ? account.WebViewProfileName : "";
            try
            {
                string? path = archive ? await PickExtensionArchiveAsync() : await PickExtensionFolderAsync();
                if (string.IsNullOrEmpty(path)) return;
                await Task.Run(() =>
                {
                    if (archive) _store.ImportExtensionFromArchive(path, scope, profileName);
                    else _store.ImportExtensionFromFolder(path, scope, profileName);
                });
                await ReconcileCurrentProfileAsync();
                RefreshExtensionsPage();
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Extensions", ex.Message);
            }
        }

        var addButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var addFolderBtn = UiFactory.PillButton(Pal, "Add extension from folder", true, 36);
        AutomationProperties.SetName(addFolderBtn, "Add extension from folder");
        ToolTipService.SetToolTip(addFolderBtn,
            Localizer.T("Pick an unpacked extension folder (manifest.json at its root)"));
        addFolderBtn.Click += (_, _) => _ = AddExtensionAsync(archive: false);
        addButtons.Children.Add(addFolderBtn);
        var addArchiveBtn = UiFactory.PillButton(Pal, "Add extension from .zip or .crx", false, 36);
        AutomationProperties.SetName(addArchiveBtn, "Add extension from .zip or .crx");
        ToolTipService.SetToolTip(addArchiveBtn,
            Localizer.T("Pick a packed extension file (.zip or .crx)"));
        addArchiveBtn.Click += (_, _) => _ = AddExtensionAsync(archive: true);
        addButtons.Children.Add(addArchiveBtn);
        addCardBody.Children.Add(addButtons);
        var addCard = new Border
        {
            Background = Pal.Surface,
            CornerRadius = new CornerRadius(16),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 16, 0, 0),
            Child = addCardBody,
        };
        root.Children.Add(addCard);

        var entries = _store.ListExtensions();
        void Section(string title, List<BrowserExtensionEntry> items)
        {
            var heading = UiFactory.Text(title, 15, Pal.Ink, UiWeight.SemiBold);
            heading.Margin = new Thickness(0, 24, 0, 8);
            root.Children.Add(heading);
            if (items.Count == 0)
            {
                root.Children.Add(UiFactory.Text(Localizer.T("No extensions here yet."), 13, Pal.Muted));
                return;
            }
            var list = new StackPanel { Spacing = 8 };
            foreach (var entry in items) list.Children.Add(ExtensionCard(entry));
            root.Children.Add(list);
        }

        Section("For all profiles",
            entries.Where(e => string.Equals(e.Scope, AppStore.ExtensionScopeGlobal, StringComparison.Ordinal)).ToList());
        Section("Only this account",
            entries.Where(e => string.Equals(e.Scope, AppStore.ExtensionScopeProfile, StringComparison.Ordinal)
                                 && string.Equals(e.ProfileName, account.WebViewProfileName, StringComparison.OrdinalIgnoreCase)).ToList());
        if (entries.Any(e => string.Equals(e.Scope, AppStore.ExtensionScopeProfile, StringComparison.Ordinal)
                              && !string.Equals(e.ProfileName, account.WebViewProfileName, StringComparison.OrdinalIgnoreCase)))
        {
            var note = UiFactory.Text(
                Localizer.T("Extensions for other accounts are managed from those accounts."),
                12, Pal.Muted);
            note.Margin = new Thickness(0, 12, 0, 0);
            root.Children.Add(note);
        }

        return PageShell(PageScroll(root, 1024, new Thickness(32, 24, 32, 24)));
    }
}
