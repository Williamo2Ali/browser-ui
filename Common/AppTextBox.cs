using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BrowserUI.Common;


public sealed class AppTextBox : TextBox
{
    private static readonly Brush FocusBorderBrush = new SolidColorBrush(Color.FromArgb(255, 36, 90, 145));
    private static readonly Brush TransparentBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

    // Brush properties the caller set explicitly (XAML or code, e.g. the
    // omnibox's Background="Transparent" over its pill border). Theme
    // re-resolution must never overwrite those — doing so painted the
    // omnibox field white in the dark theme. Sets made by
    // ApplyThemeBrushes itself are guarded so they don't count.
    private readonly HashSet<DependencyProperty> _explicitBrushes = new();
    private bool _applyingThemeBrushes;

    public AppTextBox()
    {
        CornerRadius = new CornerRadius(10);
        MinHeight = 36;
        Padding = new Thickness(10, 6, 10, 6);
        BorderThickness = new Thickness(1.2);
        // Resolve the theme brushes from the current theme dictionary
        // instead of the Application.Resources indexer (which resolves
        // theme-dictionary keys to the dark values even in the light
        // theme — the field turned black). Windows App SDK 1.7 has no
        // SetResourceReference/SetThemeResourceBinding, so pick Light/Dark
        // by Application.RequestedTheme and re-resolve on entering the
        // tree / theme change.
        ApplyThemeBrushes();

        SyncChromeResources();
        // Re-resolve + re-sync once in the tree (the app theme is settled
        // by then) and whenever the actual theme flips.
        Loaded += (_, _) => { ApplyThemeBrushes(); SyncChromeResources(); };
        ActualThemeChanged += (_, _) => { ApplyThemeBrushes(); SyncChromeResources(); };
        RegisterPropertyChangedCallback(BackgroundProperty, OnChromePropertyChanged);
        RegisterPropertyChangedCallback(BorderBrushProperty, OnChromePropertyChanged);
        RegisterPropertyChangedCallback(BorderThicknessProperty, OnChromePropertyChanged);
        RegisterPropertyChangedCallback(ForegroundProperty, OnChromePropertyChanged);
        RegisterPropertyChangedCallback(PlaceholderForegroundProperty, OnChromePropertyChanged);
    }

    private void ApplyThemeBrushes()
    {
        _applyingThemeBrushes = true;
        try
        {
            if (!_explicitBrushes.Contains(BackgroundProperty))
                Background = ThemeBrush("MailFieldBackgroundBrush", "#FFFFFF", ActualTheme);
            if (!_explicitBrushes.Contains(BorderBrushProperty))
                BorderBrush = ThemeBrush("MailFieldBorderBrush", "#A9BACD", ActualTheme);
            if (!_explicitBrushes.Contains(ForegroundProperty))
                Foreground = ThemeBrush("MailForegroundBrush", "#1E242D", ActualTheme);
            if (!_explicitBrushes.Contains(PlaceholderForegroundProperty))
                PlaceholderForeground = ThemeBrush("MailMutedForegroundBrush", "#5A6577", ActualTheme);
        }
        finally { _applyingThemeBrushes = false; }
    }

    // Brush from the Light/Dark theme dictionary for the given theme
    // (the element's ActualTheme when known, else the app's requested
    // theme). The Mail* brushes live in the ThemeDictionaries of a
    // dictionary merged into Application.Resources in App.xaml — not in
    // Application.Resources' own ThemeDictionaries (those hold the
    // Chrome* keys) — so the lookup walks merged dictionaries too;
    // checking only the top level always missed and fell back to the
    // light hex (white field in the dark theme).
    internal static Brush ThemeBrush(string key, string fallbackHex, ElementTheme actualTheme = ElementTheme.Default)
    {
        try
        {
            var app = Application.Current;
            if (app != null)
            {
                var dark = actualTheme == ElementTheme.Dark
                    || (actualTheme == ElementTheme.Default && app.RequestedTheme == ApplicationTheme.Dark);
                if (TryThemeBrush(app.Resources, dark ? "Dark" : "Light", key, out var brush))
                    return brush;
            }
        }
        catch { }
        return new SolidColorBrush(ShellColors.ParseColor(fallbackHex));
    }

    private static bool TryThemeBrush(ResourceDictionary source, string themeKey, string key, out Brush brush)
    {
        brush = null!;
        if (source.ThemeDictionaries.TryGetValue(themeKey, out var themed)
            && themed is ResourceDictionary themeDict
            && themeDict.TryGetValue(key, out var value)
            && value is Brush found)
        {
            brush = found;
            return true;
        }
        foreach (var merged in source.MergedDictionaries)
        {
            if (merged is ResourceDictionary mergedDict && TryThemeBrush(mergedDict, themeKey, key, out brush))
                return true;
        }
        return false;
    }

    private void OnChromePropertyChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (!_applyingThemeBrushes)
            _explicitBrushes.Add(dp);
        SyncChromeResources();
    }

    private void SyncChromeResources()
    {
        var background = Background ?? TransparentBrush;
        var borderBrush = BorderBrush ?? TransparentBrush;
        var foreground = Foreground ?? TransparentBrush;
        var placeholder = PlaceholderForeground ?? foreground;

        Resources["TextControlBackground"] = background;
        Resources["TextControlBackgroundPointerOver"] = background;
        Resources["TextControlBackgroundFocused"] = background;
        Resources["TextControlBackgroundDisabled"] = background;

        Resources["TextControlBorderBrush"] = borderBrush;
        Resources["TextControlBorderBrushPointerOver"] = borderBrush;
        Resources["TextControlBorderBrushFocused"] = FocusBorderBrush;
        Resources["TextControlBorderBrushDisabled"] = borderBrush;
        Resources["TextControlBorderThemeThickness"] = BorderThickness;
        Resources["TextControlBorderThemeThicknessFocused"] = BorderThickness;

        Resources["TextControlForeground"] = foreground;
        Resources["TextControlForegroundPointerOver"] = foreground;
        Resources["TextControlForegroundFocused"] = foreground;

        Resources["TextControlPlaceholderForeground"] = placeholder;
        Resources["TextControlPlaceholderForegroundPointerOver"] = placeholder;
        Resources["TextControlPlaceholderForegroundFocused"] = placeholder;
    }
}
