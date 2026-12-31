using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using Material.Icons;
using Material.Icons.WinUI3;
using Windows.ApplicationModel.DataTransfer;

namespace BrowserUI;

public sealed partial class MainWindow
{
    private string _accountsQuery = "";

    /* --------------------------------------------------------------- shared builders */

    private Button PillWithIcon(MaterialIconKind glyph, string label, Action onClick, Brush? fg = null, double height = 40)
    {
        var ink = fg ?? Pal.Ink;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(UiFactory.Icon(glyph, 14, ink));
        content.Children.Add(UiFactory.Text(label, 13, ink, UiWeight.Medium));
        var btn = UiFactory.PillButton(Pal, label, false, height);
        btn.Content = content;
        UiFactory.DisableHitTest(content);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border CardShell(ShellColors pal, UIElement child, bool stretch = true)
    {
        var b = new Border
        {
            Background = pal.Surface,
            CornerRadius = new CornerRadius(16),
            BorderBrush = pal.LineSoft,
            BorderThickness = new Thickness(1),
            Child = child,
        };
        if (stretch) b.HorizontalAlignment = HorizontalAlignment.Stretch;
        return b;
    }

    private static FlowPanel CardsGrid(double itemWidth, double itemHeight)
    {
        return new FlowPanel
        {
            ItemWidth = itemWidth,
            ItemHeight = itemHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    /* ------------------------------------------------- medium command cards
       Every page shows all of its commands in this one medium card size
       (232x128, laid out on a 244x140 FlowPanel cell incl. margins). */

    private const double MediumCardWidth = 232;
    private const double MediumCardHeight = 128;

    private static FlowPanel MediumCardsGrid()
    {
        return new FlowPanel
        {
            ItemWidth = MediumCardWidth + 12,
            ItemHeight = MediumCardHeight + 12,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
    }

    private Border MediumCardShell(UIElement child)
    {
        return new Border
        {
            Width = MediumCardWidth,
            Height = MediumCardHeight,
            Margin = new Thickness(6),
            CornerRadius = new CornerRadius(16),
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Child = child,
        };
    }

    // Hover lift shared by every medium card (Border-based ones): slight
    // scale-up + Accent border; onEnter/onExit reveal the card's extra
    // actions (the "..." pattern) while the pointer is over the card.
    private void AttachCardHover(Border card, Action? onEnter = null, Action? onExit = null)
    {
        card.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        card.PointerEntered += (_, _) =>
        {
            card.RenderTransform = new ScaleTransform { ScaleX = 1.04, ScaleY = 1.04 };
            card.BorderBrush = Pal.Accent;
            onEnter?.Invoke();
        };
        card.PointerExited += (_, _) =>
        {
            card.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
            card.BorderBrush = Pal.LineSoft;
            onExit?.Invoke();
        };
    }

    /* ------------------------------------------------- card drag-to-reorder
       Shared by the card management pages (social / AI / back-end /
       developer / design / jobs / all apps): each card carries a grip
       handle that starts a native drag; dropping it on another card
       moves it to that card's place in the underlying ordered list
       (AppStore persists list order as sort_order, so the new order
       also shows in the sidebar panels). The same pages add up/down
       buttons next to the grip as a keyboard-friendly fallback. */

    private const string CardDragHandleMarker = "card-drag-handle";

    // True when a press started on a card's drag grip (its icon is
    // hit-test invisible, so the grip itself is the source). Apps
    // cards launch on press, so their handler must skip grip presses.
    private static bool IsFromCardDragHandle(object? source)
    {
        var cur = source as DependencyObject;
        while (cur is not null)
        {
            if (cur is FrameworkElement fe && fe.Tag as string == CardDragHandleMarker) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private FrameworkElement CardDragHandle(string label, Action onDragStart, Action? onDragEnd = null)
    {
        var icon = UiFactory.Icon(MaterialIconKind.DragVertical, 18, Pal.Muted);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var grip = new Border
        {
            Width = 24,
            Height = 40,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Transparent,
            Tag = CardDragHandleMarker,
            CanDrag = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = icon,
        };
        AutomationProperties.SetName(grip, Localizer.F("Drag to reorder {0}", label));
        ToolTipService.SetToolTip(grip, Localizer.F("Drag to reorder {0}", label));
        grip.PointerEntered += (_, _) => grip.Background = Pal.Hover;
        grip.PointerExited += (_, _) => grip.Background = Pal.Transparent;
        grip.DragStarting += (_, e) =>
        {
            onDragStart();
            e.Data.SetText(label);
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };
        grip.DropCompleted += (_, _) => onDragEnd?.Invoke();
        return grip;
    }

    // Makes `card` a drop target for a drag started by CardDragHandle:
    // while a dragged card hovers it, `highlight` (the card surface)
    // gets an accent outline; on drop, moveDraggedToTarget runs with
    // (dragged id, this card's id). canDropDragged can reject drags
    // (e.g. the apps page only accepts drops within the same group).
    private void WireCardDropTarget(FrameworkElement card, Border highlight, string targetId,
        Func<string?> draggedId, Action<string, string> moveDraggedToTarget,
        Func<string, bool>? canDropDragged = null)
    {
        card.AllowDrop = true;
        var resetBrush = highlight.BorderBrush;
        var resetThickness = highlight.BorderThickness;
        double resetOpacity = highlight.Opacity;
        void ClearHighlight()
        {
            highlight.BorderBrush = resetBrush;
            highlight.BorderThickness = resetThickness;
            highlight.Opacity = resetOpacity;
        }
        bool Accepts(string? dragged)
        {
            return dragged is not null && dragged != targetId &&
                   (canDropDragged is null || canDropDragged(dragged));
        }
        card.DragOver += (_, e) =>
        {
            if (!Accepts(draggedId()))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                ClearHighlight();
                return;
            }
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption = Localizer.T("Drop to reorder");
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = false;
            highlight.BorderBrush = Pal.Accent;
            highlight.BorderThickness = new Thickness(2);
            highlight.Opacity = 1;
        };
        card.DragLeave += (_, _) => ClearHighlight();
        card.Drop += (_, e) =>
        {
            ClearHighlight();
            string? dragged = draggedId();
            if (!Accepts(dragged)) return;
            e.Handled = true;
            moveDraggedToTarget(dragged!, targetId);
        };
    }

    // Moves the item with `draggedId` to the place of `targetId` in
    // the ordered list. False when either id is missing or unchanged.
    private static bool MoveCardInList<T>(List<T> list, string draggedId, string targetId, Func<T, string> idOf)
    {
        int from = list.FindIndex(item => idOf(item) == draggedId);
        int to = list.FindIndex(item => idOf(item) == targetId);
        if (from < 0 || to < 0 || from == to) return false;
        T item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);
        return true;
    }

    private Button MediumCommandCard(MaterialIconKind glyph, string title, string? sub, Action onClick, bool danger = false)
    {
        var fg = danger ? Pal.Danger : Pal.Ink;
        var body = new StackPanel { Spacing = 6, Padding = new Thickness(14) };
        var icon = UiFactory.Icon(glyph, 30, danger ? Pal.Danger : Pal.Accent);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(icon);
        var titleText = UiFactory.Text(title, 15, fg, UiWeight.SemiBold, trim: true);
        titleText.HorizontalAlignment = HorizontalAlignment.Center;
        titleText.TextAlignment = TextAlignment.Center;
        body.Children.Add(titleText);
        if (!string.IsNullOrEmpty(sub))
        {
            var s = UiFactory.Text(sub!, 12, Pal.Muted);
            s.TextWrapping = TextWrapping.Wrap;
            s.TextAlignment = TextAlignment.Center;
            s.HorizontalAlignment = HorizontalAlignment.Center;
            body.Children.Add(s);
        }
        UiFactory.DisableHitTest(body);
        var btn = new Button
        {
            Width = MediumCardWidth,
            Height = MediumCardHeight,
            Margin = new Thickness(6),
            CornerRadius = new CornerRadius(16),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Surface,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            Content = body,
        };
        btn.Resources["ButtonBackgroundPointerOver"] = Pal.Hover;
        btn.Resources["ButtonBackgroundPressed"] = Pal.HoverStrong;
        btn.Resources["ButtonForegroundPointerOver"] = fg;
        btn.Resources["ButtonForegroundPressed"] = fg;
        btn.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        btn.PointerEntered += (_, _) =>
        {
            btn.RenderTransform = new ScaleTransform { ScaleX = 1.04, ScaleY = 1.04 };
            btn.BorderBrush = Pal.Accent;
        };
        btn.PointerExited += (_, _) =>
        {
            btn.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
            btn.BorderBrush = Pal.LineSoft;
        };
        btn.Click += (_, _) => onClick();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, title);
        ToolTipService.SetToolTip(btn, string.IsNullOrEmpty(sub)
            ? Localizer.T(title)
            : $"{Localizer.T(title)} · {Localizer.T(sub)}");
        return btn;
    }

    // Labeled section of medium command cards for a page's own commands.
    private StackPanel CommandsSection(params Button[] cards) =>
        CommandsSection("COMMANDS", cards);

    private StackPanel CommandsSection(string label, params Button[] cards)
    {
        var section = new StackPanel { Spacing = 0, Margin = new Thickness(0, 24, 0, 0) };
        var head = UiFactory.Text(label, 11, Pal.Muted, UiWeight.SemiBold);
        head.Margin = new Thickness(0, 0, 0, 8);
        section.Children.Add(head);
        var grid = MediumCardsGrid();
        foreach (var card in cards) grid.Children.Add(card);
        section.Children.Add(grid);
        return section;
    }

    private StackPanel CenteredStack(MaterialIconKind glyph, double iconSize, string label, string? sub)
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
        var icon = UiFactory.Icon(glyph, iconSize, Pal.SoftText);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(icon);
        var t = UiFactory.Text(label, 13, Pal.SoftText, UiWeight.Medium);
        t.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(t);
        if (!string.IsNullOrEmpty(sub))
        {
            var s = UiFactory.Text(sub, 11, Pal.Muted);
            s.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(s);
        }
        UiFactory.DisableHitTest(sp);
        return sp;
    }

    private static TextBlock CenterText(string text, double size, Brush fg)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = fg,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        return tb;
    }

    private void OpenQuickLink(string url)
    {
        var target = _store.Data.Accounts.FirstOrDefault();
        if (target is null)
        {
            OpenAddAccount();
            return;
        }
        EnterAccount(target.Id);
        CreateTab(target.Id, url);
    }


    private Button SmallTextButton(MaterialIconKind glyph, string label, Brush fg)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(UiFactory.Icon(glyph, 12, fg));
        content.Children.Add(UiFactory.Text(label, 12, fg, UiWeight.Medium));
        UiFactory.DisableHitTest(content);
        var b = new Button
        {
            Content = content,
            Padding = new Thickness(8, 4, 8, 4),
            CornerRadius = new CornerRadius(6),
            Background = Pal.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = fg,
        };
        return b;
    }

    private Button TextRowButton(MaterialIconKind glyph, Brush glyphBrush, string title, string? sub, Action onClick)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(8, 6, 8, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (!string.IsNullOrEmpty(sub))
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = UiFactory.Icon(glyph, 15, glyphBrush);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);
        grid.Children.Add(icon);
        var label = UiFactory.Text(title, 13, Pal.Ink, trim: true);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (!string.IsNullOrEmpty(sub))
        {
            var s = UiFactory.Text(sub, 11, Pal.Muted, trim: true);
            s.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(s, 2);
            grid.Children.Add(s);
        }
        UiFactory.DisableHitTest(grid);
        var btn = new Button
        {
            Content = grid,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Pal.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(0),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }
}
