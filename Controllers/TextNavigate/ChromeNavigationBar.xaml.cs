using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.System;
using Windows.UI.ViewManagement;
using BrowserUI.Common;
using Material.Icons;

namespace BrowserUI.Controllers.TextNavigate;

/// <summary>
/// شريط تنقل بنمط كروم: رجوع / أمام / إعادة تحميل + Omnibox + نجمة + قائمة.
/// يستخدم موارد الثيم Chrome* المعرّفة في App.xaml.
/// </summary>
public sealed partial class ChromeNavigationBar : UserControl
{
    // ───────────── الأحداث (يربطها المضيف مع WebView2) ─────────────
    public event EventHandler<string>? NavigateRequested;
    public event EventHandler? BackRequested;
    public event EventHandler? ForwardRequested;
    public event EventHandler? ReloadRequested;
    public event EventHandler? StopRequested;
    public event EventHandler<bool>? BookmarkToggled;
    /// <summary>يُطلق عند نقر زر «Install as app» لصفحات الويب.</summary>
    public event EventHandler? InstallAsAppRequested;
    /// <summary>يُطلق عند نقر زر «Language» في الشريط (يفتح المضيف popover اللغة/الترجمة).</summary>
    public event EventHandler<FrameworkElement>? LanguageRequested;
    /// <summary>يُطلق عند نقر زر «WKeepass» في الشريط (يفتح المضيف قائمة إدخالات الموقع الحالي).</summary>
    public event EventHandler<FrameworkElement>? WKeepassRequested;
    /// <summary>يُطلق عند نقر زر «Downloads» في الشريط (يفتح المضيف popover التنزيلات).</summary>
    public event EventHandler? DownloadsRequested;
    /// <summary>يُطلق عند نقر زر «Gemini chat» في الشريط (يبدّل المضيف لوحة جيميناي).</summary>
    public event EventHandler? GeminiRequested;
    /// <summary>يُطلق عند نقر زر «ChatGPT chat» في الشريط (يبدّل المضيف لوحة ChatGPT).</summary>
    public event EventHandler? ChatGptRequested;
    public event EventHandler? MenuRequested;
    public event EventHandler? SiteInfoRequested;
    /// <summary>يُطلق بعد Enter أو Escape ليعيد المضيف التركيز إلى صفحة الويب.</summary>
    public event EventHandler? FocusContentRequested;
    /// <summary>يُطلق عند تغيّر نص حقل البحث أثناء الكتابة (لاقتراحات Omnibox في المضيف).</summary>
    public event EventHandler<string>? OmniboxTextChanged;
    /// <summary>يُطلق عند اكتساب/فقدان حقل البحث للتركيز (true = اكتسب التركيز).</summary>
    public event EventHandler<bool>? OmniboxFocusChanged;

    // ───────────── خصائص الاعتماد ─────────────
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(ChromeNavigationBar),
        new PropertyMetadata(string.Empty, (d, _) => ((ChromeNavigationBar)d).OnUrlChanged()));

    public static readonly DependencyProperty IsLoadingProperty = DependencyProperty.Register(
        nameof(IsLoading), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, _) => ((ChromeNavigationBar)d).UpdateReloadButton()));

    public static readonly DependencyProperty CanGoBackProperty = DependencyProperty.Register(
        nameof(CanGoBack), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, e) => ((ChromeNavigationBar)d).BackButton.IsEnabled = (bool)e.NewValue));

    public static readonly DependencyProperty CanGoForwardProperty = DependencyProperty.Register(
        nameof(CanGoForward), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, e) => ((ChromeNavigationBar)d).ForwardButton.IsEnabled = (bool)e.NewValue));

    public static readonly DependencyProperty IsBookmarkedProperty = DependencyProperty.Register(
        nameof(IsBookmarked), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, _) => ((ChromeNavigationBar)d).UpdateStar()));

    public static readonly DependencyProperty CanInstallAsAppProperty = DependencyProperty.Register(
        nameof(CanInstallAsApp), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, _) => ((ChromeNavigationBar)d).UpdateInstallButton()));

    public static readonly DependencyProperty IsInstalledAsAppProperty = DependencyProperty.Register(
        nameof(IsInstalledAsApp), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, _) => ((ChromeNavigationBar)d).UpdateInstallButton()));

    public static readonly DependencyProperty IsInstalledExternalProperty = DependencyProperty.Register(
        nameof(IsInstalledExternal), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, _) => ((ChromeNavigationBar)d).UpdateInstallButton()));

    /// <summary>تفعيل زر WKeepass (صفحات الويب فقط؛ معطّل في الصفحات الداخلية).</summary>
    public static readonly DependencyProperty CanWKeepassProperty = DependencyProperty.Register(
        nameof(CanWKeepass), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, e) => ((ChromeNavigationBar)d).WKeepassButton.IsEnabled = (bool)e.NewValue));

    /// <summary>هل لوحة جيميناي مفتوحة (يُلوَّن زرها بلون التمييز).</summary>
    public static readonly DependencyProperty IsGeminiOpenProperty = DependencyProperty.Register(
        nameof(IsGeminiOpen), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, e) => ((ChromeNavigationBar)d).UpdateGeminiButton()));

    /// <summary>هل لوحة ChatGPT مفتوحة (يُلوَّن زرها بلون التمييز).</summary>
    public static readonly DependencyProperty IsChatGptOpenProperty = DependencyProperty.Register(
        nameof(IsChatGptOpen), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(false, (d, e) => ((ChromeNavigationBar)d).UpdateChatGptButton()));

    /// <summary>إظهار زر جيميناي في الشريط (من الإعدادات).</summary>
    public static readonly DependencyProperty ShowGeminiButtonProperty = DependencyProperty.Register(
        nameof(ShowGeminiButton), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(true, (d, _) => ((ChromeNavigationBar)d).UpdateGeminiButton()));

    /// <summary>إظهار زر ChatGPT في الشريط (من الإعدادات).</summary>
    public static readonly DependencyProperty ShowChatGptButtonProperty = DependencyProperty.Register(
        nameof(ShowChatGptButton), typeof(bool), typeof(ChromeNavigationBar),
        new PropertyMetadata(true, (d, _) => ((ChromeNavigationBar)d).UpdateChatGptButton()));

    public static readonly DependencyProperty SiteIconProperty = DependencyProperty.Register(
        nameof(SiteIcon), typeof(ImageSource), typeof(ChromeNavigationBar),
        new PropertyMetadata(null, (d, _) => ((ChromeNavigationBar)d).UpdateSiteIcon()));

    public static readonly DependencyProperty SearchUrlTemplateProperty = DependencyProperty.Register(
        nameof(SearchUrlTemplate), typeof(string), typeof(ChromeNavigationBar),
        new PropertyMetadata("https://www.google.com/search?q={0}"));

    /// <summary>العنوان الحالي للصفحة (يحدّثه المضيف عند التنقل).</summary>
    public string Url { get => (string)GetValue(UrlProperty); set => SetValue(UrlProperty, value); }

    /// <summary>true أثناء تحميل الصفحة: يتحول زر التحديث إلى زر إيقاف.</summary>
    public bool IsLoading { get => (bool)GetValue(IsLoadingProperty); set => SetValue(IsLoadingProperty, value); }

    public bool CanGoBack { get => (bool)GetValue(CanGoBackProperty); set => SetValue(CanGoBackProperty, value); }
    public bool CanGoForward { get => (bool)GetValue(CanGoForwardProperty); set => SetValue(CanGoForwardProperty, value); }

    /// <summary>هل الصفحة الحالية في المفضلة (تلوّن النجمة).</summary>
    public bool IsBookmarked { get => (bool)GetValue(IsBookmarkedProperty); set => SetValue(IsBookmarkedProperty, value); }

    /// <summary>favicon الموقع؛ null يعرض أيقونة البحث الافتراضية.</summary>
    public ImageSource? SiteIcon { get => (ImageSource?)GetValue(SiteIconProperty); set => SetValue(SiteIconProperty, value); }

    /// <summary>قالب البحث؛ {0} مكان النص المُشفّر.</summary>
    public string SearchUrlTemplate { get => (string)GetValue(SearchUrlTemplateProperty); set => SetValue(SearchUrlTemplateProperty, value); }

    /// <summary>true لصفحات الويب القابلة للتثبيت كتطبيق: يُظهر زر Install as app.</summary>
    public bool CanInstallAsApp { get => (bool)GetValue(CanInstallAsAppProperty); set => SetValue(CanInstallAsAppProperty, value); }

    /// <summary>هل الصفحة الحالية مثبتة أصلًا في تطبيقات الحساب (علامة اختيار بدل أيقونة التثبيت).</summary>
    public bool IsInstalledAsApp { get => (bool)GetValue(IsInstalledAsAppProperty); set => SetValue(IsInstalledAsAppProperty, value); }

    /// <summary>هل لوحة محادثة جيميناي مفتوحة حاليًا.</summary>
    public bool IsGeminiOpen { get => (bool)GetValue(IsGeminiOpenProperty); set => SetValue(IsGeminiOpenProperty, value); }

    /// <summary>هل لوحة محادثة ChatGPT مفتوحة حاليًا.</summary>
    public bool IsChatGptOpen { get => (bool)GetValue(IsChatGptOpenProperty); set => SetValue(IsChatGptOpenProperty, value); }

    /// <summary>هل يُظهر الشريط زر جيميناي.</summary>
    public bool ShowGeminiButton { get => (bool)GetValue(ShowGeminiButtonProperty); set => SetValue(ShowGeminiButtonProperty, value); }

    /// <summary>هل يُظهر الشريط زر ChatGPT.</summary>
    public bool ShowChatGptButton { get => (bool)GetValue(ShowChatGptButtonProperty); set => SetValue(ShowChatGptButtonProperty, value); }

    /// <summary>هل التثبيت الحالي اختصار ويندوز فقط (مخفي من صفحة التطبيقات الداخلية)؟</summary>
    public bool IsInstalledExternal { get => (bool)GetValue(IsInstalledExternalProperty); set => SetValue(IsInstalledExternalProperty, value); }

    /// <summary>هل زر WKeepass مفعّل (تبويب ويب نشط)؟</summary>
    public bool CanWKeepass { get => (bool)GetValue(CanWKeepassProperty); set => SetValue(CanWKeepassProperty, value); }

    public ChromeNavigationBar()
    {
        InitializeComponent();
        // القالب ومحتواه الداخلي لا يُنشآن إلا عند التحميل، وإلا كانت
        // مزامنة الاتجاه الداخلية بلا أثر؛ نعيدها بعد التحميل وعند التركيز.
        OmniboxBox.Loaded += (_, _) => SyncOmniboxTextDirection();
        RefreshLayoutDirection();
        UpdateReloadButton();
        UpdateStar();
        UpdateInstallButton();
        UpdateGeminiButton();
        UpdateChatGptButton();
        SetMenuOpen(false);
    }

    private bool _layoutMirrored;
    private bool _menuIconIsLogo;
    private bool _menuIconStateApplied;
    private Storyboard? _menuIconStoryboard;

    /// <summary>
    /// يعكس الشريط فيزيائيًا كاملًا مع اتجاه الواجهة: في العربية تنتقل
    /// أزرار الرجوع/الأمام/التحديث إلى اليمين، وشريط العنوان إلى الوسط،
    /// وأزرار التنزيلات/الإضافات/اللغة/القائمة إلى اليسار، مع عكس رمزي
    /// الرجوع والأمام. العناصر الثابتة لا تنعكس تلقائيًا عند تبديل
    /// FlowDirection أثناء التشغيل، لذا تُبدَّل أعمدة الشبكات يدويًا هنا
    /// (يُستدعى عند بدء التشغيل وعند كل تبديل لغة).
    /// </summary>
    public void RefreshLayoutDirection()
    {
        if (BackGlyph is not null)
            BackGlyph.Kind = Localizer.IsArabic ? MaterialIconKind.ArrowRight : MaterialIconKind.ArrowLeft;
        if (ForwardGlyph is not null)
            ForwardGlyph.Kind = Localizer.IsArabic ? MaterialIconKind.ArrowLeft : MaterialIconKind.ArrowRight;

        FlowDirection = Microsoft.UI.Xaml.FlowDirection.LeftToRight;
        SyncOmniboxTextDirection();
        bool rtl = Localizer.IsArabic;
        if (rtl == _layoutMirrored) return;
        _layoutMirrored = rtl;
        ReverseGridColumns(RootGrid);
        if (OmniboxBox.Parent is Grid omniboxGrid) ReverseGridColumns(omniboxGrid);
    }

    // يزامن اتجاه نص مربع البحث مع اتجاه اللغة الحالية: اتجاه المربع
    // نفسه لا يكفي، لأن فقرة المحرر الداخلي في قالب TextBox (RichEditBox)
    // تُنشأ باتجاه/محاذاة مستمدين من النظام ولوحة المفاتيح وتحتفظ بهما
    // عند تبديل FlowDirection أثناء التشغيل — فيبقى مؤشر الكتابة في
    // الطرف الأيمن كأن النص RTL رغم أن الواجهة LTR. لذلك نضبط الاتجاه
    // والمحاذاة على المربع وعناصره الداخلية نفسها، بعد إنشاء القالب.
    // المحاذاة تبقى Left دائمًا في اللغتين: مع FlowDirection الصحيح هي
    // التي تضع المؤشر في طرف البداية (يسار في LTR ويمين في RTL)، بينما
    // Right في العربية ينعكس أثرها فيستقر المؤشر في الطرف الأيسر.
    private void SyncOmniboxTextDirection()
    {
        if (OmniboxBox is null) return;
        var direction = Localizer.ShellFlowDirection;
        OmniboxBox.FlowDirection = direction;
        OmniboxBox.TextAlignment = TextAlignment.Left;
        SyncInnerTextDirection(OmniboxBox, direction, TextAlignment.Left);
    }

    private static void SyncInnerTextDirection(DependencyObject root, FlowDirection direction, TextAlignment alignment)
    {
        try
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is RichEditBox richEdit)
                {
                    richEdit.FlowDirection = direction;
                    richEdit.TextAlignment = alignment;
                }
                else if (child is TextBlock textBlock)
                {
                    textBlock.FlowDirection = direction;
                }
                SyncInnerTextDirection(child, direction, alignment);
            }
        }
        catch
        {
            // القالب لم يُطبَّق بعد أو العنصر ليس بصريًا: لا شيء للمزامنة.
        }
    }

    // عكس ترتيب أعمدة شبكة: عرض كل عمود ينتقل للعمود المقابل، وكل عنصر
    // ابن يُنقل لعكس موضعه (مع الحفاظ على امتداده).
    private static void ReverseGridColumns(Grid grid)
    {
        int n = grid.ColumnDefinitions.Count;
        if (n == 0) return;
        var widths = new GridLength[n];
        for (int i = 0; i < n; i++) widths[i] = grid.ColumnDefinitions[i].Width;
        for (int i = 0; i < n; i++) grid.ColumnDefinitions[i].Width = widths[n - 1 - i];
        foreach (var child in grid.Children)
        {
            // Grid.Get/SetColumn take FrameworkElement in WinUI, while
            // Children enumerates UIElement: cast before touching columns.
            if (child is not FrameworkElement fe) continue;
            int col = Grid.GetColumn(fe);
            int span = Grid.GetColumnSpan(fe);
            Grid.SetColumn(fe, n - col - span);
        }
    }

    // Language and Install icons are Material icons declared in the
    // XAML (Translate, TrayArrowDown), same mechanism and sizes
    // as the neighboring Downloads/Extensions/Star icons.

    /// <summary>ينقل التركيز إلى شريط العنوان ويحدد النص كاملاً (Ctrl+L).</summary>
    public void FocusOmnibox() => OmniboxBox.Focus(FocusState.Programmatic);

    /// <summary>نص شريط العنوان الحالي كما يكتبه المستخدم.</summary>
    public string OmniboxText => OmniboxBox?.Text ?? string.Empty;

    /// <summary>يعرض العنوان المُرسل في الحقل حتى أثناء التركيز؛ عند اختيار
    /// اقتراح من المضيف يبقى الحقل مركزًا، وخاصية Url وحدها تُتجاهل أثناء
    /// التركيز فلا يتحدث النص المعروض.</summary>
    public void ShowSubmittedUrl(string url)
    {
        Url = url;
        OmniboxBox.Text = url;
    }

    /// <summary>شبكة الـOmnibox (الحبة)؛ مرجع المضيف لمحاذاة قائمة الاقتراحات
    /// بعرض مربع البحث نفسه بدل عرض النافذة.</summary>
    public FrameworkElement? OmniboxAnchor => OmniboxHost;

    // ───────────── تحديثات الواجهة ─────────────
    private void OnUrlChanged()
    {
        if (OmniboxBox is null) return;
        // لا نمسح ما يكتبه المستخدم أثناء التركيز
        if (OmniboxBox.FocusState == FocusState.Unfocused)
            OmniboxBox.Text = Url ?? string.Empty;
    }

    private void UpdateReloadButton()
    {
        if (ReloadGlyph is null) return;
        ReloadGlyph.Kind = IsLoading ? MaterialIconKind.CloseCircle : MaterialIconKind.Refresh;
        ToolTipService.SetToolTip(ReloadButton, IsLoading ? "Stop loading" : "Reload (Ctrl+R)");
        Localizer.Apply(ReloadButton);
    }

    private void UpdateStar()
    {
        if (StarFilled is null) return;
        StarFilled.Visibility = IsBookmarked ? Visibility.Visible : Visibility.Collapsed;
        StarOutline.Visibility = IsBookmarked ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(StarButton, IsBookmarked ? "Edit bookmark" : "Bookmark this tab (Ctrl+D)");
        Localizer.Apply(StarButton);
    }

    private void UpdateInstallButton()
    {
        if (InstallButton is null) return;
        InstallButton.Visibility = CanInstallAsApp ? Visibility.Visible : Visibility.Collapsed;
        if (InstallGlyph is not null)
            InstallGlyph.Visibility = IsInstalledAsApp ? Visibility.Collapsed : Visibility.Visible;
        if (InstalledGlyph is not null)
            InstalledGlyph.Visibility = IsInstalledAsApp ? Visibility.Visible : Visibility.Collapsed;
        // Installed: the button now opens the app window directly
        // (OpenInNew glyph) for both visible and shortcut-only installs.
        var installedText = "Installed as app — open app window";
        AutomationProperties.SetName(InstallButton, IsInstalledAsApp ? installedText : "Install as app");
        ToolTipService.SetToolTip(InstallButton, IsInstalledAsApp ? installedText : "Install as app");
        Localizer.Apply(InstallButton);
    }

    private void UpdateGeminiButton()
    {
        if (GeminiButton is not null)
            GeminiButton.Visibility = ShowGeminiButton ? Visibility.Visible : Visibility.Collapsed;
        if (GeminiGlyph is null || GeminiButton is null) return;
        try
        {
            Brush? brush = null;
            if (IsGeminiOpen &&
                Application.Current.Resources.TryGetValue("ChromeAccentBrush", out var accent))
                brush = accent as Brush;
            GeminiButton.Background = brush ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        catch { }
    }

    private void UpdateChatGptButton()
    {
        if (ChatGptButton is not null)
            ChatGptButton.Visibility = ShowChatGptButton ? Visibility.Visible : Visibility.Collapsed;
        if (ChatGptGlyph is null || ChatGptButton is null) return;
        try
        {
            Brush? brush = null;
            if (IsChatGptOpen &&
                Application.Current.Resources.TryGetValue("ChromeAccentBrush", out var accent))
                brush = accent as Brush;
            ChatGptButton.Background = brush ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        catch { }
    }

    private void UpdateSiteIcon()
    {
        if (SiteImage is null) return;
        bool has = SiteIcon is not null;
        SiteImage.Source = SiteIcon;
        SiteImage.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SiteGlyph.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// يحوّل أيقونة زر القائمة بين النقاط الثلاث وشعار التطبيق بحركة قصيرة:
    /// النقاط تصغر وتدور وتختفي بينما الشعار يكبر من دوران عكسي ويظهر،
    /// والعكس عند الإغلاق. يُستدعى من المضيف عند فتح/إغلاق قائمة ⋮ كي
    /// تبقى الأيقونة متزامنة مع حالتها مهما أُغلقت القائمة (نقرة عنصر،
    /// الخلفية، ...). عند تعطيل حركات النظام تُبدَّل الأيقونة فورًا.
    /// </summary>
    public void SetMenuOpen(bool isOpen)
    {
        if (MenuDotsGlyph is null || MenuLogoImage is null) return;

        bool firstApply = !_menuIconStateApplied;
        _menuIconStateApplied = true;
        if (!firstApply && _menuIconIsLogo == isOpen) return;
        _menuIconIsLogo = isOpen;

        var dotsTransform = EnsureMenuIconTransform(MenuDotsGlyph);
        var logoTransform = EnsureMenuIconTransform(MenuLogoImage);

        // تُقرأ القيم الحالية قبل إيقاف الحركة السابقة: الإيقاف يحرّر
        // قيمها المُمسكة (HoldEnd) فترجع الخصائص لقيمها المحلية،
        // وبدون هذا الالتقاط تختفي الحركة العكسية عند الإغلاق.
        double dotsOpacityFrom = MenuDotsGlyph.Opacity;
        double dotsScaleFrom = dotsTransform.ScaleX;
        double dotsRotationFrom = dotsTransform.Rotation;
        double logoOpacityFrom = MenuLogoImage.Opacity;
        double logoScaleFrom = logoTransform.ScaleX;
        double logoRotationFrom = logoTransform.Rotation;

        _menuIconStoryboard?.Stop();
        _menuIconStoryboard = null;

        double dotsOpacityTo = isOpen ? 0 : 1;
        double dotsScaleTo = isOpen ? 0.55 : 1;
        double dotsRotationTo = isOpen ? 90 : 0;
        double logoOpacityTo = isOpen ? 1 : 0;
        double logoScaleTo = isOpen ? 1 : 0.55;
        double logoRotationTo = isOpen ? 0 : -90;

        if (firstApply || !MenuAnimationsEnabled())
        {
            MenuDotsGlyph.Opacity = dotsOpacityTo;
            dotsTransform.ScaleX = dotsTransform.ScaleY = dotsScaleTo;
            dotsTransform.Rotation = dotsRotationTo;
            MenuLogoImage.Opacity = logoOpacityTo;
            logoTransform.ScaleX = logoTransform.ScaleY = logoScaleTo;
            logoTransform.Rotation = logoRotationTo;
            return;
        }

        var storyboard = new Storyboard { FillBehavior = FillBehavior.HoldEnd };
        AddMenuIconAnimation(storyboard, MenuDotsGlyph, "Opacity", dotsOpacityFrom, dotsOpacityTo, 240, null);
        AddMenuIconAnimation(storyboard, MenuDotsGlyph, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)", dotsScaleFrom, dotsScaleTo, 240, null);
        AddMenuIconAnimation(storyboard, MenuDotsGlyph, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)", dotsScaleFrom, dotsScaleTo, 240, null);
        AddMenuIconAnimation(storyboard, MenuDotsGlyph, "(UIElement.RenderTransform).(CompositeTransform.Rotation)", dotsRotationFrom, dotsRotationTo, 240, null);
        AddMenuIconAnimation(storyboard, MenuLogoImage, "Opacity", logoOpacityFrom, logoOpacityTo, 320, null);
        var logoEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.45 };
        AddMenuIconAnimation(storyboard, MenuLogoImage, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)", logoScaleFrom, logoScaleTo, 320, logoEase);
        AddMenuIconAnimation(storyboard, MenuLogoImage, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)", logoScaleFrom, logoScaleTo, 320, logoEase);
        AddMenuIconAnimation(storyboard, MenuLogoImage, "(UIElement.RenderTransform).(CompositeTransform.Rotation)", logoRotationFrom, logoRotationTo, 320, null);
        _menuIconStoryboard = storyboard;
        storyboard.Begin();
    }

    private static CompositeTransform EnsureMenuIconTransform(UIElement element)
    {
        if (element.RenderTransform is CompositeTransform existing)
            return existing;

        var transform = new CompositeTransform();
        element.RenderTransform = transform;
        element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        return transform;
    }

    private static void AddMenuIconAnimation(
        Storyboard storyboard,
        UIElement target,
        string propertyPath,
        double from,
        double to,
        int duration,
        EasingFunctionBase? easing)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
            EasingFunction = easing ?? new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, propertyPath);
        storyboard.Children.Add(animation);
    }

    private static bool MenuAnimationsEnabled()
    {
        try { return new UISettings().AnimationsEnabled; }
        catch { return true; }
    }

    // ───────────── معالجات الأحداث ─────────────
    private void Omnibox_GotFocus(object sender, RoutedEventArgs e)
    {
        SyncOmniboxTextDirection();
        FocusRing.Visibility = Visibility.Visible;
        OmniboxFocusChanged?.Invoke(this, true);
        // تحديد كل النص عند التركيز (سلوك كروم)
        DispatcherQueue.TryEnqueue(() => OmniboxBox.SelectAll());
    }

    private void Omnibox_LostFocus(object sender, RoutedEventArgs e)
    {
        FocusRing.Visibility = Visibility.Collapsed;
        // قبل إعادة النص: حتى يتجاهل المضيف حدث التغيّر الناتج عن التراجع
        OmniboxFocusChanged?.Invoke(this, false);
        OmniboxBox.Text = Url ?? string.Empty; // التراجع عن أي نص لم يُرسل
    }

    private void Omnibox_TextChanged(object sender, TextChangedEventArgs e)
    {
        OmniboxTextChanged?.Invoke(this, OmniboxBox.Text ?? string.Empty);
    }

    private void Omnibox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            Submit();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            OmniboxBox.Text = Url ?? string.Empty;
            FocusContentRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Submit()
    {
        var target = UrlNormalizer.Normalize(OmniboxBox.Text, SearchUrlTemplate);
        if (target.Length == 0) return;

        Url = target;
        OmniboxBox.Text = target;
        NavigateRequested?.Invoke(this, target);
        FocusContentRequested?.Invoke(this, EventArgs.Empty);
    }

    private void FocusOmnibox_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        FocusOmnibox();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);
    private void Forward_Click(object sender, RoutedEventArgs e) => ForwardRequested?.Invoke(this, EventArgs.Empty);

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (IsLoading) StopRequested?.Invoke(this, EventArgs.Empty);
        else ReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Star_Click(object sender, RoutedEventArgs e)
    {
        IsBookmarked = !IsBookmarked;
        BookmarkToggled?.Invoke(this, IsBookmarked);
    }

    private void Install_Click(object sender, RoutedEventArgs e) => InstallAsAppRequested?.Invoke(this, EventArgs.Empty);

    private void SiteInfo_Click(object sender, RoutedEventArgs e) => SiteInfoRequested?.Invoke(this, EventArgs.Empty);

    private void Language_Click(object sender, RoutedEventArgs e) =>
        LanguageRequested?.Invoke(this, LanguageButton);

    private void WKeepass_Click(object sender, RoutedEventArgs e) =>
        WKeepassRequested?.Invoke(this, WKeepassButton);

    private void Downloads_Click(object sender, RoutedEventArgs e) => DownloadsRequested?.Invoke(this, EventArgs.Empty);

    private void Gemini_Click(object sender, RoutedEventArgs e) => GeminiRequested?.Invoke(this, EventArgs.Empty);

    private void ChatGpt_Click(object sender, RoutedEventArgs e) => ChatGptRequested?.Invoke(this, EventArgs.Empty);
    private void Menu_Click(object sender, RoutedEventArgs e) => MenuRequested?.Invoke(this, EventArgs.Empty);
}

/// <summary>يحوّل ما يكتبه المستخدم إلى رابط أو استعلام بحث.</summary>
internal static class UrlNormalizer
{
    private static readonly string[] KnownSchemes =
        { "http://", "https://", "file://", "ftp://", "about:", "edge://", "chrome://", "app://" };

    public static string Normalize(string? input, string searchTemplate)
    {
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0) return string.Empty;

        foreach (var scheme in KnownSchemes)
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                return text;

        bool isLocalhost = text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
        bool looksLikeHost = !text.Contains(' ') && (text.Contains('.') || isLocalhost);

        if (looksLikeHost)
            return (isLocalhost ? "http://" : "https://") + text;

        return searchTemplate.Replace("{0}", Uri.EscapeDataString(text));
    }
}
