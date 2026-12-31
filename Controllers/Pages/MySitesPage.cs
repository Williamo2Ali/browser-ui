using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// My sites page (app://mysites), opened from the "My sites" sidebar
// button. The list is fixed in code (the owner's own sites and local
// dev addresses); clicking a card opens it in a tab of the current
// account, like a bookmark row.
public sealed partial class MainWindow
{
    private static readonly (string Label, string Url)[] MySites =
    {
        ("ilawyer.site", "https://www.ilawyer.site"),
        ("fusion-mining.site", "https://fusion-mining.site"),
        ("williamalai.site", "https://www.williamalai.site"),
        ("192.168.8.1", "http://192.168.8.1/html/home.html"),
        ("localhost:3000", "http://localhost:3000"),
        ("localhost:3001", "http://localhost:3001"),
        ("localhost:8080", "http://localhost:8080"),
        ("localhost:5173", "http://localhost:5173"),
        ("localhost:5174", "http://localhost:5174"),
        ("localhost:5175", "http://localhost:5175"),
    };

    private FrameworkElement BuildMySitesPage(Account account)
    {
        var root = new StackPanel { Spacing = 0 };

        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text("My sites", 24, Pal.Ink, UiWeight.SemiBold));
        var chipsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        chipsHost.Children.Add(BmChip(Localizer.F("{0} sites", MySites.Length)));
        titles.Children.Add(chipsHost);
        header.Children.Add(titles);
        root.Children.Add(header);
        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 20, 0, 0) });

        FrameworkElement MySiteCard(string label, string url)
        {
            var capturedUrl = url;
            string host = ServiceCatalog.HostOf(url);
            bool isLocal = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || System.Net.IPAddress.TryParse(host, out _);

            FrameworkElement tile;
            if (isLocal)
            {
                tile = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(10),
                    Background = Pal.Hover,
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = UiFactory.Icon(Glyphs.Globe, 20, Pal.Accent),
                };
            }
            else
            {
                string initial = "?";
                foreach (var ch in label)
                    if (char.IsLetterOrDigit(ch)) { initial = char.ToUpperInvariant(ch).ToString(); break; }
                var tileHost = new Grid();
                var initialText = new TextBlock
                {
                    Text = initial,
                    FontSize = 16,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Pal.Accent,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                tileHost.Children.Add(initialText);
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
                {
                    var favicon = new BitmapImage
                    {
                        UriSource = new Uri(
                            $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(uri.Host)}&sz=64"),
                        DecodePixelWidth = 40,
                    };
                    var faviconImage = new Image
                    {
                        Source = favicon,
                        Width = 20,
                        Height = 20,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0,
                        IsHitTestVisible = false,
                    };
                    favicon.ImageOpened += (_, _) =>
                    {
                        initialText.Visibility = Visibility.Collapsed;
                        faviconImage.Opacity = 1;
                    };
                    favicon.ImageFailed += (_, _) => faviconImage.Visibility = Visibility.Collapsed;
                    tileHost.Children.Add(faviconImage);
                }
                tile = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(10),
                    Background = Pal.Hover,
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = tileHost,
                };
            }

            var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(UiFactory.Text(label, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
            texts.Children.Add(UiFactory.Text(url, 11, Pal.Muted, trim: true));

            var openIcon = UiFactory.Icon(Glyphs.Open, 14, Pal.Muted);
            openIcon.VerticalAlignment = VerticalAlignment.Center;

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(tile);
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            Grid.SetColumn(openIcon, 2);
            row.Children.Add(openIcon);

            var surface = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Background = Pal.Surface,
                Padding = new Thickness(12, 10, 12, 10),
                Child = row,
            };
            AutomationProperties.SetName(surface, label);
            ToolTipService.SetToolTip(surface, url);
            surface.PointerEntered += (_, _) => surface.Background = Pal.Hover;
            surface.PointerExited += (_, _) => surface.Background = Pal.Surface;
            surface.PointerPressed += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource)) return;
                if (!e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
                NavigateFromAddressInput(capturedUrl);
            };
            return surface;
        }

        // Cards in chunked equal-Star rows (CardColumns: three across on
        // wide 15.6" windows, two on narrow 13" ones), like the catalog
        // management pages.
        var listHost = new StackPanel { Spacing = 12, Margin = new Thickness(0, 16, 0, 0) };
        int cols = CardColumns();
        for (int i = 0; i < MySites.Length; i += cols)
        {
            var row = new Grid { ColumnSpacing = 12 };
            for (int c = 0; c < cols; c++)
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int c = 0; c < cols && i + c < MySites.Length; c++)
            {
                var card = MySiteCard(MySites[i + c].Label, MySites[i + c].Url);
                Grid.SetColumn(card, c);
                row.Children.Add(card);
            }
            listHost.Children.Add(row);
        }
        root.Children.Add(listHost);

        Localizer.Apply(root);
        return PageShell(PageScroll(root, 1360, new Thickness(32, 24, 32, 24)));
    }
}
