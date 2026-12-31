using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.System;
using Windows.Storage.Pickers;
using BrowserUI.Common;
using BrowserUI.Services;
using YourNamespace.Controls;

namespace BrowserUI;

// IDM-style download windows (standalone, fixed size, no system caption
// buttons — a Dialog-shaped custom header (44 DIP) with Tray/Minimize/
// Close caption buttons, a body, and a bordered footer):
//
//  * "Download Manager" — shown AUTOMATICALLY for every http(s)
//    download request from a web page (RegisterDownload enqueues here
//    instead of starting the engine immediately), one at a time from a
//    queue; the downloads page's "New download" button enqueues a
//    manual request with an empty URL field.
//      - Start Download  -> record created, engine starts (site cookies
//        collected at that moment), and this same window swaps its
//        content to the progress view.
//      - Download Later  -> record saved with State "queued"; it shows
//        on the downloads page with an accent frame/badge and a clear
//        "Download Now" button (StartQueuedDownload).
//      - Cancel / X / Esc -> the order is discarded, nothing is saved.
//  * Progress view — same fixed window: live status/size/downloaded/
//    rate/ETA/server, rename, tabs (status / completion options),
//    details toggle, Pause/Resume and Cancel/Close. Closing the
//    window never stops the download; the page card keeps ticking.
//
// The window is borderless-captioned: OverlappedPresenter flags turn off
// resize/minimize/maximize and hide the system title bar (border kept),
// and the header strip is registered as a native drag (caption) region
// with the X button as passthrough — the same InputNonClientPointerSource
// pattern the main window uses. Size is a fixed 880x560 DIP (fits the
// 13" and 15.6" targets) converted with the main window's rasterization
// scale and centered on it, clamped to its display's work area.
// Cookies/UA are collected in memory only and never stored on disk.
public sealed partial class MainWindow
{
    private const double DownloadModalWidthDip = 880;
    // Initial height only: the window height is then fitted to the
    // actual content (header + body + footer) on load — see
    // FitDownloadModalWindowHeight — so no empty gap is left above
    // the footer.
    private const double DownloadModalHeightDip = 480;
    private const double DownloadModalHeaderDip = 44;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    private sealed class PendingDownloadRequest
    {
        public required string Url { get; init; }
        public required string FileName { get; init; }
        public required string Folder { get; init; }
        public CoreWebView2? Core { get; init; }
        // blob:/data: only: the paused native record (and its Chromium
        // operation in _nativeDownloads) this request is waiting on.
        public DownloadRecord? NativeRecord { get; init; }
    }

    private sealed class DownloadModalSession
    {
        public PendingDownloadRequest? Pending;
        public DownloadRecord? Record;
        public Window? Window;
        public bool InfoActive;
        public bool Decided;
        public Button? HeaderCloseButton;
        public StackPanel? HeaderCaptionPanel;
        public NotifyIconHelper? TrayIcon;
        public int ProgressTabIndex;
        public Action<int>? SelectProgressTab;
        public FrameworkElement? FitHeaderElement;
        public FrameworkElement? FitBodyElement;
        public FrameworkElement? FitFooterElement;
        public double FitBaseHeightDip;
        public double FitHeightDip;

        // Info-window fields reused by the probe and the confirm build.
        public TextBox? UrlBox;
        public TextBox? FileNameBox;
        public TextBox? FolderBox;
        public TextBox? DescriptionBox;
        public TextBlock? SizeText;
        public TextBlock? FreeText;
        public TextBlock? ServerText;
        public TextBlock? ErrorText;
        public ComboBox? CategoryCombo;
        public CheckBox? RememberCheck;
        public TextBox? RememberedPathBox;
        public long? ProbedTotal;
        public bool FileNameEdited;
        public bool SuppressFileNameDirty;
        public int ProbeGeneration;

        // Progress-view fields repainted from the engine tick.
        public TextBlock? TitleText;
        public TextBlock? StatusText;
        public TextBlock? PSizeText;
        public TextBlock? PDownloadedText;
        public TextBlock? PRateText;
        public TextBlock? PEtaText;
        public TextBlock? PResumeText;
        public TextBlock? PServerText;
        public ProgressBar? Bar;
        public TextBlock? PercentText;
        public TextBox? RenameBox;
        public bool RenameFocused;
        public Button? PauseButton;
        public Button? OpenFolderButton;
        public Button? CancelButton;
        public Button? DetailsButton;
        public Border? DetailsPanel;
        public TextBlock? DetailsText;
        public CheckBox? OpenFileOnComplete;
        public CheckBox? OpenFolderOnComplete;
        public string? LastState;
        public bool CompletionDone;
        public bool DetailsVisible;
    }

    private readonly Queue<PendingDownloadRequest> _pendingDownloadInfo = new();
    private bool _downloadInfoOpen;
    private readonly HashSet<Window> _downloadModalWindows = new();
    private readonly Dictionary<string, Window> _downloadProgressWindows = new(StringComparer.Ordinal);
    private readonly HashSet<DownloadModalSession> _downloadModalSessions = new();
    private bool _downloadWindowsClosing;
    private readonly List<string> _downloadCategories = new() { "General", "Compressed", "Documents", "Music", "Programs", "Videos" };
    private readonly Dictionary<string, string> _downloadCategoryPaths = new(StringComparer.Ordinal);

    /* --------------------------------------------------------------- queue */

    private void EnqueueDownloadInfoRequest(PendingDownloadRequest request)
    {
        _pendingDownloadInfo.Enqueue(request);
        DispatcherQueue.TryEnqueue(ShowNextDownloadInfoModal);
    }

    // Downloads-page button: same window, empty URL for a manual link.
    private void OpenManualDownloadInfoModal() =>
        EnqueueDownloadInfoRequest(new PendingDownloadRequest
        {
            Url = "",
            FileName = "",
            Folder = DownloadsFolderPath(),
            Core = null,
        });

    private void ShowNextDownloadInfoModal()
    {
        if (_downloadWindowsClosing || _downloadInfoOpen || _pendingDownloadInfo.Count == 0) return;
        var pending = _pendingDownloadInfo.Dequeue();
        _downloadInfoOpen = true;

        var session = new DownloadModalSession { Pending = pending, InfoActive = true };
        _downloadModalSessions.Add(session);
        var content = BuildDownloadInfoContent(session);
        var win = CreateDownloadModalWindow(content, Localizer.T("Download Manager"));
        session.Window = win;
        win.Closed += (_, _) => OnDownloadModalWindowClosed(session);
        RegisterDownloadCaptionRegions(win, content, session);
        win.Activate();
        ScheduleDownloadProbe(session);
        content.DispatcherQueue.TryEnqueue(() => session.UrlBox?.Focus(FocusState.Programmatic));
    }

    // Standalone progress window (a queued record's "Download Now", or a
    // download started while its info window is already gone).
    private void OpenDownloadProgressWindow(DownloadRecord rec)
    {
        if (_downloadProgressWindows.TryGetValue(rec.Id, out var existing))
        {
            try { existing.Activate(); return; }
            catch { _downloadProgressWindows.Remove(rec.Id); }
        }
        var session = new DownloadModalSession { Record = rec, InfoActive = false, Decided = true };
        _downloadModalSessions.Add(session);
        var content = BuildDownloadProgressContent(session);
        var win = CreateDownloadModalWindow(content, rec.FileName);
        session.Window = win;
        _downloadProgressWindows[rec.Id] = win;
        win.Closed += (_, _) => OnDownloadModalWindowClosed(session);
        RegisterDownloadCaptionRegions(win, content, session);
        win.Activate();
    }

    private void OnDownloadModalWindowClosed(DownloadModalSession session)
    {
        _downloadModalSessions.Remove(session);
        try { session.TrayIcon?.Dispose(); } catch { }
        session.TrayIcon = null;
        if (session.Window is not null) _downloadModalWindows.Remove(session.Window);
        if (session.Record is not null)
        {
            RemoveLiveDownloadView(session.Record.Id, LiveSurface.Modal);
            _downloadProgressWindows.Remove(session.Record.Id);
        }
        else if (session.InfoActive)
        {
            session.InfoActive = false;
            session.ProbeGeneration++;
            _downloadInfoOpen = false;
            if (!_downloadWindowsClosing) ShowNextDownloadInfoModal();
        }
        ExitIfHeadlessWithoutAppWindows();
    }

    private void CloseDownloadModalWindow(DownloadModalSession session)
    {
        try { session.Window?.Close(); } catch { }
    }

    // Cancel/X/Esc on the info window: discard the order (no record was
    // created yet), then the Closed handler advances the queue.
    private void CancelDownloadInfo(DownloadModalSession session)
    {
        if (!session.InfoActive || session.Decided) return;
        session.Decided = true;
        session.ProbeGeneration++;
        if (session.Pending?.NativeRecord is { } native)
        {
            // The paused native download was never confirmed: stop
            // Chromium, drop its record, and remove any partial file.
            if (_nativeDownloads.TryGetValue(native.Id, out var operation))
            {
                _nativeDownloads.Remove(native.Id);
                try { operation.Cancel(); } catch { }
            }
            try
            {
                if (!string.IsNullOrWhiteSpace(native.ResultFilePath) && File.Exists(native.ResultFilePath))
                    File.Delete(native.ResultFilePath);
            }
            catch { }
            _downloads.Remove(native);
            _store.DeleteDownload(native.Id);
            DeferRefreshDownloadSurfaces();
        }
        CloseDownloadModalWindow(session);
    }

    // Live theme change (ApplyTheme): Pal brushes are fixed at build
    // time, so open modal contents are rebuilt in the new palette.
    // Info field values are snapshotted and restored; progress state
    // lives in the record/session and is reapplied after the rebuild.
    private void RefreshOpenDownloadModalThemes()
    {
        foreach (var session in _downloadModalSessions.ToList())
        {
            var win = session.Window;
            if (win is null) continue;
            try
            {
                if (session.InfoActive && session.Pending is not null)
                {
                    string url = session.UrlBox?.Text ?? "";
                    string fileName = session.FileNameBox?.Text ?? "";
                    string folder = session.FolderBox?.Text ?? "";
                    string? category = (session.CategoryCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
                    bool remember = session.RememberCheck?.IsChecked == true;
                    string rememberedPath = session.RememberedPathBox?.Text ?? "";
                    string description = session.DescriptionBox?.Text ?? "";
                    string? error = session.ErrorText?.Visibility == Visibility.Visible
                        ? session.ErrorText.Text : null;

                    var content = BuildDownloadInfoContent(session);
                    win.Content = content;
                    RegisterDownloadCaptionRegions(win, content, session);

                    if (category is not null && session.CategoryCombo is not null)
                    {
                        foreach (var item in session.CategoryCombo.Items)
                        {
                            if (item is ComboBoxItem ci && Equals(ci.Tag, category))
                            {
                                session.CategoryCombo.SelectedItem = ci;
                                break;
                            }
                        }
                    }
                    if (session.RememberCheck is not null)
                        session.RememberCheck.IsChecked = remember;
                    if (session.FolderBox is not null) session.FolderBox.Text = folder;
                    if (session.RememberedPathBox is not null)
                        session.RememberedPathBox.Text = rememberedPath;
                    if (session.UrlBox is not null) session.UrlBox.Text = url;
                    if (session.FileNameBox is not null)
                    {
                        session.SuppressFileNameDirty = true;
                        session.FileNameBox.Text = fileName;
                        session.SuppressFileNameDirty = false;
                    }
                    if (session.DescriptionBox is not null)
                        session.DescriptionBox.Text = description;
                    if (error is not null) ShowDownloadInfoError(session, error);
                }
                else if (session.Record is { } rec)
                {
                    string rename = session.RenameBox?.Text ?? rec.FileName;
                    bool renameFocused = session.RenameFocused;
                    bool detailsVisible = session.DetailsVisible;
                    bool openFile = session.OpenFileOnComplete?.IsChecked == true;
                    bool openFolder = session.OpenFolderOnComplete?.IsChecked == true;
                    int tabIndex = session.ProgressTabIndex;

                    RemoveLiveDownloadView(rec.Id, LiveSurface.Modal);
                    var content = BuildDownloadProgressContent(session);
                    win.Content = content;
                    RegisterDownloadCaptionRegions(win, content, session);

                    if (session.RenameBox is not null)
                    {
                        session.RenameBox.Text = rename;
                        if (renameFocused)
                            session.RenameBox.Focus(FocusState.Programmatic);
                    }
                    if (session.OpenFileOnComplete is not null)
                        session.OpenFileOnComplete.IsChecked = openFile;
                    if (session.OpenFolderOnComplete is not null)
                        session.OpenFolderOnComplete.IsChecked = openFolder;
                    if (detailsVisible && session.DetailsPanel is not null && session.DetailsButton is not null)
                    {
                        session.DetailsPanel.Visibility = Visibility.Visible;
                        SetDownloadButtonText(session.DetailsButton, "<< Hide details");
                    }
                    session.SelectProgressTab?.Invoke(tabIndex);
                }
            }
            catch (Exception ex) { LogDownloadUiFailure("theme-refresh", ex); }
        }
    }

    private int ClientWidth(IntPtr hwnd) =>
        GetClientRect(hwnd, out var r) ? Math.Max(1, r.Right - r.Left) : -1;

    private int ClientHeight(IntPtr hwnd) =>
        GetClientRect(hwnd, out var r) ? Math.Max(1, r.Bottom - r.Top) : -1;

    private void ScheduleFitDownloadModalHeight(DownloadModalSession session)
    {
        try
        {
            session.Window?.DispatcherQueue.TryEnqueue(
                () => FitDownloadModalWindowHeight(session));
        }
        catch { }
    }

    // Sizes the window client height to header + body + footer natural
    // heights (no empty gap above the footer), keeping the outer
    // (frame-inclusive) height clamped to the work area and recentered
    // vertically on the main window. An explicit overrideDip is used
    // for transient expansions (progress details) without rebasing.
    private void FitDownloadModalWindowHeight(DownloadModalSession session, double? overrideDip = null)
    {
        var win = session.Window;
        if (win is null) return;
        try
        {
            double dip = overrideDip ?? (
                (session.FitHeaderElement?.DesiredSize.Height ?? DownloadModalHeaderDip + 1) +
                (session.FitBodyElement?.DesiredSize.Height ?? 0) +
                (session.FitFooterElement?.DesiredSize.Height ?? 0));
            if (dip <= 0) return;
            if (overrideDip is null)
            {
                // Base excludes the transient details expansion so later
                // details toggles measure from the plain content height.
                double detailsExtra = session.DetailsVisible && session.DetailsPanel is not null
                    ? session.DetailsPanel.DesiredSize.Height + 12 : 0;
                session.FitBaseHeightDip = Math.Max(0, dip - detailsExtra);
            }
            session.FitHeightDip = dip;

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var appWin = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            double scale = (win.Content as FrameworkElement)?.XamlRoot?.RasterizationScale
                ?? RootGrid.XamlRoot?.RasterizationScale ?? 1;
            if (scale <= 0) scale = 1;
            int desiredClientH = (int)Math.Round(dip * scale);
            int clientH = ClientHeight(hwnd);
            int frameH = clientH > 0 ? Math.Max(0, appWin.Size.Height - clientH) : 0;
            int targetH = desiredClientH + frameH;

            int workY = appWin.Position.Y, workHeight = 0;
            bool hasWork = false;
            try
            {
                int cx = AppWin.Position.X + AppWin.Size.Width / 2;
                int cy = AppWin.Position.Y + AppWin.Size.Height / 2;
                foreach (var area in DisplayArea.FindAll())
                {
                    var work = area.WorkArea;
                    if (cx < work.X || cx >= work.X + work.Width || cy < work.Y || cy >= work.Y + work.Height) continue;
                    hasWork = true;
                    workY = work.Y;
                    workHeight = work.Height;
                    break;
                }
            }
            catch { }
            if (hasWork) targetH = Math.Min(targetH, workHeight);

            int newY = AppWin.Position.Y + Math.Max(0, (AppWin.Size.Height - targetH) / 2);
            if (hasWork)
                newY = Math.Clamp(newY, workY, Math.Max(workY, workY + workHeight - targetH));
            if (targetH != appWin.Size.Height || newY != appWin.Position.Y)
                appWin.MoveAndResize(new Windows.Graphics.RectInt32(appWin.Position.X, newY, appWin.Size.Width, targetH));
        }
        catch { }
    }

    /* --------------------------------------------------------------- window chrome */

    private Window CreateDownloadModalWindow(FrameworkElement content, string title)
    {
        var win = new Window { Title = title };
        // Same whole-window direction as the main shell (RTL in Arabic).
        content.FlowDirection = Localizer.ShellFlowDirection;
        win.Content = content;
        _downloadModalWindows.Add(win);
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var modalAppWin = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            if (modalAppWin.Presenter is OverlappedPresenter presenter)
            {
                // Fixed size: no resize grips and no maximize, and no
                // standard Windows caption buttons (border stays);
                // minimize stays available via the caption button.
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = true;
                modalAppWin.TitleBar.ExtendsContentIntoTitleBar = true;
                presenter.SetBorderAndTitleBar(true, false);
            }
            var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1;
            if (scale <= 0) scale = 1;
            int w = (int)Math.Round(DownloadModalWidthDip * scale);
            int h = (int)Math.Round(DownloadModalHeightDip * scale);
            var mainPos = AppWin.Position;
            var mainSize = AppWin.Size;
            int x = mainPos.X + Math.Max(0, (mainSize.Width - w) / 2);
            int y = mainPos.Y + Math.Max(0, (mainSize.Height - h) / 2);
            int workX = x, workY = y, workWidth = 0, workHeight = 0;
            bool hasWork = false;
            try
            {
                int cx = mainPos.X + mainSize.Width / 2;
                int cy = mainPos.Y + mainSize.Height / 2;
                foreach (var area in DisplayArea.FindAll())
                {
                    var work = area.WorkArea;
                    if (cx < work.X || cx >= work.X + work.Width || cy < work.Y || cy >= work.Y + work.Height) continue;
                    workX = work.X;
                    workY = work.Y;
                    workWidth = work.Width;
                    workHeight = work.Height;
                    hasWork = true;
                    x = Math.Clamp(x, work.X, Math.Max(work.X, work.X + work.Width - w));
                    y = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - h));
                    break;
                }
            }
            catch { }
            modalAppWin.MoveAndResize(new Windows.Graphics.RectInt32(x, y, w, h));
            // The outer rect includes the window borders, so the client
            // area ends up smaller than w×h and fixed content is clipped
            // at the right/bottom edges (caption X, footer Cancel).
            // Grow the outer rect by the measured frame deficit so the
            // client is exactly w×h, then re-clamp inside the work area.
            try
            {
                int clientW = ClientWidth(hwnd);
                int clientH = ClientHeight(hwnd);
                int dW = clientW > 0 ? w - clientW : 0;
                int dH = clientH > 0 ? h - clientH : 0;
                if (dW > 0 || dH > 0)
                {
                    int ow = w + dW, oh = h + dH;
                    if (hasWork)
                    {
                        x = Math.Clamp(x, workX, Math.Max(workX, workX + workWidth - ow));
                        y = Math.Clamp(y, workY, Math.Max(workY, workY + workHeight - oh));
                    }
                    modalAppWin.MoveAndResize(new Windows.Graphics.RectInt32(x, y, ow, oh));
                }
            }
            catch { }
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "browser.ico");
            if (System.IO.File.Exists(iconPath)) modalAppWin.SetIcon(iconPath);
        }
        catch { }
        return win;
    }

    // Native drag: the fixed header strip is the caption region (system
    // moves the window), the X button is passthrough so clicks land on it.
    private void RegisterDownloadCaptionRegions(Window win, FrameworkElement root, DownloadModalSession session)
    {
        void Apply()
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
                var modalAppWin = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
                var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(modalAppWin.Id);
                var scale = root.XamlRoot?.RasterizationScale ?? 1;
                if (scale <= 0) scale = 1;
                int widthPx = Math.Max(modalAppWin.Size.Width, 0);
                int headerPx = (int)Math.Round(DownloadModalHeaderDip * scale);
                source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption,
                    new[] { new Windows.Graphics.RectInt32(0, 0, widthPx, headerPx) });
                var passthrough = new List<Windows.Graphics.RectInt32>();
                FrameworkElement? closeBtn = session.HeaderCaptionPanel is not null
                    ? (FrameworkElement)session.HeaderCaptionPanel
                    : session.HeaderCloseButton;
                if (closeBtn is not null && closeBtn.ActualWidth > 0 && closeBtn.ActualHeight > 0)
                {
                    var bounds = closeBtn.TransformToVisual(root)
                        .TransformBounds(new Windows.Foundation.Rect(0, 0, closeBtn.ActualWidth, closeBtn.ActualHeight));
                    int bx = Math.Clamp((int)Math.Round(bounds.X * scale), 0, widthPx);
                    int by = Math.Clamp((int)Math.Round(bounds.Y * scale), 0, headerPx);
                    int bw = Math.Clamp((int)Math.Round(bounds.Width * scale), 0, Math.Max(0, widthPx - bx));
                    int bh = Math.Clamp((int)Math.Round(bounds.Height * scale), 0, Math.Max(0, headerPx - by));
                    if (bw > 0 && bh > 0)
                        passthrough.Add(new Windows.Graphics.RectInt32(bx, by, bw, bh));
                }
                source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, passthrough.ToArray());
            }
            catch { }
        }
        root.Loaded += (_, _) => Apply();
        win.DispatcherQueue.TryEnqueue(Apply);
    }

    /* --------------------------------------------------------------- shared builders */

    // Dialog-shaped header (see Dialog/DialogWindow.xaml): small icon,
    // display-font title on the title-bar brush, and square transparent
    // caption buttons (Tray / Minimize / Close) at the right edge.
    private Grid BuildDownloadModalHeader(DownloadModalSession session, string title, Action onClose, out TextBlock titleText)
    {
        var header = new Grid
        {
            Height = DownloadModalHeaderDip,
            Padding = new Thickness(12, 0, 0, 0),
            Background = Pal.Header,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = UiFactory.Icon(Glyphs.Download, 18, Pal.TitleBarForeground);
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(icon);

        titleText = UiFactory.Text(title, 13.5, Pal.TitleBarForeground, UiWeight.SemiBold, trim: true);
        var displayFont = Application.Current.Resources["MailFontDisplay"] as FontFamily;
        if (displayFont is not null) titleText.FontFamily = displayFont;
        titleText.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(titleText, title);
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        Button CaptionButton(string glyph, double fontSize, string label, Action onClick)
        {
            var btn = new Button
            {
                Width = 46,
                Height = DownloadModalHeaderDip,
                Background = Pal.Transparent,
                BorderBrush = Pal.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(0),
                Content = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = fontSize,
                    Foreground = Pal.TitleBarForeground,
                },
            };
            btn.Resources["ButtonBackgroundPointerOver"] = Pal.TabHover;
            btn.Resources["ButtonBackgroundPressed"] = Pal.TabHover;
            AutomationProperties.SetName(btn, label);
            ToolTipService.SetToolTip(btn, label);
            btn.Click += (_, _) => onClick();
            return btn;
        }

        var captionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        captionPanel.Children.Add(CaptionButton("\uE8A7", 13, "Send to Tray",
            () => SendDownloadWindowToTray(session)));
        captionPanel.Children.Add(CaptionButton("\uE921", 12, "Minimize",
            () => MinimizeDownloadWindow(session)));
        var closeBtn = CaptionButton("\uE8BB", 11, "Close", onClose);
        closeBtn.Resources["ButtonBackgroundPointerOver"] = Pal.Brush("#E7000F");
        closeBtn.Resources["ButtonBackgroundPressed"] = Pal.Brush("#E7000F");
        closeBtn.Resources["ButtonForegroundPointerOver"] = Pal.White;
        session.HeaderCloseButton = closeBtn;
        session.HeaderCaptionPanel = captionPanel;
        captionPanel.Children.Add(closeBtn);
        Grid.SetColumn(captionPanel, 2);
        header.Children.Add(captionPanel);
        ToolTipService.SetToolTip(header, "Drag to move");
        return header;
    }

    private void MinimizeDownloadWindow(DownloadModalSession session)
    {
        try
        {
            if (session.Window is null) return;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(session.Window);
            var appWin = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            (appWin.Presenter as OverlappedPresenter)?.Minimize();
        }
        catch { }
    }

    private void SendDownloadWindowToTray(DownloadModalSession session)
    {
        try
        {
            if (session.Window is null) return;
            var win = session.Window;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(win);
            var appWin = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "browser.ico");
            session.TrayIcon ??= new NotifyIconHelper(hwnd, win.Title, iconPath,
                () => RestoreDownloadWindowFromTray(session));
            session.TrayIcon.Show();
            appWin.Hide();
        }
        catch { }
    }

    private void RestoreDownloadWindowFromTray(DownloadModalSession session)
    {
        try
        {
            session.Window?.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (session.Window is null) return;
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(session.Window);
                    var appWin = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
                    appWin.Show();
                    (appWin.Presenter as OverlappedPresenter)?.Restore();
                    session.Window.Activate();
                }
                catch { }
            });
        }
        catch { }
    }

    private static void SetDownloadButtonText(Button button, string text)
    {
        if (button.Content is TextBlock label) label.Text = text;
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    // Flat footer button matching the app button styles (36px tall,
    // 6px corners, minimum width 88 — see Mail*ButtonStyle in App.xaml).
    private Button DownloadModalButton(string text, bool primary, double width, Action onClick)
    {
        var btn = new Button
        {
            Content = UiFactory.Text(text, 13, primary ? Pal.OnAccent : Pal.Ink, UiWeight.Medium),
            Height = 36,
            Padding = new Thickness(14, 0, 14, 0),
            CornerRadius = new CornerRadius(6),
            Background = primary ? Pal.Accent : Pal.Omnibox,
            BorderBrush = primary ? Pal.Accent : Pal.Line,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        if (width > 0) btn.Width = width;
        else btn.MinWidth = 88;
        btn.Resources["ButtonBackgroundPointerOver"] = primary ? Pal.AccentHover : Pal.Hover;
        btn.Resources["ButtonBackgroundPressed"] = primary ? Pal.Accent : Pal.HoverStrong;
        btn.Resources["ButtonForegroundPointerOver"] = primary ? Pal.OnAccent : Pal.Ink;
        btn.Resources["ButtonForegroundPressed"] = primary ? Pal.OnAccent : Pal.Ink;
        AutomationProperties.SetName(btn, text);
        ToolTipService.SetToolTip(btn, text);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private TextBox DownloadTextBox(string text, string placeholder = "", bool readOnly = false)
    {
        return new AppTextBox
        {
            Text = text,
            PlaceholderText = placeholder,
            IsReadOnly = readOnly,
            MinHeight = 36,
            CornerRadius = new CornerRadius(8),
            BorderBrush = Pal.Line,
            Background = Pal.Omnibox,
            Foreground = Pal.Ink,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
    }

    private Grid DownloadFieldRow(string label, FrameworkElement control, double labelWidth = 118)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var caption = UiFactory.Text(label, 13, Pal.Ink, UiWeight.Medium);
        caption.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(caption);
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    /* --------------------------------------------------------------- info window */

    private FrameworkElement BuildDownloadInfoContent(DownloadModalSession session)
    {
        var pending = session.Pending!;
        var root = new Grid
        {
            Background = Pal.Brush(Pal.Dark ? "#35363A" : "#FFFFFF"),
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape) { e.Handled = true; CancelDownloadInfo(session); }
        };

        var header = BuildDownloadModalHeader(session, "Download Manager", () => CancelDownloadInfo(session), out _);
        var headerBlock = new StackPanel();
        headerBlock.Children.Add(header);
        headerBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        Grid.SetRow(headerBlock, 0);
        root.Children.Add(headerBlock);

        /* ----- fields (left) ----- */
        var fields = new StackPanel { Spacing = 10, Padding = new Thickness(20, 18, 8, 18) };

        var urlBox = DownloadTextBox(pending.Url, "https://example.com/file.zip");
        AutomationProperties.SetName(urlBox, "URL");
        session.UrlBox = urlBox;
        fields.Children.Add(DownloadFieldRow("URL", urlBox));

        var categoryCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 36,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Omnibox,
            BorderBrush = Pal.Line,
            Foreground = Pal.Ink,
        };
        AutomationProperties.SetName(categoryCombo, "Category");
        ToolTipService.SetToolTip(categoryCombo, "Category");
        foreach (string category in _downloadCategories)
            categoryCombo.Items.Add(new ComboBoxItem { Content = Localizer.T(category), Tag = category });
        categoryCombo.SelectedIndex = 0;
        session.CategoryCombo = categoryCombo;
        var addCategoryBtn = DownloadModalButton("+", false, 42, () => _ = AddDownloadCategoryAsync(session));
        var categoryRow = new Grid { ColumnSpacing = 8 };
        categoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        categoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        categoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var categoryLabel = UiFactory.Text("Category", 13, Pal.Ink, UiWeight.Medium);
        categoryLabel.VerticalAlignment = VerticalAlignment.Center;
        categoryRow.Children.Add(categoryLabel);
        Grid.SetColumn(categoryCombo, 1);
        categoryRow.Children.Add(categoryCombo);
        Grid.SetColumn(addCategoryBtn, 2);
        categoryRow.Children.Add(addCategoryBtn);
        fields.Children.Add(categoryRow);

        // Initial folder: a remembered "General" path wins over the
        // configured downloads folder.
        string initialFolder = pending.Folder;
        bool rememberedGeneral = _downloadCategoryPaths.TryGetValue("General", out var rememberedFolder);
        if (rememberedGeneral) initialFolder = rememberedFolder!;
        var folderBox = DownloadTextBox(initialFolder);
        AutomationProperties.SetName(folderBox, "Save to");
        session.FolderBox = folderBox;
        var browseBtn = DownloadModalButton("...", false, 44, () => _ = BrowseDownloadFolderAsync(session));
        // "..." alone explains nothing: name it for tooltips/accessibility.
        AutomationProperties.SetName(browseBtn, "Browse");
        ToolTipService.SetToolTip(browseBtn, Localizer.T("Browse"));
        var saveRow = new Grid { ColumnSpacing = 8 };
        saveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        saveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        saveRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var saveLabel = UiFactory.Text("Save to", 13, Pal.Ink, UiWeight.Medium);
        saveLabel.VerticalAlignment = VerticalAlignment.Center;
        saveRow.Children.Add(saveLabel);
        Grid.SetColumn(folderBox, 1);
        saveRow.Children.Add(folderBox);
        Grid.SetColumn(browseBtn, 2);
        saveRow.Children.Add(browseBtn);
        fields.Children.Add(saveRow);

        var fileNameBox = DownloadTextBox(pending.FileName);
        AutomationProperties.SetName(fileNameBox, "File name");
        session.FileNameBox = fileNameBox;
        fields.Children.Add(DownloadFieldRow("File name", fileNameBox));
        fileNameBox.TextChanged += (_, _) =>
        {
            if (!session.SuppressFileNameDirty) session.FileNameEdited = true;
        };

        var rememberCheck = new CheckBox
        {
            FontSize = 13,
            Foreground = Pal.Ink,
            IsChecked = rememberedGeneral,
        };
        AutomationProperties.SetName(rememberCheck, "Remember this path");
        session.RememberCheck = rememberCheck;
        var rememberedPathBox = DownloadTextBox(initialFolder, "", readOnly: true);
        rememberedPathBox.IsEnabled = false;
        AutomationProperties.SetName(rememberedPathBox, "Remembered path");
        session.RememberedPathBox = rememberedPathBox;
        var rememberStack = new StackPanel { Spacing = 6 };
        rememberStack.Children.Add(rememberCheck);
        rememberStack.Children.Add(rememberedPathBox);
        fields.Children.Add(DownloadFieldRow("", rememberStack));

        // Canonical (English) category name behind the localized display
        // text, so the remembered-path dictionary keys stay stable in
        // both UI languages.
        string CurrentCategory() =>
            (categoryCombo.SelectedItem as ComboBoxItem)?.Tag as string
            ?? categoryCombo.SelectedItem?.ToString() ?? "General";
        void RefreshRememberLabel() =>
            rememberCheck.Content = Localizer.F("Remember this path for \"{0}\" category", CurrentCategory());
        RefreshRememberLabel();

        categoryCombo.SelectionChanged += (_, _) =>
        {
            RefreshRememberLabel();
            string category = CurrentCategory();
            if (_downloadCategoryPaths.TryGetValue(category, out var path))
            {
                rememberCheck.IsChecked = true;
                folderBox.Text = path;
                rememberedPathBox.Text = path;
            }
            else
            {
                rememberCheck.IsChecked = false;
                rememberedPathBox.Text = folderBox.Text;
            }
        };
        rememberCheck.Checked += (_, _) =>
        {
            _downloadCategoryPaths[CurrentCategory()] = folderBox.Text.Trim();
            rememberedPathBox.Text = folderBox.Text;
        };
        rememberCheck.Unchecked += (_, _) =>
        {
            _downloadCategoryPaths.Remove(CurrentCategory());
            rememberedPathBox.Text = folderBox.Text;
        };

        folderBox.TextChanged += (_, _) =>
        {
            RefreshDownloadFreeSpace(session);
            if (rememberCheck.IsChecked == true)
            {
                _downloadCategoryPaths[CurrentCategory()] = folderBox.Text.Trim();
                rememberedPathBox.Text = folderBox.Text;
            }
        };

        var descriptionBox = DownloadTextBox("");
        AutomationProperties.SetName(descriptionBox, "Description");
        session.DescriptionBox = descriptionBox;
        fields.Children.Add(DownloadFieldRow("Description", descriptionBox));

        var serverText = new TextBlock
        {
            FontSize = 13,
            Foreground = Pal.Ink,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(serverText, "Server");
        session.ServerText = serverText;
        void RefreshServerLabel()
        {
            string host = "";
            if (Uri.TryCreate(urlBox.Text?.Trim(), UriKind.Absolute, out var uri) && uri is not null)
                host = uri.Host;
            serverText.Text = host;
            ToolTipService.SetToolTip(serverText, host.Length > 0 ? host : "Server");
        }
        urlBox.TextChanged += (_, _) =>
        {
            RefreshServerLabel();
            ScheduleDownloadProbe(session);
        };
        RefreshServerLabel();
        fields.Children.Add(DownloadFieldRow("Server", serverText));

        var errorText = new TextBlock
        {
            FontSize = 13,
            Foreground = Pal.Danger,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        session.ErrorText = errorText;
        fields.Children.Add(errorText);

        /* ----- rail (right): icon, probed size, free space, preview ----- */
        var sizeText = new TextBlock
        {
            FontSize = 13,
            Foreground = Pal.Ink,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        session.SizeText = sizeText;
        var rail = new StackPanel { Width = 150, Spacing = 10, Padding = new Thickness(6, 18, 20, 18) };
        var railTile = new Border
        {
            Width = 72,
            Height = 72,
            CornerRadius = new CornerRadius(16),
            Background = Pal.Omnibox,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = UiFactory.Icon(Glyphs.Download, 34, Pal.Muted),
        };
        rail.Children.Add(railTile);
        rail.Children.Add(sizeText);
        var railFree = new TextBlock
        {
            FontSize = 12,
            Foreground = Pal.Muted,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        rail.Children.Add(railFree);
        // The free-space line lives in the rail (IDM layout).
        session.FreeText = railFree;
        RefreshDownloadFreeSpace(session);
        var previewBtn = DownloadModalButton("Preview", false, 110, () => { });
        previewBtn.IsEnabled = false;
        previewBtn.HorizontalAlignment = HorizontalAlignment.Center;
        ToolTipService.SetToolTip(previewBtn, Localizer.T("Preview is not available for this file"));
        rail.Children.Add(previewBtn);

        var body = new Grid { ColumnSpacing = 8 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.Children.Add(new ScrollViewer
        {
            Content = fields,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        Grid.SetColumn(rail, 1);
        body.Children.Add(rail);
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        /* ----- footer ----- */
        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        footerButtons.Children.Add(DownloadModalButton("Download Later", false, 150, () =>
        {
            if (session.Decided || !session.InfoActive) return;
            if (session.Pending?.NativeRecord is { } nativeQueued)
            {
                // Already-recorded paused native download: leaving it
                // queued keeps the operation paused for the page's
                // Download Now (StartQueuedDownload resumes it).
                // Apply the chosen folder first so Download Now lands
                // in the same place Start would have used.
                if (!TryApplyNativeFolderChoice(session, nativeQueued)) return;
                session.Decided = true;
                if (nativeQueued.State == "paused") nativeQueued.State = "queued";
                _store.SaveDownload(nativeQueued);
                DeferRefreshDownloadSurfaces();
                CloseDownloadModalWindow(session);
                return;
            }
            if (!TryBuildDownloadRecord(session, queued: true, out var rec) || rec is null) return;
            session.Decided = true;
            _downloads.Insert(0, rec);
            _store.SaveDownload(rec);
            DeferRefreshDownloadSurfaces();
            CloseDownloadModalWindow(session);
        }));
        footerButtons.Children.Add(DownloadModalButton("Start Download", true, 160, () =>
        {
            if (session.Decided || !session.InfoActive) return;
            if (session.Pending?.NativeRecord is { } nativeRec)
            {
                // blob:/data:: apply the folder chosen here (the
                // finished file is moved there on completion — see
                // TryApplyNativeFolderChoice). An invalid folder keeps
                // this window open with an error.
                if (!TryApplyNativeFolderChoice(session, nativeRec)) return;
                // Confirming swaps this window to the progress view and
                // resumes the operation (unless it already settled).
                session.Decided = true;
                session.Record = nativeRec;
                var nativeProgressContent = BuildDownloadProgressContent(session);
                var nativeModalWin = session.Window!;
                nativeModalWin.Content = nativeProgressContent;
                try { nativeModalWin.Title = nativeRec.FileName; } catch { }
                _downloadProgressWindows[nativeRec.Id] = nativeModalWin;
                RegisterDownloadCaptionRegions(nativeModalWin, nativeProgressContent, session);
                session.InfoActive = false;
                _downloadInfoOpen = false;
                if (_nativeDownloads.TryGetValue(nativeRec.Id, out var nativeOp))
                {
                    nativeRec.State = "inProgress";
                    nativeRec.Error = null;
                    _store.SaveDownload(nativeRec);
                    try { nativeOp.Resume(); } catch { }
                }
                ShowNextDownloadInfoModal();
                return;
            }
            if (!TryBuildDownloadRecord(session, queued: false, out var rec) || rec is null) return;
            session.Decided = true;
            session.Record = rec;
            _downloads.Insert(0, rec);
            _store.SaveDownload(rec);
            // Same window, progress content: the engine handoff (site
            // cookies collected first) runs after the progress view is up.
            var progressContent = BuildDownloadProgressContent(session);
            var modalWin = session.Window!;
            modalWin.Content = progressContent;
            try { modalWin.Title = rec.FileName; } catch { }
            _downloadProgressWindows[rec.Id] = modalWin;
            RegisterDownloadCaptionRegions(modalWin, progressContent, session);
            session.InfoActive = false;
            _downloadInfoOpen = false;
            _ = StartEngineHandoffAsync(rec, session.Pending?.Core, rec.Url);
            ShowNextDownloadInfoModal();
        }));
        footerButtons.Children.Add(DownloadModalButton("Cancel", false, 120, () => CancelDownloadInfo(session)));
        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(footerButtons, 1);
        footer.Children.Add(footerButtons);
        var footerBlock = new Border
        {
            Background = Pal.Brush(Pal.Dark ? "#202124" : "#F8FAFC"),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 12, 16, 12),
            Child = footer,
        };
        Grid.SetRow(footerBlock, 2);
        root.Children.Add(footerBlock);

        session.FitHeaderElement = headerBlock;
        session.FitBodyElement = fields;
        session.FitFooterElement = footerBlock;
        root.Loaded += (_, _) => ScheduleFitDownloadModalHeight(session);

        if (pending.NativeRecord is not null)
        {
            // blob:/data: content exists only in the page session and
            // Chromium fixed the destination path when it created the
            // download (the operation's ResultFilePath is get-only), so
            // URL/name/category stay display-only — but the FOLDER is
            // editable: Start points the record at the chosen folder
            // and the finished file is moved there on completion (see
            // the Start handler and OnNativeDownloadStateChanged).
            // There is also no size to probe for a blob.
            urlBox.IsReadOnly = true;
            fileNameBox.IsReadOnly = true;
            categoryCombo.IsEnabled = false;
            addCategoryBtn.IsEnabled = false;
            sizeText.Text = Localizer.T("Unknown size");
        }

        Localizer.Apply(root);
        return root;
    }

    private void ShowDownloadInfoError(DownloadModalSession session, string message)
    {
        if (session.ErrorText is null) return;
        session.ErrorText.Text = message;
        session.ErrorText.Visibility = Visibility.Visible;
        // The error row grows the body: refit the window height.
        session.Window?.DispatcherQueue.TryEnqueue(
            () => FitDownloadModalWindowHeight(session));
    }

    private void ApplyRememberedCategoryPath(DownloadModalSession session, string folder)
    {
        if (session.RememberCheck?.IsChecked != true || session.CategoryCombo is null) return;
        string category = (session.CategoryCombo.SelectedItem as ComboBoxItem)?.Tag as string
            ?? session.CategoryCombo.SelectedItem?.ToString() ?? "General";
        _downloadCategoryPaths[category] = folder;
    }

    // blob:/data: folder choice from the Download Manager window.
    // Chromium fixed the operation's path at DownloadStarting (its
    // ResultFilePath is get-only), so the folder here cannot redirect
    // the paused operation itself: point the RECORD at the chosen
    // folder (unique-ified) and OnNativeDownloadStateChanged moves
    // the finished file there on completion. An invalid folder shows
    // the info error and returns false so Start/Download Later keep
    // the window open, like TryBuildDownloadRecord for http(s).
    private bool TryApplyNativeFolderChoice(DownloadModalSession session, DownloadRecord nativeRec)
    {
        string wantedFolder = session.FolderBox?.Text?.Trim() ?? "";
        try
        {
            if (wantedFolder.Length == 0) throw new IOException("Empty folder.");
            Directory.CreateDirectory(wantedFolder);
            string wantedPath = Path.GetFullPath(Path.Combine(wantedFolder, nativeRec.FileName));
            if (!string.Equals(wantedPath,
                    Path.GetFullPath(nativeRec.ResultFilePath), StringComparison.OrdinalIgnoreCase))
            {
                string unique = MakeUniqueFileName(wantedFolder, nativeRec.FileName);
                nativeRec.FileName = unique;
                nativeRec.ResultFilePath = Path.Combine(wantedFolder, unique);
                _store.SaveDownload(nativeRec);
            }
        }
        catch
        {
            ShowDownloadInfoError(session, Localizer.T("Invalid folder path."));
            return false;
        }
        ApplyRememberedCategoryPath(session, wantedFolder);
        return true;
    }

    private bool TryBuildDownloadRecord(DownloadModalSession session, bool queued, out DownloadRecord? rec)
    {
        rec = null;
        string url = session.UrlBox?.Text?.Trim() ?? "";
        if (!IsHttpUrl(url))
        {
            ShowDownloadInfoError(session, Localizer.T("Paste a direct http(s) download link."));
            return false;
        }
        string folder = session.FolderBox?.Text?.Trim() ?? "";
        if (folder.Length == 0)
        {
            ShowDownloadInfoError(session, Localizer.T("Invalid folder path."));
            return false;
        }
        try { Directory.CreateDirectory(folder); }
        catch
        {
            ShowDownloadInfoError(session, Localizer.T("Invalid folder path."));
            return false;
        }
        string rawName = session.FileNameBox?.Text?.Trim() ?? "";
        string name = SanitizeDownloadFileName(rawName);
        if (name == "download" && rawName.Length == 0 &&
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri is not null)
            name = SanitizeDownloadFileName(Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath) ?? ""));
        var unique = MakeUniqueFileName(folder, name);
        ApplyRememberedCategoryPath(session, folder);
        if (session.ErrorText is not null) session.ErrorText.Visibility = Visibility.Collapsed;
        rec = new DownloadRecord
        {
            Id = AppStore.NewId(),
            FileName = unique,
            Url = url,
            ResultFilePath = Path.Combine(folder, unique),
            Source = "engine",
            State = queued ? "queued" : "inProgress",
            TotalBytes = session.ProbedTotal,
        };
        return true;
    }

    private void RefreshDownloadFreeSpace(DownloadModalSession session)
    {
        if (session.FreeText is null || session.FolderBox is null) return;
        try
        {
            string? pathRoot = Path.GetPathRoot(Path.GetFullPath(session.FolderBox.Text.Trim()));
            session.FreeText.Text = !string.IsNullOrEmpty(pathRoot)
                ? Localizer.F("Free: {0}", FormatBytes(new DriveInfo(pathRoot).AvailableFreeSpace))
                : "";
        }
        catch { session.FreeText.Text = ""; }
    }

    private async Task BrowseDownloadFolderAsync(DownloadModalSession session)
    {
        try
        {
            var picker = new FolderPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            var owner = session.Window is not null
                ? WinRT.Interop.WindowNative.GetWindowHandle(session.Window)
                : Hwnd;
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null && session.FolderBox is not null)
                session.FolderBox.Text = folder.Path;
        }
        catch (Exception ex)
        {
            // A picker that fails silently looks like a dead button.
            LogDownloadUiFailure("folder-picker", ex);
        }
    }

    private async Task AddDownloadCategoryAsync(DownloadModalSession session)
    {
        try
        {
            var nameBox = DownloadTextBox("");
            var dialog = new ContentDialog
            {
                Title = Localizer.T("New category"),
                Content = UiFactory.Field(Pal, "Category name", nameBox),
                PrimaryButtonText = Localizer.T("Add"),
                CloseButtonText = Localizer.T("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = (session.Window?.Content as FrameworkElement)?.XamlRoot ?? RootGrid.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            string name = nameBox.Text.Trim();
            if (name.Length == 0 || session.CategoryCombo is null) return;
            if (!_downloadCategories.Contains(name)) _downloadCategories.Add(name);
            ComboBoxItem? item = null;
            foreach (var existing in session.CategoryCombo.Items)
            {
                if (existing is ComboBoxItem ci && string.Equals(ci.Tag as string, name, StringComparison.Ordinal))
                {
                    item = ci;
                    break;
                }
            }
            if (item is null)
            {
                item = new ComboBoxItem { Content = Localizer.T(name), Tag = name };
                session.CategoryCombo.Items.Add(item);
            }
            session.CategoryCombo.SelectedItem = item;
        }
        catch { }
    }

    /* --------------------------------------------------------------- size probe */

    private Microsoft.UI.Dispatching.DispatcherQueue DownloadModalDispatcher(DownloadModalSession session) =>
        (session.Window?.Content as UIElement)?.DispatcherQueue ?? DispatcherQueue;

    private void ScheduleDownloadProbe(DownloadModalSession session)
    {
        int generation = ++session.ProbeGeneration;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(600); } catch { }
            DownloadModalDispatcher(session).TryEnqueue(() =>
            {
                if (generation == session.ProbeGeneration && session.InfoActive)
                    _ = ProbeDownloadInfoAsync(session, generation);
            });
        });
    }

    // One Range 0-0 request (the same probe the engine runs at start):
    // fills the rail's file size and, while the user has not edited the
    // name field, adopts a server-suggested file name. A failed probe
    // simply leaves "Unknown size".
    private async Task ProbeDownloadInfoAsync(DownloadModalSession session, int generation)
    {
        string url = session.UrlBox?.Text?.Trim() ?? "";
        if (!IsHttpUrl(url)) return;
        long? total = null;
        string? dispositionName = null;
        try
        {
            var (headers, userAgent) = await CollectSiteHeadersAsync(session.Pending?.Core, url);
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.All,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var kv in headers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                try { req.Headers.UserAgent.ParseAdd(userAgent); } catch { }
            }
            req.Headers.Range = new RangeHeaderValue(0, 0);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            if (resp.StatusCode == HttpStatusCode.PartialContent)
                total = resp.Content.Headers.ContentRange?.Length;
            else if (resp.StatusCode == HttpStatusCode.OK)
                total = resp.Content.Headers.ContentLength;
            string? dn = resp.Content.Headers.ContentDisposition?.FileName;
            if (!string.IsNullOrWhiteSpace(dn))
                dispositionName = SanitizeDownloadFileName(dn.Trim().Trim('"'));
        }
        catch { return; }

        DownloadModalDispatcher(session).TryEnqueue(() =>
        {
            if (generation != session.ProbeGeneration || !session.InfoActive) return;
            session.ProbedTotal = total;
            if (session.SizeText is not null)
                session.SizeText.Text = total is > 0 ? FormatBytes(total.Value) : Localizer.T("Unknown size");
            if (!string.IsNullOrEmpty(dispositionName) && !session.FileNameEdited &&
                session.FileNameBox is not null &&
                !string.Equals(session.FileNameBox.Text.Trim(), dispositionName, StringComparison.OrdinalIgnoreCase))
            {
                session.SuppressFileNameDirty = true;
                try { session.FileNameBox.Text = dispositionName; }
                finally { session.SuppressFileNameDirty = false; }
            }
        });
    }

    /* --------------------------------------------------------------- progress window */

    private FrameworkElement BuildDownloadProgressContent(DownloadModalSession session)
    {
        var rec = session.Record!;
        var root = new Grid
        {
            Background = Pal.Brush(Pal.Dark ? "#35363A" : "#FFFFFF"),
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape) { e.Handled = true; CloseDownloadModalWindow(session); }
        };

        var header = BuildDownloadModalHeader(session, rec.FileName, () => CloseDownloadModalWindow(session), out var titleText);
        session.TitleText = titleText;
        var headerBlock = new StackPanel();
        headerBlock.Children.Add(header);
        headerBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        Grid.SetRow(headerBlock, 0);
        root.Children.Add(headerBlock);

        var body = new StackPanel { Spacing = 12, Padding = new Thickness(20, 18, 20, 18) };

        // Tabs: Download status (live) / Options on completion — the
        // status panel is live; the completion checkboxes really open
        // the file/folder when the download finishes.
        var tabButtons = new List<Button>();
        var tabsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (string tabText in new[] { "Download status", "Options on completion" })
        {
            var tabLabel = UiFactory.Text(tabText, 12, Pal.Ink, UiWeight.Medium);
            var tabBtn = new Button
            {
                Content = tabLabel,
                MinWidth = 132,
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(8),
                Background = Pal.Omnibox,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(tabBtn, tabText);
            ToolTipService.SetToolTip(tabBtn, tabText);
            tabButtons.Add(tabBtn);
            tabsRow.Children.Add(tabBtn);
        }
        body.Children.Add(tabsRow);

        Border PanelShell(UIElement child) => new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Pal.Omnibox,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14),
            Child = child,
        };

        Grid ValueRow(string label, TextBlock value)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var caption = UiFactory.Text(label, 13, Pal.Muted, UiWeight.Medium);
            caption.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(caption);
            value.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            return row;
        }
        TextBlock ValueText(string text = "—") => UiFactory.Text(text, 13, Pal.Ink, trim: true);

        var statusPanelBody = new StackPanel { Spacing = 7 };
        var urlText = new TextBlock
        {
            FontSize = 13,
            Foreground = Pal.Ink,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = rec.Url,
        };
        ToolTipService.SetToolTip(urlText, rec.Url);
        statusPanelBody.Children.Add(urlText);
        session.StatusText = ValueText();
        statusPanelBody.Children.Add(ValueRow("Status", session.StatusText));
        session.PSizeText = ValueText();
        statusPanelBody.Children.Add(ValueRow("File size", session.PSizeText));
        session.PDownloadedText = ValueText();
        statusPanelBody.Children.Add(ValueRow("Downloaded", session.PDownloadedText));
        session.PRateText = ValueText();
        statusPanelBody.Children.Add(ValueRow("Transfer rate", session.PRateText));
        session.PEtaText = ValueText();
        statusPanelBody.Children.Add(ValueRow("Time left", session.PEtaText));
        session.PResumeText = ValueText();
        statusPanelBody.Children.Add(ValueRow("Resume capability", session.PResumeText));
        session.PServerText = ValueText();
        statusPanelBody.Children.Add(ValueRow("Server", session.PServerText));

        var renameBox = DownloadTextBox(rec.FileName);
        AutomationProperties.SetName(renameBox, "Rename");
        renameBox.GotFocus += (_, _) => session.RenameFocused = true;
        renameBox.LostFocus += (_, _) => session.RenameFocused = false;
        session.RenameBox = renameBox;
        var renameRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        renameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        renameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        renameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var renameLabel = UiFactory.Text("Rename", 13, Pal.Muted, UiWeight.Medium);
        renameLabel.VerticalAlignment = VerticalAlignment.Center;
        renameRow.Children.Add(renameLabel);
        Grid.SetColumn(renameBox, 1);
        renameRow.Children.Add(renameBox);
        var confirmBtn = DownloadModalButton("Confirm", false, 92, () => ApplyDownloadRename(session));
        Grid.SetColumn(confirmBtn, 2);
        renameRow.Children.Add(confirmBtn);
        statusPanelBody.Children.Add(renameRow);
        var statusPanel = PanelShell(statusPanelBody);
        body.Children.Add(statusPanel);

        var optionsBody = new StackPanel { Spacing = 8 };
        var openFileCheck = new CheckBox
        {
            Content = "Open the file when the download finishes",
            FontSize = 13,
            Foreground = Pal.Ink,
        };
        AutomationProperties.SetName(openFileCheck, "Open the file when the download finishes");
        session.OpenFileOnComplete = openFileCheck;
        optionsBody.Children.Add(openFileCheck);
        var openFolderCheck = new CheckBox
        {
            Content = "Open the folder when the download finishes",
            FontSize = 13,
            Foreground = Pal.Ink,
        };
        AutomationProperties.SetName(openFolderCheck, "Open the folder when the download finishes");
        session.OpenFolderOnComplete = openFolderCheck;
        optionsBody.Children.Add(openFolderCheck);
        var optionsPanel = PanelShell(optionsBody);
        optionsPanel.Visibility = Visibility.Collapsed;
        body.Children.Add(optionsPanel);

        void SelectTab(int index)
        {
            session.ProgressTabIndex = index;
            var panels = new[] { statusPanel, optionsPanel };
            for (int i = 0; i < tabButtons.Count; i++)
            {
                bool selected = i == index;
                tabButtons[i].Background = selected ? Pal.Accent : Pal.Omnibox;
                tabButtons[i].BorderBrush = selected ? Pal.Accent : Pal.LineSoft;
                if (tabButtons[i].Content is TextBlock label)
                    label.Foreground = selected ? Pal.OnAccent : Pal.Ink;
                if (i < panels.Length)
                    panels[i].Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        session.SelectProgressTab = SelectTab;
        for (int i = 0; i < tabButtons.Count; i++)
        {
            int capturedIndex = i;
            tabButtons[i].Click += (_, _) => SelectTab(capturedIndex);
        }
        SelectTab(0);

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 12,
            Foreground = Pal.Accent,
            Background = Pal.LineSoft,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(bar, "Download progress");
        session.Bar = bar;
        var percentText = UiFactory.Text("", 12, Pal.Muted);
        percentText.Width = 52;
        percentText.TextAlignment = TextAlignment.Right;
        percentText.VerticalAlignment = VerticalAlignment.Center;
        session.PercentText = percentText;
        var progressRow = new Grid { ColumnSpacing = 10 };
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progressRow.Children.Add(bar);
        Grid.SetColumn(percentText, 1);
        progressRow.Children.Add(percentText);
        body.Children.Add(progressRow);

        var detailsText = new TextBlock
        {
            FontSize = 12,
            Foreground = Pal.Muted,
            TextWrapping = TextWrapping.Wrap,
        };
        session.DetailsText = detailsText;
        var detailsPanel = PanelShell(detailsText);
        detailsPanel.Visibility = Visibility.Collapsed;
        session.DetailsPanel = detailsPanel;
        body.Children.Add(detailsPanel);

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var detailsBtn = DownloadModalButton("Show details >>", false, 150, () =>
        {
            session.DetailsVisible = !session.DetailsVisible;
            if (session.DetailsPanel is not null)
                session.DetailsPanel.Visibility = session.DetailsVisible ? Visibility.Visible : Visibility.Collapsed;
            if (session.DetailsButton is not null)
                SetDownloadButtonText(session.DetailsButton, session.DetailsVisible ? "<< Hide details" : "Show details >>");
            // Grow/shrink the window with the details panel instead of
            // leaving an empty gap or clipping the panel.
            session.Window?.DispatcherQueue.TryEnqueue(() =>
            {
                double extra = session.DetailsVisible && session.DetailsPanel is not null
                    ? session.DetailsPanel.DesiredSize.Height + 12 : 0;
                FitDownloadModalWindowHeight(session, session.FitBaseHeightDip + extra);
            });
        });
        session.DetailsButton = detailsBtn;
        footer.Children.Add(detailsBtn);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        // Shown only once the download has finished successfully:
        // opens the folder the file was saved to (selecting the file),
        // so the result is reachable without hunting through details.
        var openFolderBtn = DownloadModalButton("Open folder", false, 140, () => OpenDownloadFolder(rec));
        openFolderBtn.Visibility = Visibility.Collapsed;
        session.OpenFolderButton = openFolderBtn;
        rightButtons.Children.Add(openFolderBtn);
        var pauseBtn = DownloadModalButton("Pause", false, 110, () =>
        {
            if (rec.State == "inProgress") PauseDownload(rec);
            else if (rec.State == "paused") ResumeDownload(rec);
        });
        session.PauseButton = pauseBtn;
        rightButtons.Children.Add(pauseBtn);
        var cancelBtn = DownloadModalButton("Cancel", false, 110, () =>
        {
            if (rec.State is "completed" or "cancelled" or "interrupted")
                CloseDownloadModalWindow(session);
            else
                CancelDownload(rec);
        });
        session.CancelButton = cancelBtn;
        rightButtons.Children.Add(cancelBtn);
        Grid.SetColumn(rightButtons, 1);
        footer.Children.Add(rightButtons);
        var footerBlock = new Border
        {
            Background = Pal.Brush(Pal.Dark ? "#202124" : "#F8FAFC"),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 12, 16, 12),
            Child = footer,
        };
        Grid.SetRow(footerBlock, 2);
        root.Children.Add(footerBlock);

        RegisterLiveDownload(rec.Id, LiveSurface.Modal, null, null, null, tick =>
        {
            try { UpdateDownloadProgressModal(session, tick); }
            catch (Exception ex) { LogDownloadUiFailure("progress-modal", ex); }
        });
        UpdateDownloadProgressModal(session, rec);

        session.FitHeaderElement = headerBlock;
        session.FitBodyElement = body;
        session.FitFooterElement = footerBlock;
        root.Loaded += (_, _) => ScheduleFitDownloadModalHeight(session);

        Localizer.Apply(root);
        return root;
    }

    private void ApplyDownloadRename(DownloadModalSession session)
    {
        var rec = session.Record;
        if (rec is null || session.RenameBox is null) return;
        string wanted = SanitizeDownloadFileName(session.RenameBox.Text);
        if (wanted.Length == 0 || string.Equals(wanted, rec.FileName, StringComparison.OrdinalIgnoreCase))
        {
            session.RenameBox.Text = rec.FileName;
            return;
        }
        try
        {
            string folder = Path.GetDirectoryName(rec.ResultFilePath) ?? DownloadsFolderPath();
            string unique = MakeUniqueFileName(folder, wanted);
            string newPath = Path.Combine(folder, unique);
            if (rec.State == "completed" && File.Exists(rec.ResultFilePath))
                File.Move(rec.ResultFilePath, newPath);
            rec.FileName = unique;
            rec.ResultFilePath = newPath;
            _store.SaveDownload(rec);
            session.RenameBox.Text = unique;
            if (session.TitleText is not null) session.TitleText.Text = unique;
            try { if (session.Window is not null) session.Window.Title = unique; } catch { }
            DeferRefreshDownloadSurfaces();
        }
        catch (Exception ex)
        {
            LogDownloadUiFailure("rename", ex);
        }
    }

    private void UpdateDownloadProgressModal(DownloadModalSession session, DownloadRecord rec)
    {
        if (session.LastState != "completed" && rec.State == "completed" && !session.CompletionDone)
        {
            session.CompletionDone = true;
            try
            {
                if (session.OpenFileOnComplete?.IsChecked == true) _ = OpenDownloadedFileGuardedAsync(rec);
                if (session.OpenFolderOnComplete?.IsChecked == true) OpenDownloadFolder(rec);
            }
            catch { }
        }
        session.LastState = rec.State;

        if (session.TitleText is not null && session.TitleText.Text != rec.FileName)
            session.TitleText.Text = rec.FileName;
        try
        {
            if (session.Window is not null && session.Window.Title != rec.FileName)
                session.Window.Title = rec.FileName;
        }
        catch { }

        if (session.StatusText is not null)
        {
            session.StatusText.Text = rec.State switch
            {
                "inProgress" => rec.BytesReceived == 0 && rec.SpeedBps <= 0
                    ? Localizer.T("Connecting...")
                    : Localizer.T("Downloading"),
                "paused" => Localizer.T("Paused"),
                "queued" => Localizer.T("Download later"),
                "completed" => Localizer.T("Downloaded successfully"),
                "cancelled" => Localizer.T("Cancelled"),
                _ => string.IsNullOrEmpty(rec.Error)
                    ? Localizer.T("Failed")
                    : Localizer.F("Failed: {0}", rec.Error),
            };
        }
        if (session.PSizeText is not null)
            session.PSizeText.Text = rec.TotalBytes is > 0 ? FormatBytes(rec.TotalBytes.Value) : "—";
        if (session.PDownloadedText is not null)
            session.PDownloadedText.Text = FormatBytes(rec.BytesReceived);
        if (session.PRateText is not null)
        {
            session.PRateText.Text = rec.State == "inProgress"
                ? rec.SpeedBps > 0 ? FormatSpeed(rec.SpeedBps) : "0 B/s"
                : "—";
        }
        if (session.PEtaText is not null)
        {
            string eta = rec.State == "inProgress" ? FormatEta(rec.EtaSeconds) : "";
            session.PEtaText.Text = eta.Length > 0 ? eta : "—";
        }
        if (session.PResumeText is not null)
            session.PResumeText.Text = rec.TotalBytes is > 0 ? Localizer.T("Yes") : Localizer.T("Unknown");
        string host = Uri.TryCreate(rec.Url, UriKind.Absolute, out var uri) && uri is not null ? uri.Host : "";
        if (session.PServerText is not null)
            session.PServerText.Text = host.Length > 0 ? host : "…";

        double? progress = EffectiveProgress(rec);
        if (session.Bar is not null)
        {
            session.Bar.IsIndeterminate = rec.State == "inProgress" && progress is null;
            if (progress is { } p) session.Bar.Value = p * 100;
        }
        if (session.PercentText is not null)
        {
            session.PercentText.Text = progress is { } pct && rec.State is "inProgress" or "paused"
                ? $"{Math.Round(pct * 100)}%"
                : "";
        }
        if (session.RenameBox is { } renameBox && !session.RenameFocused &&
            !string.Equals(renameBox.Text, rec.FileName, StringComparison.Ordinal))
            renameBox.Text = rec.FileName;
        if (session.StatusText is not null)
            session.StatusText.Foreground = rec.State == "completed" ? Pal.Success : Pal.Ink;
        if (session.OpenFolderButton is not null)
            session.OpenFolderButton.Visibility = rec.State == "completed" ? Visibility.Visible : Visibility.Collapsed;
        if (session.PauseButton is not null)
        {
            bool active = rec.State is "inProgress" or "paused";
            session.PauseButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (active)
                SetDownloadButtonText(session.PauseButton, rec.State == "paused" ? "Resume" : "Pause");
        }
        if (session.CancelButton is not null)
        {
            SetDownloadButtonText(session.CancelButton,
                rec.State is "completed" or "cancelled" or "interrupted" ? "Close" : "Cancel");
        }
        if (session.DetailsText is not null)
        {
            session.DetailsText.Text =
                $"{Localizer.T("Save to")}: {rec.ResultFilePath}\n{Localizer.T("Server")}: {(host.Length > 0 ? host : "…")}";
        }
    }
}
