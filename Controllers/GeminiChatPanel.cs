using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Per-tab Gemini chat panel (the end-edge overlay in MainWindow.xaml,
// toggled by the Gemini button in the navigation bar, next to the
// Language/Menu buttons). Overlay only - there is no docking mode.
// The pin toggle switches auto-hide: unpinned, a transparent backdrop
// behind the panel closes it on the first outside click; pinned, the
// backdrop is gone, the page stays fully clickable beside the panel,
// and only the toggle/X close it. Width is dragged on the inner-edge
// grip like the other side panels.
//
// Each browser tab gets its own live Gemini WebView2 (created lazily
// under the account's WebView2 profile, so one Google sign-in serves
// every tab) plus its own page-context snapshot. There is no general
// chat: the conversation is always about the tab's current page, and
// internal app pages (app://...) never send any context at all.
// Opening the panel (or switching to its tab) attaches the tab's
// current page context automatically,
// once per page version; the Attach buttons re-attach/refresh it on
// demand (Services/PageContextExtractor). It is delivered into that
// tab's Gemini conversation as a message; when the
// Gemini editor cannot be filled (its DOM changes often) the same
// message is copied to the clipboard instead. Everything here is
// session state of the active account: views are disposed on tab
// close and on account switch, nothing is persisted.
public sealed partial class MainWindow
{
    private const string GeminiUrl = "https://gemini.google.com/app";
    private const double GeminiPanelMinWidth = 300;

    private bool _geminiPanelOpen;
    private bool _geminiPinned;
    private double _geminiPanelWidth = 380;

    private sealed class GeminiTabChat
    {
        public required string Key { get; init; }
        public WebView2? View { get; set; }
        public bool ViewCreated { get; set; }
        public PageContextExtractor.Result? Context { get; set; }
        public int ContextNavigationVersion { get; set; } = -1;
        // NavigationVersion for which the context was actually
        // delivered into the Gemini conversation (filled or sent);
        // the auto-attach on panel open/tab switch sends once per
        // version and only retries while this trails the page.
        public int ContextDeliveredNavigationVersion { get; set; } = -1;
        public bool ContextSendInFlight { get; set; }
    }

    private readonly Dictionary<string, GeminiTabChat> _geminiChats = new();
    private string? _geminiActiveKey;

    private Grid? _geminiRootGrid;
    private Grid? _geminiBodyHost;
    private Grid? _geminiViewHost;
    private Grid? _geminiSkeletonHost;
    private Storyboard? _geminiSkeletonStoryboard;
    private TextBlock? _geminiSourceText;
    private MaterialIcon? _geminiAttachIcon;
    private Button? _geminiAttachButton;
    private Button? _geminiScreenshotButton;
    private bool _geminiScreenshotInFlight;
    private MaterialIcon? _geminiPinIcon;
    private Button? _geminiPinButton;

    /* ------------------------------------------------------------ build */

    private void BuildGeminiPanel()
    {
        // The root grid stays physically LTR so the grip column is
        // always on the pane's inner edge (LayoutGeminiRoot); the body
        // inside flows with the shell language instead.
        var root = new Grid { Background = Pal.Transparent, FlowDirection = FlowDirection.LeftToRight };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _geminiRootGrid = root;

        var grip = new ResizeGripPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        grip.Children.Add(new Border { Background = Pal.Transparent });
        grip.UseHorizontalResizeCursor();
        AutomationProperties.SetName(grip, "Resize Gemini panel");
        ToolTipService.SetToolTip(grip, "Resize Gemini panel");
        WireGeminiPanelResize(grip);
        Grid.SetColumn(grip, 0);
        root.Children.Add(grip);

        _geminiBodyHost = new Grid();
        Grid.SetColumn(_geminiBodyHost, 1);
        root.Children.Add(_geminiBodyHost);
        LayoutGeminiRoot();

        // Auto-hide backdrop: visible only while unpinned, where the
        // first outside click lands on it and closes the panel.
        // Pinned, it is collapsed and clicks fall through to the page.
        GeminiBackdrop.Tapped += (_, _) => CloseGeminiPanel();

        ApplyGeminiAutoHide();
        GeminiPanelHost.Child = root;
        Localizer.Apply(root);
    }

    // Grip on the pane's inner edge: column 0 in LTR (pane on the
    // right), column 1 in Arabic (pane mirrored to the left).
    private void LayoutGeminiRoot()
    {
        if (_geminiRootGrid is null) return;
        bool rtl = Localizer.IsArabic;
        foreach (var child in _geminiRootGrid.Children)
        {
            if (child is not FrameworkElement fe) continue;
            Grid.SetColumn(fe, child == _geminiBodyHost ? (rtl ? 0 : 1) : (rtl ? 1 : 0));
        }
    }

    private void WireGeminiPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = GeminiPanelHost.Width > 0
                ? GeminiPanelHost.Width : _geminiPanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // LTR: pane on the right, dragging left widens it.
            // RTL: pane on the left, dragging right widens it.
            SetGeminiPanelWidth(Localizer.IsArabic
                ? startWidth + (x - startX)
                : startWidth + (startX - x));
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

    private double ClampGeminiPanelWidth(double width)
    {
        // No fixed maximum: the width is the user's to drag. The only
        // bound is the physical window itself (a sliver of page stays
        // reachable so the grip can never be dragged off-screen).
        double max = double.PositiveInfinity;
        if (WorkspaceScreen.ActualWidth > 0)
            max = Math.Max(GeminiPanelMinWidth, WorkspaceScreen.ActualWidth - 160);
        return Math.Clamp(width, GeminiPanelMinWidth, max);
    }

    private void SetGeminiPanelWidth(double width)
    {
        _geminiPanelWidth = ClampGeminiPanelWidth(width);
        GeminiPanelHost.Width = _geminiPanelWidth;
    }

    /* ------------------------------------------------------------ open / close / mode */

    private void ToggleGeminiPanel()
    {
        if (_geminiPanelOpen) CloseGeminiPanel();
        else OpenGeminiPanel();
    }

    private void OpenGeminiPanel()
    {
        if (ActiveAccount is null) return;
        CloseChatGptPanel();
        CloseProfilePanel();
        CloseChromeMenu();
        CloseTranslatePopover();
        HideSuggestions();
        _geminiPanelOpen = true;
        _geminiActiveKey = GeminiKeyForActiveTab();
        ApplyGeminiAutoHide();
        SetGeminiPanelWidth(_geminiPanelWidth);
        GeminiOverlayHost.Visibility = Visibility.Visible;
        NavBar.IsGeminiOpen = true;
        RefreshGeminiPanelContent();
        _ = EnsureAndShowGeminiAsync(_geminiActiveKey);
    }

    private void CloseGeminiPanel()
    {
        if (!_geminiPanelOpen && GeminiOverlayHost.Visibility != Visibility.Visible) return;
        _geminiPanelOpen = false;
        GeminiOverlayHost.Visibility = Visibility.Collapsed;
        NavBar.IsGeminiOpen = false;
        DetachActiveGeminiView();
    }

    // The single auto-hide switch: unpinned shows the transparent
    // backdrop (first outside click closes), pinned collapses it so
    // clicks reach the page and nothing hides the panel.
    private void ApplyGeminiAutoHide()
    {
        GeminiBackdrop.Visibility = _geminiPinned ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetGeminiPinned(bool pinned)
    {
        _geminiPinned = pinned;
        ApplyGeminiAutoHide();
        RefreshGeminiPanelHeader();
    }

    /* ------------------------------------------------------------ body */

    private void RefreshGeminiPanelContent()
    {
        if (!_geminiPanelOpen) return;
        if (ActiveAccount is null) { CloseGeminiPanel(); return; }
        if (_geminiBodyHost is null) return;
        LayoutGeminiRoot();
        _geminiBodyHost.Children.Clear();
        var body = BuildGeminiPanelBody();
        _geminiBodyHost.Children.Add(body);
        AttachActiveGeminiView();
        RefreshGeminiSkeletonVisibility();
        RefreshGeminiPanelHeader();
        Localizer.Apply(body);
    }

    private void RefreshGeminiPanelTheme()
    {
        if (GeminiPanelHost is null) return;
        GeminiPanelHost.Background = Pal.Surface;
        GeminiPanelHost.BorderBrush = Pal.LineSoft;
        RefreshGeminiPanelContent();
    }

    private FrameworkElement BuildGeminiPanelBody()
    {
        var root = new Grid { Background = Pal.Surface, FlowDirection = Localizer.ShellFlowDirection };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Grid
        {
            ColumnSpacing = 4,
            Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerIcon = new Image
        {
            Source = new BitmapImage(new Uri("ms-appx:///Assets/AiIcons/gemini.png")),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titles = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text(Localizer.T("Gemini chat"), 13, Pal.Ink, UiWeight.SemiBold, trim: true));
        _geminiSourceText = UiFactory.Text("", 11, Pal.Muted, trim: true);
        titles.Children.Add(_geminiSourceText);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        _geminiAttachIcon = UiFactory.Icon(MaterialIconKind.Paperclip, 16, Pal.Ink);
        _geminiAttachButton = BmMakeButton(false, true, _geminiAttachIcon, null, 34,
            "Attach page context", () => _ = AttachGeminiPageContextAsync());
        _geminiAttachButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_geminiAttachButton, 2);
        header.Children.Add(_geminiAttachButton);

        _geminiScreenshotButton = BmMakeButton(false, true,
            UiFactory.Icon(MaterialIconKind.Camera, 16, Pal.Ink), null, 34,
            "Capture screenshot region", () => _ = CaptureAndPasteGeminiScreenshotAsync());
        _geminiScreenshotButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_geminiScreenshotButton, 3);
        header.Children.Add(_geminiScreenshotButton);

        _geminiPinIcon = UiFactory.Icon(MaterialIconKind.Pin, 16, Pal.Ink);
        _geminiPinButton = BmMakeButton(false, true, _geminiPinIcon, null, 34,
            "Pin panel (disable auto-hide)",
            () => SetGeminiPinned(!_geminiPinned));
        _geminiPinButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_geminiPinButton, 4);
        header.Children.Add(_geminiPinButton);

        var closeBtn = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 16, Pal.Ink), null, 34,
            "Close", () => CloseGeminiPanel());
        closeBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(closeBtn, 5);
        header.Children.Add(closeBtn);
        root.Children.Add(header);

        // The Gemini view fills everything under the header; there is
        // no separate context bar (attach/refresh lives in the header).
        // The skeleton is an opaque sibling over the view: while a
        // context send is in flight it covers the injection entirely,
        // so the user never sees the prompt text being filled in.
        _geminiViewHost = new Grid { Background = Pal.Chrome };
        var viewCell = new Grid();
        Grid.SetRow(viewCell, 1);
        viewCell.Children.Add(_geminiViewHost);
        _geminiSkeletonHost = BuildGeminiSkeleton();
        viewCell.Children.Add(_geminiSkeletonHost);
        root.Children.Add(viewCell);

        return root;
    }

    // Opaque skeleton shown over the Gemini view while a page-context
    // send is in flight, so the injection (prompt text being filled
    // into Gemini's editor) is never visible to the user.
    private Grid BuildGeminiSkeleton()
    {
        Border Bar(double width, double height) => new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(height / 2),
            Background = Pal.Hover,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var bars = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(16),
            VerticalAlignment = VerticalAlignment.Top,
        };
        bars.Children.Add(Bar(220, 16));
        bars.Children.Add(Bar(150, 16));
        bars.Children.Add(Bar(240, 16));
        bars.Children.Add(new Border
        {
            Height = 72,
            CornerRadius = new CornerRadius(12),
            Background = Pal.Hover,
            Margin = new Thickness(0, 8, 0, 0),
        });
        bars.Children.Add(Bar(190, 14));
        bars.Children.Add(Bar(230, 14));
        var status = UiFactory.Text(Localizer.T("Sending page context to Gemini..."), 12, Pal.Muted);
        status.Margin = new Thickness(0, 4, 0, 0);
        bars.Children.Add(status);
        content.Children.Add(bars);

        var editor = new Border
        {
            Height = 52,
            CornerRadius = new CornerRadius(26),
            Background = Pal.Hover,
            Margin = new Thickness(12, 0, 12, 16),
        };
        Grid.SetRow(editor, 1);
        content.Children.Add(editor);

        var pulse = new DoubleAnimation
        {
            From = 0.45,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(650)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        Storyboard.SetTarget(pulse, content);
        Storyboard.SetTargetProperty(pulse, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(pulse);
        _geminiSkeletonStoryboard = storyboard;

        var host = new Grid { Background = Pal.Surface, Visibility = Visibility.Collapsed };
        host.Children.Add(content);
        return host;
    }

    private void SetGeminiSkeletonVisible(bool visible)
    {
        if (_geminiSkeletonHost is null) return;
        _geminiSkeletonHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            if (visible) _geminiSkeletonStoryboard?.Begin();
            else _geminiSkeletonStoryboard?.Stop();
        }
        catch { }
    }

    private void RefreshGeminiSkeletonVisibility()
    {
        bool sending = _geminiActiveKey is not null
            && _geminiChats.TryGetValue(_geminiActiveKey, out var chat)
            && chat.ContextSendInFlight;
        SetGeminiSkeletonVisible(sending);
    }

    private void RefreshGeminiPanelHeader()
    {
        if (_geminiSourceText is null) return;
        var tab = ActiveTab;
        bool hasWebTab = tab is not null && !tab.IsInternal;
        _geminiSourceText.Text = tab is null
            ? ""
            : (!string.IsNullOrWhiteSpace(tab.Title)
                ? tab.Title
                : (tab.IsInternal ? tab.InternalKind : ServiceCatalog.HostOf(tab.Url)));

        bool sending = _geminiActiveKey is not null
            && _geminiChats.TryGetValue(_geminiActiveKey, out var sendingChat)
            && sendingChat.ContextSendInFlight;
        if (_geminiAttachButton is not null)
            _geminiAttachButton.IsEnabled = hasWebTab && !sending;
        if (_geminiScreenshotButton is not null)
            _geminiScreenshotButton.IsEnabled = hasWebTab && !sending && !_geminiScreenshotInFlight;
        if (_geminiAttachIcon is not null)
        {
            bool stale = hasWebTab && IsGeminiContextStale(tab!);
            _geminiAttachIcon.Kind = stale ? MaterialIconKind.Refresh : MaterialIconKind.Paperclip;
            _geminiAttachIcon.Foreground = stale ? Pal.Danger : Pal.Ink;
            ToolTipService.SetToolTip(_geminiAttachButton,
                Localizer.T(stale ? "Refresh page context" : "Attach page context"));
        }
        if (_geminiPinIcon is not null)
        {
            _geminiPinIcon.Kind = _geminiPinned ? MaterialIconKind.Pin : MaterialIconKind.PinOff;
            _geminiPinIcon.Foreground = _geminiPinned ? Pal.Accent : Pal.Ink;
        }
        if (_geminiPinButton is not null)
        {
            ToolTipService.SetToolTip(_geminiPinButton,
                Localizer.T(_geminiPinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
            AutomationProperties.SetName(_geminiPinButton,
                Localizer.T(_geminiPinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
        }

    }

    private bool IsGeminiContextStale(BrowserTab tab)
    {
        return _geminiChats.TryGetValue(tab.Id, out var chat)
            && chat.Context is not null
            && chat.ContextNavigationVersion != tab.NavigationVersion;
    }

    /* ------------------------------------------------------------ per-tab Gemini views */

    private string GeminiKeyForActiveTab()
    {
        // Every tab owns its chat - web tabs with their page context,
        // internal app pages with none (never a separate general chat).
        return ActiveTab?.Id ?? string.Empty;
    }

    // Called on tab activation/close while the panel is open: follow
    // the active tab (its own Gemini view + context; internal app
    // pages simply carry no context).
    private void RefreshGeminiPanelForActiveTab()
    {
        if (!_geminiPanelOpen) return;
        string key = GeminiKeyForActiveTab();
        if (key == _geminiActiveKey)
        {
            RefreshGeminiPanelHeader();
            return;
        }
        _geminiActiveKey = key;
        DetachActiveGeminiView();
        RefreshGeminiPanelContent();
        _ = EnsureAndShowGeminiAsync(key);
    }

    private void AttachActiveGeminiView()
    {
        if (_geminiViewHost is null) return;
        _geminiViewHost.Children.Clear();
        if (_geminiActiveKey is not null
            && _geminiChats.TryGetValue(_geminiActiveKey, out var chat)
            && chat.View is not null)
        {
            chat.View.Visibility = Visibility.Visible;
            _geminiViewHost.Children.Add(chat.View);
        }
    }

    private void DetachActiveGeminiView()
    {
        try { _geminiViewHost?.Children.Clear(); } catch { }
    }

    private async Task EnsureAndShowGeminiAsync(string? key)
    {
        var chat = await EnsureGeminiChatAsync(key);
        if (chat is null)
        {
            if (_geminiPanelOpen && _geminiActiveKey == key)
            {
                _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                    Localizer.T("Could not open Gemini for this account."));
            }
            return;
        }
        if (!_geminiPanelOpen || _geminiActiveKey != key) return;
        AttachActiveGeminiView();
        RefreshGeminiPanelHeader();
        _ = MaybeAutoAttachGeminiContextAsync(key);
    }

    private async Task<GeminiTabChat?> EnsureGeminiChatAsync(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (_geminiChats.TryGetValue(key, out var existing) && existing.ViewCreated)
            return existing;
        var account = ActiveAccount;
        if (account is null) return null;

        var chat = existing ?? new GeminiTabChat { Key = key };
        _geminiChats[key] = chat;
        WebView2? view = null;
        try
        {
            view = new WebView2 { Visibility = Visibility.Collapsed, FlowDirection = FlowDirection.LeftToRight };
            chat.View = view;
            var env = await GetEnvironmentAsync();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = account.WebViewProfileName;
            await view.EnsureCoreWebView2Async(env, options);
            var core = view.CoreWebView2!;
            try { core.Settings.IsReputationCheckingRequired = true; } catch { }
            await _store.ReconcileExtensionsOnceAsync(core, account.WebViewProfileName);
            // Every completed Gemini navigation re-triggers the
            // auto-attach (sign-in redirects included); switching
            // conversations inside Gemini is SPA navigation and does
            // not raise this, and the per-version/in-flight guards in
            // MaybeAutoAttach keep it to once per page version.
            view.NavigationCompleted += (sender, e) =>
            {
                if (e.IsSuccess && _geminiPanelOpen && _geminiActiveKey == key)
                    _ = MaybeAutoAttachGeminiContextAsync(key);
            };
            core.Navigate(GeminiUrl);
            chat.ViewCreated = true;
            return chat;
        }
        catch
        {
            try { view?.Close(); } catch { }
            chat.View = null;
            chat.ViewCreated = false;
            return null;
        }
    }

    private void DisposeGeminiChat(string key)
    {
        if (!_geminiChats.TryGetValue(key, out var chat)) return;
        _geminiChats.Remove(key);
        if (_geminiActiveKey == key)
        {
            _geminiActiveKey = null;
            DetachActiveGeminiView();
        }
        if (chat.View is not null)
        {
            try { _geminiViewHost?.Children.Remove(chat.View); } catch { }
            try { chat.View.Close(); } catch { }
            chat.View = null;
        }
        chat.ViewCreated = false;
        chat.Context = null;
    }

    private void DisposeAllGeminiChats()
    {
        CloseGeminiPanel();
        foreach (var key in _geminiChats.Keys.ToList())
            DisposeGeminiChat(key);
    }

    /* ------------------------------------------------------------ page context -> Gemini */

    private async Task AttachGeminiPageContextAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        string key = tab.Id;
        var chat = await EnsureGeminiChatAsync(key);
        if (chat is null || chat.ContextSendInFlight) return;
        chat.ContextSendInFlight = true;
        RefreshGeminiSkeletonVisibility();
        try
        {
            var core = tab.View?.CoreWebView2;
            if (core is null)
            {
                _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                    Localizer.T("The current page has not finished loading yet."));
                return;
            }

            var snapshot = await PageContextExtractor.CaptureAsync(core);
            if (snapshot is null)
            {
                _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                    Localizer.T("Could not read this page."));
                return;
            }
            if (snapshot.HasPassword && string.IsNullOrEmpty(snapshot.Text))
            {
                _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                    Localizer.T("This page has a password field. Select some text on the page first, then attach the context again."));
                return;
            }
            if (string.IsNullOrWhiteSpace(snapshot.Text))
            {
                _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                    Localizer.T("No readable text was found on this page."));
                return;
            }

            bool isUpdate = chat.Context is not null;
            chat.Context = snapshot;
            chat.ContextNavigationVersion = tab.NavigationVersion;
            _geminiActiveKey = key;
            RefreshGeminiPanelHeader();
            string outcome = await SendGeminiContextAsync(chat, snapshot, isUpdate, manual: true);
            if (outcome is "sent" or "filled")
                chat.ContextDeliveredNavigationVersion = tab.NavigationVersion;
            RefreshGeminiPanelHeader();
        }
        finally
        {
            chat.ContextSendInFlight = false;
            RefreshGeminiSkeletonVisibility();
        }
    }

    // Opening the panel (or switching to its tab while it is open) is
    // the user's explicit intent to chat with Gemini about that tab,
    // so its current page context is attached automatically - once
    // per page version. Failures stay silent here (no clipboard, no
    // dialog): the chip shows "not delivered yet" and the manual
    // Attach button remains the fallback with its clipboard handover.
    private async Task MaybeAutoAttachGeminiContextAsync(string? key)
    {
        if (!_geminiPanelOpen) return;
        if (!_store.Data.Settings.AiAutoSendContext) return;
        if (string.IsNullOrEmpty(key)) return;
        var tab = _tabs.FirstOrDefault(t => t.Id == key);
        if (tab is null || tab.IsInternal) return;
        if (!_geminiChats.TryGetValue(key, out var chat) || !chat.ViewCreated) return;
        if (chat.ContextSendInFlight) return;
        if (chat.Context is not null
            && chat.ContextNavigationVersion == tab.NavigationVersion
            && chat.ContextDeliveredNavigationVersion == tab.NavigationVersion)
        {
            return;
        }

        chat.ContextSendInFlight = true;
        RefreshGeminiSkeletonVisibility();
        try
        {
            var core = tab.View?.CoreWebView2;
            if (core is null) return;

            bool isUpdate = chat.Context is not null;
            var snapshot = chat.Context;
            if (snapshot is null || chat.ContextNavigationVersion != tab.NavigationVersion)
            {
                snapshot = await PageContextExtractor.CaptureAsync(core);
                if (snapshot is null
                    || (snapshot.HasPassword && string.IsNullOrEmpty(snapshot.Text))
                    || string.IsNullOrWhiteSpace(snapshot.Text))
                {
                    AppLog.Write($"Gemini auto-attach capture unusable: tab={key} null={snapshot is null} hasPassword={snapshot?.HasPassword} chars={snapshot?.Text.Length}");
                    return;
                }
                AppLog.Write($"Gemini auto-attach capture: tab={key} chars={snapshot.Text.Length} fromSelection={snapshot.FromSelection}");
                chat.Context = snapshot;
                chat.ContextNavigationVersion = tab.NavigationVersion;
                if (_geminiActiveKey == key) RefreshGeminiPanelHeader();
            }

            string outcome = await SendGeminiContextAsync(chat, snapshot!, isUpdate, manual: false);
            // Automatic path: only a real send counts as delivered.
            // "filled" (text sitting in the editor) retries next
            // trigger instead of suppressing sends for this version.
            if (outcome == "sent")
                chat.ContextDeliveredNavigationVersion = tab.NavigationVersion;
        }
        finally
        {
            chat.ContextSendInFlight = false;
            if (_geminiActiveKey == key) RefreshGeminiPanelHeader();
            RefreshGeminiSkeletonVisibility();
        }
    }

    // F8: fold every open panel/popover in the app away (the Gemini
    // chat panel included), capture only the current web page's
    // viewport, and leave it in the system clipboard so the user can
    // paste it anywhere (a chat composer, a document, ...). Panels
    // close through their normal paths and sync their state; the
    // per-tab Gemini views are kept (never disposed here).
    private async Task CapturePageScreenshotToClipboardAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        var core = tab.View?.CoreWebView2;
        if (core is null || _geminiScreenshotInFlight) return;
        _geminiScreenshotInFlight = true;
        try
        {
            CloseAllOpenPanelsForScreenshot();
            await Task.Delay(120);

            var jpeg = await CaptureViewportJpegAsync(core);
            if (jpeg is null)
            {
                AppLog.Write("F8 screenshot capture failed");
                return;
            }
            bool copied = await TryCopyScreenshotToClipboardAsync(jpeg);
            AppLog.Write($"F8 screenshot to clipboard: copied={copied} bytes={jpeg.Length}");
        }
        finally
        {
            _geminiScreenshotInFlight = false;
        }
    }

    private void CloseAllOpenPanelsForScreenshot()
    {
        CloseGeminiPanel();
        CloseChatGptPanel();
        CloseProfilePanel();
        CloseAiPanel();
        CloseAppsPanel();
        CloseSocialPanel();
        CloseBackendPanel();
        CloseDeveloperPanel();
        CloseDesignPanel();
        CloseJobsPanel();
        CloseBookmarksPanel();
        CloseAccountPanel();
        CloseChromeMenu();
        CloseDownloadsPopover();
        CloseTranslatePopover();
        CloseFindBar();
        CloseOverlay();
        HideSuggestions();
    }

    // Screenshot flow: fold the panel away, let the user pick any
    // rectangle of the source page (Snipping-Tool style; Esc or a
    // right-click cancels back), preview the capture unless opted
    // out, reopen the panel, paste the image into the Gemini
    // composer and STOP there - sending (or typing something first)
    // is the user's own action inside Gemini.
    private async Task CaptureAndPasteGeminiScreenshotAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        string key = tab.Id;
        var chat = await EnsureGeminiChatAsync(key);
        if (chat is null || chat.View?.CoreWebView2 is null || _geminiScreenshotInFlight) return;
        _geminiScreenshotInFlight = true;
        RefreshGeminiPanelHeader();
        try
        {
            // Fold the chat panel away so any part of the page can be
            // picked; PickCaptureAndConfirmAsync reopens nothing -
            // the finally below restores the panel either way.
            GeminiOverlayHost.Visibility = Visibility.Collapsed;
            await Task.Delay(120);

            var sourceView = tab.View;
            var core = sourceView?.CoreWebView2;
            var jpeg = core is null || sourceView is null
                ? null
                : await PickCaptureAndConfirmAsync(core, sourceView, "Gemini chat");
            if (jpeg is null) return; // cancelled, or capture failed (already reported)

            if (!_geminiPanelOpen || _geminiActiveKey != key) return;
            GeminiOverlayHost.Visibility = Visibility.Visible;
            AttachActiveGeminiView();
            SetGeminiSkeletonVisible(true);

            string outcome = await TryPasteImageIntoGeminiComposerAsync(chat.View!, jpeg);
            AppLog.Write($"Gemini screenshot paste: outcome={outcome} bytes={jpeg.Length}");
            if (outcome != "pasted")
            {
                // Silent clipboard fallback (no popup): if the
                // composer paste missed, Ctrl+V still attaches it.
                if (!await TryCopyScreenshotToClipboardAsync(jpeg))
                {
                    _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                        Localizer.T("Could not paste the screenshot into Gemini."));
                }
            }
        }
        finally
        {
            _geminiScreenshotInFlight = false;
            SetGeminiSkeletonVisible(false);
            if (_geminiPanelOpen) GeminiOverlayHost.Visibility = Visibility.Visible;
            RefreshGeminiPanelHeader();
        }
    }

    // Viewport-only JPEG scaled so its longest side stays at most
    // 1600px on any screen (13" and 15.6" alike - the cap is in
    // pixels, not inches), via the same CDP capture the tab
    // thumbnails use.
    private static async Task<byte[]?> CaptureViewportJpegAsync(CoreWebView2 core)
    {
        try
        {
            double width = 1280;
            double height = 720;
            var rawSize = await core.ExecuteScriptAsync(
                "JSON.stringify({ w: window.innerWidth, h: window.innerHeight })");
            var inner = JsonSerializer.Deserialize<string>(rawSize);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                using var sizeDoc = JsonDocument.Parse(inner);
                if (sizeDoc.RootElement.TryGetProperty("w", out var wEl)) width = wEl.GetDouble();
                if (sizeDoc.RootElement.TryGetProperty("h", out var hEl)) height = hEl.GetDouble();
            }
            if (width <= 0 || height <= 0) return null;

            double maxDim = Math.Max(width, height);
            double scale = Math.Clamp(1600.0 / maxDim, 0.5, 2.0);
            string parameters = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["format"] = "jpeg",
                ["quality"] = 75,
                ["clip"] = new Dictionary<string, object>
                {
                    ["x"] = 0,
                    ["y"] = 0,
                    ["width"] = width,
                    ["height"] = height,
                    ["scale"] = scale,
                },
                ["captureBeyondViewport"] = false,
            });
            var json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", parameters);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
            var bytes = Convert.FromBase64String(data.GetString() ?? "");
            return bytes.Length > 0 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    // Pastes the JPEG into Gemini's composer as a file attachment
    // (synthetic paste event carrying a File). Deliberately does NOT
    // send: the user reviews the attached image, optionally types,
    // and presses Send themselves.
    private static async Task<string> TryPasteImageIntoGeminiComposerAsync(WebView2 view, byte[] jpeg)
    {
        var core = view.CoreWebView2;
        if (core is null) return "notfound";
        string payload = JsonSerializer.Serialize(Convert.ToBase64String(jpeg));
        string script =
            "(function (b64) { try {" +
            " var editors = document.querySelectorAll('rich-textarea div[contenteditable=\"true\"], div[contenteditable=\"true\"]');" +
            " var el = null;" +
            " for (var i = 0; i < editors.length; i++) { if (editors[i].getClientRects().length) { el = editors[i]; break; } }" +
            " if (!el && editors.length) el = editors[0];" +
            " if (!el) return 'notfound';" +
            " el.focus();" +
            " var before = document.querySelectorAll('img[src^=\"blob:\"]').length;" +
            " var bin = atob(b64);" +
            " var arr = new Uint8Array(bin.length);" +
            " for (var i = 0; i < bin.length; i++) arr[i] = bin.charCodeAt(i);" +
            " var file = new File([arr], 'screenshot.jpg', { type: 'image/jpeg' });" +
            " var dt = new DataTransfer();" +
            " dt.items.add(file);" +
            " el.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: dt }));" +
            " var after = document.querySelectorAll('img[src^=\"blob:\"]').length;" +
            " return after > before ? 'pasted' : 'unverified';" +
            " } catch (e) { return 'error'; } })(" + payload + ")";

        string outcome = "notfound";
        for (int attempt = 0; attempt < 13; attempt++)
        {
            try
            {
                var raw = await core.ExecuteScriptAsync(script);
                outcome = JsonSerializer.Deserialize<string>(raw) ?? "error";
            }
            catch
            {
                outcome = "error";
            }
            // Retry only while the editor is missing (Gemini still
            // loading); an unverified paste is final so the image
            // is never pasted twice by a retry.
            if (outcome is "pasted" or "unverified") break;
            await Task.Delay(600);
        }
        return outcome;
    }

    private static async Task<bool> TryCopyScreenshotToClipboardAsync(byte[] jpeg)
    {
        try
        {
            var ras = new InMemoryRandomAccessStream();
            using (var outStream = ras.GetOutputStreamAt(0))
            using (var writer = new DataWriter(outStream))
            {
                writer.WriteBytes(jpeg);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            ras.Seek(0);
            var pkg = new DataPackage();
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromStream(ras));
            Clipboard.SetContent(pkg);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> SendGeminiContextAsync(
        GeminiTabChat chat, PageContextExtractor.Result context, bool isUpdate, bool manual)
    {
        string lead = isUpdate
            ? "Updated context for the current page (replaces the previous context):"
            : "Context for my following questions about this page:";
        string prompt =
            $"{lead}\nPage title: {context.Title}\nPage URL: {context.Url}\n" +
            (context.Truncated ? "(page text was truncated)\n" : "") +
            "---\n" + context.Text + "\n---";

        string outcome = "notfound";
        if (chat.View?.CoreWebView2 is not null)
        {
            // Automatic attach runs right as the panel opens, while
            // Gemini may still be loading: wait much longer for its
            // editor than the manual button (which fires on demand).
            outcome = await TryFillAndSendGeminiPromptAsync(
                chat.View, prompt,
                manual ? 13 : 40, manual ? 600 : 750);
        }

        AppLog.Write($"Gemini context send: outcome={outcome} manual={manual} chars={prompt.Length}");

        if (outcome == "sent")
            return outcome;
        if (outcome == "filled")
        {
            if (manual)
            {
                _ = ShowMessageAsync(Localizer.T("Gemini chat"),
                    Localizer.T("The context was placed in Gemini. Press Send there to deliver it."));
            }
            return outcome;
        }

        // Automatic attach stays silent on failure (the chip keeps
        // the context marked "not delivered yet"); only the manual
        // button falls back to the clipboard handover below.
        if (!manual) return outcome;

        // Best-effort fill failed (Gemini changed its editor DOM, or
        // nobody is signed in yet): hand the whole message over
        // through the clipboard instead of failing silently.
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(prompt);
            Clipboard.SetContent(pkg);
        }
        catch { }
        _ = ShowMessageAsync(Localizer.T("Gemini chat"),
            Localizer.T("Copied the page context. Paste it into Gemini with Ctrl+V and send it there."));
        return outcome;
    }

    // Fills the Gemini prompt editor and clicks Send when possible.
    // Returns "sent" (filled + send clicked), "filled" (editor holds
    // the text but no send button was found), "unverified" or
    // "notfound" (retryable while Gemini is still loading/sign-in).
    private static async Task<string> TryFillAndSendGeminiPromptAsync(
        WebView2 view, string prompt, int maxAttempts = 13, int delayMs = 600)
    {
        var core = view.CoreWebView2;
        if (core is null) return "notfound";
        string payload = JsonSerializer.Serialize(prompt);
        string script =
            "(function (text) { try {" +
            " var editors = document.querySelectorAll('rich-textarea div[contenteditable=\"true\"], div[contenteditable=\"true\"]');" +
            " var el = null;" +
            " for (var i = 0; i < editors.length; i++) {" +
            "   var cand = editors[i];" +
            "   if (cand.getClientRects().length) { el = cand; break; }" +
            " }" +
            " if (!el && editors.length) el = editors[0];" +
            " if (!el) {" +
            "   var ta = document.querySelector('textarea');" +
            "   if (!ta) return 'notfound';" +
            "   ta.focus();" +
            "   document.execCommand('selectAll', false, null);" +
            "   var okTa = document.execCommand('insertText', false, text);" +
            "   if (!okTa) { ta.value = text; ta.dispatchEvent(new Event('input', { bubbles: true })); ta.dispatchEvent(new Event('change', { bubbles: true })); }" +
            "   if ((ta.value || '').indexOf(text.slice(0, 40)) < 0) return 'unverified';" +
            " } else {" +
            "   el.focus();" +
            "   document.execCommand('selectAll', false, null);" +
            "   var ok = document.execCommand('insertText', false, text);" +
            "   if (!ok) return 'unverified';" +
            "   el.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: text }));" +
            "   var cur = (el.innerText || el.textContent || '').trim();" +
            "   if (cur.indexOf(text.slice(0, 40)) < 0) return 'unverified';" +
            " }" +
            " return 'filled';" +
            " } catch (e) { return 'error'; } })(" + payload + ")";

        string outcome = "notfound";
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var raw = await core.ExecuteScriptAsync(script);
                outcome = JsonSerializer.Deserialize<string>(raw) ?? "error";
            }
            catch
            {
                outcome = "error";
            }
            // Missing/unverified editors are worth retrying (page
            // still loading, waiting for sign-in, or the framework
            // has not processed the insertion yet). The fill script
            // selects-all before inserting, so a retry replaces the
            // same text instead of duplicating it.
            if (outcome is "sent" or "filled") break;
            await Task.Delay(delayMs);
        }

        if (outcome == "filled")
        {
            // Gemini enables its Send button only after its editor
            // framework processes the inserted text, a beat after
            // insertion - clicking in the same script tick always
            // found it still disabled. Poll for the enabled button
            // (visible, not disabled) and click it, so a filled
            // context is actually sent without the user pressing Send.
            const string sendScript =
                "(function () { try {" +
                " var exact = document.querySelectorAll('button[aria-label=\"Send message\"], button[aria-label*=\"Send message\"]');" +
                " for (var i = 0; i < exact.length; i++) { var b = exact[i]; if (!b.disabled && b.getClientRects().length) { b.click(); return 'sent'; } }" +
                " var any = document.querySelector('button[aria-label*=\"Send\"]');" +
                " if (any && !any.disabled && any.getClientRects().length) { any.click(); return 'sent'; }" +
                " return 'waiting';" +
                " } catch (e) { return 'error'; } })()";
            for (int poll = 0; poll < 25; poll++)
            {
                try
                {
                    var rawSend = await core.ExecuteScriptAsync(sendScript);
                    var sendOutcome = JsonSerializer.Deserialize<string>(rawSend) ?? "error";
                    if (sendOutcome == "sent") return "sent";
                }
                catch { }
                await Task.Delay(400);
            }

            // Last resort: Enter inside the editor sends in Gemini
            // (Shift+Enter is the newline there).
            const string enterScript =
                "(function () { try {" +
                " var editors = document.querySelectorAll('rich-textarea div[contenteditable=\"true\"], div[contenteditable=\"true\"]');" +
                " var el = null;" +
                " for (var i = 0; i < editors.length; i++) { if (editors[i].getClientRects().length) { el = editors[i]; break; } }" +
                " if (!el && editors.length) el = editors[0];" +
                " if (!el) return 'waiting';" +
                " el.focus();" +
                " var opts = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };" +
                " el.dispatchEvent(new KeyboardEvent('keydown', opts));" +
                " el.dispatchEvent(new KeyboardEvent('keypress', opts));" +
                " el.dispatchEvent(new KeyboardEvent('keyup', opts));" +
                " return 'sent';" +
                " } catch (e) { return 'error'; } })()";
            try
            {
                var rawEnter = await core.ExecuteScriptAsync(enterScript);
                var enterOutcome = JsonSerializer.Deserialize<string>(rawEnter) ?? "error";
                if (enterOutcome == "sent") return "sent";
            }
            catch { }
        }
        return outcome;
    }
}
