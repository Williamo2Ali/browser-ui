using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI.Common;

// Material icon kinds (names kept from the previous icon set; the type
// is MaterialIconKind for the Material.Icons migration).
public static class Glyphs
{
    public const MaterialIconKind Compass = MaterialIconKind.Compass;
    public const MaterialIconKind Home = MaterialIconKind.Home;
    public const MaterialIconKind Add = MaterialIconKind.Plus;
    public const MaterialIconKind Close = MaterialIconKind.Close;
    public const MaterialIconKind Minimize = MaterialIconKind.WindowMinimize;
    public const MaterialIconKind Maximize = MaterialIconKind.WindowMaximize;
    public const MaterialIconKind Restore = MaterialIconKind.WindowRestore;
    // Directional glyphs follow the shell direction: in Arabic "back"
    // points right and "forward" points left. Properties (not consts) so
    // every rebuild after a language switch picks the mirrored arrow.
    public static MaterialIconKind Back =>
        Localizer.IsArabic ? MaterialIconKind.ArrowRight : MaterialIconKind.ArrowLeft;
    public static MaterialIconKind Forward =>
        Localizer.IsArabic ? MaterialIconKind.ArrowLeft : MaterialIconKind.ArrowRight;
    public const MaterialIconKind Refresh = MaterialIconKind.Refresh;
    public const MaterialIconKind Search = MaterialIconKind.Magnify;
    public const MaterialIconKind ZoomIn = MaterialIconKind.MagnifyPlus;
    public const MaterialIconKind Console = MaterialIconKind.Console;
    public const MaterialIconKind Lock = MaterialIconKind.Lock;
    public const MaterialIconKind Star = MaterialIconKind.StarOutline;
    public const MaterialIconKind StarFill = MaterialIconKind.Star;
    public const MaterialIconKind Copy = MaterialIconKind.ContentCopy;
    public const MaterialIconKind Globe = MaterialIconKind.Web;
    public const MaterialIconKind Download = MaterialIconKind.Download;
    public const MaterialIconKind Save = MaterialIconKind.ContentSave;
    public const MaterialIconKind Install = MaterialIconKind.WebPlus;
    public const MaterialIconKind History = MaterialIconKind.History;
    public const MaterialIconKind Bookmark = MaterialIconKind.Bookmark;
    public const MaterialIconKind Grid = MaterialIconKind.ViewGrid;
    public const MaterialIconKind Apps = MaterialIconKind.Apps;
    public const MaterialIconKind Tab = MaterialIconKind.Tab;
    public const MaterialIconKind Settings = MaterialIconKind.Cog;
    public const MaterialIconKind People = MaterialIconKind.AccountMultiple;
    public const MaterialIconKind Check = MaterialIconKind.Check;
    public const MaterialIconKind Edit = MaterialIconKind.Pencil;
    public const MaterialIconKind Delete = MaterialIconKind.Delete;
    public const MaterialIconKind FolderOpen = MaterialIconKind.FolderOpen;
    public const MaterialIconKind Open = MaterialIconKind.OpenInNew;
    public const MaterialIconKind Print = MaterialIconKind.Printer;
    public const MaterialIconKind FullScreen = MaterialIconKind.Fullscreen;
    // "Forward/expand" chevron: points right in LTR, left in RTL Arabic.
    public static MaterialIconKind ChevronRight =>
        Localizer.IsArabic ? MaterialIconKind.ChevronLeft : MaterialIconKind.ChevronRight;
    public const MaterialIconKind Play = MaterialIconKind.Play;
    public const MaterialIconKind Pause = MaterialIconKind.Pause;
    public const MaterialIconKind Extension = MaterialIconKind.Extension;
    public const MaterialIconKind ShieldCheck = MaterialIconKind.ShieldCheck;
}

// Local weight choices mapped to FontWeights inside UiFactory.Text, so
// call sites never need to name the framework font-weight struct type.
public enum UiWeight
{
    Normal,
    Medium,
    SemiBold,
}

// Simple wrapping flow panel with fixed-size cells. Replaces WrapGrid,
// which crashes during layout in this environment (native XAML failure
// even when empty); this panel has no native dependencies beyond Panel.
public sealed class FlowPanel : Panel
{
    public double ItemWidth { get; set; } = 100;
    public double ItemHeight { get; set; } = 100;

    private int PerRow(double width)
    {
        if (double.IsInfinity(width) || width <= 0) return 1;
        return Math.Max(1, (int)Math.Floor(width / ItemWidth));
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        int perRow = PerRow(availableSize.Width);
        foreach (UIElement child in Children)
            child.Measure(new Windows.Foundation.Size(ItemWidth, ItemHeight));
        int rows = Children.Count == 0 ? 0 : (int)Math.Ceiling(Children.Count / (double)perRow);
        double width = double.IsInfinity(availableSize.Width)
            ? perRow * ItemWidth
            : Math.Min(availableSize.Width, perRow * ItemWidth);
        return new Windows.Foundation.Size(width, rows * ItemHeight);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        int perRow = PerRow(finalSize.Width);
        // Custom arrange is physical (not mirrored by the framework), so
        // in RTL the columns run from the right edge: first cell at the
        // right, like every other panel in the mirrored window.
        bool rtl = FlowDirection == FlowDirection.RightToLeft;
        for (int i = 0; i < Children.Count; i++)
        {
            int col = i % perRow;
            int row = i / perRow;
            double x = rtl ? finalSize.Width - (col + 1) * ItemWidth : col * ItemWidth;
            Children[i].Arrange(new Windows.Foundation.Rect(x, row * ItemHeight, ItemWidth, ItemHeight));
        }
        return finalSize;
    }
}

// Small code-built controls matching the original shared.tsx pieces
// (ServiceIcon, Avatar, IconButton) and pill buttons.
public static class UiFactory
{
    public static MaterialIcon Icon(MaterialIconKind glyph, double size, Brush? fg = null)
    {
        var icon = new MaterialIcon
        {
            Kind = glyph,
            FontSize = size,
            Foreground = fg,
        };
        // Decorative only: icon holes must never steal the pointer from
        // the hosting button (that toggles hover on/off rapidly).
        icon.IsHitTestVisible = false;
        return icon;
    }

    public static TextBlock Text(string text, double size, Brush fg, UiWeight weight = UiWeight.Normal, bool trim = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = fg,
            FontWeight = weight switch
            {
                UiWeight.Medium => FontWeights.Medium,
                UiWeight.SemiBold => FontWeights.SemiBold,
                _ => FontWeights.Normal,
            },
        };
        // Text never needs the pointer itself; keeping it hit-testable
        // makes hover on the hosting element flicker at glyph edges.
        tb.IsHitTestVisible = false;
        if (trim) tb.TextTrimming = TextTrimming.CharacterEllipsis;
        return tb;
    }

    // Recursively make a subtree transparent to pointer hit testing
    // (never descending into a nested Button). Apply to button contents
    // so the pointer always hits the button itself: inner elements
    // (icon glyphs with transparent holes, text, tiles) otherwise
    // toggle hover at every inner boundary, making it flicker rapidly.
    public static void DisableHitTest(DependencyObject? element)
    {
        if (element is null || element is Button) return;
        if (element is UIElement ui) ui.IsHitTestVisible = false;
        if (element is Panel panel)
        {
            foreach (var child in panel.Children) DisableHitTest(child);
        }
        else if (element is Border border)
        {
            DisableHitTest(border.Child);
        }
        else if (element is ContentControl contentControl)
        {
            DisableHitTest(contentControl.Content as DependencyObject);
        }
        else if (element is ContentPresenter presenter)
        {
            DisableHitTest(presenter.Content as DependencyObject);
        }
    }

    public static UiWeight SemiBold => UiWeight.SemiBold;
    public static UiWeight Medium => UiWeight.Medium;

    // Transparent square icon button (hover bg applied by callers when needed).
    public static Button IconButton(ShellColors pal, MaterialIconKind glyph, string label, double box = 32, double iconSize = 16)
    {
        var b = new Button
        {
            Width = box,
            Height = box,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Background = pal.Transparent,
            BorderBrush = pal.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = pal.StrongText,
            Content = Icon(glyph, iconSize, pal.StrongText),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(b, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, label);
        return b;
    }

    public static Button PillButton(ShellColors pal, string text, bool primary, double height = 36)
    {
        var b = new Button
        {
            Content = Text(text, 13, primary ? pal.OnAccent : pal.Ink, UiWeight.Medium),
            Height = height,
            Padding = new Thickness(16, 0, 16, 0),
            CornerRadius = new CornerRadius(height / 2),
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Background = primary ? pal.Accent : pal.Surface,
            Foreground = primary ? pal.OnAccent : pal.Ink,
            BorderBrush = primary ? pal.Accent : pal.Line,
            BorderThickness = new Thickness(1),
        };
        // Keep hover/pressed on-theme: the default template states would
        // otherwise repaint background/foreground while hovering.
        b.Resources["ButtonBackgroundPointerOver"] = primary ? pal.AccentHover : pal.Hover;
        b.Resources["ButtonBackgroundPressed"] = primary ? pal.Accent : pal.HoverStrong;
        b.Resources["ButtonForegroundPointerOver"] = primary ? pal.OnAccent : pal.Ink;
        b.Resources["ButtonForegroundPressed"] = primary ? pal.OnAccent : pal.Ink;
        return b;
    }

    public static Border Divider(ShellColors pal, double width = 28)
    {
        return new Border
        {
            Width = width,
            Height = 1,
            Background = pal.Divider,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 4),
        };
    }

    // Avatar circle: profile picture if set, else emoji, else initials.
    public static Border Avatar(ShellColors pal, Account account, double size)
    {
        if (!string.IsNullOrWhiteSpace(account.ProfileImageBase64))
        {
            try
            {
                var bytes = Convert.FromBase64String(account.ProfileImageBase64);
                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                // Keep the stream alive via Tag (same as ServiceTile):
                // BitmapImage decodes asynchronously and blanks out if
                // the source is disposed.
                var ms = new MemoryStream(bytes);
                var ras = ms.AsRandomAccessStream();
                bmp.SetSource(ras);
                // Paint the picture as the circle's own background brush
                // (center-crop UniformToFill) instead of a child Image:
                // the brush always fills the whole circle, whatever the
                // source aspect ratio, so the account-color background
                // never shows through as a crescent beside the picture.
                var pictureBorder = new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(size / 2),
                    Background = new ImageBrush { ImageSource = bmp, Stretch = Stretch.UniformToFill },
                    Tag = ras,
                };
                DisableHitTest(pictureBorder);
                return pictureBorder;
            }
            catch
            {
                // fall through to the initials avatar
            }
        }

        var label = !string.IsNullOrWhiteSpace(account.Emoji)
            ? account.Emoji
            : Initials(account.Name);
        var tb = Text(label, string.IsNullOrWhiteSpace(account.Emoji) ? size * 0.38 : size * 0.55, pal.White, UiWeight.SemiBold);
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        tb.VerticalAlignment = VerticalAlignment.Center;
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = pal.Brush(account.Color),
            Child = tb,
        };
        DisableHitTest(border);
        return border;
    }

    public static string Initials(string name) =>
        string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2).Select(p => char.ToUpperInvariant(p[0])));

    // Service tile: favicon image when captured, else colored glyph tile.
    public static FrameworkElement ServiceTile(ShellColors pal, AppEntry app, double size)
    {
        if (!string.IsNullOrEmpty(app.FaviconBase64))
        {
            try
            {
                var bytes = Convert.FromBase64String(app.FaviconBase64);
                var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                // Keep the stream alive via Tag: BitmapImage decodes
                // asynchronously and blanks out if the source is disposed.
                var ms = new MemoryStream(bytes);
                var ras = ms.AsRandomAccessStream();
                bmp.SetSource(ras);
                var img = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
                img.Tag = ras;
                var faviconTile = new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(Math.Min(10, size * 0.3)),
                    // Theme-aware backing: dark in the dark theme (where
                    // white silhouettes need it), near-white in light
                    // instead of a black tile behind every favicon.
                    Background = pal.Brush(pal.Dark ? "#202124" : "#F8FAFC"),
                    Child = img,
                };
                DisableHitTest(faviconTile);
                return faviconTile;
            }
            catch
            {
                // fall through to the glyph tile
            }
        }
        var meta = ServiceCatalog.Meta(app.Service);
        var tb = Text(meta.Glyph, size * 0.4, pal.White, UiWeight.SemiBold);
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        tb.VerticalAlignment = VerticalAlignment.Center;
        var glyphTile = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Min(10, size * 0.3)),
            Background = pal.Brush(meta.Color),
            Child = tb,
        };
        DisableHitTest(glyphTile);
        return glyphTile;
    }

    public static FrameworkElement ServiceTile(ShellColors pal, string service, double size)
    {
        var meta = ServiceCatalog.Meta(service);
        var tb = Text(meta.Glyph, size * 0.4, pal.White, UiWeight.SemiBold);
        tb.HorizontalAlignment = HorizontalAlignment.Center;
        tb.VerticalAlignment = VerticalAlignment.Center;
        return BorderTile(pal, meta.Color, tb, size);
    }

    public static Border BorderTile(ShellColors pal, string colorHex, UIElement child, double size)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Min(10, size * 0.3)),
            Background = pal.Brush(colorHex),
            Child = child,
        };
        DisableHitTest(border);
        return border;
    }

    // Standard form label + text box pair (mirrors the modal INPUT/LABEL styles).
    public static StackPanel Field(ShellColors pal, string label, TextBox box)
    {
        var sp = new StackPanel { Spacing = 4 };
        sp.Children.Add(Text(label, 12, pal.Muted, UiWeight.Medium));
        box.CornerRadius = new CornerRadius(8);
        box.MinHeight = 36;
        box.BorderBrush = pal.Line;
        box.Background = pal.Surface;
        box.Foreground = pal.Ink;
        sp.Children.Add(box);
        return sp;
    }

    // Same label + styled input pair for the vault password box.
    public static StackPanel Field(ShellColors pal, string label, PasswordBox box)
    {
        var sp = new StackPanel { Spacing = 4 };
        sp.Children.Add(Text(label, 12, pal.Muted, UiWeight.Medium));
        box.CornerRadius = new CornerRadius(8);
        box.MinHeight = 36;
        box.BorderBrush = pal.Line;
        box.Background = pal.Surface;
        box.Foreground = pal.Ink;
        sp.Children.Add(box);
        return sp;
    }

    public static Border Card(ShellColors pal, UIElement child, double radius = 16)
    {
        return new Border
        {
            Background = pal.Surface,
            CornerRadius = new CornerRadius(radius),
            BorderBrush = pal.LineSoft,
            BorderThickness = new Thickness(1),
            Child = child,
        };
    }
}
