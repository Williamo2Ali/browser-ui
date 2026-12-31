using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using BrowserUI.Common;
using BrowserUI.Services;

namespace BrowserUI;

// Shared region picker for the Gemini / ChatGPT screenshot buttons
// (Snipping-Tool style): the chat panel folds away, the cursor turns
// into a cross (+), and the user drags any rectangle over the current
// web page. Esc / right-click / a tiny accidental drag cancels and
// the panel simply reopens. A successful pick is captured from the
// source tab (CDP region clip); unless the user opted out, a small
// preview modal (Confirm / new screenshot / Cancel) gates the paste
// into the composer. The preview opt-out ("don't show again") is the
// persisted ShowScreenshotPreview setting - when off, captures go
// straight to the composer.
public sealed partial class MainWindow
{
    private ResizeGripPanel? _snipPanel;
    private Canvas? _snipCanvas;
    private Border? _snipDimFull;
    private readonly List<Border> _snipDims = new();
    private Border? _snipSelection;
    private Border? _snipSizeChip;
    private TextBlock? _snipSizeText;
    private Border? _snipHintChip;
    private TextBlock? _snipHintText;
    private TaskCompletionSource<Rect?>? _snipTcs;
    private Point? _snipStart;
    private bool _snipActive;
    private bool _snipDragging;
    private TaskCompletionSource<string>? _previewTcs;
    private bool _previewActive;

    // Drags smaller than this (either axis) count as accidental
    // clicks and cancel instead of capturing a sliver.
    private const double SnipMinDragDip = 4;

    /* ------------------------------------------------------------ build */

    private void BuildScreenSnipOverlay()
    {
        if (SnipOverlayHost.Children.Count > 0) return;

        var dimBrush = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0));

        var canvas = new Canvas { Background = Pal.Transparent };
        _snipDimFull = new Border { Background = dimBrush };
        canvas.Children.Add(_snipDimFull);
        for (int i = 0; i < 4; i++)
        {
            var dim = new Border { Background = dimBrush, Visibility = Visibility.Collapsed };
            _snipDims.Add(dim);
            canvas.Children.Add(dim);
        }
        _snipSelection = new Border
        {
            BorderBrush = Pal.Accent,
            BorderThickness = new Thickness(2),
            Background = Pal.Transparent,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        canvas.Children.Add(_snipSelection);

        _snipSizeText = new TextBlock { FontSize = 12, Foreground = Pal.Ink };
        _snipSizeChip = new Border
        {
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _snipSizeText,
        };
        canvas.Children.Add(_snipSizeChip);
        _snipCanvas = canvas;

        _snipHintText = new TextBlock
        {
            FontSize = 12,
            Foreground = Pal.Ink,
            Text = Localizer.T("Drag to select an area. Esc or right-click to cancel."),
        };
        _snipHintChip = new Border
        {
            Background = Pal.Surface,
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 0, 0),
            Child = _snipHintText,
        };
        var hintHost = new Grid { IsHitTestVisible = false };
        hintHost.Children.Add(_snipHintChip);

        // ResizeGripPanel (BookmarksPanel.cs) exposes ProtectedCursor,
        // here with the Cross shape so the pointer reads as a "+"
        // while picking, exactly like the Snipping Tool.
        var root = new ResizeGripPanel { IsTabStop = true };
        root.UseResizeCursor(InputSystemCursorShape.Cross);
        AutomationProperties.SetName(root, "Screenshot region selection");
        root.Children.Add(canvas);
        root.Children.Add(hintHost);
        root.PointerPressed += OnSnipPointerPressed;
        root.PointerMoved += OnSnipPointerMoved;
        root.PointerReleased += OnSnipPointerReleased;
        root.PointerCanceled += OnSnipPointerCanceled;
        root.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape) { CancelScreenSnip(); e.Handled = true; }
        };
        _snipPanel = root;
        SnipOverlayHost.Children.Add(root);
    }

    // Brushes/text are re-read on every pick so a theme or language
    // switch since the build is picked up without rebuilding.
    private void RefreshSnipBrushes()
    {
        if (_snipSelection is not null) _snipSelection.BorderBrush = Pal.Accent;
        if (_snipSizeChip is not null)
        {
            _snipSizeChip.Background = Pal.Surface;
            _snipSizeChip.BorderBrush = Pal.LineSoft;
        }
        if (_snipSizeText is not null) _snipSizeText.Foreground = Pal.Ink;
        if (_snipHintChip is not null)
        {
            _snipHintChip.Background = Pal.Surface;
            _snipHintChip.BorderBrush = Pal.LineSoft;
        }
        if (_snipHintText is not null)
        {
            _snipHintText.Foreground = Pal.Ink;
            _snipHintText.Text = Localizer.T("Drag to select an area. Esc or right-click to cancel.");
        }
    }

    /* ------------------------------------------------------------ picking */

    // Shows the overlay and waits for one drag: the picked rectangle
    // (host DIPs relative to the overlay, which covers the page
    // exactly) or null when cancelled. The caller owns folding its
    // panel away before calling and reopening it afterwards.
    private async Task<Rect?> PickWebRegionAsync()
    {
        if (_snipActive || _snipPanel is null || _snipCanvas is null) return null;
        RefreshSnipBrushes();
        _snipTcs = new TaskCompletionSource<Rect?>();
        _snipActive = true;
        _snipDragging = false;
        _snipStart = null;
        ResetSnipRects();
        SnipOverlayHost.Visibility = Visibility.Visible;
        try { _snipPanel.Focus(FocusState.Programmatic); } catch { }
        SnipOverlayHost.DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_snipActive) return;
            if (!_snipDragging) ResetSnipRects();
            try { _snipPanel?.Focus(FocusState.Programmatic); } catch { }
        });
        var result = await _snipTcs.Task;
        _snipActive = false;
        _snipDragging = false;
        _snipStart = null;
        SnipOverlayHost.Visibility = Visibility.Collapsed;
        _snipTcs = null;
        return result;
    }

    private void CancelScreenSnip()
    {
        if (!_snipActive) return;
        _snipDragging = false;
        try { _snipTcs?.TrySetResult(null); } catch { }
    }

    private void CancelScreenshotPreview()
    {
        if (!_previewActive) return;
        try { _previewTcs?.TrySetResult("cancelled"); } catch { }
    }

    private void CompleteScreenSnip(Rect? rect)
    {
        if (!_snipActive) return;
        try { _snipTcs?.TrySetResult(rect); } catch { }
    }

    private void OnSnipPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_snipActive || _snipCanvas is null) return;
        var point = e.GetCurrentPoint(_snipCanvas);
        var props = point.Properties;
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed)
        {
            CancelScreenSnip();
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        try { _snipPanel?.CapturePointer(e.Pointer); } catch { }
        _snipStart = ClampToSnipCanvas(point.Position);
        _snipDragging = true;
        UpdateSnipRect(_snipStart.Value, _snipStart.Value);
        e.Handled = true;
    }

    private void OnSnipPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_snipActive || !_snipDragging || _snipStart is null || _snipCanvas is null) return;
        UpdateSnipRect(_snipStart.Value, ClampToSnipCanvas(e.GetCurrentPoint(_snipCanvas).Position));
        e.Handled = true;
    }

    private void OnSnipPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_snipActive || !_snipDragging || _snipStart is null || _snipCanvas is null) return;
        _snipDragging = false;
        try { _snipPanel?.ReleasePointerCapture(e.Pointer); } catch { }
        var rect = RectFromPoints(
            _snipStart.Value, ClampToSnipCanvas(e.GetCurrentPoint(_snipCanvas).Position));
        CompleteScreenSnip(rect.Width >= SnipMinDragDip && rect.Height >= SnipMinDragDip
            ? rect
            : null);
        e.Handled = true;
    }

    private void OnSnipPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_snipActive) return;
        _snipDragging = false;
        CompleteScreenSnip(null);
        e.Handled = true;
    }

    private Point ClampToSnipCanvas(Point p)
    {
        double w = _snipCanvas?.ActualWidth ?? 0;
        double h = _snipCanvas?.ActualHeight ?? 0;
        if (w <= 0 || h <= 0) return p;
        return new Point(Math.Clamp(p.X, 0, w), Math.Clamp(p.Y, 0, h));
    }

    private static Rect RectFromPoints(Point a, Point b) => new(
        Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
        Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private static void SetCanvasRect(FrameworkElement el, double x, double y, double w, double h)
    {
        Canvas.SetLeft(el, x);
        Canvas.SetTop(el, y);
        el.Width = Math.Max(0, w);
        el.Height = Math.Max(0, h);
        el.Visibility = w > 0 && h > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetSnipRects()
    {
        double w = _snipCanvas?.ActualWidth ?? 0;
        double h = _snipCanvas?.ActualHeight ?? 0;
        if (_snipDimFull is not null)
            SetCanvasRect(_snipDimFull, 0, 0, w, h);
        foreach (var dim in _snipDims) dim.Visibility = Visibility.Collapsed;
        if (_snipSelection is not null) _snipSelection.Visibility = Visibility.Collapsed;
        if (_snipSizeChip is not null) _snipSizeChip.Visibility = Visibility.Collapsed;
    }

    private void UpdateSnipRect(Point start, Point current)
    {
        if (_snipCanvas is null) return;
        double w = _snipCanvas.ActualWidth;
        double h = _snipCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var r = RectFromPoints(start, current);

        if (_snipDimFull is not null) _snipDimFull.Visibility = Visibility.Collapsed;
        if (_snipDims.Count == 4)
        {
            SetCanvasRect(_snipDims[0], 0, 0, w, r.Y);
            SetCanvasRect(_snipDims[1], 0, r.Y + r.Height, w, h - (r.Y + r.Height));
            SetCanvasRect(_snipDims[2], 0, r.Y, r.X, r.Height);
            SetCanvasRect(_snipDims[3], r.X + r.Width, r.Y, w - (r.X + r.Width), r.Height);
        }
        if (_snipSelection is not null)
            SetCanvasRect(_snipSelection, r.X, r.Y, r.Width, r.Height);
        if (_snipSizeChip is not null && _snipSizeText is not null)
        {
            _snipSizeText.Text = $"{(int)Math.Round(r.Width)} × {(int)Math.Round(r.Height)}";
            double chipX = Math.Clamp(r.X, 0, Math.Max(0, w - 110));
            double chipY = r.Y + r.Height + 6;
            if (chipY + 26 > h) chipY = Math.Max(0, r.Y - 32);
            Canvas.SetLeft(_snipSizeChip, chipX);
            Canvas.SetTop(_snipSizeChip, chipY);
            _snipSizeChip.Visibility = r.Width > 0 && r.Height > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    /* ------------------------------------------------------------ capture + preview */

    // Pick -> capture -> preview loop shared by both chat panels.
    // Returns the confirmed JPEG, or null when the user cancelled at
    // any stage (region pick Esc/right-click, preview Cancel) or the
    // capture itself failed (reported here, per chat title). The
    // caller folds its panel away before calling and restores it
    // after; "retake" in the preview loops back to a fresh pick with
    // the panel still folded.
    private async Task<byte[]?> PickCaptureAndConfirmAsync(
        CoreWebView2 core, WebView2 sourceView, string chatTitle)
    {
        while (true)
        {
            var region = await PickWebRegionAsync();
            if (region is null) return null;
            var jpeg = await CaptureRegionJpegAsync(core, sourceView, region.Value);
            if (jpeg is null)
            {
                AppLog.Write("Screenshot region capture failed");
                _ = ShowMessageAsync(chatTitle, "Could not capture the page screenshot.");
                return null;
            }
            if (!_store.Data.Settings.ShowScreenshotPreview) return jpeg;
            string outcome = await ShowScreenshotPreviewAsync(jpeg);
            if (outcome == "confirmed") return jpeg;
            if (outcome == "retake") continue;
            return null;
        }
    }

    // Region JPEG for the picked rectangle, via the same CDP capture
    // the full-viewport shots use. The clip is the picked rect
    // converted from host DIPs to the page's CSS pixels - the offset
    // via TransformToVisual (the page view sits 1 DIP inside its
    // margin) and the scale from window.innerWidth/Height vs. the
    // host size, so it stays exact at any DPI (13" / 15.6" alike).
    private async Task<byte[]?> CaptureRegionJpegAsync(
        CoreWebView2 core, WebView2 sourceView, Rect region)
    {
        try
        {
            double innerW = 1280;
            double innerH = 720;
            var rawSize = await core.ExecuteScriptAsync(
                "JSON.stringify({ w: window.innerWidth, h: window.innerHeight })");
            var inner = JsonSerializer.Deserialize<string>(rawSize);
            if (!string.IsNullOrWhiteSpace(inner))
            {
                using var sizeDoc = JsonDocument.Parse(inner);
                if (sizeDoc.RootElement.TryGetProperty("w", out var wEl)) innerW = wEl.GetDouble();
                if (sizeDoc.RootElement.TryGetProperty("h", out var hEl)) innerH = hEl.GetDouble();
            }
            if (innerW <= 0 || innerH <= 0) return null;

            double viewW = sourceView.ActualWidth;
            double viewH = sourceView.ActualHeight;
            double fx = viewW > 0 ? innerW / viewW : 1;
            double fy = viewH > 0 ? innerH / viewH : 1;

            double ox = 0;
            double oy = 0;
            try
            {
                var p = SnipOverlayHost.TransformToVisual(sourceView)
                    .TransformPoint(new Point(region.X, region.Y));
                ox = p.X;
                oy = p.Y;
            }
            catch { }

            double x = Math.Clamp(ox * fx, 0, innerW);
            double y = Math.Clamp(oy * fy, 0, innerH);
            double cw = Math.Min(region.Width * fx, innerW - x);
            double ch = Math.Min(region.Height * fy, innerH - y);
            if (cw < 1 || ch < 1) return null;

            double scale = Math.Clamp(1600.0 / Math.Max(cw, ch), 0.5, 2.0);
            string parameters = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["format"] = "jpeg",
                ["quality"] = 75,
                ["clip"] = new Dictionary<string, object>
                {
                    ["x"] = x,
                    ["y"] = y,
                    ["width"] = cw,
                    ["height"] = ch,
                    ["scale"] = scale,
                },
                ["captureBeyondViewport"] = false,
            });
            var json = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", parameters);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data)) return null;
            var bytes = Convert.FromBase64String(data.GetString() ?? "");
            return bytes.Length > 0 ? bytes : null;
        }
        catch
        {
            return null;
        }
    }

    // Preview modal for a fresh capture: "confirmed" (OK),
    // "retake" (new screenshot) or "cancelled" (Cancel button, Esc,
    // backdrop click, or any failure). Checking "don't show again"
    // persists ShowScreenshotPreview=false whatever the outcome, so
    // later captures skip this modal and go straight to the composer.
    // A ContentDialog cannot be resized, so this is a small custom
    // card over RootGrid: it opens sized to the capture's aspect and
    // drags larger/smaller from its bottom-right grip (the image
    // re-fits its area at every size).
    private async Task<string> ShowScreenshotPreviewAsync(byte[] jpeg)
    {
        string outcome = "cancelled";
        Grid? host = null;
        CheckBox? dontShowAgain = null;
        try
        {
            var stream = new InMemoryRandomAccessStream();
            using (var outStream = stream.GetOutputStreamAt(0))
            using (var writer = new DataWriter(outStream))
            {
                writer.WriteBytes(jpeg);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);

            double availW = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth - 48 : 980;
            double availH = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight - 48 : 760;
            double pixelW = bitmap.PixelWidth > 0 ? bitmap.PixelWidth : 1280;
            double pixelH = bitmap.PixelHeight > 0 ? bitmap.PixelHeight : 720;
            double maxStartW = Math.Max(420, Math.Min(980, availW));
            double startW = Math.Clamp(pixelW + 80, 420, maxStartW);
            double startH = Math.Clamp(
                startW * pixelH / Math.Max(1, pixelW) + 140,
                360, Math.Max(360, Math.Min(780, availH)));

            var image = new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            AutomationProperties.SetName(image, "Screenshot preview image");

            dontShowAgain = new CheckBox
            {
                Content = Localizer.T("Don't show this preview again"),
                Margin = new Thickness(0, 10, 0, 0),
            };
            AutomationProperties.SetName(dontShowAgain, Localizer.T("Don't show this preview again"));

            _previewTcs = new TaskCompletionSource<string>();
            void Finish(string result)
            {
                try { _previewTcs?.TrySetResult(result); } catch { }
            }

            var confirmButton = new Button
            {
                Content = Localizer.T("Confirm"),
                MinWidth = 110,
                Padding = new Thickness(14, 7, 14, 7),
                Background = Pal.Accent,
                Foreground = Pal.OnAccent,
            };
            AutomationProperties.SetName(confirmButton, Localizer.T("Confirm"));
            confirmButton.Click += (_, _) => Finish("confirmed");
            var retakeButton = new Button
            {
                Content = Localizer.T("Take a new screenshot"),
                MinWidth = 140,
                Padding = new Thickness(14, 7, 14, 7),
            };
            AutomationProperties.SetName(retakeButton, Localizer.T("Take a new screenshot"));
            retakeButton.Click += (_, _) => Finish("retake");
            var cancelButton = new Button
            {
                Content = Localizer.T("Cancel"),
                MinWidth = 100,
                Padding = new Thickness(14, 7, 14, 7),
            };
            AutomationProperties.SetName(cancelButton, Localizer.T("Cancel"));
            cancelButton.Click += (_, _) => Finish("cancelled");

            // Right margin leaves room for the resize grip in the
            // card's bottom-right corner.
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 28, 0),
            };
            buttons.Children.Add(retakeButton);
            buttons.Children.Add(cancelButton);
            buttons.Children.Add(confirmButton);

            var cardGrid = new Grid();
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var title = UiFactory.Text(Localizer.T("Screenshot preview"), 15, Pal.Ink, UiWeight.SemiBold);
            Grid.SetRow(title, 0);
            cardGrid.Children.Add(title);
            image.Margin = new Thickness(0, 10, 0, 0);
            Grid.SetRow(image, 1);
            cardGrid.Children.Add(image);
            Grid.SetRow(dontShowAgain, 2);
            cardGrid.Children.Add(dontShowAgain);
            Grid.SetRow(buttons, 3);
            cardGrid.Children.Add(buttons);

            var card = new Border
            {
                Background = Pal.Surface,
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Width = startW,
                Height = startH,
                Child = cardGrid,
            };

            // Bottom-right resize grip (the switcher modal's pattern):
            // dragging it resizes the card; the image re-fits.
            bool resizing = false;
            double resizeStartX = 0;
            double resizeStartY = 0;
            double resizeStartW = 0;
            double resizeStartH = 0;
            var gripMark = new TextBlock
            {
                Text = "↘",
                FontSize = 14,
                Foreground = Pal.Muted,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 5, 4),
                IsHitTestVisible = false,
            };
            var grip = new ResizeGripPanel
            {
                Width = 24,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = Pal.Transparent,
                Margin = new Thickness(0, 0, 2, 2),
            };
            grip.Children.Add(new Border { Background = Pal.Transparent });
            grip.Children.Add(gripMark);
            grip.UseResizeCursor(InputSystemCursorShape.SizeNorthwestSoutheast);
            AutomationProperties.SetName(grip, "Resize screenshot preview");
            ToolTipService.SetToolTip(grip, "Resize");
            Grid.SetRowSpan(grip, 4);
            cardGrid.Children.Add(grip);
            grip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                try { grip.CapturePointer(e.Pointer); } catch { }
                resizeStartX = e.GetCurrentPoint(RootGrid).Position.X;
                resizeStartY = e.GetCurrentPoint(RootGrid).Position.Y;
                resizeStartW = card.Width;
                resizeStartH = card.Height;
                resizing = true;
                e.Handled = true;
            };
            grip.PointerMoved += (_, e) =>
            {
                if (!resizing) return;
                double x = e.GetCurrentPoint(RootGrid).Position.X;
                double y = e.GetCurrentPoint(RootGrid).Position.Y;
                double maxW = Math.Max(340, RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth - 24 : 1600);
                double maxH = Math.Max(300, RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight - 24 : 1200);
                card.Width = Math.Clamp(resizeStartW + (x - resizeStartX), 340, maxW);
                card.Height = Math.Clamp(resizeStartH + (y - resizeStartY), 300, maxH);
                e.Handled = true;
            };
            grip.PointerReleased += (_, e) =>
            {
                if (!resizing) return;
                resizing = false;
                try { grip.ReleasePointerCapture(e.Pointer); } catch { }
                e.Handled = true;
            };
            grip.PointerCanceled += (_, _) => resizing = false;
            grip.PointerCaptureLost += (_, _) => resizing = false;

            host = new Grid();
            var backdrop = new Rectangle
            {
                Fill = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
            };
            backdrop.Tapped += (_, _) => Finish("cancelled");
            host.Children.Add(backdrop);
            host.Children.Add(card);
            Grid.SetRowSpan(host, 3);
            Grid.SetColumnSpan(host, 3);
            Canvas.SetZIndex(host, 120);
            RootGrid.Children.Add(host);

            _previewActive = true;
            try { confirmButton.Focus(FocusState.Programmatic); } catch { }
            host.DispatcherQueue?.TryEnqueue(() =>
            {
                try { confirmButton.Focus(FocusState.Programmatic); } catch { }
            });

            outcome = await _previewTcs!.Task;
            _previewActive = false;
            _previewTcs = null;
            if (dontShowAgain.IsChecked == true)
            {
                _store.Data.Settings.ShowScreenshotPreview = false;
                try { _store.Save(); } catch { }
            }
            RootGrid.Children.Remove(host);
            host = null;
        }
        catch
        {
            outcome = "cancelled";
            _previewActive = false;
            _previewTcs = null;
            try { if (host is not null) RootGrid.Children.Remove(host); } catch { }
        }
        return outcome;
    }
}
