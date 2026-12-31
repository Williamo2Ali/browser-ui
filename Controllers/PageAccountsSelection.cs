using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using BrowserUI.Common;
using BrowserUI.Controls;
using BrowserUI.Models;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // Fixed portrait card width (DIP): narrower than tall (height set by
    // ProfileCard / the add-account card below), still wide enough for the
    // centered avatar + name/provider line + the two stretched equal icon
    // buttons (Edit/Delete; no Open button — clicking the card opens it).
    private const double AccountCardWidth = 220;

    // Column tiers by how many fixed-width cards fit the page width
    // (window width minus page padding and scrollbar reserve), capped
    // at 4; below two cards a single centered column. Fits the target
    // 13" / 15.6" screens at their usual scaling (4 across even at
    // 1280 DIP logical width).
    private static int AccountsColumnCount(double windowWidth)
    {
        var avail = windowWidth - 78;
        if (avail >= 4 * AccountCardWidth + 48) return 4;
        if (avail >= 3 * AccountCardWidth + 32) return 3;
        if (avail >= 2 * AccountCardWidth + 16) return 2;
        return 1;
    }

    private void RefreshAccountsSelection()
    {
        _accountAvatarStreams.Clear();
        AccountsSelectionScreen.Children.Clear();
        var root = new StackPanel { Padding = new Thickness(32, 32, 32, 40), Spacing = 0 };

        var header = new Grid { ColumnSpacing = 24 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel { Spacing = 6 };
        titles.Children.Add(UiFactory.Text("Accounts", 30, Pal.Ink, UiWeight.SemiBold));
        titles.Children.Add(UiFactory.Text("Pick an account to open its workspace, or add a new one.", 13, Pal.Muted));
        Grid.SetColumn(titles, 0);
        header.Children.Add(titles);

        var search = new AppSearchBox
        {
            Width = 320,
            Height = 40,
            Text = _accountsQuery,
            PlaceholderText = "Search accounts",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(search, "Search accounts");
        ToolTipService.SetToolTip(search, "Search accounts");
        Grid.SetColumn(search, 1);
        header.Children.Add(search);
        search.SearchRequested += query =>
        {
            _accountsQuery = query;
            RefreshAccountsSelection();
        };
        root.Children.Add(header);

        var query = _accountsQuery.Trim().ToLowerInvariant();
        var filtered = _store.Data.Accounts.Where(a =>
            query.Length == 0 || $"{a.Name} {a.Email} {a.Provider}".ToLowerInvariant().Contains(query)).ToList();

        // Fixed-width cards (AccountCardWidth) in fixed columns, the
        // whole grid centered on the page: 4 across on wide screens, 2-3
        // on medium, 1 on small (AccountsColumnCount). Card size never
        // changes with the window; crossing a column threshold on resize
        // rebuilds the grid. The add-account card participates in the
        // same grid.
        var columns = AccountsColumnCount(AccountsSelectionScreen.ActualWidth);
        _accountsColumns = columns;
        if (!_accountsResizeHooked)
        {
            _accountsResizeHooked = true;
            AccountsSelectionScreen.SizeChanged += (_, _) =>
            {
                if (_screen != "accounts") return;
                var next = AccountsColumnCount(AccountsSelectionScreen.ActualWidth);
                if (next != _accountsColumns) RefreshAccountsSelection();
            };
        }

        var list = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            ColumnSpacing = 16,
            RowSpacing = 16,
            Margin = new Thickness(0, 28, 0, 0),
        };
        for (var c = 0; c < columns; c++)
            list.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AccountCardWidth) });
        var cardCount = filtered.Count + 1;
        for (var row = 0; row < (cardCount + columns - 1) / columns; row++)
            list.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var index = 0; index < filtered.Count; index++)
        {
            var card = AccountCardSelection(filtered[index]);
            Grid.SetRow(card, index / columns);
            Grid.SetColumn(card, index % columns);
            list.Children.Add(card);
            AnimateCardEntrance(card, index);
        }

        var addContent = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var plusIcon = UiFactory.Icon(Glyphs.Add, 24, Pal.Accent);
        plusIcon.HorizontalAlignment = HorizontalAlignment.Center;
        plusIcon.VerticalAlignment = VerticalAlignment.Center;
        var plusBadge = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            Background = Pal.Hover,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = plusIcon,
        };
        addContent.Children.Add(plusBadge);
        addContent.Children.Add(UiFactory.Text("Add account", 16, Pal.Ink, UiWeight.SemiBold));
        addContent.Children.Add(UiFactory.Text("Create a new account workspace", 12, Pal.Muted));
        UiFactory.DisableHitTest(addContent);

        var addBtn = new Button
        {
            MinHeight = 300,
            Width = AccountCardWidth,
            MinWidth = 200,
            MaxWidth = AccountCardWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(12),
            BorderBrush = Pal.Brush(Pal.Dark ? "#55565F" : "#BFC1CC"),
            BorderThickness = new Thickness(1.2),
            Background = Pal.Transparent,
            Content = addContent,
        };
        addBtn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
        addBtn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
        addBtn.Click += (_, _) => OpenAddAccount();
        AutomationProperties.SetName(addBtn, "Add account");
        ToolTipService.SetToolTip(addBtn, "Add account");
        Grid.SetRow(addBtn, filtered.Count / columns);
        Grid.SetColumn(addBtn, filtered.Count % columns);
        list.Children.Add(addBtn);
        AttachAddCardMotion(addBtn, plusBadge);
        AnimateCardEntrance(addBtn, filtered.Count);
        root.Children.Add(list);

        var emptyText = UiFactory.Text(Localizer.F("No account matches \u201C{0}\u201D. Clear the search or add a new account.", _accountsQuery), 13, Pal.Muted);
        emptyText.Margin = new Thickness(0, 20, 0, 0);
        emptyText.Visibility = filtered.Count == 0 && query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        root.Children.Add(emptyText);

        AccountsSelectionScreen.Children.Add(new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        Localizer.Apply(AccountsSelectionScreen);
    }

    // Compact portrait profile card (Controls/ProfileCard): avatar tinted
    // with the account color centered on top, name + provider/current
    // badges, email and meta centered below it, Edit/Delete actions
    // stretched across the bottom. Clicking the card itself enters the
    // workspace.
    private ProfileCard AccountCardSelection(Account account)
    {
        var appCount = _store.Data.Apps.Count(a => a.AccountId == account.Id && a.ShowInApps);
        var liveTabCount = _tabs.Count(t => t.AccountId == account.Id && !t.IsInternal);
        var savedTabCount = _store.Data.SessionTabs.Count(r => r.AccountId == account.Id && r.Kind != "internal");
        var isActive = account.Id == _store.Data.ActiveAccountId;

        var metaParts = new List<string>
        {
            Localizer.F(appCount == 1 ? "{0} app" : "{0} apps", appCount),
        };
        if (liveTabCount > 0)
            metaParts.Add(Localizer.F(liveTabCount == 1 ? "{0} open tab" : "{0} open tabs", liveTabCount));
        else if (savedTabCount > 0)
            metaParts.Add(Localizer.F(savedTabCount == 1 ? "{0} saved tab" : "{0} saved tabs", savedTabCount));
        if (_store.IsAccountLocked(account.Id)) metaParts.Add(Localizer.T("Locked"));
        if (!string.IsNullOrEmpty(account.LastOpened)) metaParts.Add(Localizer.T(account.LastOpened));

        // First word bold, the rest light (the source card's two-weight name).
        var firstSpace = account.Name.IndexOf(' ');
        var firstName = firstSpace > 0 ? account.Name[..firstSpace] : account.Name;
        var lastName = firstSpace > 0 ? account.Name[firstSpace..] : string.Empty;

        var avatarImage = AccountAvatarImage(account);
        // Emoji wins, then initials under a real picture; with neither, the
        // card shows its bundled default picture.
        var avatarText = !string.IsNullOrWhiteSpace(account.Emoji) ? account.Emoji
            : avatarImage is not null ? UiFactory.Initials(account.Name)
            : string.Empty;

        var card = new ProfileCard
        {
            Width = AccountCardWidth,
            MinWidth = 200,
            MinHeight = 300,
            MaxWidth = AccountCardWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            FirstName = firstName,
            LastName = lastName,
            ProviderText = account.Provider,
            IsCurrent = isActive,
            Email = account.Email,
            SecondaryMeta = string.Join(" · ", metaParts),
            AvatarText = avatarText,
            AvatarSource = avatarImage,
            AccountAccentColor = Pal.Parse(account.Color),
            SecondaryActionText = "Edit",
            SecondaryActionGlyph = Glyphs.Edit,
            TertiaryActionText = "Delete",
            TertiaryActionGlyph = Glyphs.Delete,
        };
        card.SecondaryActionClick += (_, _) => OpenEditAccount(account.Id);
        card.TertiaryActionClick += (_, _) => _ = ConfirmDeleteAccountAsync(account);
        AttachAccountCardMotion(card);
        card.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            EnterAccount(account.Id);
        };
        ToolTipService.SetToolTip(card, $"{account.Name} · {account.Email}");
        return card;
    }

    // Decoded avatar streams, kept alive while their cards are on screen
    // (BitmapImage decodes asynchronously and blanks out if the source
    // stream is disposed); cleared on every accounts-page refresh.
    private readonly List<object> _accountAvatarStreams = new();

    // Current accounts-grid column count (1 to 4) + one-time resize hook.
    private int _accountsColumns = 2;
    private bool _accountsResizeHooked;

    // Profile picture from the stored Base64 bytes, or null to fall back to
    // the initials/emoji text under it (same decode as UiFactory.Avatar).
    private ImageSource? AccountAvatarImage(Account account)
    {
        if (string.IsNullOrWhiteSpace(account.ProfileImageBase64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(account.ProfileImageBase64);
            var bmp = new BitmapImage();
            var ms = new MemoryStream(bytes);
            var ras = ms.AsRandomAccessStream();
            _accountAvatarStreams.Add(ras);
            bmp.SetSource(ras);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private void AttachAccountCardMotion(ProfileCard card)
    {
        card.PointerEntered += (_, _) =>
        {
            card.Shell.Background = Pal.Hover;
            AnimateElementMotion(card, -4, 1.01);
        };
        card.PointerExited += (_, _) =>
        {
            // Restore the card surface for the CURRENT theme (Pal.Surface
            // matches MailCardBrush: white in light, #2D2E33 in dark).
            // Never restore a brush captured before the card joins the
            // visual tree: that snapshot resolves to the dark dictionary,
            // so in the light theme the card turned black on mouse leave.
            card.Shell.Background = Pal.Surface;
            AnimateElementMotion(card, 0, 1);
        };
        card.PointerPressed += (_, e) =>
        {
            if (IsFromButton(e.OriginalSource)) return;
            card.Shell.Background = Pal.HoverStrong;
            AnimateElementMotion(card, -2, 0.99, 90);
        };
    }

    private static void AttachAddCardMotion(Button button, UIElement plusBadge)
    {
        button.PointerEntered += (_, _) =>
        {
            AnimateElementMotion(button, -4, 1.01);
            AnimateElementRotation(plusBadge, 90);
        };
        button.PointerExited += (_, _) =>
        {
            AnimateElementMotion(button, 0, 1);
            AnimateElementRotation(plusBadge, 0);
        };
        button.PointerPressed += (_, _) => AnimateElementMotion(button, -1, 0.99, 90);
    }

    private static void AnimateCardEntrance(FrameworkElement element, int index)
    {
        var transform = EnsureMotionTransform(element);
        var delay = Math.Min(index, 10) * 55;
        element.Opacity = 0;
        transform.TranslateY = 28;
        transform.ScaleX = 0.96;
        transform.ScaleY = 0.96;

        var storyboard = new Storyboard { FillBehavior = FillBehavior.HoldEnd };
        AddDoubleAnimation(storyboard, element, "Opacity", 0, 1, 320, delay);
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.TranslateY)", 28, 0, 380, delay);
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)", 0.96, 1, 380, delay);
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)", 0.96, 1, 380, delay);
        element.Loaded += (_, _) => storyboard.Begin();
    }

    private static void AnimateElementMotion(UIElement element, double translateY, double scale, int duration = 160)
    {
        var transform = EnsureMotionTransform(element);
        var storyboard = new Storyboard();
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.TranslateY)", transform.TranslateY, translateY, duration);
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)", transform.ScaleX, scale, duration);
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)", transform.ScaleY, scale, duration);
        storyboard.Begin();
    }

    private static void AnimateElementRotation(UIElement element, double rotation)
    {
        var transform = EnsureMotionTransform(element);
        var storyboard = new Storyboard();
        AddDoubleAnimation(storyboard, element, "(UIElement.RenderTransform).(CompositeTransform.Rotation)", transform.Rotation, rotation, 220);
        storyboard.Begin();
    }

    private static CompositeTransform EnsureMotionTransform(UIElement element)
    {
        if (element.RenderTransform is CompositeTransform existing)
            return existing;

        var transform = new CompositeTransform();
        element.RenderTransform = transform;
        element.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        return transform;
    }

    private static void AddDoubleAnimation(
        Storyboard storyboard,
        UIElement target,
        string propertyPath,
        double from,
        double to,
        int duration,
        int delay = 0)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(duration)),
            BeginTime = TimeSpan.FromMilliseconds(delay),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, propertyPath);
        storyboard.Children.Add(animation);
    }
}
