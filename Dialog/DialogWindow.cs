using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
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

public enum DialogResult
{
    None,
    Ok,
    Cancel,
    Action1,
    Action2
}

public sealed partial class DialogWindow : Window
{
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly OverlappedPresenter _presenter;
    private readonly TaskCompletionSource<DialogResult> _resultTcs = new();

    private NotifyIconHelper? _trayIcon;
    private string? _iconPath;
    private bool _isCompleted;
    private bool _isDisposed;

    public DialogWindow()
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

        // قيم افتراضية
        Movable = true;
        Resizable = false;
        ShowMinimizeButton = true;
        ShowTrayButton = true;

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

    public bool Movable { get; set; }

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

    // ==================== إعداد أزرار الفوتر ====================

    public string OkText
    {
        get => OkButton.Content?.ToString() ?? "OK";
        set => OkButton.Content = value;
    }

    public string CancelText
    {
        get => CancelButton.Content?.ToString() ?? "Cancel";
        set => CancelButton.Content = value;
    }

    public bool ShowAction1Button
    {
        get => Action1Button.Visibility == Visibility.Visible;
        set => Action1Button.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public string Action1Text
    {
        get => Action1Button.Content?.ToString() ?? "Action 1";
        set
        {
            Action1Button.Content = value;
            if (!string.IsNullOrWhiteSpace(value))
                Action1Button.Visibility = Visibility.Visible;
        }
    }

    public bool ShowAction2Button
    {
        get => Action2Button.Visibility == Visibility.Visible;
        set => Action2Button.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public string Action2Text
    {
        get => Action2Button.Content?.ToString() ?? "Action 2";
        set
        {
            Action2Button.Content = value;
            if (!string.IsNullOrWhiteSpace(value))
                Action2Button.Visibility = Visibility.Visible;
        }
    }

    // ==================== الأحداث (Events) ====================

    public event EventHandler? OkClicked;
    public event EventHandler? CancelClicked;
    public event EventHandler? Action1Clicked;
    public event EventHandler? Action2Clicked;
    public event EventHandler? SentToTray;

    public DialogResult Result { get; private set; } = DialogResult.None;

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

    public Task<DialogResult> ShowAsync()
    {
        CenterOnScreen();
        Activate();
        return _resultTcs.Task;
    }

    // ==================== معالجات الأزرار ====================

    private void TrayButton_Click(object sender, RoutedEventArgs e) => SendToTray();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ShowMinimizeButton) return;
        _presenter.Minimize();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Complete(DialogResult.Cancel);
        Close();
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        OkClicked?.Invoke(this, EventArgs.Empty);
        Complete(DialogResult.Ok);
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        CancelClicked?.Invoke(this, EventArgs.Empty);
        Complete(DialogResult.Cancel);
        Close();
    }

    private void Action1Button_Click(object sender, RoutedEventArgs e) => Action1Clicked?.Invoke(this, EventArgs.Empty);

    private void Action2Button_Click(object sender, RoutedEventArgs e) => Action2Clicked?.Invoke(this, EventArgs.Empty);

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

    private void Complete(DialogResult result)
    {
        if (_isCompleted) return;
        _isCompleted = true;
        Result = result;
        _resultTcs.TrySetResult(result);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        UpdateTitleBarDragRegions();
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isDisposed = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
        Complete(DialogResult.Cancel);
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

// ==================== مساعد أيقونة Tray (Win32) ====================

// One row of a tray right-click menu (see NotifyIconHelper's optional
// menu provider): a header row shows the app's icon + name, a separator
// row divides groups, and a normal row runs its Action when chosen.
internal sealed class TrayMenuItem
{
    public string Text { get; init; } = "";
    public string? IconPath { get; init; }
    public Action? Action { get; init; }
    public bool Enabled { get; init; } = true;
    public bool IsHeader { get; init; }
    public bool IsSeparator { get; init; }
}

internal sealed class NotifyIconHelper : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_NULL = 0x0000;
    private const int NIN_SELECT = 0x0400; // WM_USER + 0 (version 4 click)

    private const uint NIF_MESSAGE = 0x01;
    private const uint NIF_ICON = 0x02;
    private const uint NIF_TIP = 0x04;
    private const uint NIM_ADD = 0x00;
    private const uint NIM_MODIFY = 0x01;
    private const uint NIM_DELETE = 0x02;
    private const uint NIM_SETVERSION = 0x04;
    private const uint NOTIFYICON_VERSION_4 = 4;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_DISABLED = 0x00000002;
    private const uint MF_GRAYED = 0x00000001;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint MIIM_BITMAP = 0x00000080;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    private readonly IntPtr _ownerHwnd;
    private readonly IntPtr _trayHwnd;
    private readonly Action _onRestore;
    private readonly Func<IReadOnlyList<TrayMenuItem>>? _menuItems;
    private readonly WndProcDelegate _wndProc;
    private readonly List<IntPtr> _menuIcons = new();
    private IntPtr _hIcon;
    private bool _visible;
    private bool _disposed;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public NotifyIconHelper(IntPtr ownerHwnd, string tooltip, string? iconPath, Action onRestore,
        Func<IReadOnlyList<TrayMenuItem>>? menuItems = null)
    {
        _ownerHwnd = ownerHwnd;
        _onRestore = onRestore;
        _menuItems = menuItems;
        _wndProc = WndProc;

        var wc = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            lpszClassName = "WinUI3_DialogTray_" + Guid.NewGuid().ToString("N")
        };
        RegisterClass(ref wc);
        _trayHwnd = CreateWindowEx(0, wc.lpszClassName, string.Empty, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        LoadIconFromPathOrOwner(iconPath);
        Tooltip = tooltip;
    }

    public string Tooltip { get; set; }

    public void UpdateIcon(string? iconPath)
    {
        DestroyLoadedIcon();
        LoadIconFromPathOrOwner(iconPath);
        if (_visible)
            ModifyIcon(NIM_MODIFY);
    }

    public void Show()
    {
        if (_disposed) return;
        ModifyIcon(_visible ? NIM_MODIFY : NIM_ADD);
        // Version 4 notifies mouse events as plain message ids in
        // lParam (WM_RBUTTONUP / WM_CONTEXTMENU / NIN_SELECT) instead
        // of the legacy packed form — required for the context menu.
        // CreateData stamps uVersion = NOTIFYICON_VERSION_4.
        var data = CreateData();
        Shell_NotifyIcon(NIM_SETVERSION, ref data);
        _visible = true;
    }

    public void Hide()
    {
        if (!_visible) return;
        var data = CreateData();
        Shell_NotifyIcon(NIM_DELETE, ref data);
        _visible = false;
    }

    private void LoadIconFromPathOrOwner(string? iconPath)
    {
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            // Ask for the small-icon metric at this window's DPI so the
            // shell picks the matching entry of the multi-size .ico
            // instead of scaling the largest one down (blurry tray icon).
            var size = 16;
            try
            {
                var dpi = GetDpiForWindow(_trayHwnd);
                var metric = GetSystemMetricsForDpi(49 /* SM_CXSMICON */, dpi);
                if (metric > 0) size = metric;
            }
            catch { }
            _hIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
        }

        if (_hIcon == IntPtr.Zero)
        {
            _hIcon = SendMessage(_ownerHwnd, 0x007F /* WM_GETICON */, (IntPtr)1 /* ICON_BIG */, IntPtr.Zero);
        }

        if (_hIcon == IntPtr.Zero)
        {
            _hIcon = LoadIcon(IntPtr.Zero, (IntPtr)32512 /* IDI_APPLICATION */);
        }
    }

    private void ModifyIcon(uint message)
    {
        var data = CreateData();
        Shell_NotifyIcon(message, ref data);
    }

    private NOTIFYICONDATA CreateData()
    {
        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _trayHwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = Tooltip.Length > 127 ? Tooltip[..127] : Tooltip,
            uVersion = NOTIFYICON_VERSION_4,
            szInfo = "",
            szInfoTitle = "",
            dwInfoFlags = 0,
        };
        return data;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAYICON)
        {
            // Version 4: lParam is the mouse event id itself. Fall back
            // to the legacy packed form (event in the low word) when
            // NIM_SETVERSION was rejected.
            var eventId = (uint)(lParam.ToInt64() & 0xFFFF);
            if (eventId is WM_LBUTTONUP or WM_LBUTTONDBLCLK or NIN_SELECT)
            {
                _onRestore();
                return IntPtr.Zero;
            }
            if (eventId == WM_CONTEXTMENU)
            {
                // Version 4 wParam carries the cursor coordinates.
                int x = (short)(wParam.ToInt64() & 0xFFFF);
                int y = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                ShowTrayMenu(x, y);
                return IntPtr.Zero;
            }
            if (eventId == WM_RBUTTONUP)
            {
                var point = new POINT();
                GetCursorPos(out point);
                ShowTrayMenu(point.X, point.Y);
                return IntPtr.Zero;
            }
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    // Native Win32 right-click menu for the tray icon: header row with
    // the app icon + name, separators, then the provider's items.
    // Item icons ride as MIIM_BITMAP bitmaps (system-drawn selection,
    // no owner-draw window procedure needed). No provider (or an empty
    // list) keeps the old click-to-restore behaviour only.
    private void ShowTrayMenu(int x, int y)
    {
        IReadOnlyList<TrayMenuItem> items;
        try { items = _menuItems?.Invoke() ?? Array.Empty<TrayMenuItem>(); }
        catch { return; }
        if (items.Count == 0) return;

        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;
        var actions = new Dictionary<uint, Action>();
        var commandId = 1u;
        try
        {
            foreach (var item in items)
            {
                if (item.IsSeparator)
                {
                    AppendMenu(hMenu, MF_SEPARATOR, IntPtr.Zero, null);
                    continue;
                }
                var flags = MF_STRING;
                if (!item.Enabled || item.IsHeader) flags |= MF_DISABLED | MF_GRAYED;
                AppendMenu(hMenu, flags, (IntPtr)commandId, item.Text);
                var hIcon = LoadMenuIcon(item.IconPath);
                if (hIcon != IntPtr.Zero)
                {
                    _menuIcons.Add(hIcon);
                    var info = new MENUITEMINFO
                    {
                        cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(),
                        fMask = MIIM_BITMAP,
                        hbmpItem = hIcon,
                    };
                    SetMenuItemInfo(hMenu, commandId, false, ref info);
                }
                if (!item.IsHeader && item.Action is not null) actions[commandId] = item.Action;
                commandId++;
            }

            // The documented foreground-window dance so the popup
            // dismisses correctly when the user clicks away.
            SetForegroundWindow(_trayHwnd);
            var chosen = TrackPopupMenuEx(hMenu,
                TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, x, y, _trayHwnd, IntPtr.Zero);
            PostMessage(_trayHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (chosen != 0 && actions.TryGetValue(chosen, out var action))
            {
                try { action(); } catch { }
            }
        }
        finally
        {
            DestroyMenu(hMenu);
            DestroyMenuIcons();
        }
    }

    private IntPtr LoadMenuIcon(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath)) return IntPtr.Zero;
        try { return LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE); }
        catch { return IntPtr.Zero; }
    }

    private void DestroyMenuIcons()
    {
        foreach (var hIcon in _menuIcons)
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
        }
        _menuIcons.Clear();
    }

    private void DestroyLoadedIcon()
    {
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        DestroyMenuIcons();
        DestroyLoadedIcon();
        if (_trayHwnd != IntPtr.Zero)
            DestroyWindow(_trayHwnd);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MENUITEMINFO
    {
        public uint cbSize;
        public uint fMask;
        public uint fType;
        public uint fState;
        public uint wID;
        public IntPtr hSubMenu;
        public IntPtr hbmpChecked;
        public IntPtr hbmpUnchecked;
        public UIntPtr dwItemData;
        public IntPtr dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, IntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetMenuItemInfo(IntPtr hMenu, uint uItem, bool fByPosition, ref MENUITEMINFO lpmii);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);
}