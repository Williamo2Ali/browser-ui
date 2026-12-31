# ثيم WinUI 3 (فاتح Slate / داكن رمادي كروم)

لوحة فاتحة slate/blue-grey‏ (`plan/gemini-code-1797768138050.xml`) ولوحة
داكنة برمادي كروم محايد: هيدر فاتح `#D9E0EB` في الوضع الفاتح وداكن
`#202124` في الداكن (شريط أدوات وخلفية صفحة جديدة `#35363A`، سطح
`#2D2E33`)، وAccent `#4B6082` فاتحًا و`#8AB4F8` داكنًا.
الملف الجاهز هو [`Theme.xaml`](./Theme.xaml) — انسخه كما هو إلى مشروعك الجديد.
أسماء الـ brushes (`Mail*`) حُفظت كما هي للتوافق مع `App.xaml` و`ShellColors.cs`.

ألوان XAML تُكتب دائماً `#AARRGGBB` (أول قيمتين هما الشفافية،
و`FF` تعني معتماً تماماً).

## التركيب

1. أضف ملف `Theme.xaml` إلى مشروع WinUI 3 الجديد.
2. في `App.xaml` ادمجه **بعد** `XamlControlsResources` حتى تتغلب قيم الثيم
   على الافتراضية:

```xml
<Application.Resources>
  <ResourceDictionary>
    <ResourceDictionary.MergedDictionaries>
      <XamlControlsResources />
      <ResourceDictionary Source="Theme.xaml" />
    </ResourceDictionary.MergedDictionaries>
  </ResourceDictionary>
</Application.Resources>
```

3. الخطوط: الثيم يستخدم **DM Sans** للنصوص و**Manrope** للعناوين، وهما خطان
   من Google Fonts. ثبّتهما على الجهاز، أو ضع ملفات `ttf` داخل
   `Assets/Fonts` وعرّف الخط كالتالي:

```xml
<FontFamily x:Key="MailFontBody">ms-appx:///Assets/Fonts/DMSans.ttf#DM Sans</FontFamily>
```

4. تبديل الوضعين (فاتح / داكن / اتباع النظام) من الكود:

```csharp
Application.Current.RequestedTheme = ElementTheme.Dark;   // أو Light أو Default
```

## الألوان الأساسية

| الاستخدام | المتغير في CSS | فاتح | داكن |
|---|---|---|---|
| الخلفية | `--background` | `#FFFFFF` | `#35363A` |
| النص الأساسي | `--foreground` | `#1E242D` | `#E8EAED` |
| الأساسي (Accent) | `--primary` | `#4B6082` | `#8AB4F8` |
| نص فوق الأساسي | `--primary-foreground` | `#FFFFFF` | `#202124` |
| سطح ثانوي / كتم | `--secondary` / `--muted` | `#F1F4F9` | `#202124` |
| نص كتم | `--muted-foreground` | `#5A6577` | `#9AA0A6` |
| نص خافت جداً | `--subtle` | `#8A99B0` | `#80868B` |
| تمييز ناعم (Hover/Active) | `--accent` | `#DEE7F3` | `#303134` |
| بطاقة | `--card` | `#FFFFFF` | `#2D2E33` |
| شريط جانبي | `--sidebar` | `#F8FAFC` | `#202124` |
| حدود عامة | `--border` | `#CBD5E1` | `#3C4043` |
| حدود الحقول | `--field-border` | `#A9BACD` | `#5F6368` |
| حدود الحقول عند Hover | `--field-border-hover` | `#8496AF` | `#80868B` |
| تركيز الحقول | `--field-focus` | `#4B6082` | `#8AB4F8` |
| خلفية الحقول | `--field-bg` | `#FFFFFF` | `#202124` |
| خطأ / حذف | `--destructive` | `#D03830` | `#E86D60` |
| نجاح | `--success` | `#148D61` | `#53BC8D` |
| تحذير | `--warning` | `#E1901F` | `#F3A949` |
| رابط | `--link` | `#2F5AA3` | `#8AB4F8` |
| تحديد نص | `--selection` | `#E1EAF6` | `#3C4043` |
| شريط العنوان (Frame) | `--titlebar` | `#D6DDE8` | `#202124` |
| تعتيم خلفي (Overlay) | `--overlay` | `#470D141F` | `#9E202124` |

القائمة الكاملة (تحذيرات، ألوان الأفاتار، ألوان المزودين، المفضلة…)
موجودة داخل `Theme.xaml` بأسماء مطابقة لمتغيرات CSS، مثال:
`--muted-foreground` ← `MailMutedForegroundBrush`،
و`--avatar-peach` ← `MailAvatarPeachBrush`.

## كيف يعمل الثيم

- **أسماء مخصصة جاهزة:** اسحب أي `SolidColorBrush` بدلالة اسمه،
  مثل `{ThemeResource MailPrimaryBrush}`، وسيتبدل تلقائياً مع الوضعين.
- **تجاوز فرش النظام:** النصف الثاني من كل وضع (Light/Dark) يعيد تعريف
  فرش WinUI الافتراضية (`AccentFillColorDefaultBrush`،
  `TextFillColorPrimaryBrush`، `CardBackgroundFillColorDefaultBrush`،
  `ControlFillColorDefaultBrush` …) بنفس لوحة الألوان، لذا ترث
  كل العناصر الجاهزة (أزرار، حقول، قوائم، NavigationView) الثيم دون أي تعديل.
- **ستايلات جاهزة** بنفس المقاسات الأصلية: زر أساسي `MailPrimaryButtonStyle`
  (ارتفاع 36، انحناء 6)، زر ثانوي `MailSecondaryButtonStyle`،
  بطاقة `MailCardBorderStyle` (انحناء 8)، حقل نص `MailTextBoxStyle`
  (انحناء 10 وحدّ 1.3)، ونصوص `MailDisplayTextStyle` (Manrope ‏22 Bold)
  و`MailBodyTextStyle` (DM Sans ‏13 — الواجهة الأصلية مدمجة، حجمها 13px).

## شريط العنوان (TitleBar)

شريط العنوان بلون الـ Frame مستقل عن لون `--primary`: رمادي مزرقّ فاتح
في الوضع الفاتح (نص داكن فوقه) وداكن في الوضع الداكن (نص فاتح فوقه).
إذا استخدمت `AppWindow.TitleBar` في WinUI 3، عيّن ألوانه هكذا:

```csharp
var titleBar = AppWindow.TitleBar;
if (isDark)
{
    titleBar.BackgroundColor         = Color.FromArgb(255, 0x18, 0x1A, 0x20);
    titleBar.ForegroundColor         = Color.FromArgb(255, 0xE3, 0xE6, 0xEC);
    titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 0x2A, 0x2F, 0x3D);
}
else
{
    titleBar.BackgroundColor         = Color.FromArgb(255, 0xD6, 0xDD, 0xE8);
    titleBar.ForegroundColor         = Color.FromArgb(255, 0x1E, 0x24, 0x2D);
    titleBar.ButtonHoverBackgroundColor = Color.FromArgb(255, 0xB4, 0xC3, 0xD8);
}
titleBar.ButtonBackgroundColor         = Color.FromArgb(0, 0, 0, 0);
titleBar.ButtonForegroundColor         = titleBar.ForegroundColor;
titleBar.ButtonHoverForegroundColor    = titleBar.ForegroundColor;
titleBar.ButtonPressedBackgroundColor  = Color.FromArgb(0, 0, 0, 0);
titleBar.ButtonInactiveBackgroundColor = Color.FromArgb(0, 0, 0, 0);
titleBar.ButtonInactiveForegroundColor = Color.FromArgb(120, 0xEC, 0xF4, 0xF0);
titleBar.ButtonHoverBackgroundColor    = /* كما فوق */;
```

زر الإغلاق عند المرور عليه يصبح أحمر `#E7000F`. لا توجد خاصية مدمجة لذلك
في `AppWindow.TitleBar`؛ إذا أردت مطابقة تامة فاستخدم شريط عنوان مخصصاً
(Window.ExtendedTitleBar / `TitleBar` XAML control) ولّوّن زر الإغلاق بنفسك.

## ملاحظات مهمة

- **الثيم الأصلي مسطّح تماماً:** أسطح صلبة بلا تدرجات وبلا Mica/Acrylic.
  لتطابق الشكل أنصح بعدم تفعيل `MicaBackdrop`، لأنه يمزج لون النظام مع
  الخلفية ويغيّر الدرجات. إذا أردته رغم ذلك، ضعه وستبقى النصوص والحدود
  محافظة على ألوانها تقريباً.
- **الظلال:** في الويب الظلال خفيفة ومصبّغة بدرجة داكنة من اللوحة
  (`--shadow-float` و`--shadow-subtle`). `ThemeShadow` في WinUI لا يسمح
  بتلوين الظل، فأعطيتك قيم التمويه والإزاحة التقريبية
  (`MailShadowFloat` / `MailShadowSubtle`). للمطابقة الحرفية استخدم
  `DropShadowPanel` من WinUI CommunityToolkit.
- **حدّ الحقول 1.3px** مقصود في الأصل (أوضح من خطوط الفواصل). إن بدا
  غير حاد على شاشتك، غيّر `MailFieldBorderThickness` إلى `1`.
- **انحناء الزوايا:** 4 / 6 / 8 للحقول والبطاقات، 10 للحقول النصية،
  و16 للنوافذ المنبثقة والحوارات — جاهزة كـ `MailRadius*`.
- القيم المشتقة مثل `--field-focus` و`--field-bg` في الوضع الداكن
  (المبنية بـ `color-mix`) حُسبت ومثبتة كقيم Hex جاهزة في الملف.
