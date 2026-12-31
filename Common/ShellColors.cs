using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BrowserUI.Common;

// Design tokens: Chrome dark-grey browser palette (frame #202124,
// toolbar/new-tab #35363A, surface #2D2E33; light palette unchanged from
// plan/gemini-code-1797768138050.xml), mirrored in App.xaml and
// winui3-theme/Theme.xaml. Keep all three in sync.
public sealed class ShellColors
{
    public bool Dark { get; }

    public ShellColors(bool dark) => Dark = dark;

    public Color Parse(string hex) => ParseColor(hex);

    public static Color ParseColor(string hex)
    {
        hex = hex.Trim().TrimStart('#');
        if (hex.Length == 6 && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int v))
            return Color.FromArgb(255, (byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF));
        return Color.FromArgb(255, 0x5B, 0x3D, 0xF5);
    }

    // color-mix(in srgb, hex pct%, white) equivalent used by `tint()`.
    public Color Tint(string hex, double pctWhite)
    {
        var c = ParseColor(hex);
        double t = Math.Clamp(pctWhite, 0, 100) / 100.0;
        byte Mix(byte a) => (byte)Math.Round(a + (255 - a) * t);
        return Color.FromArgb(255, Mix(c.R), Mix(c.G), Mix(c.B));
    }

    public SolidColorBrush Brush(Color c) => new(c);
    public SolidColorBrush Brush(string hex) => new(ParseColor(hex));

    // Palette remapped to winui3-theme/Theme.xaml values (Chrome dark greys).
    public SolidColorBrush Chrome => Brush(Dark ? "#35363A" : "#F4F6FA");
    // Chrome frame: tab-strip color (the band behind the inactive tabs).
    public SolidColorBrush Header => Brush(Dark ? "#202124" : "#D9E0EB");
    // Active-tab + toolbar color: identical in Chrome so the active tab
    // merges seamlessly into the toolbar row below it.
    public SolidColorBrush Toolbar => Brush(Dark ? "#35363A" : "#FFFFFF");
    // Inactive-tab hover tint over the strip (Chrome-style ~8% overlay).
    public SolidColorBrush TabHover => Brush(Dark ? "#303134" : "#C4CEDD");
    public SolidColorBrush TitleBarForeground => Brush(Dark ? "#E8EAED" : "#1E242D");
    public SolidColorBrush Surface => Brush(Dark ? "#2D2E33" : "#FFFFFF");
    public SolidColorBrush Ink => Brush(Dark ? "#E8EAED" : "#1E242D");
    public SolidColorBrush StrongText => Brush(Dark ? "#E8EAED" : "#1E242D");
    public SolidColorBrush MidText => Brush(Dark ? "#9AA0A6" : "#5A6577");
    public SolidColorBrush SoftText => Brush(Dark ? "#9AA0A6" : "#5A6577");
    public SolidColorBrush Muted => Brush(Dark ? "#9AA0A6" : "#5A6577");
    public SolidColorBrush Faint => Brush(Dark ? "#80868B" : "#8A99B0");
    public SolidColorBrush Line => Brush(Dark ? "#5F6368" : "#A9BACD");
    public SolidColorBrush LineSoft => Brush(Dark ? "#3C4043" : "#CBD5E1");
    public SolidColorBrush Divider => Brush(Dark ? "#3C4043" : "#CBD5E1");
    public SolidColorBrush HeaderLine => Brush(Dark ? "#3C4043" : "#B4C3D8");
    public SolidColorBrush Omnibox => Brush(Dark ? "#202124" : "#EDF1F7");
    public SolidColorBrush Hover => Brush(Dark ? "#3C4043" : "#E2E9F2");
    public SolidColorBrush HoverStrong => Brush(Dark ? "#4A4C4F" : "#CFDBE9");
    // Sidebar-strip hover/selected on the Header strip (#D9E0EB light /
    // #202124 dark): Pal.Hover light (#E2E9F2) is nearly identical to the
    // light Header, so the strip needs its own darker steps to read.
    public SolidColorBrush SidebarHover => Brush(Dark ? "#3C4043" : "#C6D3E7");
    public SolidColorBrush SidebarSelected => Brush(Dark ? "#4A4C4F" : "#A8BCD9");
    public SolidColorBrush Accent => Brush(Dark ? "#8AB4F8" : "#4B6082");
    public SolidColorBrush AccentHover => Brush(Dark ? "#A8C7FA" : "#53627A");
    // Text/icon color on top of Accent backgrounds (white in light,
    // dark grey on the light dark-theme accent).
    public SolidColorBrush OnAccent => Brush(Dark ? "#202124" : "#FFFFFF");
    public SolidColorBrush Danger => Brush(Dark ? "#E86D60" : "#D03830");
    // MailSuccessBrush in App.xaml (same values) + a subtle tint of it
    // over Surface, for the active-account highlight in the switcher.
    public SolidColorBrush Success => Brush(Dark ? "#53BC8D" : "#148D61");
    public SolidColorBrush SuccessBg => Brush(Dark ? "#22352C" : "#E6F5EE");
    public SolidColorBrush WarnBg => Brush(Dark ? "#3B2A12" : "#FEF3E2");
    public SolidColorBrush WarnLine => Brush(Dark ? "#5C4622" : "#F3DBA9");
    public SolidColorBrush WarnText => Brush(Dark ? "#F1BD73" : "#A45E00");
    public SolidColorBrush StarGold => Brush("#E8A700");
    public SolidColorBrush White => Brush("#FFFFFF");
    public SolidColorBrush Transparent => new(Color.FromArgb(0, 0, 0, 0));

    // Account-home background: one flat color in both themes (Chrome
    // new-tab look, no gradient fade): white in light, Chrome grey
    // #35363A (the dark Toolbar token) in dark, so the Surface search
    // box / app tiles read as darker insets on it. The account color is
    // deliberately NOT used as a full-page wash here; it stays only on
    // small identity marks (avatar, header button, account cards).
    public LinearGradientBrush AccountHomeGradient(string accountColor)
    {
        var g = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1) };
        if (Dark)
        {
            g.GradientStops.Add(new GradientStop { Color = ParseColor("#35363A"), Offset = 0 });
            g.GradientStops.Add(new GradientStop { Color = ParseColor("#35363A"), Offset = 0.38 });
            g.GradientStops.Add(new GradientStop { Color = ParseColor("#35363A"), Offset = 0.75 });
        }
        else
        {
            g.GradientStops.Add(new GradientStop { Color = ParseColor("#FFFFFF"), Offset = 0 });
            g.GradientStops.Add(new GradientStop { Color = ParseColor("#FFFFFF"), Offset = 0.38 });
            g.GradientStops.Add(new GradientStop { Color = ParseColor("#FFFFFF"), Offset = 0.70 });
        }
        return g;
    }

    // Flat theme tile (no gradients in the new theme) for the header icon.
    // Deep grey in both themes so the white glyph stays readable.
    public Brush HeaderIconGradient() => Brush(Dark ? "#4A4C4F" : "#4B6082");

    public LinearGradientBrush CardGradient(string accountColor)
    {
        var g = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        g.GradientStops.Add(new GradientStop { Color = ParseColor(accountColor), Offset = 0 });
        g.GradientStops.Add(new GradientStop { Color = Tint(accountColor, 55), Offset = 1 });
        return g;
    }
}
