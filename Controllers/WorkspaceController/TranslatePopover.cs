using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using System.Text.Json;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    /* ------------------------------------------------------- translate popover */

    // Settings > Languages: an explicit target language wins; otherwise
    // follow the UI language (Arabic UI translates to Arabic).
    private string DefaultTranslationTarget()
    {
        var configured = _store.Data.Settings.TranslateTargetLanguage;
        return string.IsNullOrWhiteSpace(configured)
            ? (Localizer.IsArabic ? "ar" : "en")
            : configured.Trim();
    }

    // Comma-joined language-code lists stored in settings (auto-translate,
    // never-offer, preferred languages).
    private static List<string> ParseLanguageCodes(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? new List<string>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(code => code.Trim())
                .Where(code => code.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

    private static string JoinLanguageCodes(IEnumerable<string> codes) =>
        string.Join(",", codes);

    private static string PrimaryLanguage(string code) =>
        code.Split('-', '_')[0].Trim().ToLowerInvariant();

    // Effective "websites in your languages" list: the stored order, or
    // the UI language first when nothing was saved yet.
    private List<string> EffectivePreferredLanguages()
    {
        var list = ParseLanguageCodes(_store.Data.Settings.PreferredLanguages);
        if (list.Count == 0) list.Add(Localizer.IsArabic ? "ar" : "en");
        return list;
    }

    // Sends the preferred languages to a tab's engine as Accept-Language
    // plus a locale override (navigator.language / Intl). Applied when a
    // tab's engine is created; list edits re-apply to open tabs.
    private async Task ApplyPreferredLanguagesAsync(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        try
        {
            var languages = EffectivePreferredLanguages();
            if (languages.Count == 0) return;
            var header = string.Join(",", languages.Select((code, i) => i == 0
                ? code
                : $"{code};q={Math.Max(0.1, 1.0 - i * 0.1).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}"));
            await core.CallDevToolsProtocolMethodAsync(
                "Network.setExtraHTTPHeaders",
                $"{{\"headers\":{{\"Accept-Language\":\"{header}\"}}}}");
            await core.CallDevToolsProtocolMethodAsync(
                "Emulation.setLocaleOverride",
                $"{{\"locale\":\"{languages[0]}\"}}");
        }
        catch { }
    }

    // Native language names: each entry stays readable in its own script and
    // is never machine-translated by the visual-tree walker.
    private static readonly (string Code, string Label)[] TranslateLanguages =
    {
        ("ar", "العربية"),
        ("en", "English"),
        ("fr", "Français"),
        ("es", "Español"),
        ("de", "Deutsch"),
        ("tr", "Türkçe"),
        ("ur", "اردو"),
        ("hi", "हिन्दी"),
        ("fa", "فارسی"),
        ("zh-CN", "中文"),
        ("ja", "日本語"),
        ("ko", "한국어"),
        ("ru", "Русский"),
        ("pt", "Português"),
        ("id", "Bahasa Indonesia"),
        ("it", "Italiano"),
        ("nl", "Nederlands"),
        ("he", "עברית"),
    };

    private static string TranslationLanguageLabel(string code)
    {
        foreach (var (itemCode, label) in TranslateLanguages)
            if (string.Equals(itemCode, code, StringComparison.OrdinalIgnoreCase))
                return label;
        return code;
    }

    private string? _translatePopoverTabId;
    private bool _translatePopoverAnchored;

    // Toolbar Language button: opens the language popover under the button,
    // or closes it when it is already showing anchored to that button.
    private void ToggleLanguagePopover(FrameworkElement anchor)
    {
        if (TranslatePopoverHost.Visibility == Visibility.Visible && _translatePopoverAnchored)
        {
            CloseTranslatePopover();
            return;
        }
        var webTab = ActiveTab is { IsInternal: false } t ? t : null;
        OpenTranslatePopoverCore(webTab, anchor);
    }

    private void OpenTranslatePopover(BrowserTab tab)
    {
        if (tab.IsInternal) return;
        OpenTranslatePopoverCore(tab, null);
    }

    private void OpenTranslatePopoverCore(BrowserTab? tab, FrameworkElement? anchor)
    {
        // The popover always follows the stored UI language.
        Localizer.SetLanguage(_store.Data.Settings.Language);
        CloseChromeMenu();
        CloseDownloadsPopover();
        CloseOverlay();
        if (tab is not null && string.IsNullOrEmpty(tab.TranslationTarget))
            tab.TranslationTarget = DefaultTranslationTarget();
        _translatePopoverTabId = tab?.Id;
        _translatePopoverAnchored = anchor is not null;
        double cardWidth = Math.Min(380, Math.Max(300,
            (RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 380) - 16));
        TranslatePopoverCard.Width = cardWidth;
        BuildTranslatePopover(tab);

        if (anchor is not null)
        {
            // Anchor under the tab-strip button: convert its bottom-left
            // point into this host's column coordinates and clamp on-screen.
            // In Arabic the anchor button sits at the toolbar's left (end)
            // side and the host column is mirrored, so the popover takes
            // the end-anchored placement under it instead.
            double colLeft = SidebarColumn.ActualWidth + SidebarGapColumn.ActualWidth;
            Point p;
            try { p = anchor.TransformToVisual(RootGrid).TransformPoint(new Point(0, anchor.ActualHeight)); }
            catch { p = new Point(colLeft + 8, 40); }
            if (Localizer.IsArabic)
            {
                // The language button is at the toolbar's physical left end
                // in Arabic; anchor the popover under it on that side.
                TranslatePopoverHost.HorizontalAlignment = HorizontalAlignment.Left;
                TranslatePopoverHost.Margin = new Thickness(8, p.Y + 4, 8, 0);
            }
            else
            {
                double total = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : colLeft + cardWidth + 16;
                double maxLeft = Math.Max(8, total - colLeft - cardWidth - 8);
                double left = Math.Clamp(p.X - colLeft, 8, maxLeft);
                TranslatePopoverHost.HorizontalAlignment = HorizontalAlignment.Left;
                TranslatePopoverHost.Margin = new Thickness(left, p.Y + 4, 8, 0);
            }
        }
        else
        {
            TranslatePopoverHost.HorizontalAlignment = Localizer.IsArabic
                ? HorizontalAlignment.Left
                : HorizontalAlignment.Right;
            TranslatePopoverHost.Margin = new Thickness(8, 88, 8, 0);
        }

        TranslatePopoverBackdrop.Visibility = Visibility.Visible;
        TranslatePopoverHost.Visibility = Visibility.Visible;
        // Mirrors the popover subtree with the shell direction (RTL in
        // Arabic); the wording was already localized at build time.
        Localizer.Apply(TranslatePopoverContent);
    }

    private void CloseTranslatePopover()
    {
        TranslatePopoverHost.Visibility = Visibility.Collapsed;
        TranslatePopoverBackdrop.Visibility = Visibility.Collapsed;
        TranslatePopoverContent.Children.Clear();
        _translatePopoverTabId = null;
        _translatePopoverAnchored = false;
    }

    private void DismissTranslatePopover()
    {
        if (ActiveTab is { } tab && _translatePopoverTabId == tab.Id)
            tab.TranslationOffered = false;
        CloseTranslatePopover();
    }

    private void TranslatePopoverBackdrop_Tapped(object sender, TappedRoutedEventArgs e) =>
        DismissTranslatePopover();

    private void RefreshTranslatePopover(BrowserTab tab)
    {
        if (TranslatePopoverHost.Visibility != Visibility.Visible ||
            _translatePopoverTabId != tab.Id) return;
        Localizer.SetLanguage(_store.Data.Settings.Language);
        BuildTranslatePopover(tab);
        Localizer.Apply(TranslatePopoverContent);
    }

    // Builds the popover body: page translation (target language, translate /
    // show original) when a web tab is active, plus the instant display
    // language switch. With no web tab (internal page or none) only the
    // language switch and a short hint are shown.
    private void BuildTranslatePopover(BrowserTab? tab)
    {
        TranslatePopoverContent.Children.Clear();
        bool hasWebTab = tab is { IsInternal: false };
        string target = tab is null || string.IsNullOrEmpty(tab.TranslationTarget)
            ? DefaultTranslationTarget()
            : tab.TranslationTarget;
        string targetLabel = TranslationLanguageLabel(target);

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // All popover strings are localized explicitly from the current UI
        // language at build time; only the ComboBox items keep their native
        // language names. (Localizer.Apply afterwards mirrors the subtree
        // with the shell direction.)
        var heading = new StackPanel { Spacing = 2 };
        string title;
        if (!hasWebTab) title = "Language";
        else if (tab!.TranslationBusy) title = "Translating…";
        else if (tab.Translated) title = "Translated by Google";
        else if (tab.TranslationFailed) title = "Could not translate this page.";
        else title = tab.TranslationOffered ? "Translate this page?" : "Translate page";
        heading.Children.Add(UiFactory.Text(Localizer.T(title), 15, Pal.Ink, UiWeight.SemiBold));
        if (hasWebTab && tab!.Translated)
            heading.Children.Add(UiFactory.Text(Localizer.F("Translated to {0}.", targetLabel), 12, Pal.Muted));
        else if (hasWebTab && tab is not null && !tab.TranslationBusy)
            heading.Children.Add(UiFactory.Text(Localizer.T("Choose the language to translate this page into."), 12, Pal.Muted));
        else if (!hasWebTab)
            heading.Children.Add(UiFactory.Text(Localizer.T("Switch the app language instantly."), 12, Pal.Muted));
        Grid.SetColumn(heading, 0);
        header.Children.Add(heading);

        var closeBtn = UiFactory.IconButton(Pal, MaterialIconKind.Close, Localizer.T("Close"), 28, 13);
        closeBtn.Click += (_, _) => DismissTranslatePopover();
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        TranslatePopoverContent.Children.Add(header);

        if (hasWebTab && tab is not null)
        {
            var languageRow = new StackPanel { Spacing = 4 };
            languageRow.Children.Add(UiFactory.Text(Localizer.T("Translate to"), 12, Pal.Muted, UiWeight.Medium));
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 36,
                CornerRadius = new CornerRadius(8),
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                BorderBrush = Pal.Line,
            };
            int selected = 0;
            for (int i = 0; i < TranslateLanguages.Length; i++)
            {
                combo.Items.Add(TranslateLanguages[i].Label);
                if (string.Equals(TranslateLanguages[i].Code, target, StringComparison.OrdinalIgnoreCase))
                    selected = i;
            }
            combo.SelectedIndex = selected;
            combo.IsEnabled = !tab.TranslationBusy;
            combo.SelectionChanged += (_, _) =>
            {
                if (combo.SelectedIndex >= 0 && combo.SelectedIndex < TranslateLanguages.Length)
                    tab.TranslationTarget = TranslateLanguages[combo.SelectedIndex].Code;
            };
            languageRow.Children.Add(combo);
            TranslatePopoverContent.Children.Add(languageRow);

            if (tab.TranslationBusy)
            {
                var busy = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                busy.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
                busy.Children.Add(UiFactory.Text(Localizer.T("Translating…"), 12, Pal.Muted));
                TranslatePopoverContent.Children.Add(busy);
            }

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var translateBtn = UiFactory.PillButton(Pal, Localizer.T(tab.Translated ? "Translate" : "Translate page"), true, 32);
            translateBtn.IsEnabled = !tab.TranslationBusy;
            translateBtn.Click += (_, _) => _ = TranslateActiveTabAsync(tab);
            buttons.Children.Add(translateBtn);
            if (tab.Translated)
            {
                var restoreBtn = UiFactory.PillButton(Pal, Localizer.T("Show original"), false, 32);
                restoreBtn.Click += (_, _) => _ = RestoreActiveTabAsync(tab);
                buttons.Children.Add(restoreBtn);
            }
            if (tab.TranslationOffered && !tab.Translated)
            {
                var noBtn = UiFactory.PillButton(Pal, Localizer.T("No thanks"), false, 32);
                noBtn.Background = Pal.Transparent;
                noBtn.BorderBrush = Pal.Transparent;
                noBtn.Click += (_, _) => DismissTranslatePopover();
                buttons.Children.Add(noBtn);
            }
            TranslatePopoverContent.Children.Add(buttons);

            // Same gate as Settings > Languages and translation: unchecking
            // stops the automatic prompt on future pages (manual
            // translation from the toolbar stays available).
            if (!tab.Translated && !tab.TranslationBusy && !tab.TranslationFailed)
            {
                // Bare checkbox + separate label in a two-column grid (the
                // settings-row pattern): the text sits beside the box on
                // the same line and wraps inside its column, instead of
                // stacking under the box.
                var promptCheck = new CheckBox
                {
                    IsChecked = _store.Data.Settings.ShowTranslatePromptAutomatically,
                    MinWidth = 0,
                    Padding = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(promptCheck, "ShowTranslatePromptAutomatically");
                ToolTipService.SetToolTip(promptCheck,
                    Localizer.T("Show the translation prompt automatically when a page in another language opens"));
                promptCheck.Checked += (_, _) =>
                {
                    _store.Data.Settings.ShowTranslatePromptAutomatically = true;
                    _store.Save();
                };
                promptCheck.Unchecked += (_, _) =>
                {
                    _store.Data.Settings.ShowTranslatePromptAutomatically = false;
                    _store.Save();
                };
                var promptLabel = UiFactory.Text(
                    Localizer.T("Show this prompt automatically on new pages"), 12, Pal.Ink);
                promptLabel.TextWrapping = TextWrapping.Wrap;
                promptLabel.VerticalAlignment = VerticalAlignment.Center;
                var promptRow = new Grid { ColumnSpacing = 8 };
                promptRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                promptRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(promptCheck, 0);
                promptRow.Children.Add(promptCheck);
                Grid.SetColumn(promptLabel, 1);
                promptRow.Children.Add(promptLabel);
                TranslatePopoverContent.Children.Add(promptRow);
            }

            TranslatePopoverContent.Children.Add(UiFactory.Text(Localizer.T("Powered by Google Translate"), 11, Pal.Faint));
        }

        // Instant display language switch (Arabic / English).
        TranslatePopoverContent.Children.Add(new Border
        {
            Height = 1,
            Background = Pal.LineSoft,
        });
        var displaySection = new StackPanel { Spacing = 6 };
        displaySection.Children.Add(UiFactory.Text(Localizer.T("Display language"), 12, Pal.Muted, UiWeight.Medium));
        var displayRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (code, label) in new[] { (Localizer.Arabic, "العربية"), (Localizer.English, Localizer.T("English")) })
        {
            bool active = string.Equals(_store.Data.Settings.Language, code, StringComparison.OrdinalIgnoreCase);
            var langBtn = UiFactory.PillButton(Pal, label, active, 32);
            var chosen = code;
            langBtn.Click += (_, _) => SwitchAppLanguage(chosen);
            displayRow.Children.Add(langBtn);
        }
        displaySection.Children.Add(displayRow);
        TranslatePopoverContent.Children.Add(displaySection);
    }

    private void SwitchAppLanguage(string code)
    {
        if (string.Equals(_store.Data.Settings.Language, code, StringComparison.OrdinalIgnoreCase)) return;
        _store.Data.Settings.Language = code;
        _store.Save();
        CloseTranslatePopover();
        ApplyLanguage();
    }

    private void RefreshBanners()
    {
        BannersHost.Children.Clear();
        var tab = ActiveTab;
        var account = ActiveAccount;
        if (tab is null || account is null) return;

        if (_wrongWarning is not null && _wrongWarning.TabId == tab.Id)
        {
            var warn = _wrongWarning;
            var label = Localizer.T(ServiceCatalog.Meta(warn.Service).Label);
            var text = UiFactory.Text($"This looks like {label} for {warn.ExpectedName} — you are browsing as {account.Name}.", 13, Pal.WarnText);
            text.TextTrimming = TextTrimming.CharacterEllipsis;
            var switchBtn = UiFactory.PillButton(Pal, "Switch account", false, 28);
            switchBtn.Background = Pal.Brush(Pal.Dark ? "#8A6D1F" : "#7A5B00");
            switchBtn.BorderBrush = switchBtn.Background;
            switchBtn.Foreground = Pal.White;
            switchBtn.Click += (_, _) => { _wrongWarning = null; EnterAccount(warn.ExpectedAccountId); };
            var dismissBtn = UiFactory.PillButton(Pal, "Dismiss", false, 28);
            dismissBtn.Background = Pal.Transparent;
            dismissBtn.BorderBrush = Pal.Transparent;
            dismissBtn.Click += (_, _) =>
            {
                _dismissedWrong.Add($"{warn.TabId}|{warn.Service}|{warn.Host}");
                _wrongWarning = null;
                RefreshBanners();
            };
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(text, 0); Grid.SetColumn(switchBtn, 1); Grid.SetColumn(dismissBtn, 2);
            text.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(text); grid.Children.Add(switchBtn); grid.Children.Add(dismissBtn);
            BannersHost.Children.Add(new Border
            {
                Background = Pal.WarnBg,
                BorderBrush = Pal.WarnLine,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 6, 12, 6),
                Child = grid,
            });
        }

        // Page translation lives in the Chrome-style popover
        // (OpenTranslatePopover), never in a full-width bar here.

        Localizer.Apply(BannersHost);
    }

}
