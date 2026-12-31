using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // All-tabs overview (the strip's overflow page): a Home-like grid of
    // cards, one per open tab (this page excluded), each with the tab's
    // latest screenshot preview — or its favicon/glyph tile until one is
    // captured. Clicking a card activates the tab; the × closes it
    // (which rebuilds this page via RefreshWorkspace).
    private FrameworkElement BuildTabsOverviewPage(Account account)
    {
        var tabs = TabsOf(account.Id)
            .Where(t => !(t.IsInternal && t.InternalKind == "tabs"))
            .ToList();
        var activeId = ActiveTab?.Id;

        var root = new StackPanel { Spacing = 6 };
        var heading = UiFactory.Text("All tabs", 20, Pal.Ink, UiWeight.SemiBold);
        root.Children.Add(heading);
        var sub = UiFactory.Text($"{tabs.Count} open", 12, Pal.Muted);
        root.Children.Add(sub);

        if (tabs.Count == 0)
        {
            var empty = UiFactory.Text("No open tabs", 13, Pal.Muted);
            empty.Margin = new Thickness(0, 24, 0, 0);
            root.Children.Add(empty);
            return PageShell(PageScroll(root, 1240, new Thickness(24, 20, 24, 24)));
        }

        var grid = new FlowPanel
        {
            ItemWidth = 248,
            ItemHeight = 184,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 18, 0, 0),
        };

        foreach (var tab in tabs)
        {
            var captured = tab;
            var isActiveTab = tab.Id == activeId;
            var title = !string.IsNullOrWhiteSpace(tab.Title) ? tab.Title : "New tab";
            var host = tab.IsInternal ? $"app://{tab.InternalKind}" : ServiceCatalog.HostOf(tab.Url);

            // Preview zone: screenshot if captured, else favicon/glyph tile.
            var previewZone = new Grid { Height = 112 };
            FrameworkElement preview;
            if (tab.Thumbnail is not null)
            {
                preview = new Image { Source = tab.Thumbnail, Stretch = Stretch.UniformToFill };
            }
            else if (!tab.IsInternal && tab.Favicon is not null)
            {
                preview = new Border
                {
                    Width = 48,
                    Height = 48,
                    CornerRadius = new CornerRadius(10),
                    // Theme-aware backing, as in UiFactory.ServiceTile.
                    Background = Pal.Brush(Pal.Dark ? "#202124" : "#F8FAFC"),
                    Padding = new Thickness(5),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new Image { Source = tab.Favicon, Stretch = Stretch.Uniform },
                };
            }
            else
            {
                var glyph = tab.InternalKind switch
                {
                    "history" => Glyphs.History,
                    "bookmarks" => Glyphs.Bookmark,
                    "settings" => Glyphs.Settings,
                    "sidebar" => Material.Icons.MaterialIconKind.DockLeft,
                    "apps" => Glyphs.Grid,
                    "downloads" => Glyphs.Download,
                    "social" => Material.Icons.MaterialIconKind.Forum,
                    "ai" => Material.Icons.MaterialIconKind.AutoAwesome,
                    "backend" => Material.Icons.MaterialIconKind.Database,
                    "developer" => Material.Icons.MaterialIconKind.CodeBraces,
                    "design" => Material.Icons.MaterialIconKind.Palette,
                    "jobs" => Material.Icons.MaterialIconKind.Briefcase,
                    "mysites" => Material.Icons.MaterialIconKind.Web,
                    "wkeepass" => Glyphs.Lock,
                    "extensions" => Glyphs.Extension,
                    "tabs" => Glyphs.Tab,
                    "devtools" => Glyphs.Console,
                    _ => tab.IsInternal ? Glyphs.Home : Glyphs.Globe,
                };
                preview = new Border
                {
                    Width = 56,
                    Height = 56,
                    CornerRadius = new CornerRadius(28),
                    Background = Pal.Hover,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = UiFactory.Icon(glyph, 24, Pal.Muted),
                };
            }
            UiFactory.DisableHitTest(preview);
            previewZone.Children.Add(preview);

            var closeBtn = UiFactory.IconButton(Pal, Glyphs.Close, $"Close {title}", 24, 11);
            closeBtn.Background = Pal.Brush("#99000000");
            closeBtn.Foreground = Pal.White;
            if (closeBtn.Content is MaterialIcon closeIcon) closeIcon.Foreground = Pal.White;
            closeBtn.HorizontalAlignment = HorizontalAlignment.Right;
            closeBtn.VerticalAlignment = VerticalAlignment.Top;
            closeBtn.Margin = new Thickness(6);
            closeBtn.Visibility = Visibility.Collapsed;
            closeBtn.Click += (_, _) => CloseTab(captured.Id);
            previewZone.Children.Add(closeBtn);

            // Title / host lines.
            var texts = new StackPanel { Padding = new Thickness(12, 9, 12, 12), Spacing = 2 };
            var titleTb = UiFactory.Text(title, 13, Pal.Ink, UiWeight.SemiBold, trim: true);
            texts.Children.Add(titleTb);
            var subTb = UiFactory.Text(isActiveTab ? $"Active · {host}" : host, 11, Pal.Muted, trim: true);
            texts.Children.Add(subTb);
            UiFactory.DisableHitTest(texts);

            var cardBody = new StackPanel { Spacing = 0 };
            cardBody.Children.Add(previewZone);
            cardBody.Children.Add(texts);

            var card = new Border
            {
                Width = 232,
                Height = 168,
                Margin = new Thickness(8),
                CornerRadius = new CornerRadius(12),
                Background = Pal.Chrome,
                BorderBrush = isActiveTab ? Pal.Accent : Pal.LineSoft,
                BorderThickness = new Thickness(isActiveTab ? 2 : 1),
                Child = cardBody,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, title);
            card.Tapped += (_, e) =>
            {
                if (IsFromButton(e.OriginalSource)) return;
                e.Handled = true;
                ActivateTab(captured);
            };
            card.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            card.PointerEntered += (_, _) =>
            {
                card.RenderTransform = new ScaleTransform { ScaleX = 1.04, ScaleY = 1.04 };
                card.BorderBrush = Pal.Accent;
                closeBtn.Visibility = Visibility.Visible;
            };
            card.PointerExited += (_, _) =>
            {
                card.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
                card.BorderBrush = isActiveTab ? Pal.Accent : Pal.LineSoft;
                closeBtn.Visibility = Visibility.Collapsed;
            };
            grid.Children.Add(card);
        }

        root.Children.Add(grid);
        return PageShell(PageScroll(root, 1240, new Thickness(24, 20, 24, 24)));
    }
}
