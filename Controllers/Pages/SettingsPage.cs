using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Windows.System;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // Chrome-style settings page: ONE browser tab holding a permanent
    // vertical side panel (never a horizontal strip, on 13" and 15.6"
    // screens alike) plus a content pane that shows ONLY the selected
    // section's options — selecting a section swaps the pane content
    // instead of scrolling a single long page.
    // Remembered across rebuilds so list edits (which rebuild the page)
    // keep the user in the section they were editing.
    private int _settingsSectionIndex;

    private FrameworkElement BuildSettingsPage()
    {
        var s = _store.Data.Settings;
        var account = ActiveAccount;

        /* ------------------------------------------------------------ controls */

        var downloadBox = new AppTextBox { Text = s.DownloadFolder, PlaceholderText = "C:\\Users\\you\\Downloads" };
        downloadBox.CornerRadius = new CornerRadius(8);
        downloadBox.MinHeight = 36;
        downloadBox.MinWidth = 300;
        downloadBox.BorderBrush = Pal.Line;
        downloadBox.Background = Pal.Surface;
        downloadBox.Foreground = Pal.Ink;
        AutomationProperties.SetName(downloadBox, "Downloads folder");

        var searchCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 220,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        foreach (var engine in ServiceCatalog.SearchEngines)
            searchCombo.Items.Add(engine.Label);
        searchCombo.SelectedIndex = ServiceCatalog.SearchEngineIndex(s.SearchEngine);

        var themeCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 220,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        themeCombo.Items.Add(Localizer.T("Light"));
        themeCombo.Items.Add(Localizer.T("Dark"));
        themeCombo.SelectedIndex = s.Theme == "dark" ? 1 : 0;

        var langCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 220,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
        };
        // Native names, never machine-translated: each language is listed
        // in its own script.
        langCombo.Items.Add("العربية");
        langCombo.Items.Add("English");
        langCombo.SelectedIndex = string.Equals(s.Language, "en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        var suspendBox = new AppTextBox { Text = s.SuspendAfterMinutes.ToString(), PlaceholderText = "0" };
        suspendBox.CornerRadius = new CornerRadius(8);
        suspendBox.MinHeight = 36;
        suspendBox.MinWidth = 140;
        suspendBox.BorderBrush = Pal.Line;
        suspendBox.Background = Pal.Surface;
        suspendBox.Foreground = Pal.Ink;
        AutomationProperties.SetName(suspendBox, "SuspendAfterMinutes");

        ComboBox StyledCombo()
        {
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 220,
                CornerRadius = new CornerRadius(8),
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                BorderBrush = Pal.Line,
            };
            return combo;
        }

        // Font size presets and page zoom presets (percent values). A
        // stored non-preset value (e.g. from a restored backup) is kept
        // as its own combo entry instead of silently snapping to 100%.
        var fontSizePercents = new List<int> { 80, 90, 100, 110, 125 };
        if (!fontSizePercents.Contains(s.FontSizePercent))
        {
            int at = fontSizePercents.FindIndex(p => p > s.FontSizePercent);
            fontSizePercents.Insert(at < 0 ? fontSizePercents.Count : at, s.FontSizePercent);
        }
        var fontSizeCombo = StyledCombo();
        foreach (var percent in fontSizePercents)
        {
            var label = percent switch
            {
                80 => "Very small",
                90 => "Small",
                100 => "Medium (recommended)",
                110 => "Large",
                125 => "Very large",
                _ => $"{percent}%",
            };
            fontSizeCombo.Items.Add(Localizer.T(label));
        }
        fontSizeCombo.SelectedIndex = fontSizePercents.IndexOf(s.FontSizePercent);

        var pageZoomPercents = new List<int> { 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200 };
        if (!pageZoomPercents.Contains(s.DefaultZoomPercent))
        {
            int at = pageZoomPercents.FindIndex(p => p > s.DefaultZoomPercent);
            pageZoomPercents.Insert(at < 0 ? pageZoomPercents.Count : at, s.DefaultZoomPercent);
        }
        var pageZoomCombo = StyledCombo();
        foreach (var percent in pageZoomPercents) pageZoomCombo.Items.Add($"{percent}%");
        pageZoomCombo.SelectedIndex = pageZoomPercents.IndexOf(s.DefaultZoomPercent);

        var startupCombo = StyledCombo();
        startupCombo.Items.Add(Localizer.T("Continue where you left off"));
        startupCombo.Items.Add(Localizer.T("Open the new tab page"));
        startupCombo.Items.Add(Localizer.T("Open a specific page or set of pages"));
        startupCombo.SelectedIndex = s.StartupBehavior switch { "newtab" => 1, "specific" => 2, _ => 0 };

        var startupAccountCombo = StyledCombo();
        startupAccountCombo.Items.Add(Localizer.T("Open the last account automatically"));
        startupAccountCombo.Items.Add(Localizer.T("Show the accounts page to choose an account"));
        startupAccountCombo.SelectedIndex = s.StartupOpenLastAccount ? 0 : 1;
        AutomationProperties.SetName(startupAccountCombo, "StartupOpenLastAccount");

        var startupUrlBox = new AppTextBox { Text = s.StartupPageUrl, PlaceholderText = "https://www.google.com" };
        startupUrlBox.CornerRadius = new CornerRadius(8);
        startupUrlBox.MinHeight = 36;
        startupUrlBox.MinWidth = 300;
        startupUrlBox.BorderBrush = Pal.Line;
        startupUrlBox.Background = Pal.Surface;
        startupUrlBox.Foreground = Pal.Ink;
        AutomationProperties.SetName(startupUrlBox, "StartupPageUrl");

        var translateTargetCombo = StyledCombo();
        foreach (var (_, label) in TranslateLanguages) translateTargetCombo.Items.Add(label);
        var effectiveTarget = string.IsNullOrWhiteSpace(s.TranslateTargetLanguage)
            ? (Localizer.IsArabic ? "ar" : "en") : s.TranslateTargetLanguage;
        translateTargetCombo.SelectedIndex = Math.Max(0,
            Array.FindIndex(TranslateLanguages,
                t => string.Equals(t.Code, effectiveTarget, StringComparison.OrdinalIgnoreCase)));

        CheckBox OptionCheck(bool value, string automationName, string toolTip)
        {
            var check = new CheckBox { IsChecked = value, MinWidth = 0, Padding = new Thickness(0) };
            AutomationProperties.SetName(check, automationName);
            ToolTipService.SetToolTip(check, toolTip);
            return check;
        }

        var railCheck = OptionCheck(s.HideGoogleRail, "HideGoogleRail",
            "Hides Google's own 64px rail on google.* search pages. Service sites such as Gmail and Drive are never affected.");
        var aiContextCheck = OptionCheck(s.AiAutoSendContext, "AiAutoSendContext",
            "When on, opening the Gemini or ChatGPT panel (or navigating with it open) sends the current page context automatically. When off, context is sent only when you press the paperclip attach button in the panel.");
        var installShowCheck = OptionCheck(s.InstallShowInApps, "InstallShowInApps",
            "New installs appear on the Apps page inside Browser UI. Turn off to install as a Windows shortcut only by default.");
        var installShortcutCheck = OptionCheck(s.InstallCreateWindowsShortcut, "InstallCreateWindowsShortcut",
            "Creates Desktop and Start menu shortcuts that open the installed site in its own app window.");
        var offerTranslateCheck = OptionCheck(s.AskTranslatePages, "AskTranslatePages",
            "When on, Browser UI will offer to translate sites into your preferred language. It can also automatically translate sites.");
        var showTranslatePromptCheck = OptionCheck(s.ShowTranslatePromptAutomatically, "ShowTranslatePromptAutomatically",
            "Show the translation prompt automatically when a page in another language opens");
        var spellCheckCheck = OptionCheck(s.SpellCheckEnabled, "SpellCheckEnabled",
            "Check for spelling errors when you type text on web pages — applies after restarting Browser UI");
        var showGeminiCheck = OptionCheck(s.ShowGemini, "ShowGemini",
            "Show the Gemini button in the address bar");
        var showChatGptCheck = OptionCheck(s.ShowChatGpt, "ShowChatGpt",
            "Show the ChatGPT button in the address bar");
        var launchStartupCheck = OptionCheck(IsLaunchAtWindowsStartupEnabled(), "LaunchAtWindowsStartup",
            "Open Browser UI automatically when you sign in to Windows");
        // Spinner shown beside the checkbox while the Run-key sync runs
        // (the checkbox disables itself meanwhile, like a busy button).
        var launchSpinner = new ProgressRing
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsActive = false,
        };
        var launchControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        launchControls.Children.Add(launchSpinner);
        launchControls.Children.Add(launchStartupCheck);

        Button OpenButton(string automationName, Action onClick)
        {
            var btn = UiFactory.PillButton(Pal, "Open", false, 34);
            AutomationProperties.SetName(btn, automationName);
            btn.Click += (_, _) => onClick();
            return btn;
        }

        // Long-running button operations (backup export/restore, blocklist
        // update, password check, icon/shortcut work): show a loader IN
        // the button and disable it, so a second press cannot start the
        // same operation again. The original content/enabled state is
        // always restored, even when the operation throws.
        async Task RunWithLoaderAsync(Button button, Func<Task> operation)
        {
            var originalContent = button.Content;
            var wasEnabled = button.IsEnabled;
            UIElement loaderContent;
            if (originalContent is TextBlock textBlock)
            {
                var stack = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                stack.Children.Add(new ProgressRing
                {
                    IsActive = true,
                    Width = 16,
                    Height = 16,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                stack.Children.Add(textBlock);
                loaderContent = stack;
            }
            else if (originalContent is UIElement element)
            {
                var grid = new Grid();
                var ring = new ProgressRing
                {
                    IsActive = true,
                    Width = 34,
                    Height = 34,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                grid.Children.Add(element);
                grid.Children.Add(ring);
                loaderContent = grid;
            }
            else
            {
                loaderContent = new ProgressRing { IsActive = true, Width = 20, Height = 20 };
            }
            button.Content = loaderContent;
            button.IsEnabled = false;
            try { await operation(); }
            catch { /* operations report their own errors; never wedge the button */ }
            finally
            {
                button.Content = originalContent;
                button.IsEnabled = wasEnabled;
            }
        }

        void ApplyRailToOpenTabs()
        {
            foreach (var tab in _tabs)
            {
                if (tab.View?.CoreWebView2 is { } tabCore)
                    _ = GoogleRailGuard.ApplyAsync(tabCore, _store.Data.Settings.HideGoogleRail);
            }
        }

        // Instant save (Chrome-style): every control below applies on
        // change — there is no Save button. The guard keeps a rebuild
        // triggered mid-apply (theme/language switches rebuild this
        // page) from re-entering with the disposed controls.
        bool applyingFormSettings = false;

        async Task ApplyFormSettingsAsync(FrameworkElement? source = null)
        {
            if (applyingFormSettings) return;
            applyingFormSettings = true;
            var oldTheme = _store.Data.Settings.Theme;
            var oldRail = _store.Data.Settings.HideGoogleRail;
            var oldLanguage = _store.Data.Settings.Language;
            var oldDefaultZoom = _store.Data.Settings.DefaultZoomPercent;
            var oldFontSize = _store.Data.Settings.FontSizePercent;
            _store.Data.Settings.DownloadFolder = downloadBox.Text.Trim();
            _store.Data.Settings.SearchEngine =
                ServiceCatalog.SearchEngines[Math.Clamp(searchCombo.SelectedIndex, 0, ServiceCatalog.SearchEngines.Length - 1)].Id;
            _store.Data.Settings.Theme = themeCombo.SelectedIndex == 1 ? "dark" : "light";
            _store.Data.Settings.SuspendAfterMinutes = Math.Max(0, int.TryParse(suspendBox.Text.Trim(), out var n) ? n : 0);
            _store.Data.Settings.HideGoogleRail = railCheck.IsChecked != false;
            _store.Data.Settings.AiAutoSendContext = aiContextCheck.IsChecked != false;
            _store.Data.Settings.InstallShowInApps = installShowCheck.IsChecked != false;
            _store.Data.Settings.InstallCreateWindowsShortcut = installShortcutCheck.IsChecked != false;
            _store.Data.Settings.Language = langCombo.SelectedIndex == 1 ? "en" : "ar";
            _store.Data.Settings.StartupBehavior = startupCombo.SelectedIndex switch { 1 => "newtab", 2 => "specific", _ => "continue" };
            _store.Data.Settings.StartupPageUrl = startupUrlBox.Text.Trim();
            _store.Data.Settings.StartupOpenLastAccount = startupAccountCombo.SelectedIndex != 1;
            // Launch-at-startup touches the registry: run it off the UI
            // thread with the checkbox disabled + spinner showing, so a
            // second toggle cannot race the first sync.
            bool wantLaunchAtStartup = launchStartupCheck.IsChecked != false;
            bool showLaunchSpinner = ReferenceEquals(source, launchStartupCheck);
            if (showLaunchSpinner)
            {
                launchStartupCheck.IsEnabled = false;
                launchSpinner.Visibility = Visibility.Visible;
                launchSpinner.IsActive = true;
            }
            try
            {
                _store.Data.Settings.LaunchAtWindowsStartup =
                    await Task.Run(() => SyncLaunchAtWindowsStartup(wantLaunchAtStartup));
            }
            catch
            {
                _store.Data.Settings.LaunchAtWindowsStartup = false;
            }
            if (showLaunchSpinner)
            {
                launchSpinner.IsActive = false;
                launchSpinner.Visibility = Visibility.Collapsed;
                launchStartupCheck.IsEnabled = true;
            }
            _store.Data.Settings.AskTranslatePages = offerTranslateCheck.IsChecked != false;
            _store.Data.Settings.ShowTranslatePromptAutomatically = showTranslatePromptCheck.IsChecked != false;
            _store.Data.Settings.SpellCheckEnabled = spellCheckCheck.IsChecked != false;
            _store.Data.Settings.ShowGemini = showGeminiCheck.IsChecked != false;
            _store.Data.Settings.ShowChatGpt = showChatGptCheck.IsChecked != false;
            _store.Data.Settings.DefaultZoomPercent =
                pageZoomPercents[Math.Clamp(pageZoomCombo.SelectedIndex, 0, pageZoomPercents.Count - 1)];
            _store.Data.Settings.FontSizePercent =
                fontSizePercents[Math.Clamp(fontSizeCombo.SelectedIndex, 0, fontSizePercents.Count - 1)];
            // Selecting the UI language's own default stores "" (= follow
            // the UI language), so a later display-language switch keeps
            // following instead of freezing today's choice.
            var selectedTarget =
                translateTargetCombo.SelectedIndex >= 0 && translateTargetCombo.SelectedIndex < TranslateLanguages.Length
                    ? TranslateLanguages[translateTargetCombo.SelectedIndex].Code
                    : "";
            var uiTargetDefault = langCombo.SelectedIndex == 1 ? "en" : "ar";
            _store.Data.Settings.TranslateTargetLanguage =
                string.Equals(selectedTarget, uiTargetDefault, StringComparison.OrdinalIgnoreCase)
                    ? ""
                    : selectedTarget;
            _store.Save();
            if (_store.Data.Settings.HideGoogleRail != oldRail) ApplyRailToOpenTabs();
            // Live-apply the display/translation toggles to open tabs.
            foreach (var tab in _tabs)
            {
                if (tab.IsInternal || tab.View?.CoreWebView2 is not { } tabCore) continue;
                if (_store.Data.Settings.DefaultZoomPercent != oldDefaultZoom)
                    tab.Zoom = _store.Data.Settings.DefaultZoomPercent / 100.0;
                if (_store.Data.Settings.DefaultZoomPercent != oldDefaultZoom ||
                    _store.Data.Settings.FontSizePercent != oldFontSize)
                    _ = ApplyZoomAsync(tab);
            }
            NavBar.ShowGeminiButton = _store.Data.Settings.ShowGemini;
            NavBar.ShowChatGptButton = _store.Data.Settings.ShowChatGpt;
            if (!_store.Data.Settings.ShowGemini && NavBar.IsGeminiOpen) ToggleGeminiPanel();
            if (!_store.Data.Settings.ShowChatGpt && NavBar.IsChatGptOpen) ToggleChatGptPanel();
            if (!string.Equals(_store.Data.Settings.Language, oldLanguage, StringComparison.OrdinalIgnoreCase))
            {
                // Instant switch: rebuilds the shell and this page in the
                // new language (no restart needed).
                ApplyLanguage();
            }
            else
            {
                if (_store.Data.Settings.Theme != oldTheme) ApplyTheme();
                RefreshContentVisibility();
                Localizer.Apply(RootGrid);
            }
            // Re-sync the launch checkbox with the stored result (a
            // toggle dropped by the guard mid-sync would otherwise show
            // the wrong state). Still guarded, so this cannot re-enter.
            launchStartupCheck.IsChecked = _store.Data.Settings.LaunchAtWindowsStartup;
            applyingFormSettings = false;
        }

        // Wire every form control to the instant apply. Text boxes apply
        // on LostFocus so half-typed values (e.g. minutes) are not saved.
        void WireCombo(ComboBox combo) => combo.SelectionChanged += (s, e) =>
        {
            _ = ApplyFormSettingsAsync(s as FrameworkElement);
        };
        void WireCheck(CheckBox check)
        {
            check.Checked += (s, e) =>
            {
                _ = ApplyFormSettingsAsync(s as FrameworkElement);
            };
            check.Unchecked += (s, e) =>
            {
                _ = ApplyFormSettingsAsync(s as FrameworkElement);
            };
        }
        void WireText(AppTextBox text) => text.LostFocus += (s, e) =>
        {
            _ = ApplyFormSettingsAsync(s as FrameworkElement);
        };

        WireCombo(searchCombo);
        WireCombo(themeCombo);
        WireCombo(langCombo);
        WireCombo(fontSizeCombo);
        WireCombo(pageZoomCombo);
        WireCombo(startupCombo);
        WireCombo(startupAccountCombo);
        WireCombo(translateTargetCombo);
        WireCheck(railCheck);
        WireCheck(aiContextCheck);
        WireCheck(installShowCheck);
        WireCheck(installShortcutCheck);
        WireCheck(offerTranslateCheck);
        WireCheck(showTranslatePromptCheck);
        WireCheck(spellCheckCheck);
        WireCheck(showGeminiCheck);
        WireCheck(showChatGptCheck);
        WireCheck(launchStartupCheck);
        WireText(downloadBox);
        WireText(startupUrlBox);
        WireText(suspendBox);

        async Task<bool> ConfirmAsync(string title, string body, string primary)
        {
            var dialog = new ContentDialog
            {
                Title = Localizer.T(title),
                Content = new TextBlock { Text = Localizer.T(body), TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = Localizer.T(primary),
                CloseButtonText = Localizer.T("Cancel"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = RootGrid.XamlRoot,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        /* ------------------------------------------------------------ layout helpers */

        var sectionRoots = new List<(StackPanel Root, string Title, MaterialIconKind Glyph)>();

        Border RowDivider() => new Border
        {
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Height = 1,
            Margin = new Thickness(0, 12, 0, 12),
        };

        void AddRow(StackPanel body, UIElement row)
        {
            if (body.Children.Count > 0) body.Children.Add(RowDivider());
            body.Children.Add(row);
        }

        // One Chrome-style settings row: title + description on the left,
        // the control on the right.
        Grid SettingRow(string title, string? desc, FrameworkElement control)
        {
            var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var titleText = UiFactory.Text(title, 13, Pal.Ink, UiWeight.Medium);
            titleText.TextWrapping = TextWrapping.Wrap;
            texts.Children.Add(titleText);
            if (!string.IsNullOrEmpty(desc))
            {
                var descText = UiFactory.Text(desc, 12, Pal.Muted);
                descText.TextWrapping = TextWrapping.Wrap;
                texts.Children.Add(descText);
            }
            var row = new Grid { ColumnSpacing = 20 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(texts, 0);
            row.Children.Add(texts);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            row.Children.Add(control);
            return row;
        }

        (StackPanel Root, StackPanel Body) NewSection(MaterialIconKind glyph, string title, string desc)
        {
            var body = new StackPanel { Spacing = 0 };
            var card = new Border
            {
                Background = Pal.Surface,
                CornerRadius = new CornerRadius(16),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 14, 16, 14),
                Child = body,
            };
            var tileIcon = UiFactory.Icon(glyph, 18, Pal.Accent);
            tileIcon.HorizontalAlignment = HorizontalAlignment.Center;
            tileIcon.VerticalAlignment = VerticalAlignment.Center;
            var tile = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(10),
                Background = Pal.Chrome,
                Child = tileIcon,
            };
            var headTexts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            headTexts.Children.Add(UiFactory.Text(title, 16, Pal.Ink, UiWeight.SemiBold));
            var descText = UiFactory.Text(desc, 12, Pal.Muted);
            descText.TextWrapping = TextWrapping.Wrap;
            headTexts.Children.Add(descText);
            var head = new Grid { ColumnSpacing = 12 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(tile, 0);
            head.Children.Add(tile);
            Grid.SetColumn(headTexts, 1);
            head.Children.Add(headTexts);
            var root = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(0, 4, 0, 0),
            };
            root.Children.Add(head);
            root.Children.Add(card);
            sectionRoots.Add((root, title, glyph));
            return (root, body);
        }

        void CollectTexts(DependencyObject? node, StringBuilder sb)
        {
            if (node is null) return;
            if (node is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
                sb.Append(tb.Text).Append('\n');
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
                CollectTexts(VisualTreeHelper.GetChild(node, i), sb);
        }

        // A managed language list (heading + picker + rows). Edits apply
        // immediately (like the permissions list) and rebuild the page;
        // `ordered` adds up/down movement (preferred languages).
        void AddLanguageListBlock(StackPanel body, string title, string desc,
            List<string> codes, Action<List<string>> apply, bool ordered)
        {
            void SaveAndRebuild()
            {
                apply(codes);
                _store.Save();
                RefreshContentVisibility();
            }

            var head = new StackPanel { Spacing = 2, Margin = new Thickness(0, 16, 0, 0) };
            head.Children.Add(UiFactory.Text(title, 13, Pal.Ink, UiWeight.Medium));
            var headDesc = UiFactory.Text(desc, 12, Pal.Muted);
            headDesc.TextWrapping = TextWrapping.Wrap;
            head.Children.Add(headDesc);
            body.Children.Add(head);

            var picker = new ComboBox
            {
                MinWidth = 200,
                CornerRadius = new CornerRadius(8),
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                BorderBrush = Pal.Line,
            };
            var pickerCodes = new List<string>();
            foreach (var (code, label) in TranslateLanguages)
            {
                if (codes.Contains(code, StringComparer.OrdinalIgnoreCase)) continue;
                picker.Items.Add(label);
                pickerCodes.Add(code);
            }
            if (pickerCodes.Count > 0) picker.SelectedIndex = 0;
            var addBtn = UiFactory.PillButton(Pal, "Add languages", false, 34);
            AutomationProperties.SetName(addBtn, $"Add to {title}");
            addBtn.IsEnabled = pickerCodes.Count > 0;
            addBtn.Click += (_, _) =>
            {
                if (picker.SelectedIndex < 0 || picker.SelectedIndex >= pickerCodes.Count) return;
                codes.Add(pickerCodes[picker.SelectedIndex]);
                SaveAndRebuild();
            };
            var pickerRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 10, 0, 0),
            };
            pickerRow.Children.Add(picker);
            pickerRow.Children.Add(addBtn);
            body.Children.Add(pickerRow);

            if (codes.Count == 0)
            {
                AddRow(body, UiFactory.Text("None", 12, Pal.Muted));
                return;
            }
            for (int i = 0; i < codes.Count; i++)
            {
                var capturedCode = codes[i];
                var capturedIndex = i;
                var label = TranslationLanguageLabel(capturedCode);
                var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                if (ordered)
                {
                    var upBtn = UiFactory.IconButton(Pal, MaterialIconKind.ChevronUp, "Move up", 30, 14);
                    upBtn.IsEnabled = capturedIndex > 0;
                    upBtn.Click += (_, _) =>
                    {
                        if (capturedIndex <= 0 || capturedIndex >= codes.Count) return;
                        (codes[capturedIndex - 1], codes[capturedIndex]) = (codes[capturedIndex], codes[capturedIndex - 1]);
                        SaveAndRebuild();
                    };
                    var downBtn = UiFactory.IconButton(Pal, MaterialIconKind.ChevronDown, "Move down", 30, 14);
                    downBtn.IsEnabled = capturedIndex < codes.Count - 1;
                    downBtn.Click += (_, _) =>
                    {
                        if (capturedIndex < 0 || capturedIndex + 1 >= codes.Count) return;
                        (codes[capturedIndex + 1], codes[capturedIndex]) = (codes[capturedIndex], codes[capturedIndex + 1]);
                        SaveAndRebuild();
                    };
                    controls.Children.Add(upBtn);
                    controls.Children.Add(downBtn);
                }
                var deleteBtn = UiFactory.IconButton(Pal, Glyphs.Delete, "Remove", 30, 14);
                deleteBtn.Foreground = Pal.Danger;
                // The ordered preferred-languages list always keeps at
                // least one entry (empty storage means "UI language").
                if (ordered && codes.Count == 1) deleteBtn.IsEnabled = false;
                AutomationProperties.SetName(deleteBtn, $"Remove {label}");
                deleteBtn.Click += (_, _) =>
                {
                    codes.RemoveAll(code => string.Equals(code, capturedCode, StringComparison.OrdinalIgnoreCase));
                    SaveAndRebuild();
                };
                controls.Children.Add(deleteBtn);
                AddRow(body, SettingRow(ordered ? $"{capturedIndex + 1}. {label}" : label, capturedCode, controls));
            }
        }

        /* ------------------------------------------------------------ sections */

        // The scrolling content column. Every section root is built into
        // it, then SelectSection (below) keeps only the chosen section
        // inside — the pane never shows the whole page at once.
        var content = new StackPanel { Spacing = 0 };

        // Lives in the side panel (below), filters the panel entries.
        var searchBox = new AppTextBox { PlaceholderText = "Search settings" };
        searchBox.CornerRadius = new CornerRadius(10);
        searchBox.MinHeight = 38;
        searchBox.BorderBrush = Pal.Line;
        searchBox.Background = Pal.Surface;
        searchBox.Foreground = Pal.Ink;
        searchBox.Margin = new Thickness(0, 14, 0, 0);
        AutomationProperties.SetName(searchBox, "Search settings");

        // ---- You and Browser UI
        {
            var (root, body) = NewSection(MaterialIconKind.Account, "You and Browser UI",
                "The active account workspace and your saved passwords");
            if (account is not null)
            {
                var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(UiFactory.Text(account.Name, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
                var meta = string.Join(" · ", new[]
                {
                    account.Email,
                    account.Provider,
                    Localizer.F("Profile: {0}", account.WebViewProfileName),
                }.Where(x => !string.IsNullOrWhiteSpace(x)));
                var metaText = UiFactory.Text(meta, 12, Pal.Muted, trim: true);
                texts.Children.Add(metaText);
                var row = new Grid { ColumnSpacing = 14 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var avatar = UiFactory.Avatar(Pal, account, 44);
                avatar.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(avatar, 0);
                row.Children.Add(avatar);
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);
                body.Children.Add(row);
            }
            else
            {
                body.Children.Add(UiFactory.Text("No active account", 13, Pal.Muted));
            }
            AddRow(body, SettingRow("Manage accounts",
                "Switch, add, edit or delete accounts",
                OpenButton("Manage accounts", ExitToAccountsSelection)));
            if (account is not null)
            {
                var profileAccountId = account.Id;
                AddRow(body, SettingRow("Application profile",
                    "Full name, phones and address filled by Autofill profile in the ⋮ menu",
                    OpenButton("Edit profile", () => OpenEditAccount(profileAccountId))));
            }
            AddRow(body, SettingRow("WKeepass password manager",
                "Encrypted password vault for this account",
                OpenButton("Open WKeepass", () => OpenInternalPage("wkeepass"))));
            // Default browser notice: an unpackaged app cannot register
            // itself, so the choice happens in Windows Settings.
            var isDefaultBrowser = IsDefaultBrowserForHttp();
            FrameworkElement defaultControl;
            if (isDefaultBrowser)
            {
                defaultControl = UiFactory.Text("Default", 13, Pal.Success, UiWeight.Medium);
            }
            else
            {
                var makeDefaultBtn = UiFactory.PillButton(Pal, "Make default", false, 34);
                AutomationProperties.SetName(makeDefaultBtn, "Make default browser");
                makeDefaultBtn.Click += async (_, _) =>
                {
                    try { await Launcher.LaunchUriAsync(new Uri("ms-settings:defaultapps")); } catch { }
                };
                defaultControl = makeDefaultBtn;
            }
            AddRow(body, SettingRow("Default browser",
                isDefaultBrowser
                    ? "Browser UI is the default browser"
                    : "Browser UI is not the default browser. Windows 11 only lets you choose it in Settings.",
                defaultControl));
            content.Children.Add(root);
        }

        // ---- Appearance
        {
            var (root, body) = NewSection(MaterialIconKind.Palette, "Appearance",
                "Theme, language and the app sidebar");
            AddRow(body, SettingRow("Theme", "Light or dark shell colours", themeCombo));
            AddRow(body, SettingRow("Display language", "Switch the app language instantly.", langCombo));
            AddRow(body, SettingRow("Hide Google's left navigation rail",
                "Hides Google's own 64px rail on google.* search pages. Service sites such as Gmail and Drive are never affected.",
                railCheck));
            AddRow(body, SettingRow("Sidebar",
                "Show, hide or add sidebar buttons (websites, pages and panels)",
                OpenButton("Manage sidebar", () => OpenInternalPage("sidebar"))));
            AddRow(body, SettingRow("Font size",
                "Text size on web pages (applies on top of page zoom)", fontSizeCombo));
            AddRow(body, SettingRow("Page zoom",
                "Default zoom for new tabs. The ⋮ menu zoom still adjusts the current tab.", pageZoomCombo));
            AddRow(body, SettingRow("Show Gemini button",
                "Show the Gemini button in the address bar", showGeminiCheck));
            AddRow(body, SettingRow("Show ChatGPT button",
                "Show the ChatGPT button in the address bar", showChatGptCheck));
            content.Children.Add(root);
        }

        // ---- Search engine
        {
            var (root, body) = NewSection(MaterialIconKind.Magnify, "Search engine",
                "Used when you type a search in the address bar");
            AddRow(body, SettingRow("Search engine", "Default search provider", searchCombo));
            content.Children.Add(root);
        }

        // ---- On startup
        {
            var (root, body) = NewSection(MaterialIconKind.Play, "On startup",
                "Choose what opens when Browser UI starts");
            AddRow(body, SettingRow("Account on startup",
                "Open the last account automatically, or show the accounts page to choose an account each time",
                startupAccountCombo));
            AddRow(body, SettingRow("Open on startup", null, startupCombo));
            AddRow(body, SettingRow("Specific page",
                "Used when “Open a specific page” is selected above", startupUrlBox));
            AddRow(body, SettingRow("Launch Browser UI when Windows starts",
                "Launch Browser UI automatically when you sign in to Windows (begin browsing instantly)",
                launchControls));
            content.Children.Add(root);
        }

        // ---- Languages and translation
        {
            var (root, body) = NewSection(Glyphs.Globe, "Languages and translation",
                "Translation and the languages websites see");
            AddRow(body, SettingRow("Use Google Translate",
                "When on, Browser UI will offer to translate sites into your preferred language. It can also automatically translate sites.",
                offerTranslateCheck));
            AddRow(body, SettingRow("Show translation prompt automatically on new pages",
                "When on, the “Translate this page?” prompt appears automatically when a page in another language opens. You can still translate manually from the toolbar.",
                showTranslatePromptCheck));
            AddRow(body, SettingRow("Translate into this language",
                "Default target language when you translate a page", translateTargetCombo));
            AddLanguageListBlock(body, "Automatically translate these languages",
                "Pages in these languages are translated without asking.",
                ParseLanguageCodes(_store.Data.Settings.TranslateAutoLanguages),
                codes => _store.Data.Settings.TranslateAutoLanguages = JoinLanguageCodes(codes),
                ordered: false);
            AddLanguageListBlock(body, "Never offer to translate these languages",
                "You will not be offered a translation for pages in these languages.",
                ParseLanguageCodes(_store.Data.Settings.TranslateNeverLanguages),
                codes => _store.Data.Settings.TranslateNeverLanguages = JoinLanguageCodes(codes),
                ordered: false);
            AddLanguageListBlock(body, "Websites in your languages",
                "Let websites know the languages you speak, in order. They'll show content in those languages, when possible.",
                EffectivePreferredLanguages(),
                codes =>
                {
                    _store.Data.Settings.PreferredLanguages = JoinLanguageCodes(codes);
                    foreach (var tab in _tabs)
                        if (tab.View?.CoreWebView2 is { } tabCore)
                            _ = ApplyPreferredLanguagesAsync(tabCore);
                },
                ordered: true);
            AddRow(body, SettingRow("Spell check",
                "Check for spelling errors when you type text on web pages — applies after restarting Browser UI",
                spellCheckCheck));
            content.Children.Add(root);
        }

        // ---- Privacy and security
        {
            var (root, body) = NewSection(Glyphs.ShieldCheck, "Privacy and security",
                "Site permissions, protected browsing and security checks");

            var permHead = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 4) };
            permHead.Children.Add(UiFactory.Text("Site permissions", 13, Pal.Ink, UiWeight.Medium));
            var permDesc = UiFactory.Text(
                "Camera, microphone, location and similar access that sites asked for — decisions saved with “remember” are listed here.",
                12, Pal.Muted);
            permDesc.TextWrapping = TextWrapping.Wrap;
            permHead.Children.Add(permDesc);
            body.Children.Add(permHead);

            var savedPermissions = s.Permissions
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList();
            if (savedPermissions.Count == 0)
            {
                if (body.Children.Count > 0) body.Children.Add(RowDivider());
                body.Children.Add(UiFactory.Text("No site permissions saved yet.", 12, Pal.Muted));
            }
            foreach (var (key, decision) in savedPermissions)
            {
                var capturedKey = key;
                var parts = key.Split('|');
                var origin = parts.Length >= 3 ? parts[1] : key;
                var kind = parts.Length >= 3 ? parts[2] : "";
                var profileName = parts.Length >= 3 ? parts[0] : "";
                var allowed = string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase);
                var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
                controls.Children.Add(UiFactory.Text(allowed ? "Allow" : "Deny", 13,
                    allowed ? Pal.Success : Pal.Danger, UiWeight.Medium));
                var revokeBtn = UiFactory.PillButton(Pal, "Revoke", false, 32);
                AutomationProperties.SetName(revokeBtn, $"Revoke permission {origin} {kind}");
                revokeBtn.Click += (_, _) =>
                {
                    _store.Data.Settings.Permissions.Remove(capturedKey);
                    _store.Save();
                    RefreshContentVisibility();
                };
                controls.Children.Add(revokeBtn);
                AddRow(body, SettingRow(
                    string.IsNullOrEmpty(origin) ? kind : origin,
                    string.Join(" · ", new[] { kind, profileName }.Where(x => !string.IsNullOrWhiteSpace(x))),
                    controls));
            }
            if (savedPermissions.Count > 0)
            {
                var clearBtn = UiFactory.PillButton(Pal, "Clear all", false, 34);
                AutomationProperties.SetName(clearBtn, "Clear all site permissions");
                clearBtn.Click += async (_, _) =>
                {
                    if (!await ConfirmAsync("Clear all site permissions?",
                        "Every saved allow/deny decision will be removed. Sites will ask again the next time they need access.",
                        "Clear all"))
                        return;
                    _store.Data.Settings.Permissions.Clear();
                    _store.Save();
                    RefreshContentVisibility();
                };
                AddRow(body, SettingRow("Saved decisions",
                    $"{savedPermissions.Count} saved permissions", clearBtn));
            }

            AddRow(body, SettingRow("Clear browsing data",
                "History, with clearing by time range",
                OpenButton("Clear browsing data", () => OpenInternalPage("history"))));

            // Web/download protection (moved from the old bottom section):
            // SmartScreen stays on, known malicious sites are blocked from
            // a regularly updated list, and risky finished downloads are
            // scanned with Windows Defender when available.
            var (blockCount, blockUpdated) = _store.GetBlocklistInfo();
            string BlocklistStatusText() => Localizer.F(
                "Known malicious sites blocked: {0} (list updated {1}).",
                blockCount.ToString("N0"),
                blockUpdated is { } updated ? updated.ToLocalTime().ToString("g") : Localizer.T("never"));
            var blockStatus = UiFactory.Text(BlocklistStatusText(), 12, Pal.Muted);
            blockStatus.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetName(blockStatus, "Blocklist status");
            var updateBlockBtn = UiFactory.PillButton(Pal, "Update blocklist now", false, 36);
            AutomationProperties.SetName(updateBlockBtn, "Update blocklist now");
            ToolTipService.SetToolTip(updateBlockBtn, "Download the latest known malicious-site list now");
            updateBlockBtn.Click += (_, _) => _ = RunWithLoaderAsync(updateBlockBtn, async () =>
            {
                try
                {
                    await _store.RefreshBlocklistsAsync();
                    (blockCount, blockUpdated) = _store.GetBlocklistInfo();
                    blockStatus.Text = BlocklistStatusText();
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("Web and download protection", ex.Message);
                }
            });
            var protectionTexts = new StackPanel { Spacing = 4 };
            protectionTexts.Children.Add(UiFactory.Text("Web and download protection", 13, Pal.Ink, UiWeight.Medium));
            var protectionDesc = UiFactory.Text(
                "Microsoft Defender SmartScreen reputation checks are enabled for pages and downloads in this app. Known phishing and malware sites are blocked before loading, and finished downloads are scanned with Windows Defender when available. Microsoft collects reputation data as described in its privacy statement.",
                12, Pal.Muted);
            protectionDesc.TextWrapping = TextWrapping.Wrap;
            protectionTexts.Children.Add(protectionDesc);
            protectionTexts.Children.Add(blockStatus);
            AddRow(body, protectionTexts);
            updateBlockBtn.Margin = new Thickness(0, 10, 0, 0);
            body.Children.Add(updateBlockBtn);

            // Security checkup links + manual breach check (k-anonymity:
            // only the first 5 hex chars of the SHA-1 leave the device).
            var secHead = UiFactory.Text("Security check", 13, Pal.Ink, UiWeight.Medium);
            secHead.Margin = new Thickness(0, 14, 0, 0);
            body.Children.Add(secHead);
            AddRow(body, SettingRow("Google Security Checkup", "Your Google account's security page",
                OpenButton("Google Security Checkup",
                    () => NavigateFromAddressInput("https://myaccount.google.com/security-checkup"))));
            AddRow(body, SettingRow("Google Password Manager", "Check saved passwords for leaks and reuse",
                OpenButton("Google Password Manager",
                    () => NavigateFromAddressInput("https://passwords.google.com"))));
            AddRow(body, SettingRow("Mozilla Monitor", "Check whether your email appeared in breaches",
                OpenButton("Mozilla Monitor",
                    () => NavigateFromAddressInput("https://monitor.mozilla.org"))));
            AddRow(body, SettingRow("Have I Been Pwned", "Browse known breaches and learn more",
                OpenButton("Have I Been Pwned",
                    () => NavigateFromAddressInput("https://haveibeenpwned.com"))));

            var pwResult = UiFactory.Text("", 13, Pal.Muted);
            pwResult.TextWrapping = TextWrapping.Wrap;
            pwResult.Margin = new Thickness(0, 8, 0, 0);
            var pwBox = new PasswordBox
            {
                PlaceholderText = "Password to check",
                PasswordRevealMode = PasswordRevealMode.Peek,
                MinWidth = 280,
                Height = 36,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(pwBox, "Password to check");
            var pwBtn = UiFactory.PillButton(Pal, "Check", false, 36);
            pwBtn.Click += (_, _) => _ = RunWithLoaderAsync(pwBtn,
                () => CheckPasswordAgainstBreachesAsync(pwBox, pwResult, pwBtn));
            var pwControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            pwControls.Children.Add(pwBox);
            pwControls.Children.Add(pwBtn);
            AddRow(body, SettingRow("Check a password against known breaches",
                "Only a short hash prefix is sent — the password itself never leaves this device and is never stored.",
                pwControls));
            body.Children.Add(pwResult);
            content.Children.Add(root);
        }

        // ---- Downloads
        {
            var (root, body) = NewSection(Glyphs.Download, "Downloads",
                "Where new downloads are saved");
            var browseBtn = UiFactory.PillButton(Pal, "Browse", false, 36);
            AutomationProperties.SetName(browseBtn, "Browse downloads folder");
            browseBtn.Click += async (_, _) =>
            {
                var picked = await PickExtensionFolderAsync();
                if (!string.IsNullOrEmpty(picked))
                {
                    downloadBox.Text = picked;
                    // The box never had focus (the picker is modal), so
                    // LostFocus would never fire — apply right away.
                    _ = ApplyFormSettingsAsync(downloadBox);
                }
            };
            var folderControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            folderControls.Children.Add(downloadBox);
            folderControls.Children.Add(browseBtn);
            AddRow(body, SettingRow("Downloads folder (blank = system Downloads)",
                "Leave empty to use the Windows Downloads folder", folderControls));
            AddRow(body, SettingRow("Downloads page",
                "Progress, cancel and open finished downloads",
                OpenButton("Open Downloads page", () => OpenInternalPage("downloads"))));
            content.Children.Add(root);
        }

        // ---- Apps and extensions
        {
            var (root, body) = NewSection(Glyphs.Extension, "Apps and extensions",
                "Installed apps, shortcuts and browser extensions");
            // Install-as-app defaults: the two checkboxes in the install
            // form start here (each install can still override them, and
            // the settings only apply to NEW installs).
            AddRow(body, SettingRow("Show installed apps in the in-app Apps page",
                "New installs appear on the Apps page inside Browser UI. Turn off to install as a Windows shortcut only by default.",
                installShowCheck));
            AddRow(body, SettingRow("Create a Windows shortcut when installing an app",
                "Creates Desktop and Start menu shortcuts that open the installed site in its own app window.",
                installShortcutCheck));
            AddRow(body, SettingRow("Extensions",
                "Browser extensions for all profiles or this account only",
                OpenButton("Extensions", () => OpenInternalPage("extensions"))));

            var installedHead = new StackPanel { Spacing = 2, Margin = new Thickness(0, 16, 0, 0) };
            installedHead.Children.Add(UiFactory.Text("Installed apps", 13, Pal.Ink, UiWeight.Medium));
            var installedDesc = UiFactory.Text(
                "Manage every installed app here, including shortcut-only installs that do not appear on the Apps page.",
                12, Pal.Muted);
            installedDesc.TextWrapping = TextWrapping.Wrap;
            installedHead.Children.Add(installedDesc);
            body.Children.Add(installedHead);

            if (_store.Data.Apps.Count == 0)
            {
                body.Children.Add(UiFactory.Text(
                    "No installed apps yet. Use Install as app on any page.", 12, Pal.Muted));
            }
            foreach (var installedApp in _store.Data.Apps.ToList())
            {
                var capturedApp = installedApp;
                var capturedName = string.IsNullOrWhiteSpace(capturedApp.Name)
                    ? ServiceCatalog.HostOf(capturedApp.Url) : capturedApp.Name;
                var badges = new List<string>
                {
                    capturedApp.ShowInApps ? "In-app Apps page" : "Shortcut only",
                    AppShortcut.Exists(capturedApp) ? "Windows shortcut" : "No Windows shortcut",
                };
                var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(UiFactory.Text(capturedName, 13, Pal.Ink, UiWeight.SemiBold, trim: true));
                texts.Children.Add(UiFactory.Text(
                    $"{ServiceCatalog.HostOf(capturedApp.Url)} · {string.Join(" · ", badges)}",
                    11, Pal.Muted, trim: true));

                var hasShortcut = AppShortcut.Exists(capturedApp);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var openBtn = UiFactory.PillButton(Pal, "Open", false, 32);
                openBtn.Click += (_, _) => LaunchAppAsWindow(capturedApp);
                var shortcutToggleBtn = UiFactory.PillButton(Pal,
                    hasShortcut ? "Remove shortcut" : "Create shortcut", false, 32);
                shortcutToggleBtn.Click += (_, _) => _ = RunWithLoaderAsync(shortcutToggleBtn, async () =>
                {
                    if (AppShortcut.Exists(capturedApp))
                    {
                        AppShortcut.Delete(capturedApp);
                    }
                    else
                    {
                        var shortcutError = await AppShortcut.TryCreateAsync(capturedApp);
                        if (shortcutError is not null)
                        {
                            _ = ShowMessageAsync("Windows shortcut", shortcutError);
                            return;
                        }
                    }
                    RefreshContentVisibility();
                });
                var refreshIconBtn = UiFactory.PillButton(Pal, "Refresh icon", false, 32);
                refreshIconBtn.Click += (_, _) => _ = RunWithLoaderAsync(refreshIconBtn, async () =>
                {
                    if (await RefreshAppIconAsync(capturedApp)) RefreshContentVisibility();
                    else _ = ShowMessageAsync("Refresh icon", "Could not fetch a new icon for this app.");
                });
                var uninstallBtn = UiFactory.PillButton(Pal, "Uninstall", false, 32);
                uninstallBtn.Click += async (_, _) =>
                {
                    ApplyUninstallChoice(capturedApp, await ConfirmUninstallAsync(capturedApp));
                };
                actions.Children.Add(openBtn);
                actions.Children.Add(shortcutToggleBtn);
                actions.Children.Add(refreshIconBtn);
                actions.Children.Add(uninstallBtn);

                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var tile = UiFactory.ServiceTile(Pal, capturedApp, 32);
                tile.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(tile);
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);
                Grid.SetColumn(actions, 2);
                row.Children.Add(actions);
                AddRow(body, row);
            }
            content.Children.Add(root);
        }

        // ---- Tabs and AI panels
        {
            var (root, body) = NewSection(Glyphs.Tab, "Tabs and AI panels",
                "Background tab suspending and the AI chat panels");
            AddRow(body, SettingRow("Suspend background tabs after (minutes, 0 = never)",
                "Frozen tabs keep their place and reload on return", suspendBox));
            AddRow(body, SettingRow("Automatically send page context to Gemini/ChatGPT (off = send manually with the attach button)",
                "When on, opening the Gemini or ChatGPT panel (or navigating with it open) sends the current page context automatically. When off, context is sent only when you press the paperclip attach button in the panel.",
                aiContextCheck));
            AddRow(body, SettingRow("All tabs",
                "Every open tab as a card",
                OpenButton("All tabs", () => OpenInternalPage("tabs"))));
            AddRow(body, SettingRow("AI apps",
                "Opens the AI apps panel",
                OpenButton("AI apps", () => OpenInternalPage("ai"))));
            content.Children.Add(root);
        }

        // ---- Backup and reset
        {
            var (root, body) = NewSection(Glyphs.Save, "Backup and reset",
                "Export everything, restore from a file, or reset the settings above");
            var backupText = UiFactory.Text(
                "A backup contains accounts, apps, bookmarks, history and settings (BrowserUI data file). Sign-in cookies are not included — you will sign in again after a restore.",
                13, Pal.Muted);
            backupText.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(backupText);
            var exportCard = MediumCommandCard(Glyphs.Download, "Export backup",
                "Save a Browser UI backup file now", () => { });
            exportCard.Click += (_, _) => _ = RunWithLoaderAsync(exportCard, ExportBackupAsync);
            var restoreCard = MediumCommandCard(Glyphs.Refresh, "Restore backup",
                "Replace current data from a backup file", () => { }, danger: true);
            restoreCard.Click += (_, _) => _ = RunWithLoaderAsync(restoreCard, RestoreBackupAsync);
            body.Children.Add(CommandsSection(
                exportCard,
                restoreCard,
                MediumCommandCard(Glyphs.Refresh, "Reset settings",
                    "Restore search, theme, downloads and tabs defaults (language and permissions kept)",
                    () => _ = ResetSettingsAsync(), danger: true)));
            content.Children.Add(root);
        }

        async Task ResetSettingsAsync()
        {
            if (!await ConfirmAsync("Reset settings to defaults?",
                "Search engine, theme, downloads folder, tab suspending, the Google rail, AI context and the install defaults return to their defaults. Your language and saved site permissions are kept.",
                "Reset"))
                return;
            var oldTheme = _store.Data.Settings.Theme;
            var oldRail = _store.Data.Settings.HideGoogleRail;
            var keepLanguage = _store.Data.Settings.Language;
            var keepPermissions = _store.Data.Settings.Permissions;
            _store.Data.Settings = new SettingsInfo
            {
                Language = keepLanguage,
                Permissions = keepPermissions,
            };
            _store.Save();
            // Defaults turn off launch-at-startup: drop the Run entry too.
            _ = SyncLaunchAtWindowsStartup(false);
            if (_store.Data.Settings.HideGoogleRail != oldRail) ApplyRailToOpenTabs();
            if (_store.Data.Settings.Theme != oldTheme) ApplyTheme();
            // Refresh the toolbar (Gemini/ChatGPT button visibility comes
            // from RefreshToolbar) and re-apply zoom/font to open tabs.
            RefreshToolbar();
            foreach (var tab in _tabs)
            {
                if (tab.IsInternal) continue;
                tab.Zoom = _store.Data.Settings.DefaultZoomPercent / 100.0;
                _ = ApplyZoomAsync(tab);
            }
            RefreshContentVisibility();
            Localizer.Apply(RootGrid);
        }

        // ---- About
        {
            var (root, body) = NewSection(MaterialIconKind.Information, "About",
                "Browser UI on this device");
            var version = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? "—";
            var dataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrowserUI");
            void AboutRow(string label, string value)
            {
                var val = UiFactory.Text(value, 13, Pal.Ink, UiWeight.Medium, trim: true);
                AddRow(body, SettingRow(label, null, val));
            }
            AboutRow("Version", version);
            AboutRow("Data location", dataFolder);
            if (account is not null) AboutRow("Active profile", account.WebViewProfileName);
            AboutRow("Accounts", _store.Data.Accounts.Count.ToString("N0"));
            AboutRow("Installed apps", _store.Data.Apps.Count.ToString("N0"));
            AboutRow("Bookmarks", _store.Data.Bookmarks.Count.ToString("N0"));
            content.Children.Add(root);
        }

        /* ------------------------------------------------------------ nav + search */

        var navButtons = new Button[sectionRoots.Count];
        var englishHaystacks = new string[sectionRoots.Count];
        for (int i = 0; i < sectionRoots.Count; i++)
        {
            var sb = new StringBuilder();
            CollectTexts(sectionRoots[i].Root, sb);
            englishHaystacks[i] = sb.ToString();
        }

        // Exactly one section is inside the content pane at a time.
        int activeSection = 0;
        bool showingPlaceholder = false;
        var noMatchText = UiFactory.Text("No matching settings.", 13, Pal.Muted);

        void SelectSection(int index)
        {
            activeSection = index;
            _settingsSectionIndex = index;
            showingPlaceholder = false;
            content.Children.Clear();
            var root = sectionRoots[index].Root;
            content.Children.Add(root);
            // Sections outside the pane at build time were not reached by
            // the whole-page Localizer.Apply; translate on first show.
            Localizer.Apply(root);
            for (int i = 0; i < navButtons.Length; i++)
            {
                if (navButtons[i] is { } navBtn)
                    navBtn.Background = i == index ? Pal.Hover : Pal.Transparent;
            }
        }

        Button NavButton(int index)
        {
            var (_, title, glyph) = sectionRoots[index];
            var bodyStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            bodyStack.Children.Add(UiFactory.Icon(glyph, 18, Pal.Accent));
            bodyStack.Children.Add(UiFactory.Text(title, 13, Pal.Ink, UiWeight.Medium));
            UiFactory.DisableHitTest(bodyStack);
            var btn = new Button
            {
                Content = bodyStack,
                Background = Pal.Transparent,
                BorderBrush = Pal.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            btn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
            btn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
            btn.Resources["ButtonForegroundPointerOver"] = Pal.Ink;
            btn.Resources["ButtonForegroundPressed"] = Pal.Ink;
            AutomationProperties.SetName(btn, title);
            ToolTipService.SetToolTip(btn, title);
            btn.Click += (_, _) => SelectSection(index);
            navButtons[index] = btn;
            return btn;
        }

        // Search filters the SIDE PANEL entries; the pane follows to the
        // first matching section (or shows the empty placeholder).
        searchBox.TextChanged += (_, _) =>
        {
            var query = (searchBox.Text ?? "").Trim();
            int firstMatch = -1;
            bool activeMatches = query.Length == 0;
            for (int i = 0; i < sectionRoots.Count; i++)
            {
                bool show = true;
                if (query.Length > 0)
                {
                    var live = new StringBuilder();
                    CollectTexts(sectionRoots[i].Root, live);
                    var haystack = englishHaystacks[i] + "\n" + live;
                    show = haystack.Contains(query, StringComparison.OrdinalIgnoreCase);
                }
                if (show && firstMatch < 0) firstMatch = i;
                if (i == activeSection && show) activeMatches = true;
                if (navButtons[i] is { } navBtn)
                    navBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
            if (query.Length == 0)
            {
                SelectSection(activeSection);
            }
            else if (activeMatches)
            {
                if (showingPlaceholder) SelectSection(activeSection);
            }
            else if (firstMatch >= 0)
            {
                SelectSection(firstMatch);
            }
            else
            {
                showingPlaceholder = true;
                content.Children.Clear();
                Localizer.Apply(noMatchText);
                content.Children.Add(noMatchText);
            }
        };

        // Permanent vertical side panel (column 0) + content pane
        // (column 1) showing only the active section. The same layout
        // serves 13" and 15.6" screens — no horizontal strip anywhere.
        var panelStack = new StackPanel { Spacing = 2, Padding = new Thickness(16, 20, 16, 20) };
        panelStack.Children.Add(UiFactory.Text("Settings", 20, Pal.Ink, UiWeight.SemiBold));
        panelStack.Children.Add(searchBox);
        var navStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 14, 0, 0) };
        for (int i = 0; i < sectionRoots.Count; i++) navStack.Children.Add(NavButton(i));
        panelStack.Children.Add(navStack);
        var panelBorder = new Border
        {
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = panelStack,
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(232) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(panelBorder, 0);
        grid.Children.Add(panelBorder);
        var scroller = PageScroll(content, 880, new Thickness(32, 24, 32, 24));
        Grid.SetColumn(scroller, 1);
        grid.Children.Add(scroller);
        SelectSection(Math.Clamp(_settingsSectionIndex, 0, sectionRoots.Count - 1));
        return PageShell(grid);
    }

    /* ------------------------------------------------------------ Windows integration
       Launch-at-startup (HKCU Run) and default-browser detection
       (UrlAssociations UserChoice ProgId). Browser UI is unpackaged, so
       it cannot become the default browser itself — Windows 11 requires
       the choice in Settings, which the notice button opens. */

    private const string LaunchAtStartupValueName = "BrowserUI";

    private static bool IsLaunchAtWindowsStartupEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run");
            return key?.GetValue(LaunchAtStartupValueName) is string value && value.Length > 0;
        }
        catch { return false; }
    }

    private static bool SyncLaunchAtWindowsStartup(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return false;
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? typeof(MainWindow).Assembly.Location;
                if (string.IsNullOrEmpty(exe)) return false;
                // Launched via `dotnet BrowserUI.dll`, ProcessPath is
                // dotnet.exe itself — register it with the dll instead.
                if (string.Equals(Path.GetFileName(exe), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var dll = typeof(MainWindow).Assembly.Location;
                    if (string.IsNullOrEmpty(dll)) return false;
                    key.SetValue(LaunchAtStartupValueName, $"\"{exe}\" \"{dll}\"");
                }
                else
                {
                    key.SetValue(LaunchAtStartupValueName, $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue(LaunchAtStartupValueName, throwOnMissingValue: false);
            }
            return enabled;
        }
        catch { return false; }
    }

    private static bool IsDefaultBrowserForHttp()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice");
            var progId = key?.GetValue("ProgId") as string;
            return !string.IsNullOrEmpty(progId) &&
                progId.Contains("BrowserUI", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // Manual breach check (Have I Been Pwned range API, k-anonymity):
    // SHA-1 is computed locally, only its first 5 hex chars are sent,
    // and the suffix match happens on this machine. The typed password
    // is cleared from the box right after hashing and never stored.
    private async Task CheckPasswordAgainstBreachesAsync(PasswordBox box, TextBlock result, Button button)
    {
        string password = box.Password ?? "";
        if (password.Length == 0)
        {
            result.Foreground = Pal.Danger;
            result.Text = Localizer.T("Enter a password first.");
            return;
        }
        string hex = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password)));
        box.Password = "";
        string prefix = hex[..5];
        string suffix = hex[5..];
        button.IsEnabled = false;
        result.Foreground = Pal.Muted;
        result.Text = Localizer.T("Checking...");
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("BrowserUI-SecurityCheck");
            string body = await client.GetStringAsync($"https://api.haveibeenpwned.com/range/{prefix}");
            long count = 0;
            foreach (var line in body.Split('\n'))
            {
                var parts = line.Trim().Split(':');
                if (parts.Length == 2 &&
                    string.Equals(parts[0].Trim(), suffix, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(parts[1].Trim(), out var n))
                {
                    count = n;
                    break;
                }
            }
            if (count > 0)
            {
                result.Foreground = Pal.Danger;
                result.Text = Localizer.F(
                    "This password appeared {0} times in known data breaches. Do not use it.",
                    count.ToString("N0"));
            }
            else
            {
                result.Foreground = Pal.Muted;
                result.Text = Localizer.T("This password was not found in known breaches.");
            }
        }
        catch
        {
            result.Foreground = Pal.Danger;
            result.Text = Localizer.T("Could not reach the breach database. Check your connection and try again.");
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
