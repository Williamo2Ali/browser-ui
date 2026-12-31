using System;
using System.IO;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinRT.Interop;
using BrowserUI.Common;

namespace YourNamespace.Controls;

/// <summary>
/// Generic window shell (header / body / footer) sitting next to
/// <see cref="DialogWindow"/>. It carries no dialog semantics: no
/// OK/Cancel results and no built-in footer buttons — the host fills
/// <see cref="BodyContent"/> and <see cref="FooterContent"/> with its
/// own content. Only the header caption buttons (Tray / Minimize /
/// Close) act, on the window chrome itself.
/// Theming: all visuals come from the host app's Mail* theme resources;
/// RequestedTheme defaults to Default and inherits the application's
/// theme (Application.Current.RequestedTheme) live.
/// Tray support reuses <see cref="NotifyIconHelper"/> from
/// DialogWindow.cs (same namespace/assembly).
/// </summary>
public sealed partial class WindowTemplate : Window
{
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly OverlappedPresenter _presenter;

    private NotifyIconHelper? _trayIcon;
    private string? _iconPath;
    private bool _isDisposed;

    public WindowTemplate()
    {
        InitializeComponent();
        // Whole-window direction follows the app language (RTL in Arabic).
        RootGrid.FlowDirection = Localizer.ShellFlowDirection;

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _presenter = _appWindow.Presenter as OverlappedPresenter ?? OverlappedPresenter.CreateForContextMenu();
        _appWindow.SetPresenter(_presenter);

        ExtendsContentIntoTitleBar = true;
        _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

        // بلا محتوى فوتر لا يظهر شريط الفوتر أصلاً
        FooterBorder.Visibility = Visibility.Collapsed;

        // قيم افتراضية (نفس افتراضيات DialogWindow)
        Movable = true;
        Resizable = false;
        ShowMinimizeButton = true;
        ShowTrayButton = true;
        ShowCloseButton = true;

        Activated += OnActivated;
        Closed += OnClosed;

        RootGrid.Loaded += (_, _) =>
        {
            UpdateTitleBarDragRegions();
            UpdateHeaderHoverColors();
        };
        RootGrid.SizeChanged += (_, _) => UpdateTitleBarDragRegions();
        RootGrid.ActualThemeChanged += (_, _) => UpdateHeaderHoverColors();
    }

    // ==================== بارامترات النافذة ====================

    public new string Title
    {
        get => base.Title;
        set
        {
            base.Title = value;
            TitleTextBlock.Text = value;
        }
    }

    /// <summary>
    /// Default = inherit the application theme (live). Assign an
    /// explicit Light/Dark only to opt out of the app theme per window.
    /// </summary>
    public ElementTheme RequestedTheme
    {
        get => RootGrid.RequestedTheme;
        set
        {
            RootGrid.RequestedTheme = value;
            UpdateHeaderHoverColors();
        }
    }

    public object? BodyContent
    {
        get => BodyContentPresenter.Content;
        set => BodyContentPresenter.Content = value;
    }

    /// <summary>محتوى الفوتر الحرّ من المضيف؛ غيابه يخفي شريط الفوتر.</summary>
    public object? FooterContent
    {
        get => FooterContentPresenter.Content;
        set
        {
            FooterContentPresenter.Content = value;
            FooterBorder.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>مسار ملف .ico ليُستخدم لأيقونة النافذة وأيقونة Tray.</summary>
    public string? IconPath
    {
        get => _iconPath;
        set
        {
            _iconPath = value;
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
            {
                _appWindow.SetIcon(value);
                HeaderIcon.Source = new BitmapImage(new Uri(Path.GetFullPath(value)));
                HeaderIcon.Visibility = Visibility.Visible;
                _trayIcon?.UpdateIcon(value);
            }
            else
            {
                HeaderIcon.Visibility = Visibility.Collapsed;
            }
        }
    }

    public bool Movable { get; set; } = true;

    public bool Resizable
    {
        get => _presenter.IsResizable;
        set => _presenter.IsResizable = value;
    }

    public bool ShowMinimizeButton
    {
        get => MinimizeButton.Visibility == Visibility.Visible;
        set
        {
            MinimizeButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            _presenter.IsMinimizable = value;
            UpdateTitleBarDragRegions();
        }
    }

    public bool ShowTrayButton
    {
        get => TrayButton.Visibility == Visibility.Visible;
        set
        {
            TrayButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateTitleBarDragRegions();
        }
    }

    public bool ShowCloseButton
    {
        get => CloseButton.Visibility == Visibility.Visible;
        set
        {
            CloseButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateTitleBarDragRegions();
        }
    }

    // ==================== الأحداث (Events) ====================

    /// <summary>يُرفع عند إرسال النافذة إلى Tray (تبقى حية مخفية).</summary>
    public event EventHandler? SentToTray;

    public void SetSize(int width, int height) => _appWindow.Resize(new SizeInt32(width, height));

    public void CenterOnScreen()
    {
        var displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var size = _appWindow.Size;
        var x = workArea.X + (workArea.Width - size.Width) / 2;
        var y = workArea.Y + (workArea.Height - size.Height) / 2;
        _appWindow.Move(new PointInt32(x, y));
    }

    // ==================== معالجات أزرار الهيدر ====================

    private void TrayButton_Click(object sender, RoutedEventArgs e) => SendToTray();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ShowMinimizeButton) return;
        _presenter.Minimize();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    public void SendToTray()
    {
        if (_isDisposed) return;

        _trayIcon ??= new NotifyIconHelper(_hwnd, Title, _iconPath, RestoreFromTray);
        _trayIcon.Show();
        _appWindow.Hide();
        SentToTray?.Invoke(this, EventArgs.Empty);
    }

    public void RestoreFromTray()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _trayIcon?.Hide();
            _appWindow.Show();
            _presenter.Restore();
            Activate();
        });
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        UpdateTitleBarDragRegions();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isDisposed = true;
        _trayIcon?.Dispose();
    }

    private void UpdateHeaderHoverColors()
    {
        var hoverBrush = RootGrid.Resources.ContainsKey("MailTitleBarHoverBrush")
            ? RootGrid.Resources["MailTitleBarHoverBrush"]
            : Application.Current.Resources["MailTitleBarHoverBrush"];

        if (hoverBrush is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
        {
            TrayButton.Resources["ButtonBackgroundPointerOver"] = brush.Color;
            MinimizeButton.Resources["ButtonBackgroundPointerOver"] = brush.Color;
        }
    }

    private void UpdateTitleBarDragRegions()
    {
        if (HeaderBorder.ActualWidth <= 0 || HeaderBorder.ActualHeight <= 0)
            return;

        var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        var nonClientSource = InputNonClientPointerSource.GetForWindowId(_appWindow.Id);

        if (!Movable)
        {
            nonClientSource.ClearRegionRects(NonClientRegionKind.Caption);
            return;
        }

        var buttonsWidth = CaptionButtonsPanel.ActualWidth;
        var dragWidth = Math.Max(0, HeaderBorder.ActualWidth - buttonsWidth);
        var height = HeaderBorder.ActualHeight;

        // In Arabic the caption buttons sit at the left edge, so the drag
        // region starts after them instead of at x = 0.
        int x0 = Localizer.IsArabic ? (int)Math.Round(buttonsWidth * scale) : 0;
        var rect = new RectInt32(
            x0,
            0,
            (int)Math.Round(dragWidth * scale),
            (int)Math.Round(height * scale));

        nonClientSource.SetRegionRects(NonClientRegionKind.Caption, new[] { rect });
    }
}
