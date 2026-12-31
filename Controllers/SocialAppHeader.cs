using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using YourNamespace.Controls;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Brand-colored unified header for app windows — social platforms
// ("social:<key>" entries from the Social media panel, see
// SocialPanel.cs) and installed apps alike (RegularAppHeaderSite).
// Every app window hides the native title bar and shows ONE header
// strip in its brand/service color (WhatsApp green, Facebook blue,
// the app's service tile color, ...) holding everything: the tile at
// the far left, then Back / Forward / Reload, the name/host, the
// icon-only "Open in tab", and the Windows caption buttons (send to
// tray / minimize / maximize / close). Dragging works through
// InputNonClientPointerSource caption
// regions over the header with the header buttons registered as
// passthrough, the same scheme the main window uses for its title bar.
public sealed partial class MainWindow
{
    private sealed class SocialAppHeaderParts
    {
        public required Grid Header { get; init; }
        public required Button Back { get; init; }
        public required Button Forward { get; init; }
        public required Button Reload { get; init; }
        public required TextBlock Title { get; init; }
        public required FontIcon MaxGlyphIcon { get; init; }
        // Gemini/ChatGPT header toggles (AppWindowAiPanel.cs): they
        // carry the provider PNGs and are appended LAST to
        // PassthroughButtons - WireSocialAppTitleBar addresses the
        // maximize button by list index (6), so nothing may be
        // inserted before it.
        public Button? GeminiButton { get; init; }
        public Button? ChatGptButton { get; init; }
        public required List<FrameworkElement> PassthroughButtons { get; init; }
        // Re-runs the icon tint (e.g. after the WebView2 favicon arrives
        // and is captured during this window's first session).
        public Func<Task>? RetintFromIconAsync { get; init; }
    }

    // The social platform behind an app entry ("social:<key>" ids from
    // the panel), or null for installed apps. Sites live in the general
    // database now; a window whose site was since removed (or launched
    // before the migration) falls back to the entry's own URL/name.
    private SocialSite? SocialAppSiteFor(AppEntry app)
    {
        if (!app.Id.StartsWith("social:", StringComparison.Ordinal)) return null;
        string key = app.Id["social:".Length..];
        var row = _store.Data.SocialSites.FirstOrDefault(s => s.Id == key);
        if (row is not null) return SocialSiteFromEntry(row);
        return string.IsNullOrWhiteSpace(app.Url) ? null : SocialSiteFromEntry(new SocialSiteEntry
        {
            Id = key,
            Label = app.Name,
            Url = app.Url,
            Color = "#5B3DF5",
            Icon = "Web",
        });
    }

    // Installed apps get the same unified header, tinted by their service
    // tile color and showing their own tile (captured favicon, else the
    // service glyph tile) at the far left.
    private SocialSite RegularAppHeaderSite(AppEntry app)
    {
        var meta = ServiceCatalog.Meta(app.Service);
        string label = string.IsNullOrWhiteSpace(app.Name) ? meta.Label : app.Name;
        string? fg = null;
        if (int.TryParse(meta.Color.TrimStart('#'), System.Globalization.NumberStyles.HexNumber, null, out int rgb))
        {
            double lum = (0.299 * ((rgb >> 16) & 0xFF) + 0.587 * ((rgb >> 8) & 0xFF) + 0.114 * (rgb & 0xFF)) / 255.0;
            if (lum > 0.85) fg = "#202124";
        }
        return new SocialSite(app.Id, label, app.Url, meta.Color, MaterialIconKind.Web, fg, null,
            UiFactory.ServiceTile(Pal, app, 28));
    }

    private static Microsoft.UI.Windowing.OverlappedPresenter? SocialWindowPresenter(Window win)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            return appWin.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        }
        catch { return null; }
    }

    // showOpenInTab=false builds the dedicated installed-app header (the
    // same engine, minus the button that would pull the site back into
    // a browser tab); transient panel/file windows keep the button.
    private SocialAppHeaderParts BuildSocialAppHeader(Window win, AppEntry app, SocialSite site, WebView2 view,
        bool showOpenInTab = true, bool showAiButtons = true,
        Action? onGeminiClick = null, Action? onChatGptClick = null)
    {
        string appName = string.IsNullOrWhiteSpace(app.Name) ? ServiceCatalog.HostOf(app.Url) : app.Name;
        // Short display name for the menu/dialog labels: installed
        // names are often full page titles ("Photopea | Online Photo
        // Editor") — keep just the part before the title separator.
        string shortAppName = appName.Split('|')[0].Trim();
        if (string.IsNullOrWhiteSpace(shortAppName)) shortAppName = appName;
        var brand = Pal.Brush(site.Color);
        // White content on brand colors; the rare light brand (Snapchat
        // yellow) carries dark content via IconForeground.
        bool lightFg = site.IconForeground is null;
        var fg = lightFg ? Pal.White : Pal.Brush(site.IconForeground!);
        var hoverFill = Pal.Brush(Windows.UI.Color.FromArgb(38, lightFg ? (byte)255 : (byte)0,
            lightFg ? (byte)255 : (byte)0, lightFg ? (byte)255 : (byte)0));
        var hoverStrong = Pal.Brush(Windows.UI.Color.FromArgb(64, lightFg ? (byte)255 : (byte)0,
            lightFg ? (byte)255 : (byte)0, lightFg ? (byte)255 : (byte)0));

        Button NavButton(MaterialIconKind glyph, string label, Action onClick)
        {
            var btn = new Button
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = Pal.Transparent,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
                Content = UiFactory.Icon(glyph, 16, fg),
            };
            btn.Resources["ButtonBackgroundPointerOver"] = hoverFill;
            btn.Resources["ButtonBackgroundPressed"] = hoverStrong;
            ToolTipService.SetToolTip(btn, label);
            AutomationProperties.SetName(btn, label);
            btn.Click += (_, _) => onClick();
            void Dim() => btn.Opacity = btn.IsEnabled ? 1 : 0.45;
            btn.IsEnabledChanged += (_, _) => Dim();
            Dim();
            return btn;
        }

        var backBtn = NavButton(Glyphs.Back, "Back",
            () => { if (view.CoreWebView2?.CanGoBack == true) view.CoreWebView2.GoBack(); });
        backBtn.IsEnabled = false;
        var fwdBtn = NavButton(Glyphs.Forward, "Forward",
            () => { if (view.CoreWebView2?.CanGoForward == true) view.CoreWebView2.GoForward(); });
        fwdBtn.IsEnabled = false;
        var reloadBtn = NavButton(Glyphs.Refresh, "Reload",
            () => view.CoreWebView2?.Reload());

        // Find-in-page bar (second header row under the brand strip):
        // toggled by the header search button or Ctrl+F instead of a
        // menu item/dialog. Searches as you type via window.find (the
        // WebView2 projection has no native find API). Its controls sit
        // on the neutral surface, so they keep their own ink/hover
        // colors regardless of the brand tint.
        var findBar = new Grid
        {
            Visibility = Visibility.Collapsed,
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 6, 8, 6),
            ColumnSpacing = 6,
        };
        findBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        findBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        findBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        findBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var findBox = new TextBox
        {
            PlaceholderText = Localizer.T("Find in page"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(findBox, Localizer.T("Find in page"));

        void ToggleFindBar(bool? show = null)
        {
            bool open = show ?? findBar.Visibility != Visibility.Visible;
            findBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open)
            {
                findBox.Focus(FocusState.Programmatic);
                findBox.SelectAll();
            }
        }

        Button FindButton(MaterialIconKind glyph, string label, Action onClick)
        {
            var btn = new Button
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = Pal.Transparent,
                Foreground = Pal.Ink,
                VerticalAlignment = VerticalAlignment.Center,
                Content = UiFactory.Icon(glyph, 16, Pal.Ink),
            };
            btn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
            btn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
            ToolTipService.SetToolTip(btn, label);
            AutomationProperties.SetName(btn, label);
            btn.Click += (_, _) => onClick();
            return btn;
        }

        var findPrevBtn = FindButton(MaterialIconKind.ChevronUp, Localizer.T("Find previous"),
            () => _ = RunAppFindAsync(findBox.Text, backwards: true));
        var findNextBtn = FindButton(MaterialIconKind.ChevronDown, Localizer.T("Find next"),
            () => _ = RunAppFindAsync(findBox.Text));
        var findCloseBtn = FindButton(MaterialIconKind.Close, Localizer.T("Close find"),
            () => ToggleFindBar(false));

        findBox.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(findBox.Text))
                _ = RunAppFindAsync(findBox.Text);
        };
        findBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) _ = RunAppFindAsync(findBox.Text);
            else if (e.Key == VirtualKey.Escape) ToggleFindBar(false);
        };

        Grid.SetColumn(findBox, 0);
        findBar.Children.Add(findBox);
        Grid.SetColumn(findPrevBtn, 1);
        findBar.Children.Add(findPrevBtn);
        Grid.SetColumn(findNextBtn, 2);
        findBar.Children.Add(findNextBtn);
        Grid.SetColumn(findCloseBtn, 3);
        findBar.Children.Add(findCloseBtn);

        // Header center: the owning account's name with its email as a
        // small line under it (no platform/profile picture at the far
        // left anymore — the account identity belongs in the middle).
        // Page titles no longer overwrite these texts (they still go
        // to the window title); on engine failure the big line carries
        // the error instead.
        var headerAccount = _store.AccountById(app.AccountId);
        var titleText = UiFactory.Text(
            string.IsNullOrWhiteSpace(headerAccount?.Name) ? appName : headerAccount!.Name,
            13, fg, UiWeight.SemiBold, trim: true);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleText.TextAlignment = TextAlignment.Center;
        var hostText = UiFactory.Text(
            !string.IsNullOrWhiteSpace(headerAccount?.Email) ? headerAccount.Email : ServiceCatalog.HostOf(app.Url),
            11, fg, trim: true);
        hostText.VerticalAlignment = VerticalAlignment.Center;
        hostText.TextAlignment = TextAlignment.Center;
        var texts = new StackPanel
        {
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        texts.Children.Add(titleText);
        texts.Children.Add(hostText);
        UiFactory.DisableHitTest(texts);

        // Icon-only "open in tab" (open-in-new glyph). Unlike the round
        // navigation buttons it is a square full-height caption-style
        // button (46x44, square corners), matching Minimize / Maximize /
        // Close at the right edge of the header.
        var openInTabBtn = NavButton(Glyphs.Open, "Open in tab", () =>
        {
            OpenAppEntryInTab(app);
            try { win.Close(); } catch { }
        });
        if (!showOpenInTab) openInTabBtn.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(openInTabBtn, $"Open {appName} in a browser tab");
        openInTabBtn.Width = 46;
        openInTabBtn.Height = 44;
        openInTabBtn.CornerRadius = new CornerRadius(0);
        openInTabBtn.VerticalAlignment = VerticalAlignment.Stretch;

        // Header search button: toggles the find bar under the header
        // (find in page lives here, not in the ⋮ menu).
        var searchBtn = NavButton(Glyphs.Search, Localizer.T("Find in page"),
            () => ToggleFindBar());

        // Gemini/ChatGPT toggles (same PNG glyphs and settings
        // visibility as the main navigation bar): they open the
        // window-local AI panels (Controllers/AppWindowAiPanel.cs),
        // so an app window keeps a live AI conversation about its
        // page instead of losing it. Hidden for private windows
        // (showAiButtons=false) - an incognito page's context must
        // never enter the signed-in AI profile.
        Button AiNavButton(string iconPath, string label, Action? onClick)
        {
            var btn = new Button
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = Pal.Transparent,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new Image
                {
                    Source = new BitmapImage(new Uri(iconPath)),
                    Width = 18,
                    Height = 18,
                    Stretch = Stretch.Uniform,
                    IsHitTestVisible = false,
                },
            };
            btn.Resources["ButtonBackgroundPointerOver"] = hoverFill;
            btn.Resources["ButtonBackgroundPressed"] = hoverStrong;
            ToolTipService.SetToolTip(btn, label);
            AutomationProperties.SetName(btn, label);
            btn.Click += (_, _) => onClick?.Invoke();
            return btn;
        }

        var geminiBtn = AiNavButton("ms-appx:///Assets/AiIcons/gemini.png",
            Localizer.T("Gemini chat"), onGeminiClick);
        if (!showAiButtons || !_store.Data.Settings.ShowGemini)
            geminiBtn.Visibility = Visibility.Collapsed;
        var chatGptBtn = AiNavButton("ms-appx:///Assets/AiIcons/chatgpt.png",
            Localizer.T("ChatGPT chat"), onChatGptClick);
        if (!showAiButtons || !_store.Data.Settings.ShowChatGpt)
            chatGptBtn.Visibility = Visibility.Collapsed;

        // "Send to tray": hides this window and shows its icon in the
        // Windows tray (same NotifyIconHelper pattern as the download
        // windows, DownloadModal.cs); clicking the tray icon restores it.
        NotifyIconHelper? trayIcon = null;

        // Tray-only resolution: the site's generated .ico first (the
        // tray surfaces are per-app), unlike the window/taskbar icon
        // which deliberately stays on the bundled brand/browser icon.
        string TrayIconPath() => ResolveTrayIconPath(app);

        void RestoreFromTray()
        {
            try
            {
                win.DispatcherQueue?.TryEnqueue(() =>
                {
                    try
                    {
                        trayIcon?.Hide();
                        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
                        var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                            Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
                        appWin.Show();
                        (appWin.Presenter as Microsoft.UI.Windowing.OverlappedPresenter)?.Restore();
                        FocusAppWindow(win);
                    }
                    catch { }
                });
            }
            catch { }
        }

        // Right-click menu for the tray icon: identity header (the
        // app's own icon + name), then window actions. Installed apps
        // (showOpenInTab == false) deliberately get no "Open in tab".
        List<TrayMenuItem> BuildTrayMenu()
        {
            var items = new List<TrayMenuItem>
            {
                new() { Text = appName, IconPath = TrayIconPath(), Enabled = false, IsHeader = true },
                new() { IsSeparator = true },
                new()
                {
                    Text = Localizer.T("Open app"), IconPath = TrayIconPath(),
                    Action = RestoreFromTray,
                },
                new()
                {
                    Text = Localizer.T("Reload"), IconPath = TrayIconPath(),
                    Action = () => win.DispatcherQueue?.TryEnqueue(() =>
                    {
                        try { view.CoreWebView2?.Reload(); } catch { }
                    }),
                },
            };
            if (showOpenInTab)
            {
                items.Add(new()
                {
                    Text = Localizer.T("Open in tab"), IconPath = TrayIconPath(),
                    Action = () => win.DispatcherQueue?.TryEnqueue(() =>
                    {
                        OpenAppEntryInTab(app);
                        try { win.Close(); } catch { }
                    }),
                });
            }
            items.Add(new() { IsSeparator = true });
            items.Add(new()
            {
                Text = Localizer.T("Close app"),
                Action = () => win.DispatcherQueue?.TryEnqueue(() =>
                {
                    try { win.Close(); } catch { }
                }),
            });
            return items;
        }

        void SendToTray()
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
                var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                    Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
                trayIcon ??= new NotifyIconHelper(hwnd,
                    string.IsNullOrWhiteSpace(win.Title) ? appName : win.Title,
                    TrayIconPath(), RestoreFromTray, BuildTrayMenu);
                trayIcon.Show();
                appWin.Hide();
            }
            catch { }
        }

        win.Closed += (_, _) =>
        {
            try { trayIcon?.Dispose(); } catch { }
            trayIcon = null;
        };

        // \uE896 = Download: a down arrow into a tray (not \uE8A7
        // OpenInNewWindow, an up-and-out arrow).
        var (trayBtn, _) = SocialCaptionButton("\uE896", fg, hoverFill, false, "Send to Tray",
            SendToTray, fontSize: 13);
        ToolTipService.SetToolTip(trayBtn, "Send to Tray");

        var (minBtn, _) = SocialCaptionButton("\uE921", fg, hoverFill, false, "Minimize",
            () => SocialWindowPresenter(win)?.Minimize());
        var (maxBtn, maxGlyph) = SocialCaptionButton("\uE922", fg, hoverFill, false, "Maximize",
            () =>
            {
                var p = SocialWindowPresenter(win);
                if (p is null) return;
                if (p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) p.Restore();
                else p.Maximize();
            });
        var (closeBtn, _) = SocialCaptionButton("\uE8BB", fg, hoverFill, true, "Close",
            () => { try { win.Close(); } catch { } });

        var header = new Grid
        {
            Height = 44,
            Padding = new Thickness(8, 0, 0, 0),
            ColumnSpacing = 4,
            Background = brand,
        };
        for (int i = 0; i < 14; i++)
            header.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = i == 4 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
            });
        // (No tile at the far left anymore: column 0 stays empty and
        // collapses; Back / Forward / Reload follow.)
        Grid.SetColumn(backBtn, 1);
        header.Children.Add(backBtn);
        Grid.SetColumn(fwdBtn, 2);
        header.Children.Add(fwdBtn);
        Grid.SetColumn(reloadBtn, 3);
        header.Children.Add(reloadBtn);
        Grid.SetColumn(texts, 4);
        header.Children.Add(texts);
        // Column 5 is the app-menu button added below; the caption
        // group shifts one column right to make room for it.
        Grid.SetColumn(searchBtn, 6);
        header.Children.Add(searchBtn);
        Grid.SetColumn(geminiBtn, 7);
        header.Children.Add(geminiBtn);
        Grid.SetColumn(chatGptBtn, 8);
        header.Children.Add(chatGptBtn);
        Grid.SetColumn(openInTabBtn, 9);
        header.Children.Add(openInTabBtn);
        Grid.SetColumn(trayBtn, 10);
        header.Children.Add(trayBtn);
        Grid.SetColumn(minBtn, 11);
        header.Children.Add(minBtn);
        Grid.SetColumn(maxBtn, 12);
        header.Children.Add(maxBtn);
        Grid.SetColumn(closeBtn, 13);
        header.Children.Add(closeBtn);

        // Chrome-style app menu (⋮) for app windows: app info, copy
        // link, zoom, print, and uninstall (installed apps only).
        // Zoom/print reuse the main window's script fallbacks
        // (WorkspaceController) because this WebView2 projection
        // exposes no native APIs for them. Cast has no WebView2
        // equivalent and is intentionally absent. Find in page lives
        // in the header search box, not in this menu.
        double appZoom = 1.0;
        TextBlock? zoomLabel = null; // menu zoom % text, set when the menu is built

        async Task RunAppScriptAsync(string script)
        {
            try
            {
                var core = view.CoreWebView2;
                if (core is not null) await core.ExecuteScriptAsync(script);
            }
            catch { }
        }

        async Task ApplyAppZoomAsync(double zoom)
        {
            appZoom = Math.Clamp(Math.Round(zoom, 2), 0.5, 2.0);
            if (zoomLabel is not null)
                zoomLabel.Text = $"{(int)Math.Round(appZoom * 100)}%";
            var arg = appZoom.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            await RunAppScriptAsync(appZoom == 1.0
                ? "document.documentElement.style.zoom = '';"
                : $"document.documentElement.style.zoom = '{arg}';");
        }

        double StepAppZoom(double delta) =>
            Math.Clamp(Math.Round(appZoom + delta, 2), 0.5, 2.0);

        Task PrintAppAsync() => RunAppScriptAsync("window.print();");

        // Find in page for the header find bar: window.find(text,
        // caseSensitive, backwards, wrapAround, wholeWord). Repeating
        // the same text advances to the next match.
        async Task RunAppFindAsync(string text, bool backwards = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var arg = System.Text.Json.JsonSerializer.Serialize(text);
            await RunAppScriptAsync(
                $"window.find({arg}, false, {(backwards ? "true" : "false")}, true, false);");
        }

        async Task ShowAppInfoAsync()
        {
            try
            {
                if (header.XamlRoot is null) return;
                var info = new StackPanel { Spacing = 6 };
                info.Children.Add(UiFactory.Text(appName, 14, Pal.Ink, UiWeight.SemiBold));
                info.Children.Add(UiFactory.Text(ServiceCatalog.HostOf(app.Url), 13, Pal.Muted));
                info.Children.Add(UiFactory.Text(
                    view.CoreWebView2?.Source ?? app.Url, 12, Pal.Muted, trim: true));
                info.Children.Add(UiFactory.Text(
                    ServiceCatalog.Meta(app.Service).Label, 12, Pal.Muted));
                var dialog = new ContentDialog
                {
                    Title = Localizer.T("App info"),
                    Content = info,
                    CloseButtonText = Localizer.T("Close"),
                    XamlRoot = header.XamlRoot,
                    // Force the dialog template (background/close button)
                    // onto the CURRENT palette: built at window creation
                    // this window may still carry the theme it opened
                    // with, while the content texts below already use the
                    // live Pal - mixing the two made the labels vanish on
                    // the wrong-theme dialog background.
                    RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
                    Background = Pal.Surface,
                    BorderBrush = Pal.LineSoft,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        async Task UninstallFromAppMenuAsync()
        {
            try
            {
                var choice = await ConfirmUninstallAsync(app, header.XamlRoot);
                ApplyUninstallChoice(app, choice);
            }
            catch { }
        }

        // ---- window-local overlay (the autofill commands) ----
        // A standalone window has no main-window OverlayHost, so the
        // autofill cards host themselves over this window's root (the
        // header's topmost ancestor): dim backdrop + centered card,
        // the same shape as the main window's overlay. The root's
        // RequestedTheme is pinned to the live palette so the card's
        // themed controls match its Pal-built texts.
        Grid? localOverlay = null;
        // Account-info panel state (OpenAppProfileOverlay below): the
        // same pin/auto-hide + dragged width as the app-window chat
        // panels (AppWindowAiPanel). Starts pinned so copy-then-paste
        // into the page beside it works from the first open.
        bool appProfilePinned = true;
        double appProfileWidth = 380;

        FrameworkElement? WindowRoot()
        {
            FrameworkElement? scope = header;
            while (scope?.Parent is FrameworkElement parent) scope = parent;
            return scope;
        }

        void CloseLocalOverlay()
        {
            if (localOverlay?.Parent is Panel hostPanel)
            {
                try { hostPanel.Children.Remove(localOverlay); } catch { }
            }
            localOverlay = null;
        }

        void OpenLocalOverlay(UIElement content, double preferredWidth = 448)
        {
            CloseLocalOverlay();
            var root = WindowRoot();
            if (root is null) return;
            double avail = root.ActualWidth > 0 ? root.ActualWidth - 48 : preferredWidth;
            double width = Math.Min(preferredWidth, Math.Max(280, avail));
            var host = new Grid
            {
                RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
            };
            Grid.SetRow(host, 0);
            Grid.SetRowSpan(host, 2);
            var backdrop = new Border
            {
                Background = Pal.Brush(Windows.UI.Color.FromArgb(0x59, 0, 0, 0)),
            };
            backdrop.Tapped += (_, _) => CloseLocalOverlay();
            host.Children.Add(backdrop);
            var card = OverlayCard(content, width);
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.VerticalAlignment = VerticalAlignment.Top;
            card.Margin = new Thickness(24, 40, 24, 24);
            host.Children.Add(card);
            if (root is Panel panel)
            {
                panel.Children.Add(host);
                localOverlay = host;
                Localizer.Apply(host);
            }
        }

        // Message dialog on THIS window (the main window's
        // ShowMessageAsync is bound to its own XamlRoot).
        async Task ShowLocalMessageAsync(string title, string message)
        {
            try
            {
                if (header.XamlRoot is null) return;
                var dialog = new ContentDialog
                {
                    Title = Localizer.T(title),
                    Content = new TextBlock { Text = Localizer.T(message), TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = Localizer.T("OK"),
                    XamlRoot = header.XamlRoot,
                    RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
                    Background = Pal.Surface,
                    BorderBrush = Pal.LineSoft,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        async Task AutofillAppWindowProfileAsync()
        {
            if (headerAccount is null) return;
            var core = view.CoreWebView2;
            if (core is null) return;
            try
            {
                int filled = await RunProfileAutofillAsync(core, headerAccount);
                await ShowLocalMessageAsync("Autofill profile", filled > 0
                    ? Localizer.F("Filled {0} field(s) from your profile.", filled)
                    : "No fields on this page matched your saved profile. Fill the Application profile fields when editing this account, then try again.");
            }
            catch
            {
                await ShowLocalMessageAsync("Autofill profile", "Autofill could not run on this page.");
            }
        }

        void OpenAppProfileOverlay()
        {
            if (headerAccount is null) return;
            if (WindowRoot() is not Panel root) return;
            CloseLocalOverlay();
            double rootHeight = root.ActualHeight;
            double scrollHeight = rootHeight > 0
                ? Math.Max(200, rootHeight * 0.85 - 210)
                : 350;

            // End-edge panel over the view row only (under the brand
            // header), exactly like the app-window chat panels
            // (AppWindowAiPanel.Attach): a transparent backdrop exists
            // only while unpinned, where the first outside click closes
            // the panel; pinned, it is collapsed and the page beside
            // the panel stays fully clickable for paste. The pin toggle
            // in the panel header rebuilds this panel with the new state.
            bool rtl = Localizer.IsArabic;
            double rootW = root.ActualWidth;
            double maxW = rootW > 0 ? Math.Max(300, rootW - 160) : double.PositiveInfinity;
            appProfileWidth = Math.Clamp(appProfileWidth, 300, maxW);

            var overlay = new Grid
            {
                RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
            };
            Grid.SetRow(overlay, 1);
            var backdrop = new Border
            {
                Background = Pal.Transparent,
                Visibility = appProfilePinned ? Visibility.Collapsed : Visibility.Visible,
            };
            backdrop.Tapped += (_, _) => CloseLocalOverlay();
            overlay.Children.Add(backdrop);

            var panelHost = new Border
            {
                Background = Pal.Surface,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1, 0, 1, 0),
                HorizontalAlignment = rtl ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch,
                Width = appProfileWidth,
            };
            overlay.Children.Add(panelHost);

            // Physically LTR root (grip always on the pane's inner
            // edge: column 0 in LTR, column 1 in Arabic); the body
            // inside flows with the shell language.
            var panelRoot = new Grid { Background = Pal.Transparent, FlowDirection = FlowDirection.LeftToRight };
            panelRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            panelRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var bodyHost = new Grid();
            Grid.SetColumn(bodyHost, rtl ? 0 : 1);
            panelRoot.Children.Add(bodyHost);
            var grip = new ResizeGripPanel
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            grip.Children.Add(new Border { Background = Pal.Transparent });
            grip.UseHorizontalResizeCursor();
            AutomationProperties.SetName(grip, "Resize account info panel");
            ToolTipService.SetToolTip(grip, "Resize account info panel");
            Grid.SetColumn(grip, rtl ? 1 : 0);
            panelRoot.Children.Add(grip);
            panelHost.Child = panelRoot;

            bool resizing = false;
            double startX = 0;
            double startW = 0;
            grip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                grip.CapturePointer(e.Pointer);
                startX = e.GetCurrentPoint(overlay).Position.X;
                startW = panelHost.Width > 0 ? panelHost.Width : appProfileWidth;
                resizing = true;
                e.Handled = true;
            };
            grip.PointerMoved += (_, e) =>
            {
                if (!resizing) return;
                double x = e.GetCurrentPoint(overlay).Position.X;
                // LTR: pane on the right, dragging left widens it.
                // RTL: pane on the left, dragging right widens it.
                double dragW = rtl ? startW + (x - startX) : startW + (startX - x);
                double dragMax = overlay.ActualWidth > 0
                    ? Math.Max(300, overlay.ActualWidth - 160)
                    : double.PositiveInfinity;
                appProfileWidth = Math.Clamp(dragW, 300, dragMax);
                panelHost.Width = appProfileWidth;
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

            var content = BuildProfileInfoContent(headerAccount, CloseLocalOverlay,
                () => { CloseLocalOverlay(); _ = AutofillAppWindowProfileAsync(); },
                scrollHeight,
                () => { appProfilePinned = !appProfilePinned; OpenAppProfileOverlay(); },
                appProfilePinned);
            bodyHost.Children.Add(content);

            root.Children.Add(overlay);
            localOverlay = overlay;
            Localizer.Apply(overlay);
        }

        string CurrentPageHost()
        {
            try
            {
                var source = view.CoreWebView2?.Source ?? "";
                return string.IsNullOrWhiteSpace(source) ? "" : new Uri(source).Host;
            }
            catch { return ""; }
        }

        void OpenAppPasswordsOverlay()
        {
            if (headerAccount is null) return;
            string host = CurrentPageHost();
            var content = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
            content.Children.Add(OverlayHeader("Passwords and autofill", host, CloseLocalOverlay));
            if (host.Length == 0)
            {
                var note = UiFactory.Text(Localizer.T("Autofill could not run on this page."), 13, Pal.Muted);
                note.TextWrapping = TextWrapping.Wrap;
                content.Children.Add(note);
                OpenLocalOverlay(content);
                return;
            }

            string accountId = headerAccount.Id;
            var state = _store.GetWKeepassState(accountId);
            if (state is WKeepassState.Locked or WKeepassState.NotInitialized)
            {
                var unlockBtn = UiFactory.PillButton(Pal, "Unlock WKeepass", true, 36);
                AutomationProperties.SetName(unlockBtn, Localizer.T("Unlock WKeepass"));
                unlockBtn.Click += (_, _) => _ = UnlockAndRefreshPasswordsAsync();
                content.Children.Add(unlockBtn);
            }

            var suggestions = _store.ListWKeepassSuggestions(accountId, host);
            var listPanel = new StackPanel { Spacing = 8 };
            if (suggestions.Count == 0)
            {
                var note = UiFactory.Text(Localizer.T("No saved passwords for this site."), 13, Pal.Muted);
                note.TextWrapping = TextWrapping.Wrap;
                listPanel.Children.Add(note);
            }
            foreach (var suggestion in suggestions)
            {
                var row = new Grid { ColumnSpacing = 8, MinHeight = 40 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var title = UiFactory.Text(suggestion.Title, 13, Pal.Ink, UiWeight.Normal, trim: true);
                title.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(title, 0);
                row.Children.Add(title);
                var fillBtn = UiFactory.PillButton(Pal, "Fill", true, 32);
                AutomationProperties.SetName(fillBtn, Localizer.T("Fill"));
                fillBtn.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(fillBtn, 1);
                row.Children.Add(fillBtn);
                var entryId = suggestion.Id;
                fillBtn.Click += (_, _) => _ = FillPasswordAsync(entryId);
                if (suggestion.HasTotp)
                {
                    var copyBtn = UiFactory.IconButton(Pal, Glyphs.Copy, "Copy", 36, 16);
                    copyBtn.VerticalAlignment = VerticalAlignment.Center;
                    copyBtn.Click += (_, _) => _ = CopyTotpFromOverlayAsync(entryId, copyBtn);
                    Grid.SetColumn(copyBtn, 2);
                    row.Children.Add(copyBtn);
                }
                listPanel.Children.Add(row);
            }
            double rootHeight = WindowRoot()?.ActualHeight ?? 0;
            content.Children.Add(new ScrollViewer
            {
                Content = listPanel,
                MaxHeight = rootHeight > 0 ? Math.Max(160, rootHeight * 0.6) : 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
            OpenLocalOverlay(content);
        }

        async Task UnlockAndRefreshPasswordsAsync()
        {
            if (headerAccount is null) return;
            if (await WkEnsureUnlockedAsync(headerAccount.Id, view))
                OpenAppPasswordsOverlay();
        }

        async Task FillPasswordAsync(string entryId)
        {
            if (headerAccount is null) return;
            var core = view.CoreWebView2;
            string host = CurrentPageHost();
            if (core is null || host.Length == 0) return;
            CloseLocalOverlay();
            await WkFillRequestAsync(headerAccount.Id, core, host, entryId, view);
        }

        async Task CopyTotpFromOverlayAsync(string entryId, Button copyBtn)
        {
            if (headerAccount is null) return;
            string host = CurrentPageHost();
            if (host.Length == 0) return;
            await WkCopyTotpRequestAsync(headerAccount.Id, host, entryId, view);
            FlashCopiedButton(copyBtn);
        }

        // Chrome PWA-style app settings dialog (the ⋮ menu's Settings
        // item): app header with Uninstall, sign-in autostart (real
        // HKCU Run entry), open-as-window + supported-links prefs
        // (vault columns, installed apps only), notifications, the
        // site permissions (the same Settings.Permissions store the
        // tab/app permission handlers already read), and a shortcut
        // to the full Settings page. Permission changes reload the
        // page when the dialog closes so they take effect at once.
        async Task ShowAppSettingsAsync()
        {
            try
            {
                if (header.XamlRoot is null) return;
                var vaultApp = _store.Data.Apps.FirstOrDefault(a => a.Id == app.Id);
                string profile = headerAccount?.WebViewProfileName ?? "";
                string origin = app.Url;
                try { origin = new Uri(app.Url).GetLeftPart(UriPartial.Authority); } catch { }
                string[] permissionKinds = { "Geolocation", "Camera", "Microphone", "Notifications" };

                bool PermIsOn(string kind) =>
                    _store.Data.Settings.Permissions.TryGetValue($"{profile}|{origin}|{kind}", out var v) && v == "allow";
                void SetPerm(string kind, bool on)
                {
                    if (profile.Length == 0) return;
                    _store.Data.Settings.Permissions[$"{profile}|{origin}|{kind}"] = on ? "allow" : "deny";
                    _store.Save();
                }
                var initialPerms = permissionKinds.ToDictionary(k => k, PermIsOn);
                bool initialOpenAsWindow = vaultApp?.OpenAsWindow ?? true;

                // --- Start app when you sign in (HKCU Run, --app launch)
                const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
                string AutoValueName()
                {
                    var safe = new string(app.Id.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
                    return "BrowserUI_" + safe;
                }
                bool AutoExeOk()
                {
                    var exe = Environment.ProcessPath ?? "";
                    return exe.Length > 0 && System.IO.File.Exists(exe)
                        && System.IO.Path.GetFileName(exe).Equals("BrowserUI.exe", StringComparison.OrdinalIgnoreCase);
                }
                bool AutoIsOn()
                {
                    try
                    {
                        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKeyPath);
                        return k?.GetValue(AutoValueName()) is string s && s.Length > 0;
                    }
                    catch { return false; }
                }
                bool AutoSet(bool on)
                {
                    try
                    {
                        if (on)
                        {
                            if (!AutoExeOk()) return false;
                            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(runKeyPath);
                            k.SetValue(AutoValueName(), $"\"{Environment.ProcessPath}\" --app=\"{app.Id}\"");
                        }
                        else
                        {
                            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKeyPath, true);
                            k?.DeleteValue(AutoValueName(), false);
                        }
                        return true;
                    }
                    catch { return false; }
                }

                ContentDialog? settingsDialog = null;
                var uninstallRequested = false;
                var moreSettingsRequested = false;

                FrameworkElement SettingsTile()
                {
                    if (!string.IsNullOrEmpty(app.FaviconBase64))
                        return UiFactory.ServiceTile(Pal, app, 32);
                    return CatalogBrandTile(site.Key + ".png", 32, 22)
                        ?? SocialBrandTile(site.Key, 32, 22)
                        ?? UiFactory.ServiceTile(Pal, app, 32);
                }

                ToggleSwitch MakeToggle(bool initial, string label, Action<bool> onChanged)
                {
                    var sw = new ToggleSwitch
                    {
                        IsOn = initial,
                        MinWidth = 0,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(8, 0, 0, 0),
                    };
                    AutomationProperties.SetName(sw, label);
                    sw.Toggled += (_, _) => onChanged(sw.IsOn);
                    return sw;
                }

                Border Sep(double left = 0) => new Border
                {
                    Height = 1,
                    Margin = new Thickness(left, 0, 0, 0),
                    Background = Pal.Divider,
                };

                Grid ToggleRow(string label, ToggleSwitch sw)
                {
                    var row = new Grid { MinHeight = 48 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var text = UiFactory.Text(label, 13, Pal.Ink);
                    text.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(text, 0);
                    row.Children.Add(text);
                    Grid.SetColumn(sw, 1);
                    row.Children.Add(sw);
                    return row;
                }

                Grid PermissionRow(MaterialIconKind glyph, string label, string kind)
                {
                    var row = new Grid
                    {
                        MinHeight = 48,
                        Margin = new Thickness(28, 0, 0, 0),
                        ColumnSpacing = 12,
                    };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var icon = UiFactory.Icon(glyph, 18, Pal.Ink);
                    icon.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(icon, 0);
                    row.Children.Add(icon);
                    var text = UiFactory.Text(label, 13, Pal.Ink);
                    text.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(text, 1);
                    row.Children.Add(text);
                    var sw = MakeToggle(PermIsOn(kind), label, on => SetPerm(kind, on));
                    if (profile.Length == 0) sw.IsEnabled = false;
                    Grid.SetColumn(sw, 2);
                    row.Children.Add(sw);
                    return row;
                }

                // ContentDialog caps itself at ContentDialogMaxWidth
                // (548 by default, under the 720 this two-column layout
                // needs) and clipped the right column. Size the dialog
                // to the host window instead: full width when it fits,
                // one stacked (scrollable) column when it does not.
                double rootWidth = header.XamlRoot?.Size.Width ?? 0;
                double dialogMaxWidth = 800;
                if (rootWidth > 0)
                    dialogMaxWidth = Math.Clamp(rootWidth - 32, 360, 800);
                // Dialog padding (24+24) + the content border's 20px
                // right padding + room for the vertical scrollbar.
                double contentWidth = Math.Max(300, dialogMaxWidth - 80);
                bool singleColumn = contentWidth < 680;

                var leftStack = new StackPanel();
                var rightStack = new StackPanel();
                var body = new Grid
                {
                    ColumnSpacing = singleColumn ? 0 : 36,
                    RowSpacing = singleColumn ? 12 : 0,
                };
                if (singleColumn)
                {
                    body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetRow(rightStack, 1);
                }
                else
                {
                    body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    Grid.SetColumn(rightStack, 1);
                }
                Grid.SetColumn(leftStack, 0);
                body.Children.Add(leftStack);
                body.Children.Add(rightStack);
                var stack = new StackPanel { Width = contentWidth, Spacing = 12 };

                // Header: app tile + name, Uninstall (installed only).
                var headRow = new Grid { Margin = new Thickness(0, 0, 0, 6), ColumnSpacing = 12 };
                headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var headTile = SettingsTile();
                headTile.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(headTile, 0);
                headRow.Children.Add(headTile);
                var headName = UiFactory.Text(shortAppName, 15, Pal.Ink, UiWeight.SemiBold, trim: true);
                headName.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(headName, 1);
                headRow.Children.Add(headName);
                if (vaultApp is not null)
                {
                    var uninstallBtn = new Button
                    {
                        Content = Localizer.T("Uninstall"),
                        CornerRadius = new CornerRadius(16),
                        Padding = new Thickness(16, 5, 16, 5),
                        Background = Pal.Transparent,
                        BorderBrush = Pal.Brush("#4A90D9"),
                        BorderThickness = new Thickness(1),
                        Foreground = Pal.Ink,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    uninstallBtn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
                    uninstallBtn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
                    AutomationProperties.SetName(uninstallBtn, Localizer.T("Uninstall"));
                    uninstallBtn.Click += (_, _) => { uninstallRequested = true; settingsDialog?.Hide(); };
                    Grid.SetColumn(uninstallBtn, 2);
                    headRow.Children.Add(uninstallBtn);
                }
                stack.Children.Add(headRow);
                stack.Children.Add(body);

                if (vaultApp is not null && AutoExeOk())
                {
                    ToggleSwitch? autoSw = null;
                    autoSw = MakeToggle(AutoIsOn(), Localizer.T("Start app when you sign in"),
                        on => { if (!AutoSet(on) && autoSw is not null) autoSw.IsOn = !on; });
                    leftStack.Children.Add(ToggleRow(Localizer.T("Start app when you sign in"), autoSw));
                    leftStack.Children.Add(Sep());
                }

                if (vaultApp is not null)
                {
                    var windowSw = MakeToggle(initialOpenAsWindow, Localizer.T("Open as window"),
                        on => { vaultApp.OpenAsWindow = on; _store.Save(); });
                    leftStack.Children.Add(ToggleRow(Localizer.T("Open as window"), windowSw));
                    leftStack.Children.Add(Sep());
                }

                var notifSw = MakeToggle(PermIsOn("Notifications"), Localizer.T("Notifications"),
                    on => SetPerm("Notifications", on));
                if (profile.Length == 0) notifSw.IsEnabled = false;
                leftStack.Children.Add(ToggleRow(Localizer.T("Notifications"), notifSw));
                leftStack.Children.Add(Sep());

                var permsHeader = UiFactory.Text(Localizer.T("Permissions"), 13, Pal.Ink, UiWeight.SemiBold);
                permsHeader.Margin = new Thickness(0, 14, 0, 2);
                rightStack.Children.Add(permsHeader);

                rightStack.Children.Add(PermissionRow(MaterialIconKind.MapMarker, Localizer.T("Location"), "Geolocation"));
                rightStack.Children.Add(Sep(58));
                rightStack.Children.Add(PermissionRow(MaterialIconKind.VideoOutline, Localizer.T("Camera"), "Camera"));
                rightStack.Children.Add(Sep(58));
                rightStack.Children.Add(PermissionRow(MaterialIconKind.Microphone, Localizer.T("Microphone"), "Microphone"));
                rightStack.Children.Add(Sep());

                var moreRow = new Grid { MinHeight = 48, Background = Pal.Transparent };
                moreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                moreRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var moreText = UiFactory.Text(Localizer.T("More settings and permissions"), 13, Pal.Ink);
                moreText.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(moreText, 0);
                moreRow.Children.Add(moreText);
                var moreIcon = UiFactory.Icon(Glyphs.Open, 16, Pal.Muted);
                moreIcon.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(moreIcon, 1);
                moreRow.Children.Add(moreIcon);
                AutomationProperties.SetName(moreRow, Localizer.T("More settings and permissions"));
                moreRow.PointerEntered += (_, _) => moreRow.Background = Pal.Hover;
                moreRow.PointerExited += (_, _) => moreRow.Background = Pal.Transparent;
                moreRow.PointerPressed += (_, _) => { moreSettingsRequested = true; settingsDialog?.Hide(); };
                rightStack.Children.Add(moreRow);

                if (vaultApp is not null)
                {
                    rightStack.Children.Add(Sep());
                    var openingHeader = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13,
                        Foreground = Pal.Ink,
                        Margin = new Thickness(0, 14, 0, 6),
                    };
                    openingHeader.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                    {
                        Text = Localizer.T("Opening") + " ",
                    });
                    // WinUI's Run has no Underline property; a Hyperlink
                    // inline renders underlined accent text by default.
                    var linkInline = new Microsoft.UI.Xaml.Documents.Hyperlink
                    {
                        Foreground = Pal.Accent,
                    };
                    linkInline.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
                    {
                        Text = Localizer.T("supported links"),
                    });
                    openingHeader.Inlines.Add(linkInline);
                    rightStack.Children.Add(openingHeader);

                    var inAppRadio = new RadioButton
                    {
                        Content = Localizer.F("Open in {0}", shortAppName),
                        IsChecked = vaultApp.OpenLinksInApp,
                        Margin = new Thickness(28, 0, 0, 4),
                        FontSize = 13,
                    };
                    inAppRadio.Checked += (_, _) =>
                    {
                        if (!vaultApp.OpenLinksInApp) { vaultApp.OpenLinksInApp = true; _store.Save(); }
                    };
                    rightStack.Children.Add(inAppRadio);
                    var inBrowserRadio = new RadioButton
                    {
                        Content = Localizer.T("Open in Browser UI"),
                        IsChecked = !vaultApp.OpenLinksInApp,
                        Margin = new Thickness(28, 0, 0, 0),
                        FontSize = 13,
                    };
                    inBrowserRadio.Checked += (_, _) =>
                    {
                        if (vaultApp.OpenLinksInApp) { vaultApp.OpenLinksInApp = false; _store.Save(); }
                    };
                    rightStack.Children.Add(inBrowserRadio);
                }

                settingsDialog = new ContentDialog
                {
                    Content = new ScrollViewer
                    {
                        Content = new Border
                        {
                            Padding = new Thickness(0, 0, 20, 0),
                            Child = stack,
                        },
                        MaxHeight = 540,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    },
                    CloseButtonText = Localizer.T("Close"),
                    XamlRoot = header.XamlRoot,
                    // Same live-palette pin as the App info dialog above:
                    // the toggles/radios/close button follow this theme,
                    // the labels follow Pal - they must agree (see the
                    // light theme showing dark text on a dark dialog).
                    RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
                    Background = Pal.Surface,
                    BorderBrush = Pal.LineSoft,
                };
                // Lift the template's 548px cap for this dialog only
                // (see the width calculation above) so the full content
                // width is actually shown instead of being clipped.
                settingsDialog.Resources["ContentDialogMaxWidth"] = dialogMaxWidth;
                await settingsDialog.ShowAsync();

                if (uninstallRequested)
                {
                    _ = UninstallFromAppMenuAsync();
                    return;
                }
                if (moreSettingsRequested)
                {
                    try { ShowMainWindow(runStartupScreen: true); OpenInternalPage("settings"); } catch { }
                    return;
                }
                if (vaultApp is not null && initialOpenAsWindow && !vaultApp.OpenAsWindow)
                {
                    OpenAppEntryInTab(app);
                    try { win.Close(); } catch { }
                    return;
                }
                if (permissionKinds.Any(k => PermIsOn(k) != initialPerms[k]))
                {
                    try { view.CoreWebView2?.Reload(); } catch { }
                }
            }
            catch { }
        }

        void CopyAppLink()
        {
            try
            {
                var url = view.CoreWebView2?.Source ?? app.Url;
                if (string.IsNullOrWhiteSpace(url)) return;
                var pkg = new DataPackage();
                pkg.SetText(url);
                Clipboard.SetContent(pkg);
            }
            catch { }
        }

        // Chrome-style app menu (⋮), like Chrome's PWA window menu:
        // an App info row (host at the right), then grouped cards —
        // links (copy link / open in tab), the zoom stepper row with
        // fullscreen, and print with its shortcut hint — and finally
        // uninstall (installed apps only). Find in page is not a menu
        // item anymore: it lives in the header search box above, and
        // the old Find-and-edit commands (undo/cut/...) are gone.
        // Zoom/print reuse the main window's script fallbacks
        // (WorkspaceController) because this WebView2 projection
        // exposes no native APIs for them. Cast has no WebView2
        // equivalent and is intentionally absent. A custom Flyout (not
        // MenuFlyout) so the zoom − / % / + buttons stay clickable
        // without dismissing the menu and Material icons can be used.
        var appFlyout = new Flyout();
        void CloseMenu()
        {
            try { appFlyout.Hide(); } catch { }
        }

        var menuCardBrush = Pal.Dark ? Pal.Toolbar : Pal.Omnibox;
        Border MenuCard(out StackPanel stack)
        {
            stack = new StackPanel();
            return new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = menuCardBrush,
                Padding = new Thickness(4),
                Child = stack,
            };
        }

        Grid MenuRow(MaterialIconKind glyph, string label, string? hint, Action onClick,
            Brush? labelFg = null, Brush? iconFg = null)
        {
            var row = new Grid
            {
                MinHeight = 42,
                Padding = new Thickness(12, 0, 12, 0),
                ColumnSpacing = 12,
                Background = Pal.Transparent,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = UiFactory.Icon(glyph, 18, iconFg ?? Pal.Ink);
            icon.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);
            var text = UiFactory.Text(label, 13, labelFg ?? Pal.Ink, UiWeight.Normal, trim: true);
            text.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            if (!string.IsNullOrEmpty(hint))
            {
                var hintText = UiFactory.Text(hint, 12, Pal.Muted, UiWeight.Normal, trim: true);
                hintText.VerticalAlignment = VerticalAlignment.Center;
                hintText.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(hintText, 2);
                row.Children.Add(hintText);
            }
            AutomationProperties.SetName(row, label);
            row.PointerEntered += (_, _) => row.Background = Pal.Hover;
            row.PointerExited += (_, _) => row.Background = Pal.Transparent;
            row.PointerPressed += (_, _) => onClick();
            return row;
        }

        var menuContent = new StackPanel
        {
            Width = 320,
            Padding = new Thickness(10),
            Spacing = 10,
        };

        var appInfoHost = ServiceCatalog.HostOf(app.Url);
        var appInfoRow = MenuRow(MaterialIconKind.Information, Localizer.T("App info"),
            appInfoHost, () => { CloseMenu(); _ = ShowAppInfoAsync(); });
        AutomationProperties.SetName(appInfoRow, $"{Localizer.T("App info")}, {appInfoHost}");
        menuContent.Children.Add(appInfoRow);

        var settingsRow = MenuRow(Glyphs.Settings, Localizer.T("Settings"), null,
            () => { CloseMenu(); _ = ShowAppSettingsAsync(); });
        menuContent.Children.Add(settingsRow);

        // Autofill commands (the same two as the main window's ⋮ menu):
        // profile fill and WKeepass passwords, both as overlays in THIS
        // window (there are no tabs/main overlay here). Hidden with the
        // AI buttons in a private window: a private page must not pull
        // in the signed-in account's profile or vault either.
        if (showAiButtons && headerAccount is not null)
        {
            var autofillCard = MenuCard(out var autofillStack);
            autofillStack.Children.Add(MenuRow(MaterialIconKind.CardAccountDetails,
                Localizer.T("Autofill profile"), null,
                () => { CloseMenu(); OpenAppProfileOverlay(); }));
            autofillStack.Children.Add(MenuRow(MaterialIconKind.Key,
                Localizer.T("Passwords and autofill"), null,
                () => { CloseMenu(); OpenAppPasswordsOverlay(); }));
            menuContent.Children.Add(autofillCard);
        }

        var linksCard = MenuCard(out var linksStack);
        linksStack.Children.Add(MenuRow(MaterialIconKind.Link, Localizer.T("Copy link"), null,
            () => { CopyAppLink(); CloseMenu(); }));
        if (showOpenInTab)
        {
            linksStack.Children.Add(MenuRow(Glyphs.Open, Localizer.T("Open in tab"), null,
                () =>
                {
                    OpenAppEntryInTab(app);
                    try { win.Close(); } catch { }
                }));
        }
        menuContent.Children.Add(linksCard);

        // Zoom stepper row (Chrome style): icon + label, then −, the
        // percentage (click resets to 100%), +, a divider, and the
        // fullscreen (maximize/restore) button. The flyout stays open
        // while zooming so the percentage can be watched live.
        var zoomCard = MenuCard(out var zoomStack);
        var zoomRow = new Grid
        {
            MinHeight = 44,
            Padding = new Thickness(12, 0, 8, 0),
            ColumnSpacing = 8,
        };
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        zoomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var zoomIcon = UiFactory.Icon(Glyphs.Search, 18, Pal.Ink);
        zoomIcon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(zoomIcon, 0);
        zoomRow.Children.Add(zoomIcon);
        var zoomText = UiFactory.Text(Localizer.T("Zoom"), 13, Pal.Ink);
        zoomText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(zoomText, 1);
        zoomRow.Children.Add(zoomText);
        AutomationProperties.SetName(zoomRow, Localizer.T("Zoom"));

        Button ZoomButton(MaterialIconKind glyph, string label, Action onClick)
        {
            var btn = new Button
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = Pal.Hover,
                Foreground = Pal.Ink,
                VerticalAlignment = VerticalAlignment.Center,
                Content = UiFactory.Icon(glyph, 16, Pal.Ink),
            };
            btn.Resources["ButtonBackgroundPointerOver"] = Pal.HoverStrong;
            btn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
            ToolTipService.SetToolTip(btn, label);
            AutomationProperties.SetName(btn, label);
            btn.Click += (_, _) => onClick();
            return btn;
        }

        var zoomOutBtn = ZoomButton(MaterialIconKind.Minus, Localizer.T("Zoom out"),
            () => _ = ApplyAppZoomAsync(StepAppZoom(-0.1)));
        Grid.SetColumn(zoomOutBtn, 2);
        zoomRow.Children.Add(zoomOutBtn);

        zoomLabel = UiFactory.Text("100%", 13, Pal.Ink);
        zoomLabel.Width = 46;
        zoomLabel.TextAlignment = TextAlignment.Center;
        zoomLabel.VerticalAlignment = VerticalAlignment.Center;
        var zoomResetBtn = new Button
        {
            MinWidth = 52,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 0, 4, 0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            Foreground = Pal.Ink,
            VerticalAlignment = VerticalAlignment.Center,
            Content = zoomLabel,
        };
        zoomResetBtn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
        zoomResetBtn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
        ToolTipService.SetToolTip(zoomResetBtn, Localizer.T("Reset zoom"));
        AutomationProperties.SetName(zoomResetBtn, Localizer.T("Reset zoom"));
        zoomResetBtn.Click += (_, _) => _ = ApplyAppZoomAsync(1.0);
        Grid.SetColumn(zoomResetBtn, 3);
        zoomRow.Children.Add(zoomResetBtn);

        var zoomInBtn = ZoomButton(MaterialIconKind.Plus, Localizer.T("Zoom in"),
            () => _ = ApplyAppZoomAsync(StepAppZoom(0.1)));
        Grid.SetColumn(zoomInBtn, 4);
        zoomRow.Children.Add(zoomInBtn);

        var zoomDivider = new Border
        {
            Width = 1,
            Margin = new Thickness(2, 10, 2, 10),
            Background = Pal.LineSoft,
        };
        Grid.SetColumn(zoomDivider, 5);
        zoomRow.Children.Add(zoomDivider);

        var zoomFullBtn = ZoomButton(Glyphs.FullScreen, Localizer.T("Maximize"),
            () =>
            {
                CloseMenu();
                var p = SocialWindowPresenter(win);
                if (p is null) return;
                if (p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) p.Restore();
                else p.Maximize();
            });
        Grid.SetColumn(zoomFullBtn, 6);
        zoomRow.Children.Add(zoomFullBtn);
        zoomStack.Children.Add(zoomRow);
        menuContent.Children.Add(zoomCard);

        var printCard = MenuCard(out var printStack);
        printStack.Children.Add(MenuRow(Glyphs.Print, Localizer.T("Print"), "Ctrl+P",
            () => { _ = PrintAppAsync(); CloseMenu(); }));
        menuContent.Children.Add(printCard);

        if (!showOpenInTab)
        {
            var danger = Pal.Brush("#B3261E");
            menuContent.Children.Add(MenuRow(MaterialIconKind.Delete,
                Localizer.F("Uninstall {0}", shortAppName), null,
                () => { CloseMenu(); _ = UninstallFromAppMenuAsync(); },
                labelFg: danger, iconFg: danger));
        }

        appFlyout.Content = menuContent;

        var menuBtn = NavButton(MaterialIconKind.DotsVertical,
            Localizer.T("App menu"), () => { });
        menuBtn.Flyout = appFlyout;
        Grid.SetColumn(menuBtn, 5);
        header.Children.Add(menuBtn);

        // Print/find/zoom shortcuts (as in the main window), wired on
        // the window root
        // (the header's parent) so they fire while the page has focus,
        // like the main window's XAML accelerators.
        var appAcceleratorsWired = false;
        header.Loaded += (_, _) =>
        {
            if (appAcceleratorsWired) return;
            // Topmost ancestor (the window root): the brand strip now
            // sits inside headerHost (above the find bar), so walking
            // up keeps the shortcuts firing while the page has focus.
            FrameworkElement? scope = header;
            while (scope?.Parent is FrameworkElement parent) scope = parent;
            if (scope is null) return;
            appAcceleratorsWired = true;
            void AddAppKey(VirtualKey key, Action action)
            {
                var accelerator = new KeyboardAccelerator
                {
                    Modifiers = VirtualKeyModifiers.Control,
                    Key = key,
                };
                accelerator.Invoked += (_, args) =>
                {
                    args.Handled = true;
                    action();
                };
                scope.KeyboardAccelerators.Add(accelerator);
            }
            AddAppKey(VirtualKey.P, () => _ = PrintAppAsync());
            AddAppKey(VirtualKey.F, () => ToggleFindBar());
            // VK_OEM_PLUS / VK_OEM_MINUS have no VirtualKey names.
            AddAppKey((VirtualKey)0xBB, () => _ = ApplyAppZoomAsync(StepAppZoom(0.1)));
            AddAppKey(VirtualKey.Add, () => _ = ApplyAppZoomAsync(StepAppZoom(0.1)));
            AddAppKey((VirtualKey)0xBD, () => _ = ApplyAppZoomAsync(StepAppZoom(-0.1)));
            AddAppKey(VirtualKey.Subtract, () => _ = ApplyAppZoomAsync(StepAppZoom(-0.1)));
            AddAppKey(VirtualKey.NumberPad0, () => _ = ApplyAppZoomAsync(1.0));
        };

        header.DoubleTapped += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            var p = SocialWindowPresenter(win);
            if (p is null) return;
            if (p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) p.Restore();
            else p.Maximize();
        };

        // Header tint from the site icon's dominant color (like
        // Chrome's app windows); any failure keeps the service/brand
        // color built above as the fallback.
        _ = ApplyIconTintAsync();

        async Task ApplyIconTintAsync()
        {
            try
            {
                byte[]? source = null;
                if (!string.IsNullOrWhiteSpace(app.FaviconBase64))
                {
                    try { source = Convert.FromBase64String(app.FaviconBase64); } catch { }
                }
                if (source is null)
                {
                    var iconPath = ResolveAppIconPath(app);
                    var browserPath = System.IO.Path.Combine(
                        AppContext.BaseDirectory, "Assets", "browser.ico");
                    if (!string.Equals(
                            System.IO.Path.GetFullPath(iconPath),
                            System.IO.Path.GetFullPath(browserPath),
                            StringComparison.OrdinalIgnoreCase)
                        && System.IO.File.Exists(iconPath))
                        source = System.IO.File.ReadAllBytes(iconPath);
                }
                if (source is null || source.Length == 0) return;

                var hex = await AppShortcut.ExtractDominantColorHexAsync(source);
                if (string.IsNullOrWhiteSpace(hex)) return;
                if (string.Equals(hex, site.Color, StringComparison.OrdinalIgnoreCase)) return;

                if (!int.TryParse(hex.TrimStart('#'),
                        System.Globalization.NumberStyles.HexNumber, null, out int rgb)) return;
                int tr = (rgb >> 16) & 0xFF, tg = (rgb >> 8) & 0xFF, tb = rgb & 0xFF;
                double lum = (0.299 * tr + 0.587 * tg + 0.114 * tb) / 255.0;
                bool darkFg = lum > 0.85;
                var newFg = darkFg ? Pal.Brush("#202124") : Pal.White;
                var newHoverFill = Pal.Brush(Windows.UI.Color.FromArgb(38,
                    darkFg ? (byte)0 : (byte)255, darkFg ? (byte)0 : (byte)255,
                    darkFg ? (byte)0 : (byte)255));
                var newHoverStrong = Pal.Brush(Windows.UI.Color.FromArgb(64,
                    darkFg ? (byte)0 : (byte)255, darkFg ? (byte)0 : (byte)255,
                    darkFg ? (byte)0 : (byte)255));

                header.Background = Pal.Brush(hex);
                titleText.Foreground = newFg;
                hostText.Foreground = newFg;
                foreach (var btn in new[] { backBtn, fwdBtn, reloadBtn, openInTabBtn, menuBtn, searchBtn })
                {
                    btn.Resources["ButtonBackgroundPointerOver"] = newHoverFill;
                    btn.Resources["ButtonBackgroundPressed"] = newHoverStrong;
                    if (btn.Content is MaterialIcon matIcon) matIcon.Foreground = newFg;
                }
                foreach (var btn in new[] { trayBtn, minBtn, maxBtn, closeBtn })
                {
                    btn.Resources["ButtonBackgroundPointerOver"] = newHoverFill;
                    btn.Resources["ButtonBackgroundPressed"] = newHoverStrong;
                    if (btn.Content is FontIcon glyph) glyph.Foreground = newFg;
                }
            }
            catch { }
        }

        // The returned header wraps the brand strip (row 0) and the
        // find bar (row 1, collapsed until toggled): the caption drag
        // region follows the host height, and the find controls are
        // registered passthrough so they keep receiving input.
        var headerHost = new Grid();
        headerHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        headerHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(header, 0);
        headerHost.Children.Add(header);
        Grid.SetRow(findBar, 1);
        headerHost.Children.Add(findBar);

        return new SocialAppHeaderParts
        {
            Header = headerHost,
            Back = backBtn,
            Forward = fwdBtn,
            Reload = reloadBtn,
            Title = titleText,
            MaxGlyphIcon = maxGlyph,
            GeminiButton = geminiBtn,
            ChatGptButton = chatGptBtn,
            // AI buttons LAST: index 6 (maxBtn) is addressed directly
            // by WireSocialAppTitleBar.SyncMaxGlyph.
            PassthroughButtons = new List<FrameworkElement>
                { backBtn, fwdBtn, reloadBtn, openInTabBtn, trayBtn, minBtn, maxBtn, closeBtn, menuBtn,
                  searchBtn, findPrevBtn, findNextBtn, findCloseBtn, findBox, geminiBtn, chatGptBtn },
            RetintFromIconAsync = () => ApplyIconTintAsync(),
        };
    }

    // One Windows caption button (send to tray / minimize / maximize /
    // close) drawn in a Segoe MDL2 glyph over the brand header. Hover
    // fills with a translucent tint; close hovers Windows-red with a
    // white glyph.
    private (Button Btn, FontIcon GlyphIcon) SocialCaptionButton(string glyph, Brush fg,
        Brush hoverFill, bool isClose, string name, Action onClick, double fontSize = 10)
    {
        var glyphIcon = new FontIcon
        {
            Glyph = glyph,
            FontSize = fontSize,
            Foreground = fg,
            IsHitTestVisible = false,
        };
        var btn = new Button
        {
            Width = 46,
            Height = 44,
            // Square corners: the close button must fill the window corner
            // completely (the window frame clips the outer round corner),
            // with no brand color leaking through rounded button corners.
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Pal.Transparent,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = glyphIcon,
        };
        btn.Resources["ButtonBackgroundPointerOver"] = isClose ? Pal.Brush("#E7000F") : hoverFill;
        btn.Resources["ButtonBackgroundPressed"] = isClose ? Pal.Brush("#E7000F") : hoverFill;
        if (isClose)
        {
            btn.PointerEntered += (_, _) => glyphIcon.Foreground = Pal.White;
            btn.PointerExited += (_, _) => glyphIcon.Foreground = fg;
        }
        AutomationProperties.SetName(btn, name);
        btn.Click += (_, _) => onClick();
        return (btn, glyphIcon);
    }

    // Hide the native title bar of a social app window and register the
    // header as the drag (caption) region with its buttons as passthrough,
    // mirroring MainWindow.UpdateTitleBarRegions. Also keeps the maximize
    // glyph in sync with the presenter state.
    private void WireSocialAppTitleBar(Window win, Grid root, SocialAppHeaderParts parts)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            appWin.TitleBar.ExtendsContentIntoTitleBar = true;
            appWin.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
            var presenter = appWin.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
            presenter?.SetBorderAndTitleBar(true, false);
            // App windows are normal windows: LaunchAppAsWindow focuses
            // each one once on open (Activate) so it comes to the front,
            // but it is never always-on-top afterwards.

            void SyncMaxGlyph()
            {
                if (presenter is null) return;
                parts.MaxGlyphIcon.Glyph =
                    presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized
                        ? "\uE923" : "\uE922";
                AutomationProperties.SetName(parts.PassthroughButtons[6],
                    presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized
                        ? "Restore" : "Maximize");
            }

            var input = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(appWin.Id);

            void UpdateRegions()
            {
                try
                {
                    var scale = root.XamlRoot?.RasterizationScale ?? 1d;
                    double headerDip = parts.Header.ActualHeight > 0 ? parts.Header.ActualHeight : 44;
                    int widthPx = Math.Max(appWin.Size.Width, 0);
                    int headerPx = (int)Math.Round(headerDip * scale);
                    input.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption,
                        new[] { new Windows.Graphics.RectInt32(0, 0, widthPx, headerPx) });

                    var passthrough = new List<Windows.Graphics.RectInt32>();
                    foreach (var btn in parts.PassthroughButtons)
                    {
                        if (btn.ActualWidth <= 0 || btn.ActualHeight <= 0) continue;
                        try
                        {
                            var bounds = btn.TransformToVisual(root)
                                .TransformBounds(new Windows.Foundation.Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
                            int x = Math.Clamp((int)Math.Round(bounds.X * scale), 0, widthPx);
                            int y = Math.Clamp((int)Math.Round(bounds.Y * scale), 0, headerPx);
                            int w = Math.Clamp((int)Math.Round(bounds.Width * scale), 0, Math.Max(0, widthPx - x));
                            int h = Math.Clamp((int)Math.Round(bounds.Height * scale), 0, Math.Max(0, headerPx - y));
                            if (w > 0 && h > 0)
                                passthrough.Add(new Windows.Graphics.RectInt32(x, y, w, h));
                        }
                        catch { /* element not yet in the visual tree */ }
                    }
                    input.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, passthrough.ToArray());
                }
                catch { }
            }

            SyncMaxGlyph();
            appWin.Changed += (_, _) => { SyncMaxGlyph(); UpdateRegions(); };
            parts.Header.SizeChanged += (_, _) => UpdateRegions();
            root.DispatcherQueue?.TryEnqueue(UpdateRegions);
        }
        catch { }
    }
}
