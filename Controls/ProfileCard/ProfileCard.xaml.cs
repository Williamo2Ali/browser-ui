using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Material.Icons;
using Windows.UI;

namespace BrowserUI.Controls;

// Compact vertical (portrait) profile card, adapted from plan/Profile_Card
// to the account model: avatar (profile picture, else the default picture,
// else AvatarText initials/emoji) tinted with the account color, centered
// on top; name + provider badge (current account: bright-blue glowing
// border), email and meta line centered below it, and the two equal
// Cancel-style icon-only action buttons (Edit/Delete) stretched across
// the bottom (no Open button: clicking the card enters the workspace).
// Glyphs are MaterialIconKind (the app's icon set), not Segoe MDL2 codes.
public sealed partial class ProfileCard : UserControl
{
    public ProfileCard()
    {
        DefaultAvatarImage = new BitmapImage(new Uri("ms-appx:///Assets/ProfileCard/default-avatar.png"));
        InitializeComponent();
    }

    // Bundled placeholder shown when the account has no profile picture
    // and no emoji/initials fallback text.
    public ImageSource DefaultAvatarImage { get; }

    public event RoutedEventHandler? PrimaryActionClick;
    public event RoutedEventHandler? SecondaryActionClick;
    public event RoutedEventHandler? TertiaryActionClick;

    // The card surface, exposed so callers can repaint it on hover.
    public Border Shell => CardRoot;

    public ImageSource? AvatarSource
    {
        get => (ImageSource?)GetValue(AvatarSourceProperty);
        set => SetValue(AvatarSourceProperty, value);
    }
    public static readonly DependencyProperty AvatarSourceProperty =
        DependencyProperty.Register(nameof(AvatarSource), typeof(ImageSource), typeof(ProfileCard),
            new PropertyMetadata(null, OnAvatarSourceChanged));

    // Fallback label drawn under the picture (initials or emoji).
    public string AvatarText
    {
        get => (string)GetValue(AvatarTextProperty);
        set => SetValue(AvatarTextProperty, value);
    }
    public static readonly DependencyProperty AvatarTextProperty =
        DependencyProperty.Register(nameof(AvatarText), typeof(string), typeof(ProfileCard),
            new PropertyMetadata(string.Empty, OnAvatarSourceChanged));

    public Visibility HasAvatarImage => AvatarSource is null ? Visibility.Collapsed : Visibility.Visible;

    // No profile picture and no initials/emoji: show the default picture.
    public Visibility HasDefaultAvatar =>
        AvatarSource is null && string.IsNullOrWhiteSpace(AvatarText) ? Visibility.Visible : Visibility.Collapsed;

    private static void OnAvatarSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ProfileCard card)
        {
            card.Bindings.Update();
            card.ApplyAvatarBackground();
        }
    }

    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 255, 255, 255));
    private SolidColorBrush? _accentBrush;

    // With a chosen picture there is no background at all behind it
    // (and no initials showing through it): the picture fills the
    // whole preview. The accent color is only for the fallback
    // initials/emoji avatar.
    private void ApplyAvatarBackground()
    {
        AvatarTextBlock.Visibility = AvatarSource is null ? Visibility.Visible : Visibility.Collapsed;
        if (AvatarSource is not null)
            AvatarFrame.Background = TransparentBrush;
        else if (_accentBrush is not null)
            AvatarFrame.Background = _accentBrush;
    }

    public string FirstName
    {
        get => (string)GetValue(FirstNameProperty);
        set => SetValue(FirstNameProperty, value);
    }
    public static readonly DependencyProperty FirstNameProperty =
        DependencyProperty.Register(nameof(FirstName), typeof(string), typeof(ProfileCard), new PropertyMetadata(string.Empty));

    // Remainder of the name after the first word; include the leading
    // space (rendered light next to the bold first word).
    public string LastName
    {
        get => (string)GetValue(LastNameProperty);
        set => SetValue(LastNameProperty, value);
    }
    public static readonly DependencyProperty LastNameProperty =
        DependencyProperty.Register(nameof(LastName), typeof(string), typeof(ProfileCard), new PropertyMetadata(string.Empty));

    public string Email
    {
        get => (string)GetValue(EmailProperty);
        set => SetValue(EmailProperty, value);
    }
    public static readonly DependencyProperty EmailProperty =
        DependencyProperty.Register(nameof(Email), typeof(string), typeof(ProfileCard), new PropertyMetadata(string.Empty));

    public string SecondaryMeta
    {
        get => (string)GetValue(SecondaryMetaProperty);
        set => SetValue(SecondaryMetaProperty, value);
    }
    public static readonly DependencyProperty SecondaryMetaProperty =
        DependencyProperty.Register(nameof(SecondaryMeta), typeof(string), typeof(ProfileCard), new PropertyMetadata(string.Empty));

    public string ProviderText
    {
        get => (string)GetValue(ProviderTextProperty);
        set => SetValue(ProviderTextProperty, value);
    }
    public static readonly DependencyProperty ProviderTextProperty =
        DependencyProperty.Register(nameof(ProviderText), typeof(string), typeof(ProfileCard),
            new PropertyMetadata(string.Empty, OnProviderChanged));

    // Official provider logos (Assets/ProviderIcons), matched from the free
    // Provider text; known providers show the logo instead of the name pill.
    private static readonly BitmapImage GoogleProviderLogo =
        new(new Uri("ms-appx:///Assets/ProviderIcons/google.png"));
    private static readonly BitmapImage MicrosoftProviderLogo =
        new(new Uri("ms-appx:///Assets/ProviderIcons/microsoft.png"));
    private static readonly BitmapImage GitHubProviderLogo =
        new(new Uri("ms-appx:///Assets/ProviderIcons/github.png"));

    public ImageSource? ProviderLogo
    {
        get
        {
            var p = ProviderText.Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "");
            if (p.Contains("google") || p.Contains("gmail")) return GoogleProviderLogo;
            if (p.Contains("microsoft") || p.Contains("outlook") || p.Contains("hotmail")) return MicrosoftProviderLogo;
            if (p.Contains("github")) return GitHubProviderLogo;
            return null;
        }
    }

    public Visibility ProviderLogoVisibility =>
        ProviderLogo is null ? Visibility.Collapsed : Visibility.Visible;

    // Text pill only for providers without a bundled official logo.
    public Visibility ProviderVisibility =>
        string.IsNullOrWhiteSpace(ProviderText) || ProviderLogo is not null
            ? Visibility.Collapsed
            : Visibility.Visible;

    private static void OnProviderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ProfileCard card) card.Bindings.Update();
    }

    public bool IsCurrent
    {
        get => (bool)GetValue(IsCurrentProperty);
        set => SetValue(IsCurrentProperty, value);
    }
    public static readonly DependencyProperty IsCurrentProperty =
        DependencyProperty.Register(nameof(IsCurrent), typeof(bool), typeof(ProfileCard),
            new PropertyMetadata(false, OnProviderChanged));

    // Glow layers behind the card, shown only for the current account.
    public Visibility CurrentGlowVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;

    // Card border: always 1px like every other card; the current account
    // only differs by its bright-blue color (plus the soft glow layers
    // behind it). Brushes are theme resources resolved once; cards are
    // rebuilt when the theme changes.
    private Brush? _defaultBorderBrush;
    private Brush? _currentBorderBrush;

    public Brush? ShellBorderBrush => IsCurrent ? CurrentBorderBrush : DefaultBorderBrush;

    private Brush DefaultBorderBrush =>
        _defaultBorderBrush ??= ResolveThemeBrush("MailBorderBrush", Color.FromArgb(255, 0x46, 0x53, 0x6B));
    private Brush CurrentBorderBrush =>
        _currentBorderBrush ??= ResolveThemeBrush("MailProviderBlueBrush", Color.FromArgb(255, 0x2C, 0x8A, 0xEC));

    private Brush ResolveThemeBrush(string key, Color fallback) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(fallback);

    public string PrimaryActionText
    {
        get => (string)GetValue(PrimaryActionTextProperty);
        set => SetValue(PrimaryActionTextProperty, value);
    }
    public static readonly DependencyProperty PrimaryActionTextProperty =
        DependencyProperty.Register(nameof(PrimaryActionText), typeof(string), typeof(ProfileCard), new PropertyMetadata("Message"));

    public MaterialIconKind PrimaryActionGlyph
    {
        get => (MaterialIconKind)GetValue(PrimaryActionGlyphProperty);
        set => SetValue(PrimaryActionGlyphProperty, value);
    }
    public static readonly DependencyProperty PrimaryActionGlyphProperty =
        DependencyProperty.Register(nameof(PrimaryActionGlyph), typeof(MaterialIconKind), typeof(ProfileCard),
            new PropertyMetadata(MaterialIconKind.ArrowRight));

    public ICommand? PrimaryActionCommand
    {
        get => (ICommand?)GetValue(PrimaryActionCommandProperty);
        set => SetValue(PrimaryActionCommandProperty, value);
    }
    public static readonly DependencyProperty PrimaryActionCommandProperty =
        DependencyProperty.Register(nameof(PrimaryActionCommand), typeof(ICommand), typeof(ProfileCard), new PropertyMetadata(null));

    public string SecondaryActionText
    {
        get => (string)GetValue(SecondaryActionTextProperty);
        set => SetValue(SecondaryActionTextProperty, value);
    }
    public static readonly DependencyProperty SecondaryActionTextProperty =
        DependencyProperty.Register(nameof(SecondaryActionText), typeof(string), typeof(ProfileCard), new PropertyMetadata("Follow"));

    public MaterialIconKind SecondaryActionGlyph
    {
        get => (MaterialIconKind)GetValue(SecondaryActionGlyphProperty);
        set => SetValue(SecondaryActionGlyphProperty, value);
    }
    public static readonly DependencyProperty SecondaryActionGlyphProperty =
        DependencyProperty.Register(nameof(SecondaryActionGlyph), typeof(MaterialIconKind), typeof(ProfileCard),
            new PropertyMetadata(MaterialIconKind.Pencil));

    public ICommand? SecondaryActionCommand
    {
        get => (ICommand?)GetValue(SecondaryActionCommandProperty);
        set => SetValue(SecondaryActionCommandProperty, value);
    }
    public static readonly DependencyProperty SecondaryActionCommandProperty =
        DependencyProperty.Register(nameof(SecondaryActionCommand), typeof(ICommand), typeof(ProfileCard), new PropertyMetadata(null));

    // Icon-only tertiary action (Delete in the accounts page).
    public string TertiaryActionText
    {
        get => (string)GetValue(TertiaryActionTextProperty);
        set => SetValue(TertiaryActionTextProperty, value);
    }
    public static readonly DependencyProperty TertiaryActionTextProperty =
        DependencyProperty.Register(nameof(TertiaryActionText), typeof(string), typeof(ProfileCard), new PropertyMetadata("Delete"));

    public MaterialIconKind TertiaryActionGlyph
    {
        get => (MaterialIconKind)GetValue(TertiaryActionGlyphProperty);
        set => SetValue(TertiaryActionGlyphProperty, value);
    }
    public static readonly DependencyProperty TertiaryActionGlyphProperty =
        DependencyProperty.Register(nameof(TertiaryActionGlyph), typeof(MaterialIconKind), typeof(ProfileCard),
            new PropertyMetadata(MaterialIconKind.Delete));

    public ICommand? TertiaryActionCommand
    {
        get => (ICommand?)GetValue(TertiaryActionCommandProperty);
        set => SetValue(TertiaryActionCommandProperty, value);
    }
    public static readonly DependencyProperty TertiaryActionCommandProperty =
        DependencyProperty.Register(nameof(TertiaryActionCommand), typeof(ICommand), typeof(ProfileCard), new PropertyMetadata(null));

    /// <summary>
    /// هوية الحساب اللونية: تُلوّن الأفاتار وشارة المزود (بنص أبيض فوقها).
    /// </summary>
    public Color? AccountAccentColor
    {
        get => (Color?)GetValue(AccountAccentColorProperty);
        set => SetValue(AccountAccentColorProperty, value);
    }
    public static readonly DependencyProperty AccountAccentColorProperty =
        DependencyProperty.Register(nameof(AccountAccentColor), typeof(Color?), typeof(ProfileCard),
            new PropertyMetadata(null, OnAccountAccentColorChanged));

    private static void OnAccountAccentColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ProfileCard card && e.NewValue is Color color)
        {
            var brush = new SolidColorBrush(color);
            card._accentBrush = brush;
            card.ProviderBadge.Background = brush;
            card.ApplyAvatarBackground();
        }
    }

    private void OnPrimaryActionClick(object sender, RoutedEventArgs e) => PrimaryActionClick?.Invoke(this, e);
    private void OnSecondaryActionClick(object sender, RoutedEventArgs e) => SecondaryActionClick?.Invoke(this, e);
    private void OnTertiaryActionClick(object sender, RoutedEventArgs e) => TertiaryActionClick?.Invoke(this, e);
}
