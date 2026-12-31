using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // Manual application-profile autofill (⋮ menu → "Autofill profile"):
    // fills the current web page's form fields from the active account's
    // saved profile (full name, email, phones, address parts, education)
    // when the user clicks the menu row. Nothing runs on page load yet —
    // automatic filling is a later step. File inputs (CV upload) cannot be
    // set by script and stay manual. The injected script classifies each
    // field by its autocomplete token first, then by id/name/placeholder/
    // label wording (English, Arabic and Polish, after the screenshot's
    // recruitment form), sets values through the native setter plus
    // input/change events (like WKeepassBridge), and returns how many
    // fields it filled. Only e-mail/name/phone/address/education/profile
    // values are sent — never passwords.
    private const string ProfileAutofillScript = """
        (() => {
          const P = __PROFILE__;
          if (!P) return 0;
          const norm = (s) => (s || '').toString().toLowerCase()
            .replace(/[\u0623\u0625\u0622]/g, '\u0627').replace(/\u0624/g, '\u0648')
            .replace(/\u0629/g, '\u0647').replace(/\u0649/g, '\u064a')
            .normalize('NFD').replace(/[\u0300-\u036f]/g, '')
            .replace(/\u0142/g, 'l').replace(/\u0111/g, 'd').replace(/\u00f8/g, 'o')
            .replace(/\u00e6/g, 'ae').replace(/\u00df/g, 'ss');
          const setVal = (el, v) => {
            const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const desc = Object.getOwnPropertyDescriptor(proto, 'value');
            if (desc && desc.set) desc.set.call(el, v); else el.value = v;
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
          };
          const labelText = (el) => {
            let t = '';
            if (el.labels) for (const l of el.labels) t += ' ' + (l.innerText || l.textContent || '');
            const lab = el.closest ? el.closest('label') : null;
            if (lab) t += ' ' + (lab.innerText || lab.textContent || '');
            t += ' ' + (el.getAttribute('aria-label') || '');
            const lb = el.getAttribute('aria-labelledby');
            if (lb) lb.split(/\s+/).forEach(id => {
              const n = document.getElementById(id);
              if (n) t += ' ' + (n.innerText || n.textContent || '');
            });
            return t;
          };
          const classify = (el) => {
            const ac = norm(el.getAttribute('autocomplete') || '');
            const tokens = ac.split(/\s+/);
            const desc = norm([ac, el.id, el.name, el.placeholder, labelText(el)].join(' '));
            const has = (...res) => res.some(r => r.test(desc));
            if (tokens.includes('email') || (el.type || '').toLowerCase() === 'email') return 'email';
            if (tokens.includes('given-name')) return 'givenName';
            if (tokens.includes('family-name') || tokens.includes('additional-name')) return 'familyName';
            if (tokens.includes('name')) return 'name';
            if (ac.includes('tel') || (el.type || '').toLowerCase() === 'tel') return 'phone';
            if (tokens.includes('street-address')) return 'address';
            if (tokens.includes('address-line1')) return 'street';
            if (tokens.includes('address-line2') || tokens.includes('address-line3')) return 'address2';
            if (tokens.includes('address-level2')) return 'city';
            if (tokens.includes('address-level1')) return 'region';
            if (tokens.includes('postal-code')) return 'postal';
            if (tokens.includes('country') || tokens.includes('country-name')) return 'country';
            if (has(/e-?mail/, /بريد(?!ي)/, /ايميل/)) return 'email';
            if (has(/postal/, /post ?code/, /zip ?code/, /zipcode/, /kod poczt/, /بريدي/, /الرمز البريدي/)) return 'postal';
            if (has(/phone/, /telephone/, /mobile/, /telefon/, /komork/, /هاتف/, /جوال/, /موبايل/)) return 'phone';
            if (has(/full ?name/, /الاسم الكامل/, /imie i nazwisko/, /pelne imie/)) return 'name';
            if (has(/first ?name/, /given ?name/, /الاسم الاول/, /الاسم الشخصي/)) return 'givenName';
            if (has(/last ?name/, /family ?name/, /surname/, /nazwisko/, /اسم العائله/, /الاسم العائلي/, /العائله/)) return 'familyName';
            if (has(/education/, /qualification/, /degree/, /diploma/, /wyksztalcen/, /edukac/, /studia/, /موهل/, /الموهل/, /شهاده/, /الشهاده/, /تعليم/)) return 'education';
            if (has(/city/, /town/, /miasto/, /مدينه/, /المدينه/)) return 'city';
            if (has(/region/, /state/, /province/, /wojewod/, /منطقه/, /المنطقه/, /محافظه/, /المحافظه/, /الولايه/)) return 'region';
            if (has(/country/, /kraj/, /panstwo/, /دوله/, /الدوله/, /البلد/)) return 'country';
            if (has(/street/, /ulica/, /شارع/, /الشارع/, /address line/)) return 'street';
            if (has(/address/, /adres/, /عنوان/)) return 'address';
            if (has(/\bname\b/, /imi[eę]/, /اسم/)) return 'name';
            return null;
          };
          const values = {
            name: P.name || '', givenName: P.givenName || '', familyName: P.familyName || '',
            email: P.email || '', phone1: P.phone1 || '', phone2: P.phone2 || '',
            street: P.street || P.address || '', address: P.address || P.street || '',
            address2: P.address2 || '', city: P.city || '', region: P.region || '',
            postal: P.postal || '', country: P.country || '', education: P.education || ''
          };
          let filled = 0;
          let phoneIdx = 0;
          const used = new Set();
          const fields = Array.from(document.querySelectorAll('input, textarea, select'));
          for (const el of fields) {
            if (el.disabled || el.readOnly) continue;
            const tag = (el.tagName || '').toLowerCase();
            if (tag === 'input') {
              const t = (el.type || 'text').toLowerCase();
              if (['hidden', 'file', 'password', 'submit', 'button', 'reset', 'checkbox', 'radio', 'image', 'date', 'time'].includes(t)) continue;
            }
            let key = classify(el);
            if (!key) continue;
            if (key === 'phone') { phoneIdx++; key = phoneIdx === 1 ? 'phone1' : 'phone2'; }
            if (used.has(key)) continue;
            const v = values[key] || '';
            if (!v) continue;
            if (tag === 'select') {
              const want = norm(v);
              const opts = Array.from(el.options || []);
              const opt = opts.find(o => norm(o.value) === want || norm(o.text) === want)
                || opts.find(o => norm(o.text).includes(want) || norm(o.value).includes(want));
              if (!opt) continue;
              el.value = opt.value;
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              used.add(key); filled++;
            } else {
              setVal(el, v);
              used.add(key); filled++;
            }
          }
          return filled;
        })()
        """;

    /* ------------------------------------------------------------ account-info panel
       End-edge overlay exactly like the Gemini/ChatGPT chat panels
       (GeminiChatPanel.cs): no SplitView, no docking, no sidebar
       button - it opens only from the Chrome menu's "Autofill profile"
       row. The pin toggle switches auto-hide: unpinned, a transparent
       backdrop behind the panel closes it on the first outside click;
       pinned, the backdrop is gone, the page stays fully clickable
       beside the panel, and only the toggle/X close it. Width is
       dragged on the inner-edge grip like the chat panels. Unlike the
       chat panels it starts pinned: copy-and-paste into the page beside
       it is its whole purpose, so the paste click must reach the page
       from the first open; unpinning restores the chat panels' auto-hide.
       It shows the active account's saved profile values, each in a
       read-only box with a copy button. The "Autofill profile" button
       keeps the existing automatic fill (closes the panel first, then
       runs AutofillActiveTabProfileAsync unchanged). No password is
       shown: Account carries no sign-in password field. */

    private const double ProfilePanelMinWidth = 300;

    private bool _profilePanelOpen;
    private bool _profilePanelPinned = true;
    private double _profilePanelWidth = 380;
    private BrowserTab? _profilePanelTab;
    private Account? _profilePanelAccount;
    private Grid? _profileRootGrid;
    private Grid? _profileBodyHost;
    private MaterialIcon? _profilePinIcon;
    private Button? _profilePinButton;

    private void BuildProfilePanel()
    {
        // The root grid stays physically LTR so the grip column is
        // always on the pane's inner edge (LayoutProfileRoot); the body
        // inside flows with the shell language instead.
        var root = new Grid { Background = Pal.Transparent, FlowDirection = FlowDirection.LeftToRight };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _profileRootGrid = root;

        var grip = new ResizeGripPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        grip.Children.Add(new Border { Background = Pal.Transparent });
        grip.UseHorizontalResizeCursor();
        AutomationProperties.SetName(grip, "Resize account info panel");
        ToolTipService.SetToolTip(grip, "Resize account info panel");
        WireProfilePanelResize(grip);
        Grid.SetColumn(grip, 0);
        root.Children.Add(grip);

        _profileBodyHost = new Grid();
        Grid.SetColumn(_profileBodyHost, 1);
        root.Children.Add(_profileBodyHost);
        LayoutProfileRoot();

        // Auto-hide backdrop: visible only while unpinned, where the
        // first outside click lands on it and closes the panel.
        // Pinned, it is collapsed and clicks fall through to the page.
        ProfileBackdrop.Tapped += (_, _) => CloseProfilePanel();

        ApplyProfileAutoHide();
        ProfilePanelHost.Child = root;
        Localizer.Apply(root);
    }

    // Grip on the pane's inner edge: column 0 in LTR (pane on the
    // right), column 1 in Arabic (pane mirrored to the left).
    private void LayoutProfileRoot()
    {
        if (_profileRootGrid is null) return;
        bool rtl = Localizer.IsArabic;
        foreach (var child in _profileRootGrid.Children)
        {
            if (child is not FrameworkElement fe) continue;
            Grid.SetColumn(fe, child == _profileBodyHost ? (rtl ? 0 : 1) : (rtl ? 1 : 0));
        }
    }

    private void WireProfilePanelResize(ResizeGripPanel grip)
    {
        bool resizing = false;
        double startX = 0;
        double startWidth = 0;
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(RootGrid).Position.X;
            startWidth = ProfilePanelHost.Width > 0
                ? ProfilePanelHost.Width : _profilePanelWidth;
            resizing = true;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!resizing) return;
            double x = e.GetCurrentPoint(RootGrid).Position.X;
            // LTR: pane on the right, dragging left widens it.
            // RTL: pane on the left, dragging right widens it.
            SetProfilePanelWidth(Localizer.IsArabic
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

    private double ClampProfilePanelWidth(double width)
    {
        // No fixed maximum: the width is the user's to drag. The only
        // bound is the physical window itself (a sliver of page stays
        // reachable so the grip can never be dragged off-screen).
        double max = double.PositiveInfinity;
        if (WorkspaceScreen.ActualWidth > 0)
            max = Math.Max(ProfilePanelMinWidth, WorkspaceScreen.ActualWidth - 160);
        return Math.Clamp(width, ProfilePanelMinWidth, max);
    }

    private void SetProfilePanelWidth(double width)
    {
        _profilePanelWidth = ClampProfilePanelWidth(width);
        ProfilePanelHost.Width = _profilePanelWidth;
    }

    private void OpenProfileInfoOverlay(BrowserTab? tab, Account? account)
    {
        if (account is null) return;
        _profilePanelTab = tab;
        _profilePanelAccount = account;
        // Same end edge as the chat panels: showing this panel closes
        // them (the start-edge side panels are left alone, exactly like
        // opening a chat panel leaves them alone).
        CloseGeminiPanel();
        CloseChatGptPanel();
        CloseChromeMenu();
        CloseTranslatePopover();
        HideSuggestions();
        _profilePanelOpen = true;
        ApplyProfileAutoHide();
        SetProfilePanelWidth(_profilePanelWidth);
        ProfileOverlayHost.Visibility = Visibility.Visible;
        RefreshProfilePanelContent();
    }

    private void CloseProfilePanel()
    {
        if (!_profilePanelOpen && ProfileOverlayHost.Visibility != Visibility.Visible) return;
        _profilePanelOpen = false;
        ProfileOverlayHost.Visibility = Visibility.Collapsed;
        if (_profileBodyHost is not null)
            _profileBodyHost.Children.Clear();
    }

    // The single auto-hide switch: unpinned shows the transparent
    // backdrop (first outside click closes), pinned collapses it so
    // clicks reach the page and nothing hides the panel.
    private void ApplyProfileAutoHide()
    {
        ProfileBackdrop.Visibility = _profilePanelPinned ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetProfilePinned(bool pinned)
    {
        _profilePanelPinned = pinned;
        ApplyProfileAutoHide();
        RefreshProfilePanelHeader();
    }

    private void RefreshProfilePanelContent()
    {
        if (!_profilePanelOpen) return;
        var account = _profilePanelAccount ?? ActiveAccount;
        if (account is null) { CloseProfilePanel(); return; }
        if (_profileBodyHost is null) return;
        LayoutProfileRoot();
        _profileBodyHost.Children.Clear();
        var body = BuildProfilePanelBody(account);
        _profileBodyHost.Children.Add(body);
        RefreshProfilePanelHeader();
        Localizer.Apply(body);
    }

    private void RefreshProfilePanelTheme()
    {
        if (ProfilePanelHost is null) return;
        ProfilePanelHost.Background = Pal.Surface;
        ProfilePanelHost.BorderBrush = Pal.LineSoft;
        RefreshProfilePanelContent();
    }

    private FrameworkElement BuildProfilePanelBody(Account account)
    {
        var root = new Grid { Background = Pal.Surface, FlowDirection = Localizer.ShellFlowDirection };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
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

        var headerIcon = UiFactory.Icon(MaterialIconKind.CardAccountDetails, 16, Pal.Accent);
        headerIcon.Margin = new Thickness(7, 0, 7, 0);
        headerIcon.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(headerIcon);

        var titles = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text(Localizer.T("Account info"), 13, Pal.Ink, UiWeight.SemiBold, trim: true));
        titles.Children.Add(UiFactory.Text(account.Email ?? "", 11, Pal.Muted, trim: true));
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        _profilePinIcon = UiFactory.Icon(MaterialIconKind.Pin, 16, Pal.Ink);
        _profilePinButton = BmMakeButton(false, true, _profilePinIcon, null, 34,
            "Pin panel (disable auto-hide)",
            () => SetProfilePinned(!_profilePanelPinned));
        _profilePinButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_profilePinButton, 2);
        header.Children.Add(_profilePinButton);

        var closeBtn = BmMakeButton(false, true, UiFactory.Icon(Glyphs.Close, 16, Pal.Ink), null, 34,
            "Close", () => CloseProfilePanel());
        closeBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(closeBtn, 3);
        header.Children.Add(closeBtn);
        root.Children.Add(header);

        var toolbar = new StackPanel { Spacing = 8, Padding = new Thickness(12, 10, 12, 0) };
        var autofillBtn = UiFactory.PillButton(Pal, "Autofill profile", true, 36);
        AutomationProperties.SetName(autofillBtn, "Autofill profile");
        ToolTipService.SetToolTip(autofillBtn, "Autofill profile");
        // The panel is non-blocking (pinned), so the user may have
        // switched tabs since it opened: fill the tab/account that is
        // active at click time, falling back to the opening ones.
        autofillBtn.Click += (_, _) =>
        {
            var targetTab = ActiveTab ?? _profilePanelTab;
            var targetAccount = ActiveAccount ?? account;
            CloseProfilePanel();
            _ = AutofillActiveTabProfileAsync(targetTab, targetAccount);
        };
        toolbar.Children.Add(autofillBtn);

        var hint = UiFactory.Text(
            "Tap the copy button next to a value to copy it, then paste it anywhere.",
            12, Pal.Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        toolbar.Children.Add(hint);
        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = BuildProfileInfoFields(account),
            Padding = new Thickness(12, 10, 12, 12),
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        return root;
    }

    private void RefreshProfilePanelHeader()
    {
        if (_profilePinIcon is not null)
        {
            _profilePinIcon.Kind = _profilePanelPinned ? MaterialIconKind.Pin : MaterialIconKind.PinOff;
            _profilePinIcon.Foreground = _profilePanelPinned ? Pal.Accent : Pal.Ink;
        }
        if (_profilePinButton is not null)
        {
            ToolTipService.SetToolTip(_profilePinButton,
                Localizer.T(_profilePanelPinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
            AutomationProperties.SetName(_profilePinButton,
                Localizer.T(_profilePanelPinned ? "Unpin panel" : "Pin panel (disable auto-hide)"));
        }
    }

    // Profile-info card content for the standalone app-window panel
    // (SocialAppHeader, the same end-edge pin/auto-hide/resize scheme
    // as the main-window panel above): the caller supplies how to
    // close (and optionally toggle the pin), how to run the fill, plus
    // the scroll height that fits its host. The main-window panel
    // builds its own Gemini-style header and reuses only the fields
    // (BuildProfileInfoFields).
    private StackPanel BuildProfileInfoContent(Account account, Action onClose, Action onAutofill, double scrollMaxHeight,
        Action? onTogglePin = null, bool pinned = false)
    {
        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        if (onTogglePin is null)
        {
            root.Children.Add(OverlayHeader("Account info", account.Email, onClose));
        }
        else
        {
            // App-window panel header: the chat panels' pin toggle next
            // to the close button (the caller rebuilds the panel on
            // toggle, so the icon reflects the new state).
            var header = new Grid { ColumnSpacing = 4 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(UiFactory.Text("Account info", 17, Pal.Ink, UiWeight.SemiBold));
            if (!string.IsNullOrEmpty(account.Email))
                texts.Children.Add(UiFactory.Text(account.Email, 12, Pal.Muted));
            Grid.SetColumn(texts, 0);
            header.Children.Add(texts);
            var pinBtn = UiFactory.IconButton(Pal,
                pinned ? MaterialIconKind.Pin : MaterialIconKind.PinOff,
                Localizer.T(pinned ? "Unpin panel" : "Pin panel (disable auto-hide)"), 32, 16);
            pinBtn.Click += (_, _) => onTogglePin();
            Grid.SetColumn(pinBtn, 1);
            header.Children.Add(pinBtn);
            var closeBtn = UiFactory.IconButton(Pal, Glyphs.Close, "Close", 32, 16);
            closeBtn.Click += (_, _) => onClose();
            Grid.SetColumn(closeBtn, 2);
            header.Children.Add(closeBtn);
            root.Children.Add(header);
        }

        var autofillBtn = UiFactory.PillButton(Pal, "Autofill profile", true, 36);
        AutomationProperties.SetName(autofillBtn, "Autofill profile");
        ToolTipService.SetToolTip(autofillBtn, "Autofill profile");
        autofillBtn.Click += (_, _) => onAutofill();
        root.Children.Add(autofillBtn);

        var hint = UiFactory.Text(
            "Tap the copy button next to a value to copy it, then paste it anywhere.",
            12, Pal.Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(hint);

        var scroll = new ScrollViewer
        {
            Content = BuildProfileInfoFields(account),
            MaxHeight = scrollMaxHeight,
        };
        root.Children.Add(scroll);

        return root;
    }

    // The saved profile values as labelled read-only boxes with copy
    // buttons - shared by the main-window panel body above and the
    // standalone app-window panel (BuildProfileInfoContent).
    private StackPanel BuildProfileInfoFields(Account account)
    {
        string fullName = !string.IsNullOrWhiteSpace(account.FullName)
            ? account.FullName!.Trim()
            : (account.Name ?? "").Trim();
        var fields = new (string Label, string Value)[]
        {
            ("Full name", fullName),
            ("Email", (account.Email ?? "").Trim()),
            ("Phone 1", (account.Phone1 ?? "").Trim()),
            ("Phone 2", (account.Phone2 ?? "").Trim()),
            ("Street", (account.Street ?? "").Trim()),
            ("Address", (account.Address ?? "").Trim()),
            ("City", (account.City ?? "").Trim()),
            ("Region", (account.Region ?? "").Trim()),
            ("Postal code", (account.PostalCode ?? "").Trim()),
            ("Country", (account.Country ?? "").Trim()),
            ("Education", (account.Education ?? "").Trim()),
        };

        var fieldsPanel = new StackPanel { Spacing = 10 };
        foreach (var (label, value) in fields)
        {
            bool hasValue = value.Length > 0;
            var cell = new StackPanel { Spacing = 4 };
            cell.Children.Add(UiFactory.Text(label, 12, Pal.Muted, UiWeight.Medium));
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var box = new TextBox
            {
                Text = value,
                PlaceholderText = "Not saved",
                IsReadOnly = true,
                IsEnabled = hasValue,
                CornerRadius = new CornerRadius(8),
                MinHeight = 36,
                BorderBrush = Pal.Line,
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(box, label);
            Grid.SetColumn(box, 0);
            row.Children.Add(box);
            var copyBtn = UiFactory.IconButton(Pal, Glyphs.Copy, "Copy", 36, 16);
            copyBtn.IsEnabled = hasValue;
            copyBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(copyBtn, 1);
            row.Children.Add(copyBtn);
            copyBtn.Click += (_, _) =>
            {
                CopyProfileValue(value);
                FlashCopiedButton(copyBtn);
            };
            cell.Children.Add(row);
            fieldsPanel.Children.Add(cell);
        }
        return fieldsPanel;
    }

    // Copies one profile value to the clipboard, kept out of the
    // clipboard history (same pattern as WKeepassPage.WkCopy).
    private static void CopyProfileValue(string value)
    {
        if (value.Length == 0) return;
        var data = new DataPackage();
        data.SetText(value);
        Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
    }

    private void FlashCopiedButton(Button btn)
    {
        var original = btn.Content;
        btn.Content = UiFactory.Icon(Glyphs.Check, 16, Pal.Accent);
        ToolTipService.SetToolTip(btn, Localizer.T("Copied"));
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            btn.Content = original;
            ToolTipService.SetToolTip(btn, Localizer.T("Copy"));
        };
        timer.Start();
    }

    private async Task AutofillActiveTabProfileAsync(BrowserTab? tab, Account? account)
    {
        try
        {
            if (tab is null || tab.IsInternal || account is null) return;
            var core = tab.View?.CoreWebView2;
            if (core is null) return;

            int filled = await RunProfileAutofillAsync(core, account);
            if (filled > 0)
            {
                await ShowMessageAsync("Autofill profile",
                    Localizer.F("Filled {0} field(s) from your profile.", filled));
            }
            else
            {
                await ShowMessageAsync("Autofill profile",
                    "No fields on this page matched your saved profile. Fill the Application profile fields when editing this account, then try again.");
            }
        }
        catch
        {
            try
            {
                await ShowMessageAsync("Autofill profile", "Autofill could not run on this page.");
            }
            catch { }
        }
    }

    // Runs the profile script on a page and returns how many fields it
    // filled (0 = nothing matched). Throws when the script cannot run;
    // callers report that in their own window/dialog.
    private async Task<int> RunProfileAutofillAsync(CoreWebView2 core, Account account)
    {
        string fullName = !string.IsNullOrWhiteSpace(account.FullName)
            ? account.FullName!.Trim()
            : (account.Name ?? "").Trim();
        var nameParts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string givenName = nameParts.Length > 0 ? nameParts[0] : "";
        string familyName = nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : "";
        string street = (account.Street ?? "").Trim();
        string city = (account.City ?? "").Trim();
        string postalCity = string.Join(" ", new[] { (account.PostalCode ?? "").Trim(), city }
            .Where(x => x.Length > 0));
        string composedAddress = string.Join(", ", new[] { street, postalCity }
            .Where(x => x.Length > 0));
        string address = !string.IsNullOrWhiteSpace(account.Address)
            ? account.Address!.Trim()
            : composedAddress;

        var payload = new
        {
            name = fullName,
            givenName,
            familyName,
            email = (account.Email ?? "").Trim(),
            phone1 = (account.Phone1 ?? "").Trim(),
            phone2 = (account.Phone2 ?? "").Trim(),
            street,
            address,
            address2 = (account.Address ?? "").Trim(),
            city,
            region = (account.Region ?? "").Trim(),
            postal = (account.PostalCode ?? "").Trim(),
            country = (account.Country ?? "").Trim(),
            education = (account.Education ?? "").Trim(),
        };
        string json = JsonSerializer.Serialize(payload);
        string script = ProfileAutofillScript.Replace("__PROFILE__", json);
        string raw = await core.ExecuteScriptAsync(script);
        return int.TryParse(raw?.Trim(), out int n) ? n : 0;
    }
}
