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

// Per-tab ChatGPT chat panel (the end-edge overlay in MainWindow.xaml,
// toggled by the ChatGpt button in the navigation bar, next to the
// Language/Menu buttons). Overlay only - there is no docking mode.
// The pin toggle switches auto-hide: unpinned, a transparent backdrop
// behind the panel closes it on the first outside click; pinned, the
// backdrop is gone, the page stays fully clickable beside the panel,
// and only the toggle/X close it. Width is dragged on the inner-edge
// grip like the other side panels.
//
// Each browser tab gets its own live ChatGpt WebView2 (created lazily
// under the account's WebView2 profile, so one sign-in serves
// every tab) plus its own page-context snapshot. There is no general
// chat: the conversation is always about the tab's current page, and
// internal app pages (app://...) never send any context at all.
// Opening the panel (or switching to its tab) attaches the tab's
// current page context automatically,
// once per page version; the Attach buttons re-attach/refresh it on
// demand (Services/PageContextExtractor). It is delivered into that
// tab's ChatGpt conversation as a message; when the
// ChatGpt editor cannot be filled (its DOM changes often) the same
// message is copied to the clipboard instead. Everything here is
// session state of the active account: views are disposed on tab
// close and on account switch, nothing is persisted.
public sealed partial class MainWindow
{
    private const string ChatGptUrl = "https://chatgpt.com/";
    private const double ChatGptPanelMinWidth = 300;

    private bool _chatGptPanelOpen;
    private bool _chatGptPinned;
    private double _chatGptPanelWidth = 380;

    private sealed class ChatGptTabChat
    {
        public required string Key { get; init; }
        public WebView2? View { get; set; }
        public bool ViewCreated { get; set; }
        public PageContextExtractor.Result? Context { get; set; }
        public int ContextNavigationVersion { get; set; } = -1;
        // NavigationVersion for which the context was actually
        // delivered into the ChatGpt conversation (filled or sent);
        // the auto-attach on panel open/tab switch sends once per
        // version and only retries while this trails the page.
        public int ContextDeliveredNavigationVersion { get; set; } = -1;
        public bool ContextSendInFlight { get; set; }
    }

    private readonly Dictionary<string, ChatGptTabChat> _chatGptChats = new();
    private string? _chatGptActiveKey;

    private Grid? _chatGptRootGrid;
    private Grid? _chatGptBodyHost;
    private Grid? _chatGptViewHost;
    private Grid? _chatGptSkeletonHost;
    private Storyboard? _chatGptSkeletonStoryboard;
    private TextBlock? _chatGptSourceText;
    private MaterialIcon? _chatGptAttachIcon;
    private Button? _chatGptAttachButton;
    private Button? _chatGptScreenshotButton;
    private bool _chatGptScreenshotInFlight;
    private MaterialIcon? _chatGptPinIcon;
    private Button? _chatGptPinButton;

    /* ------------------------------------------------------------ build */

    private void BuildChatGptPanel()
    {
        // The root grid stays physically LTR so the grip column is
        // always on the pane's inner edge (LayoutChatGptRoot); the body
        // inside flows with the shell language instead.
        var root = new Grid { Background = Pal.Transparent, FlowDirection = FlowDirection.LeftToRight };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _chatGptRootGrid = root;

        var grip = new ResizeGripPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        grip.Children.Add(new Border { Background = Pal.Transparent });
        grip.UseHorizontalResizeCursor();
        AutomationProperties.SetName(grip, "Resize ChatGpt panel");
        ToolTipService.SetToolTip(grip, "Resize ChatGpt panel");
        WireChatGptPanelResize(grip);
        Grid.SetColumn(grip, 0);
        root.Children.Add(grip);

        _chatGptBodyHost = new Grid();
        Grid.SetColumn(_chatGptBodyHost, 1);
        root.Children.Add(_chatGptBodyHost);
        LayoutChatGptRoot();

        // Auto-hide backdrop: visible only while unpinned, where the
        // first outside click lands on it and closes the panel.
        // Pinned, it is collapsed and clicks fall through to the page.
        ChatGptBackdrop.Tapped += (_, _) => CloseChatGptPanel();

        ApplyChatGptAutoHide();
        ChatGptPanelHost.Child = root;
        Localizer.Apply(root);
    }

    // Grip on the pane's inner edge: column 0 in LTR (pane on the
    // right), column 1 in Arabic (pane mirrored to the left).
    private void LayoutChatGptRoot()
    {
        if (_chatGptRootGrid is null) return;
        bool rtl = Localizer.IsArabic;
        foreach (var child in _chatGptRootGrid.Children)
        {
            if (child is not FrameworkElement fe) continue;
            Grid.SetColumn(fe, child == _chatGptBodyHost ? (rtl ? 0 : 1) : (rtl ? 1 : 0));
        }
    }

    private void WireChatGptPanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = ChatGptPanelHost.Width > 0
                ? ChatGptPanelHost.Width : _chatGptPanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // LTR: pane on the right, dragging left widens it.
            // RTL: pane on the left, dragging right widens it.
            SetChatGptPanelWidth(Localizer.IsArabic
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

    private double ClampChatGptPanelWidth(double width)
    {
        // No fixed maximum: the width is the user's to drag. The only
        // bound is the physical window itself (a sliver of page stays
        // reachable so the grip can never be dragged off-screen).
        double max = double.PositiveInfinity;
        if (WorkspaceScreen.ActualWidth > 0)
            max = Math.Max(ChatGptPanelMinWidth, WorkspaceScreen.ActualWidth - 160);
        return Math.Clamp(width, ChatGptPanelMinWidth, max);
    }

    private void SetChatGptPanelWidth(double width)
    {
        _chatGptPanelWidth = ClampChatGptPanelWidth(width);
        ChatGptPanelHost.Width = _chatGptPanelWidth;
    }

    /* ------------------------------------------------------------ open / close / mode */

    private void ToggleChatGptPanel()
    {
        if (_chatGptPanelOpen) CloseChatGptPanel();
        else OpenChatGptPanel();
    }

    private void OpenChatGptPanel()
    {
        if (ActiveAccount is null) return;
        CloseGeminiPanel();
        CloseProfilePanel();
        CloseChromeMenu();
        CloseTranslatePopover();
        HideSuggestions();
        _chatGptPanelOpen = true;
        _chatGptActiveKey = ChatGptKeyForActiveTab();
        ApplyChatGptAutoHide();
        SetChatGptPanelWidth(_chatGptPanelWidth);
        ChatGptOverlayHost.Visibility = Visibility.Visible;
        NavBar.IsChatGptOpen = true;
        RefreshChatGptPanelContent();
        _ = EnsureAndShowChatGptAsync(_chatGptActiveKey);
    }

    private void CloseChatGptPanel()
    {
        if (!_chatGptPanelOpen && ChatGptOverlayHost.Visibility != Visibility.Visible) return;
        _chatGptPanelOpen = false;
        ChatGptOverlayHost.Visibility = Visibility.Collapsed;
        NavBar.IsChatGptOpen = false;
        DetachActiveChatGptView();
    }

    // The single auto-hide switch: unpinned shows the transparent
    // backdrop (first outside click closes), pinned collapses it so
    // clicks reach the page and nothing hides the panel.
    private void ApplyChatGptAutoHide()
    {
        ChatGptBackdrop.Visibility = _chatGptPinned ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetChatGptPinned(bool pinned)
    {
        _chatGptPinned = pinned;
        ApplyChatGptAutoHide();
        RefreshChatGptPanelHeader();
    }

    /* ------------------------------------------------------------ body */

    private void RefreshChatGptPanelContent()
    {
        if (!_chatGptPanelOpen) return;
        if (ActiveAccount is null) { CloseChatGptPanel(); return; }
        if (_chatGptBodyHost is null) return;
        LayoutChatGptRoot();
        _chatGptBodyHost.Children.Clear();
        var body = BuildChatGptPanelBody();
        _chatGptBodyHost.Children.Add(body);
        AttachActiveChatGptView();
        RefreshChatGptSkeletonVisibility();
        RefreshChatGptPanelHeader();
        Localizer.Apply(body);
    }

    private void RefreshChatGptPanelTheme()
    {
        if (ChatGptPanelHost is null) return;
        ChatGptPanelHost.Background = Pal.Surface;
        ChatGptPanelHost.BorderBrush = Pal.LineSoft;
        RefreshChatGptPanelContent();
    }

    private FrameworkElement BuildChatGptPanelBody()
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
            Source = new BitmapImage(new Uri("ms-appx:///Assets/AiIcons/chatgpt.png")),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titles = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text(Localizer.T("ChatGPT chat"), 13, Pal.Ink, UiWeight.SemiBold, trim: true));
        _chatGptSourceText = UiFactory.Text("", 11, Pal.Muted, trim: true);
        titles.Children.Add(_chatGptSourceText);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        _chatGptAttachIcon = UiFactory.Icon(MaterialIconKind.Paperclip, 16, Pal.Ink);
        _chatGptAttachButton = BmMakeButton(false, true, _chatGptAttachIcon, null, 34,
            "Attach page context", () => _ = AttachChatGptPageContextAsync());
        _chatGptAttachButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_chatGptAttachButton, 2);
        header.Children.Add(_chatGptAttachButton);

        _chatGptScreenshotButton = BmMakeButton(false, true,
            UiFactory.Icon(MaterialIconKind.Camera, 16, Pal.Ink), null, 34,
            "Capture screenshot region", () => _ = CaptureAndPasteChatGptScreenshotAsync());
        _chatGptScreenshotButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_chatGptScreenshotButton, 3);
        header.Children.Add(_chatGptScreenshotButton);

        _chatGptPinIcon = UiFactory.Icon(MaterialIconKind.Pin, 16, Pal.Ink);
        _chatGptPinButton = BmMakeButton(false, true, _chatGptPinIcon, null, 34,
            "Pin panel (disable auto-hide)",
            () => SetChatGptPinned(!_chatGptPinned));
        _chatGptPinButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_chatGptPinButton, 4);
        header.Children.Add(_chatGptPinButton);

        var closeBtn = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 16, Pal.Ink), null, 34,
            "Close", () => CloseChatGptPanel());
        closeBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(closeBtn, 5);
        header.Children.Add(closeBtn);
        root.Children.Add(header);

        // The ChatGpt view fills everything under the header; there is
        // no separate context bar (attach/refresh lives in the header).
        // The skeleton is an opaque sibling over the view: while a
        // context send is in flight it covers the injection entirely,
        // so the user never sees the prompt text being filled in.
        _chatGptViewHost = new Grid { Background = Pal.Chrome };
        var viewCell = new Grid();
        Grid.SetRow(viewCell, 1);
        viewCell.Children.Add(_chatGptViewHost);
        _chatGptSkeletonHost = BuildChatGptSkeleton();
        viewCell.Children.Add(_chatGptSkeletonHost);
        root.Children.Add(viewCell);

        return root;
    }

    // Opaque skeleton shown over the ChatGpt view while a page-context
    // send is in flight, so the injection (prompt text being filled
    // into ChatGpt's editor) is never visible to the user.
    private Grid BuildChatGptSkeleton()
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
        var status = UiFactory.Text(Localizer.T("Sending page context to ChatGPT..."), 12, Pal.Muted);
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
        _chatGptSkeletonStoryboard = storyboard;

        var host = new Grid { Background = Pal.Surface, Visibility = Visibility.Collapsed };
        host.Children.Add(content);
        return host;
    }

    private void SetChatGptSkeletonVisible(bool visible)
    {
        if (_chatGptSkeletonHost is null) return;
        _chatGptSkeletonHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            if (visible) _chatGptSkeletonStoryboard?.Begin();
            else _chatGptSkeletonStoryboard?.Stop();
        }
        catch { }
    }

    private void RefreshChatGptSkeletonVisibility()
    {
        bool sending = _chatGptActiveKey is not null
            && _chatGptChats.TryGetValue(_chatGptActiveKey, out var chat)
            && chat.ContextSendInFlight;
        SetChatGptSkeletonVisible(sending);
    }

    private void RefreshChatGptPanelHeader()
    {
        if (_chatGptSourceText is null) return;
        var tab = ActiveTab;
        bool hasWebTab = tab is not null && !tab.IsInternal;
        _chatGptSourceText.Text = tab is null
            ? ""
            : (!string.IsNullOrWhiteSpace(tab.Title)
                ? tab.Title
                : (tab.IsInternal ? tab.InternalKind : ServiceCatalog.HostOf(tab.Url)));

        bool sending = _chatGptActiveKey is not null
            && _chatGptChats.TryGetValue(_chatGptActiveKey, out var sendingChat)
            && sendingChat.ContextSendInFlight;
        if (_chatGptAttachButton is not null)
            _chatGptAttachButton.IsEnabled = hasWebTab && !sending;
        if (_chatGptScreenshotButton is not null)
            _chatGptScreenshotButton.IsEnabled = hasWebTab && !sending && !_chatGptScreenshotInFlight;
        if (_chatGptAttachIcon is not null)
        {
            bool stale = hasWebTab && IsChatGptContextStale(tab!);
            _chatGptAttachIcon.Kind = stale ? MaterialIconKind.Refresh : MaterialIconKind.Paperclip;
            _chatGptAttachIcon.Foreground = stale ? Pal.Danger : Pal.Ink;
            ToolTipService.SetToolTip(_chatGptAttachButton,
                Localizer.T(stale ? "Refresh page context" : "Attach page context"));
        }
        if (_chatGptPinIcon is not null)
        {
            _chatGptPinIcon.Kind = _chatGptPinned ? MaterialIconKind.Pin : MaterialIconKind.PinOff;
            _chatGptPinIcon.Foreground = _chatGptPinned ? Pal.Accent : Pal.Ink;
        }
        if (_chatGptPinButton is not null)
        {
            ToolTipService.SetToolTip(_chatGptPinButton,
                Localizer.T(_chatGptPinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
            AutomationProperties.SetName(_chatGptPinButton,
                Localizer.T(_chatGptPinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
        }

    }

    private bool IsChatGptContextStale(BrowserTab tab)
    {
        return _chatGptChats.TryGetValue(tab.Id, out var chat)
            && chat.Context is not null
            && chat.ContextNavigationVersion != tab.NavigationVersion;
    }

    /* ------------------------------------------------------------ per-tab ChatGpt views */

    private string ChatGptKeyForActiveTab()
    {
        // Every tab owns its chat - web tabs with their page context,
        // internal app pages with none (never a separate general chat).
        return ActiveTab?.Id ?? string.Empty;
    }

    // Called on tab activation/close while the panel is open: follow
    // the active tab (its own ChatGpt view + context; internal app
    // pages simply carry no context).
    private void RefreshChatGptPanelForActiveTab()
    {
        if (!_chatGptPanelOpen) return;
        string key = ChatGptKeyForActiveTab();
        if (key == _chatGptActiveKey)
        {
            RefreshChatGptPanelHeader();
            return;
        }
        _chatGptActiveKey = key;
        DetachActiveChatGptView();
        RefreshChatGptPanelContent();
        _ = EnsureAndShowChatGptAsync(key);
    }

    private void AttachActiveChatGptView()
    {
        if (_chatGptViewHost is null) return;
        _chatGptViewHost.Children.Clear();
        if (_chatGptActiveKey is not null
            && _chatGptChats.TryGetValue(_chatGptActiveKey, out var chat)
            && chat.View is not null)
        {
            chat.View.Visibility = Visibility.Visible;
            _chatGptViewHost.Children.Add(chat.View);
        }
    }

    private void DetachActiveChatGptView()
    {
        try { _chatGptViewHost?.Children.Clear(); } catch { }
    }

    private async Task EnsureAndShowChatGptAsync(string? key)
    {
        var chat = await EnsureChatGptChatAsync(key);
        if (chat is null)
        {
            if (_chatGptPanelOpen && _chatGptActiveKey == key)
            {
                _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                    Localizer.T("Could not open ChatGpt for this account."));
            }
            return;
        }
        if (!_chatGptPanelOpen || _chatGptActiveKey != key) return;
        AttachActiveChatGptView();
        RefreshChatGptPanelHeader();
        _ = MaybeAutoAttachChatGptContextAsync(key);
    }

    private async Task<ChatGptTabChat?> EnsureChatGptChatAsync(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (_chatGptChats.TryGetValue(key, out var existing) && existing.ViewCreated)
            return existing;
        var account = ActiveAccount;
        if (account is null) return null;

        var chat = existing ?? new ChatGptTabChat { Key = key };
        _chatGptChats[key] = chat;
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
            // Every completed ChatGpt navigation re-triggers the
            // auto-attach (sign-in redirects included); switching
            // conversations inside ChatGpt is SPA navigation and does
            // not raise this, and the per-version/in-flight guards in
            // MaybeAutoAttach keep it to once per page version.
            view.NavigationCompleted += (sender, e) =>
            {
                if (e.IsSuccess && _chatGptPanelOpen && _chatGptActiveKey == key)
                    _ = MaybeAutoAttachChatGptContextAsync(key);
            };
            core.Navigate(ChatGptUrl);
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

    private void DisposeChatGptChat(string key)
    {
        if (!_chatGptChats.TryGetValue(key, out var chat)) return;
        _chatGptChats.Remove(key);
        if (_chatGptActiveKey == key)
        {
            _chatGptActiveKey = null;
            DetachActiveChatGptView();
        }
        if (chat.View is not null)
        {
            try { _chatGptViewHost?.Children.Remove(chat.View); } catch { }
            try { chat.View.Close(); } catch { }
            chat.View = null;
        }
        chat.ViewCreated = false;
        chat.Context = null;
    }

    private void DisposeAllChatGptChats()
    {
        CloseChatGptPanel();
        foreach (var key in _chatGptChats.Keys.ToList())
            DisposeChatGptChat(key);
    }

    /* ------------------------------------------------------------ page context -> ChatGpt */

    private async Task AttachChatGptPageContextAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        string key = tab.Id;
        var chat = await EnsureChatGptChatAsync(key);
        if (chat is null || chat.ContextSendInFlight) return;
        chat.ContextSendInFlight = true;
        RefreshChatGptSkeletonVisibility();
        try
        {
            var core = tab.View?.CoreWebView2;
            if (core is null)
            {
                _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                    Localizer.T("The current page has not finished loading yet."));
                return;
            }

            var snapshot = await PageContextExtractor.CaptureAsync(core);
            if (snapshot is null)
            {
                _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                    Localizer.T("Could not read this page."));
                return;
            }
            if (snapshot.HasPassword && string.IsNullOrEmpty(snapshot.Text))
            {
                _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                    Localizer.T("This page has a password field. Select some text on the page first, then attach the context again."));
                return;
            }
            if (string.IsNullOrWhiteSpace(snapshot.Text))
            {
                _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                    Localizer.T("No readable text was found on this page."));
                return;
            }

            bool isUpdate = chat.Context is not null;
            chat.Context = snapshot;
            chat.ContextNavigationVersion = tab.NavigationVersion;
            _chatGptActiveKey = key;
            RefreshChatGptPanelHeader();
            string outcome = await SendChatGptContextAsync(chat, snapshot, isUpdate, manual: true);
            if (outcome is "sent" or "filled")
                chat.ContextDeliveredNavigationVersion = tab.NavigationVersion;
            RefreshChatGptPanelHeader();
        }
        finally
        {
            chat.ContextSendInFlight = false;
            RefreshChatGptSkeletonVisibility();
        }
    }

    // Opening the panel (or switching to its tab while it is open) is
    // the user's explicit intent to chat with ChatGpt about that tab,
    // so its current page context is attached automatically - once
    // per page version. Failures stay silent here (no clipboard, no
    // dialog): the chip shows "not delivered yet" and the manual
    // Attach button remains the fallback with its clipboard handover.
    private async Task MaybeAutoAttachChatGptContextAsync(string? key)
    {
        if (!_chatGptPanelOpen) return;
        if (!_store.Data.Settings.AiAutoSendContext) return;
        if (string.IsNullOrEmpty(key)) return;
        var tab = _tabs.FirstOrDefault(t => t.Id == key);
        if (tab is null || tab.IsInternal) return;
        if (!_chatGptChats.TryGetValue(key, out var chat) || !chat.ViewCreated) return;
        if (chat.ContextSendInFlight) return;
        if (chat.Context is not null
            && chat.ContextNavigationVersion == tab.NavigationVersion
            && chat.ContextDeliveredNavigationVersion == tab.NavigationVersion)
        {
            return;
        }

        chat.ContextSendInFlight = true;
        RefreshChatGptSkeletonVisibility();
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
                    AppLog.Write($"ChatGpt auto-attach capture unusable: tab={key} null={snapshot is null} hasPassword={snapshot?.HasPassword} chars={snapshot?.Text.Length}");
                    return;
                }
                AppLog.Write($"ChatGpt auto-attach capture: tab={key} chars={snapshot.Text.Length} fromSelection={snapshot.FromSelection}");
                chat.Context = snapshot;
                chat.ContextNavigationVersion = tab.NavigationVersion;
                if (_chatGptActiveKey == key) RefreshChatGptPanelHeader();
            }

            string outcome = await SendChatGptContextAsync(chat, snapshot!, isUpdate, manual: false);
            // Automatic path: only a real send counts as delivered.
            // "filled" (text sitting in the editor) retries next
            // trigger instead of suppressing sends for this version.
            if (outcome == "sent")
                chat.ContextDeliveredNavigationVersion = tab.NavigationVersion;
        }
        finally
        {
            chat.ContextSendInFlight = false;
            if (_chatGptActiveKey == key) RefreshChatGptPanelHeader();
            RefreshChatGptSkeletonVisibility();
        }
    }

    // F8: fold every open panel/popover in the app away (the ChatGpt
    // chat panel included), capture only the current web page's
    // viewport, and leave it in the system clipboard so the user can
    // paste it anywhere (a chat composer, a document, ...). Panels
    // close through their normal paths and sync their state; the
    // per-tab ChatGpt views are kept (never disposed here).
    private async Task CapturePageScreenshotToClipboardForChatGptAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        var core = tab.View?.CoreWebView2;
        if (core is null || _chatGptScreenshotInFlight) return;
        _chatGptScreenshotInFlight = true;
        try
        {
            CloseAllOpenPanelsForChatGptScreenshot();
            await Task.Delay(120);

            var jpeg = await CaptureViewportJpegForChatGptAsync(core);
            if (jpeg is null)
            {
                AppLog.Write("F8 screenshot capture failed");
                return;
            }
            bool copied = await TryCopyScreenshotToClipboardForChatGptAsync(jpeg);
            AppLog.Write($"F8 screenshot to clipboard: copied={copied} bytes={jpeg.Length}");
        }
        finally
        {
            _chatGptScreenshotInFlight = false;
        }
    }

    private void CloseAllOpenPanelsForChatGptScreenshot()
    {
        CloseChatGptPanel();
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
    // out, reopen the panel, paste the image into the ChatGpt
    // composer and STOP there - sending (or typing something first)
    // is the user's own action inside ChatGpt.
    private async Task CaptureAndPasteChatGptScreenshotAsync()
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return;
        string key = tab.Id;
        var chat = await EnsureChatGptChatAsync(key);
        if (chat is null || chat.View?.CoreWebView2 is null || _chatGptScreenshotInFlight) return;
        _chatGptScreenshotInFlight = true;
        RefreshChatGptPanelHeader();
        try
        {
            // Fold the chat panel away so any part of the page can be
            // picked; PickCaptureAndConfirmAsync reopens nothing -
            // the finally below restores the panel either way.
            ChatGptOverlayHost.Visibility = Visibility.Collapsed;
            await Task.Delay(120);

            var sourceView = tab.View;
            var core = sourceView?.CoreWebView2;
            var jpeg = core is null || sourceView is null
                ? null
                : await PickCaptureAndConfirmAsync(core, sourceView, "ChatGPT chat");
            if (jpeg is null) return; // cancelled, or capture failed (already reported)

            if (!_chatGptPanelOpen || _chatGptActiveKey != key) return;
            ChatGptOverlayHost.Visibility = Visibility.Visible;
            AttachActiveChatGptView();
            SetChatGptSkeletonVisible(true);

            string outcome = await TryPasteImageIntoChatGptComposerAsync(chat.View!, jpeg);
            AppLog.Write($"ChatGpt screenshot paste: outcome={outcome} bytes={jpeg.Length}");
            if (outcome != "pasted")
            {
                // Silent clipboard fallback (no popup): if the
                // composer paste missed, Ctrl+V still attaches it.
                if (!await TryCopyScreenshotToClipboardForChatGptAsync(jpeg))
                {
                    _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                        Localizer.T("Could not paste the screenshot into ChatGpt."));
                }
            }
        }
        finally
        {
            _chatGptScreenshotInFlight = false;
            SetChatGptSkeletonVisible(false);
            if (_chatGptPanelOpen) ChatGptOverlayHost.Visibility = Visibility.Visible;
            RefreshChatGptPanelHeader();
        }
    }

    // Viewport-only JPEG scaled so its longest side stays at most
    // 1600px on any screen (13" and 15.6" alike - the cap is in
    // pixels, not inches), via the same CDP capture the tab
    // thumbnails use.
    private static async Task<byte[]?> CaptureViewportJpegForChatGptAsync(CoreWebView2 core)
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

    // Pastes the JPEG into ChatGpt's composer as a file attachment
    // (synthetic paste event carrying a File). Deliberately does NOT
    // send: the user reviews the attached image, optionally types,
    // and presses Send themselves.
    private static async Task<string> TryPasteImageIntoChatGptComposerAsync(WebView2 view, byte[] jpeg)
    {
        var core = view.CoreWebView2;
        if (core is null) return "notfound";
        string payload = JsonSerializer.Serialize(Convert.ToBase64String(jpeg));
        string script =
            "(function (b64) { try {" +
            " var editors = document.querySelectorAll('#prompt-textarea[contenteditable=\"true\"], div[contenteditable=\"true\"]');" +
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
            // Retry only while the editor is missing (ChatGpt still
            // loading); an unverified paste is final so the image
            // is never pasted twice by a retry.
            if (outcome is "pasted" or "unverified") break;
            await Task.Delay(600);
        }
        return outcome;
    }

    private static async Task<bool> TryCopyScreenshotToClipboardForChatGptAsync(byte[] jpeg)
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

    private async Task<string> SendChatGptContextAsync(
        ChatGptTabChat chat, PageContextExtractor.Result context, bool isUpdate, bool manual)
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
            // ChatGpt may still be loading: wait much longer for its
            // editor than the manual button (which fires on demand).
            outcome = await TryFillAndSendChatGptPromptAsync(
                chat.View, prompt,
                manual ? 13 : 40, manual ? 600 : 750);
        }

        AppLog.Write($"ChatGpt context send: outcome={outcome} manual={manual} chars={prompt.Length}");

        if (outcome == "sent")
            return outcome;
        if (outcome == "filled")
        {
            if (manual)
            {
                _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
                    Localizer.T("The context was placed in ChatGpt. Press Send there to deliver it."));
            }
            return outcome;
        }

        // Automatic attach stays silent on failure (the chip keeps
        // the context marked "not delivered yet"); only the manual
        // button falls back to the clipboard handover below.
        if (!manual) return outcome;

        // Best-effort fill failed (ChatGpt changed its editor DOM, or
        // nobody is signed in yet): hand the whole message over
        // through the clipboard instead of failing silently.
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(prompt);
            Clipboard.SetContent(pkg);
        }
        catch { }
        _ = ShowMessageAsync(Localizer.T("ChatGPT chat"),
            Localizer.T("Copied the page context. Paste it into ChatGpt with Ctrl+V and send it there."));
        return outcome;
    }

    // Fills the ChatGpt prompt editor and clicks Send when possible.
    // Returns "sent" (filled + send clicked), "filled" (editor holds
    // the text but no send button was found), "unverified" or
    // "notfound" (retryable while ChatGpt is still loading/sign-in).
    private static async Task<string> TryFillAndSendChatGptPromptAsync(
        WebView2 view, string prompt, int maxAttempts = 13, int delayMs = 600)
    {
        var core = view.CoreWebView2;
        if (core is null) return "notfound";
        string payload = JsonSerializer.Serialize(prompt);
        string script =
            "(function (text) { try {" +
            " var editors = document.querySelectorAll('#prompt-textarea[contenteditable=\"true\"], div[contenteditable=\"true\"]');" +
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
            // ChatGpt enables its Send button only after its editor
            // framework processes the inserted text, a beat after
            // insertion - clicking in the same script tick always
            // found it still disabled. Poll for the enabled button
            // (visible, not disabled) and click it, so a filled
            // context is actually sent without the user pressing Send.
            const string sendScript =
                "(function () { try {" +
                " var exact = document.querySelectorAll('button[data-testid=\"send-button\"], button[aria-label=\"Send message\"], button[aria-label*=\"Send message\"], button[aria-label*=\"إرسال\"]');" +
                " for (var i = 0; i < exact.length; i++) { var b = exact[i]; if (!b.disabled && b.getClientRects().length) { b.click(); return 'sent'; } }" +
                " var any = document.querySelector('button[data-testid=\"send-button\"], button[aria-label*=\"Send\"], button[aria-label*=\"إرسال\"]');" +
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

            // Last resort: Enter inside the editor sends in ChatGpt
            // (Shift+Enter is the newline there).
            const string enterScript =
                "(function () { try {" +
                " var editors = document.querySelectorAll('#prompt-textarea[contenteditable=\"true\"], div[contenteditable=\"true\"]');" +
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
