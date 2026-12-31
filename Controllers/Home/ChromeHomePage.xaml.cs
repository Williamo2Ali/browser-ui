using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using BrowserUI.Controllers.TextNavigate;
using BrowserUI.Services;

namespace BrowserUI.Controllers.Home;

/// <summary>عنصر اختصار في صفحة Home (دائرة + عنوان).</summary>
public sealed class ShortcutItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;

    /// <summary>true للبلاطة الخاصة بـ "Add shortcut" (تُضاف تلقائياً من المكوّن).</summary>
    public bool IsAdd { get; set; }

    private ImageSource? _icon;
    /// <summary>favicon الموقع. يمكن تعيينه لاحقاً بعد تحميله وسيتحدث العرض.</summary>
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            Raise(nameof(Icon));
            Raise(nameof(ImageVisibility));
            Raise(nameof(LetterVisibility));
        }
    }

    /// <summary>يُبقي تيار فك الـ favicon حيًّا أثناء فك التشفير (يضبطه المضيف).</summary>
    internal IRandomAccessStream? IconStream { get; set; }

    public string Letter => string.IsNullOrWhiteSpace(Title) ? "?" : Title.Trim()[..1].ToUpperInvariant();
    public Visibility ImageVisibility => !IsAdd && Icon is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LetterVisibility => !IsAdd && Icon is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlusVisibility => IsAdd ? Visibility.Visible : Visibility.Collapsed;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>صفحة Home بنمط صفحة Google الجديدة في كروم.</summary>
public sealed partial class ChromeHomePage : UserControl
{
    // ───────────── الأحداث ─────────────
    /// <summary>رابط جاهز للتنقل (رابط مباشر أو بحث وفق قالب المحرك المختار).</summary>
    public event EventHandler<string>? NavigateRequested;
    public event EventHandler<string>? AiModeRequested;
    /// <summary>"Create images" / "Ask about files" / "Brainstorm".</summary>
    public event EventHandler<string>? ChipInvoked;
    public event EventHandler<ShortcutItem>? ShortcutInvoked;
    public event EventHandler? AddShortcutRequested;
    public event EventHandler? MicRequested;
    public event EventHandler? LensRequested;
    public event EventHandler? PlusRequested;

    // ───────────── الخصائص ─────────────
    public static readonly DependencyProperty SearchUrlTemplateProperty = DependencyProperty.Register(
        nameof(SearchUrlTemplate), typeof(string), typeof(ChromeHomePage),
        new PropertyMetadata("https://www.google.com/search?q={0}"));

    public static readonly DependencyProperty LogoSourceProperty = DependencyProperty.Register(
        nameof(LogoSource), typeof(ImageSource), typeof(ChromeHomePage),
        new PropertyMetadata(null, (d, _) => ((ChromeHomePage)d).UpdateLogo()));

    public static readonly DependencyProperty ShowAddShortcutProperty = DependencyProperty.Register(
        nameof(ShowAddShortcut), typeof(bool), typeof(ChromeHomePage),
        new PropertyMetadata(true, (d, _) => ((ChromeHomePage)d).RebuildTiles()));

    public string SearchUrlTemplate
    {
        get => (string)GetValue(SearchUrlTemplateProperty);
        set => SetValue(SearchUrlTemplateProperty, value);
    }

    /// <summary>صورة الشعار (PNG/SVG). إن تُركت null يظهر نص "Google" بلون الثيم.</summary>
    public ImageSource? LogoSource
    {
        get => (ImageSource?)GetValue(LogoSourceProperty);
        set => SetValue(LogoSourceProperty, value);
    }

    public bool ShowAddShortcut
    {
        get => (bool)GetValue(ShowAddShortcutProperty);
        set => SetValue(ShowAddShortcutProperty, value);
    }

    /// <summary>قائمة الاختصارات (عدّلها وسيتحدث العرض تلقائياً).</summary>
    public ObservableCollection<ShortcutItem> Shortcuts { get; } = new();

    private readonly ObservableCollection<ShortcutItem> _tiles = new();

    public ChromeHomePage()
    {
        InitializeComponent();
        TilesRepeater.ItemsSource = _tiles;
        Shortcuts.CollectionChanged += (_, _) => RebuildTiles();
        RebuildTiles();
    }

    /// <summary>
    /// يطابق هوية الصفحة مع محرك البحث المختار في الإعدادات (الشعار ولونه
    /// ونص التلميح وقالب رابط البحث)، ويُظهر عناصر Google الخاصة
    /// (AI Mode والميكروفون وLens وحبوب البرومبت) لمحرك Google فقط.
    /// </summary>
    public void ApplySearchEngine(string? searchEngineId)
    {
        var engine = ServiceCatalog.SearchEngineFor(searchEngineId);
        SearchUrlTemplate = engine.SearchUrlTemplate;

        LogoText.Text = engine.LogoText;
        // الأسماء الطويلة (DuckDuckGo) لا تتسع بحجم شعار Google الكامل.
        LogoText.FontSize = engine.LogoText.Length > 7 ? 64 : 88;
        if (engine.AccentHex.Length > 0)
            LogoText.Foreground = new SolidColorBrush(ColorFromHex(engine.AccentHex));

        var placeholder = BrowserUI.Common.Localizer.T(engine.Placeholder);
        SearchBox.PlaceholderText = placeholder;
        AutomationProperties.SetName(SearchBox, placeholder);

        var extras = engine.SupportsGoogleExtras ? Visibility.Visible : Visibility.Collapsed;
        MicButton.Visibility = extras;
        LensButton.Visibility = extras;
        AiModeButton.Visibility = extras;
        ChipsPanel.Visibility = extras;
    }

    private static Color ColorFromHex(string hex)
    {
        hex = hex.TrimStart('#');
        byte Channel(int at) => Convert.ToByte(hex.Substring(at, 2), 16);
        return Color.FromArgb(255, Channel(0), Channel(2), Channel(4));
    }

    public void FocusSearchBox() => SearchBox.Focus(FocusState.Programmatic);

    /// <summary>النص الحالي في مربع البحث.</summary>
    public string SearchText => SearchBox.Text;

    /// <summary>يضبط نص البحث ويضع المؤشر في النهاية مع التركيز (شرائح البرومبت).</summary>
    public void SetSearchText(string text)
    {
        SearchBox.Text = text;
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.Select(text.Length, 0);
    }

    // ───────────── مساعدات ─────────────
    private void RebuildTiles()
    {
        _tiles.Clear();
        foreach (var s in Shortcuts) _tiles.Add(s);
        if (ShowAddShortcut) _tiles.Add(new ShortcutItem { Title = BrowserUI.Common.Localizer.T("Add shortcut"), IsAdd = true });
    }

    private void UpdateLogo()
    {
        if (LogoImage is null) return;
        bool has = LogoSource is not null;
        LogoImage.Source = LogoSource;
        LogoImage.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        LogoText.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScrollHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // يجعل المحتوى في منتصف الصفحة عمودياً، ويظهر شريط تمرير فقط عند الحاجة
        ContentGrid.MinHeight = ScrollHost.ActualHeight;
    }

    // ───────────── مربع البحث ─────────────
    private void SearchBox_Loaded(object sender, RoutedEventArgs e)
    {
        // إخفاء زر المسح (X) الافتراضي لأن مربع Google لا يحتويه
        var delete = FindByName<Button>(SearchBox, "DeleteButton");
        if (delete is not null) delete.Visibility = Visibility.Collapsed;
    }

    private void SearchBox_GotFocus(object sender, RoutedEventArgs e) => SearchFocusRing.Visibility = Visibility.Visible;
    private void SearchBox_LostFocus(object sender, RoutedEventArgs e) => SearchFocusRing.Visibility = Visibility.Collapsed;

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;

        var target = UrlNormalizer.Normalize(SearchBox.Text, SearchUrlTemplate);
        if (target.Length == 0) return;

        SearchBox.Text = string.Empty;
        NavigateRequested?.Invoke(this, target);
    }

    // النقر على أي جزء فارغ من المربع يركّز على حقل النص
    private void SearchBox_Tapped(object sender, TappedRoutedEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject;
             d is not null && !ReferenceEquals(d, sender);
             d = VisualTreeHelper.GetParent(d))
        {
            if (d is ButtonBase or TextBox) return;
        }
        SearchBox.Focus(FocusState.Programmatic);
    }

    // ───────────── النقرات ─────────────
    // اختصارا البريد الدائمان في أعلى الصفحة (أيقونة فقط): يفتحان في تبويب
    // عبر NavigateRequested نفسه الذي يستخدمه مربع البحث وشريط العنوان.
    private void Gmail_Click(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke(this, "https://mail.google.com");
    private void Hotmail_Click(object sender, RoutedEventArgs e) => NavigateRequested?.Invoke(this, "https://outlook.live.com/mail/0/");

    private void Plus_Click(object sender, RoutedEventArgs e) => PlusRequested?.Invoke(this, EventArgs.Empty);
    private void Mic_Click(object sender, RoutedEventArgs e) => MicRequested?.Invoke(this, EventArgs.Empty);
    private void Lens_Click(object sender, RoutedEventArgs e) => LensRequested?.Invoke(this, EventArgs.Empty);
    private void AiMode_Click(object sender, RoutedEventArgs e) => AiModeRequested?.Invoke(this, SearchBox.Text);

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is string name) ChipInvoked?.Invoke(this, name);
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not ShortcutItem item) return;
        if (item.IsAdd) AddShortcutRequested?.Invoke(this, EventArgs.Empty);
        else ShortcutInvoked?.Invoke(this, item);
    }

    // Hover lift matching the medium cards on the other pages: scale the
    // tile up slightly while the pointer is over it.
    private void Tile_PointerEntered(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            fe.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            fe.RenderTransform = new ScaleTransform { ScaleX = 1.04, ScaleY = 1.04 };
        }
    }

    private void Tile_PointerExited(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
            fe.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            var found = FindByName<T>(child, name);
            if (found is not null) return found;
        }
        return null;
    }
}
