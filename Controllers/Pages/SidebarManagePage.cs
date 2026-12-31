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

// Sidebar management page (app://sidebar), opened from the Chrome
// menu ("Manage sidebar") and from Settings. Everything here feeds
// the strip in Controllers/SideBar.cs:
//   * the built-in buttons (predefined in code) can be shown/hidden —
//     the choice persists in global.db (global_sidebar_builtins) and
//     the app icon always stays pinned;
//   * custom buttons are added/edited/removed/reordered like the sites
//     on the other management pages (global_sidebar_buttons): a name, an
//     action (a website opened in a tab, an internal page, or one of the
//     built-in panels) and an icon. For a website the icon source
//     "Auto" pulls the site's own favicon (Services/SiteFaviconFetcher)
//     and stores it; the Material icon is then only the fallback. The
//     icon can instead be a chosen Material glyph, a picked image file,
//     or the button name's initial on a colored tile.
public sealed partial class MainWindow
{
    private static readonly string[] SidebarCustomIconChoices =
        { "Web", "Star", "Home", "Magnify", "Bookmark", "ViewGrid", "Forum", "AutoAwesome",
          "Database", "CodeBraces", "Palette", "Brush", "Briefcase", "AccountMultiple", "Cog",
          "Download", "History", "MusicNote", "Camera", "Chat", "Send", "Play", "Cloud", "Fire" };

    private static readonly (string Kind, string Label)[] SidebarPageChoices =
    {
        ("home", "Home"), ("history", "History"), ("bookmarks", "Bookmarks"),
        ("settings", "Settings"), ("apps", "All apps"), ("social", "Social media"),
        ("ai", "AI apps"), ("backend", "Back-end"), ("developer", "Developer"),
        ("design", "Design"), ("jobs", "Jobs"), ("mysites", "My sites"), ("downloads", "Downloads"),
        ("wkeepass", "WKeepass"), ("tabs", "All tabs"), ("sidebar", "Manage sidebar"), ("devtools", "Developer tools"),
    };

    private static readonly (string Kind, string Label)[] SidebarPanelChoices =
    {
        ("bookmarks", "Bookmarks panel"), ("apps", "Apps panel"), ("social", "Social media panel"),
        ("ai", "AI apps panel"), ("backend", "Back-end panel"), ("developer", "Developer panel"),
        ("design", "Design panel"), ("jobs", "Jobs panel"),
    };

    private FrameworkElement BuildSidebarManagePage(Account account)
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        var root = new StackPanel { Spacing = 0 };

        /* ------------------------------------------------------------ helpers */
        ComboBox MakeCombo(IEnumerable<string> items, string automationName)
        {
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                BorderBrush = Pal.Line,
            };
            foreach (var item in items) combo.Items.Add(item);
            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
            AutomationProperties.SetName(combo, automationName);
            return combo;
        }

        StackPanel ComboField(string label, ComboBox combo)
        {
            var field = new StackPanel { Spacing = 4 };
            field.Children.Add(UiFactory.Text(Localizer.T(label), 12, Pal.Muted, UiWeight.Medium));
            field.Children.Add(combo);
            return field;
        }

        // Empty color text keeps the fallback; a bare 6-digit hex gets
        // its '#'. Anything else is rejected (caller flags the box).
        static bool TryParseSidebarColor(string text, string fallback, out string color)
        {
            color = text.Trim();
            if (color.Length == 0) { color = fallback; return true; }
            if (!color.StartsWith('#') && color.Length == 6) color = "#" + color;
            return color.Length == 7 && color.StartsWith('#') &&
                   int.TryParse(color[1..], System.Globalization.NumberStyles.HexNumber, null, out _);
        }

        void FlagInvalid(TextBox box)
        {
            box.BorderBrush = Pal.Brush("#B3261E");
            box.Focus(FocusState.Programmatic);
        }

        FrameworkElement PreviewTile(SidebarButtonEntry entry)
        {
            var content = SidebarButtonContent(entry);
            content.HorizontalAlignment = HorizontalAlignment.Center;
            content.VerticalAlignment = VerticalAlignment.Center;
            return new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Background = Pal.Hover,
                Child = content,
            };
        }

        string TargetDescription(SidebarButtonEntry entry) => entry.ActionKind switch
        {
            "page" => $"app://{entry.Target}",
            "panel" => Localizer.T(SidebarPanelChoices.FirstOrDefault(p => p.Kind == entry.Target).Label ?? entry.Target),
            _ => ServiceCatalog.HostOf(entry.Target),
        };

        string SlugOf(string name)
        {
            var slug = new System.Text.StringBuilder();
            foreach (char ch in name.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) slug.Append(ch);
                else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
            }
            string text = slug.ToString().Trim('-');
            return text.Length == 0 ? "button" : text;
        }

        /* ------------------------------------------------------------ Page header */
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text(Localizer.T("Manage sidebar"), 24, Pal.Ink, UiWeight.SemiBold));
        var chipsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titles.Children.Add(chipsHost);
        header.Children.Add(titles);
        root.Children.Add(header);
        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 20, 0, 0) });

        var hint = UiFactory.Text(Localizer.T(
            "Choose which buttons appear in the sidebar, and add your own buttons: website shortcuts (their own site icon is fetched automatically), internal pages or panels, with a custom name and icon. The app icon at the top always stays."), 12, Pal.Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 16, 0, 0);
        root.Children.Add(hint);

        /* ------------------------------------------------------------ Add-button form */
        var nameBox = new AppTextBox { PlaceholderText = Localizer.T("e.g. My dashboard") };
        var urlBox = new AppTextBox { PlaceholderText = "https://…" };
        var colorBox = new AppTextBox { PlaceholderText = "#5B3DF5" };
        var actionCombo = MakeCombo(new[] { Localizer.T("Website"), Localizer.T("Internal page"), Localizer.T("Panel") }, "Button action");
        var pageCombo = MakeCombo(SidebarPageChoices.Select(p => Localizer.T(p.Label)), "Internal page");
        var panelCombo = MakeCombo(SidebarPanelChoices.Select(p => Localizer.T(p.Label)), "Panel");
        var iconModeCombo = MakeCombo(new[]
        {
            Localizer.T("Auto (site favicon)"), Localizer.T("Material icon"),
            Localizer.T("Image file"), Localizer.T("Letter tile"),
        }, "Icon source");
        var iconCombo = MakeCombo(SidebarCustomIconChoices, "Button icon");
        var materialLabel = UiFactory.Text(Localizer.T("Fallback icon"), 12, Pal.Muted, UiWeight.Medium);

        var urlField = UiFactory.Field(Pal, Localizer.T("Site URL"), urlBox);
        var pageField = ComboField("Internal page", pageCombo);
        var panelField = ComboField("Panel", panelCombo);
        var iconModeField = ComboField("Icon source", iconModeCombo);
        var materialField = new StackPanel { Spacing = 4 };
        materialField.Children.Add(materialLabel);
        materialField.Children.Add(iconCombo);
        var colorField = UiFactory.Field(Pal, Localizer.T("Tile color (hex, for the letter icon)"), colorBox);

        byte[]? chosenImageBytes = null;
        var imageNameText = UiFactory.Text(Localizer.T("No image chosen"), 12, Pal.Muted);
        var chooseImageBtn = UiFactory.PillButton(Pal, Localizer.T("Choose image\u2026"), false, 36);
        AutomationProperties.SetName(chooseImageBtn, "Choose image\u2026");
        var imageRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        imageRow.Children.Add(chooseImageBtn);
        imageRow.Children.Add(imageNameText);
        var imageField = new StackPanel { Spacing = 4 };
        imageField.Children.Add(UiFactory.Text(Localizer.T("Button image"), 12, Pal.Muted, UiWeight.Medium));
        imageField.Children.Add(imageRow);

        var formStatus = UiFactory.Text("", 12, Pal.Muted);
        formStatus.TextWrapping = TextWrapping.Wrap;
        void SetFormStatus(string text, bool error = false)
        {
            formStatus.Text = text;
            formStatus.Foreground = error ? Pal.Danger : Pal.Muted;
        }

        var previewHost = new Grid();
        var previewTile = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(10),
            Background = Pal.Hover,
            Child = previewHost,
        };
        var previewRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        previewRow.Children.Add(previewTile);
        var previewHint = UiFactory.Text(Localizer.T("Preview — exactly how the button will look in the sidebar"), 12, Pal.Muted);
        previewHint.VerticalAlignment = VerticalAlignment.Center;
        previewRow.Children.Add(previewHint);

        var addBtn = BmMakeButton(true, false, UiFactory.Icon(Glyphs.Add, 14, white), Localizer.T("Add custom button"), 38,
            "Add custom sidebar button", () => { });

        var formFields = new StackPanel { Spacing = 12 };
        formFields.Children.Add(UiFactory.Field(Pal, Localizer.T("Button name"), nameBox));
        formFields.Children.Add(ComboField("Action", actionCombo));
        formFields.Children.Add(urlField);
        formFields.Children.Add(pageField);
        formFields.Children.Add(panelField);
        var iconRow = new Grid { ColumnSpacing = 12 };
        iconRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        iconRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        iconRow.Children.Add(iconModeField);
        Grid.SetColumn(materialField, 1);
        iconRow.Children.Add(materialField);
        formFields.Children.Add(iconRow);
        formFields.Children.Add(colorField);
        formFields.Children.Add(imageField);
        formFields.Children.Add(previewRow);
        formFields.Children.Add(formStatus);
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        addRow.Children.Add(addBtn);
        formFields.Children.Add(addRow);

        var formHeading = UiFactory.Text(Localizer.T("Add custom button"), 13, Pal.Muted, UiWeight.SemiBold);
        formHeading.Margin = new Thickness(0, 20, 0, 8);
        root.Children.Add(formHeading);
        var formCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Surface,
            Padding = new Thickness(16, 14, 16, 14),
            Child = formFields,
        };
        root.Children.Add(formCard);

        // Which form rows are relevant right now: the target row follows
        // the action, the icon rows follow the icon source (the Material
        // combo is the fallback icon in Auto mode).
        void RefreshFormRows()
        {
            int action = Math.Clamp(actionCombo.SelectedIndex, 0, 2);
            urlField.Visibility = action == 0 ? Visibility.Visible : Visibility.Collapsed;
            pageField.Visibility = action == 1 ? Visibility.Visible : Visibility.Collapsed;
            panelField.Visibility = action == 2 ? Visibility.Visible : Visibility.Collapsed;
            int mode = Math.Clamp(iconModeCombo.SelectedIndex, 0, 3);
            materialField.Visibility = mode is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
            materialLabel.Text = Localizer.T(mode == 0 ? "Fallback icon" : "Material icon");
            colorField.Visibility = mode == 3 ? Visibility.Visible : Visibility.Collapsed;
            imageField.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshPreview()
        {
            int action = Math.Clamp(actionCombo.SelectedIndex, 0, 2);
            int mode = Math.Clamp(iconModeCombo.SelectedIndex, 0, 3);
            string modeName = mode switch { 0 => "auto", 1 => "material", 2 => "image", _ => "letter" };
            string name = string.IsNullOrWhiteSpace(nameBox.Text) ? "Button" : nameBox.Text.Trim();
            string color = colorBox.Text.Trim();
            if (color.Length != 7 || !color.StartsWith('#')) color = "#5B3DF5";
            var draft = new SidebarButtonEntry
            {
                Label = name,
                IconMode = modeName,
                Icon = SidebarCustomIconChoices[Math.Clamp(iconCombo.SelectedIndex, 0, SidebarCustomIconChoices.Length - 1)],
                Color = color,
                IconImageBase64 = mode == 2 && chosenImageBytes is { Length: > 0 }
                    ? Convert.ToBase64String(chosenImageBytes)
                    : null,
            };
            previewHost.Children.Clear();

            // Auto + website: try the site's own favicon right away (the
            // same remote fetch the bookmarks panel tiles use); the
            // chosen fallback icon shows until (unless) it loads.
            if (mode == 0 && action == 0 &&
                Uri.TryCreate(urlBox.Text.Trim(), UriKind.Absolute, out var uri) &&
                !string.IsNullOrEmpty(uri.Host))
            {
                var fallback = SidebarButtonContent(draft);
                fallback.HorizontalAlignment = HorizontalAlignment.Center;
                fallback.VerticalAlignment = VerticalAlignment.Center;
                previewHost.Children.Add(fallback);
                var favicon = new BitmapImage
                {
                    UriSource = new Uri(
                        $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(uri.Host)}&sz=64"),
                    DecodePixelWidth = 32,
                };
                var faviconImage = new Image
                {
                    Source = favicon,
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0,
                    IsHitTestVisible = false,
                };
                favicon.ImageOpened += (_, _) =>
                {
                    fallback.Visibility = Visibility.Collapsed;
                    faviconImage.Opacity = 1;
                };
                favicon.ImageFailed += (_, _) => faviconImage.Visibility = Visibility.Collapsed;
                previewHost.Children.Add(faviconImage);
                return;
            }

            var content = SidebarButtonContent(draft);
            content.HorizontalAlignment = HorizontalAlignment.Center;
            content.VerticalAlignment = VerticalAlignment.Center;
            previewHost.Children.Add(content);
        }

        void RefreshForm() { RefreshFormRows(); RefreshPreview(); }
        actionCombo.SelectionChanged += (_, _) => RefreshForm();
        iconModeCombo.SelectionChanged += (_, _) => RefreshForm();
        pageCombo.SelectionChanged += (_, _) => RefreshForm();
        panelCombo.SelectionChanged += (_, _) => RefreshForm();
        iconCombo.SelectionChanged += (_, _) => RefreshPreview();
        nameBox.TextChanged += (_, _) => RefreshPreview();
        urlBox.TextChanged += (_, _) => RefreshPreview();
        colorBox.TextChanged += (_, _) => RefreshPreview();

        async Task<byte[]?> PickImageBytesAsync()
        {
            var file = await PickImageFileAsync();
            if (file is null) return null;
            try
            {
                using var stream = await file.OpenReadAsync();
                if (stream.Size > 512 * 1024) return null;
                using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
                await reader.LoadAsync((uint)stream.Size);
                var bytes = new byte[(int)stream.Size];
                reader.ReadBytes(bytes);
                imageNameText.Text = bytes.Length > 0 ? file.Name : Localizer.T("No image chosen");
                return bytes.Length > 0 ? bytes : null;
            }
            catch
            {
                SetFormStatus(Localizer.T("Could not read that picture."), error: true);
                return null;
            }
        }

        chooseImageBtn.Click += async (_, _) =>
        {
            var bytes = await PickImageBytesAsync();
            if (bytes is null) return;
            chosenImageBytes = bytes;
            if (iconModeCombo.SelectedIndex != 2) iconModeCombo.SelectedIndex = 2;
            else RefreshPreview();
        };

        /* ------------------------------------------------------------ Lists */
        var builtinHost = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var customHost = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var builtinHeading = UiFactory.Text(Localizer.T("Built-in buttons"), 13, Pal.Muted, UiWeight.SemiBold);
        builtinHeading.Margin = new Thickness(0, 20, 0, 0);
        root.Children.Add(builtinHeading);
        root.Children.Add(builtinHost);
        var customHeading = UiFactory.Text(Localizer.T("Custom buttons"), 13, Pal.Muted, UiWeight.SemiBold);
        customHeading.Margin = new Thickness(0, 20, 0, 0);
        root.Children.Add(customHeading);
        root.Children.Add(customHost);

        var editingIds = new HashSet<string>(StringComparer.Ordinal);

        // Custom button whose inline projects editor is open on this
        // page (at most one; closed only by the editor's Close button).
        string? projectsOpenButtonId = null;

        List<SidebarButtonEntry> SortedCustom() => _store.Data.SidebarButtons
            .OrderBy(b => b.SortOrder).ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase).ToList();

        FrameworkElement BuiltinRow(BuiltinSidebarDef def)
        {
            var tileIcon = UiFactory.Icon(def.Glyph, 20, Pal.StrongText);
            tileIcon.HorizontalAlignment = HorizontalAlignment.Center;
            tileIcon.VerticalAlignment = VerticalAlignment.Center;
            var tile = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Background = Pal.Hover,
                VerticalAlignment = VerticalAlignment.Center,
                Child = tileIcon,
            };

            var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(UiFactory.Text(Localizer.T(def.Label), 14, Pal.Ink, UiWeight.SemiBold, trim: true));
            texts.Children.Add(UiFactory.Text(Localizer.T(def.Description), 11, Pal.Muted, trim: true));

            var showCheck = new CheckBox
            {
                IsChecked = IsBuiltinSidebarVisible(def.Id),
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 0,
            };
            AutomationProperties.SetName(showCheck, Localizer.F("Show {0}", Localizer.T(def.Label)));
            ToolTipService.SetToolTip(showCheck, Localizer.F("Show or hide {0}", Localizer.T(def.Label)));
            void OnBuiltinToggled()
            {
                SetBuiltinSidebarVisible(def.Id, showCheck.IsChecked == true);
                _store.Save();
                ApplySidebarVisibility();
                RebuildChips();
            }
            showCheck.Checked += (_, _) => OnBuiltinToggled();
            showCheck.Unchecked += (_, _) => OnBuiltinToggled();
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            actions.Children.Add(showCheck);

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(tile);
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);
            Grid.SetColumn(actions, 2);
            row.Children.Add(actions);

            var surface = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Background = Pal.Surface,
                Padding = new Thickness(12, 10, 12, 10),
                Child = row,
            };
            AutomationProperties.SetName(surface, Localizer.T(def.Label));
            return surface;
        }

        FrameworkElement CustomRow(SidebarButtonEntry entry, int index, int count)
        {
            var captured = entry;
            string label = captured.Label;
            var tile = PreviewTile(captured);
            tile.VerticalAlignment = VerticalAlignment.Center;

            FrameworkElement middle;
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };

            actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Open, 14, Pal.Accent), null, 30,
                Localizer.F("Launch {0}", label), () => InvokeCustomSidebarButton(captured.Id)));

            if (editingIds.Contains(captured.Id))
            {
                var editNameBox = new AppTextBox { Text = label, MinHeight = 36 };
                AutomationProperties.SetName(editNameBox, Localizer.F("New name for {0}", label));
                var editUrlBox = new AppTextBox { Text = captured.Target, MinHeight = 36 };
                AutomationProperties.SetName(editUrlBox, Localizer.F("New URL for {0}", label));
                var editColorBox = new AppTextBox { Text = captured.Color, MinHeight = 36 };
                AutomationProperties.SetName(editColorBox, Localizer.F("New tile color for {0}", label));
                var editActionCombo = MakeCombo(new[] { Localizer.T("Website"), Localizer.T("Internal page"), Localizer.T("Panel") }, "Button action");
                editActionCombo.SelectedIndex = captured.ActionKind switch { "page" => 1, "panel" => 2, _ => 0 };
                var editPageCombo = MakeCombo(SidebarPageChoices.Select(p => Localizer.T(p.Label)), "Internal page");
                int pageIndex = Array.FindIndex(SidebarPageChoices, p => p.Kind == captured.Target);
                if (pageIndex >= 0) editPageCombo.SelectedIndex = pageIndex;
                var editPanelCombo = MakeCombo(SidebarPanelChoices.Select(p => Localizer.T(p.Label)), "Panel");
                int panelIndex = Array.FindIndex(SidebarPanelChoices, p => p.Kind == captured.Target);
                if (panelIndex >= 0) editPanelCombo.SelectedIndex = panelIndex;
                var editModeCombo = MakeCombo(new[]
                {
                    Localizer.T("Auto (site favicon)"), Localizer.T("Material icon"),
                    Localizer.T("Image file"), Localizer.T("Letter tile"),
                }, "Icon source");
                editModeCombo.SelectedIndex = captured.IconMode switch { "material" => 1, "image" => 2, "letter" => 3, _ => 0 };
                var editIconCombo = MakeCombo(SidebarCustomIconChoices, "Button icon");
                int iconIndex = Array.IndexOf(SidebarCustomIconChoices, captured.Icon);
                if (iconIndex >= 0) editIconCombo.SelectedIndex = iconIndex;

                var editUrlField = UiFactory.Field(Pal, Localizer.T("Site URL"), editUrlBox);
                var editPageField = ComboField("Internal page", editPageCombo);
                var editPanelField = ComboField("Panel", editPanelCombo);
                var editMaterialField = ComboField("Material icon", editIconCombo);
                var editColorField = UiFactory.Field(Pal, Localizer.T("Tile color (hex, for the letter icon)"), editColorBox);

                byte[]? editImageBytes = null;
                var editImageName = UiFactory.Text(
                    captured.IconMode == "image" && !string.IsNullOrWhiteSpace(captured.IconImageBase64)
                        ? Localizer.T("Current image")
                        : Localizer.T("No image chosen"), 12, Pal.Muted);
                var editChooseBtn = UiFactory.PillButton(Pal, Localizer.T("Choose image\u2026"), false, 32);
                AutomationProperties.SetName(editChooseBtn, "Choose image\u2026");
                var editImageField = new StackPanel { Spacing = 4 };
                editImageField.Children.Add(UiFactory.Text(Localizer.T("Button image"), 12, Pal.Muted, UiWeight.Medium));
                var editImageRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                editImageRow.Children.Add(editChooseBtn);
                editImageRow.Children.Add(editImageName);
                editImageField.Children.Add(editImageRow);

                var editStatus = UiFactory.Text("", 12, Pal.Danger);
                editStatus.TextWrapping = TextWrapping.Wrap;

                void RefreshEditRows()
                {
                    int action = Math.Clamp(editActionCombo.SelectedIndex, 0, 2);
                    editUrlField.Visibility = action == 0 ? Visibility.Visible : Visibility.Collapsed;
                    editPageField.Visibility = action == 1 ? Visibility.Visible : Visibility.Collapsed;
                    editPanelField.Visibility = action == 2 ? Visibility.Visible : Visibility.Collapsed;
                    int mode = Math.Clamp(editModeCombo.SelectedIndex, 0, 3);
                    editMaterialField.Visibility = mode is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
                    editColorField.Visibility = mode == 3 ? Visibility.Visible : Visibility.Collapsed;
                    editImageField.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
                }
                editActionCombo.SelectionChanged += (_, _) => RefreshEditRows();
                editModeCombo.SelectionChanged += (_, _) => RefreshEditRows();
                RefreshEditRows();

                editChooseBtn.Click += async (_, _) =>
                {
                    var file = await PickImageFileAsync();
                    if (file is null) return;
                    try
                    {
                        using var stream = await file.OpenReadAsync();
                        if (stream.Size > 512 * 1024)
                        {
                            editStatus.Text = Localizer.T("That image is too large (maximum 512 KB).");
                            return;
                        }
                        using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
                        await reader.LoadAsync((uint)stream.Size);
                        var bytes = new byte[(int)stream.Size];
                        reader.ReadBytes(bytes);
                        if (bytes.Length == 0) return;
                        editImageBytes = bytes;
                        editImageName.Text = file.Name;
                        editStatus.Text = "";
                        if (editModeCombo.SelectedIndex != 2) editModeCombo.SelectedIndex = 2;
                    }
                    catch
                    {
                        editStatus.Text = Localizer.T("Could not read that picture.");
                    }
                };

                var editFields = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                editFields.Children.Add(UiFactory.Field(Pal, Localizer.T("Button name"), editNameBox));
                editFields.Children.Add(ComboField("Action", editActionCombo));
                editFields.Children.Add(editUrlField);
                editFields.Children.Add(editPageField);
                editFields.Children.Add(editPanelField);
                editFields.Children.Add(ComboField("Icon source", editModeCombo));
                editFields.Children.Add(editMaterialField);
                editFields.Children.Add(editColorField);
                editFields.Children.Add(editImageField);
                editFields.Children.Add(editStatus);
                middle = editFields;

                var saveBtn = UiFactory.PillButton(Pal, Localizer.T("Save"), true, 30);
                saveBtn.Click += async (_, _) =>
                {
                    string newName = editNameBox.Text.Trim();
                    if (newName.Length == 0) { FlagInvalid(editNameBox); return; }
                    int action = Math.Clamp(editActionCombo.SelectedIndex, 0, 2);
                    string kind = action switch { 1 => "page", 2 => "panel", _ => "web" };
                    string target;
                    if (kind == "web")
                    {
                        target = ServiceCatalog.NormalizeAddress(
                            editUrlBox.Text.Trim(), _store.Data.Settings.SearchEngine);
                        if (!ServiceCatalog.IsNavigableScheme(target)) { FlagInvalid(editUrlBox); return; }
                    }
                    else if (kind == "page")
                    {
                        target = SidebarPageChoices[Math.Clamp(editPageCombo.SelectedIndex, 0, SidebarPageChoices.Length - 1)].Kind;
                    }
                    else
                    {
                        target = SidebarPanelChoices[Math.Clamp(editPanelCombo.SelectedIndex, 0, SidebarPanelChoices.Length - 1)].Kind;
                    }
                    if (!TryParseSidebarColor(editColorBox.Text, captured.Color, out string newColor))
                    {
                        FlagInvalid(editColorBox);
                        return;
                    }
                    int mode = Math.Clamp(editModeCombo.SelectedIndex, 0, 3);
                    string modeName = mode switch { 0 => "auto", 1 => "material", 2 => "image", _ => "letter" };
                    if (modeName == "image" && editImageBytes is null &&
                        string.IsNullOrWhiteSpace(captured.IconImageBase64))
                    {
                        editStatus.Text = Localizer.T("Choose an image first.");
                        return;
                    }
                    bool urlChanged = kind == "web" &&
                        !string.Equals(target, captured.Target, StringComparison.OrdinalIgnoreCase);
                    saveBtn.IsEnabled = false;
                    captured.Label = newName;
                    captured.ActionKind = kind;
                    captured.Target = target;
                    captured.IconMode = modeName;
                    captured.Icon = SidebarCustomIconChoices[
                        Math.Clamp(editIconCombo.SelectedIndex, 0, SidebarCustomIconChoices.Length - 1)];
                    captured.Color = newColor;
                    if (modeName == "image")
                    {
                        if (editImageBytes is { Length: > 0 })
                            captured.IconImageBase64 = Convert.ToBase64String(editImageBytes);
                    }
                    else if (modeName is "material" or "letter")
                    {
                        captured.IconImageBase64 = null;
                    }
                    else if (kind == "web" && (urlChanged || string.IsNullOrWhiteSpace(captured.IconImageBase64)))
                    {
                        // Re-pull the (new) site's own icon; a failed pull
                        // clears the stale one so the fallback icon shows.
                        var fetched = await SiteFaviconFetcher.FetchAsync(target);
                        captured.IconImageBase64 = fetched is { Length: > 0 }
                            ? Convert.ToBase64String(fetched)
                            : null;
                    }
                    else if (kind != "web")
                    {
                        captured.IconImageBase64 = null;
                    }
                    _store.Save();
                    RefreshSidebarCustomButtons();
                    editingIds.Remove(captured.Id);
                    Rebuild();
                };
                actions.Children.Add(saveBtn);
                var cancelBtn = UiFactory.PillButton(Pal, Localizer.T("Cancel"), false, 30);
                cancelBtn.Click += (_, _) => { editingIds.Remove(captured.Id); Rebuild(); };
                actions.Children.Add(cancelBtn);
            }
            else
            {
                var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(UiFactory.Text(label, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
                texts.Children.Add(UiFactory.Text(TargetDescription(captured), 11, Pal.Muted, trim: true));
                middle = texts;

                actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.FolderOpen, 14, Pal.Muted), null, 30,
                    Localizer.F("Projects for {0}", label), () => { projectsOpenButtonId = captured.Id; Rebuild(); }));

                var showCheck = new CheckBox
                {
                    IsChecked = captured.Visible,
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 0,
                };
                AutomationProperties.SetName(showCheck, Localizer.F("Show {0}", label));
                ToolTipService.SetToolTip(showCheck, Localizer.F("Show or hide {0}", label));
                void OnCustomToggled()
                {
                    captured.Visible = showCheck.IsChecked == true;
                    _store.Save();
                    RefreshSidebarCustomButtons();
                    RebuildChips();
                }
                showCheck.Checked += (_, _) => OnCustomToggled();
                showCheck.Unchecked += (_, _) => OnCustomToggled();
                actions.Children.Add(showCheck);

                var upBtn = BmMakeButton(false, true, UiFactory.Icon(MaterialIconKind.ChevronUp, 14, Pal.Muted), null, 30,
                    Localizer.F("Move {0} up", label), () => MoveCustom(captured.Id, -1));
                upBtn.IsEnabled = index > 0;
                actions.Children.Add(upBtn);
                var downBtn = BmMakeButton(false, true, UiFactory.Icon(MaterialIconKind.ChevronDown, 14, Pal.Muted), null, 30,
                    Localizer.F("Move {0} down", label), () => MoveCustom(captured.Id, 1));
                downBtn.IsEnabled = index < count - 1;
                actions.Children.Add(downBtn);

                actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Edit, 14, Pal.Muted), null, 30,
                    Localizer.F("Edit {0}", label), () => { editingIds.Add(captured.Id); Rebuild(); }));
                actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), null, 30,
                    Localizer.F("Remove {0}", label), () =>
                    {
                        _store.Data.SidebarButtons.Remove(captured);
                        _store.Save();
                        RefreshSidebarCustomButtons();
                        Rebuild();
                    }));
            }

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(tile);
            Grid.SetColumn(middle, 1);
            row.Children.Add(middle);
            Grid.SetColumn(actions, 2);
            row.Children.Add(actions);

            var cardBody = new StackPanel { Spacing = 0 };
            cardBody.Children.Add(row);
            if (projectsOpenButtonId is not null && projectsOpenButtonId == captured.Id)
            {
                cardBody.Children.Add(BuildOwnerProjectsEditor(OwnerKindSidebar, captured.Id, label,
                    () => { projectsOpenButtonId = null; Rebuild(); }));
            }

            var surface = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderBrush = Pal.LineSoft,
                BorderThickness = new Thickness(1),
                Background = Pal.Surface,
                Padding = new Thickness(12, 10, 12, 10),
                Child = cardBody,
            };
            AutomationProperties.SetName(surface, label);
            return surface;
        }

        void MoveCustom(string id, int delta)
        {
            var sorted = SortedCustom();
            int index = sorted.FindIndex(b => b.Id == id);
            int other = index + delta;
            if (index < 0 || other < 0 || other >= sorted.Count) return;
            (sorted[index], sorted[other]) = (sorted[other], sorted[index]);
            for (int i = 0; i < sorted.Count; i++) sorted[i].SortOrder = i;
            _store.Data.SidebarButtons = sorted;
            _store.Save();
            RefreshSidebarCustomButtons();
            Rebuild();
        }

        void RebuildChips()
        {
            chipsHost.Children.Clear();
            int visible = BuiltinSidebarDefs.Count(d => IsBuiltinSidebarVisible(d.Id))
                + _store.Data.SidebarButtons.Count(b => b.Visible);
            chipsHost.Children.Add(BmChip(Localizer.F("{0} visible buttons", visible.ToString())));
            chipsHost.Children.Add(BmChip(Localizer.F("{0} custom buttons", _store.Data.SidebarButtons.Count.ToString())));
        }

        void Rebuild()
        {
            builtinHost.Children.Clear();
            foreach (var def in BuiltinSidebarDefs)
                builtinHost.Children.Add(BuiltinRow(def));

            customHost.Children.Clear();
            var sorted = SortedCustom();
            if (sorted.Count == 0)
            {
                customHost.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(12),
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 12, 14, 12),
                    Child = UiFactory.Text(Localizer.T("No custom buttons yet. Add one with the form above."), 12, Pal.Muted),
                });
            }
            else
            {
                for (int i = 0; i < sorted.Count; i++)
                    customHost.Children.Add(CustomRow(sorted[i], i, sorted.Count));
            }
            RebuildChips();
            Localizer.Apply(builtinHost);
            Localizer.Apply(customHost);
            Localizer.Apply(chipsHost);
        }

        /* ------------------------------------------------------------ Add */
        addBtn.Click += async (_, _) =>
        {
            string name = nameBox.Text.Trim();
            if (name.Length == 0) { FlagInvalid(nameBox); return; }
            int action = Math.Clamp(actionCombo.SelectedIndex, 0, 2);
            string kind = action switch { 1 => "page", 2 => "panel", _ => "web" };
            string target;
            if (kind == "web")
            {
                if (urlBox.Text.Trim().Length == 0) { FlagInvalid(urlBox); return; }
                target = ServiceCatalog.NormalizeAddress(urlBox.Text.Trim(), _store.Data.Settings.SearchEngine);
                if (!ServiceCatalog.IsNavigableScheme(target)) { FlagInvalid(urlBox); return; }
            }
            else if (kind == "page")
            {
                target = SidebarPageChoices[Math.Clamp(pageCombo.SelectedIndex, 0, SidebarPageChoices.Length - 1)].Kind;
            }
            else
            {
                target = SidebarPanelChoices[Math.Clamp(panelCombo.SelectedIndex, 0, SidebarPanelChoices.Length - 1)].Kind;
            }
            if (!TryParseSidebarColor(colorBox.Text, "#5B3DF5", out string color))
            {
                FlagInvalid(colorBox);
                return;
            }
            int mode = Math.Clamp(iconModeCombo.SelectedIndex, 0, 3);
            string modeName = mode switch { 0 => "auto", 1 => "material", 2 => "image", _ => "letter" };
            if (modeName == "image" && chosenImageBytes is not { Length: > 0 })
            {
                SetFormStatus(Localizer.T("Choose an image first."), error: true);
                return;
            }

            var entry = new SidebarButtonEntry
            {
                Id = $"custom-{SlugOf(name)}-{Guid.NewGuid().ToString("N")[..8]}",
                Label = name,
                ActionKind = kind,
                Target = target,
                Visible = true,
                SortOrder = _store.Data.SidebarButtons.Count == 0
                    ? 0
                    : _store.Data.SidebarButtons.Max(b => b.SortOrder) + 1,
                IconMode = modeName,
                Icon = SidebarCustomIconChoices[Math.Clamp(iconCombo.SelectedIndex, 0, SidebarCustomIconChoices.Length - 1)],
                Color = color,
                IconImageBase64 = modeName == "image" ? Convert.ToBase64String(chosenImageBytes!) : null,
            };

            // Auto: pull the site's own icon now and store it with the
            // button, so the sidebar shows it even offline. On failure the
            // button is still added with its fallback icon.
            if (modeName == "auto" && kind == "web")
            {
                addBtn.IsEnabled = false;
                SetFormStatus(Localizer.T("Fetching site icon\u2026"));
                var fetched = await SiteFaviconFetcher.FetchAsync(target);
                addBtn.IsEnabled = true;
                if (fetched is { Length: > 0 })
                {
                    entry.IconImageBase64 = Convert.ToBase64String(fetched);
                    SetFormStatus(Localizer.T("Site icon fetched from the website."));
                }
                else
                {
                    SetFormStatus(Localizer.T("Could not fetch the site icon \u2014 the fallback icon will be used."));
                }
            }
            else
            {
                SetFormStatus("");
            }

            _store.Data.SidebarButtons.Add(entry);
            _store.Save();
            RefreshSidebarCustomButtons();
            nameBox.Text = "";
            urlBox.Text = "";
            colorBox.Text = "";
            chosenImageBytes = null;
            imageNameText.Text = Localizer.T("No image chosen");
            actionCombo.SelectedIndex = 0;
            iconModeCombo.SelectedIndex = 0;
            iconCombo.SelectedIndex = 0;
            pageCombo.SelectedIndex = 0;
            panelCombo.SelectedIndex = 0;
            RefreshForm();
            Rebuild();
        };

        RefreshForm();
        Rebuild();
        Localizer.Apply(root);
        return PageShell(PageScroll(root, 1360, new Thickness(32, 24, 32, 24)));
    }
}
