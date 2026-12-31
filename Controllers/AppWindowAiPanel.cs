using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Gemini/ChatGPT chat panels for standalone app windows (the windows
// LaunchAppAsWindow / LaunchStandaloneBrowserWindow build). The main
// window's per-tab panels (Controllers/GeminiChatPanel.cs and
// ChatGptChatPanel.cs) live in MainWindow.xaml and follow its tabs, so
// an app window had no AI chat at all - its page context and the
// conversation were simply unreachable there. This session mirrors
// those panels inside the app window's own root: one live provider
// WebView2 per window, created lazily under the window account's
// WebView2 profile (the same sign-in as the tabs), the page context
// auto-attached on open / source navigation (Settings.AiAutoSendContext)
// and on demand via the paperclip button, pin-to-disable-auto-hide and
// a dragged width - the same send helpers (TryFillAndSend*) drive the
// injection. The screenshot-region button is deliberately absent: its
// picker (ScreenSnipOverlay) is bound to the main window's overlay and
// cannot pick over another window. Views are closed with the window.
public sealed partial class MainWindow
{
    private sealed class AppWindowAiPanel
    {
        private const double PanelMinWidth = 300;

        private sealed class ProviderState
        {
            public required string Key { get; init; }
            public required string Url { get; init; }
            public required string IconPath { get; init; }
            public required string Title { get; init; }
            public required string SendingText { get; init; }
            public required string PlacedText { get; init; }
            public required string CopiedText { get; init; }
            public required string OpenFailedText { get; init; }
            public WebView2? View { get; set; }
            public bool ViewCreated { get; set; }
            public PageContextExtractor.Result? Context { get; set; }
            public int ContextNavVersion { get; set; } = -1;
            public int DeliveredNavVersion { get; set; } = -1;
            public bool SendInFlight { get; set; }
        }

        private readonly MainWindow _owner;
        private readonly WebView2 _sourceView;
        private readonly Account _account;
        private readonly string _fallbackLabel;
        private readonly ProviderState _gemini;
        private readonly ProviderState _chatGpt;
        private readonly TypedEventHandler<WebView2, CoreWebView2NavigationCompletedEventArgs> _sourceNavHandler;

        private Grid? _overlay;
        private Border? _backdrop;
        private Border? _panelHost;
        private Grid? _panelRootGrid;
        private Grid? _bodyHost;
        private Grid? _viewHost;
        private Grid? _skeleton;
        private TextBlock? _sourceText;
        private MaterialIcon? _attachIcon;
        private Button? _attachButton;
        private MaterialIcon? _pinIcon;
        private Button? _pinButton;

        private ProviderState? _current;
        private bool _open;
        private bool _pinned;
        private bool _disposed;
        private double _panelWidth = 380;
        private int _sourceNavVersion;

        // Header toggle buttons (owned by BuildSocialAppHeader); the
        // launcher assigns them so the open panel can mark its button.
        public Button? GeminiButton { get; set; }
        public Button? ChatGptButton { get; set; }

        public AppWindowAiPanel(MainWindow owner, WebView2 sourceView, Account account, string fallbackLabel)
        {
            _owner = owner;
            _sourceView = sourceView;
            _account = account;
            _fallbackLabel = fallbackLabel;
            _gemini = new ProviderState
            {
                Key = "gemini",
                Url = MainWindow.GeminiUrl,
                IconPath = "ms-appx:///Assets/AiIcons/gemini.png",
                Title = "Gemini chat",
                SendingText = "Sending page context to Gemini...",
                PlacedText = "The context was placed in Gemini. Press Send there to deliver it.",
                CopiedText = "Copied the page context. Paste it into Gemini with Ctrl+V and send it there.",
                OpenFailedText = "Could not open Gemini for this account.",
            };
            _chatGpt = new ProviderState
            {
                Key = "chatgpt",
                Url = MainWindow.ChatGptUrl,
                IconPath = "ms-appx:///Assets/AiIcons/chatgpt.png",
                Title = "ChatGPT chat",
                SendingText = "Sending page context to ChatGPT...",
                PlacedText = "The context was placed in ChatGpt. Press Send there to deliver it.",
                CopiedText = "Copied the page context. Paste it into ChatGpt with Ctrl+V and send it there.",
                OpenFailedText = "Could not open ChatGpt for this account.",
            };
            _sourceNavHandler = (sender, e) =>
            {
                _sourceNavVersion++;
                if (_open && _current is not null)
                {
                    RefreshPanelHeader();
                    _ = MaybeAutoAttachAsync(_current);
                }
            };
            _sourceView.NavigationCompleted += _sourceNavHandler;
        }

        /* ------------------------------------------------------------ attach / dispose */

        // Adds the overlay over the window's view row (row 1, under the
        // brand header), mirroring the main window's content overlay.
        public void Attach(Grid root)
        {
            _overlay = new Grid { Visibility = Visibility.Collapsed };
            _backdrop = new Border { Background = _owner.Pal.Transparent };
            _backdrop.Tapped += (_, _) => Close();
            _panelHost = new Border
            {
                Background = _owner.Pal.Surface,
                BorderBrush = _owner.Pal.LineSoft,
                BorderThickness = new Thickness(1, 0, 1, 0),
                HorizontalAlignment = Localizer.IsArabic ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Stretch,
                Width = _panelWidth,
            };
            _overlay.Children.Add(_backdrop);
            _overlay.Children.Add(_panelHost);
            Grid.SetRow(_overlay, 1);
            root.Children.Add(_overlay);
            if (_open && _current is not null) RefreshPanelBody();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _open = false;
            try { _sourceView.NavigationCompleted -= _sourceNavHandler; } catch { }
            foreach (var state in new[] { _gemini, _chatGpt })
            {
                if (state.View is not null)
                {
                    try { _viewHost?.Children.Remove(state.View); } catch { }
                    try { state.View.Close(); } catch { }
                    state.View = null;
                }
                state.ViewCreated = false;
                state.Context = null;
            }
            try { _overlay?.Children.Clear(); } catch { }
        }

        /* ------------------------------------------------------------ open / close */

        public void ToggleGemini() => Toggle(_gemini);

        public void ToggleChatGpt() => Toggle(_chatGpt);

        private void Toggle(ProviderState state)
        {
            if (_disposed) return;
            if (_open && _current == state) Close();
            else Open(state);
        }

        private void Open(ProviderState state)
        {
            _current = state;
            _open = true;
            if (_overlay is not null)
            {
                _overlay.Visibility = Visibility.Visible;
                ApplyAutoHide();
                SetPanelWidth(_panelWidth);
                RefreshPanelBody();
            }
            RefreshHeaderButtons();
            _ = EnsureAndShowAsync(state);
        }

        private void Close()
        {
            if (!_open && (_overlay is null || _overlay.Visibility != Visibility.Visible)) return;
            _open = false;
            if (_overlay is not null) _overlay.Visibility = Visibility.Collapsed;
            DetachView();
            RefreshHeaderButtons();
        }

        private void ApplyAutoHide()
        {
            if (_backdrop is not null)
                _backdrop.Visibility = _pinned ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetPinned(bool pinned)
        {
            _pinned = pinned;
            ApplyAutoHide();
            RefreshPanelHeader();
        }

        private void RefreshHeaderButtons()
        {
            if (GeminiButton is not null)
                GeminiButton.Background = _open && _current == _gemini
                    ? _owner.Pal.Hover : _owner.Pal.Transparent;
            if (ChatGptButton is not null)
                ChatGptButton.Background = _open && _current == _chatGpt
                    ? _owner.Pal.Hover : _owner.Pal.Transparent;
        }

        /* ------------------------------------------------------------ width */

        private double ClampPanelWidth(double width)
        {
            double max = double.PositiveInfinity;
            if (_overlay is not null && _overlay.ActualWidth > 0)
                max = Math.Max(PanelMinWidth, _overlay.ActualWidth - 160);
            return Math.Clamp(width, PanelMinWidth, max);
        }

        private void SetPanelWidth(double width)
        {
            _panelWidth = ClampPanelWidth(width);
            if (_panelHost is not null) _panelHost.Width = _panelWidth;
        }

        private void WirePanelResize(ResizeGripPanel grip)
        {
            bool resizing = false;
            double startX = 0;
            double startWidth = 0;
            grip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed || _overlay is null) return;
                grip.CapturePointer(e.Pointer);
                startX = e.GetCurrentPoint(_overlay).Position.X;
                startWidth = _panelHost!.Width > 0 ? _panelHost.Width : _panelWidth;
                resizing = true;
                e.Handled = true;
            };
            grip.PointerMoved += (_, e) =>
            {
                if (!resizing || _overlay is null) return;
                double x = e.GetCurrentPoint(_overlay).Position.X;
                // LTR: pane on the right, dragging left widens it.
                // RTL: pane on the left, dragging right widens it.
                SetPanelWidth(Localizer.IsArabic
                    ? startWidth + (x - startX)
                    : startWidth + (startX - x));
                e.Handled = true;
            };
            grip.PointerReleased += (_, e) =>
            {
                if (!resizing) return;
                resizing = false;
                try { grip.ReleasePointerCapture(e.Pointer); } catch { }
            };
            grip.PointerCanceled += (_, _) => resizing = false;
            grip.PointerCaptureLost += (_, _) => resizing = false;
        }

        /* ------------------------------------------------------------ panel body */

        private void RefreshPanelBody()
        {
            if (_panelHost is null || _current is null) return;
            _panelHost.Child = BuildPanelBody(_current);
            AttachView(_current);
            RefreshPanelHeader();
        }

        private FrameworkElement BuildPanelBody(ProviderState state)
        {
            // Physically LTR root (grip always on the pane's inner
            // edge, LayoutPanelRoot); the body inside flows with the
            // shell language - the main panels' scheme.
            var root = new Grid { Background = _owner.Pal.Transparent, FlowDirection = FlowDirection.LeftToRight };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _panelRootGrid = root;

            var grip = new ResizeGripPanel
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            grip.Children.Add(new Border { Background = _owner.Pal.Transparent });
            grip.UseHorizontalResizeCursor();
            AutomationProperties.SetName(grip, Localizer.T(state.Key == "gemini" ? "Resize Gemini panel" : "Resize ChatGpt panel"));
            ToolTipService.SetToolTip(grip, Localizer.T(state.Key == "gemini" ? "Resize Gemini panel" : "Resize ChatGpt panel"));
            WirePanelResize(grip);
            Grid.SetColumn(grip, 0);
            root.Children.Add(grip);

            _bodyHost = new Grid();
            Grid.SetColumn(_bodyHost, 1);
            root.Children.Add(_bodyHost);
            LayoutPanelRoot();

            var body = new Grid { Background = _owner.Pal.Surface, FlowDirection = Localizer.ShellFlowDirection };
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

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

            var headerIcon = new Image
            {
                Source = new BitmapImage(new Uri(state.IconPath)),
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
            };
            headerIcon.Margin = new Thickness(7, 0, 7, 0);
            headerIcon.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(headerIcon);

            var titles = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(UiFactory.Text(Localizer.T(state.Title), 13, _owner.Pal.Ink, UiWeight.SemiBold, trim: true));
            _sourceText = UiFactory.Text("", 11, _owner.Pal.Muted, trim: true);
            titles.Children.Add(_sourceText);
            Grid.SetColumn(titles, 1);
            header.Children.Add(titles);

            _attachIcon = UiFactory.Icon(MaterialIconKind.Paperclip, 16, _owner.Pal.Ink);
            _attachButton = _owner.BmMakeButton(false, true, _attachIcon, null, 34,
                "Attach page context", () => _ = AttachPageContextAsync(state));
            _attachButton.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_attachButton, 2);
            header.Children.Add(_attachButton);

            _pinIcon = UiFactory.Icon(MaterialIconKind.Pin, 16, _owner.Pal.Ink);
            _pinButton = _owner.BmMakeButton(false, true, _pinIcon, null, 34,
                "Pin panel (disable auto-hide)", () => SetPinned(!_pinned));
            _pinButton.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_pinButton, 3);
            header.Children.Add(_pinButton);

            var closeBtn = _owner.BmMakeButton(false, true,
                UiFactory.Icon(Glyphs.Close, 16, _owner.Pal.Ink), null, 34,
                "Close", () => Close());
            closeBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(closeBtn, 4);
            header.Children.Add(closeBtn);
            body.Children.Add(header);

            _viewHost = new Grid { Background = _owner.Pal.Chrome };
            var viewCell = new Grid();
            Grid.SetRow(viewCell, 1);
            viewCell.Children.Add(_viewHost);
            _skeleton = new Grid { Background = _owner.Pal.Surface, Visibility = Visibility.Collapsed };
            var sendingText = UiFactory.Text(Localizer.T(state.SendingText), 12, _owner.Pal.Muted);
            sendingText.HorizontalAlignment = HorizontalAlignment.Center;
            sendingText.TextAlignment = TextAlignment.Center;
            sendingText.VerticalAlignment = VerticalAlignment.Center;
            _skeleton.Children.Add(sendingText);
            viewCell.Children.Add(_skeleton);
            body.Children.Add(viewCell);

            _bodyHost.Children.Add(body);
            Localizer.Apply(body);
            return root;
        }

        // Grip on the pane's inner edge: column 0 in LTR (pane on the
        // right), column 1 in Arabic (pane mirrored to the left).
        private void LayoutPanelRoot()
        {
            if (_panelRootGrid is null) return;
            bool rtl = Localizer.IsArabic;
            foreach (var child in _panelRootGrid.Children)
            {
                if (child is not FrameworkElement fe) continue;
                Grid.SetColumn(fe, child == _bodyHost ? (rtl ? 0 : 1) : (rtl ? 1 : 0));
            }
        }

        private void RefreshPanelHeader()
        {
            if (_sourceText is null || _current is null) return;
            var core = _sourceView.CoreWebView2;
            string source = core?.DocumentTitle ?? "";
            if (string.IsNullOrWhiteSpace(source))
                source = ServiceCatalog.HostOf(core?.Source ?? "");
            _sourceText.Text = string.IsNullOrWhiteSpace(source) ? _fallbackLabel : source;

            bool sending = _current.SendInFlight;
            if (_attachButton is not null) _attachButton.IsEnabled = !sending;
            if (_skeleton is not null)
                _skeleton.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;
            if (_attachIcon is not null)
            {
                bool stale = _current.Context is not null
                    && _current.ContextNavVersion != _sourceNavVersion;
                _attachIcon.Kind = stale ? MaterialIconKind.Refresh : MaterialIconKind.Paperclip;
                _attachIcon.Foreground = stale ? _owner.Pal.Danger : _owner.Pal.Ink;
                if (_attachButton is not null)
                    ToolTipService.SetToolTip(_attachButton,
                        Localizer.T(stale ? "Refresh page context" : "Attach page context"));
            }
            if (_pinIcon is not null)
            {
                _pinIcon.Kind = _pinned ? MaterialIconKind.Pin : MaterialIconKind.PinOff;
                _pinIcon.Foreground = _pinned ? _owner.Pal.Accent : _owner.Pal.Ink;
            }
            if (_pinButton is not null)
            {
                ToolTipService.SetToolTip(_pinButton,
                    Localizer.T(_pinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
                AutomationProperties.SetName(_pinButton,
                    Localizer.T(_pinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
            }
        }

        /* ------------------------------------------------------------ provider views */

        private void AttachView(ProviderState state)
        {
            if (_viewHost is null) return;
            _viewHost.Children.Clear();
            if (state.View is not null)
            {
                state.View.Visibility = Visibility.Visible;
                _viewHost.Children.Add(state.View);
            }
        }

        private void DetachView()
        {
            try { _viewHost?.Children.Clear(); } catch { }
        }

        private async Task EnsureAndShowAsync(ProviderState state)
        {
            var view = await EnsureViewAsync(state);
            if (view is null)
            {
                if (_open && _current == state)
                    _ = ShowLocalMessageAsync(state.Title, state.OpenFailedText);
                return;
            }
            if (!_open || _current != state) return;
            AttachView(state);
            RefreshPanelHeader();
            _ = MaybeAutoAttachAsync(state);
        }

        private async Task<WebView2?> EnsureViewAsync(ProviderState state)
        {
            if (state.ViewCreated && state.View is not null) return state.View;
            if (_disposed) return null;
            WebView2? view = null;
            try
            {
                view = new WebView2 { Visibility = Visibility.Collapsed, FlowDirection = FlowDirection.LeftToRight };
                state.View = view;
                var env = await _owner.GetEnvironmentAsync();
                var options = env.CreateCoreWebView2ControllerOptions();
                options.ProfileName = _account.WebViewProfileName;
                await view.EnsureCoreWebView2Async(env, options);
                var core = view.CoreWebView2!;
                try { core.Settings.IsReputationCheckingRequired = true; } catch { }
                await _owner._store.ReconcileExtensionsOnceAsync(core, _account.WebViewProfileName);
                view.NavigationCompleted += (sender, e) =>
                {
                    if (e.IsSuccess && _open && _current == state)
                        _ = MaybeAutoAttachAsync(state);
                };
                core.Navigate(state.Url);
                state.ViewCreated = true;
                return view;
            }
            catch
            {
                try { view?.Close(); } catch { }
                state.View = null;
                state.ViewCreated = false;
                return null;
            }
        }

        /* ------------------------------------------------------------ page context -> provider */

        private async Task AttachPageContextAsync(ProviderState state)
        {
            if (state.SendInFlight) return;
            var core = _sourceView.CoreWebView2;
            if (core is null)
            {
                _ = ShowLocalMessageAsync(state.Title,
                    "The current page has not finished loading yet.");
                return;
            }
            state.SendInFlight = true;
            RefreshPanelHeader();
            try
            {
                var snapshot = await PageContextExtractor.CaptureAsync(core);
                if (snapshot is null)
                {
                    _ = ShowLocalMessageAsync(state.Title, "Could not read this page.");
                    return;
                }
                if (snapshot.HasPassword && string.IsNullOrEmpty(snapshot.Text))
                {
                    _ = ShowLocalMessageAsync(state.Title,
                        "This page has a password field. Select some text on the page first, then attach the context again.");
                    return;
                }
                if (string.IsNullOrWhiteSpace(snapshot.Text))
                {
                    _ = ShowLocalMessageAsync(state.Title, "No readable text was found on this page.");
                    return;
                }

                bool isUpdate = state.Context is not null;
                state.Context = snapshot;
                state.ContextNavVersion = _sourceNavVersion;
                string outcome = await SendContextAsync(state, snapshot, isUpdate, manual: true);
                if (outcome is "sent" or "filled")
                    state.DeliveredNavVersion = _sourceNavVersion;
                RefreshPanelHeader();
            }
            finally
            {
                state.SendInFlight = false;
                RefreshPanelHeader();
            }
        }

        // Opening the panel (or a source navigation while it is open)
        // attaches the current page context once per page version when
        // the setting allows, exactly like the main window panels.
        private async Task MaybeAutoAttachAsync(ProviderState state)
        {
            if (!_open || _current != state) return;
            if (!_owner._store.Data.Settings.AiAutoSendContext) return;
            if (!state.ViewCreated || state.SendInFlight) return;
            if (state.Context is not null
                && state.ContextNavVersion == _sourceNavVersion
                && state.DeliveredNavVersion == _sourceNavVersion)
            {
                return;
            }

            state.SendInFlight = true;
            RefreshPanelHeader();
            try
            {
                var core = _sourceView.CoreWebView2;
                if (core is null) return;

                bool isUpdate = state.Context is not null;
                var snapshot = state.Context;
                if (snapshot is null || state.ContextNavVersion != _sourceNavVersion)
                {
                    snapshot = await PageContextExtractor.CaptureAsync(core);
                    if (snapshot is null
                        || (snapshot.HasPassword && string.IsNullOrEmpty(snapshot.Text))
                        || string.IsNullOrWhiteSpace(snapshot.Text))
                    {
                        AppLog.Write($"App-window {state.Key} auto-attach capture unusable: null={snapshot is null} hasPassword={snapshot?.HasPassword} chars={snapshot?.Text.Length}");
                        return;
                    }
                    AppLog.Write($"App-window {state.Key} auto-attach capture: chars={snapshot.Text.Length} fromSelection={snapshot.FromSelection}");
                    state.Context = snapshot;
                    state.ContextNavVersion = _sourceNavVersion;
                    if (_current == state) RefreshPanelHeader();
                }

                string outcome = await SendContextAsync(state, snapshot!, isUpdate, manual: false);
                // Automatic path: only a real send counts as delivered.
                if (outcome == "sent")
                    state.DeliveredNavVersion = _sourceNavVersion;
            }
            finally
            {
                state.SendInFlight = false;
                if (_current == state) RefreshPanelHeader();
            }
        }

        private async Task<string> SendContextAsync(
            ProviderState state, PageContextExtractor.Result context, bool isUpdate, bool manual)
        {
            string lead = isUpdate
                ? "Updated context for the current page (replaces the previous context):"
                : "Context for my following questions about this page:";
            string prompt =
                $"{lead}\nPage title: {context.Title}\nPage URL: {context.Url}\n" +
                (context.Truncated ? "(page text was truncated)\n" : "") +
                "---\n" + context.Text + "\n---";

            string outcome = "notfound";
            if (state.View?.CoreWebView2 is not null)
            {
                outcome = state.Key == "gemini"
                    ? await MainWindow.TryFillAndSendGeminiPromptAsync(
                        state.View, prompt, manual ? 13 : 40, manual ? 600 : 750)
                    : await MainWindow.TryFillAndSendChatGptPromptAsync(
                        state.View, prompt, manual ? 13 : 40, manual ? 600 : 750);
            }

            AppLog.Write($"App-window {state.Key} context send: outcome={outcome} manual={manual} chars={prompt.Length}");

            if (outcome == "sent")
                return outcome;
            if (outcome == "filled")
            {
                if (manual)
                    _ = ShowLocalMessageAsync(state.Title, state.PlacedText);
                return outcome;
            }

            // Automatic attach stays silent on failure; only the manual
            // button falls back to the clipboard handover.
            if (!manual) return outcome;

            try
            {
                var pkg = new DataPackage();
                pkg.SetText(prompt);
                Clipboard.SetContent(pkg);
            }
            catch { }
            _ = ShowLocalMessageAsync(state.Title, state.CopiedText);
            return outcome;
        }

        // Dialogs on THIS window (the main window's ShowMessageAsync is
        // bound to its own XamlRoot and would miss a headless launch).
        private async Task ShowLocalMessageAsync(string title, string message)
        {
            try
            {
                var xamlRoot = _panelHost?.XamlRoot ?? _overlay?.XamlRoot;
                if (xamlRoot is null) return;
                var dialog = new ContentDialog
                {
                    Title = Localizer.T(title),
                    Content = new TextBlock { Text = Localizer.T(message), TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = Localizer.T("OK"),
                    XamlRoot = xamlRoot,
                    // Pin the template to the live palette (see
                    // SocialAppHeader's app dialogs).
                    RequestedTheme = _owner.Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
                    Background = _owner.Pal.Surface,
                    BorderBrush = _owner.Pal.LineSoft,
                };
                await dialog.ShowAsync();
            }
            catch { }
        }
    }
}
