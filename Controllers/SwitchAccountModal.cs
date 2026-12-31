using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using BrowserUI.Common;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Account switcher modal, kept in its own file (partial MainWindow, so
// it shares Pal/_store/_tabs and the overlay plumbing with the other
// controllers). Extracted from OverlaysController.cs.
//
// Web-style redesign (logic unchanged):
//  - Header: title + subtitle + close (X) button, then a full-width divider.
//    The header is also the window drag surface (double-click maximizes).
//  - Current account: shown once, at the top, as a solid green banner with
//    a check badge - never mixed into the selectable cards below, so the
//    blue selection ring can only ever mean "about to switch to this one".
//  - Footer: divider, selected-account hint, "Cancel" and "Switch" buttons
//    (flat, 8px radius, like a web dialog - no pills, no Windows chrome).
//  - Account cards: slow, smooth hover (fade + 2px lift). Hover only animates
//    Opacity / RenderTransform on dedicated layers, so it never changes
//    layout, never mutates shared Pal brushes and never resizes the card.
//  - Frame: resizable from every edge/corner and movable by its header,
//    like a standalone window - but it stays an in-app overlay.
public sealed partial class MainWindow
{
    /* --------------------------------------------------------------- Account switcher */

    // Fixed chrome outside the scrolling list: header (~75) + current-account
    // section (~115: 16 top margin + label + green banner) + list top margin
    // (16) + list bottom margin (8) + footer (~71) = ~285.
    private const double SwitcherChrome = 285;

    // Manual-resize floor: below this the banner/header/footer alone would
    // crowd out the list on the 13" tier.
    private const double SwitcherResizeMinWidth = 440;
    private const double SwitcherResizeMinHeight = 400;

    private const int SwitcherHoverMs = 320;   // card hover in/out (slow + smooth)
    private const int SwitcherButtonHoverMs = 220;

    // Guard for absurdly small sizes: a saved/live dimension below this
    // (either axis) is ignored - never restored, never overwritten over
    // the last valid save.
    private const double SwitcherMinDimension = 200;

    // Live modal parts, kept so CloseOverlay can persist the final
    // size/position no matter how the modal was closed.
    private Grid? _switcherFrame;
    private Border? _switcherCard;

    // Persist the current modal size + drag offset (DIP) to global.db
    // meta, unless either dimension is under the guard above.
    private void SaveSwitcherBoundsNow()
    {
        if (_switcherFrame is null || _switcherCard is null) return;
        double w = _switcherCard.Width > 0 ? _switcherCard.Width : _switcherFrame.ActualWidth;
        double h = _switcherCard.Height > 0 ? _switcherCard.Height : _switcherFrame.ActualHeight;
        var t = _switcherFrame.RenderTransform as TranslateTransform;
        double ox = t?.X ?? 0;
        double oy = t?.Y ?? 0;
        if (!double.IsFinite(w) || !double.IsFinite(h) || !double.IsFinite(ox) || !double.IsFinite(oy)) return;
        if (w < SwitcherMinDimension || h < SwitcherMinDimension) return;
        _store.SwitcherBounds = (w, h, ox, oy);
        _store.Save();
    }

    private sealed class SwitcherCardVisual
    {
        public required Grid Host;                 // entrance animation target
        public required TranslateTransform Entrance;
        public required Border Ring;
        public required ScaleTransform RingScale;
        public bool Selected;
    }

    private sealed class SwitcherButton
    {
        public required Grid Root;
        public required Action<bool> SetEnabled;
    }

    // Header grid exposing ProtectedCursor, so hovering the title bar shows
    // the move cursor (SizeAll) like a standalone window's title bar drag.
    private sealed class SwitcherHeaderGrid : Grid
    {
        public void UseMoveCursor()
        {
            try { ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll); }
            catch { }
        }
    }

    private enum SwitcherButtonKind { Primary, Secondary, Icon }

    // Switcher sizing for the two target panels. WinUI sizes are DIP, so
    // Windows scaling already normalizes physical inches (the same DIP
    // modal is physically wider on 15.6" than on 13"):
    //   13.0" (288x162mm): 1920x1080@150% = 1280x720 DIP, 1366x768@100%
    //   15.6" (345x194mm): 1920x1080@100% = 1920x1080, @125% = 1536x864
    // Breakpoint on effective DIP width: <1450 is the worst-case 13"
    // tier (760 wide); >=1450 is the wide tier shared by 15.6" (and
    // 13"@125%, also 1536 DIP) at 920 wide. Height is capped at 70% of
    // the width (always landscape) and at the work area minus the
    // OverlayCardBorder margins (24 L/R, 40 top + 24 bottom).
    private (double Width, double ListMaxHeight, int Columns) SwitcherLayout()
    {
        double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
        double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
        double availW = Math.Max(280, winW - 48);
        double availH = Math.Max(280, winH - 64);
        double width = Math.Min(winW >= 1450 ? 920 : 760, availW);
        double modalMaxH = Math.Min(availH, width * 0.70);
        double listMaxHeight = Math.Max(160, modalMaxH - SwitcherChrome);
        int columns = width >= 640 ? 2 : 1;
        return (width, listMaxHeight, columns);
    }

    // Animate one double property with a Storyboard.
    private static void SwitcherAnimate(DependencyObject target, string property, double to, int ms,
        EasingFunctionBase? ease = null, int delayMs = 0, double? from = null)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = ease ?? new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        if (from.HasValue) anim.From = from.Value;
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, property);
        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
    }

    private static bool SwitcherIsInside(DependencyObject? node, DependencyObject container)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, container)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    // Flat web-style button. Primary = solid accent, Secondary = outlined,
    // Icon = square ghost button (used for the header close X).
    // Hover fades a dedicated overlay layer; press scales to 0.97.
    private SwitcherButton MakeSwitcherButton(SwitcherButtonKind kind, string? text, MaterialIconKind? glyph,
        double width, double height, string automationName, string tooltip, Action onClick)
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        bool primary = kind == SwitcherButtonKind.Primary;
        bool icon = kind == SwitcherButtonKind.Icon;

        var surface = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = primary ? Pal.Accent : Pal.Transparent,
            BorderBrush = primary || icon ? null : Pal.LineSoft,
            BorderThickness = new Thickness(primary || icon ? 0 : 1),
        };
        var overlay = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = primary ? white : Pal.Hover,
            BorderBrush = primary || icon ? null : Pal.AccentHover,
            BorderThickness = new Thickness(primary || icon ? 0 : 1),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        double hoverTarget = primary ? 0.16 : 1;

        FrameworkElement content;
        if (icon)
        {
            content = new MaterialIcon
            {
                Kind = glyph ?? MaterialIconKind.Close,
                FontSize = 13,
                Foreground = Pal.Muted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }
        else
        {
            content = new TextBlock
            {
                Text = text ?? "",
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = primary ? white : Pal.Ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
        }

        var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        var root = new Grid
        {
            Width = width,
            Height = height,
            IsTabStop = true,
            RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
            RenderTransform = scale,
        };
        root.Children.Add(surface);
        root.Children.Add(overlay);
        root.Children.Add(content);

        bool enabled = true;
        root.PointerEntered += (_, _) =>
        {
            if (enabled) SwitcherAnimate(overlay, "Opacity", hoverTarget, SwitcherButtonHoverMs);
        };
        root.PointerExited += (_, _) =>
        {
            SwitcherAnimate(overlay, "Opacity", 0, SwitcherButtonHoverMs);
            SwitcherAnimate(scale, "ScaleX", 1, 140);
            SwitcherAnimate(scale, "ScaleY", 1, 140);
        };
        root.PointerPressed += (_, _) =>
        {
            if (!enabled) return;
            SwitcherAnimate(scale, "ScaleX", 0.97, 90);
            SwitcherAnimate(scale, "ScaleY", 0.97, 90);
        };
        root.PointerReleased += (_, _) =>
        {
            SwitcherAnimate(scale, "ScaleX", 1, 160);
            SwitcherAnimate(scale, "ScaleY", 1, 160);
        };
        root.PointerCanceled += (_, _) =>
        {
            SwitcherAnimate(scale, "ScaleX", 1, 160);
            SwitcherAnimate(scale, "ScaleY", 1, 160);
        };
        root.Tapped += (_, e) =>
        {
            if (enabled) onClick();
            e.Handled = true;
        };
        root.KeyDown += (_, e) =>
        {
            if (!enabled) return;
            if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Space)
            {
                onClick();
                e.Handled = true;
            }
        };
        AutomationProperties.SetName(root, automationName);
        ToolTipService.SetToolTip(root, tooltip);

        return new SwitcherButton
        {
            Root = root,
            SetEnabled = v =>
            {
                enabled = v;
                root.Opacity = v ? 1 : 0.45;
                root.IsTabStop = v;
            },
        };
    }

    private void OpenSwitcher()
    {
        var (modalWidth, listMaxHeight, columns) = SwitcherLayout();

        // Restore the size/position saved at the last close, guarded:
        // non-finite or under-minimum dimensions fall back to the
        // SwitcherLayout defaults above; valid values are clamped to
        // the current window (and the drag range) before applying.
        double? savedHeight = null;
        double savedOffsetX = 0, savedOffsetY = 0;
        if (_store.SwitcherBounds is { } saved &&
            double.IsFinite(saved.Width) && double.IsFinite(saved.Height) &&
            double.IsFinite(saved.OffsetX) && double.IsFinite(saved.OffsetY) &&
            saved.Width >= SwitcherMinDimension && saved.Height >= SwitcherMinDimension)
        {
            double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
            double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
            modalWidth = Math.Clamp(saved.Width, SwitcherMinDimension, Math.Max(SwitcherMinDimension, winW - 48));
            double restoredH = Math.Clamp(saved.Height, SwitcherMinDimension, Math.Max(SwitcherMinDimension, winH - 64));
            savedHeight = restoredH;
            columns = modalWidth >= 640 ? 2 : 1;
            listMaxHeight = Math.Max(140, restoredH - SwitcherChrome);
            double baseLeft = Math.Max(0, (winW - modalWidth) / 2);
            double minOx = -(baseLeft + modalWidth - 100);
            savedOffsetX = Math.Clamp(saved.OffsetX, minOx, Math.Max(minOx, winW - 100 - baseLeft));
            savedOffsetY = Math.Clamp(saved.OffsetY, -40, Math.Max(-40, winH - 96));
        }
        // Grid rows (header / current account / scrolling list / footer) so a
        // manual resize of the card height stretches the list area.
        // No padding on the root: header and footer dividers run edge to edge.
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        /* ------------------------------------------------------------ Header */
        // Title + subtitle on the left, close (X) on the right, divider below.
        // The header grid is the drag surface for moving the modal.
        var header = new SwitcherHeaderGrid
        {
            ColumnSpacing = 16,
            Padding = new Thickness(24, 18, 18, 16),
            Background = Pal.Transparent,
        };
        header.UseMoveCursor();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerTexts = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        headerTexts.Children.Add(UiFactory.Text("Switch account", 18, Pal.Ink, UiWeight.SemiBold, trim: true));
        headerTexts.Children.Add(new TextBlock
        {
            Text = "Switching closes the open tabs and saves their addresses to restore when you return.",
            FontSize = 12,
            Foreground = Pal.Muted,
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(headerTexts);

        var closeBtn = MakeSwitcherButton(SwitcherButtonKind.Icon, null, MaterialIconKind.Close, 34, 34,
            "Close", "Close", CloseOverlay);
        closeBtn.Root.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(closeBtn.Root, 1);
        header.Children.Add(closeBtn.Root);
        ToolTipService.SetToolTip(header, "Drag to move · Double-click to maximize or restore");

        var headerBlock = new StackPanel();
        headerBlock.Children.Add(header);
        headerBlock.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        Grid.SetRow(headerBlock, 0);
        root.Children.Add(headerBlock);

        /* ------------------------------------------------------------ Selection state */
        var cards = new List<SwitcherCardVisual>();
        var cardsById = new Dictionary<string, SwitcherCardVisual>();
        var activeId = _store.Data.ActiveAccountId;
        // Nothing is preselected: every card starts neutral (no blue
        // frame) until the user clicks one - clicking only selects it and
        // "Switch" performs the switch. Until then "Switch" stays disabled.
        // The active account itself is never selectable (it lives in the
        // banner above the list).
        string? selectedAccountId = null;
        SwitcherButton? okBtn = null;
        var selectedHint = new TextBlock
        {
            FontSize = 12,
            Foreground = Pal.Muted,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        void SetVisual(SwitcherCardVisual v, bool selected, bool animate)
        {
            if (animate && v.Selected == selected) return;
            v.Selected = selected;
            if (animate)
            {
                SwitcherAnimate(v.Ring, "Opacity", selected ? 1 : 0, 220);
                SwitcherAnimate(v.RingScale, "ScaleX", selected ? 1 : 0.985, 260);
                SwitcherAnimate(v.RingScale, "ScaleY", selected ? 1 : 0.985, 260);
            }
            else
            {
                v.Ring.Opacity = selected ? 1 : 0;
                v.RingScale.ScaleX = v.RingScale.ScaleY = selected ? 1 : 0.985;
            }
        }

        void ApplySelection(string? id, bool animate = true)
        {
            selectedAccountId = id;
            foreach (var entry in cardsById)
                SetVisual(entry.Value, entry.Key == id, animate);
            var name = _store.Data.Accounts.FirstOrDefault(x => x.Id == id)?.Name;
            selectedHint.Text = string.IsNullOrEmpty(name) ? "" : Localizer.F("Selected: {0}", name);
            okBtn?.SetEnabled(id is not null);
        }

        /* ------------------------------------------- Current account (top banner) */
        // The active account is deliberately NOT one of the selectable cards:
        // it sits alone at the top as a solid green banner with a check
        // badge, a "Current account" label and no radio/hover/click, so it
        // can never be mistaken for the blue-ringed switch target below.
        var currentAccount = _store.Data.Accounts.FirstOrDefault(a => a.Id == activeId);
        if (currentAccount is not null)
        {
            var acc = currentAccount;
            var appCount = _store.Data.Apps.Count(x => x.AccountId == acc.Id && x.ShowInApps);
            var liveTabCount = _tabs.Count(t => t.AccountId == acc.Id && !t.IsInternal);
            var savedTabCount = _store.Data.SessionTabs.Count(r => r.AccountId == acc.Id && r.Kind != "internal");
            string appCountText = Localizer.F(appCount == 1 ? "{0} app" : "{0} apps", appCount);
            var tabSuffix = liveTabCount > 0
                ? " · " + Localizer.F(liveTabCount == 1 ? "{0} open tab" : "{0} open tabs", liveTabCount)
                : savedTabCount > 0
                    ? " · " + Localizer.F(savedTabCount == 1 ? "{0} saved tab" : "{0} saved tabs", savedTabCount)
                    : "";

            var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(UiFactory.Text(acc.Name, 15, Pal.Ink, UiWeight.SemiBold, trim: true));
            texts.Children.Add(UiFactory.Text($"{acc.Email}{(string.IsNullOrEmpty(acc.Provider) ? "" : $" · {acc.Provider}")}", 11, Pal.Muted, trim: true));
            texts.Children.Add(UiFactory.Text($"{appCountText}{tabSuffix}", 11, Pal.Muted));

            var checkBadge = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = Pal.Success,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new MaterialIcon
                {
                    Kind = MaterialIconKind.Check,
                    FontSize = 16,
                    Foreground = Pal.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                },
            };

            var row = new Grid { ColumnSpacing = 12, Margin = new Thickness(14, 12, 14, 12) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(UiFactory.Avatar(Pal, acc, 44));
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            Grid.SetColumn(checkBadge, 2);
            row.Children.Add(checkBadge);

            var banner = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = Pal.SuccessBg,
                BorderBrush = Pal.Success,
                BorderThickness = new Thickness(2),
                Child = row,
            };

            var section = new StackPanel { Spacing = 6, Margin = new Thickness(24, 16, 24, 0) };
            section.Children.Add(UiFactory.Text("Current account", 11, Pal.Success, UiWeight.SemiBold, trim: true));
            section.Children.Add(banner);
            AutomationProperties.SetName(section, $"Current account {acc.Name}");
            Grid.SetRow(section, 1);
            root.Children.Add(section);
        }

        /* ------------------------------------------------------------ Cards */
        foreach (var a in _store.Data.Accounts.Where(a => a.Id != activeId))
        {
            var acc = a;
            var appCount = _store.Data.Apps.Count(x => x.AccountId == acc.Id && x.ShowInApps);
            var liveTabCount = _tabs.Count(t => t.AccountId == acc.Id && !t.IsInternal);
            var savedTabCount = _store.Data.SessionTabs.Count(r => r.AccountId == acc.Id && r.Kind != "internal");
            string appCountText = Localizer.F(appCount == 1 ? "{0} app" : "{0} apps", appCount);
            var tabSuffix = liveTabCount > 0
                ? " · " + Localizer.F(liveTabCount == 1 ? "{0} open tab" : "{0} open tabs", liveTabCount)
                : savedTabCount > 0
                    ? " · " + Localizer.F(savedTabCount == 1 ? "{0} saved tab" : "{0} saved tabs", savedTabCount)
                    : "";

            var texts = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(UiFactory.Text(acc.Name, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
            texts.Children.Add(UiFactory.Text($"{acc.Email}{(string.IsNullOrEmpty(acc.Provider) ? "" : $" · {acc.Provider}")}", 11, Pal.Muted, trim: true));
            texts.Children.Add(UiFactory.Text($"{appCountText}{tabSuffix}", 11, Pal.Muted));

            // No radio/option circle on the card: selection is shown by the
            // blue frame alone, and only after the user clicks the card.
            var mainRow = new Grid { ColumnSpacing = 12, Margin = new Thickness(14, 12, 14, 12) };
            mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            mainRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            mainRow.Children.Add(UiFactory.Avatar(Pal, acc, 44));
            Grid.SetColumn(texts, 1);
            mainRow.Children.Add(texts);

            // Layers (bottom -> top): base surface, hover layer, selection ring, content.
            // Hover and selection only fade / scale their own layer, so the card never
            // changes size and shared brushes are never touched. Blue here means
            // only "selected as the switch target" - never "current".
            var baseSurface = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Background = Pal.Transparent,
            };
            var hoverLayer = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.AccentHover,
                BorderThickness = new Thickness(1),
                Background = Pal.Hover,
                Opacity = 0,
                IsHitTestVisible = false,
            };
            var ringScale = new ScaleTransform { ScaleX = 0.985, ScaleY = 0.985 };
            var ring = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.Accent,
                BorderThickness = new Thickness(2),
                Background = Pal.Hover,
                Opacity = 0,
                IsHitTestVisible = false,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = ringScale,
            };
            var hoverLift = new TranslateTransform();
            var cardRoot = new Grid { IsTabStop = true, RenderTransform = hoverLift };
            cardRoot.Children.Add(baseSurface);
            cardRoot.Children.Add(hoverLayer);
            cardRoot.Children.Add(ring);
            cardRoot.Children.Add(mainRow);

            // Slow, smooth hover: layer fades in and the card rises 2px.
            var hoverEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
            cardRoot.PointerEntered += (_, _) =>
            {
                SwitcherAnimate(hoverLayer, "Opacity", 1, SwitcherHoverMs, hoverEase);
                SwitcherAnimate(hoverLift, "Y", -2, SwitcherHoverMs, hoverEase);
            };
            cardRoot.PointerExited += (_, _) =>
            {
                SwitcherAnimate(hoverLayer, "Opacity", 0, SwitcherHoverMs, hoverEase);
                SwitcherAnimate(hoverLift, "Y", 0, SwitcherHoverMs, hoverEase);
            };

            // Selection only (tap / Enter / Space) - "Switch" performs the switch.
            cardRoot.Tapped += (_, _) => ApplySelection(acc.Id);
            cardRoot.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter || e.Key == VirtualKey.Space)
                {
                    ApplySelection(acc.Id);
                    e.Handled = true;
                }
            };
            ToolTipService.SetToolTip(cardRoot, acc.Name);
            AutomationProperties.SetName(cardRoot, $"Select account {acc.Name}");

            // Entrance host: separate from the hover transform so the two
            // animations never fight over the same property.
            var entrance = new TranslateTransform();
            var host = new Grid { RenderTransform = entrance };
            host.Children.Add(cardRoot);

            var visual = new SwitcherCardVisual
            {
                Host = host,
                Entrance = entrance,
                Ring = ring,
                RingScale = ringScale,
            };
            cards.Add(visual);
            cardsById[acc.Id] = visual;
        }

        // Cards keep their exact interior; only their arrangement
        // changes: rows of `cols` equal cards (a lone last card spans the
        // full row instead of sitting half-width). ReflowCards rebuilds the
        // rows when a resize/maximize crosses the one/two-column threshold,
        // like a real window reflowing its content.
        var list = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16, 24, 8) };
        int currentColumns = columns;
        void ReflowCards(int cols)
        {
            cols = Math.Max(1, cols);
            currentColumns = cols;
            list.Children.Clear();
            for (int i = 0; i < cards.Count; i += cols)
            {
                var row = new Grid { ColumnSpacing = 12 };
                for (int c = 0; c < cols; c++)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                int inRow = Math.Min(cols, cards.Count - i);
                for (int c = 0; c < inRow; c++)
                {
                    var host = cards[i + c].Host;
                    if (host.Parent is Panel oldPanel) oldPanel.Children.Remove(host);
                    Grid.SetColumn(host, c);
                    Grid.SetColumnSpan(host, inRow == 1 && cols == 2 ? 2 : 1);
                    row.Children.Add(host);
                }
                list.Children.Add(row);
            }
        }
        ReflowCards(columns);
        var listScroll = new ScrollViewer
        {
            Content = list,
            MaxHeight = listMaxHeight,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Grid.SetRow(listScroll, 2);
        root.Children.Add(listScroll);

        /* ------------------------------------------------------------ Footer */
        // Divider, then: selected-account hint (left),
        // "Accounts" + "Cancel" + "Switch" (right).
        var footerRow = new Grid { Padding = new Thickness(24, 14, 24, 16), ColumnSpacing = 12 };
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerRow.Children.Add(selectedHint);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        // Opens the accounts page (ShowAccountsSelection); the active
        // account and its tabs stay as they are underneath, and the
        // green Current card there leads straight back in.
        var manageBtn = MakeSwitcherButton(SwitcherButtonKind.Secondary, "Accounts", null, 128, 40,
            "Accounts", "Accounts", () =>
            {
                CloseOverlay();
                ShowAccountsSelection();
            });
        buttons.Children.Add(manageBtn.Root);

        var cancelBtn = MakeSwitcherButton(SwitcherButtonKind.Secondary, "Cancel", null, 104, 40,
            "Cancel - Cancel", "Cancel", CloseOverlay);
        buttons.Children.Add(cancelBtn.Root);

        okBtn = MakeSwitcherButton(SwitcherButtonKind.Primary, "Switch", null, 104, 40,
            "Switch - Switch account", "Switch account", () =>
            {
                if (selectedAccountId is null) return;
                var targetId = selectedAccountId;
                CloseOverlay();
                EnterAccount(targetId, closePreviousTabs: true);
            });
        okBtn.SetEnabled(selectedAccountId is not null);
        buttons.Children.Add(okBtn.Root);
        Grid.SetColumn(buttons, 1);
        footerRow.Children.Add(buttons);

        var footer = new StackPanel();
        footer.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        footer.Children.Add(footerRow);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        // Initial selection state without animation.
        ApplySelection(selectedAccountId, animate: false);

        // Staggered entrance: each card fades in and rises 14px, 50ms apart
        // (capped so long lists stay quick).
        foreach (var v in cards)
        {
            v.Host.Opacity = 0;
            v.Entrance.Y = 14;
        }
        bool entrancePlayed = false;
        root.Loaded += (_, _) =>
        {
            if (entrancePlayed) return;
            entrancePlayed = true;
            for (int i = 0; i < cards.Count; i++)
            {
                int delay = 70 + Math.Min(i, 10) * 50;
                SwitcherAnimate(cards[i].Host, "Opacity", 1, 280, null, delay);
                SwitcherAnimate(cards[i].Entrance, "Y", 0, 360, null, delay);
            }
        };

        /* ------------------------------------------------------------ Frame: move + resize */
        // Windows-like, but still an overlay: drag the header to move, drag
        // any edge or corner to resize (with the matching Windows cursors),
        // double-click the header to maximize/restore. Moving uses a render
        // transform so the centered host layout stays untouched; resizing
        // compensates that transform so the grabbed edge follows the cursor
        // exactly (the host centers the card, so a west/north resize must
        // also shift the offset).
        //
        // Host geometry (MainWindow.xaml OverlayCardBorder): centered
        // horizontally with symmetric 24px side margins, top margin 40.
        // So at offset (0,0) the card's left edge is (winW - w) / 2 and its
        // top edge is 40 - the anchor the resize math below inverts.
        const double HostTopMargin = 40;
        var cardBorder = OverlayCard(root, modalWidth);
        if (savedHeight is { } restoredHeight) cardBorder.Height = restoredHeight;
        var frame = new Grid { Width = modalWidth };
        if (savedHeight is { } frameHeight) frame.Height = frameHeight;
        frame.RenderTransform = new TranslateTransform { X = savedOffsetX, Y = savedOffsetY };
        frame.Children.Add(cardBorder);
        _switcherFrame = frame;
        _switcherCard = cardBorder;

        bool maximized = false;
        double restoreW = 0, restoreH = 0, restoreOx = 0, restoreOy = 0;

        // Apply a physical card size + host offset (the rect itself is
        // derived from edges in the resize handler / maximize toggle).
        void ApplyFrameSize(double w, double h, double ox, double oy)
        {
            frame.Width = w;
            frame.Height = h;
            cardBorder.Width = w;
            cardBorder.Height = h;
            var t = (TranslateTransform)frame.RenderTransform;
            t.X = ox;
            t.Y = oy;
            listScroll.MaxHeight = Math.Max(120, h - SwitcherChrome);
            int cols = w >= 640 ? 2 : 1;
            if (cols != currentColumns) ReflowCards(cols);
        }

        void ToggleMaximize()
        {
            double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
            double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
            if (!maximized)
            {
                var t = (TranslateTransform)frame.RenderTransform;
                restoreW = frame.ActualWidth > 0 ? frame.ActualWidth : frame.Width;
                restoreH = frame.ActualHeight > 0 ? frame.ActualHeight : frame.Height;
                restoreOx = t.X;
                restoreOy = t.Y;
                // Maximized rect = the host margins (24 sides, 40 top, 24
                // bottom); offsets (0,0) land exactly there when centered.
                double w = Math.Max(SwitcherResizeMinWidth, winW - 48);
                double h = Math.Max(SwitcherResizeMinHeight, winH - 64);
                ApplyFrameSize(w, h, 0, 0);
                maximized = true;
            }
            else
            {
                maximized = false;
                if (!double.IsFinite(restoreW) || restoreW <= 0) restoreW = modalWidth;
                if (!double.IsFinite(restoreH) || restoreH <= 0) restoreH = listMaxHeight + SwitcherChrome;
                ApplyFrameSize(restoreW, restoreH, restoreOx, restoreOy);
            }
        }

        // Soft fade-in of the whole modal.
        frame.Opacity = 0;
        frame.Loaded += (_, _) => SwitcherAnimate(frame, "Opacity", 1, 200);

        bool dragging = false;
        double dragStartX = 0, dragStartY = 0, transStartX = 0, transStartY = 0;
        header.PointerPressed += (s, e) =>
        {
            // Pressing the close button must not start a drag; a maximized
            // modal does not move (double-click the header to restore).
            if (SwitcherIsInside(e.OriginalSource as DependencyObject, closeBtn.Root)) return;
            if (maximized) return;
            header.CapturePointer(e.Pointer);
            var p = e.GetCurrentPoint(RootGrid);
            dragStartX = p.Position.X;
            dragStartY = p.Position.Y;
            var t = (TranslateTransform)frame.RenderTransform;
            transStartX = t.X;
            transStartY = t.Y;
            dragging = true;
            // Deliberately not Handled: marking the press handled would
            // suppress the DoubleTapped gesture that maximizes/restores.
        };
        header.PointerMoved += (s, e) =>
        {
            if (!dragging) return;
            var p = e.GetCurrentPoint(RootGrid);
            double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
            double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
            double cardW = frame.ActualWidth > 0 ? frame.ActualWidth : modalWidth;
            double baseLeft = Math.Max(0, (winW - cardW) / 2);
            var t = (TranslateTransform)frame.RenderTransform;
            // Keep the header reachable: at least 100px of width and
            // the top (header) strip stay inside the window.
            t.X = Math.Clamp(transStartX + (p.Position.X - dragStartX), -(baseLeft + cardW - 100), winW - 100 - baseLeft);
            t.Y = Math.Clamp(transStartY + (p.Position.Y - dragStartY), -40, winH - 96);
            e.Handled = true;
        };
        header.PointerReleased += (s, e) =>
        {
            if (!dragging) return;
            dragging = false;
            SaveSwitcherBoundsNow();
            e.Handled = true;
        };
        header.PointerCanceled += (s, e) => { dragging = false; };
        header.PointerCaptureLost += (s, e) => { dragging = false; };
        header.DoubleTapped += (s, e) =>
        {
            if (SwitcherIsInside(e.OriginalSource as DependencyObject, closeBtn.Root)) return;
            ToggleMaximize();
            SaveSwitcherBoundsNow();
            e.Handled = true;
        };

        // Resize grips: 8px invisible edge strips + 16px corners with the
        // matching Windows cursor, plus a larger visible bottom-right
        // corner. All eight move the grabbed edge(s) by the cursor delta.
        bool resizing = false;
        bool rWest = false, rEast = false, rNorth = false, rSouth = false;
        double resizeStartX = 0, resizeStartY = 0;
        double edgeLeft0 = 0, edgeTop0 = 0, edgeRight0 = 0, edgeBottom0 = 0;

        void WireGrip(ResizeGripPanel g, bool west, bool east, bool north, bool south)
        {
            g.PointerPressed += (s, e) =>
            {
                if (!e.GetCurrentPoint(g).Properties.IsLeftButtonPressed) return;
                if (maximized) return; // double-click the header to restore first
                g.CapturePointer(e.Pointer);
                var p = e.GetCurrentPoint(RootGrid);
                resizeStartX = p.Position.X;
                resizeStartY = p.Position.Y;
                rWest = west;
                rEast = east;
                rNorth = north;
                rSouth = south;
                double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
                double w0 = frame.ActualWidth > 0 ? frame.ActualWidth : modalWidth;
                double h0 = frame.ActualHeight > 0 ? frame.ActualHeight : listMaxHeight + SwitcherChrome;
                var t = (TranslateTransform)frame.RenderTransform;
                edgeLeft0 = (winW - w0) / 2 + t.X;
                edgeTop0 = HostTopMargin + t.Y;
                edgeRight0 = edgeLeft0 + w0;
                edgeBottom0 = edgeTop0 + h0;
                // RTL mirrors Left/Right alignment, so trust the grip's
                // physical side (its center vs the card center), not the
                // alignment it was created with.
                try
                {
                    var origin = g.TransformToVisual(RootGrid)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    double gripCenterX = origin.X + g.ActualWidth / 2;
                    double gripCenterY = origin.Y + g.ActualHeight / 2;
                    if (west || east)
                    {
                        bool physWest = gripCenterX < (edgeLeft0 + edgeRight0) / 2;
                        rWest = physWest;
                        rEast = !physWest;
                    }
                    if (north || south)
                    {
                        bool physNorth = gripCenterY < (edgeTop0 + edgeBottom0) / 2;
                        rNorth = physNorth;
                        rSouth = !physNorth;
                    }
                }
                catch { }
                resizing = true;
                e.Handled = true;
            };
            g.PointerMoved += (s, e) =>
            {
                if (!resizing) return;
                var p = e.GetCurrentPoint(RootGrid);
                double winW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 1280;
                double winH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 720;
                double dx = p.Position.X - resizeStartX;
                double dy = p.Position.Y - resizeStartY;
                double minW = Math.Min(SwitcherResizeMinWidth, Math.Max(280, winW - 48));
                double minH = Math.Min(SwitcherResizeMinHeight, Math.Max(280, winH - 64));
                double left = edgeLeft0, right = edgeRight0, top = edgeTop0, bottom = edgeBottom0;
                if (rWest) left = Math.Clamp(edgeLeft0 + dx, 8, Math.Max(8, right - minW));
                if (rEast) right = Math.Clamp(edgeRight0 + dx, left + minW, Math.Max(left + minW, winW - 8));
                if (rNorth) top = Math.Clamp(edgeTop0 + dy, 8, Math.Max(8, bottom - minH));
                if (rSouth) bottom = Math.Clamp(edgeBottom0 + dy, top + minH, Math.Max(top + minH, winH - 8));
                double newW = Math.Max(minW, right - left);
                double newH = Math.Max(minH, bottom - top);
                // Invert the host anchor: offset = physical edge - centered edge.
                double newOx = left - (winW - newW) / 2;
                double newOy = top - HostTopMargin;
                ApplyFrameSize(newW, newH, newOx, newOy);
                e.Handled = true;
            };
            g.PointerReleased += (s, e) =>
            {
                if (!resizing) return;
                resizing = false;
                SaveSwitcherBoundsNow();
                e.Handled = true;
            };
            g.PointerCanceled += (s, e) => { resizing = false; };
            g.PointerCaptureLost += (s, e) => { resizing = false; };
        }

        ResizeGripPanel MakeGrip(double width, double height, HorizontalAlignment ha,
            VerticalAlignment va, InputSystemCursorShape shape, string name, bool west,
            bool east, bool north, bool south)
        {
            var g = new ResizeGripPanel
            {
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                Background = Pal.Transparent,
            };
            if (width > 0) g.Width = width;
            if (height > 0) g.Height = height;
            // Transparent child so the whole strip is hit-testable.
            g.Children.Add(new Border { Background = Pal.Transparent });
            g.UseResizeCursor(shape);
            AutomationProperties.SetName(g, name);
            ToolTipService.SetToolTip(g, "Resize");
            frame.Children.Add(g);
            WireGrip(g, west, east, north, south);
            return g;
        }

        MakeGrip(8, 0, HorizontalAlignment.Left, VerticalAlignment.Stretch,
            InputSystemCursorShape.SizeWestEast, "Resize switcher west", true, false, false, false);
        MakeGrip(8, 0, HorizontalAlignment.Right, VerticalAlignment.Stretch,
            InputSystemCursorShape.SizeWestEast, "Resize switcher east", false, true, false, false);
        MakeGrip(0, 8, HorizontalAlignment.Stretch, VerticalAlignment.Top,
            InputSystemCursorShape.SizeNorthSouth, "Resize switcher north", false, false, true, false);
        MakeGrip(0, 8, HorizontalAlignment.Stretch, VerticalAlignment.Bottom,
            InputSystemCursorShape.SizeNorthSouth, "Resize switcher south", false, false, false, true);
        MakeGrip(16, 16, HorizontalAlignment.Left, VerticalAlignment.Top,
            InputSystemCursorShape.SizeNorthwestSoutheast, "Resize switcher northwest", true, false, true, false);
        MakeGrip(16, 16, HorizontalAlignment.Right, VerticalAlignment.Top,
            InputSystemCursorShape.SizeNortheastSouthwest, "Resize switcher northeast", false, true, true, false);
        MakeGrip(16, 16, HorizontalAlignment.Left, VerticalAlignment.Bottom,
            InputSystemCursorShape.SizeNortheastSouthwest, "Resize switcher southwest", true, false, false, true);

        // Visible bottom-right corner grip: the discoverable hint.
        var gripMark = new TextBlock
        {
            Text = "\u2198",
            FontSize = 14,
            Foreground = Pal.Muted,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 5, 4),
            IsHitTestVisible = false,
        };
        var seGrip = new ResizeGripPanel
        {
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = Pal.Transparent,
        };
        seGrip.Children.Add(new Border { Background = Pal.Transparent });
        seGrip.Children.Add(gripMark);
        seGrip.UseResizeCursor(InputSystemCursorShape.SizeNorthwestSoutheast);
        AutomationProperties.SetName(seGrip, "Resize switcher");
        ToolTipService.SetToolTip(seGrip, "Resize");
        frame.Children.Add(seGrip);
        WireGrip(seGrip, false, true, false, true);

        OpenOverlay("switcher", frame);
    }
}