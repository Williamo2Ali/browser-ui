using System;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using BrowserUI.Common;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI.Controls;

/// <summary>
/// حقل إدخال موحّد: عنوان علوي، إطار مستدير يتلوّن عند التركيز، رسالة خطأ،
/// وزر إظهار للحقول السرية. يعتمد داخلياً على TextBox/PasswordBox بلا إطار،
/// ليبقى دعم IME والعربية والحافظة وقارئ الشاشة كما هو.
/// </summary>
/// <summary>
/// Web-style input extras, combinable: Password swaps the internal input
/// to a system PasswordBox and puts an eye toggle at the trailing edge
/// (instead of the Show/Hide hyperlink); Cancel puts a clear (X) button
/// at the same fixed trailing edge, visible only while text is present;
/// Option adds
/// a trailing action icon button invoking the host-supplied handler.
/// </summary>
[Flags]
public enum WkTextBoxType
{
    Text = 0,
    Password = 1,
    Cancel = 2,
    Option = 4,
}

public partial class WkTextBox : UserControl
{
    private readonly TextBox? _text;
    private readonly PasswordBox? _secret;
    private readonly Border _frame;
    private readonly TextBlock _error;
    private readonly Brush _idle, _danger;
    private readonly Brush? _accent;
    private Button? _clearButton;
    private bool _focused;

    public event Action? TextChanged;
    public event Action? Submitted; // Enter في الحقول ذات السطر الواحد

    public WkTextBox(Brush ink, Brush muted, Brush danger, string label = "",
                     string placeholder = "", bool secret = false, bool multiline = false,
                     Brush? fieldBackground = null, Brush? line = null, Brush? accent = null,
                     WkTextBoxType type = WkTextBoxType.Text,
                     MaterialIconKind? actionGlyph = null, Action? actionClick = null,
                     string actionLabel = "")
    {
        bool isSecret = secret || (type & WkTextBoxType.Password) != 0;
        // Idle border uses the app's Line token when supplied (muted is
        // the text/placeholder tone and reads too bright as a border);
        // focus/reveal accents likewise come from the host (Pal.Accent).
        _idle = line ?? muted;
        _accent = accent;
        _danger = danger;

        Control input;
        if (isSecret)
        {
            _secret = new PasswordBox
            {
                PlaceholderText = Localizer.T(placeholder),
                PasswordRevealMode = PasswordRevealMode.Hidden
            };
            _secret.PasswordChanged += (_, _) => OnChanged();
            input = _secret;
        }
        else
        {
            _text = new TextBox
            {
                PlaceholderText = Localizer.T(placeholder),
                AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap
            };
            _text.TextChanged += (_, _) => OnChanged();
            input = _text;
        }

        StripChrome(input, ink, muted);
        // Symmetric internal padding and no forced extra height for
        // single-line fields: the field hugs its line box, so the gaps
        // above and below the text are equal (centered caret, nothing
        // clipped). VerticalContentAlignment.Center clips glyph tops in
        // the WinUI template, so it is deliberately not used here.
        input.Padding = new Thickness(8, 6, 8, 6);
        if (multiline) input.MinHeight = 72;
        AutomationProperties.SetName(input, Localizer.T(label.Length > 0 ? label : placeholder));
        input.KeyDown += (_, args) =>
        {
            // Escape clears like web inputs (handled here so a dialog
            // layer above does not also act on the same Escape).
            if (args.Key == Windows.System.VirtualKey.Escape && _clearButton is not null && Text.Length > 0)
            {
                Text = "";
                args.Handled = true;
                return;
            }
            if (!multiline && args.Key == Windows.System.VirtualKey.Enter) Submitted?.Invoke();
        };

        // Row layout: [input] [Show/Hide? | eye?] [action?] [clear?].
        // Extra buttons sit at the trailing edge — the right side in LTR
        // English, the left side in RTL Arabic (the row inherits the
        // window's FlowDirection). Columns are added only for the extras
        // actually requested, so plain fields keep their exact layout.
        var row = new Grid();
        int col = 0;
        void AddColumn(GridUnitType unit)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = unit == GridUnitType.Star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto
            });
        }
        void Place(FrameworkElement el)
        {
            Grid.SetColumn(el, col);
            row.Children.Add(el);
            col++;
        }

        AddColumn(GridUnitType.Star);
        Place(input);

        bool passwordType = (type & WkTextBoxType.Password) != 0;
        if (_secret is not null && !passwordType)
        {
            // Legacy secret fields keep the Show/Hide hyperlink.
            AddColumn(GridUnitType.Auto);
            var reveal = new HyperlinkButton { Content = Localizer.T("Show"), FontSize = 12, Foreground = accent ?? ink };
            reveal.Click += (_, _) =>
            {
                bool show = _secret.PasswordRevealMode == PasswordRevealMode.Hidden;
                _secret.PasswordRevealMode = show ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;
                reveal.Content = Localizer.T(show ? "Hide" : "Show");
            };
            Place(reveal);
        }
        else if (passwordType && _secret is not null)
        {
            AddColumn(GridUnitType.Auto);
            Button eyeBtn = null!;
            eyeBtn = WkIconButton(MaterialIconKind.EyeOutline, "Show password", accent ?? ink, () =>
            {
                bool show = _secret.PasswordRevealMode == PasswordRevealMode.Hidden;
                _secret.PasswordRevealMode = show ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;
                if (eyeBtn.Content is MaterialIcon eyeIcon)
                    eyeIcon.Kind = show ? MaterialIconKind.EyeOffOutline : MaterialIconKind.EyeOutline;
                string name = Localizer.T(show ? "Hide password" : "Show password");
                ToolTipService.SetToolTip(eyeBtn, name);
                AutomationProperties.SetName(eyeBtn, name);
            });
            Place(eyeBtn);
        }

        if ((type & WkTextBoxType.Option) != 0)
        {
            AddColumn(GridUnitType.Auto);
            Place(WkIconButton(actionGlyph ?? MaterialIconKind.DotsVertical,
                actionLabel.Length > 0 ? actionLabel : "Options", accent ?? ink,
                () => { actionClick?.Invoke(); OnActionButtonClicked(); }));
        }

        if ((type & WkTextBoxType.Cancel) != 0)
        {
            AddColumn(GridUnitType.Auto);
            _clearButton = WkIconButton(MaterialIconKind.Close, "Clear text", muted, () =>
            {
                Text = "";
                FocusInput();
            });
            _clearButton.Visibility = Visibility.Collapsed;
            Place(_clearButton);
        }

        _frame = new Border
        {
            Child = row,
            // Filled field clipped to the corners (like a web input), not
            // a bare outline: the Border background follows CornerRadius.
            Background = fieldBackground,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = _idle,
            Padding = new Thickness(4, 1, 4, 1)
        };

        _error = new TextBlock
        {
            Foreground = danger, FontSize = 12,
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed
        };

        var root = new StackPanel { Spacing = 4 };
        if (label.Length > 0)
            root.Children.Add(new TextBlock
            {
                Text = Localizer.T(label), Foreground = ink, FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            });
        root.Children.Add(_frame);
        root.Children.Add(_error);
        Content = root;

        GotFocus += (_, _) => { _focused = true; Paint(); };
        LostFocus += (_, _) => { _focused = false; Paint(); };
    }

    public string Text
    {
        get => _secret?.Password ?? _text!.Text;
        set
        {
            if (_secret is not null) _secret.Password = value;
            else _text!.Text = value;
        }
    }

    public string Error
    {
        set
        {
            _error.Text = value.Length > 0 ? Localizer.T(value) : "";
            _error.Visibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Paint();
        }
    }

    public void FocusInput() => ((Control?)_secret ?? _text!).Focus(FocusState.Programmatic);

    private void OnChanged()
    {
        if (_error.Visibility == Visibility.Visible) Error = "";
        UpdateClearVisibility();
        TextChanged?.Invoke();
    }

    // The clear (X) button only shows while there is text to clear,
    // like web search/input fields, fading in/out instead of popping.
    private void UpdateClearVisibility()
    {
        if (_clearButton is null) return;
        if (Text.Length > 0)
        {
            if (_clearButton.Visibility != Visibility.Visible)
            {
                _clearButton.Visibility = Visibility.Visible;
                FadeClear(0, 1, null);
            }
        }
        else if (_clearButton.Visibility == Visibility.Visible)
        {
            FadeClear(1, 0, () =>
            {
                if (Text.Length == 0) _clearButton.Visibility = Visibility.Collapsed;
            });
        }
    }

    private void FadeClear(double from, double to, Action? done)
    {
        if (_clearButton is null) return;
        var anim = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromMilliseconds(120) };
        var sb = new Storyboard();
        sb.Children.Add(anim);
        Storyboard.SetTarget(anim, _clearButton);
        Storyboard.SetTargetProperty(anim, "Opacity");
        if (done is not null) sb.Completed += (_, _) => done();
        sb.Begin();
    }

    /// <summary>Hook for subclasses: raised on Option button clicks,
    /// after the host-supplied actionClick (if any).</summary>
    protected virtual void OnActionButtonClicked()
    {
    }

    private Button WkIconButton(MaterialIconKind glyph, string name, Brush fg, Action onClick)
    {
        var icon = new MaterialIcon { Kind = glyph, FontSize = 16, Foreground = fg, IsHitTestVisible = false };
        var b = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 2, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Content = icon,
        };
        ToolTipService.SetToolTip(b, Localizer.T(name));
        AutomationProperties.SetName(b, Localizer.T(name));
        b.Click += (_, _) => onClick();
        return b;
    }

    private void Paint()
    {
        Brush brush = _idle;
        if (_error.Visibility == Visibility.Visible) brush = _danger;
        else if (_focused) brush = _accent ?? Application.Current.Resources["AccentFillColorDefaultBrush"] as Brush ?? _idle;
        _frame.BorderBrush = brush;
        _frame.BorderThickness = new Thickness(1);
    }

    // يلغي خلفية وإطار العنصر الأصلي في كل حالاته.
    private static void StripChrome(Control input, Brush ink, Brush muted)
    {
        var clear = new SolidColorBrush(Colors.Transparent);
        foreach (string state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            input.Resources["TextControlBackground" + state] = clear;
            input.Resources["TextControlBorderBrush" + state] = clear;
            input.Resources["TextControlForeground" + state] = ink;
            input.Resources["TextControlPlaceholderForeground" + state] = muted;
        }
        input.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        input.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        input.Background = clear;
        input.BorderThickness = new Thickness(0);
        input.Foreground = ink;
    }
}

/// <summary>
/// Ready-to-use variant of <see cref="WkTextBox"/> with web-style extras
/// selected by <paramref name="type"/> (combinable flags):
/// Password uses the system PasswordBox with an eye toggle instead of
/// Show/Hide, Cancel adds a trailing clear (X) button (at the trailing
/// edge like the eye: right in LTR, left in RTL) shown only while text is
/// present, and
/// Option adds a trailing action icon button whose
/// glyph and click handler are supplied by the host (the OptionClicked
/// event fires alongside the supplied handler, if any).
/// </summary>
public sealed class WkTextBoxOption : WkTextBox
{
    public event Action? OptionClicked;

    public WkTextBoxOption(Brush ink, Brush muted, Brush danger, string label = "",
                           string placeholder = "", bool multiline = false,
                           WkTextBoxType type = WkTextBoxType.Text,
                           MaterialIconKind? actionGlyph = null, Action? actionClick = null,
                           string actionLabel = "",
                           Brush? fieldBackground = null, Brush? line = null, Brush? accent = null)
        : base(ink, muted, danger, label, placeholder,
               secret: (type & WkTextBoxType.Password) != 0,
               multiline: multiline, fieldBackground: fieldBackground, line: line, accent: accent,
               type: type, actionGlyph: actionGlyph,
               actionClick: actionClick,
               actionLabel: actionLabel)
    {
    }

    protected override void OnActionButtonClicked() => OptionClicked?.Invoke();
}
