using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace BrowserUI.Common;

// UI language layer (Arabic / English).
//
// The shell builds almost every control in code, so instead of touching
// hundreds of call sites this translates at the tree level:
//   * T(text)   — exact phrase, then template ("{0} apps") lookup.
//   * Apply(x)  — walks a built subtree and translates TextBlock text,
//                 placeholders, tooltips, automation names and string
//                 contents; originals are kept so switching back to
//                 English restores the exact source strings.
// Switching language only needs: SetLanguage(...) + rebuild the screens
// (MainWindow.ApplyLanguage). The shell root also takes the language's
// FlowDirection (Apply sets it on the subtree root), so in Arabic the
// whole window mirrors — sidebar, caption buttons, tabs, toolbar and
// panels all flip sides — instead of only the text flowing RTL.
public static class Localizer
{
    public const string Arabic = "ar";
    public const string English = "en";

    private static string _lang = English;

    public static string Language => _lang;
    public static bool IsArabic => _lang == Arabic;
    public static bool IsRtl => _lang == Arabic;

    // Direction the whole window takes for the current language. Every
    // window root (main shell, download modals, app windows, dialogs) is
    // set to this so the layout itself mirrors in Arabic (RTL) and is
    // restored to LTR in English.
    public static FlowDirection ShellFlowDirection =>
        IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public static void ApplyFlowDirection(FrameworkElement? root)
    {
        if (root is not null) root.FlowDirection = ShellFlowDirection;
    }

    public static void SetLanguage(string? code) =>
        _lang = string.Equals(code, Arabic, StringComparison.OrdinalIgnoreCase) ? Arabic : English;

    /* ------------------------------------------------------------ phrases */

    // English source phrase -> Arabic. Entries containing {0}/{1} are
    // templates (matched after the exact lookup fails).
    private static readonly (string En, string Ar)[] Pairs =
    {
        // ---- generic actions / chrome
        ("OK", "حسنًا"),
        ("Cancel", "إلغاء"),
        ("Delete", "حذف"),
        ("Remove", "إزالة"),
        ("Edit", "تعديل"),
        ("Save", "حفظ"),
        ("Save changes", "حفظ التغييرات"),
        ("Projects", "المشاريع"),
        ("Projects for {0}", "مشاريع {0}"),
        ("Open {0} in tab", "فتح {0} في تبويب"),
        ("Add project", "إضافة مشروع"),
        ("Project name", "اسم المشروع"),
        ("Project URL", "رابط المشروع"),
        ("No projects yet.", "لا توجد مشاريع بعد."),
        ("No projects yet. Add them from the management page for this item.", "لا توجد مشاريع بعد — أضفها من صفحة إدارة هذا العنصر."),
        ("Close", "إغلاق"),
        ("Close tab", "إغلاق التبويب"),
        ("Close all tabs", "إغلاق كل التبويبات"),
        ("Add", "إضافة"),
        ("Apply", "تطبيق"),
        ("Allow", "السماح"),
        ("Block", "الحجب"),
        ("Dismiss", "تجاهل"),
        ("Next", "التالي"),
        ("Previous", "السابق"),
        ("Try again", "المحاولة مجددًا"),
        ("Try again — reload google.com", "المحاولة مجددًا — إعادة تحميل google.com"),
        ("Unlock", "فتح"),
        ("Unpin", "إلغاء التثبيت"),
        ("Pin to top", "تثبيت في الأعلى"),
        ("pinned", "مثبّت"),
        ("Unknown", "غير معروف"),
        ("None", "لا شيء"),
        ("Current", "الحالي"),
        ("Current account", "الحساب الحالي"),
        ("Current account {0}", "الحساب الحالي {0}"),
        ("Sign out", "تسجيل الخروج"),
        ("Could not open your account mail.", "تعذّر فتح بريد الحساب."),
        ("Resize account panel", "تغيير عرض لوحة الحساب"),
        ("Today", "اليوم"),
        ("Yesterday", "أمس"),
        ("Last week", "الأسبوع الماضي"),
        ("Auto", "تلقائي"),
        ("Gemini chat", "محادثة جيميناي"),
        ("Attach page context", "إرفاق سياق الصفحة"),
        ("Refresh page context", "تحديث سياق الصفحة"),
        ("Remove page context", "إزالة سياق الصفحة"),
        ("Page context", "سياق الصفحة"),
        ("chars", "حرفًا"),
        ("No page context attached", "لا يوجد سياق صفحة مرفق"),
        ("Page context is outdated, refresh it", "سياق الصفحة قديم، حدّثه"),
        ("Dock panel beside the page", "تثبيت اللوحة بجانب الصفحة"),
        ("Float over the page", "جعل اللوحة عائمة فوق الصفحة"),
        ("Pin panel (disable auto-hide)", "تثبيت اللوحة (إلغاء الإخفاء التلقائي)"),
        ("Unpin panel", "إلغاء تثبيت اللوحة"),
        ("The current page has not finished loading yet.", "لم تنتهِ الصفحة الحالية من التحميل بعد."),
        ("Could not read this page.", "تعذّرت قراءة هذه الصفحة."),
        ("This page has a password field. Select some text on the page first, then attach the context again.", "تحتوي هذه الصفحة على حقل كلمة مرور. حدّد بعض النص في الصفحة أولاً ثم أرفق السياق مجددًا."),
        ("No readable text was found on this page.", "لم يُعثر على أي نص قابل للقراءة في هذه الصفحة."),
        ("Copied the page context. Paste it into Gemini with Ctrl+V and send it there.", "تم نسخ سياق الصفحة. الصقه في جيميناي بـ Ctrl+V وأرسله من هناك."),
        ("The context was placed in Gemini. Press Send there to deliver it.", "وُضع السياق في جيميناي. اضغط «إرسال» هناك لتسليمه."),
        ("Could not open Gemini for this account.", "تعذّر فتح جيميناي لحساب هذا المستخدم."),
        ("Resize Gemini panel", "تغيير عرض لوحة جيميناي"),
        ("Sending page context to Gemini...", "جارٍ إرسال سياق الصفحة إلى جيميناي..."),
        ("ChatGPT chat", "محادثة شات جي بي تي"),
        ("Sending page context to ChatGPT...", "جارٍ إرسال سياق الصفحة إلى شات جي بي تي..."),
        ("Resize ChatGpt panel", "تغيير عرض لوحة شات جي بي تي"),
        ("Could not open ChatGpt for this account.", "تعذّر فتح شات جي بي تي لحساب هذا المستخدم."),
        ("The context was placed in ChatGpt. Press Send there to deliver it.", "وُضع السياق في شات جي بي تي. اضغط «إرسال» هناك لتسليمه."),
        ("Copied the page context. Paste it into ChatGpt with Ctrl+V and send it there.", "تم نسخ سياق الصفحة. الصقه في شات جي بي تي بـ Ctrl+V وأرسله من هناك."),
        ("Screenshot copied. Press Ctrl+V in the ChatGpt composer to attach it.", "نُسخت اللقطة. اضغط Ctrl+V في محرر شات جي بي تي لإرفاقها."),
        ("Could not paste the screenshot into ChatGpt.", "تعذّر لصق اللقطة في شات جي بي تي."),
        ("Automatically send page context to Gemini/ChatGPT (off = send manually with the attach button)", "إرسال سياق الصفحة تلقائياً إلى جيميناي/شات جي بي تي (إيقاف = إرسال يدوي بزر الإرفاق)"),
        ("When on, opening the Gemini or ChatGPT panel (or navigating with it open) sends the current page context automatically. When off, context is sent only when you press the paperclip attach button in the panel.", "عند التفعيل، فتح لوحة جيميناي أو شات جي بي تي (أو التنقل أثناء فتحها) يرسل سياق الصفحة الحالية تلقائياً. وعند الإيقاف، يُرسل السياق فقط عند ضغطك زر المشبك في اللوحة."),
        ("Capture page screenshot", "التقاط لقطة من الصفحة"),
        ("Could not capture the page screenshot.", "تعذّر التقاط لقطة من الصفحة."),
        ("Screenshot copied. Press Ctrl+V in the Gemini composer to attach it.", "نُسخت اللقطة. اضغط Ctrl+V في محرر جيميناي لإرفاقها."),
        ("Could not paste the screenshot into Gemini.", "تعذّر لصق اللقطة في جيميناي."),
        ("Capture screenshot region", "التقاط لقطة لمنطقة محددة من الصفحة"),
        ("Drag to select an area. Esc or right-click to cancel.", "اسحب لتحديد منطقة، وEsc أو الزر الأيمن للإلغاء."),
        ("Screenshot preview", "معاينة اللقطة"),
        ("Confirm", "موافق"),
        ("Take a new screenshot", "أخذ لقطة جديدة"),
        ("Don't show this preview again", "عدم إظهار هذه المعاينة مرة أخرى"),
        ("(not delivered to Gemini yet)", " (لم يُسلَّم لجيميناي بعد)"),

        // ---- screens / destinations
        ("Home", "الرئيسية"),
        ("Settings", "الإعدادات"),
        ("History", "السجل"),
        ("Downloads", "التنزيلات"),
        ("Bookmarks", "المفضلة"),
        ("All apps", "كل التطبيقات"),
        ("All tabs", "كل التبويبات"),
        ("New tab", "تبويب جديد"),
        ("Account", "الحساب"),
        ("Accounts", "الحسابات"),
        ("Manage accounts", "إدارة الحسابات"),
        ("Open workspace", "فتح مساحة العمل"),
        ("Open", "فتح"),
        ("Pick an account to open its workspace, or add a new one.", "اختر حسابًا لفتح مساحة عمله، أو أضف حسابًا جديدًا."),
        ("Create a new account workspace", "إنشاء مساحة عمل حساب جديد"),
        ("Email (cannot be changed)", "البريد الإلكتروني (لا يمكن تغييره)"),
        ("The email is the account identity and cannot be changed.", "البريد الإلكتروني هو هوية الحساب ولا يمكن تغييره."),
        ("Profile picture", "صورة البروفايل"),
        ("Profile picture set", "توجد صورة بروفايل"),
        ("No picture chosen", "لم يتم اختيار صورة"),
        ("Choose picture\u2026", "اختيار صورة\u2026"),
        ("Remove picture", "إزالة الصورة"),
        ("Could not read that picture.", "تعذّرت قراءة هذه الصورة."),
        ("Delete ({0}s)", "حذف ({0} ث)"),
        ("Delete available in {0}s", "الحذف متاح بعد {0} ثوانٍ"),
        ("Deleting {0} permanently removes everything related to this email ({1}) \u2014 its apps, bookmarks, history, tabs and stored data. This cannot be undone, and you will not be able to recover anything.", "سيؤدي حذف {0} نهائيًا إلى إزالة كل شيء متعلق بهذا البريد ({1}) \u2014 تطبيقاته ومفضلته وسجله وتبويباته وبياناته المخزنة. لا يمكن التراجع عن هذا، ولن تتمكن من استرجاع أي شيء."),
        ("No account matches \u201C{0}\u201D. Clear the search or add a new account.", "لا يوجد حساب مطابق لـ \u201C{0}\u201D. امسح البحث أو أضف حسابًا جديدًا."),
        ("+{0} more", "+{0} أخرى"),
        ("Add account", "إضافة حساب"),
        ("Add an account", "إضافة حساب"),
        ("Edit account", "تعديل الحساب"),
        ("Create account", "إنشاء حساب"),
        ("Personal information", "المعلومات الشخصية"),
        ("Application profile (autofill)", "الملف التطبيقي (التعبئة التلقائية)"),
        ("Security", "الأمان"),
        ("Account data password", "كلمة مرور بيانات الحساب"),
        ("Services this account uses", "الخدمات التي يستخدمها هذا الحساب"),
        ("No password needed — sign-ins stay inside this account's own browser profile. Keep passwords in your password manager.", "لا حاجة لكلمة مرور — يبقى تسجيل الدخول داخل بروفايل المتصفح الخاص بهذا الحساب. احتفظ بكلمات المرور في مدير كلمات المرور الخاص بك."),
        ("Drag to move", "اسحب للتحريك"),
        ("Resize account dialog", "تحجيم حوار الحساب"),
        ("Choosing a service does not connect it: no sign-in happens here. It only adds that site as an app of this account; you sign in later inside the site, in this account's own browser profile.", "اختيار خدمة لا يربطها فعليًا: لا يحدث أي تسجيل دخول هنا. يُضيف الموقع فقط كتطبيق لهذا الحساب؛ وتسجّل دخولك لاحقًا داخل الموقع ضمن بروفايل المتصفح الخاص بهذا الحساب."),
        ("Switch account", "تبديل الحساب"),
        ("Switch", "تبديل"),
        ("No active account", "لا يوجد حساب نشط"),
        ("Unknown account", "حساب غير معروف"),
        ("Your Browser", "متصفحك"),
        ("Tools and actions", "الأدوات والإجراءات"),
        ("Command palette", "لوحة الأوامر"),
        ("Menu", "القائمة"),
        ("Extensions", "الإضافات"),
        ("Site information", "معلومات الموقع"),
        ("Back", "رجوع"),
        ("Forward", "أمام"),
        ("Reload", "إعادة التحميل"),
        ("Stop loading", "إيقاف التحميل"),
        ("Reload (Ctrl+R)", "إعادة التحميل (Ctrl+R)"),
        ("Back (Alt+Left)", "رجوع (Alt+يسار)"),
        ("Forward (Alt+Right)", "أمام (Alt+يمين)"),
        ("Address and search", "العنوان والبحث"),
        ("Ask Google or type a URL", "اسأل Google أو اكتب رابطًا"),
        ("Ask Google", "اسأل Google"),
        ("Search Bing", "ابحث في Bing"),
        ("Search DuckDuckGo", "ابحث في DuckDuckGo"),
        ("Search Brave", "ابحث في Brave"),
        ("AI Mode", "الوضع الذكي"),
        ("Create images", "إنشاء صور"),
        ("Ask about files", "اسأل عن الملفات"),
        ("Brainstorm", "عصف ذهني"),
        ("Add shortcut", "إضافة اختصار"),
        ("Search by voice", "البحث بالصوت"),
        ("Search by image", "البحث بالصورة"),
        ("Create an image of ", "أنشئ صورة لـ "),
        ("Ask about this file: ", "اسأل عن هذا الملف: "),
        ("Help me brainstorm ideas for ", "ساعدني في عصف ذهني لأفكار عن "),
        ("Bookmark this page", "أضف هذه الصفحة إلى المفضلة"),
        ("Bookmark this tab (Ctrl+D)", "أضف هذا التبويب إلى المفضلة (Ctrl+D)"),
        ("Edit bookmark", "تعديل المفضلة"),
        ("Install as app", "تثبيت كتطبيق"),
        ("Installed as app", "مثبّتة كتطبيق"),
        ("Installed as app — open Apps", "مثبّتة كتطبيق — افتح التطبيقات"),
        ("Installed as app — open app window", "مثبّتة كتطبيق — افتح نافذة التطبيق"),
        ("Install page as app", "تثبيت الصفحة كتطبيق"),
        ("Install app", "تثبيت تطبيق"),
        ("Show in the in-app Apps page", "إظهار في صفحة التطبيقات داخل المتصفح"),
        ("Create a Windows shortcut (Desktop and Start menu)", "إنشاء اختصار ويندوز (سطح المكتب وقائمة ابدأ)"),
        ("Show installed apps in the in-app Apps page", "إظهار التطبيقات المثبّتة في صفحة التطبيقات داخل المتصفح"),
        ("Create a Windows shortcut when installing an app", "إنشاء اختصار ويندوز عند تثبيت تطبيق"),
        ("Add this app to the Apps page inside Browser UI.", "إضافة هذا التطبيق إلى صفحة التطبيقات داخل Browser UI."),
        ("Create a Windows shortcut that opens this site in its own app window, without the main Browser UI window.", "إنشاء اختصار ويندوز يفتح هذا الموقع في نافذة تطبيق مستقلة، دون النافذة الرئيسية لـ Browser UI."),
        ("New installs appear on the Apps page inside Browser UI. Turn off to install as a Windows shortcut only by default.", "التثبيتات الجديدة تظهر في صفحة التطبيقات داخل Browser UI. عطّل هذا الخيار للتثبيت كاختصار ويندوز فقط افتراضيًا."),
        ("Creates Desktop and Start menu shortcuts that open the installed site in its own app window.", "ينشئ اختصارات على سطح المكتب وقائمة ابدأ تفتح الموقع المثبّت في نافذة تطبيق مستقلة."),
        ("Create Windows shortcut for {0}", "إنشاء اختصار ويندوز لـ {0}"),
        ("Remove Windows shortcut for {0}", "إزالة اختصار ويندوز لـ {0}"),
        ("Open app", "فتح التطبيق"),
        ("Close app", "إغلاق التطبيق"),
        ("Install", "تثبيت"),
        ("Uninstall", "إلغاء التثبيت"),
        ("Uninstall app", "إلغاء تثبيت التطبيق"),
        ("Uninstall {0}?", "إلغاء تثبيت {0}؟"),
        ("This removes the app's Windows shortcut and icon. The site itself and your sign-in for this account are not deleted.", "سيتم حذف اختصار ويندوز الخاص بالتطبيق وأيقونته. لن يتم حذف الموقع نفسه ولا تسجيل دخولك لهذا الحساب."),
        ("Remove this app from the in-app Apps page too", "إزالة هذا التطبيق من صفحة التطبيقات داخل المتصفح أيضًا"),
        ("Installed apps", "التطبيقات المثبّتة"),
        ("Manage every installed app here, including shortcut-only installs that do not appear on the Apps page.", "إدارة كل تطبيق مثبّت من هنا، بما فيه تثبيتات الاختصار فقط التي لا تظهر في صفحة التطبيقات."),
        ("No installed apps yet. Use Install as app on any page.", "لا توجد تطبيقات مثبّتة بعد. استخدم «تثبيت كتطبيق» في أي صفحة."),
        ("In-app Apps page", "صفحة التطبيقات الداخلية"),
        ("Shortcut only", "اختصار فقط"),
        ("Windows shortcut", "اختصار ويندوز"),
        ("No Windows shortcut", "لا يوجد اختصار ويندوز"),
        ("Remove shortcut", "إزالة الاختصار"),
        ("Create shortcut", "إنشاء اختصار"),
        ("Access this site in a dedicated window on your computer", "الوصول إلى هذا الموقع في نافذة مخصصة على جهازك"),
        ("A shortcut will be created on the Desktop and in the Start menu.", "سيتم إنشاء اختصار على سطح المكتب وفي قائمة ابدأ."),
        ("No Windows shortcut will be created.", "لن يتم إنشاء أي اختصار ويندوز."),
        ("The app will appear on the in-app Apps page.", "سيظهر التطبيق في صفحة التطبيقات داخل المتصفح."),
        ("The app will not appear on the in-app Apps page (shortcut only).", "لن يظهر التطبيق في صفحة التطبيقات داخل المتصفح (اختصار فقط)."),
        ("You can uninstall it any time from Settings, under Installed apps.", "يمكنك إلغاء تثبيته في أي وقت من الإعدادات، قسم «التطبيقات المثبّتة»."),
        ("Refresh icon", "تحديث الأيقونة"),
        ("Could not fetch a new icon for this app.", "تعذر جلب أيقونة جديدة لهذا التطبيق."),
        ("Installing app", "جارٍ تثبيت التطبيق"),
        ("Installed", "تم التثبيت"),
        ("Fetching the site icon in high quality", "جلب أيقونة الموقع بجودة عالية"),
        ("Saving the app to the account vault", "حفظ التطبيق في خزنة الحساب"),
        ("Generating the app icon file", "إنشاء ملف أيقونة التطبيق"),
        ("Creating the Windows shortcut", "إنشاء اختصار ويندوز"),
        ("Windows shortcut (skipped)", "اختصار ويندوز (تم تخطيه)"),
        ("Open installed app", "فتح التطبيق المثبّت"),
        ("Add app", "إضافة تطبيق"),
        ("Open in tab", "فتح في تبويب"),
        ("Open all in tabs", "فتح الكل في تبويبات"),
        ("Open all apps", "فتح كل التطبيقات"),
        ("Open file", "فتح الملف"),
        ("Show in folder", "إظهار في المجلد"),
        ("Folder", "المجلد"),
        ("Zoom", "تكبير"),
        ("Print", "طباعة"),
        ("Find in page", "بحث في الصفحة"),
        ("No results", "لا توجد نتائج"),
        ("Close find", "إغلاق البحث"),
        ("Full screen", "ملء الشاشة"),
        ("Exit", "خروج"),

        // ---- home / manage
        ("Pick an account workspace or jump straight into a service.", "اختر مساحة عمل حساب أو انتقل مباشرة إلى خدمة."),
        ("Add, edit or remove accounts and their browser sessions.", "أضف حسابات أو عدّلها أو احذفها مع جلسات متصفحها."),
        ("Edit, delete or add accounts", "تعديل الحسابات أو حذفها أو إضافتها"),
        ("Save account and app metadata as a JSON file", "احفظ بيانات الحسابات والتطبيقات في ملف JSON"),
        ("Open every account's apps in one place", "افتح تطبيقات كل الحسابات في مكان واحد"),
        ("Back to the account picker", "العودة إلى اختيار الحساب"),
        ("Search accounts", "البحث في الحسابات"),
        ("No apps yet", "لا توجد تطبيقات بعد"),
        ("No open tabs", "لا توجد تبويبات مفتوحة"),
        ("No history yet for this account.", "لا يوجد سجل لهذا الحساب بعد."),
        ("No downloads yet.", "لا توجد تنزيلات بعد."),
        ("No downloads match.", "لا توجد تنزيلات مطابقة."),
        ("No matches.", "لا نتائج مطابقة."),
        ("Nothing to show", "لا شيء للعرض"),
        ("Clear history", "مسح السجل"),
        ("Remove all history for this account", "حذف كل سجل هذا الحساب"),

        // ---- history page (Chrome-style manager)
        ("Search history", "بحث في السجل"),
        ("Sort by", "فرز حسب"),
        ("Newest first", "الأحدث أولًا"),
        ("Oldest first", "الأقدم أولًا"),
        ("Title A-Z", "العنوان أ-ي"),
        ("Title Z-A", "العنوان ي-أ"),
        ("Site A-Z", "الموقع أ-ي"),
        ("Site Z-A", "الموقع ي-أ"),
        ("{0} visits", "{0} زيارة"),
        ("{0} entries", "{0} إدخال"),
        ("Clear browsing data", "مسح بيانات التصفح"),
        ("Time range", "النطاق الزمني"),
        ("Last hour", "آخر ساعة"),
        ("Last 24 hours", "آخر 24 ساعة"),
        ("Last 7 days", "آخر 7 أيام"),
        ("Last 4 weeks", "آخر 4 أسابيع"),
        ("All time", "كل الوقت"),
        ("Clear {0} history entries in the selected time range. This cannot be undone.", "سيتم مسح {0} من إدخالات السجل في النطاق الزمني المحدد. لا يمكن التراجع."),
        ("Clearing history only — bookmarks, apps and downloads stay.", "يُمسح السجل فقط — تبقى المفضلة والتطبيقات والتنزيلات."),
        ("Remove from history", "إزالة من السجل"),
        ("Copy URL", "نسخ الرابط"),
        ("Select all listed history", "تحديد كل السجل المعروض"),
        ("Select or clear every history entry listed on this page.", "تحديد أو إلغاء تحديد كل إدخالات السجل المعروضة في هذه الصفحة."),
        ("Delete selected history", "حذف السجل المحدد"),
        ("The selected history entries are removed from this account. This cannot be undone.", "ستُحذف إدخالات السجل المحددة من هذا الحساب. لا يمكن التراجع."),
        ("No history matches \u201C{0}\u201D.", "لا يوجد في السجل ما يطابق \u201C{0}\u201D."),
        ("From", "من"),
        ("To", "إلى"),
        ("From date", "من تاريخ"),
        ("To date", "إلى تاريخ"),
        ("Clear dates", "مسح التواريخ"),
        ("Page {0} of {1}", "صفحة {0} من {1}"),
        ("Go to page {0}", "الانتقال إلى الصفحة {0}"),
        ("Per page", "في الصفحة"),
        ("Entries without a recorded date are hidden while a date range is set.", "تُخفى الإدخالات بلا تاريخ مسجل أثناء تعيين نطاق زمني."),
        ("No history in this date range.", "لا يوجد سجل في هذا النطاق الزمني."),
        ("History is empty for this account. Pages and searches you open will appear here.", "السجل فارغ لهذا الحساب. ستظهر هنا الصفحات وعمليات البحث التي تفتحها."),

        // ---- settings
        ("Downloads folder (blank = system Downloads)", "مجلد التنزيلات (فارغ = مجلد التنزيلات في النظام)"),
        ("Search engine", "محرك البحث"),
        ("Theme", "المظهر"),
        ("Light", "فاتح"),
        ("Dark", "داكن"),
        ("Language", "اللغة"),
        ("Display language", "لغة العرض"),
        ("Switch the app language instantly.", "بدّل لغة التطبيق فورًا."),
        ("Arabic", "العربية"),
        ("English", "الإنجليزية"),
        ("Suspend background tabs after (minutes, 0 = never)", "تعليق التبويبات الخلفية بعد (بالدقائق، 0 = أبدًا)"),
        ("Hide Google's left navigation rail (it duplicates the app sidebar)", "إخفاء شريط تنقل Google الأيسر (يكرر شريط التطبيق الجانبي)"),
        ("Hides Google's own 64px rail on google.* search pages. Service sites such as Gmail and Drive are never affected.", "يخفي شريط Google الداخلي (64 بكسل) في صفحات بحث google.* فقط. لا يتأثر Gmail أو Drive أو بقية الخدمات."),
        ("Backup", "النسخ الاحتياطي"),
        ("A backup contains accounts, apps, bookmarks, history and settings (BrowserUI data file). Sign-in cookies are not included — you will sign in again after a restore.", "تحتوي النسخة الاحتياطية على الحسابات والتطبيقات والمفضلة والسجل والإعدادات (ملف بيانات BrowserUI). لا تتضمن كوكيز تسجيل الدخول — ستسجّل الدخول مرة أخرى بعد الاستعادة."),
        ("Save settings", "حفظ الإعدادات"),
        ("Apply the settings above", "تطبيق الإعدادات أعلاه"),
        ("Export backup", "تصدير نسخة احتياطية"),
        ("Save a Browser UI backup file now", "حفظ ملف نسخة احتياطية الآن"),
        ("Restore backup", "استعادة نسخة احتياطية"),
        ("Replace current data from a backup file", "استبدال البيانات الحالية من ملف نسخة احتياطية"),
        ("Settings saved.", "تم حفظ الإعدادات."),
        ("Backup saved. It contains accounts, apps, bookmarks, history and settings — no sign-in cookies.", "تم حفظ النسخة الاحتياطية. تحتوي الحسابات والتطبيقات والمفضلة والسجل والإعدادات — دون كوكيز تسجيل الدخول."),
        ("Backup restored.", "تمت استعادة النسخة الاحتياطية."),
        ("Restore failed", "فشلت الاستعادة"),
        ("Restore a backup?", "استعادة نسخة احتياطية؟"),
        ("Current data will be replaced entirely by the backup file.", "ستُستبدل البيانات الحالية بالكامل بملف النسخة الاحتياطية."),
        ("Current data will be replaced entirely by the backup file. All WKeepass passwords will be permanently erased; the backup does not contain them.", "ستُستبدل البيانات الحالية بالكامل بملف النسخة الاحتياطية. ستُمحى جميع كلمات مرور WKeepass نهائيًا، فالنسخة لا تحتويها."),
        ("Restore", "استعادة"),
        ("Not a Browser UI backup file.", "ليس ملف نسخة احتياطية لـ BrowserUI."),
        ("JSON backup", "نسخة JSON احتياطية"),
        ("JSON file", "ملف JSON"),

        // ---- settings page sections (Chrome-style layout)
        ("Your account, appearance, privacy and downloads in one place", "حسابك ومظهرك وخصوصيتك وتنزيلاتك في مكان واحد"),
        ("Search settings", "بحث في الإعدادات"),
        ("No matching settings.", "لا توجد إعدادات مطابقة."),
        ("You and Browser UI", "أنت وBrowser UI"),
        ("The active account workspace and your saved passwords", "مساحة عمل الحساب النشط وكلمات مرورك المحفوظة"),
        ("Profile: {0}", "الملف: {0}"),
        ("No active account", "لا يوجد حساب نشط"),
        ("Switch, add, edit or delete accounts", "تبديل الحسابات أو إضافتها أو تعديلها أو حذفها"),
        ("WKeepass password manager", "مدير كلمات مرور WKeepass"),
        ("Encrypted password vault for this account", "خزنة كلمات مرور مشفّرة لهذا الحساب"),
        ("Theme, language and the app sidebar", "المظهر واللغة والشريط الجانبي"),
        ("Light or dark shell colours", "ألوان فاتحة أو داكنة للواجهة"),
        ("Hide Google's left navigation rail", "إخفاء شريط تنقّل Google الأيسر"),
        ("Used when you type a search in the address bar", "يُستخدم عند كتابة بحث في شريط العنوان"),
        ("Default search provider", "مزود البحث الافتراضي"),
        ("Privacy and security", "الخصوصية والأمان"),
        ("Site permissions, protected browsing and security checks", "أذونات المواقع والتصفح الآمن وفحص الأمان"),
        ("Site permissions", "أذونات المواقع"),
        ("Camera, microphone, location and similar access that sites asked for — decisions saved with “remember” are listed here.", "الوصول إلى الكاميرا والميكروفون والموقع وما شابه مما طلبته المواقع — القرارات المحفوظة بخيار «تذكّر» تظهر هنا."),
        ("No site permissions saved yet.", "لا توجد أذونات مواقع محفوظة بعد."),
        ("Deny", "حجب"),
        ("Revoke", "سحب"),
        ("Clear all", "مسح الكل"),
        ("Clear all site permissions?", "مسح كل أذونات المواقع؟"),
        ("Every saved allow/deny decision will be removed. Sites will ask again the next time they need access.", "ستُزال كل قرارات السماح والحجب المحفوظة، وستسأل المواقع مجددًا عند احتياجها للوصول في المرة المقبلة."),
        ("Saved decisions", "القرارات المحفوظة"),
        ("{0} saved permissions", "{0} قرار إذن محفوظ"),
        ("History, with clearing by time range", "السجل، مع مسحه حسب النطاق الزمني"),
        ("Check a password against known breaches", "فحص كلمة مرور ضد التسربات المعروفة"),
        ("Only a short hash prefix is sent — the password itself never leaves this device and is never stored.", "يُرسل جزء قصير من بصمة كلمة المرور فقط — لا تغادر كلمة المرور نفسها هذا الجهاز ولا تُحفظ أبدًا."),
        ("Where new downloads are saved", "مكان حفظ التنزيلات الجديدة"),
        ("Leave empty to use the Windows Downloads folder", "اتركه فارغًا لاستخدام مجلد تنزيلات Windows"),
        ("Downloads page", "صفحة التنزيلات"),
        ("Progress, cancel and open finished downloads", "التقدّم والإلغاء وفتح التنزيلات المنتهية"),
        ("Installed apps, shortcuts and browser extensions", "التطبيقات المثبّتة والاختصارات وإضافات المتصفح"),
        ("Tabs and AI panels", "التبويبات ولوحات AI"),
        ("Background tab suspending and the AI chat panels", "تعليق التبويبات الخلفية ولوحات محادثة AI"),
        ("Frozen tabs keep their place and reload on return", "التبويبات المعلّقة تحتفظ بمكانها وتُعاد عند العودة"),
        ("Every open tab as a card", "كل تبويب مفتوح كبطاقة"),
        ("Backup and reset", "النسخ الاحتياطي وإعادة التعيين"),
        ("Export everything, restore from a file, or reset the settings above", "تصدير كل شيء، أو الاستعادة من ملف، أو إعادة تعيين الإعدادات أعلاه"),
        ("Reset settings", "إعادة تعيين الإعدادات"),
        ("Restore search, theme, downloads and tabs defaults (language and permissions kept)", "استعادة قيم البحث والمظهر والتنزيلات والتبويبات الافتراضية (تُحفظ اللغة والأذونات)"),
        ("Reset settings to defaults?", "إعادة تعيين الإعدادات إلى القيم الافتراضية؟"),
        ("Search engine, theme, downloads folder, tab suspending, the Google rail, AI context and the install defaults return to their defaults. Your language and saved site permissions are kept.", "تعود إعدادات محرك البحث والمظهر ومجلد التنزيلات وتعليق التبويبات وشريط Google وسياق AI وقيم التثبيت الافتراضية إلى قيمها الأصلية. تُحفظ لغتك وأذونات المواقع المحفوظة."),
        ("Reset", "إعادة تعيين"),
        ("About", "حول التطبيق"),
        ("Browser UI on this device", "Browser UI على هذا الجهاز"),
        ("Version", "الإصدار"),
        ("Data location", "مكان البيانات"),
        ("Active profile", "البروفايل النشط"),
        ("Default browser", "المتصفح الافتراضي"),
        ("Default", "الافتراضي"),
        ("Browser UI is the default browser", "Browser UI هو المتصفح الافتراضي"),
        ("Browser UI is not the default browser. Windows 11 only lets you choose it in Settings.", "Browser UI ليس المتصفح الافتراضي. يسمح Windows 11 باختياره فقط من الإعدادات."),
        ("Make default", "جعله الافتراضي"),
        ("Font size", "حجم الخط"),
        ("Text size on web pages (applies on top of page zoom)", "حجم النص في صفحات الويب (يُطبق فوق تكبير الصفحة)"),
        ("Very small", "صغير جدًا"),
        ("Small", "صغير"),
        ("Medium (recommended)", "متوسط (موصى به)"),
        ("Large", "كبير"),
        ("Very large", "كبير جدًا"),
        ("Page zoom", "تكبير الصفحة"),
        ("Default zoom for new tabs. The ⋮ menu zoom still adjusts the current tab.", "التكبير الافتراضي للتبويبات الجديدة. تكبير قائمة ⋮ ما زال يعدّل التبويب الحالي."),
        ("Show Gemini button", "إظهار زر Gemini"),
        ("Show the Gemini button in the address bar", "إظهار زر Gemini في شريط العنوان"),
        ("Show ChatGPT button", "إظهار زر ChatGPT"),
        ("Show the ChatGPT button in the address bar", "إظهار زر ChatGPT في شريط العنوان"),
        ("On startup", "عند بدء التشغيل"),
        ("Choose what opens when Browser UI starts", "اختر ما يفتح عند بدء Browser UI"),
        ("Account on startup", "الحساب عند بدء التشغيل"),
        ("Open the last account automatically", "فتح آخر حساب تلقائيًا"),
        ("Show the accounts page to choose an account", "إظهار صفحة الحسابات لاختيار حساب"),
        ("Open the last account automatically, or show the accounts page to choose an account each time", "فتح آخر حساب تلقائيًا، أو إظهار صفحة الحسابات لاختيار حساب في كل مرة"),
        ("Open on startup", "الفتح عند بدء التشغيل"),
        ("Continue where you left off", "المتابعة من حيث توقفت"),
        ("Open the new tab page", "فتح صفحة تبويب جديدة"),
        ("Open a specific page or set of pages", "فتح صفحة محددة أو مجموعة صفحات"),
        ("Specific page", "صفحة محددة"),
        ("Used when “Open a specific page” is selected above", "يُستخدم عند اختيار «فتح صفحة محددة» أعلاه"),
        ("Launch Browser UI when Windows starts", "تشغيل Browser UI عند بدء ويندوز"),
        ("Launch Browser UI automatically when you sign in to Windows (begin browsing instantly)", "تشغيل Browser UI تلقائيًا عند تسجيل الدخول إلى ويندوز (ابدأ التصفح فورًا)"),
        ("Open Browser UI automatically when you sign in to Windows", "فتح Browser UI تلقائيًا عند تسجيل الدخول إلى ويندوز"),
        ("Languages and translation", "اللغات والترجمة"),
        ("Translation and the languages websites see", "الترجمة واللغات التي تراها المواقع"),
        ("Use Google Translate", "استخدام Google Translate"),
        ("When on, Browser UI will offer to translate sites into your preferred language. It can also automatically translate sites.", "عند التفعيل، ستعرض Browser UI ترجمة المواقع إلى لغتك المفضلة. ويمكنها ترجمة المواقع تلقائيًا أيضًا."),
        ("Show translation prompt automatically on new pages", "إظهار رسالة الترجمة تلقائيًا عند فتح صفحات جديدة"),
        ("When on, the “Translate this page?” prompt appears automatically when a page in another language opens. You can still translate manually from the toolbar.", "عند التفعيل، تظهر رسالة «هل تريد ترجمة هذه الصفحة؟» تلقائيًا عند فتح صفحة بلغة أخرى. ويمكنك الترجمة يدويًا من شريط الأدوات في أي وقت."),
        ("Show the translation prompt automatically when a page in another language opens", "إظهار رسالة الترجمة تلقائيًا عند فتح صفحة بلغة أخرى"),
        ("Translate into this language", "الترجمة إلى هذه اللغة"),
        ("Default target language when you translate a page", "لغة الهدف الافتراضية عند ترجمة صفحة"),
        ("Automatically translate these languages", "ترجمة هذه اللغات تلقائيًا"),
        ("Pages in these languages are translated without asking.", "تُترجم الصفحات بهذه اللغات دون سؤال."),
        ("Never offer to translate these languages", "عدم عرض ترجمة هذه اللغات أبدًا"),
        ("You will not be offered a translation for pages in these languages.", "لن تُعرض عليك ترجمة الصفحات بهذه اللغات."),
        ("Websites in your languages", "المواقع بلغاتك"),
        ("Let websites know the languages you speak, in order. They'll show content in those languages, when possible.", "أخبر المواقع باللغات التي تتحدثها، بالترتيب. ستعرض محتوى بتلك اللغات إن أمكن."),
        ("Add languages", "إضافة لغات"),
        ("Spell check", "التدقيق الإملائي"),
        ("Check for spelling errors when you type text on web pages — applies after restarting Browser UI", "فحص الأخطاء الإملائية عند كتابة نص في صفحات الويب — يُطبق بعد إعادة تشغيل Browser UI"),

        // ---- sidebar management page (app://sidebar)
        ("Manage sidebar", "إدارة الشريط الجانبي"),
        ("Sidebar", "الشريط الجانبي"),
        ("Built-in buttons", "الأزرار المدمجة"),
        ("Custom buttons", "الأزرار المخصصة"),
        ("Add custom button", "إضافة زر مخصص"),
        ("Add custom sidebar button", "إضافة زر شريط جانبي مخصص"),
        ("Button name", "اسم الزر"),
        ("Action", "الإجراء"),
        ("Website", "موقع"),
        ("Internal page", "صفحة داخلية"),
        ("Panel", "لوحة"),
        ("Site URL", "رابط الموقع"),
        ("Icon source", "مصدر الأيقونة"),
        ("Auto (site favicon)", "تلقائي (أيقونة الموقع نفسها)"),
        ("Material icon", "أيقونة مادية"),
        ("Image file", "ملف صورة"),
        ("Letter tile", "حرف ملوّن"),
        ("Fallback icon", "أيقونة احتياطية"),
        ("Tile color (hex, for the letter icon)", "لون المربع (hex، لأيقونة الحرف)"),
        ("Button image", "صورة الزر"),
        ("Current image", "الصورة الحالية"),
        ("Preview — exactly how the button will look in the sidebar", "معاينة — كما سيظهر الزر في الشريط الجانبي تمامًا"),
        ("e.g. My dashboard", "مثال: لوحتي"),
        ("Fetching site icon…", "جارٍ جلب أيقونة الموقع…"),
        ("Site icon fetched from the website.", "تم جلب أيقونة الموقع من الموقع نفسه."),
        ("Could not fetch the site icon — the fallback icon will be used.", "تعذّر جلب أيقونة الموقع — ستُستخدم الأيقونة الاحتياطية."),
        ("Choose an image first.", "اختر صورة أولًا."),
        ("That image is too large (maximum 512 KB).", "الصورة كبيرة جدًا (الحد الأقصى 512 KB)."),
        ("No custom buttons yet. Add one with the form above.", "لا توجد أزرار مخصصة بعد. أضف واحدًا بالنموذج أعلاه."),
        ("Choose which buttons appear in the sidebar, and add your own buttons: website shortcuts (their own site icon is fetched automatically), internal pages or panels, with a custom name and icon. The app icon at the top always stays.", "اختر الأزرار التي تظهر في الشريط الجانبي، وأضف أزرارك الخاصة: اختصارات مواقع (تُجلب أيقونة الموقع نفسها تلقائيًا) أو صفحات داخلية أو لوحات، باسم وأيقونة مخصصين. تبقى أيقونة التطبيق في الأعلى دائمًا."),
        ("{0} visible buttons", "{0} زر ظاهر"),
        ("{0} custom buttons", "{0} زر مخصص"),
        ("Show {0}", "إظهار {0}"),
        ("Show or hide {0}", "إظهار أو إخفاء {0}"),
        ("Launch {0}", "تشغيل {0}"),
        ("Move {0} up", "نقل {0} لأعلى"),
        ("Move {0} down", "نقل {0} لأسفل"),
        ("Drag to reorder {0}", "اسحب لإعادة ترتيب {0}"),
        ("Drop to reorder", "أفلت لإعادة الترتيب"),
        ("Yours to reorder (drag a card's grip), edit or remove — add your own below", "لك إعادة ترتيبها (اسحب مقبض البطاقة) وتعديلها أو حذفها — وأضف مواقعك في الأسفل"),
        ("Drag a card's grip to reorder · click to launch it in its own window", "اسحب مقبض البطاقة لإعادة الترتيب · وانقر لتشغيلها في نافذتها"),
        ("New name for {0}", "الاسم الجديد لـ {0}"),
        ("New URL for {0}", "الرابط الجديد لـ {0}"),
        ("New tile color for {0}", "لون المربع الجديد لـ {0}"),
        ("Button action", "إجراء الزر"),
        ("Button icon", "أيقونة الزر"),
        ("Opens the bookmarks panel", "يفتح لوحة المفضلة"),
        ("Opens the apps panel", "يفتح لوحة التطبيقات"),
        ("Opens the social media panel", "يفتح لوحة السوشيال ميديا"),
        ("Opens the AI apps panel", "يفتح لوحة تطبيقات AI"),
        ("Opens the back-end panel", "يفتح لوحة الباك إند"),
        ("Opens the developer panel", "يفتح لوحة المطور"),
        ("Opens the design panel", "يفتح لوحة التصميم"),
        ("Opens the jobs panel", "يفتح لوحة التوظيف"),
        ("My sites", "مواقعي"),
        ("Opens the My sites page", "يفتح صفحة مواقعي"),
        ("Opens the account switcher", "يفتح مبدّل الحسابات"),
        ("Opens the settings page", "يفتح صفحة الإعدادات"),
        ("Social media panel", "لوحة السوشيال ميديا"),
        ("AI apps panel", "لوحة تطبيقات AI"),
        ("Back-end panel", "لوحة الباك إند"),
        ("Developer panel", "لوحة المطور"),
        ("Design panel", "لوحة التصميم"),
        ("Jobs panel", "لوحة التوظيف"),
        ("Show, hide or add sidebar buttons (websites, pages and panels)", "إظهار أو إخفاء أزرار الشريط الجانبي أو إضافة أزرار (مواقع وصفحات ولوحات)"),

        // ---- account form / vault
        ("Name", "الاسم"),
        ("Email", "البريد الإلكتروني"),
        ("Provider", "المزوّد"),
        ("Color (hex)", "اللون (hex)"),
        ("Emoji (optional avatar)", "إيموجي (صورة رمزية اختيارية)"),
        ("Avatar emoji (optional)", "إيموجي الصورة الرمزية (اختياري)"),
        ("Notes (optional)", "ملاحظات (اختياري)"),
        ("Anything to remember", "أي شيء تريد تذكّره"),
        ("Application profile (autofill)", "بيانات التقديم (الملء التلقائي)"),
        ("Saved once and filled into application forms with Autofill profile in the ⋮ menu. Leave blank anything a site should not receive.", "تُحفظ مرة واحدة وتُملأ في نماذج التقديم عبر «ملء البروفايل تلقائيًا» في قائمة ⋮. اترك فارغًا أي معلومة لا ينبغي أن يراها الموقع."),
        ("Full name", "الاسم الكامل"),
        ("Phone 1", "رقم الهاتف 1"),
        ("Phone 2", "رقم الهاتف 2"),
        ("Street", "الشارع"),
        ("City", "المدينة"),
        ("Postal code", "الرمز البريدي"),
        ("Address", "العنوان"),
        ("Country", "الدولة"),
        ("Region", "المنطقة"),
        ("Education", "الشهادة الدراسية"),
        ("e.g. William Alali", "مثال: William Alali"),
        ("+48 600 000 000", "+48 600 000 000"),
        ("Second phone (optional)", "رقم هاتف ثانٍ (اختياري)"),
        ("Street and number", "الشارع والرقم"),
        ("00-000", "00-000"),
        ("Full address (flat, building\u2026)", "العنوان الكامل (شقة، مبنى\u2026)"),
        ("Region / state (optional)", "المنطقة / المحافظة (اختياري)"),
        ("e.g. BSc Computer Science", "مثال: بكالوريوس علوم حاسب"),
        ("Autofill profile", "ملء البروفايل تلقائيًا"),
        ("Passwords and autofill", "كلمات المرور والملء التلقائي"),
        ("Fill", "ملء"),
        ("No saved passwords for this site.", "لا توجد كلمات مرور محفوظة لهذا الموقع."),
        ("Account info", "بيانات الحساب"),
        ("Not saved", "غير محفوظ"),
        ("Tap the copy button next to a value to copy it, then paste it anywhere.", "اضغط زر النسخ بجانب أي قيمة لنسخها، ثم الصقها في أي مكان."),
        ("Filled {0} field(s) from your profile.", "تم ملء {0} حقل من بروفايلك."),
        ("No fields on this page matched your saved profile. Fill the Application profile fields when editing this account, then try again.", "لا توجد في هذه الصفحة حقول تطابق بروفايلك المحفوظ. املأ حقول «بيانات التقديم» عند تعديل هذا الحساب ثم حاول مجددًا."),
        ("Autofill could not run on this page.", "تعذّر تشغيل الملء التلقائي في هذه الصفحة."),
        ("Application profile", "بيانات التقديم"),
        ("Full name, phones and address filled by Autofill profile in the \u22ee menu", "الاسم الكامل وأرقام الهاتف والعنوان تُملأ عبر «ملء البروفايل تلقائيًا» في قائمة \u22ee"),
        ("Edit profile", "تعديل البروفايل"),
        ("Services this account uses", "الخدمات التي يستخدمها هذا الحساب"),
        ("Import many accounts at once (CSV)", "استيراد عدة حسابات دفعة واحدة (CSV)"),
        ("Import metadata JSON (exported earlier)", "استيراد بيانات JSON الوصفية (مُصدَّرة سابقًا)"),
        ("No file chosen", "لم يُختر ملف"),
        ("Project name (optional)", "اسم المشروع (اختياري)"),
        ("Project name", "اسم المشروع"),
        ("URL (optional)", "الرابط (اختياري)"),
        ("Account data password", "كلمة مرور بيانات الحساب"),
        ("Account data password (optional)", "كلمة مرور بيانات الحساب (اختياري)"),
        ("Confirm account data password", "تأكيد كلمة مرور بيانات الحساب"),
        ("Repeat the account data password to confirm it.", "أعد كلمة مرور بيانات الحساب للتأكيد."),
        ("Repeat the password above", "أعد كلمة المرور أعلاه"),
        ("Current password", "كلمة المرور الحالية"),
        ("Current password (if locked)", "كلمة المرور الحالية (إن كان مقفلًا)"),
        ("New password", "كلمة المرور الجديدة"),
        ("New password (leave empty to keep)", "كلمة المرور الجديدة (اتركها فارغة للإبقاء)"),
        ("Repeat the new password", "أعد كلمة المرور الجديدة"),
        ("Confirm new password", "تأكيد كلمة المرور الجديدة"),
        ("Repeat the new data password to confirm it.", "أعد كلمة مرور البيانات الجديدة للتأكيد."),
        ("New data password for this account's encrypted database (minimum 4 characters).", "كلمة مرور بيانات جديدة لقاعدة هذا الحساب المشفّرة (4 أحرف على الأقل)."),
        ("Leave all password fields empty to keep things as they are.", "اترك كل حقول كلمة المرور فارغة للإبقاء على الوضع الحالي."),
        ("Remove password lock", "إزالة قفل كلمة المرور"),
        ("Store this account's database unlocked (no password). Anyone with the file can read it.", "تخزين قاعدة هذا الحساب دون قفل (بلا كلمة مرور). أي شخص يملك الملف يمكنه قراءتها."),
        ("Stored in this account's own encrypted database. Leave empty and the database is stored unlocked.", "تُحفظ في قاعدة هذا الحساب المشفّرة الخاصة. اتركها فارغة فتُحفظ القاعدة دون قفل."),
        ("Encrypts this account's stored apps, bookmarks and history with a password. This is not the sign-in password.", "يشفّر تطبيقات هذا الحساب ومفضلته وسجله بكلمة مرور. هذه ليست كلمة مرور تسجيل الدخول."),
        ("The account's current data password. Required to change or remove the lock.", "كلمة مرور بيانات الحساب الحالية. مطلوبة لتغيير القفل أو إزالته."),
        ("This account's data is password-protected. Enter the current password to change or remove the lock.", "بيانات هذا الحساب محمية بكلمة مرور. أدخل كلمة المرور الحالية لتغيير القفل أو إزالته."),
        ("Account locked", "الحساب مقفل"),
        ("Incorrect account data password.", "كلمة مرور بيانات الحساب غير صحيحة."),
        ("Enter the account data password.", "أدخل كلمة مرور بيانات الحساب."),
        ("Decrypts this account's stored apps, bookmarks and history.", "يفك تشفير تطبيقات هذا الحساب ومفضلته وسجله المحفوظة."),
        ("Could not change the account data password.", "تعذّر تغيير كلمة مرور بيانات الحساب."),
        ("Account data not found.", "لم يتم العثور على بيانات الحساب."),
        ("Account vault is missing required tables.", "خزانة الحساب تفتقد جداول مطلوبة."),
        ("Password too short (minimum 4 characters).", "كلمة المرور قصيرة (4 أحرف على الأقل)."),
        ("Master key is corrupt.", "المفتاح الرئيسي تالف."),
        ("Vault blob too short / corrupt.", "بيانات الخزانة قصيرة أو تالفة."),
        ("This removes the account, its apps, bookmarks, history and open tabs from Browser UI. The browser sign-in data for this account will no longer be used.", "سيحذف هذا الحساب وتطبيقاته ومفضلته وسجله وتبويباته المفتوحة من BrowserUI. لن تُستخدم بيانات تسجيل الدخول لهذا الحساب بعد الآن."),
        ("Switching closes the open tabs and saves their addresses to restore when you return.", "التبديل يغلق التبويبات المفتوحة ويحفظ عناوينها لاستعادتها عند العودة."),
        ("Drag to move", "اسحب للتحريك"),
        ("Drag to move · Double-click to maximize or restore", "اسحب للتحريك · نقر مزدوج للتكبير أو الاستعادة"),
        ("Resize", "تغيير الحجم"),
        ("Resize switcher", "تغيير حجم المبدّل"),

        // ---- downloads
        ("Downloading", "جارٍ التنزيل"),
        ("Downloading…", "جارٍ التنزيل…"),
        ("inProgress", "جارٍ"),
        ("completed", "مكتمل"),
        ("cancelled", "ملغى"),
        ("interrupted", "متوقف"),
        ("Cancel download", "إلغاء التنزيل"),
        ("Search downloads", "البحث في التنزيلات"),
        ("Open Downloads page", "فتح صفحة التنزيلات"),
        ("Open downloads folder", "فتح مجلد التنزيلات"),
        ("Downloaded successfully", "تم التحميل بنجاح"),
        ("Open folder", "فتح المجلد"),
        ("Delete selected downloads", "حذف التنزيلات المحددة"),
        ("Delete all downloads", "حذف كل التنزيلات"),
        ("Select all listed downloads", "تحديد كل التنزيلات المعروضة"),
        ("Select or clear every download listed on this page", "تحديد كل التنزيلات المعروضة في هذه الصفحة أو إلغاء تحديدها"),
        ("{0} downloads", "{0} تنزيل"),
        ("The selected downloads are removed from the list and their files are deleted from disk. This cannot be undone.", "ستُحذف التنزيلات المحددة من القائمة وتُحذف ملفاتها من القرص. لا يمكن التراجع."),
        ("All downloads are removed from the list and their files are deleted from disk. This cannot be undone.", "ستُحذف كل التنزيلات من القائمة وتُحذف ملفاتها من القرص. لا يمكن التراجع."),

        // ---- WKeepass page + capture/autofill bridge
        ("Unlock the account first.", "افتح خزنة الحساب أولًا."),
        ("Master password (8+ characters). It cannot be recovered.", "كلمة المرور الرئيسية (8 أحرف على الأقل). لا يمكن استرجاعها."),
        ("Confirm password", "تأكيد كلمة المرور"),
        ("Create", "إنشاء"),
        ("Passwords must match and have 8+ characters.", "يجب تطابق كلمتي المرور وأن تكونا 8 أحرف على الأقل."),
        ("Master password", "كلمة المرور الرئيسية"),
        ("Wrong password.", "كلمة المرور خاطئة."),
        ("Lock", "قفل"),
        ("Search", "بحث"),
        ("No entries", "لا إدخالات"),
        ("Copy user", "نسخ اسم المستخدم"),
        ("Copy password", "نسخ كلمة المرور"),
        ("Copy TOTP", "نسخ رمز التحقق"),
        ("Generate TOTP", "إنشاء رمز التحقق"),
        ("Hide TOTP", "إخفاء رمز التحقق"),
        ("Show password", "إظهار كلمة المرور"),
        ("Hide password", "إخفاء كلمة المرور"),
        ("Clear text", "مسح النص"),
        ("Options", "خيارات"),
        ("Open site", "فتح الموقع"),
        ("Last used", "آخر استخدام"),
        ("Delete entry?", "حذف الإدخال؟"),
        ("Username", "اسم المستخدم"),
        ("Password", "كلمة المرور"),
        ("TOTP secret or otpauth:// URI", "سر التحقق بخطوتين أو رابط otpauth://"),
        ("Notes", "ملاحظات"),
        ("Tags", "الوسوم"),
        ("Generate password", "توليد كلمة مرور"),
        ("Add entry", "إضافة إدخال"),
        ("Edit entry", "تعديل الإدخال"),
        ("Title is required.", "العنوان مطلوب."),
        ("Change password", "تغيير كلمة المرور"),
        ("Change master password", "تغيير كلمة المرور الرئيسية"),
        ("Current master password", "كلمة المرور الرئيسية الحالية"),
        ("New master password (8+ characters)", "كلمة المرور الرئيسية الجديدة (8 أحرف على الأقل)"),
        ("Confirm new password", "تأكيد كلمة المرور الجديدة"),
        ("New passwords must match and have 8+ characters.", "يجب تطابق كلمتي المرور الجديدتين وأن تكونا 8 أحرف على الأقل."),
        ("Export encrypted", "تصدير مشفّر"),
        ("Import encrypted", "استيراد مشفّر"),
        ("Export password (8+ characters)", "كلمة مرور التصدير (8 أحرف على الأقل)"),
        ("Confirm export password", "تأكيد كلمة مرور التصدير"),
        ("Export passwords must match and have 8+ characters.", "يجب تطابق كلمتي مرور التصدير وأن تكونا 8 أحرف على الأقل."),
        ("The export file is encrypted with this password. If you lose it, the file cannot be recovered.", "ملف التصدير مشفّر بكلمة المرور هذه. إن فقدتها لا يمكن استرجاع الملف."),
        ("Encrypted WKeepass file", "ملف WKeepass مشفّر"),
        ("Exported encrypted WKeepass file.", "تم تصدير ملف WKeepass المشفّر."),
        ("Import password", "كلمة مرور الاستيراد"),
        ("Continue", "متابعة"),
        ("Wrong import password or damaged file.", "كلمة مرور الاستيراد خاطئة أو الملف تالف."),
        ("{0} conflicting entries will be replaced or skipped.", "سيتم استبدال {0} إدخال متعارض أو تخطيه."),
        ("Replace conflicts", "استبدال المتعارضات"),
        ("Skip conflicts", "تخطي المتعارضات"),
        ("Imported {0} entries.", "تم استيراد {0} إدخال."),
        ("Never ask for these sites", "عدم السؤال لهذه المواقع"),
        ("Never ask for this site", "عدم السؤال أبدًا لهذا الموقع"),
        ("Storing the TOTP secret next to the password weakens the second factor.", "تخزين سر التحقق بخطوتين بجانب كلمة المرور يضعف ميزة العامل الثاني."),
        ("Create master password", "إنشاء كلمة المرور الرئيسية"),
        ("Unlock WKeepass", "فتح WKeepass"),
        ("Save password?", "حفظ كلمة المرور؟"),
        ("Update saved password?", "تحديث كلمة المرور المحفوظة؟"),
        ("Update", "تحديث"),
        ("No", "لا"),
        ("WKeepass is locked", "WKeepass مقفل"),
        ("Password too short", "كلمة المرور قصيرة"),
        ("Already initialized", "مهيأ مسبقًا"),
        ("Account vault is closed", "خزنة الحساب مغلقة"),
        ("WKeepass is not initialized", "WKeepass غير مهيأ"),
        ("Invalid Base32", "Base32 غير صالح"),
        ("Empty secret", "السر فارغ"),
        ("Only TOTP is supported", "يُدعم TOTP فقط"),
        ("Invalid TOTP parameters", "معاملات TOTP غير صالحة"),
        ("Unsupported hash", "خوارزمية غير مدعومة"),
        ("File deleted or moved", "حُذف الملف أو نُقل"),
        ("done", "تم"),
        ("failed", "فشل"),
        ("running", "جارٍ"),
        ("all", "الكل"),
        ("All", "الكل"),
        ("Done", "تم"),
        ("Failed", "فشل"),
        ("Running", "جارٍ"),
        ("Download", "تنزيل"),
        ("Pause", "إيقاف مؤقت"),
        ("Resume", "استئناف"),
        ("Retry", "إعادة المحاولة"),
        ("Paused", "متوقف مؤقتًا"),
        ("Paste a direct download link", "الصق رابط تحميل مباشر"),
        ("Download link", "رابط التنزيل"),
        ("Start download", "بدء التنزيل"),
        ("Pause download", "إيقاف التنزيل مؤقتًا"),
        ("Resume download", "استئناف التنزيل"),
        ("Active", "نشط"),
        ("Active {0}", "نشط {0}"),
        ("Retry download", "إعادة محاولة التنزيل"),
        ("Invalid link", "رابط غير صالح"),
        ("Paste a direct http(s) download link.", "الصق رابط تحميل مباشر يبدأ بـ http(s)."),
        ("{0} of {1}", "{0} من {1}"),
        ("Paused • {0}%", "متوقف • {0}%"),
        ("Failed: {0}", "فشل: {0}"),
        ("{0}m left", "تبقّى {0} دقيقة"),
        ("{0}s left", "تبقّى {0} ثانية"),
        ("{0}h {1}m left", "تبقّى {0}س {1}د"),

        // ---- download info / progress windows (IDM-style modal)
        ("New download", "تنزيل جديد"),
        ("Download Manager", "مدير التنزيلات"),
        ("Download Later", "تنزيل لاحقًا"),
        ("Download later", "تنزيل لاحقًا"),
        ("Start Download", "بدء التنزيل"),
        ("Download Now", "حمّل الآن"),
        ("Category", "الفئة"),
        ("New category", "فئة جديدة"),
        ("Category name", "اسم الفئة"),
        ("Save to", "حفظ في"),
        ("File name", "اسم الملف"),
        ("Browse", "استعراض"),
        ("Description", "الوصف"),
        ("Server", "الخادم"),
        ("Free: {0}", "المساحة الحرة: {0}"),
        ("Unknown size", "حجم غير معروف"),
        ("Invalid folder path.", "مسار مجلد غير صالح."),
        ("Preview is not available for this file", "المعاينة غير متاحة لهذا الملف"),
        ("Remember this path for \"{0}\" category", "تذكّر هذا المسار لفئة \"{0}\""),
        ("General", "عام"),
        ("Compressed", "مضغوط"),
        ("Documents", "المستندات"),
        ("Music", "الموسيقى"),
        ("Programs", "البرامج"),
        ("Videos", "الفيديو"),
        ("Download status", "حالة التنزيل"),
        ("Options on completion", "خيارات عند الاكتمال"),
        ("Security check", "فحص الأمان"),
        ("Open Google's security checkup and password manager for the signed-in account, or check a password against known breaches. The app stores nothing from these services.", "افتح فحص أمان غوغل ومدير كلماته للحساب المسجل، أو افحص كلمة سر ضد التسربات المعروفة. لا يخزن التطبيق أي شيء من هذه الخدمات."),
        ("Google Security Checkup", "فحص أمان حساب غوغل"),
        ("Your Google account's security page", "صفحة أمان حسابك في غوغل"),
        ("Google Password Manager", "مدير كلمات مرور غوغل"),
        ("Check saved passwords for leaks and reuse", "افحص كلمات السر المحفوظة بحثًا عن تسرب وإعادة استخدام"),
        ("Mozilla Monitor", "مراقب موزيلا"),
        ("Check whether your email appeared in breaches", "تحقق مما إذا ظهر بريدك في تسربات معروفة"),
        ("Have I Been Pwned", "هل تم اختراقي"),
        ("Browse known breaches and learn more", "تصفح التسربات المعروفة واعرف المزيد"),
        ("Password to check", "كلمة السر للفحص"),
        ("Check", "فحص"),
        ("Checking...", "جارٍ التحقق..."),
        ("Enter a password first.", "أدخل كلمة سر أولًا."),
        ("This password appeared {0} times in known data breaches. Do not use it.", "ظهرت كلمة السر هذه {0} مرة في تسربات بيانات معروفة. لا تستخدمها."),
        ("This password was not found in known breaches.", "لم تُعثر على كلمة السر هذه في التسربات المعروفة."),
        ("Could not reach the breach database. Check your connection and try again.", "تعذر الوصول إلى قاعدة التسربات. تحقق من الاتصال وحاول مجددًا."),
        ("Web and download protection", "حماية الويب والتنزيلات"),
        ("Microsoft Defender SmartScreen reputation checks are enabled for pages and downloads in this app. Known phishing and malware sites are blocked before loading, and finished downloads are scanned with Windows Defender when available.", "فحوص سمعة Microsoft Defender SmartScreen مفعّلة للصفحات والتنزيلات في هذا التطبيق. المواقع المعروفة بالتصيّد والبرمجيات الخبيثة تُحظر قبل تحميلها، والتنزيلات المكتملة تُفحص بـ Windows Defender عند توفره."),
        ("Microsoft collects reputation data as described in its privacy statement.", "تجمع Microsoft بيانات السمعة كما هو موضح في بيان الخصوصية الخاص بها."),
        ("Known malicious sites blocked: {0} (list updated {1}).", "مواقع خبيثة معروفة محظورة: {0} (حُدّثت القائمة {1})."),
        ("never", "أبدًا"),
        ("Update blocklist now", "تحديث قائمة الحظر الآن"),
        ("Download the latest known malicious-site list now", "تنزيل أحدث قائمة بالمواقع الخبيثة المعروفة الآن"),
        ("Blocked dangerous site", "موقع خطير محظور"),
        ("This site is on a known phishing or malware list and was blocked before it loaded: {0} Go back, or open it anyway only if you are sure it is safe.", "هذا الموقع ضمن قائمة تصيّد أو برمجيات خبيثة معروفة وحُظر قبل تحميله: {0} ارجع، أو افتحه رغم ذلك فقط إن كنت متأكدًا من سلامته."),
        ("Open anyway", "افتح رغم ذلك"),
        ("Go back", "رجوع"),
        ("Threat detected", "تم رصد تهديد"),
        ("Windows Defender found a threat in this file. It was not opened. Delete this download instead of running it.", "وجد Windows Defender تهديدًا في هذا الملف. لم يُفتح. احذف هذا التنزيل بدل تشغيله."),
        ("Scanned - no threats found", "تم الفحص — لا تهديدات"),
        ("Threat found - do not open this file", "وجد تهديد — لا تفتح هذا الملف"),
        ("Scanning for threats...", "جارٍ الفحص عن التهديدات..."),
        ("Virus scanner unavailable on this PC", "ماسح الفيروسات غير متاح على هذا الجهاز"),
        ("Virus scan could not finish", "تعذر إكمال فحص الفيروسات"),
        ("Not scanned (this file type is not scanned)", "لم يُفحص (نوع هذا الملف لا يُفحص)"),
        ("Extensions run code from their publishers inside this account's pages. Only install extensions you trust. Add an unpacked folder or a .zip/.crx file, and choose whether it is for all profiles or only this account.", "الإضافات تشغّل كودًا من ناشريها داخل صفحات هذا الحساب. ثبّت فقط الإضافات الموثوقة. أضف مجلدًا مفرغًا أو ملف .zip/.crx، واختر إن كانت لكل البروفايلات أم لهذا الحساب فقط."),
        ("For all profiles", "لكل البروفايلات"),
        ("Only this account", "لهذا الحساب فقط"),
        ("Checking this profile...", "جارٍ فحص هذا البروفايل..."),
        ("Open any website tab and this account's extensions will be planted automatically.", "افتح أي تبويب موقع وستُزرع إضافات هذا الحساب تلقائيًا."),
        ("{0} extension(s) are planted in this profile right now.", "({0}) إضافة مزروعة في هذا البروفايل الآن."),
        ("Extension status could not be read for this profile.", "تعذرت قراءة حالة الإضافات لهذا البروفايل."),
        ("Version {0} - Manifest V{1}", "الإصدار {0} — Manifest V{1}"),
        ("Manifest V2 extensions may not work", "إضافات Manifest V2 قد لا تعمل"),
        ("Needs a companion program (native messaging) and may not work in this app", "تحتاج برنامجًا مرافقًا (Native Messaging) وقد لا تعمل في هذا التطبيق"),
        ("Enabled", "مفعّلة"),
        ("Make this account only", "اجعلها لهذا الحساب فقط"),
        ("Make for all profiles", "اجعلها لكل البروفايلات"),
        ("Keep this extension only in the current account", "إبقاء هذه الإضافة في الحساب الحالي فقط"),
        ("Plant this extension in every profile", "زرع هذه الإضافة في كل بروفايل"),
        ("Remove extension?", "إزالة الإضافة؟"),
        ("Remove \"{0}\" from the registry and delete its local copy? Profiles that already have it will drop it the next time they open.", "إزالة \"{0}\" من السجل وحذف نسختها المحلية؟ البروفايلات التي فيها الإضافة ستسقطها في فتحها التالي."),
        ("Choose who gets this extension", "اختر من يحصل على هذه الإضافة"),
        ("Add extension from folder", "إضافة من مجلد"),
        ("Add extension from .zip or .crx", "إضافة من .zip أو .crx"),
        ("Pick an unpacked extension folder (manifest.json at its root)", "اختر مجلد إضافة مفرغًا (manifest.json في جذره)"),
        ("Pick a packed extension file (.zip or .crx)", "اختر ملف إضافة مضغوطًا (.zip أو .crx)"),
        ("No extensions here yet.", "لا إضافات هنا بعد."),
        ("Extensions for other accounts are managed from those accounts.", "إضافات الحسابات الأخرى تُدار من تلك الحسابات."),
        ("That folder has no manifest.json. Pick the extension's root folder (or its .zip/.crx file).", "ذلك المجلد لا يحتوي manifest.json. اختر جذر مجلد الإضافة (أو ملف .zip/.crx الخاص بها)."),
        ("No manifest.json found in that archive. Pick the extension's .zip or .crx file.", "لم يُعثر على manifest.json في ذلك الأرشيف. اختر ملف .zip أو .crx الخاص بالإضافة."),
        ("Browser extensions for all profiles or this account only", "إضافات المتصفح لكل البروفايلات أو لهذا الحساب فقط"),
        ("Status", "الحالة"),
        ("File size", "حجم الملف"),
        ("Downloaded", "تم تنزيله"),
        ("Transfer rate", "سرعة النقل"),
        ("Time left", "الوقت المتبقي"),
        ("Resume capability", "إمكانية الاستئناف"),
        ("Rename", "إعادة التسمية"),
        ("Confirm", "تأكيد"),
        ("Show details >>", "إظهار التفاصيل >>"),
        ("<< Hide details", "<< إخفاء التفاصيل"),
        ("Connecting...", "جارٍ الاتصال..."),
        ("Yes", "نعم"),
        ("Open the file when the download finishes", "فتح الملف عند انتهاء التنزيل"),
        ("Open the folder when the download finishes", "فتح المجلد عند انتهاء التنزيل"),

        // ---- bookmarks page
        ("Add bookmark", "إضافة مفضلة"),
        ("Add bookmark (title, URL, folder and scope)", "إضافة مفضلة (العنوان والرابط والمجلد والنطاق)"),
        ("Edit bookmark (title, URL, folder and scope)", "تعديل مفضلة (العنوان والرابط والمجلد والنطاق)"),
        ("New folder", "مجلد جديد"),
        ("New folder (this account or shared bookmarks)", "مجلد جديد (هذا الحساب أو المفضلة المشتركة)"),
        ("Rename folder", "إعادة تسمية المجلد"),
        ("Delete folder", "حذف المجلد"),
        ("Folder name", "اسم المجلد"),
        ("Parent folder", "المجلد الأب"),
        ("Bookmark folder", "مجلد المفضلة"),
        ("Bookmark scope", "نطاق المفضلة"),
        ("Bookmark title", "عنوان المفضلة"),
        ("Bookmark URL", "رابط المفضلة"),
        ("Title", "العنوان"),
        ("Url", "الرابط"),
        ("URL", "الرابط"),
        ("Scope", "النطاق"),
        ("Folder (type a new path like A/B to create it)", "المجلد (اكتب مسارًا جديدًا مثل A/B لإنشائه)"),
        ("Save bookmark", "حفظ المفضلة"),
        ("Create folder", "إنشاء مجلد"),
        ("Import bookmarks", "استيراد المفضلة"),
        ("Import bookmarks (Chrome HTML export, into shared bookmarks)", "استيراد المفضلة (تصدير Chrome بصيغة HTML إلى المفضلة المشتركة)"),
        ("Export bookmarks", "تصدير المفضلة"),
        ("Export bookmarks (Chrome HTML file)", "تصدير المفضلة (ملف HTML لكروم)"),
        ("Search bookmarks", "البحث في المفضلة"),
        ("Search bookmarks, URLs or folders", "ابحث في المفضلة أو الروابط أو المجلدات"),
        ("All folders", "كل المجلدات"),
        ("All bookmarks", "كل المفضلة"),
        ("Subfolders", "مجلدات فرعية"),
        ("Open folder {0}", "فتح المجلد {0}"),
        ("Filter by folder", "تصفية حسب المجلد"),
        ("Show the bookmarks of one folder only", "عرض مفضلة مجلد واحد فقط"),
        ("Quick filter", "تصفية سريعة"),
        ("Quickly narrow the listed folders and bookmarks", "تضييق المجلدات والمفضلة المعروضة بسرعة"),
        ("No quick filter", "بلا تصفية سريعة"),
        ("Empty folders", "مجلدات فارغة"),
        ("Folders with 1 bookmark", "مجلدات بمفضلة واحدة"),
        ("Bookmarks outside folders", "مفضلة خارج المجلدات"),
        ("Duplicate URLs", "روابط مكررة"),
        ("Select all", "تحديد الكل"),
        ("Select all listed bookmarks", "تحديد كل المفضلة المعروضة"),
        ("Select or clear every bookmark listed on this page", "تحديد أو إلغاء تحديد كل مفضلة في هذه الصفحة"),
        ("Delete selected", "حذف المحدد"),
        ("Delete selected bookmarks", "حذف المفضلة المحددة"),
        ("Delete all", "حذف الكل"),
        ("Delete all bookmarks", "حذف كل المفضلة"),
        ("Delete all bookmarks in this account and shared bookmarks", "حذف كل مفضلة هذا الحساب والمفضلة المشتركة"),
        ("The selected bookmarks are removed from this account and shared bookmarks. This cannot be undone.", "ستُحذف المفضلة المحددة من هذا الحساب ومن المفضلة المشتركة. لا يمكن التراجع."),
        ("All bookmarks in this account and shared bookmarks are removed. Folders and installed apps stay. This cannot be undone.", "ستُحذف كل مفضلة هذا الحساب والمفضلة المشتركة. تبقى المجلدات والتطبيقات المثبّتة. لا يمكن التراجع."),
        ("No bookmarks yet. Use the star in the address bar, or Add bookmark above.", "لا توجد مفضلة بعد. استخدم النجمة في شريط العنوان أو «إضافة مفضلة» أعلاه."),
        ("Collapse all", "طيّ الكل"),
        ("Collapse all folders", "طيّ كل المجلدات"),
        ("Expand all", "توسيع الكل"),
        ("Expand all folders", "توسيع كل المجلدات"),
        ("Collapse folder", "طيّ المجلد"),
        ("Expand folder", "توسيع المجلد"),
        ("Collapse group", "طيّ المجموعة"),
        ("Expand group", "توسيع المجموعة"),
        ("Empty folder", "مجلد فارغ"),
        ("No bookmarks", "لا توجد مفضلات"),
        ("Bookmarks panel", "لوحة المفضلة"),
        ("Resize bookmarks panel", "تغيير عرض لوحة المفضلة"),
        ("Apps panel", "لوحة التطبيقات"),
        ("Resize apps panel", "تغيير عرض لوحة التطبيقات"),
        ("No apps yet. Install any page as an app to see it here.", "لا توجد تطبيقات بعد. ثبّت أي صفحة كتطبيق لتظهر هنا."),
        ("Load more", "تحميل المزيد"),
        ("Load more bookmarks", "تحميل المزيد من المفضلة"),
        ("Select bookmark", "تحديد المفضلة"),
        ("Shared (all accounts)", "مشتركة (كل الحسابات)"),
        ("Shared ones are visible in every account", "المشتركة تظهر في كل الحسابات"),
        ("Export failed", "فشل التصدير"),
        ("Import failed", "فشل الاستيراد"),
        ("HTML file", "ملف HTML"),
        ("No new bookmarks in that file (everything is already in Shared bookmarks).", "لا مفضلة جديدة في الملف (كل ما فيه موجود أصلًا في المفضلة المشتركة)."),
        ("Imported {0} new bookmarks into Shared bookmarks ({1} folders created, {2} filed into their folders).", "تم استيراد {0} مفضلة جديدة إلى المفضلة المشتركة ({1} مجلد أُنشئ، {2} صُنّفت في مجلداتها)."),
        ("Exported {0} to {1}.", "تم تصدير {0} إلى {1}."),
        ("{0} selected bookmark", "مفضلة واحدة محددة"),
        ("{0} selected bookmarks", "{0} مفضلة محددة"),
        ("{0} bookmark", "مفضلة واحدة"),
        ("{0} bookmarks", "{0} مفضلة"),
        ("{0} folder", "مجلد واحد"),
        ("{0} folders", "{0} مجلد"),
        ("{0} subfolder", "مجلد فرعي واحد"),
        ("{0} subfolders", "{0} مجلد فرعي"),
        ("Nothing matches “{0}”.", "لا شيء يطابق «{0}»."),
        ("Nothing matches the quick filter “{0}”.", "لا شيء يطابق التصفية السريعة «{0}»."),
        ("Add bookmark in {0}", "إضافة مفضلة في {0}"),
        ("Rename folder {0}", "إعادة تسمية المجلد {0}"),
        ("Delete folder {0}", "حذف المجلد {0}"),
        ("Folder {0}", "مجلد {0}"),
        ("Select {0}", "تحديد {0}"),
        ("Edit {0}", "تعديل {0}"),
        ("Remove {0}", "إزالة {0}"),
        ("Install {0} as app", "تثبيت {0} كتطبيق"),
        ("Delete “{0}” and everything in it ({1}, {2})? This cannot be undone.", "حذف «{0}» وكل ما فيه ({1}، {2})؟ لا يمكن التراجع."),
        ("Delete {0}?", "حذف {0}؟"),
        ("Offer to translate loaded web pages. A popover asks for the target language before anything is translated.", "اقتراح ترجمة صفحات الويب المُحمَّلة. تظهر نافذة منبثقة لاختيار لغة الترجمة قبل ترجمة أي شيء."),
        ("Ask before translating pages", "السؤال قبل ترجمة الصفحات"),
        ("{0} (Shared)", "{0} (مشتركة)"),
        ("{0} · collapsed", "{0} · مطوي"),
        ("Expand folder {0} / {1}", "توسيع المجلد {0} / {1}"),
        ("Collapse folder {0} / {1}", "طيّ المجلد {0} / {1}"),
        ("Add bookmark in {0} / {1}", "إضافة مفضلة في {0} / {1}"),
        ("{0} selected", "{0} محدد"),
        ("Large folders (10+)", "مجلدات كبيرة (10+)"),

        // ---- apps page
        ("Search apps", "البحث في التطبيقات"),
        ("Search apps, projects or accounts", "ابحث في التطبيقات أو المشاريع أو الحسابات"),
        ("By account", "حسب الحساب"),
        ("By service", "حسب الخدمة"),
        ("Group apps by account", "تجميع التطبيقات حسب الحساب"),
        ("Group apps by service", "تجميع التطبيقات حسب الخدمة"),
        ("Click an app to launch it in its own window, like an installed app", "انقر أي تطبيق لتشغيله في نافذة مستقلة كتطبيق مثبّت"),
        ("Add app (install any page as an app: name, URL, service)", "إضافة تطبيق (ثبّت أي صفحة كتطبيق: الاسم والرابط والخدمة)"),
        ("Launch {0} as app", "تشغيل {0} كتطبيق"),
        ("Open {0} in a browser tab", "فتح {0} في تبويب"),
        ("Pin {0} to top", "تثبيت {0} في الأعلى"),
        ("Unpin {0}", "إلغاء تثبيت {0}"),
        ("Open all apps of {0} in tabs", "فتح كل تطبيقات {0} في تبويبات"),
        ("Group {0}", "مجموعة {0}"),
        ("{0} group {1}", "{0} المجموعة {1}"),
        ("{0} apps installed", "{0} تطبيق مثبّت"),
        ("{0} app installed", "تطبيق واحد مثبّت"),
        ("{0} pinned", "{0} مثبّت"),
        ("{0} accounts", "{0} حساب"),
        ("{0} account", "حساب واحد"),
        ("{0} apps", "{0} تطبيقات"),
        ("{0} sites", "{0} موقعًا"),
        ("{0} app", "تطبيق واحد"),

        // ---- tabs / workspace
        ("{0} open", "{0} مفتوح"),
        ("Active · {0}", "نشط · {0}"),
        ("Close {0}", "إغلاق {0}"),
        ("{0} open tab", "تبويب واحد مفتوح"),
        ("{0} open tabs", "{0} تبويب مفتوح"),
        ("{0} saved tab", "تبويب محفوظ واحد"),
        ("{0} saved tabs", "{0} تبويب محفوظ"),
        ("Selected: {0}", "المحدد: {0}"),
        ("Select account {0}", "اختيار الحساب {0}"),
        ("{0} · {1} open", "{0} · {1} مفتوح"),
        ("This tab crashed", "تعطّل هذا التبويب"),
        ("The page process stopped unexpectedly. Your account session is unaffected — reload the tab to continue.", "توقف عملية الصفحة بشكل غير متوقع. جلسة حسابك لم تتأثر — أعد تحميل التبويب للمتابعة."),
        ("Reload tab", "إعادة تحميل التبويب"),
        ("Reload this tab to continue", "أعد تحميل هذا التبويب للمتابعة"),
        ("Could not start browser engine", "تعذّر تشغيل محرك المتصفح"),
        ("Unsupported address", "عنوان غير مدعوم"),
        ("Use app://home, app://apps, app://social, app://ai, app://backend, app://developer, app://design, app://jobs, app://bookmarks, app://downloads, app://history, app://settings, app://sidebar or app://tabs.", "استخدم app://home أو app://apps أو app://social أو app://ai أو app://backend أو app://developer أو app://design أو app://jobs أو app://bookmarks أو app://downloads أو app://history أو app://settings أو app://sidebar أو app://tabs."),
        ("Use app://home, app://apps, app://social, app://ai, app://backend, app://developer, app://design, app://jobs, app://bookmarks, app://downloads, app://history, app://settings, app://sidebar, app://wkeepass, app://devtools, app://extensions or app://tabs.", "استخدم app://home أو app://apps أو app://social أو app://ai أو app://backend أو app://developer أو app://design أو app://jobs أو app://bookmarks أو app://downloads أو app://history أو app://settings أو app://sidebar أو app://wkeepass أو app://devtools أو app://extensions أو app://tabs."),
        ("Only http:// and https:// addresses can be opened. File, script and data URLs are blocked.", "يمكن فتح عناوين http:// و https:// فقط. روابط file وscript وdata محجوبة."),
        ("This looks like {0} for {1} — you are browsing as {2}.", "يبدو أن هذا {0} الخاص بـ {1} — وأنت تتصفح باسم {2}."),
        ("Enter the data password for {0}.", "أدخل كلمة مرور بيانات {0}."),

        // ---- permission prompt
        ("Remember this choice for this site and account", "تذكّر هذا الاختيار لهذا الموقع وهذا الحساب"),
        ("wants to use {0}.", "يطلب استخدام {0}."),
        ("Camera", "الكاميرا"),
        ("Microphone", "الميكروفون"),
        ("Geolocation", "الموقع الجغرافي"),
        ("Notifications", "الإشعارات"),
        ("ClipboardRead", "الحافظة (قراءة)"),
        ("ClipboardWrite", "الحافظة (كتابة)"),
        ("OtherSensors", "مستشعرات أخرى"),
        ("MultipleAutomaticDownloads", "تنزيلات تلقائية متعددة"),
        ("FileReadWrite", "قراءة/كتابة الملفات"),
        ("Autoplay", "التشغيل التلقائي"),
        ("WindowManagement", "إدارة النوافذ"),

        // ---- offline page
        ("NO SIGNAL FOUND", "لا توجد إشارة"),
        ("You're offline", "أنت غير متصل"),
        ("Our caveman climbed out of his cave, torch in hand, scanning the sky for a connection — and found none. Check your internet connection, then try again. Google will be right here.", "خرج رجل الكهف من كهفه وبيده الشعلة يبحث في السماء عن اتصال — ولم يجد شيئًا. تحقّق من اتصالك بالإنترنت ثم حاول مجددًا. Google سيكون هنا."),
        ("Still works without internet", "يعمل دون إنترنت"),
        ("Your bookmarks, history and apps are stored on this device and open normally offline.", "مفضلتك وسجلك وتطبيقاتك محفوظة على هذا الجهاز وتفتح عادةً دون إنترنت."),
        ("Failed site: www.google.com", "الموقع المتعذّر: www.google.com"),
        ("A faint, broken signal fading into the dawn sky", "إشارة خافتة مقطوعة تتلاشى في سماء الفجر"),
        ("Illustration: a cave mouth at dawn with torchlight inside, footprints leading out toward a faint broken signal", "رسم: فوهة كهف عند الفجر بداخلها ضوء شعلة وآثار أقدام تؤدي إلى إشارة خافتة مقطوعة"),

        // ---- page translation
        ("Translate this page?", "هل تريد ترجمة هذه الصفحة؟"),
        ("Translate page", "ترجمة الصفحة"),
        ("Translate", "ترجمة"),
        ("Show original", "عرض الأصل"),
        ("Translating…", "جارٍ الترجمة…"),
        ("Translated by Google", "مترجمة بواسطة Google"),
        ("This page is already in Arabic.", "هذه الصفحة بالعربية أصلًا."),
        ("Could not translate this page.", "تعذّرت ترجمة هذه الصفحة."),
        ("Ask before translating pages", "السؤال قبل ترجمة الصفحات"),
        ("Translate pages to Arabic automatically when they open", "ترجمة الصفحات إلى العربية تلقائيًا عند فتحها"),
        ("No thanks", "لا شكرًا"),
        ("Always translate pages like this", "ترجمة صفحات مثل هذه دائمًا"),
        ("Translate to", "الترجمة إلى"),
        ("Choose the language to translate this page into.", "اختر اللغة التي تُترجم إليها هذه الصفحة."),
        ("Translated to {0}.", "مترجمة إلى {0}."),
        ("Translation options", "خيارات الترجمة"),
        ("Powered by Google Translate", "بدعم من ترجمة Google"),
        ("Show this prompt automatically on new pages", "إظهار هذه الرسالة تلقائيًا عند فتح صفحات جديدة"),

        // ---- remaining shell labels / dynamic patterns
        ("QUICK START", "بدء سريع"),
        ("Commands", "الأوامر"),
        ("Expand", "توسيع"),
        ("Collapse", "طيّ"),
        ("Export", "تصدير"),
        ("Import", "استيراد"),
        ("Apps", "التطبيقات"),
        ("Social media", "السوشيال ميديا"),
        ("Manage apps", "إدارة التطبيقات"),
        ("Manage social media", "إدارة السوشيال ميديا"),
        ("AI apps", "تطبيقات AI"),
        ("Manage AI apps", "إدارة تطبيقات AI"),
        ("Resize AI apps panel", "تغيير حجم لوحة تطبيقات AI"),
        ("Add AI site", "إضافة موقع AI"),
        ("AI sites", "مواقع AI"),
        ("No AI sites yet. Add one with the form above.", "لا توجد مواقع AI بعد. أضف واحدًا بالنموذج أعلاه."),
        ("No AI sites yet. Add one from Manage AI apps.", "لا توجد مواقع AI بعد. أضف واحدًا من إدارة تطبيقات AI."),
        ("These AI sites are yours: edit or remove any of them, and add your own below", "هذه مواقع AI لك: عدّل أو احذف أيًا منها، وأضف مواقعك في الأسفل"),
        ("e.g. My AI assistant", "مثال: مساعد AI الخاص بي"),
        ("Back-end", "باك إند"),
        ("Developer", "المطور"),
        ("Manage Back-end", "إدارة الباك إند"),
        ("Manage Developer", "إدارة المطور"),
        ("Resize Back-end panel", "تغيير حجم لوحة الباك إند"),
        ("Resize Developer panel", "تغيير حجم لوحة المطور"),
        ("Add back-end site", "إضافة موقع باك إند"),
        ("Add developer site", "إضافة موقع مطور"),
        ("Add a custom back-end site (name, URL, brand color and icon)", "إضافة موقع باك إند مخصص (الاسم والرابط واللون والأيقونة)"),
        ("Add a custom developer site (name, URL, brand color and icon)", "إضافة موقع مطور مخصص (الاسم والرابط واللون والأيقونة)"),
        ("Back-end sites", "مواقع الباك إند"),
        ("Developer sites", "مواقع المطور"),
        ("No back-end sites yet. Add one with the form above.", "لا توجد مواقع باك إند بعد. أضف واحدًا بالنموذج أعلاه."),
        ("No back-end sites yet. Add one from Manage Back-end.", "لا توجد مواقع باك إند بعد. أضف واحدًا من إدارة الباك إند."),
        ("No developer sites yet. Add one with the form above.", "لا توجد مواقع مطور بعد. أضف واحدًا بالنموذج أعلاه."),
        ("No developer sites yet. Add one from Manage Developer.", "لا توجد مواقع مطور بعد. أضف واحدًا من إدارة المطور."),
        ("These back-end sites are yours: edit or remove any of them, and add your own below", "هذه مواقع الباك إند لك: عدّل أو احذف أيًا منها، وأضف مواقعك في الأسفل"),
        ("These developer sites are yours: edit or remove any of them, and add your own below", "هذه مواقع المطور لك: عدّل أو احذف أيًا منها، وأضف مواقعك في الأسفل"),
        ("Design", "التصميم"),
        ("Manage Design", "إدارة التصميم"),
        ("Resize Design panel", "تغيير حجم لوحة التصميم"),
        ("Add design site", "إضافة موقع تصميم"),
        ("Add a custom design site (name, URL, brand color and icon)", "إضافة موقع تصميم مخصص (الاسم والرابط واللون والأيقونة)"),
        ("Design sites", "مواقع التصميم"),
        ("No design sites yet. Add one with the form above.", "لا توجد مواقع تصميم بعد. أضف واحدًا بالنموذج أعلاه."),
        ("No design sites yet. Add one from Manage Design.", "لا توجد مواقع تصميم بعد. أضف واحدًا من إدارة التصميم."),
        ("These design sites are yours: edit or remove any of them, and add your own below", "هذه مواقع التصميم لك: عدّل أو احذف أيًا منها، وأضف مواقعك في الأسفل"),
        ("e.g. My design tool", "مثال: أداة التصميم الخاصة بي"),
        ("Jobs", "الوظائف"),
        ("Manage Jobs", "إدارة الوظائف"),
        ("Resize Jobs panel", "تغيير حجم لوحة الوظائف"),
        ("Add job site", "إضافة موقع وظائف"),
        ("Add a custom job site (name, URL, brand color and icon)", "إضافة موقع وظائف مخصص (الاسم والرابط واللون والأيقونة)"),
        ("Job sites", "مواقع الوظائف"),
        ("No job sites yet. Add one with the form above.", "لا توجد مواقع وظائف بعد. أضف واحدًا بالنموذج أعلاه."),
        ("No job sites yet. Add one from Manage Jobs.", "لا توجد مواقع وظائف بعد. أضف واحدًا من إدارة الوظائف."),
        ("These job sites are yours: edit or remove any of them, and add your own below", "هذه مواقع الوظائف لك: عدّل أو احذف أيًا منها، وأضف مواقعك في الأسفل"),
        ("e.g. My job board", "مثال: لوحة الوظائف الخاصة بي"),
        ("e.g. My API dashboard", "مثال: لوحة API الخاصة بي"),
        ("e.g. My dev tool", "مثال: أداة التطوير الخاصة بي"),
        ("Open in tabs — click to switch to separate windows", "فتح في تبويبات — انقر للتبديل إلى نوافذ منفصلة"),
        ("Open in separate windows — click to switch to tabs", "فتح في نوافذ منفصلة — انقر للتبديل إلى تبويبات"),
        ("Built-in", "مدمجة"),
        ("Custom", "مخصصة"),
        ("Add social site", "إضافة موقع تواصل"),
        ("Site name", "اسم الموقع"),
        ("Site URL", "رابط الموقع"),
        ("Brand color (hex, optional)", "لون العلامة (hex، اختياري)"),
        ("Icon", "الأيقونة"),
        ("Rename app", "إعادة تسمية التطبيق"),
        ("Site icon", "أيقونة الموقع"),
        ("No custom sites yet. Add one with the form above.", "لا توجد مواقع مخصصة بعد. أضف واحدًا بالنموذج أعلاه."),
        ("Built-in platforms are fixed; add your own sites below and manage them any time", "المنصات المدمجة ثابتة؛ أضف مواقعك الخاصة أدناه وأدرها في أي وقت"),
        ("Social sites", "مواقع التواصل"),
        ("No social sites yet. Add one with the form above.", "لا توجد مواقع تواصل بعد. أضف واحدًا بالنموذج أعلاه."),
        ("These sites are yours: rename or remove any of them, and add your own below", "هذه المواقع لك: أعد تسمية أو احذف أيًا منها، وأضف مواقعك في الأسفل"),
        ("Use app://home, app://apps, app://social, app://ai, app://backend, app://developer, app://design, app://jobs, app://bookmarks, app://downloads, app://history, app://settings or app://tabs.", "استخدم app://home أو app://apps أو app://social أو app://ai أو app://backend أو app://developer أو app://design أو app://jobs أو app://bookmarks أو app://downloads أو app://history أو app://settings أو app://tabs."),
        ("App", "تطبيق"),
        ("Bookmark", "مفضلة"),
        ("Service", "الخدمة"),
        ("Other", "أخرى"),
        ("Completed", "مكتمل"),
        ("Cancelled", "ملغى"),
        ("Locked", "مقفل"),
        ("Clear filters", "مسح التصفية"),
        ("Cancel sorting and clear all bookmark filters and search", "إلغاء الترتيب ومسح كل تصفية المفضلة والبحث"),
        ("Open tabs", "التبويبات المفتوحة"),
        ("Zoom in", "تكبير"),
        ("Zoom out", "تصغير"),
        ("App menu", "قائمة التطبيق"),
        ("App info", "معلومات التطبيق"),
        ("Copy link", "نسخ الرابط"),
        ("Reset zoom", "إعادة التكبير إلى 100%"),
        ("Find and edit", "البحث والتحرير"),
        ("Find next", "بحث تالٍ"),
        ("Undo", "تراجع"),
        ("Redo", "إعادة"),
        ("Cut", "قص"),
        ("Paste", "لصق"),
        ("Uninstall {0}", "إلغاء تثبيت {0}"),
        ("Account name *", "اسم الحساب *"),
        ("No password needed — sign-ins stay inside this account's own browser profile. Keep passwords in your password manager.", "لا حاجة لكلمة مرور — تبقى تسجيلات الدخول داخل ملف تعريف المتصفح الخاص بهذا الحساب. احتفظ بكلمات المرور في مدير كلمات المرور."),
        ("Optional — leave empty for no lock", "اختياري — اتركه فارغًا بلا قفل"),
        ("Columns: account_name,email,provider,color,service,app_name,url", "الأعمدة: account_name,email,provider,color,service,app_name,url"),
        ("Choose CSV…", "اختر ملف CSV…"),
        ("Choose JSON…", "اختر ملف JSON…"),
        ("Profiles + apps metadata only — no cookies or sign-in data.", "بيانات تعريف الملفات الشخصية والتطبيقات فقط — بلا كوكيز أو بيانات تسجيل دخول."),
        ("Shared = visible in every account", "المشتركة = ظاهرة في كل الحسابات"),
        ("Google, Microsoft, GitHub…", "Google أو Microsoft أو GitHub…"),
        ("Type an app, account, tab, bookmark or site…", "اكتب اسم تطبيق أو حساب أو تبويب أو مفضلة أو موقع…"),
        ("No account matches “{0}”. Clear the search or add a new account.", "لا يوجد حساب يطابق «{0}». امسح البحث أو أضف حسابًا جديدًا."),
        ("{0} app · Open workspace", "تطبيق واحد · فتح مساحة العمل"),
        ("{0} apps · Open workspace", "{0} تطبيقات · فتح مساحة العمل"),
        ("No apps yet. Use Add app above — or Install as app on any page — to turn a site into an app.", "لا توجد تطبيقات بعد. استخدم «إضافة تطبيق» أعلاه — أو «تثبيت كتطبيق» في أي صفحة — لتحويل موقع إلى تطبيق."),
        ("{0} — launch as app · {1}", "{0} — تشغيل كتطبيق · {1}"),
        ("Expand group {0}", "توسيع المجموعة {0}"),
        ("Collapse group {0}", "طيّ المجموعة {0}"),
        ("Add bookmark in {0} / {1}", "إضافة مفضلة في {0} / {1}"),
        ("Folder {0} / {1}", "المجلد {0} / {1}"),
        ("Exported {0} bookmark to {1}.", "تم تصدير مفضلة واحدة إلى {1}."),
        ("Exported {0} bookmarks to {1}.", "تم تصدير {0} مفضلة إلى {1}."),
        ("{0} · Today", "{0} · اليوم"),
        ("{0} · Yesterday", "{0} · أمس"),
        ("{0} · Last week", "{0} · الأسبوع الماضي"),
        ("Running {0}", "جارٍ {0}"),
        ("Done {0}", "تم {0}"),
        ("Failed {0}", "فشل {0}"),
        ("All {0}", "الكل {0}"),
        ("More actions for {0}", "إجراءات إضافية لـ {0}"),
        ("Downloading… {0}%", "جارٍ التنزيل… {0}%"),
        ("for {0}", "لـ {0}"),
        ("{0} (this account)", "{0} (هذا الحساب)"),
        ("Cancel - Cancel", "إلغاء - إلغاء"),
        ("Switch - Switch account", "تبديل - تبديل الحساب"),
        ("Save {0} as .wbpage file", "حفظ {0} كملف .wbpage"),
        ("e.g. Client Atlas", "مثال: Client Atlas"),
        ("e.g. client-x backend", "مثال: client-x backend"),
        ("(root)", "(الجذر)"),
        ("Save page as .wbpage file", "حفظ الصفحة كملف .wbpage"),

        // ---- .wbpage files / open + export messages
        ("Cannot open page file", "تعذّر فتح ملف الصفحة"),
        ("The file is not a valid .wbpage file.", "الملف ليس ملف .wbpage صالحًا."),
        ("No account", "لا يوجد حساب"),
        ("Create an account first, then open the .wbpage file again.", "أنشئ حسابًا أولًا ثم افتح ملف .wbpage مجددًا."),
        ("Unlock the {0} account in Browser UI first, then open the page file again.", "افتح قفل حساب {0} في Browser UI أولًا ثم افتح ملف الصفحة مجددًا."),
        ("Cannot save page", "تعذّر حفظ الصفحة"),
        ("Only http(s) pages can be saved as a .wbpage file.", "يمكن حفظ صفحات http(s) فقط كملف .wbpage."),
        ("Could not save file", "تعذّر حفظ الملف"),
        ("The page file could not be written to that location.", "تعذّرت كتابة ملف الصفحة في ذلك الموقع."),
        ("Browser UI web page", "صفحة ويب Browser UI"),
        ("The file was not found.", "لم يُعثر على الملف."),
        ("The file is too large to be a web page file.", "الملف أكبر من أن يكون ملف صفحة ويب."),
        ("This is not a Browser UI web page file.", "هذا ليس ملف صفحة ويب لـ Browser UI."),
        ("This file was created by a newer version of Browser UI.", "أُنشئ هذا الملف بإصدار أحدث من Browser UI."),
        ("The file does not contain a valid http(s) address.", "لا يحتوي الملف على عنوان http(s) صالح."),
        ("The file is damaged or is not valid JSON.", "الملف تالف أو ليس JSON صالحًا."),
        ("The file could not be read.", "تعذّرت قراءة الملف."),

        // ---- vault / sqlite errors surfaced by unlock prompts
        ("Vault index is corrupt.", "فهرس الخزانة تالف."),
        ("Vault database is missing from the index.", "قاعدة الخزانة مفقودة من الفهرس."),
        ("Vault file is corrupt or invalid.", "ملف الخزانة تالف أو غير صالح."),
        ("Vault extent too large.", "امتداد الخزانة كبير جدًا."),
        ("Header too large for superblock.", "الترويسة أكبر من أن تتسع في الكتلة الفائقة."),
        ("Invalid vault fingerprint.", "بصمة الخزانة غير صالحة."),
        ("Vault header is corrupt (SHA).", "ترويسة الخزانة تالفة (SHA)."),
        ("Unsupported file format version.", "إصدار صيغة الملف غير مدعوم."),
        ("Unsupported key derivation settings.", "إعدادات اشتقاق المفتاح غير مدعومة."),
        ("Invalid header length.", "طول الترويسة غير صالح."),
        ("Header is corrupt.", "الترويسة تالفة."),
        ("Serialize self-test failed.", "فشل الاختبار الذاتي للتسلسل."),
        ("Database payload is not a valid SQLite image.", "حمولة قاعدة البيانات ليست صورة SQLite صالحة."),
        ("Database image too large to serialize.", "صورة قاعدة البيانات أكبر من أن تُسلسل."),
        ("sqlite3_serialize failed — check the e_sqlite3 provider.", "فشل sqlite3_serialize — تحقق من موفر e_sqlite3."),
        ("SQLite handle unavailable.", "مقبض SQLite غير متاح."),
        ("SQLite handle invalid.", "مقبض SQLite غير صالح."),
        ("SQLite handle unavailable (connection closed?).", "مقبض SQLite غير متاح (هل أُغلق الاتصال؟)."),
        ("sqlite3_malloc64 failed.", "فشل sqlite3_malloc64."),

        // ---- developer tools page (app://devtools)
        ("Developer tools", "أدوات المطور"),
        ("Open DevTools (F12)", "فتح DevTools ‏(F12)"),
        ("Open DevTools", "فتح DevTools"),
        ("Target tab", "التبويب المستهدف"),
        ("No website tab is open in this account.", "لا يوجد تبويب موقع مفتوح في هذا الحساب."),
        ("Open a website tab first.", "افتح تبويب موقع أولًا."),
        ("The target tab has not loaded yet.", "لم يُحمَّل التبويب المستهدف بعد."),
        ("Native DevTools", "DevTools الأصلي"),
        ("Opens the full Chromium DevTools window (Elements, Console, Network, Sources, Application) for the target tab.", "يفتح نافذة DevTools الكاملة (Elements وConsole وNetwork وSources وApplication) للتبويب المستهدف."),
        ("Inspect a tab of this account: native DevTools, or extract its cookies, storage, live headers and likely tokens. Extraction runs only when you click, stays in memory, is never saved to the database or logs, and values stay masked until you copy them.", "افحص تبويبًا من هذا الحساب: DevTools الأصلي، أو استخرج كوكيزاته وتخزينه وترويساته الحية وتوكناته المحتملة. الاستخراج يعمل عند الضغط فقط ويبقى في الذاكرة، ولا يُحفظ أبدًا في قاعدة البيانات أو السجلات، وتبقى القيم مقنّعة حتى تنسخها."),
        ("Cookies", "الكوكيز"),
        ("Extract cookies", "استخراج الكوكيز"),
        ("Copy Cookie header", "نسخ ترويسة Cookie"),
        ("Extract cookies first.", "استخرج الكوكيز أولًا."),
        ("{0} cookies found for this site.", "تم العثور على {0} من الكوكيز لهذا الموقع."),
        ("No cookies for this URL.", "لا توجد كوكيز لهذا الرابط."),
        ("Could not read this site's cookies.", "تعذّرت قراءة كوكيز هذا الموقع."),
        ("Session", "جلسة"),
        ("Storage", "التخزين"),
        ("Extract storage", "استخراج التخزين"),
        ("{0} storage entries found.", "تم العثور على {0} إدخال تخزين."),
        ("No storage entries found.", "لم يتم العثور على إدخالات تخزين."),
        ("Local storage", "التخزين المحلي"),
        ("Session storage", "تخزين الجلسة"),
        ("Document cookie", "كوكيز المستند"),
        ("Live headers", "الترويسات الحية"),
        ("Start capture", "بدء الالتقاط"),
        ("Stop capture", "إيقاف الالتقاط"),
        ("Clear captured", "مسح الملتقط"),
        ("Capture is off.", "الالتقاط متوقف."),
        ("Capturing — {0} entries so far.", "جارٍ الالتقاط — {0} إدخال حتى الآن."),
        ("{0} entries captured.", "تم التقاط {0} إدخال."),
        ("No headers captured yet.", "لم تُلتقط ترويسات بعد."),
        ("Could not start header capture.", "تعذّر بدء التقاط الترويسات."),
        ("Token scan", "فحص التوكنات"),
        ("Scan page for tokens", "فحص الصفحة بحثًا عن توكنات"),
        ("Scanning…", "جارٍ الفحص…"),
        ("Found {0} possible tokens.", "تم العثور على {0} توكن محتمل."),
        ("No token patterns found.", "لم يتم العثور على أنماط توكنات."),
        ("Copy", "نسخ"),
        ("Copied", "تم النسخ"),
    };

    private static readonly Dictionary<string, string> Ar = BuildMap();
    private static readonly Dictionary<string, string> ArToEn = BuildReverseMap();
    private static readonly List<Template> Templates = BuildTemplates();

    private static Dictionary<string, string> BuildMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (en, ar) in Pairs)
        {
            map[en] = ar;
            // ALL-CAPS headings built with ToUpperInvariant() ("COMMANDS").
            var upper = en.ToUpperInvariant();
            if (!en.Contains('{') && upper != en && !map.ContainsKey(upper)) map[upper] = ar;
        }
        return map;
    }

    private static Dictionary<string, string> BuildReverseMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (en, ar) in Pairs)
        {
            if (en.Contains('{')) continue;
            if (!map.ContainsKey(ar)) map[ar] = en;
        }
        return map;
    }

    private sealed class Template
    {
        public required string Arabic { get; init; }
        public required Regex Pattern { get; init; }
        public required string Hint { get; init; }
        // Count phrases ("{0} apps") only match a numeric first capture, so a
        // sentence ending in the same noun is never rewritten.
        public required bool RequiresNumber { get; init; }
    }

    private static List<Template> BuildTemplates()
    {
        var list = new List<Template>();
        foreach (var (en, ar) in Pairs)
        {
            if (!en.Contains('{')) continue;
            var parts = Regex.Split(en, @"\{\d+\}");
            var pattern = "^" + string.Join("(.*?)", parts.Select(Regex.Escape)) + "$";
            // Quick pre-filter: the longest literal chunk must appear.
            var hint = parts.OrderByDescending(p => p.Length).FirstOrDefault() ?? "";
            var tail = parts.Length > 1 ? parts[^1].Trim() : "";
            list.Add(new Template
            {
                Arabic = ar,
                Pattern = new Regex(pattern, RegexOptions.Singleline | RegexOptions.CultureInvariant),
                Hint = hint.Trim(),
                RequiresNumber = en.StartsWith("{0}", StringComparison.Ordinal) && tail.Length > 0 && !tail.Contains(' '),
            });
        }
        // More specific templates (longer literal context) match first.
        list.Sort((a, b) => b.Hint.Length.CompareTo(a.Hint.Length));
        return list;
    }

    // Translates one UI string (exact phrase, then template). Unknown text
    // (page titles, app names, URLs, user data) is returned unchanged.
    public static string T(string? text)
    {
        if (string.IsNullOrEmpty(text) || !IsArabic) return text ?? string.Empty;
        if (Ar.TryGetValue(text, out var exact)) return exact;
        if (text.Length < 3 || text.Length > 240 || text.Contains('\n')) return text;
        foreach (var template in Templates)
        {
            if (template.Hint.Length > 0 && !text.Contains(template.Hint, StringComparison.Ordinal)) continue;
            var match = template.Pattern.Match(text);
            if (!match.Success) continue;
            if (template.RequiresNumber && !Regex.IsMatch(match.Groups[1].Value, @"^\d+$")) continue;
            return Regex.Replace(template.Arabic, @"\{(\d+)\}", m =>
            {
                var index = int.Parse(m.Groups[1].Value) + 1;
                return index < match.Groups.Count ? match.Groups[index].Value : "";
            });
        }
        return text;
    }

    // Formatted variant for strings built with placeholders at call sites
    // outside the visual tree (dialogs, messages).
    public static string F(string template, params object?[] args) =>
        string.Format(T(template), args);

    /* ------------------------------------------------------------ tree walk */

    private sealed class Originals
    {
        // Map: English source as last assigned by code (so English can be
        // restored). Shown: the last value Set returned (so a translation
        // can be recognised as our own output instead of a new source).
        public readonly Dictionary<string, string> Map = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Shown = new(StringComparer.Ordinal);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject, Originals>
        Stored = new();

    private static string Set(DependencyObject element, string property, string? current)
    {
        if (current is null) return string.Empty;
        if (current.Length == 0) return current;
        var store = Stored.GetOrCreateValue(element);
        var map = store.Map;
        var shown = store.Shown;
        bool hasOriginal = map.TryGetValue(property, out var original);
        bool hasShown = shown.TryGetValue(property, out var last);

        if (!IsArabic)
        {
            // Switching back to English: the element still displays our
            // Arabic output, so restore the source we stored for it.
            if (hasOriginal && hasShown && current == last && original != last)
            {
                shown[property] = original!;
                return original!;
            }
            // A fresh/English assignment becomes the new source.
            map[property] = current;
            shown[property] = current;
            return current;
        }

        // Arabic active: fresh source text (rebuild or dynamic assignment).
        if (hasOriginal && current == original)
        {
            var tr = T(current);
            shown[property] = tr;
            return tr;
        }
        // Already showing our translation.
        if (hasOriginal && hasShown && current == last)
            return current;
        // Code assigned an exact phrase already localized through Localizer.T:
        // keep its English source so switching back to English works.
        if (ArToEn.TryGetValue(current, out var source))
        {
            map[property] = source;
            shown[property] = current;
            return current;
        }
        // A new source phrase assigned while Arabic is active.
        var translated = T(current);
        map[property] = current;
        shown[property] = translated;
        return translated;
    }

    // For Runs/Inlines: translate the trimmed core and keep surrounding
    // spaces so sentences built from several inline runs still read right.
    private static string SetInlineText(DependencyObject element, string current)
    {
        var lead = 0;
        while (lead < current.Length && char.IsWhiteSpace(current[lead])) lead++;
        var end = current.Length;
        while (end > lead && char.IsWhiteSpace(current[end - 1])) end--;
        if (end <= lead) return current;
        var core = current[lead..end];
        var translated = Set(element, "Text", core);
        return string.Concat(current.AsSpan(0, lead), translated, current.AsSpan(end));
    }

    // Roots whose FlowDirection Apply itself assigned (tracked so a later
    // language switch updates them, while a FlowDirection the shell set
    // explicitly — e.g. the physical-mirror roots that stay LTR — is
    // respected and never overridden here).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object> AutoFlowDirected = new();

    // Translates a built subtree in place. Safe to call repeatedly.
    public static void Apply(DependencyObject? root)
    {
        if (root is null) return;
        // Anchor the subtree in the shell direction: in Arabic the whole
        // subtree mirrors (RTL), in English it is restored to LTR. This is
        // what flips the window layout, not just individual text blocks.
        // Skipped when the shell already pinned this root's direction
        // explicitly (ReadLocalValue set and not one of ours).
        if (root is FrameworkElement fe &&
            (AutoFlowDirected.TryGetValue(fe, out _) ||
             fe.ReadLocalValue(FrameworkElement.FlowDirectionProperty) == DependencyProperty.UnsetValue))
        {
            fe.FlowDirection = ShellFlowDirection;
            AutoFlowDirected.GetOrCreateValue(fe);
        }
        Walk(root, new HashSet<DependencyObject>());
    }

    private static void Walk(DependencyObject element, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(element)) return;
        Translate(element);
        switch (element)
        {
            case Panel panel:
                foreach (var child in panel.Children) Walk(child, seen);
                break;
            case Border border when border.Child is not null:
                Walk(border.Child, seen);
                break;
            case ContentControl content when content.Content is DependencyObject contentChild:
                Walk(contentChild, seen);
                break;
            case ContentPresenter presenter when presenter.Content is DependencyObject presenterChild:
                Walk(presenterChild, seen);
                break;
            case MenuFlyout flyout:
                foreach (var item in flyout.Items)
                    if (item is DependencyObject menuChild) Walk(menuChild, seen);
                // Flyouts are not visuals: the VisualTreeHelper walk below
                // throws COMException E_FAIL on them (crash on opening the
                // downloads popover's "…" menu host). Items are walked above.
                return;
            case MenuFlyoutSubItem subItem:
                foreach (var item in subItem.Items)
                    if (item is DependencyObject subChild) Walk(subChild, seen);
                return;
            case ScrollViewer scroll when scroll.Content is DependencyObject scrollChild:
                Walk(scrollChild, seen);
                break;
            case ItemsControl items:
                foreach (var item in items.Items)
                    if (item is DependencyObject itemChild) Walk(itemChild, seen);
                break;
        }
        // Only visuals have a visual tree; any other DependencyObject
        // (detached flyout parts, templates not yet realized) must be
        // skipped instead of throwing E_FAIL out of a UI event handler.
        try
        {
            var count = VisualTreeHelper.GetChildrenCount(element);
            for (var i = 0; i < count; i++)
                Walk(VisualTreeHelper.GetChild(element, i), seen);
        }
        catch
        {
            // Non-visual element: nothing further to walk.
        }
    }

    private static void Translate(DependencyObject element)
    {
        // Keep every root Apply auto-directed earlier on the current shell
        // direction (a full-tree Apply on language switch reaches them all).
        if (element is FrameworkElement fe && AutoFlowDirected.TryGetValue(fe, out _))
            fe.FlowDirection = ShellFlowDirection;
        switch (element)
        {
            case TextBlock textBlock:
            {
                // Inlines first: assigning Text would wipe their formatting.
                if (textBlock.Inlines.Count > 0)
                {
                    foreach (var inline in textBlock.Inlines)
                    {
                        if (inline is Run run && !string.IsNullOrEmpty(run.Text))
                            run.Text = SetInlineText(run, run.Text);
                    }
                }
                else if (!string.IsNullOrEmpty(textBlock.Text))
                {
                    textBlock.Text = Set(textBlock, "Text", textBlock.Text);
                }
                // Every text block follows the shell direction (whole
                // window RTL in Arabic, LTR in English); containers inherit
                // the same direction from the root set in Apply, so text
                // and layout flip together. Embedded Latin text (URLs,
                // names) is still shaped by the bidi algorithm.
                textBlock.FlowDirection = ShellFlowDirection;
                break;
            }
            case TextBox textBox:
                textBox.FlowDirection = ShellFlowDirection;
                textBox.PlaceholderText = Set(textBox, "Placeholder", textBox.PlaceholderText);
                if (textBox.Header is string textHeader)
                    textBox.Header = Set(textBox, "Header", textHeader);
                break;
            case PasswordBox passwordBox:
                passwordBox.FlowDirection = ShellFlowDirection;
                passwordBox.PlaceholderText = Set(passwordBox, "Placeholder", passwordBox.PlaceholderText);
                if (passwordBox.Header is string passwordHeader)
                    passwordBox.Header = Set(passwordBox, "Header", passwordHeader);
                break;
            case RichEditBox richEdit:
                richEdit.FlowDirection = ShellFlowDirection;
                richEdit.PlaceholderText = Set(richEdit, "Placeholder", richEdit.PlaceholderText);
                break;
            case CheckBox checkBox when checkBox.Content is string checkText:
                checkBox.Content = Set(checkBox, "Content", checkText);
                break;
            case RadioButton radio when radio.Content is string radioText:
                radio.Content = Set(radio, "Content", radioText);
                break;
            case ToggleSwitch toggle:
                if (toggle.Header is string toggleHeader)
                    toggle.Header = Set(toggle, "Header", toggleHeader);
                if (toggle.OnContent is string onText) toggle.OnContent = Set(toggle, "OnContent", onText);
                if (toggle.OffContent is string offText) toggle.OffContent = Set(toggle, "OffContent", offText);
                break;
            case ComboBox combo:
                combo.FlowDirection = ShellFlowDirection;
                combo.PlaceholderText = Set(combo, "Placeholder", combo.PlaceholderText);
                if (combo.Header is string comboHeader)
                    combo.Header = Set(combo, "Header", comboHeader);
                break;
            case HyperlinkButton link when link.Content is string linkText:
                link.Content = Set(link, "Content", linkText);
                break;
            case InfoBar info:
                info.Title = Set(info, "Title", info.Title);
                info.Message = Set(info, "Message", info.Message);
                break;
            case MenuFlyoutItem menuItem:
                menuItem.Text = Set(menuItem, "Text", menuItem.Text);
                break;
            case MenuFlyoutSubItem subItem:
                subItem.Text = Set(subItem, "Text", subItem.Text);
                break;
            case AppBarButton appBarButton:
                appBarButton.Label = Set(appBarButton, "Label", appBarButton.Label);
                break;
        }
        if (ToolTipService.GetToolTip(element) is string tip)
            ToolTipService.SetToolTip(element, Set(element, "ToolTip", tip));
        var automationName = AutomationProperties.GetName(element);
        if (!string.IsNullOrEmpty(automationName))
            AutomationProperties.SetName(element, Set(element, "AutomationName", automationName));
    }
}
