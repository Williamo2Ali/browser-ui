using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private async Task ConfirmDeleteAccountAsync(Account account)
    {
        // A locked vault must be proven openable (correct password) before
        // anything of its data is deleted.
        if (_store.IsAccountLocked(account.Id))
        {
            var password = await PromptVaultPasswordAsync(account.Name);
            if (password is null) return;
            if (!_store.TryUnlockAccount(account.Id, password, out var error))
            {
                await ShowMessageAsync("Account locked", error ?? "Incorrect account data password.");
                return;
            }
        }

        // Confirmation modal: the red Delete button stays disabled for
        // 3 seconds (countdown shown) so a stray click can never delete
        // an account outright.
        var root = new StackPanel { Spacing = 14, Padding = new Thickness(24) };

        var countdownText = UiFactory.Text(Localizer.F("Delete available in {0}s", 3), 12, Pal.Muted);
        var deleteLabel = UiFactory.Text(Localizer.F("Delete ({0}s)", 3), 13, Pal.White, UiWeight.SemiBold);
        var deleteBtn = new Button
        {
            Height = 40,
            MinWidth = 120,
            Padding = new Thickness(18, 0, 18, 0),
            CornerRadius = new CornerRadius(20),
            Background = Pal.Danger,
            BorderBrush = Pal.Danger,
            BorderThickness = new Thickness(1),
            Foreground = Pal.White,
            Content = deleteLabel,
            IsEnabled = false,
        };
        deleteBtn.Resources["ButtonBackgroundPointerOver"] = Pal.Brush("#F25548");
        deleteBtn.Resources["ButtonBackgroundPressed"] = Pal.Danger;
        AutomationProperties.SetName(deleteBtn, "Delete");
        ToolTipService.SetToolTip(deleteBtn, "Delete");

        int remaining = 3;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining > 0)
            {
                countdownText.Text = Localizer.F("Delete available in {0}s", remaining);
                deleteLabel.Text = Localizer.F("Delete ({0}s)", remaining);
            }
            else
            {
                timer.Stop();
                countdownText.Text = "";
                deleteBtn.IsEnabled = true;
                deleteLabel.Text = Localizer.T("Delete");
            }
        };

        root.Children.Add(OverlayHeader(Localizer.F("Delete {0}?", account.Name), account.Email,
            () => { timer.Stop(); CloseOverlay(); }));
        var message = UiFactory.Text(Localizer.F("Deleting {0} permanently removes everything related to this email ({1}) \u2014 its apps, bookmarks, history, tabs and stored data. This cannot be undone, and you will not be able to recover anything.", account.Name, account.Email), 13, Pal.Ink);
        message.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(message);
        root.Children.Add(countdownText);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 40);
        cancelBtn.Click += (_, _) => { timer.Stop(); CloseOverlay(); };
        buttons.Children.Add(cancelBtn);
        deleteBtn.Click += (_, _) => { timer.Stop(); CloseOverlay(); PerformDelete(); };
        buttons.Children.Add(deleteBtn);
        root.Children.Add(buttons);

        OpenOverlay("account-delete", OverlayCard(root, OverlayWidth(520)));
        timer.Start();
        return;

        void PerformDelete()
        {

        foreach (var tab in _tabs.Where(t => t.AccountId == account.Id).ToList())
        {
            if (tab.View is not null)
            {
                try { ContentHost.Children.Remove(tab.View); } catch { }
                try { tab.View.Close(); } catch { }
                tab.View = null;
            }
            _tabs.Remove(tab);
        }
        _store.Data.Accounts.Remove(account);
        foreach (var app in _store.Data.Apps.Where(a => a.AccountId == account.Id).ToList())
            AppShortcut.Delete(app);
        _store.Data.Apps.RemoveAll(a => a.AccountId == account.Id);
        _store.Data.Bookmarks.RemoveAll(b => b.AccountId == account.Id);
        _store.Data.BookmarkFolders.RemoveAll(f => f.AccountId == account.Id);
        _store.Data.Recent.RemoveAll(r => r.AccountId == account.Id);
        _store.Data.SessionTabs.RemoveAll(r => r.AccountId == account.Id);

        if (_store.Data.ActiveAccountId == account.Id)
        {
            DisposeAccountPanelView();
            _store.Data.ActiveAccountId = null;
            _store.Save();
            ShowAccountsSelection();
        }
        else
        {
            _store.Save();
            RefreshAccountsSelection();
        }
        }
    }
}
