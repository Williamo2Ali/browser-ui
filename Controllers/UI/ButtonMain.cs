// ممنوع منعًا باتًا تعديل أو تغيير أي شيء في هذا المكوّن إلا في حال الطلب بشكل مباشر وصريح من المستخدم.
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BrowserUI.Common;

namespace BrowserUI.Controllers.UI;

// نفس ستايل UiFactory.PillButton دون أي إضافة، لكن بحواف مستديرة بنصف قطر 4.
public sealed class ButtonMain : Button
{
    public ButtonMain(ShellColors pal, string text, bool primary = false, double height = 36)
    {
        Content = UiFactory.Text(text, 13, primary ? pal.OnAccent : pal.Ink, UiWeight.Medium);
        Height = height;
        Padding = new Thickness(16, 0, 16, 0);
        CornerRadius = new CornerRadius(6);
        FontSize = 13;
        FontWeight = FontWeights.Medium;
        Background = primary ? pal.Accent : pal.Surface;
        Foreground = primary ? pal.OnAccent : pal.Ink;
        BorderBrush = primary ? pal.Accent : pal.Line;
        BorderThickness = new Thickness(1);
        // Keep hover/pressed on-theme: the default template states would
        // otherwise repaint background/foreground while hovering.
        Resources["ButtonBackgroundPointerOver"] = primary ? pal.AccentHover : pal.Hover;
        Resources["ButtonBackgroundPressed"] = primary ? pal.Accent : pal.HoverStrong;
        Resources["ButtonForegroundPointerOver"] = primary ? pal.OnAccent : pal.Ink;
        Resources["ButtonForegroundPressed"] = primary ? pal.OnAccent : pal.Ink;
    }
}
