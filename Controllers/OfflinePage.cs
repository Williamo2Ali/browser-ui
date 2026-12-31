using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using BrowserUI.Common;
using BrowserUI.Models;
using Material.Icons;

namespace BrowserUI;

// Offline page for the Google home tab (partial MainWindow): shown instead
// of the WebView2 engine error page when google.com fails to load for a
// network reason (see NavigationCompleted in WorkspaceController). The
// hero scene is drawn in code — a cave mouth at dawn with torchlight
// inside, footprints leading out, and a faint broken signal dissolving in
// the sky — so it stays crisp at any DPI and works in both themes. If a
// generated illustration is later dropped at Assets/offline-caveman.png
// it is layered over the drawn scene automatically, no code change needed.
public sealed partial class MainWindow
{
    private FrameworkElement BuildOfflinePage(BrowserTab tab)
    {
        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(BuildOfflineScene());

        var eyebrow = UiFactory.Text("NO SIGNAL FOUND", 11, Pal.Accent, UiWeight.SemiBold);
        eyebrow.HorizontalAlignment = HorizontalAlignment.Center;
        eyebrow.TextAlignment = TextAlignment.Center;
        eyebrow.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(eyebrow);

        var title = UiFactory.Text("You're offline", 30, Pal.Ink, UiWeight.SemiBold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.TextAlignment = TextAlignment.Center;
        root.Children.Add(title);

        var body = UiFactory.Text(
            "Our caveman climbed out of his cave, torch in hand, scanning the sky for a connection — and found none. Check your internet connection, then try again. Google will be right here.",
            13, Pal.Muted);
        body.TextWrapping = TextWrapping.Wrap;
        body.TextAlignment = TextAlignment.Center;
        body.HorizontalAlignment = HorizontalAlignment.Center;
        body.MaxWidth = 470;
        root.Children.Add(body);

        var hostRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        hostRow.Children.Add(UiFactory.Icon(Glyphs.Globe, 13, Pal.Muted));
        hostRow.Children.Add(UiFactory.Text("www.google.com", 12, Pal.Muted, UiWeight.Medium));
        var hostPill = new Border
        {
            Background = Pal.Omnibox,
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = hostRow,
        };
        AutomationProperties.SetName(hostPill, "Failed site: www.google.com");
        root.Children.Add(hostPill);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        var tryAgain = OfflinePill(Glyphs.Refresh, "Try again", true, () => ReloadActiveTab());
        ToolTipService.SetToolTip(tryAgain, "Try again — reload google.com");
        actions.Children.Add(tryAgain);
        root.Children.Add(actions);

        var stillWorks = UiFactory.Text("Still works without internet", 11, Pal.Faint, UiWeight.SemiBold);
        stillWorks.HorizontalAlignment = HorizontalAlignment.Center;
        stillWorks.TextAlignment = TextAlignment.Center;
        stillWorks.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(stillWorks);

        var shortcuts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        shortcuts.Children.Add(OfflinePill(Glyphs.Bookmark, "Bookmarks", false, () => OpenInternalPage("bookmarks")));
        shortcuts.Children.Add(OfflinePill(Glyphs.History, "History", false, () => OpenInternalPage("history")));
        shortcuts.Children.Add(OfflinePill(Glyphs.Grid, "All apps", false, () => OpenInternalPage("apps")));
        shortcuts.Children.Add(OfflinePill(Glyphs.Settings, "Settings", false, () => OpenInternalPage("settings")));
        root.Children.Add(shortcuts);

        var hint = UiFactory.Text("Your bookmarks, history and apps are stored on this device and open normally offline.", 12, Pal.Faint);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.TextAlignment = TextAlignment.Center;
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        hint.MaxWidth = 470;
        root.Children.Add(hint);

        return PageShell(PageScroll(root, 560, new Thickness(24, 26, 24, 30)));
    }

    // Dawn cave scene drawn with shapes: gradient sky, fading stars, the
    // broken signal arcs, layered mountains, the dark cave mouth with
    // torchlight inside, and footprints leading out across the ground.
    private FrameworkElement BuildOfflineScene()
    {
        const double heroHeight = 242;
        var scene = new Grid { Height = heroHeight };

        var skyBrush = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        skyBrush.GradientStops.Add(new GradientStop { Color = ShellColors.ParseColor("#0E1830"), Offset = 0 });
        skyBrush.GradientStops.Add(new GradientStop { Color = ShellColors.ParseColor("#22365A"), Offset = 0.5 });
        skyBrush.GradientStops.Add(new GradientStop { Color = ShellColors.ParseColor("#7A5C3D"), Offset = 0.8 });
        skyBrush.GradientStops.Add(new GradientStop { Color = ShellColors.ParseColor("#D99A55"), Offset = 1 });
        scene.Children.Add(new Border { CornerRadius = new CornerRadius(20), Background = skyBrush });

        var stars = new Canvas();
        var rng = new Random(11);
        for (var i = 0; i < 18; i++)
        {
            var size = i % 3 == 0 ? 3.0 : 2.0;
            var star = new Ellipse { Width = size, Height = size, Fill = Pal.Brush("#FFFFFF"), Opacity = 0.35 + rng.NextDouble() * 0.5 };
            Canvas.SetLeft(star, rng.NextDouble() * 480);
            Canvas.SetTop(star, rng.NextDouble() * 92);
            stars.Children.Add(star);
        }
        scene.Children.Add(stars);

        // The signal that isn't there: dashed rings fading into the sky.
        var signal = new Grid { Width = 144, Height = 144, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 30, 0) };
        foreach (var (size, opacity) in new[] { (44.0, 0.9), (84.0, 0.55), (124.0, 0.3) })
        {
            signal.Children.Add(new Ellipse
            {
                Width = size,
                Height = size,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = Pal.Transparent,
                Stroke = Pal.Brush("#F3E2B8"),
                StrokeThickness = 3,
                StrokeDashArray = new DoubleCollection { 5, 7 },
                Opacity = opacity,
            });
        }
        signal.Children.Add(new Ellipse { Width = 9, Height = 9, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Fill = Pal.Brush("#FFC46B") });
        AutomationProperties.SetName(signal, "A faint, broken signal fading into the dawn sky");
        scene.Children.Add(signal);

        scene.Children.Add(new Polygon
        {
            Height = 118,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Stretch = Stretch.Fill,
            Fill = Pal.Brush("#2E435F"),
            Opacity = 0.9,
            Points = new PointCollection
            {
                new Point(0, 118), new Point(64, 52), new Point(138, 88), new Point(222, 34),
                new Point(312, 82), new Point(402, 44), new Point(482, 80), new Point(560, 56), new Point(560, 118),
            },
        });

        scene.Children.Add(new Polygon
        {
            Height = 84,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Stretch = Stretch.Fill,
            Fill = Pal.Brush("#16222F"),
            Points = new PointCollection
            {
                new Point(0, 30), new Point(90, 18), new Point(210, 32), new Point(330, 16),
                new Point(450, 28), new Point(560, 20), new Point(560, 84), new Point(0, 84),
            },
        });

        // Cave mouth: a lighter rim arch behind the dark opening.
        scene.Children.Add(new Border
        {
            Width = 238,
            Height = 188,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(26, 0, 0, 10),
            CornerRadius = new CornerRadius(119, 119, 0, 0),
            Background = Pal.Brush("#31435C"),
        });
        scene.Children.Add(new Border
        {
            Width = 222,
            Height = 176,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(34, 0, 0, 10),
            CornerRadius = new CornerRadius(111, 111, 0, 0),
            Background = Pal.Brush("#0A101D"),
        });

        // Torchlight still burning inside the cave mouth.
        scene.Children.Add(new Ellipse { Width = 108, Height = 108, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(150, 0, 0, 26), Fill = Pal.Brush("#E8A43C"), Opacity = 0.22 });
        scene.Children.Add(new Ellipse { Width = 52, Height = 52, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(178, 0, 0, 54), Fill = Pal.Brush("#FFCE7A"), Opacity = 0.45 });
        scene.Children.Add(new Polygon
        {
            Width = 20,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(194, 0, 0, 84),
            Fill = Pal.Brush("#FFB84D"),
            Points = new PointCollection { new Point(10, 0), new Point(19, 15), new Point(15, 32), new Point(5, 32), new Point(1, 15) },
        });
        scene.Children.Add(new Polygon
        {
            Width = 10,
            Height = 17,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(199, 0, 0, 86),
            Fill = Pal.Brush("#FFE9B0"),
            Points = new PointCollection { new Point(5, 0), new Point(9, 8), new Point(7, 17), new Point(3, 17), new Point(1, 8) },
        });

        // Footprints leading away from the cave, searching outward.
        foreach (var (x, y, angle) in new[] { (262.0, 196.0, -28.0), (282.0, 208.0, 22.0), (304.0, 200.0, -28.0), (326.0, 212.0, 22.0), (350.0, 204.0, -28.0), (374.0, 216.0, 22.0), (398.0, 208.0, -28.0), (422.0, 220.0, 22.0) })
        {
            scene.Children.Add(new Ellipse
            {
                Width = 7,
                Height = 12,
                Margin = new Thickness(x, y, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Fill = Pal.Brush("#2C405C"),
                Opacity = 0.9,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = angle },
            });
        }

        foreach (var (x, size) in new[] { (14.0, 26.0), (238.0, 20.0), (262.0, 14.0) })
        {
            scene.Children.Add(new Ellipse
            {
                Width = size,
                Height = size * 0.62,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(x, 0, 0, 8),
                Fill = Pal.Brush("#22344C"),
            });
        }

        // Optional generated artwork: when Assets/offline-caveman.png is
        // present it covers the drawn scene; when absent this Image simply
        // renders nothing and the drawn scene shows through.
        scene.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri("ms-appx:///Assets/offline-caveman.png")),
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        });

        var hero = new Border
        {
            Height = heroHeight,
            CornerRadius = new CornerRadius(20),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Child = scene,
        };
        AutomationProperties.SetName(hero, "Illustration: a cave mouth at dawn with torchlight inside, footprints leading out toward a faint broken signal");
        return hero;
    }

    private Button OfflinePill(MaterialIconKind glyph, string label, bool primary, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
        row.Children.Add(UiFactory.Icon(glyph, 14, primary ? Pal.OnAccent : Pal.Ink));
        row.Children.Add(UiFactory.Text(label, 13, primary ? Pal.OnAccent : Pal.Ink, UiWeight.Medium));
        UiFactory.DisableHitTest(row);
        var btn = new Button
        {
            Height = 38,
            Padding = new Thickness(16, 6, 16, 6),
            CornerRadius = new CornerRadius(19),
            Background = primary ? Pal.Accent : Pal.Surface,
            BorderBrush = primary ? Pal.Accent : Pal.Line,
            BorderThickness = new Thickness(1),
            Foreground = primary ? Pal.OnAccent : Pal.Ink,
            Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        btn.Resources["ButtonBackgroundPointerOver"] = primary ? Pal.AccentHover : Pal.Hover;
        btn.Resources["ButtonBackgroundPressed"] = primary ? Pal.Accent : Pal.HoverStrong;
        btn.Resources["ButtonForegroundPointerOver"] = primary ? Pal.OnAccent : Pal.Ink;
        btn.Resources["ButtonForegroundPressed"] = primary ? Pal.OnAccent : Pal.Ink;
        AutomationProperties.SetName(btn, label);
        ToolTipService.SetToolTip(btn, label);
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
