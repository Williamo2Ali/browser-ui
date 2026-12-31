using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Current-account side panel (the pane of AccountSplitView in
// MainWindow.xaml, the outermost SplitView in Overlay mode, toggled by
// the account avatar button directly under the app icon in the sidebar).
// Header: avatar + name + email + provider + close (X). Body: one live
// WebView2 under the active account's profile showing the provider's
// mail (Gmail / Outlook / ...), created lazily like the Gemini panel's
// views and disposed on account switch / sign-out, nothing persisted.
// Footer: Sign out (back to the accounts page) and Switch account (the
// account switcher). The pane's inner edge is a drag resize grip.
public sealed partial class MainWindow
{
    private const double AccountPanelMinWidth = 320;
    // Widest the pane may be dragged/opened: 90% of the main window width.
    private const double AccountPanelMaxWindowFraction = 0.90;

    private bool _accountPanelOpen;
    private double _accountPanelWidth;
    private string? _accountPanelAccountId;
    private Grid? _accountPanelViewport;
    private Grid? _accountBodyHost;
    private ProgressRing? _accountLoadingRing;

    private WebView2? _accountPanelView;
    private bool _accountPanelViewCreated;
    private bool _accountPanelCreationInFlight;
    private bool _accountPanelNavigating;
    private string? _accountPanelViewAccountId;
    private string? _accountPanelMailUrl;

    /* ------------------------------------------------------------ provider */

    // Display label, bundled logo asset (Assets/ProviderIcons, null when
    // the provider has none), inbox/account URL and letter-badge text,
    // resolved from the free-text Provider and/or the email domain.
    private sealed record AccountProviderInfo(string Label, string? LogoAsset, string MailUrl, string BadgeText);

    private static AccountProviderInfo ResolveAccountProvider(Account account)
    {
        string provider = account.Provider?.Trim() ?? "";
        string norm = new string(provider.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        string email = account.Email?.Trim().ToLowerInvariant() ?? "";
        string domain = email.Contains('@') ? email[(email.IndexOf('@') + 1)..] : "";

        string LabelOr(string fallback) => provider.Length > 0 ? provider : fallback;

        if (norm.Contains("gmail") || domain is "gmail.com" or "googlemail.com")
            return new(LabelOr("Gmail"), "gmail.png", "https://mail.google.com/mail/u/0/#inbox", "G");
        if (norm.Contains("outlook") || norm.Contains("hotmail")
            || domain is "outlook.com" or "hotmail.com" or "live.com"
            || domain.StartsWith("outlook.") || domain.StartsWith("hotmail.") || domain.StartsWith("live."))
            return new(LabelOr("Outlook"), "outlook.png", "https://outlook.live.com/mail/0/", "O");
        if (norm.Contains("google") || domain is "google.com" or "googlemail.com" || domain.EndsWith(".google.com"))
            return new(LabelOr("Google"), "google.png", "https://mail.google.com/mail/u/0/#inbox", "G");
        if (norm.Contains("microsoft") || domain is "microsoft.com" or "msn.com" || domain.EndsWith(".microsoft.com"))
            return new(LabelOr("Microsoft"), "microsoft.png", "https://account.microsoft.com/", "M");
        if (norm.Contains("github") || domain is "github.com")
            return new(LabelOr("GitHub"), "github.png", "https://github.com/settings/profile", "G");
        if (norm.Contains("yahoo") || domain.StartsWith("yahoo."))
            return new(LabelOr("Yahoo"), null, "https://mail.yahoo.com/", "Y");
        if (norm.Contains("proton") || domain is "proton.me" or "protonmail.com" || domain.StartsWith("proton."))
            return new(LabelOr("Proton Mail"), null, "https://mail.proton.me/", "P");
        if (norm.Contains("icloud") || domain is "icloud.com" or "me.com" or "mac.com")
            return new(LabelOr("iCloud Mail"), null, "https://www.icloud.com/mail/", "i");

        string badgeText = "?";
        foreach (char ch in (provider.Length > 0 ? provider : domain))
        {
            if (char.IsLetterOrDigit(ch)) { badgeText = char.ToUpperInvariant(ch).ToString(); break; }
        }
        string url = domain.Length == 0
            ? "https://myaccount.google.com/"
            : domain.StartsWith("mail.") ? $"https://{domain}/" : $"https://mail.{domain}/";
        return new(provider, null, url, badgeText);
    }

    /* ------------------------------------------------------------ build */

    private void BuildAccountPanel()
    {
        _accountPanelViewport = new Grid { Background = Pal.Transparent };

        var grip = new ResizeGripPanel
        {
            Width = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        grip.Children.Add(new Border { Background = Pal.Transparent });
        grip.UseHorizontalResizeCursor();
        AutomationProperties.SetName(grip, "Resize account panel");
        ToolTipService.SetToolTip(grip, "Resize account panel");
        WireAccountPanelResize(grip);

        var root = new Grid();
        root.Children.Add(_accountPanelViewport);
        root.Children.Add(grip);
        AccountPanelHost.Child = root;

        AccountSplitView.PaneClosed += (_, _) =>
        {
            if (!_accountPanelOpen) return;
            _accountPanelOpen = false;
            _accountPanelAccountId = null;
            ClearAccountPanelViewport();
            ApplyAccountButtonVisual();
        };
        AccountSplitView.PaneClosing += (_, args) =>
        {
            if (!_accountPanelOpen) return;
            if (QueueSidebarToggleForCursor()) args.Cancel = true;
        };

        Localizer.Apply(root);
    }

    private void WireAccountPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = AccountSplitView.OpenPaneLength > 0
                ? AccountSplitView.OpenPaneLength
                : DefaultAccountPanelWidth();
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // RTL: the pane opens from the right, so dragging left widens it.
            SetAccountPanelWidth(startWidth + (Localizer.IsArabic ? startX - x : x - startX));
            e.Handled = true;
        };
        grip.PointerReleased += (_, e) =>
        {
            if (!resizing) return;
            resizing = false;
            try { grip.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
        };
        grip.PointerCanceled += (_, _) => resizing = false;
        grip.PointerCaptureLost += (_, _) => resizing = false;
    }

    /* ------------------------------------------------------------ width */

    // Default pane width by screen tier (DIP, so Windows scaling already
    // normalizes the physical size): the <1450 DIP tier is a 13" panel
    // (380), the wide tier is shared by 15.6" panels (440).
    private double DefaultAccountPanelWidth()
    {
        double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
        return winW >= 1450 ? 440 : 380;
    }

    private double ClampAccountPanelWidth(double width)
    {
        double windowW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
        double workspaceW = WorkspaceScreen.ActualWidth > 0 ? WorkspaceScreen.ActualWidth : Math.Max(0, windowW - 56);
        double max = Math.Min(windowW * AccountPanelMaxWindowFraction, workspaceW);
        max = Math.Max(AccountPanelMinWidth, max);
        return Math.Clamp(width, AccountPanelMinWidth, max);
    }

    private void SetAccountPanelWidth(double width)
    {
        _accountPanelWidth = ClampAccountPanelWidth(width);
        AccountSplitView.OpenPaneLength = _accountPanelWidth;
    }

    /* ------------------------------------------------------------ open / close */

    private void ToggleAccountPanel()
    {
        if (_accountPanelOpen) CloseAccountPanel();
        else OpenAccountPanel();
    }

    private void OpenAccountPanel()
    {
        if (ActiveAccount is null) return;
        // All panels share the start edge: show only one at a time.
        CloseBookmarksPanel();
        CloseAppsPanel();
        CloseSocialPanel();
        CloseAiPanel();
        CloseBackendPanel();
        CloseDeveloperPanel();
        CloseDesignPanel();
        CloseJobsPanel();
        if (_accountPanelOpen)
        {
            RefreshAccountPanelContent();
            return;
        }
        _accountPanelOpen = true;
        _accountPanelAccountId = ActiveAccount.Id;
        if (_accountPanelWidth <= 0) _accountPanelWidth = DefaultAccountPanelWidth();
        AccountSplitView.OpenPaneLength = ClampAccountPanelWidth(_accountPanelWidth);
        AccountSplitView.IsPaneOpen = true;
        ApplyAccountButtonVisual();
        RefreshAccountPanelContent();
    }

    private void CloseAccountPanel()
    {
        if (!_accountPanelOpen && !AccountSplitView.IsPaneOpen) return;
        // Clear the flag before closing the pane so the PaneClosed
        // handler above (external-close sync) stays a no-op here.
        _accountPanelOpen = false;
        _accountPanelAccountId = null;
        AccountSplitView.IsPaneOpen = false;
        ClearAccountPanelViewport();
        ApplyAccountButtonVisual();
    }

    private void ClearAccountPanelViewport()
    {
        // Detach the WebView2 (it stays alive for the next open of the
        // same account) and drop the built header/body/footer.
        try
        {
            if (_accountPanelView is not null) _accountBodyHost?.Children.Remove(_accountPanelView);
        }
        catch { }
        _accountBodyHost = null;
        _accountLoadingRing = null;
        try { _accountPanelViewport?.Children.Clear(); } catch { }
    }

    private void ApplyAccountButtonVisual()
    {
        if (SidebarAccountBtn is null) return;
        SidebarAccountBtn.Background = _accountPanelOpen ? Pal.SidebarSelected : Pal.Transparent;
        SidebarAccountBtn.Resources["ButtonBackgroundPointerOver"] = Pal.SidebarHover;
        SidebarAccountBtn.Resources["ButtonBackgroundPressed"] = Pal.SidebarSelected;
    }

    /* ------------------------------------------------------------ body */

    private void RefreshAccountPanelContent()
    {
        if (!_accountPanelOpen) return;
        var account = ActiveAccount;
        if (account is null) { CloseAccountPanel(); return; }
        if (_accountPanelViewport is null) return;
        _accountPanelAccountId = account.Id;
        ClearAccountPanelViewport();
        var body = BuildAccountPanelBody(account);
        _accountPanelViewport.Children.Add(body);
        AttachAccountPanelView();
        Localizer.Apply(body);

        var info = ResolveAccountProvider(account);
        if (_accountPanelViewCreated && _accountPanelViewAccountId == account.Id)
        {
            // Provider changed in the account form while the view lives:
            // navigate the same session to the new provider's mail.
            if (!string.Equals(_accountPanelMailUrl, info.MailUrl, StringComparison.OrdinalIgnoreCase))
            {
                _accountPanelMailUrl = info.MailUrl;
                _accountPanelNavigating = true;
                try { _accountPanelView?.CoreWebView2?.Navigate(info.MailUrl); } catch { }
            }
        }
        else
        {
            _ = EnsureAccountPanelViewAsync(account, info.MailUrl);
        }
        RefreshAccountPanelLoading();
    }

    private void RefreshAccountPanelTheme()
    {
        if (AccountPanelHost is null) return;
        AccountPanelHost.Background = Pal.Surface;
        AccountPanelHost.BorderBrush = Pal.LineSoft;
        RefreshSidebarAccountButton();
        ApplyAccountButtonVisual();
        if (_accountPanelOpen) RefreshAccountPanelContent();
    }

    private FrameworkElement BuildAccountPanelBody(Account account)
    {
        var info = ResolveAccountProvider(account);
        var root = new Grid { Background = Pal.Surface, FlowDirection = Localizer.ShellFlowDirection };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        /* Header: avatar (with provider badge), name, email + provider, close */
        var header = new Grid
        {
            ColumnSpacing = 10,
            Margin = new Thickness(12, 10, 12, 10),
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(BuildAccountAvatarWithBadge(account, 40, 18, Pal.Surface));

        var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        string name = !string.IsNullOrWhiteSpace(account.Name) ? account.Name : account.Email;
        texts.Children.Add(UiFactory.Text(name, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
        string meta = account.Email;
        if (!string.IsNullOrWhiteSpace(info.Label))
            meta = meta.Length > 0 ? $"{meta} · {info.Label}" : info.Label;
        texts.Children.Add(UiFactory.Text(meta, 11, Pal.Muted, trim: true));
        Grid.SetColumn(texts, 1);
        header.Children.Add(texts);

        var closeBtn = UiFactory.IconButton(Pal, MaterialIconKind.Close, "Close");
        closeBtn.VerticalAlignment = VerticalAlignment.Center;
        closeBtn.Click += (_, _) => CloseAccountPanel();
        Grid.SetColumn(closeBtn, 2);
        header.Children.Add(closeBtn);

        var headerBlock = new StackPanel();
        headerBlock.Children.Add(header);
        headerBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        Grid.SetRow(headerBlock, 0);
        root.Children.Add(headerBlock);

        /* Body: the provider-mail WebView2 host (+ loading ring behind it) */
        _accountBodyHost = new Grid { Background = Pal.Chrome };
        _accountLoadingRing = new ProgressRing
        {
            Width = 28,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsActive = false,
            Visibility = Visibility.Collapsed,
        };
        _accountBodyHost.Children.Add(_accountLoadingRing);
        Grid.SetRow(_accountBodyHost, 1);
        root.Children.Add(_accountBodyHost);

        /* Footer: sign out (to the accounts page) + switch account */
        var signOutBtn = UiFactory.PillButton(Pal, Localizer.T("Sign out"), primary: false, height: 36);
        AutomationProperties.SetName(signOutBtn, Localizer.T("Sign out"));
        ToolTipService.SetToolTip(signOutBtn, Localizer.T("Sign out"));
        signOutBtn.Click += (_, _) =>
        {
            CloseAccountPanel();
            ExitToAccountsSelection();
        };

        var switchBtn = UiFactory.PillButton(Pal, Localizer.T("Switch account"), primary: true, height: 36);
        AutomationProperties.SetName(switchBtn, Localizer.T("Switch account"));
        ToolTipService.SetToolTip(switchBtn, Localizer.T("Switch account"));
        switchBtn.Click += (_, _) =>
        {
            CloseAccountPanel();
            OpenSwitcher();
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(signOutBtn);
        buttons.Children.Add(switchBtn);

        var footerRow = new Grid { Margin = new Thickness(12, 10, 12, 12), ColumnSpacing = 8 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(buttons, 1);
        footerRow.Children.Add(buttons);

        var footer = new StackPanel();
        footer.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        footer.Children.Add(footerRow);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        return root;
    }

    /* ------------------------------------------------------------ avatar + provider badge */

    // Account avatar with the small provider badge on its bottom corner:
    // the official logo (white circle) for known providers, else the
    // provider initial on the account color.
    private Grid BuildAccountAvatarWithBadge(Account account, double avatarSize, double badgeSize, Brush ringBrush)
    {
        // Centered at its natural square size in every host (button
        // content presenter, header cell): never stretched to the slot.
        var grid = new Grid
        {
            Width = avatarSize,
            Height = avatarSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var avatar = UiFactory.Avatar(Pal, account, avatarSize);
        avatar.HorizontalAlignment = HorizontalAlignment.Center;
        avatar.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(avatar);
        var badge = BuildAccountProviderBadge(account, badgeSize, ringBrush);
        badge.HorizontalAlignment = HorizontalAlignment.Right;
        badge.VerticalAlignment = VerticalAlignment.Bottom;
        badge.Margin = new Thickness(0, 0, -1, -1);
        grid.Children.Add(badge);
        return grid;
    }

    private Border BuildAccountProviderBadge(Account account, double badgeSize, Brush ringBrush)
    {
        var info = ResolveAccountProvider(account);
        FrameworkElement content;
        SolidColorBrush background;
        if (!string.IsNullOrWhiteSpace(info.LogoAsset))
        {
            background = Pal.White;
            content = new Image
            {
                Source = new BitmapImage(new Uri($"ms-appx:///Assets/ProviderIcons/{info.LogoAsset}")),
                Width = badgeSize * 0.66,
                Height = badgeSize * 0.66,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            background = Pal.Brush(account.Color);
            var text = UiFactory.Text(info.BadgeText, badgeSize * 0.52, Pal.White, UiWeight.SemiBold);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            content = text;
        }
        var badge = new Border
        {
            Width = badgeSize,
            Height = badgeSize,
            CornerRadius = new CornerRadius(badgeSize / 2),
            Background = background,
            BorderBrush = ringBrush,
            BorderThickness = new Thickness(1.5),
            Child = content,
        };
        UiFactory.DisableHitTest(badge);
        return badge;
    }

    // Rebuilds the sidebar account button's content from the active
    // account (generic account tile when none is active). Called on
    // screen switches, theme changes and account-form saves.
    private void RefreshSidebarAccountButton()
    {
        if (SidebarAccountBtn is null) return;
        var account = ActiveAccount;
        if (account is null)
        {
            ToolTipService.SetToolTip(SidebarAccountBtn, Localizer.T("Current account"));
            AutomationProperties.SetName(SidebarAccountBtn, Localizer.T("Current account"));
            var icon = UiFactory.Icon(MaterialIconKind.Account, 18, Pal.StrongText);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            var tile = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Background = Pal.Hover,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = icon,
            };
            UiFactory.DisableHitTest(tile);
            SidebarAccountBtn.Content = tile;
        }
        else
        {
            string label = !string.IsNullOrWhiteSpace(account.Name) ? account.Name : account.Email;
            ToolTipService.SetToolTip(SidebarAccountBtn, label);
            AutomationProperties.SetName(SidebarAccountBtn, Localizer.F("Current account {0}", label));
            SidebarAccountBtn.Content = BuildAccountAvatarWithBadge(account, 32, 15, Pal.Header);
        }
        ApplyAccountButtonVisual();
    }

    /* ------------------------------------------------------------ WebView2 lifecycle */

    private void AttachAccountPanelView()
    {
        if (_accountBodyHost is null) return;
        try
        {
            for (int i = _accountBodyHost.Children.Count - 1; i >= 0; i--)
            {
                if (_accountBodyHost.Children[i] is WebView2) _accountBodyHost.Children.RemoveAt(i);
            }
        }
        catch { }
        if (_accountPanelView is not null && _accountPanelViewCreated
            && _accountPanelViewAccountId == ActiveAccount?.Id)
        {
            _accountPanelView.Visibility = Visibility.Visible;
            _accountBodyHost.Children.Add(_accountPanelView);
        }
    }

    private void RefreshAccountPanelLoading()
    {
        if (_accountLoadingRing is null) return;
        bool show = _accountPanelOpen
            && _accountPanelAccountId == ActiveAccount?.Id
            && (!_accountPanelViewCreated || _accountPanelNavigating);
        _accountLoadingRing.IsActive = show;
        _accountLoadingRing.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task EnsureAccountPanelViewAsync(Account account, string mailUrl)
    {
        if (_accountPanelView is not null && _accountPanelViewAccountId != account.Id)
            DisposeAccountPanelViewInternal();
        if (_accountPanelViewCreated)
        {
            AttachAccountPanelView();
            RefreshAccountPanelLoading();
            return;
        }
        if (_accountPanelCreationInFlight) return;
        _accountPanelCreationInFlight = true;
        _accountPanelMailUrl = mailUrl;
        WebView2? view = null;
        try
        {
            view = new WebView2 { Visibility = Visibility.Visible, FlowDirection = FlowDirection.LeftToRight };
            _accountPanelView = view;
            _accountPanelViewAccountId = account.Id;
            var env = await GetEnvironmentAsync();
            if (!ReferenceEquals(_accountPanelView, view) || _accountPanelViewAccountId != account.Id)
            {
                try { view.Close(); } catch { }
                return;
            }
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = account.WebViewProfileName;
            await view.EnsureCoreWebView2Async(env, options);
            if (!ReferenceEquals(_accountPanelView, view) || _accountPanelViewAccountId != account.Id)
            {
                try { view.Close(); } catch { }
                return;
            }
            var core = view.CoreWebView2!;
            try { core.Settings.IsReputationCheckingRequired = true; } catch { }
            await _store.ReconcileExtensionsOnceAsync(core, account.WebViewProfileName);
            await ApplyPreferredLanguagesAsync(core);
            await PasskeyGuard.AttachAsync(core);
            core.NavigationStarting += (_, e) =>
            {
                if (!ServiceCatalog.IsNavigableScheme(e.Uri)) e.Cancel = true;
            };
            view.NavigationCompleted += (_, _) =>
            {
                _accountPanelNavigating = false;
                RefreshAccountPanelLoading();
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (ActiveAccount is not null && ServiceCatalog.IsNavigableScheme(e.Uri))
                    CreateTab(ActiveAccount.Id, e.Uri);
            };
            _accountPanelViewCreated = true;
            _accountPanelNavigating = true;
            core.Navigate(mailUrl);
            if (_accountPanelOpen && ActiveAccount?.Id == account.Id)
            {
                AttachAccountPanelView();
                RefreshAccountPanelLoading();
            }
        }
        catch
        {
            try { view?.Close(); } catch { }
            if (ReferenceEquals(_accountPanelView, view))
            {
                _accountPanelView = null;
                _accountPanelViewAccountId = null;
            }
            _accountPanelViewCreated = false;
            _accountPanelNavigating = false;
            if (_accountPanelOpen && ActiveAccount?.Id == account.Id)
                _ = ShowMessageAsync("Current account", "Could not open your account mail.");
        }
        finally
        {
            _accountPanelCreationInFlight = false;
        }
    }

    private void DisposeAccountPanelViewInternal()
    {
        if (_accountPanelView is not null)
        {
            try { _accountBodyHost?.Children.Remove(_accountPanelView); } catch { }
            try { _accountPanelView.Close(); } catch { }
            _accountPanelView = null;
        }
        _accountPanelViewCreated = false;
        _accountPanelCreationInFlight = false;
        _accountPanelNavigating = false;
        _accountPanelViewAccountId = null;
        _accountPanelMailUrl = null;
    }

    // Session end for the panel view (account switch / sign-out / delete):
    // close the panel and dispose its WebView2 (sign-ins stay only in the
    // account's WebView2 profile folder, like every other view).
    private void DisposeAccountPanelView()
    {
        CloseAccountPanel();
        DisposeAccountPanelViewInternal();
    }
}
