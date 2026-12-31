using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using BrowserUI.Common;
using BrowserUI.Controllers.UI;
using BrowserUI.Controls;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, DispatcherTimer> _wkIdle = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TextBlock Label, WKeepassEntry Entry)> _wkTotpLabels = new(StringComparer.Ordinal);
    private DispatcherTimer? _wkClip, _wkTotpTimer;
    private ContentDialog? _wkDialog;
    private bool _wkPromptOpen;

    // ───────────── الصفحة ─────────────

    private FrameworkElement BuildWKeepassPage(Account account)
    {
        string id = account.Id;
        WkStopTotp();
        var root = new StackPanel { Spacing = 12 };
        root.Children.Add(UiFactory.Text("WKeepass", 20, Pal.Ink, UiWeight.SemiBold));

        switch (_store.GetWKeepassState(id))
        {
            case WKeepassState.VaultClosed:
                root.Children.Add(UiFactory.Text("Unlock the account first.", 14, Pal.Ink));
                break;
            case WKeepassState.NotInitialized:
                WkBuildSetup(root, id);
                break;
            case WKeepassState.Locked:
                WkBuildUnlock(root, id);
                break;
            default:
                WkBuildVault(root, id);
                break;
        }

        root.PointerMoved += (_, _) => WkTouch(id);
        root.KeyDown += (_, _) => WkTouch(id);
        Localizer.Apply(root);
        return PageShell(PageScroll(root, 1360, new Thickness(32, 24, 32, 24)));
    }

    private void WkBuildSetup(StackPanel root, string id)
    {
        var first = WkSecret("Master password (8+ characters). It cannot be recovered.");
        var again = WkSecret("Confirm password");
        void Create()
        {
            if (first.Text.Length < 8 || first.Text != again.Text)
            {
                again.Error = "Passwords must match and have 8+ characters.";
                return;
            }
            try { _store.InitializeWKeepass(id, first.Text); WkRefresh(id); }
            catch (Exception ex) { again.Error = ex.Message; }
        }
        first.Submitted += again.FocusInput;
        again.Submitted += Create;
        root.Children.Add(first);
        root.Children.Add(again);
        root.Children.Add(WkButton("Create", Create, primary: true));
    }

    private void WkBuildUnlock(StackPanel root, string id)
    {
        var box = WkSecret("Master password");
        void Unlock()
        {
            if (_store.TryUnlockWKeepass(id, box.Text)) WkRefresh(id);
            else box.Error = "Wrong password.";
        }
        box.Submitted += Unlock;
        root.Children.Add(box);
        root.Children.Add(WkButton("Unlock", Unlock, primary: true));
    }

    private void WkBuildVault(StackPanel root, string id)
    {
        var bar = WkHorizontal(
            WkButton("Add", () => _ = WkEdit(id, null), primary: true),
            WkButton("Lock", () => WkLock(id)),
            WkButton("Change password", () => _ = WkChangePasswordAsync(id)),
            WkButton("Export encrypted", () => _ = WkExportAsync(id)),
            WkButton("Import encrypted", () => _ = WkImportAsync(id)));
        root.Children.Add(bar);
        root.Children.Add(WkNote("Storing the TOTP secret next to the password weakens the second factor."));

        var search = new WkTextBoxOption(Pal.Ink, Pal.Muted, Pal.Danger, placeholder: "Search",
            type: WkTextBoxType.Cancel, fieldBackground: Pal.Omnibox, line: Pal.Line, accent: Pal.Accent);
        var list = new StackPanel { Spacing = 8 };
        var entries = _store.ListWKeepassEntries(id);
        void Fill()
        {
            WkStopTotp();
            list.Children.Clear();
            string q = search.Text.Trim();
            foreach (var e in entries.Where(e => $"{e.Title} {e.Url} {e.Username} {e.Tags}"
                         .Contains(q, StringComparison.OrdinalIgnoreCase)))
                list.Children.Add(WkRow(id, e));
            if (list.Children.Count == 0) list.Children.Add(UiFactory.Text("No entries", 14, Pal.Ink));
            // لا رموز TOTP تُحسب عند فتح الصفحة: تُنشأ يدويًا فقط بزر الإدخال نفسه.
        }
        search.TextChanged += Fill;
        Fill();
        root.Children.Add(search);
        root.Children.Add(list);

        var hosts = _store.ListWKeepassNeverAskHosts(id);
        if (hosts.Count == 0) return;
        root.Children.Add(UiFactory.Text("Never ask for these sites", 13, Pal.Muted, UiWeight.SemiBold));
        foreach (string host in hosts)
        {
            var hostText = UiFactory.Text(host, 13, Pal.Ink);
            hostText.VerticalAlignment = VerticalAlignment.Center;
            root.Children.Add(WkHorizontal(hostText, WkButton("Remove", () =>
            {
                _store.RemoveWKeepassNeverAsk(id, host);
                WkRefresh(id);
            })));
        }
    }

    private UIElement WkRow(string accountId, WKeepassEntry e)
    {
        bool hasTotp = e.TotpSecret.Length > 0;

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(UiFactory.Text(e.Title, 15, Pal.Ink, UiWeight.SemiBold, trim: true));
        string sub = $"{e.Username}  {e.Url}";
        if (e.LastUsedUtc.Length >= 10) sub += $"  •  {Localizer.T("Last used")} {e.LastUsedUtc[..10]}";
        info.Children.Add(UiFactory.Text(sub, 12, Pal.Ink, trim: true));

        TextBlock? totpLabel = null;
        if (hasTotp)
        {
            totpLabel = UiFactory.Text("", 13, Pal.Ink, UiWeight.Medium);
            totpLabel.Visibility = Visibility.Collapsed;
            info.Children.Add(totpLabel);
        }

        var passLabel = UiFactory.Text("••••••••", 12, Pal.Muted);
        passLabel.Visibility = Visibility.Collapsed;
        info.Children.Add(passLabel);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(WkButton("Copy user", () => WkCopyAndUse(accountId, e, e.Username)));
        actions.Children.Add(WkButton("Copy password", () => WkCopyAndUse(accountId, e, e.Password)));
        if (hasTotp)
        {
            actions.Children.Add(WkButton("Copy TOTP", () =>
            {
                // سر تالف لا يجب أن يُسقط التطبيق.
                try { WkCopyAndUse(accountId, e, WkTotpCode(e, DateTimeOffset.UtcNow.ToUnixTimeSeconds())); }
                catch (Exception ex) { _ = ShowMessageAsync("WKeepass", ex.Message); }
            }));

            // الرمز يُنشأ يدويًا فقط عند الضغط، لهذا الإدخال وحده.
            ButtonMain totpBtn = null!;
            totpBtn = WkButton("Generate TOTP", () =>
            {
                var label = totpLabel!;
                if (_wkTotpLabels.Remove(e.Id))
                {
                    label.Text = "";
                    label.Visibility = Visibility.Collapsed;
                    if (totpBtn.Content is TextBlock tb) tb.Text = Localizer.T("Generate TOTP");
                    if (_wkTotpLabels.Count == 0) WkStopTotpTimer();
                    return;
                }
                try { WkRefreshTotpLabel(label, e, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
                catch (Exception ex) { _ = ShowMessageAsync("WKeepass", ex.Message); return; }
                _wkTotpLabels[e.Id] = (label, e);
                label.Visibility = Visibility.Visible;
                if (totpBtn.Content is TextBlock tb2) tb2.Text = Localizer.T("Hide TOTP");
                WkEnsureTotpTimer();
            });
            actions.Children.Add(totpBtn);
        }

        bool shown = false;
        Button showBtn = null!;
        showBtn = WkButton("Show password", () =>
        {
            shown = !shown;
            passLabel.Text = shown ? e.Password : "••••••••";
            passLabel.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (showBtn.Content is TextBlock tb) tb.Text = Localizer.T(shown ? "Hide password" : "Show password");
        });
        actions.Children.Add(showBtn);

        if (Uri.TryCreate(e.Url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            actions.Children.Add(WkButton("Open site", () =>
            {
                _store.TouchWKeepassLastUsed(accountId, e.Id);
                CreateTab(accountId, e.Url);
            }));
        actions.Children.Add(WkButton("Edit", () => _ = WkEdit(accountId, e)));
        actions.Children.Add(WkButton("Delete", () => _ = WkDeleteAsync(accountId, e)));

        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(info, 0);
        Grid.SetColumn(info, 0);
        Grid.SetRow(actions, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(info);
        grid.Children.Add(actions);

        var card = UiFactory.Card(Pal, grid, 12);
        card.Padding = new Thickness(12, 8, 12, 8);

        // صف واحد في العرض الكامل؛ عند التصغير تنتقل الأزرار إلى صف ثانٍ
        // داخل الكارت نفسه تحت المعلومات. الحدّ ديناميكي حسب عرض أزرار
        // هذا الإدخال (تختلف حسب عددها ولغة الواجهة) زائد حد أدنى للمعلومات.
        bool narrow = false;
        card.SizeChanged += (_, _) =>
        {
            if (card.ActualWidth <= 0) return;
            double actionsWidth = actions.Spacing * Math.Max(0, actions.Children.Count - 1);
            foreach (UIElement child in actions.Children) actionsWidth += child.DesiredSize.Width;
            double singleRowMinWidth = actionsWidth + 260 + 36;
            bool nowNarrow = card.ActualWidth < singleRowMinWidth;
            if (nowNarrow == narrow) return;
            narrow = nowNarrow;
            if (narrow)
            {
                Grid.SetRow(actions, 1);
                Grid.SetColumn(actions, 0);
                Grid.SetColumnSpan(actions, 2);
            }
            else
            {
                Grid.SetRow(actions, 0);
                Grid.SetColumn(actions, 1);
                Grid.SetColumnSpan(actions, 1);
            }
            grid.RowSpacing = narrow ? 8 : 0;
        };
        return card;
    }

    // ───────────── أدوات مساعدة ─────────────

    private WkTextBox WkField(string label = "", string value = "", string placeholder = "", bool multiline = false)
        => new(Pal.Ink, Pal.Muted, Pal.Danger, label, placeholder, multiline: multiline, fieldBackground: Pal.Omnibox, line: Pal.Line, accent: Pal.Accent) { Text = value };

    private WkTextBoxOption WkSecret(string label, string value = "")
        => new(Pal.Ink, Pal.Muted, Pal.Danger, label, type: WkTextBoxType.Password, fieldBackground: Pal.Omnibox, line: Pal.Line, accent: Pal.Accent) { Text = value };

    // أزرار WKeepass من المكوّن الأساسي ButtonMain بارتفاع 34،
    // مع اسم الأتمتة والتلميح والنقر كما كانت دائمًا.
    private ButtonMain WkButton(string text, Action click, bool primary = false)
    {
        var b = new ButtonMain(Pal, text, primary, 34);
        AutomationProperties.SetName(b, text);
        ToolTipService.SetToolTip(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    private static StackPanel WkHorizontal(params UIElement[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static StackPanel WkForm(params UIElement[] children)
    {
        var form = new StackPanel { Spacing = 8, Width = 360 };
        foreach (var child in children) form.Children.Add(child);
        Localizer.Apply(form);
        return form;
    }

    private TextBlock WkNote(string text)
    {
        var note = UiFactory.Text(text, 12, Pal.Muted);
        note.TextWrapping = TextWrapping.Wrap;
        return note;
    }

    private TextBlock WkError() => new() { TextWrapping = TextWrapping.Wrap, Foreground = Pal.Danger };

    // كل الحوارات تُسجَّل في _wkDialog حتى يغلقها القفل التلقائي.
    private ContentDialog WkDialog(string title, object content, string primary, XamlRoot? root = null)
    {
        var dialog = new ContentDialog
        {
            Title = Localizer.T(title), Content = content,
            PrimaryButtonText = Localizer.T(primary), CloseButtonText = Localizer.T("Cancel"),
            DefaultButton = ContentDialogButton.Close, XamlRoot = root ?? RootGrid.XamlRoot,
            // Pin the template to the live palette (as with Background
            // below): standalone windows may carry an older theme.
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
        };
        // Theme-only: surface/border and the footer/link accent brushes
        // follow the app palette (Pal) in both themes instead of the
        // system defaults the dialog template would otherwise use.
        dialog.Background = Pal.Surface;
        dialog.BorderBrush = Pal.LineSoft;
        dialog.Resources["AccentFillColorDefaultBrush"] = Pal.Accent;
        dialog.Resources["AccentFillColorSecondaryBrush"] = Pal.AccentHover;
        dialog.Resources["AccentFillColorTertiaryBrush"] = Pal.AccentHover;
        dialog.Resources["AccentFillColorDisabledBrush"] = Pal.Line;
        dialog.Resources["TextOnAccentFillColorPrimaryBrush"] = Pal.OnAccent;
        dialog.Resources["TextOnAccentFillColorSecondaryBrush"] = Pal.OnAccent;
        dialog.Resources["TextOnAccentFillColorDisabledBrush"] = Pal.Muted;
        dialog.Resources["ControlFillColorDefaultBrush"] = Pal.Surface;
        dialog.Resources["ControlFillColorSecondaryBrush"] = Pal.Hover;
        dialog.Resources["ControlFillColorTertiaryBrush"] = Pal.HoverStrong;
        dialog.Resources["TextFillColorPrimaryBrush"] = Pal.Ink;
        dialog.Resources["TextFillColorSecondaryBrush"] = Pal.Muted;
        // موارد لون الزر الأساسي قبل إظهار الحوار حتى يقرأها القالب عند التمرير:
        // أحمر عاديًا، أخضر عند التمرير أو الضغط.
        var wkRed = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
        var wkGreen = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Green);
        var wkWhite = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        dialog.Resources["AccentButtonBackground"] = wkRed;
        dialog.Resources["AccentButtonBackgroundPointerOver"] = wkGreen;
        dialog.Resources["AccentButtonBackgroundPressed"] = wkGreen;
        dialog.Resources["AccentButtonForeground"] = wkWhite;
        dialog.Resources["AccentButtonForegroundPointerOver"] = wkWhite;
        dialog.Resources["AccentButtonForegroundPressed"] = wkWhite;
        dialog.Resources["AccentButtonBorderBrush"] = wkRed;
        dialog.Resources["AccentButtonBorderBrushPointerOver"] = wkGreen;
        dialog.Resources["AccentButtonBorderBrushPressed"] = wkGreen;
        // موارد الحوار العامة لا تصل لأزرار القالب، فكان الزر الأساسي يندمج
        // مع الخلفية غير مرئي. نلوّنه صراحة على الزر نفسه عند فتح الحوار:
        // الأساسي بلون الأكسنت، وغيره بلون الحوار العادي.
        dialog.Opened += (_, _) =>
        {
            string primaryText = Localizer.T(primary);
            var stack = new Stack<DependencyObject>();
            stack.Push(dialog);
            while (stack.Count > 0)
            {
                var el = stack.Pop();
                if (el is Button btn)
                {
                    if (string.Equals(btn.Content?.ToString(), primaryText, StringComparison.Ordinal))
                    {
                        // تجربة لون الزر الأساسي: أحمر عاديًا، أخضر عند التمرير/الضغط.
                        var red = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                        var green = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Green);
                        var white = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
                        btn.Background = red;
                        btn.Foreground = white;
                        btn.BorderBrush = red;
                        btn.Resources["AccentButtonBackground"] = red;
                        btn.Resources["AccentButtonBackgroundPointerOver"] = green;
                        btn.Resources["AccentButtonBackgroundPressed"] = green;
                        btn.Resources["AccentButtonForeground"] = white;
                        btn.Resources["AccentButtonForegroundPointerOver"] = white;
                        btn.Resources["AccentButtonForegroundPressed"] = white;
                        btn.Resources["AccentButtonBorderBrush"] = red;
                        btn.Resources["AccentButtonBorderBrushPointerOver"] = green;
                        btn.Resources["AccentButtonBorderBrushPressed"] = green;
                        btn.PointerEntered += (_, _) => btn.Background = green;
                        btn.PointerExited += (_, _) => btn.Background = red;
                    }
                    else
                    {
                        btn.Background = Pal.Surface;
                        btn.Foreground = Pal.Ink;
                        btn.BorderBrush = Pal.LineSoft;
                    }
                }
                int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(el);
                for (int i = count - 1; i >= 0; i--)
                    stack.Push(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(el, i));
            }
        };
        return _wkDialog = dialog;
    }

    // ───────────── القفل والمؤقتات ─────────────

    private void WkRefresh(string accountId)
    {
        WkTouch(accountId);
        RefreshContentVisibility();
    }

    // مؤقت مستقل لكل حساب، يُعاد تشغيله مع كل نشاط (5 دقائق).
    private void WkTouch(string accountId)
    {
        if (!_store.IsWKeepassUnlocked(accountId)) return;
        if (!_wkIdle.TryGetValue(accountId, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
            timer.Tick += (_, _) => WkLock(accountId);
            _wkIdle[accountId] = timer;
        }
        timer.Stop();
        timer.Start();
    }

    private void WkLock(string accountId)
    {
        if (_wkIdle.TryGetValue(accountId, out var timer)) timer.Stop();
        _wkDialog?.Hide();
        WkStopTotp();
        _store.LockWKeepass(accountId);
        if (ActiveTab is { InternalKind: "wkeepass" }) RefreshContentVisibility();
    }

    private void WkStopTotp()
    {
        WkStopTotpTimer();
        _wkTotpLabels.Clear();
    }

    private void WkEnsureTotpTimer()
    {
        if (_wkTotpTimer is null)
        {
            _wkTotpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _wkTotpTimer.Tick += (_, _) => WkRefreshTotpLabels();
        }
        _wkTotpTimer.Stop();
        _wkTotpTimer.Start();
    }

    private void WkStopTotpTimer()
    {
        _wkTotpTimer?.Stop();
        _wkTotpTimer = null;
    }

    private static string WkTotpCode(WKeepassEntry e, long now) =>
        TotpGenerator.GetCode(TotpGenerator.DecodeBase32(e.TotpSecret),
            e.TotpDigits, e.TotpPeriod, e.TotpHash, now);

    private static void WkRefreshTotpLabel(TextBlock label, WKeepassEntry entry, long now) =>
        label.Text = $"{WkTotpCode(entry, now)} • {TotpGenerator.SecondsRemaining(entry.TotpPeriod, now)}s";

    private void WkRefreshTotpLabels()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (label, entry) in _wkTotpLabels.Values)
        {
            try { WkRefreshTotpLabel(label, entry, now); }
            catch { label.Text = ""; }
        }
    }

    // ───────────── الحافظة ─────────────

    private void WkCopyAndUse(string accountId, WKeepassEntry e, string text)
    {
        WkCopy(text);
        _store.TouchWKeepassLastUsed(accountId, e.Id);
        WkTouch(accountId);
    }

    // خارج سجل الحافظة، وتُمسح بعد 30 ثانية إن لم تتغير.
    private void WkCopy(string text)
    {
        if (text.Length == 0) return;
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
        _wkClip?.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try { if (await Clipboard.GetContent().GetTextAsync() == text) Clipboard.Clear(); }
            catch (Exception) { } // الحافظة مشغولة أو لم تعد نصاً
        };
        _wkClip = timer;
        timer.Start();
    }

    // ───────────── الإضافة والتعديل والحذف ─────────────

    private async Task WkDeleteAsync(string accountId, WKeepassEntry e)
    {
        if (await WkDialog("Delete entry?", e.Title, "Delete").ShowAsync() != ContentDialogResult.Primary) return;
        _store.DeleteWKeepassEntry(accountId, e.Id);
        WkRefresh(accountId);
    }

    // ───────────── كلمة المرور الرئيسية ─────────────

    private async Task WkChangePasswordAsync(string accountId)
    {
        var oldPass = WkSecret("Current master password");
        var newPass = WkSecret("New master password (8+ characters)");
        var again = WkSecret("Confirm new password");
        var error = WkError();
        var form = WkForm(oldPass, newPass, again, error);
        form.PointerMoved += (_, _) => WkTouch(accountId);
        form.KeyDown += (_, _) => WkTouch(accountId);

        var dialog = WkDialog("Change master password", form, "Change password");
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                if (newPass.Text.Length < 8 || newPass.Text != again.Text)
                    throw new ArgumentException("New passwords must match and have 8+ characters.");
                _store.ChangeWKeepassPassword(accountId, oldPass.Text, newPass.Text);
            }
            catch (Exception ex) { error.Text = Localizer.T(ex.Message); args.Cancel = true; }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) WkRefresh(accountId);
    }

    // ───────────── التصدير والاستيراد ─────────────

    private async Task<StorageFile?> PickWKeepassSaveFileAsync()
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "wkeepass.wkeepass",
            };
            picker.FileTypeChoices.Add("Encrypted WKeepass file", new List<string> { ".wkeepass" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            return await picker.PickSaveFileAsync();
        }
        catch { return null; }
    }

    private async Task WkExportAsync(string accountId)
    {
        var pass = WkSecret("Export password (8+ characters)");
        var again = WkSecret("Confirm export password");
        var note = WkNote("The export file is encrypted with this password. If you lose it, the file cannot be recovered.");
        var dialog = WkDialog("Export encrypted", WkForm(pass, again, note), "Export");
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (pass.Text.Length < 8 || pass.Text != again.Text)
            {
                again.Error = "Export passwords must match and have 8+ characters.";
                args.Cancel = true;
            }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var file = await PickWKeepassSaveFileAsync();
        if (file is null) return;
        try
        {
            string envelope = _store.ExportWKeepassEntries(accountId, pass.Text);
            await FileIO.WriteTextAsync(file, envelope);
            WkTouch(accountId);
            await ShowMessageAsync("WKeepass", "Exported encrypted WKeepass file.");
        }
        catch (Exception ex) { await ShowMessageAsync("WKeepass", ex.Message); }
    }

    private async Task WkImportAsync(string accountId)
    {
        const string bad = "Wrong import password or damaged file.";
        var file = await PickOpenFileAsync(".wkeepass", "Encrypted WKeepass file");
        if (file is null) return;
        string envelope;
        try { envelope = await FileIO.ReadTextAsync(file); }
        catch { await ShowMessageAsync("WKeepass", bad); return; }

        var pass = WkSecret("Import password");
        var ask = WkDialog("Import encrypted", WkForm(pass), "Continue");
        if (await ask.ShowAsync() != ContentDialogResult.Primary) return;

        List<WKeepassEntry> entries;
        List<string> neverAsk;
        try { (entries, neverAsk) = _store.ReadWKeepassExport(envelope, pass.Text); }
        catch { await ShowMessageAsync("WKeepass", bad); return; }

        if (!_store.IsWKeepassUnlocked(accountId)) return; // ربما قُفلت أثناء الانتظار
        var existing = _store.ListWKeepassEntries(accountId);
        string HostOf(WKeepassEntry x) => AppStore.NormalizeHost(x.Host.Length > 0 ? x.Host : x.Url);
        int conflicts = entries.Count(en =>
        {
            string h = AppStore.NormalizeHost(en.Url.Length > 0 ? en.Url : en.Host);
            return h.Length > 0 && existing.Any(x => HostOf(x) == h
                && string.Equals(x.Username, en.Username, StringComparison.OrdinalIgnoreCase));
        });

        bool replace = true;
        if (conflicts > 0)
        {
            var msg = new TextBlock
            {
                Text = Localizer.F("{0} conflicting entries will be replaced or skipped.", conflicts),
                TextWrapping = TextWrapping.Wrap
            };
            var choice = WkDialog("Import encrypted", msg, "Replace conflicts");
            choice.SecondaryButtonText = Localizer.T("Skip conflicts");
            var res = await choice.ShowAsync();
            if (res == ContentDialogResult.None) return;
            replace = res == ContentDialogResult.Primary;
        }

        try
        {
            int imported = _store.ImportWKeepassEntries(accountId, entries, neverAsk, replace);
            WkRefresh(accountId);
            await ShowMessageAsync("WKeepass", Localizer.F("Imported {0} entries.", imported));
        }
        catch (Exception ex) { await ShowMessageAsync("WKeepass", ex.Message); }
    }

    // ───────────── جسر الالتقاط والتعبئة التلقائية ─────────────

    // يتأكد أن الخزنة مهيأة ومفتوحة. طلب واحد في كل مرة.
    private async Task<bool> WkEnsureUnlockedAsync(string accountId, FrameworkElement? anchor)
    {
        var state = _store.GetWKeepassState(accountId);
        if (state == WKeepassState.Unlocked) return true;
        if (state == WKeepassState.VaultClosed || _wkPromptOpen) return false;

        bool create = state == WKeepassState.NotInitialized;
        _wkPromptOpen = true;
        try
        {
            var first = WkSecret(create ? "Master password (8+ characters). It cannot be recovered." : "Master password");
            var again = WkSecret("Confirm password");
            var form = create ? WkForm(first, again) : WkForm(first);
            var dialog = WkDialog(create ? "Create master password" : "Unlock WKeepass",
                form, create ? "Create" : "Unlock", anchor?.XamlRoot);
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (create)
                {
                    if (first.Text.Length >= 8 && first.Text == again.Text) return;
                    again.Error = "Passwords must match and have 8+ characters.";
                }
                else
                {
                    if (_store.TryUnlockWKeepass(accountId, first.Text)) return;
                    first.Error = "Wrong password.";
                }
                args.Cancel = true;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
            if (create) _store.InitializeWKeepass(accountId, first.Text);
            WkTouch(accountId);
            return true;
        }
        catch { return false; }
        finally { _wkPromptOpen = false; }
    }
}
