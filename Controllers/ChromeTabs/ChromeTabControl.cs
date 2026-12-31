using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace ChromeControls;

/// <summary>تبويب واحد بشكل Chrome (مرسوم يدوياً).</summary>
public partial class ChromeTab : Grid
{
    internal const double R = 10;      // نصف قطر الانحناء
    internal const double H = 34;      // ارتفاع التبويب

    private readonly Path _shape = new() { Fill = ChromeTabControl.SelectedFill };
    private readonly Border _hover = new()
    {
        Background = ChromeTabControl.HoverFill,
        CornerRadius = new CornerRadius(R),
        Margin = new Thickness(R + 2, 0, R + 2, 5),
        Opacity = 0,
        OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(300) }
    };
    private readonly TextBlock _title = new()
    {
        FontSize = 12.5,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };
    internal readonly Rectangle Separator = new()
    {
        Width = 1,
        Height = 18,
        Fill = ChromeTabControl.SeparatorFill,
        HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(0, 0, R, 4)
    };
    internal readonly Button CloseButton;
    private bool _selected;

    public string Title { get => _title.Text; set => _title.Text = value; }
    public string Address { get; set; } = "";
    public UIElement? Body { get; set; }
    internal bool IsHovered { get; private set; }

    internal bool IsSelected
    {
        get => _selected;
        set { _selected = value; UpdateLook(); }
    }

    internal ChromeTab(string title, string glyph)
    {
        Height = H;
        Margin = new Thickness(-R, 0, -R, 0);
        Background = ChromeTabControl.Brush(0x000000, 0);
        Title = title;

        var content = new Grid { Margin = new Thickness(R + 12, 0, R + 6, 2), ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = glyph, FontSize = 15 };
        CloseButton = ChromeTabControl.IconButton("\uE711", 22, 9);
        SetColumn(_title, 1);
        SetColumn(CloseButton, 2);
        content.Children.Add(icon);
        content.Children.Add(_title);
        content.Children.Add(CloseButton);

        Children.Add(_shape);
        Children.Add(_hover);
        Children.Add(Separator);
        Children.Add(content);

        SizeChanged += (_, e) => DrawShape(e.NewSize.Width);
        PointerEntered += (_, _) => { IsHovered = true; UpdateLook(); };
        PointerExited += (_, _) => { IsHovered = false; UpdateLook(); };
        UpdateLook();
    }

    // الشكل المميز: زوايا علوية محدبة وسفلية مقعرة
    private void DrawShape(double w)
    {
        if (w < 4 * R) return;
        var data = string.Format(CultureInfo.InvariantCulture,
            "M0,{1} A{2},{2} 0 0 0 {2},{3} L{2},{2} A{2},{2} 0 0 1 {4},0 " +
            "L{5},0 A{2},{2} 0 0 1 {6},{2} L{6},{3} A{2},{2} 0 0 0 {0},{1} Z",
            w, H, R, H - R, 2 * R, w - 2 * R, w - R);
        _shape.Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data);
    }

    private void UpdateLook()
    {
        _shape.Visibility = _selected ? Visibility.Visible : Visibility.Collapsed;
        _hover.Visibility = _selected ? Visibility.Collapsed : Visibility.Visible;
        _hover.Opacity = IsHovered ? 1 : 0;   // يظهر ويختفي تدريجياً
        _title.Foreground = _selected ? ChromeTabControl.TitleSelectedBrush : ChromeTabControl.TitleNormalBrush;
    }

    // إعادة طلاء التبويب بألوان اللوحة الحالية (يستدعيها المضيف)
    internal void RefreshLook()
    {
        _shape.Fill = ChromeTabControl.SelectedFill;
        _hover.Background = ChromeTabControl.HoverFill;
        Separator.Fill = ChromeTabControl.SeparatorFill;
        UpdateLook();
    }
}

/// <summary>مكوّن تبويبات يشبه Chrome.</summary>
public partial class ChromeTabControl : UserControl
{
    private const double MaxTabWidth = 240;

    // لوحة ألوان قابلة للضبط من المضيف (القيم الافتراضية هي ألوان المكوّن الأصلية)
    internal static SolidColorBrush SelectedFill = Brush(0x3C3D42);
    internal static SolidColorBrush HoverFill = Brush(0x3A475C);
    internal static SolidColorBrush SeparatorFill = Brush(0x5F6368);
    internal static SolidColorBrush TitleSelectedBrush = Brush(0xFFFFFF);
    internal static SolidColorBrush TitleNormalBrush = Brush(0xC7C9CD);
    internal static SolidColorBrush StripBackground = Brush(0x1F2023);
    internal static SolidColorBrush ChromeButtonFill = Brush(0x2D2E33);

    // هل يجري سحب تبويب الآن (للمضيف: لا يُزامن أثناء السحب)
    internal bool IsStripDragging => _dragTab != null;

    private readonly List<ChromeTab> _tabs = new();
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    private readonly Grid _top = new() { Height = 42, Background = StripBackground };
    private readonly Grid _drag = new() { Background = Brush(0x000000, 0), MinWidth = 40 };
    private readonly ContentPresenter _body = new();
    private readonly TextBox _address = new()
    {
        Height = 34,
        CornerRadius = new CornerRadius(17),
        Padding = new Thickness(42, 6, 120, 0)
    };

    // مراجع عناصر الواجهة (لوضع الشريط فقط عند المضيف)
    private Grid? _root;
    private Grid? _toolbar;
    private Button? _searchButton;
    private Button? _askButton;
    private bool _stripOnlyApplied;

    // حالة السحب
    private ChromeTab? _dragTab;
    private bool _dragging;
    private int _from, _to;
    private double _startX, _dx;

    public ChromeTab? SelectedTab { get; private set; }
    public UIElement DragRegion => _drag;

    // ---- وضع الشريط فقط (StripOnly) للمضيف: إضافات حدّية لا تغيّر سلوك المكوّن الافتراضي ----
    public event EventHandler? AddTabRequested;
    public event EventHandler<ChromeTab>? StripTabCloseRequested;
    public event EventHandler<ChromeTab?>? StripSelectionChanged;
    public event EventHandler? StripTabsReordered;

    public bool ShowTabsMenu
    {
        get => _searchButton?.Visibility == Visibility.Visible;
        set { if (_searchButton != null) _searchButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
    }

    public bool StripOnly
    {
        set
        {
            if (!value || _stripOnlyApplied) return;
            _stripOnlyApplied = true;
            ApplyStripOnly();
        }
    }

    private void ApplyStripOnly()
    {
        RequestedTheme = ElementTheme.Default;
        KeyboardAccelerators.Clear();
        if (_root != null)
        {
            if (_toolbar != null) _root.Children.Remove(_toolbar);
            _root.Children.Remove(_body);
            _root.Background = Brush(0x000000, 0);
        }
        _dragTab = null;
        _tabs.Clear();
        _strip.Children.Clear();
        SelectedTab = null;
        if (_askButton != null) _askButton.Visibility = Visibility.Collapsed;
        if (_searchButton != null) _searchButton.Visibility = Visibility.Collapsed;
        if (_top.ColumnDefinitions.Count > 5) _top.ColumnDefinitions[5].Width = new GridLength(0);
        _top.Height = double.NaN;
        Refresh();
    }

    public event EventHandler? LastTabClosed;
    public event EventHandler<string>? AddressSubmitted;
    public event EventHandler? BackClicked;
    public event EventHandler? ForwardClicked;
    public event EventHandler? ReloadClicked;

    public ChromeTabControl()
    {
        RequestedTheme = ElementTheme.Dark;
        FlowDirection = FlowDirection.LeftToRight;

        _root = new Grid { Background = Brush(0x202124) };
        var root = _root;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());

        BuildTabStrip();
        _toolbar = BuildToolbar();
        var toolbar = _toolbar;
        Grid.SetRow(toolbar, 1);
        Grid.SetRow(_body, 2);
        root.Children.Add(_top);
        root.Children.Add(toolbar);
        root.Children.Add(_body);
        Content = root;

        SizeChanged += (_, _) => Refresh();
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        AddShortcut(VirtualKey.T, () => AddTab());
        AddShortcut(VirtualKey.W, () => { if (SelectedTab != null) CloseTab(SelectedTab); });

        AddTab();
    }

    public ChromeTab AddTab(string title = "New Tab", UIElement? body = null, string glyph = "\uE774")
    {
        var tab = new ChromeTab(title, glyph) { Body = body };
        tab.PointerPressed += (_, e) =>
        {
            var point = e.GetCurrentPoint(_strip);
            if (point.Properties.IsMiddleButtonPressed) { CloseTab(tab); return; }
            Select(tab);
            if (!point.Properties.IsLeftButtonPressed || !tab.CapturePointer(e.Pointer)) return;
            _dragTab = tab;
            _dragging = false;
            _from = _to = _tabs.IndexOf(tab);
            _startX = point.Position.X;
            _dx = 0;
        };
        tab.PointerMoved += (_, e) => DragMove(tab, e.GetCurrentPoint(_strip).Position.X);
        tab.PointerReleased += (_, e) => { EndDrag(); tab.ReleasePointerCapture(e.Pointer); };
        tab.PointerCanceled += (_, _) => EndDrag();
        tab.PointerCaptureLost += (_, _) => EndDrag();
        tab.PointerEntered += (_, _) => Refresh();
        tab.PointerExited += (_, _) => Refresh();
        tab.CloseButton.Click += (_, _) => CloseTab(tab);

        EndDrag();
        _tabs.Add(tab);
        _strip.Children.Add(tab);
        Select(tab);
        return tab;
    }

    public void Select(ChromeTab tab)
    {
        if (!_tabs.Contains(tab)) return;
        SelectedTab = tab;
        foreach (var t in _tabs)
        {
            t.IsSelected = t == tab;
            Canvas.SetZIndex(t, t == tab ? 1 : 0);
        }
        _body.Content = tab.Body;
        _address.Text = tab.Address;
        if (_stripOnlyApplied) StripSelectionChanged?.Invoke(this, tab);
        Refresh();
    }

    public void CloseTab(ChromeTab tab)
    {
        // في وضع الشريط يملك المضيف قائمة تبويباته: يُبلَّغ ولا يُزال هنا
        if (_stripOnlyApplied)
        {
            StripTabCloseRequested?.Invoke(this, tab);
            return;
        }
        RemoveTabInternal(tab);
    }

    private void RemoveTabInternal(ChromeTab tab)
    {
        EndDrag();
        int index = _tabs.IndexOf(tab);
        if (index < 0) return;
        _tabs.RemoveAt(index);
        _strip.Children.Remove(tab);

        if (_tabs.Count == 0)
        {
            SelectedTab = null;
            _body.Content = null;
            LastTabClosed?.Invoke(this, EventArgs.Empty);
        }
        else if (tab == SelectedTab) Select(_tabs[Math.Min(index, _tabs.Count - 1)]);
        else Refresh();
    }

    // التبويب الممسوك يتبع الماوس، والبقية تنزلق لتفسح له المكان
    private void DragMove(ChromeTab tab, double x)
    {
        if (tab != _dragTab) return;
        double dx = x - _startX;
        if (!_dragging && Math.Abs(dx) < 4) return;   // تجاهل الاهتزاز عند النقر
        _dragging = true;

        double slot = tab.Width - 2 * ChromeTab.R;
        if (!(slot > 0)) return;
        // في RTL الاتجاه المنطقي معكوس فيزيائياً (السحب لليسار = تبويب لاحق)
        double sign = FlowDirection == Microsoft.UI.Xaml.FlowDirection.RightToLeft ? -1 : 1;
        double lo = sign > 0 ? -_from * slot : -(_tabs.Count - 1 - _from) * slot;
        double hi = sign > 0 ? (_tabs.Count - 1 - _from) * slot : _from * slot;
        _dx = Math.Clamp(dx, lo, hi);
        tab.Translation = new Vector3((float)_dx, 0, 0);
        _to = _from + (int)Math.Round(sign * _dx / slot);

        for (int i = 0; i < _tabs.Count; i++)
        {
            if (i == _from) continue;
            double shift = sign * (i > _from && i <= _to ? -slot
                         : i < _from && i >= _to ? slot : 0);
            _tabs[i].TranslationTransition ??=
                new Vector3Transition { Duration = TimeSpan.FromMilliseconds(200) };
            _tabs[i].Translation = new Vector3((float)shift, 0, 0);
        }
    }

    // تثبيت الترتيب الجديد عند الإفلات
    private void EndDrag()
    {
        var tab = _dragTab;
        if (tab == null) return;
        _dragTab = null;
        if (!_dragging) return;

        double slot = tab.Width - 2 * ChromeTab.R;
        if (!(slot > 0)) slot = Math.Max(1, tab.ActualWidth - 2 * ChromeTab.R);
        double sign = FlowDirection == Microsoft.UI.Xaml.FlowDirection.RightToLeft ? -1 : 1;
        double rest = _dx - sign * (_to - _from) * slot;

        foreach (var t in _tabs)
        {
            t.TranslationTransition = null;
            t.Translation = Vector3.Zero;
        }

        if (_to != _from)
        {
            // فهارس لحظة الإفلات (قد تكون تغيّرت أثناء السحب) بدل الملتقطة وقت الضغط
            int from = _tabs.IndexOf(tab);
            int to = Math.Clamp(_to, 0, Math.Max(0, _tabs.Count - 1));
            if (from >= 0)
            {
                _tabs.RemoveAt(from);
                _tabs.Insert(to, tab);
                int stripFrom = _strip.Children.IndexOf(tab);
                if (stripFrom >= 0)
                {
                    _strip.Children.RemoveAt(stripFrom);
                    _strip.Children.Insert(Math.Clamp(to, 0, _strip.Children.Count), tab);
                }
            }
        }

        // يستقر التبويب في مكانه بسلاسة عبر Translation (نفس نمط حركة الإخوة)؛
        // تعيين RenderTransform على تبويب أعيد إدراجه للتو في الشريط يُسقط التطبيق
        tab.Translation = new Vector3((float)rest, 0, 0);
        tab.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(180) };
        tab.Translation = Vector3.Zero;
        if (_stripOnlyApplied && _to != _from) StripTabsReordered?.Invoke(this, EventArgs.Empty);
        Refresh();
    }

    // ---- واجهة المضيف في وضع الشريط (Tag يحمل معرّف التبويب) ----

    public List<ChromeTab> StripTabItems() => new(_tabs);

    public ChromeTab? FindStripTab(string id) =>
        _tabs.FirstOrDefault(t => t.Tag as string == id);

    public ChromeTab AddStripTab(string id, string title)
    {
        var tab = AddTab(title);
        tab.Tag = id;
        return tab;
    }

    public void RemoveStripTab(ChromeTab tab) => RemoveTabInternal(tab);

    public void MoveStripTab(ChromeTab tab, int index)
    {
        int cur = _strip.Children.IndexOf(tab);
        if (cur < 0 || cur == index) return;
        _strip.Children.Remove(tab);
        _strip.Children.Insert(Math.Clamp(index, 0, _strip.Children.Count), tab);
        _tabs.Remove(tab);
        _tabs.Insert(Math.Clamp(index, 0, _tabs.Count), tab);
    }

    public void SelectStripTab(ChromeTab tab) => Select(tab);

    public void RefreshStrip() => Refresh();

    public void RefreshStripColors()
    {
        _top.Background = StripBackground;
        if (_searchButton != null) _searchButton.Background = ChromeButtonFill;
        if (_askButton != null) _askButton.Background = ChromeButtonFill;
        foreach (var tab in _tabs) tab.RefreshLook();
    }

    // يضبط عرض التبويبات والفواصل
    private void Refresh()
    {
        if (_tabs.Count == 0) return;
        double available = _stripOnlyApplied
            ? ActualWidth - 110
            : ActualWidth > 0 ? ActualWidth - 400 : MaxTabWidth * _tabs.Count;
        double width = Math.Clamp(available / _tabs.Count, 44, MaxTabWidth);

        for (int i = 0; i < _tabs.Count; i++)
        {
            var tab = _tabs[i];
            tab.Width = width + 2 * ChromeTab.R;
            tab.CloseButton.Visibility = tab.IsSelected || width > 90
                ? Visibility.Visible : Visibility.Collapsed;

            var next = i + 1 < _tabs.Count ? _tabs[i + 1] : null;
            bool hide = tab.IsSelected || tab.IsHovered ||
                        (next != null && (next.IsSelected || next.IsHovered));
            tab.Separator.Opacity = hide ? 0 : 1;
        }
    }

    private void BuildTabStrip()
    {
        foreach (var w in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto,
                                  new GridLength(1, GridUnitType.Star), GridLength.Auto,
                                  new GridLength(145) })   // مكان أزرار النافذة
            _top.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

        _searchButton = IconButton("\uE70D", 34, 11);
        var search = _searchButton;
        search.Background = ChromeButtonFill;
        search.Margin = new Thickness(8, 0, 14, 0);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var tab in _tabs)
            {
                var item = new MenuFlyoutItem { Text = tab.Title };
                item.Click += (_, _) => Select(tab);
                menu.Items.Add(item);
            }
        };
        search.Flyout = menu;

        var add = IconButton("\uE710", 28, 12);
        add.Margin = new Thickness(14, 0, 0, 0);
        add.Click += (_, _) =>
        {
            if (_stripOnlyApplied) AddTabRequested?.Invoke(this, EventArgs.Empty);
            else AddTab();
        };

        _askButton = new Button
        {
            Content = "✦  Ask Gemini",
            Height = 32,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(0),
            Background = ChromeButtonFill
        };
        var ask = _askButton;

        _strip.VerticalAlignment = VerticalAlignment.Bottom;
        _strip.Margin = new Thickness(ChromeTab.R, 0, ChromeTab.R, 0);

        Place(search, 0);
        Place(_strip, 1);
        Place(add, 2);
        Place(_drag, 3);
        Place(ask, 4);

        void Place(FrameworkElement element, int column)
        {
            Grid.SetColumn(element, column);
            _top.Children.Add(element);
        }
    }

    private Grid BuildToolbar()
    {
        var bar = new Grid
        {
            Background = Brush(0x3C3D42),
            Padding = new Thickness(8, 6, 8, 6),
            ColumnSpacing = 6
        };
        var glyphs = new[] { "\uE72B", "\uE72A", "\uE72C" };
        Action[] actions =
        {
            () => BackClicked?.Invoke(this, EventArgs.Empty),
            () => ForwardClicked?.Invoke(this, EventArgs.Empty),
            () => ReloadClicked?.Invoke(this, EventArgs.Empty)
        };
        for (int i = 0; i < 3; i++)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var button = IconButton(glyphs[i], 34, 15);
            var action = actions[i];
            button.Click += (_, _) => action();
            Grid.SetColumn(button, i);
            bar.Children.Add(button);
        }
        bar.ColumnDefinitions.Add(new ColumnDefinition());

        _address.Resources["TextControlBackground"] = Brush(0x292A2D);
        _address.Resources["TextControlBackgroundPointerOver"] = Brush(0x303134);
        _address.Resources["TextControlBackgroundFocused"] = Brush(0x292A2D);
        _address.Resources["TextControlBorderBrush"] = Brush(0x000000, 0);
        _address.Resources["TextControlBorderBrushFocused"] = Brush(0xA8C7FA);
        _address.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(2);
        _address.KeyDown += (_, e) =>
        {
            var text = _address.Text.Trim();
            if (e.Key != VirtualKey.Enter || text.Length == 0 || SelectedTab == null) return;
            SelectedTab.Address = SelectedTab.Title = text;
            AddressSubmitted?.Invoke(this, text);
            e.Handled = true;
        };

        var box = new Grid();
        box.Children.Add(_address);
        box.Children.Add(new TextBlock
        {
            Text = "G",
            FontSize = 17,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Margin = new Thickness(16, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        });
        box.Children.Add(new Button
        {
            Content = "⌕ AI Mode",
            Height = 26,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 0, 5, 0),
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right
        });
        Grid.SetColumn(box, 3);
        bar.Children.Add(box);
        return bar;
    }

    private void AddShortcut(VirtualKey key, Action action)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
        shortcut.Invoked += (_, e) => { action(); e.Handled = true; };
        KeyboardAccelerators.Add(shortcut);
    }

    internal static Button IconButton(string glyph, double size, double fontSize) => new()
    {
        Content = new FontIcon { Glyph = glyph, FontSize = fontSize },
        Width = size,
        Height = size,
        MinWidth = 0,
        MinHeight = 0,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(size > 30 ? 10 : size / 2),
        BorderThickness = new Thickness(0),
        Background = Brush(0x000000, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    internal static SolidColorBrush Brush(int rgb, byte alpha = 255) =>
        new(Microsoft.UI.ColorHelper.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}
