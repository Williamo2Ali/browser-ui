using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using Material.Icons;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // Downloads page (app://downloads): full-width surface (the stack is
    // stretched by its ScrollViewer, so the content uses the whole tab
    // width minus padding — well over 90% on the 13"/15.6" targets) with
    // a "New download" button opening the IDM-style info window (the old
    // paste-link bar is gone; browser downloads open the same window
    // automatically), All/Active/Done/Failed filter chips, and two
    // download cards per row. In-progress downloads sort first, then
    // queued ("Download Later") ones — highlighted with an accent border
    // and a clear Download Now button — then paused, then finished;
    // within a group newest stays first.
    // The engine's queued state handler rebuilds this page while active
    // (never mid-click), so the filter choice lives in a field.
    private string _downloadsPageFilter = "all";

    // Cards ticked for the toolbar's "Delete selected" (session-scoped,
    // like the filter above; pruned to existing records on every build).
    private readonly HashSet<string> _downloadsPageSelected = new(StringComparer.Ordinal);

    private FrameworkElement BuildDownloadsPage()
    {
        ClearLiveDownloads(LiveSurface.Page);
        var existingIds = new HashSet<string>(_downloads.Select(d => d.Id), StringComparer.Ordinal);
        _downloadsPageSelected.RemoveWhere(id => !existingIds.Contains(id));
        var root = new StackPanel { Spacing = 0, Padding = new Thickness(24, 20, 24, 24) };
        root.Children.Add(UiFactory.Text("Downloads", 20, Pal.Ink, UiWeight.SemiBold));

        // The paste-link bar is hidden for good: manual downloads go
        // through the same IDM-style info window that browser downloads
        // open automatically (Controllers/DownloadManager/DownloadModal.cs), so this
        // page only carries the button that opens it with an empty URL.
        var headerRow = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var newDownloadBtn = UiFactory.PillButton(Pal, "New download", true, 36);
        var newDownloadContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        newDownloadContent.Children.Add(UiFactory.Icon(Glyphs.Add, 13, Pal.OnAccent));
        newDownloadContent.Children.Add(UiFactory.Text("New download", 13, Pal.OnAccent, UiWeight.Medium));
        UiFactory.DisableHitTest(newDownloadContent);
        newDownloadBtn.Content = newDownloadContent;
        AutomationProperties.SetName(newDownloadBtn, "New download");
        ToolTipService.SetToolTip(newDownloadBtn, "New download");
        newDownloadBtn.Click += (_, _) => OpenManualDownloadInfoModal();
        // Clear header counterpart to "New download": a full pill button
        // (not the small text button in the tools row below) so the way
        // to the folder the files were saved to is unmissable.
        var openFolderHeaderBtn = UiFactory.PillButton(Pal, "Open downloads folder", false, 36);
        var openFolderHeaderContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        openFolderHeaderContent.Children.Add(UiFactory.Icon(Glyphs.FolderOpen, 13, Pal.Ink));
        openFolderHeaderContent.Children.Add(UiFactory.Text("Open downloads folder", 13, Pal.Ink, UiWeight.Medium));
        UiFactory.DisableHitTest(openFolderHeaderContent);
        openFolderHeaderBtn.Content = openFolderHeaderContent;
        AutomationProperties.SetName(openFolderHeaderBtn, "Open downloads folder");
        ToolTipService.SetToolTip(openFolderHeaderBtn, "Open downloads folder");
        openFolderHeaderBtn.Click += (_, _) => OpenDownloadsFolder();
        var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        headerButtons.Children.Add(openFolderHeaderBtn);
        headerButtons.Children.Add(newDownloadBtn);
        Grid.SetColumn(headerButtons, 1);
        headerRow.Children.Add(headerButtons);
        root.Children.Add(headerRow);

        // Filter chips: the user shows All / Active / Done / Failed.
        // The click only records the choice; the queued surface refresh
        // rebuilds the page after the click dispatch has finished.
        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 14, 0, 0) };
        foreach (string key in new[] { "all", "active", "done", "failed" })
        {
            bool selected = key == _downloadsPageFilter;
            var chipLabel = new TextBlock
            {
                Text = DownloadsPageFilterLabel(key),
                FontSize = 12,
                IsHitTestVisible = false,
                Foreground = selected ? Pal.OnAccent : Pal.Ink,
            };
            var chip = new Button
            {
                Content = chipLabel,
                FontSize = 12,
                Padding = new Thickness(12, 5, 12, 5),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(0),
                Background = selected ? Pal.Accent : Pal.Omnibox,
                Foreground = selected ? Pal.OnAccent : Pal.Ink,
            };
            AutomationProperties.SetName(chip, DownloadsPageFilterLabel(key));
            string capturedKey = key;
            chip.Click += (_, _) =>
            {
                _downloadsPageFilter = capturedKey;
                DeferRefreshDownloadSurfaces();
            };
            chips.Children.Add(chip);
        }
        root.Children.Add(chips);

        var ordered = _downloads
            .OrderBy(d => d.State switch
            {
                "inProgress" => 0,
                "queued" => 1,
                "paused" => 2,
                "completed" => 3,
                _ => 4,
            })
            .Where(d => _downloadsPageFilter switch
            {
                "active" => d.State is "inProgress" or "paused" or "queued",
                "done" => d.State == "completed",
                "failed" => d.State is "cancelled" or "interrupted",
                _ => true,
            })
            .ToList();

        // Bulk-action bar (mirrors the Bookmarks page): Select all ticks
        // the currently listed (filtered) cards, "N selected" counts the
        // ticks, and the buttons open the downloads folder or delete the
        // selection / everything after a confirmation. Tick handlers only
        // record the choice and defer the rebuild out of the click.
        int selectedCount = _downloadsPageSelected.Count;
        int listedSelected = ordered.Count(d => _downloadsPageSelected.Contains(d.Id));

        var selectAllCheck = BmMakeCheckBox("Select all");
        selectAllCheck.IsChecked = ordered.Count == 0 || listedSelected == 0 ? false
            : listedSelected == ordered.Count ? true : null;
        selectAllCheck.IsEnabled = ordered.Count > 0;
        selectAllCheck.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(selectAllCheck, "Select all listed downloads");
        ToolTipService.SetToolTip(selectAllCheck, "Select or clear every download listed on this page");
        selectAllCheck.Checked += (_, _) =>
        {
            foreach (var d in ordered) _downloadsPageSelected.Add(d.Id);
            DeferRefreshDownloadSurfaces();
        };
        selectAllCheck.Unchecked += (_, _) =>
        {
            foreach (var d in ordered) _downloadsPageSelected.Remove(d.Id);
            DeferRefreshDownloadSurfaces();
        };

        var selectionCountText = UiFactory.Text(Localizer.F("{0} selected", selectedCount), 12, Pal.Muted);
        selectionCountText.VerticalAlignment = VerticalAlignment.Center;
        selectionCountText.Visibility = selectedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        var openFolderBtn = SmallTextButton(Glyphs.FolderOpen, "Open downloads folder", Pal.StrongText);
        AutomationProperties.SetName(openFolderBtn, "Open downloads folder");
        ToolTipService.SetToolTip(openFolderBtn, "Open downloads folder");
        openFolderBtn.Click += (_, _) => OpenDownloadsFolder();

        var deleteSelectedBtn = SmallTextButton(Glyphs.Delete, "Delete selected", Pal.Danger);
        AutomationProperties.SetName(deleteSelectedBtn, "Delete selected downloads");
        ToolTipService.SetToolTip(deleteSelectedBtn, "Delete selected downloads");
        deleteSelectedBtn.IsEnabled = selectedCount > 0;
        deleteSelectedBtn.Opacity = selectedCount > 0 ? 1 : 0.4;
        deleteSelectedBtn.Click += (_, _) => ConfirmDeleteDownloads(
            _downloads.Where(d => _downloadsPageSelected.Contains(d.Id)).ToList(), all: false);

        var deleteAllBtn = SmallTextButton(Glyphs.Delete, "Delete all", Pal.Danger);
        AutomationProperties.SetName(deleteAllBtn, "Delete all downloads");
        ToolTipService.SetToolTip(deleteAllBtn, "Delete all downloads");
        deleteAllBtn.IsEnabled = _downloads.Count > 0;
        deleteAllBtn.Opacity = _downloads.Count > 0 ? 1 : 0.4;
        deleteAllBtn.Click += (_, _) => ConfirmDeleteDownloads(_downloads.ToList(), all: true);

        var toolsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        toolsRow.Children.Add(selectAllCheck);
        toolsRow.Children.Add(selectionCountText);
        toolsRow.Children.Add(openFolderBtn);
        toolsRow.Children.Add(deleteSelectedBtn);
        toolsRow.Children.Add(deleteAllBtn);
        root.Children.Add(toolsRow);

        if (_downloads.Count == 0)
        {
            var empty = UiFactory.Text("No downloads yet.", 13, Pal.Muted);
            empty.Margin = new Thickness(0, 24, 0, 0);
            root.Children.Add(empty);
        }
        else if (ordered.Count == 0)
        {
            var empty = UiFactory.Text("No downloads match.", 13, Pal.Muted);
            empty.Margin = new Thickness(0, 24, 0, 0);
            root.Children.Add(empty);
        }
        else
        {
            // Exactly two cards per row, stretching to the full width.
            var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12, Margin = new Thickness(0, 16, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < ordered.Count; i += 2)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < ordered.Count; i++)
            {
                var card = BuildDownloadCard(ordered[i]);
                Grid.SetRow(card, i / 2);
                Grid.SetColumn(card, i % 2);
                grid.Children.Add(card);
            }
            root.Children.Add(grid);
        }
        // No PageScroll max-width cap here: the stretched stack takes
        // the full tab width (minus its padding) at any window size.
        var scroll = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        return PageShell(scroll);
    }

    private string DownloadsPageFilterLabel(string key) => key switch
    {
        "active" => $"Active {_downloads.Count(d => d.State is "inProgress" or "paused" or "queued")}",
        "done" => $"Done {_downloads.Count(d => d.State == "completed")}",
        "failed" => $"Failed {_downloads.Count(d => d.State is "cancelled" or "interrupted")}",
        _ => $"All {_downloads.Count}",
    };

    // Confirmation modal before deleting downloads (selected or all),
    // mirroring the Bookmarks page: nothing is removed until confirmed.
    // Each record goes through DeleteDownload, so running downloads are
    // cancelled and their files deleted from disk exactly like the
    // per-card Delete button.
    private void ConfirmDeleteDownloads(List<DownloadRecord> doomed, bool all)
    {
        if (doomed.Count == 0) return;
        string title = all ? "Delete all downloads" : "Delete selected downloads";
        string subtitle = $"{doomed.Count} downloads";
        string message = all
            ? "All downloads are removed from the list and their files are deleted from disk. This cannot be undone."
            : "The selected downloads are removed from the list and their files are deleted from disk. This cannot be undone.";

        var root = new StackPanel { Spacing = 12, Padding = new Thickness(24) };
        root.Children.Add(OverlayHeader(title, subtitle, CloseOverlay));
        var body = UiFactory.Text(message, 13, Pal.Ink);
        body.TextWrapping = TextWrapping.Wrap;
        body.IsHitTestVisible = true;
        root.Children.Add(body);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 36);
        cancelBtn.Click += (_, _) => CloseOverlay();
        buttons.Children.Add(cancelBtn);
        var submitBtn = UiFactory.PillButton(Pal, "Delete", true, 36);
        submitBtn.Click += (_, _) =>
        {
            foreach (var rec in doomed.ToList())
            {
                _downloadsPageSelected.Remove(rec.Id);
                DeleteDownload(rec);
            }
            CloseOverlay();
        };
        buttons.Children.Add(submitBtn);
        root.Children.Add(buttons);

        OpenOverlay("downloads-delete", OverlayCard(root, OverlayWidth(448)));
    }

    private Border BuildDownloadCard(DownloadRecord d)
    {
        var captured = d;
        // Stretched card body (the grid cell gives it the column width).
        // Nothing in here disables hit testing: the action buttons must
        // stay clickable, and they are always visible (no hover reveal).
        var body = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Stretch };

        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (d.State == "queued")
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Selection tick for the toolbar's Delete selected (same flat
        // checkbox as the Bookmarks page). The rebuild is deferred out
        // of the click, like the filter chips above.
        var selectCheck = BmMakeCheckBox(null);
        selectCheck.IsChecked = _downloadsPageSelected.Contains(d.Id);
        selectCheck.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(selectCheck, $"Select {d.FileName}");
        ToolTipService.SetToolTip(selectCheck, d.FileName);
        selectCheck.Checked += (_, _) =>
        {
            _downloadsPageSelected.Add(captured.Id);
            DeferRefreshDownloadSurfaces();
        };
        selectCheck.Unchecked += (_, _) =>
        {
            _downloadsPageSelected.Remove(captured.Id);
            DeferRefreshDownloadSurfaces();
        };
        Grid.SetColumn(selectCheck, 0);
        head.Children.Add(selectCheck);
        var icon = UiFactory.Icon(Glyphs.Download, 20, Pal.Muted);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 1);
        head.Children.Add(icon);

        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(UiFactory.Text(d.FileName, 15, Pal.Ink, UiWeight.SemiBold, trim: true));
        // One status line carries percent + size + speed + ETA; the full
        // text is the tooltip when the card is narrow (13" screens). A
        // finished download reads "Downloaded successfully" in the
        // success green so completion is unmistakable at a glance.
        var state = UiFactory.Text(DownloadStatusText(d), 12,
            d.State == "completed" && File.Exists(d.ResultFilePath) ? Pal.Success : Pal.Muted, trim: true);
        ToolTipService.SetToolTip(state, DownloadStatusText(d));
        texts.Children.Add(state);
        Grid.SetColumn(texts, 2);
        head.Children.Add(texts);
        // Queued ("Download Later") cards carry a badge so they stand
        // apart from running downloads at a glance (the accent border
        // below does the rest).
        if (d.State == "queued")
        {
            var badge = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 3),
                Background = Pal.Accent,
                VerticalAlignment = VerticalAlignment.Center,
                Child = UiFactory.Text("Download later", 10, Pal.OnAccent, UiWeight.SemiBold),
            };
            Grid.SetColumn(badge, 3);
            head.Children.Add(badge);
        }
        body.Children.Add(head);

        // Full-width progress bar with a live percentage beside it for
        // active downloads: determinate whenever the fraction is known
        // (stored, or derived from bytes/total), indeterminate only
        // while an in-progress size is still unknown. The registered
        // bar + percent + status are ticked in place by
        // UpdateLiveDownload; the track uses LineSoft so it stays
        // visible against the card surface.
        ProgressBar? bar = null;
        TextBlock? percent = null;
        if (d.State is "inProgress" or "paused")
        {
            double? prog = EffectiveProgress(d);
            var progRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            progRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = prog is { } p ? p * 100 : 0,
                IsIndeterminate = d.State == "inProgress" && prog is null,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Pal.Accent,
                Background = Pal.LineSoft,
            };
            Grid.SetColumn(bar, 0);
            progRow.Children.Add(bar);
            percent = UiFactory.Text(prog is { } pc ? $"{Math.Round(pc * 100)}%" : "", 12, Pal.Muted);
            percent.Width = 44;
            percent.TextAlignment = TextAlignment.Right;
            percent.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(percent, 1);
            progRow.Children.Add(percent);
            body.Children.Add(progRow);
        }

        // Always-visible actions for every state (completed and paused
        // cards also carry Delete now). Each click talks to the engine
        // or the shell directly; state changes rebuild this page from
        // the engine's queued handler, never mid-click.
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
        void AddAction(MaterialIconKind glyph, string label, Brush fg, Action onClick)
        {
            var button = SmallTextButton(glyph, label, fg);
            button.Click += (_, _) => onClick();
            actions.Children.Add(button);
        }
        if (d.State == "inProgress")
        {
            AddAction(Glyphs.Pause, "Pause", Pal.StrongText, () => PauseDownload(captured));
            AddAction(Glyphs.Close, "Cancel", Pal.Danger, () => CancelDownload(captured));
        }
        else if (d.State == "queued")
        {
            // The one clear call to action on a queued card: a solid
            // accent "Download Now" pill (starts the engine and opens
            // the progress window) beside the usual Delete.
            var nowBtn = UiFactory.PillButton(Pal, "Download Now", true, 32);
            AutomationProperties.SetName(nowBtn, "Download Now");
            ToolTipService.SetToolTip(nowBtn, "Download Now");
            nowBtn.Click += (_, _) => StartQueuedDownload(captured);
            actions.Children.Add(nowBtn);
            AddAction(Glyphs.Delete, "Delete", Pal.Danger, () => DeleteDownload(captured));
        }
        else if (d.State == "paused")
        {
            AddAction(Glyphs.Play, "Resume", Pal.StrongText, () => ResumeDownload(captured));
            AddAction(Glyphs.Close, "Cancel", Pal.Danger, () => CancelDownload(captured));
            AddAction(Glyphs.Delete, "Delete", Pal.Danger, () => DeleteDownload(captured));
        }
        else if (d.State == "completed")
        {
            AddAction(Glyphs.Open, "Open file", Pal.StrongText, () => _ = OpenDownloadedFileGuardedAsync(captured));
            AddAction(Glyphs.FolderOpen, "Open folder", Pal.StrongText, () => OpenDownloadFolder(captured));
            AddAction(Glyphs.Delete, "Delete", Pal.Danger, () => DeleteDownload(captured));
        }
        else
        {
            if (IsHttpUrl(d.Url))
                AddAction(Glyphs.Refresh, "Retry", Pal.StrongText, () => RetryDownload(captured));
            AddAction(Glyphs.Delete, "Delete", Pal.Danger, () => DeleteDownload(captured));
        }
        body.Children.Add(actions);

        if (d.State == "completed" && !string.IsNullOrWhiteSpace(DownloadScanLabel(d)))
        {
            var scanLabel = UiFactory.Text(DownloadScanLabel(d), 11,
                d.ScanStatus == "infected" ? Pal.Danger : Pal.Muted, trim: true);
            AutomationProperties.SetName(scanLabel, $"Scan status for {d.FileName}");
            body.Children.Add(scanLabel);
        }

        var card = new Border
        {
            Background = Pal.Surface,
            // Queued downloads get a distinct accent frame so a deferred
            // download is unmistakable among running/finished ones.
            BorderBrush = d.State == "queued" ? Pal.Accent : Pal.LineSoft,
            BorderThickness = new Thickness(d.State == "queued" ? 2 : 1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(16, 14, 16, 14),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = body,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, d.FileName);
        ToolTipService.SetToolTip(card, d.FileName);
        RegisterLiveDownload(d.Id, LiveSurface.Page, bar, state, percent);
        return card;
    }
}
