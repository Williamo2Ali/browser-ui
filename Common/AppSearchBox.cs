using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;

namespace BrowserUI.Common;

// A text box with an embedded search button. SearchRequested is raised only
// by the button; typing and pressing Enter intentionally do not start a search.
public sealed class AppSearchBox : Grid
{
    private readonly AppTextBox _textBox;
    private readonly Button _searchButton;

    public event Action<string>? SearchRequested;

    public AppSearchBox()
    {
        MinHeight = 40;

        _textBox = new AppTextBox
        {
            MinHeight = 40,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(48, 6, 48, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        // The TextBox template's own clear (X) button sits in the right
        // column, exactly under the search button overlaid at the right
        // edge below, so the two glyphs pile up. Move the delete button
        // to the left column of the same template grid; the symmetric
        // left padding above reserves its space so text never slides
        // under it.
        _textBox.Loaded += (_, _) => MoveDeleteButtonToLeft(_textBox);

        var searchIcon = new FontIcon
        {
            Glyph = "\uE721",
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = 16,
        };
        // Brush from the current theme dictionary (not the
        // Application.Resources indexer, which resolves theme keys to
        // their dark values in the light theme).
        searchIcon.Foreground = AppTextBox.ThemeBrush("MailMutedForegroundBrush", "#5A6577");

        _searchButton = new Button
        {
            Width = 36,
            Height = 32,
            Margin = new Thickness(0, 0, 5, 0),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Content = searchIcon,
        };
        _searchButton.Click += (_, _) => SearchRequested?.Invoke(Text);

        AutomationProperties.SetName(_searchButton, "Search");
        ToolTipService.SetToolTip(_searchButton, "Search");
        Children.Add(_textBox);
        Children.Add(_searchButton);
    }

    public string Text
    {
        get => _textBox.Text;
        set => _textBox.Text = value ?? string.Empty;
    }

    public string PlaceholderText
    {
        get => _textBox.PlaceholderText;
        set => _textBox.PlaceholderText = value;
    }

    public AppTextBox Input => _textBox;
    public Button SearchButton => _searchButton;

    // The template puts DeleteButton in the right-hand Auto column
    // (Grid.Column=1, shown when the text is non-empty); left-aligning
    // it inside column 0 puts the X at the box's left edge instead.
    private static void MoveDeleteButtonToLeft(DependencyObject root)
    {
        if (root is Button { Name: "DeleteButton" } deleteButton)
        {
            Grid.SetColumn(deleteButton, 0);
            deleteButton.HorizontalAlignment = HorizontalAlignment.Left;
            return;
        }
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            MoveDeleteButtonToLeft(VisualTreeHelper.GetChild(root, i));
    }
}
