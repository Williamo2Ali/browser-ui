using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

// Back-end / developer / design / jobs management pages (app://backend,
// app://developer, app://design, app://jobs), opened from the gear button in
// the matching panel header. Every site — the seeded well-known
// services (Turso, Supabase, Firebase, Vercel, ... / GitHub, GitLab,
// MDN, ... / Figma, Canva, ... / LinkedIn, Indeed, Bayt, ...) included — lives in the general
// database (global.db, tables global_backend_sites /
// global_developer_sites / global_design_sites / global_jobs_sites; see AppStore) and
// can be renamed, edited (name / URL / brand color / icon), removed
// or added here; nothing is built into the app. Launching a site
// opens it in its own app window sharing the account WebView2
// profile like every other app window; removing a site closes its
// window first. The two pages differ only in their SiteCatalogManageDef,
// so the page construction below is shared.
public sealed partial class MainWindow
{
    private sealed class SiteCatalogManageDef
    {
        public required string TitleKey { get; init; } // page heading, e.g. "Back-end"
        public required string HeadingKey { get; init; } // list heading, e.g. "Back-end sites"
        public required string AddButtonKey { get; init; } // e.g. "Add back-end site"
        public required string AddTooltipKey { get; init; }
        public required string EmptyTextKey { get; init; }
        public required string HintKey { get; init; }
        public required string ExampleKey { get; init; } // name-box placeholder
        public required string ColorPlaceholder { get; init; }
        public required string DefaultColor { get; init; }
        public required string DefaultIcon { get; init; }
        public required string Prefix { get; init; } // "backend:" | "developer:" | "design:" | "jobs:"
        public required string[] IconChoices { get; init; }
        public required Func<List<CatalogSiteEntry>> Entries { get; init; }
        public required Action RefreshPanel { get; init; }
    }

    private static readonly string[] BackendIconChoices =
        { "Database", "Server", "Cloud", "CloudUpload", "Memory", "Lan",
          "RocketLaunch", "Fire", "Triangle", "Leaf", "Aws", "Microsoft",
          "Google", "Docker", "Web" };

    private static readonly string[] DeveloperIconChoices =
        { "CodeBraces", "CodeTags", "Web", "Github", "Gitlab", "SourceBranch",
          "SourceRepository", "Bug", "Xml", "LanguageHtml5", "LanguageCss3",
          "PackageVariant", "Docker", "StackOverflow", "Npm", "Hammer", "Toolbox" };

    private static readonly string[] DesignIconChoices =
        { "Palette", "Brush", "Draw", "Image", "Camera", "Creation",
          "Pencil", "Layers", "Movie", "FontSize", "Web" };

    private static readonly string[] JobsIconChoices =
        { "Briefcase", "BriefcaseSearch", "BriefcaseCheck", "AccountSearch",
          "Magnify", "Building", "Web", "Linkedin" };

    private FrameworkElement BuildBackendPage(Account account) =>
        BuildSiteCatalogPage(account, new SiteCatalogManageDef
        {
            TitleKey = "Back-end",
            HeadingKey = "Back-end sites",
            AddButtonKey = "Add back-end site",
            AddTooltipKey = "Add a custom back-end site (name, URL, brand color and icon)",
            EmptyTextKey = "No back-end sites yet. Add one with the form above.",
            HintKey = "Yours to reorder (drag a card's grip), edit or remove — add your own below",
            ExampleKey = "e.g. My API dashboard",
            ColorPlaceholder = "#3ECF8E",
            DefaultColor = "#3ECF8E",
            DefaultIcon = "Database",
            Prefix = "backend:",
            IconChoices = BackendIconChoices,
            Entries = () => _store.Data.BackendSites,
            RefreshPanel = RefreshBackendPanelContent,
        });

    private FrameworkElement BuildDeveloperPage(Account account) =>
        BuildSiteCatalogPage(account, new SiteCatalogManageDef
        {
            TitleKey = "Developer",
            HeadingKey = "Developer sites",
            AddButtonKey = "Add developer site",
            AddTooltipKey = "Add a custom developer site (name, URL, brand color and icon)",
            EmptyTextKey = "No developer sites yet. Add one with the form above.",
            HintKey = "Yours to reorder (drag a card's grip), edit or remove — add your own below",
            ExampleKey = "e.g. My dev tool",
            ColorPlaceholder = "#181717",
            DefaultColor = "#181717",
            DefaultIcon = "CodeBraces",
            Prefix = "developer:",
            IconChoices = DeveloperIconChoices,
            Entries = () => _store.Data.DeveloperSites,
            RefreshPanel = RefreshDeveloperPanelContent,
        });

    private FrameworkElement BuildDesignPage(Account account) =>
        BuildSiteCatalogPage(account, new SiteCatalogManageDef
        {
            TitleKey = "Design",
            HeadingKey = "Design sites",
            AddButtonKey = "Add design site",
            AddTooltipKey = "Add a custom design site (name, URL, brand color and icon)",
            EmptyTextKey = "No design sites yet. Add one with the form above.",
            HintKey = "Yours to reorder (drag a card's grip), edit or remove — add your own below",
            ExampleKey = "e.g. My design tool",
            ColorPlaceholder = "#F24E1E",
            DefaultColor = "#F24E1E",
            DefaultIcon = "Palette",
            Prefix = "design:",
            IconChoices = DesignIconChoices,
            Entries = () => _store.Data.DesignSites,
            RefreshPanel = RefreshDesignPanelContent,
        });

    private FrameworkElement BuildJobsPage(Account account) =>
        BuildSiteCatalogPage(account, new SiteCatalogManageDef
        {
            TitleKey = "Jobs",
            HeadingKey = "Job sites",
            AddButtonKey = "Add job site",
            AddTooltipKey = "Add a custom job site (name, URL, brand color and icon)",
            EmptyTextKey = "No job sites yet. Add one with the form above.",
            HintKey = "Yours to reorder (drag a card's grip), edit or remove — add your own below",
            ExampleKey = "e.g. My job board",
            ColorPlaceholder = "#0A66C2",
            DefaultColor = "#0A66C2",
            DefaultIcon = "Briefcase",
            Prefix = "jobs:",
            IconChoices = JobsIconChoices,
            Entries = () => _store.Data.JobsSites,
            RefreshPanel = RefreshJobsPanelContent,
        });

    private FrameworkElement BuildSiteCatalogPage(Account account, SiteCatalogManageDef def)
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        var root = new StackPanel { Spacing = 0 };

        /* ------------------------------------------------------------ Page header */
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titles = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(UiFactory.Text(Localizer.T(def.TitleKey), 24, Pal.Ink, UiWeight.SemiBold));
        var chipsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titles.Children.Add(chipsHost);
        header.Children.Add(titles);
        root.Children.Add(header);
        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft, Margin = new Thickness(0, 20, 0, 0) });

        /* ------------------------------------------------------------ Add-site form */
        ComboBox MakeIconCombo(string selectedIcon)
        {
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(8),
                Background = Pal.Surface,
                Foreground = Pal.Ink,
                BorderBrush = Pal.Line,
            };
            foreach (var choice in def.IconChoices) combo.Items.Add(choice);
            int index = Array.IndexOf(def.IconChoices, selectedIcon);
            combo.SelectedIndex = index >= 0 ? index : 0;
            AutomationProperties.SetName(combo, "Site icon");
            return combo;
        }

        // Empty color text keeps the fallback; a bare 6-digit hex gets
        // its '#'. Anything else is rejected (caller flags the box).
        static bool TryParseColor(string text, string fallback, out string color)
        {
            color = text.Trim();
            if (color.Length == 0) { color = fallback; return true; }
            if (!color.StartsWith('#') && color.Length == 6) color = "#" + color;
            return color.Length == 7 && color.StartsWith('#') &&
                   int.TryParse(color[1..], System.Globalization.NumberStyles.HexNumber, null, out _);
        }

        var nameBox = new AppTextBox { PlaceholderText = Localizer.T(def.ExampleKey) };
        var urlBox = new AppTextBox { PlaceholderText = "https://…" };
        var colorBox = new AppTextBox { PlaceholderText = def.ColorPlaceholder };
        var iconCombo = MakeIconCombo(def.DefaultIcon);

        var addBtn = BmMakeButton(true, false, UiFactory.Icon(Glyphs.Add, 14, white), Localizer.T(def.AddButtonKey), 38,
            def.AddTooltipKey, () => { });

        var formFields = new StackPanel { Spacing = 12 };
        formFields.Children.Add(UiFactory.Field(Pal, "Site name", nameBox));
        formFields.Children.Add(UiFactory.Field(Pal, "Site URL", urlBox));
        var colorRow = new Grid { ColumnSpacing = 12 };
        colorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colorRow.Children.Add(UiFactory.Field(Pal, "Brand color (hex, optional)", colorBox));
        var iconField = new StackPanel { Spacing = 4 };
        iconField.Children.Add(UiFactory.Text("Icon", 12, Pal.Muted, UiWeight.Medium));
        iconField.Children.Add(iconCombo);
        Grid.SetColumn(iconField, 1);
        colorRow.Children.Add(iconField);
        formFields.Children.Add(colorRow);
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        addRow.Children.Add(addBtn);
        formFields.Children.Add(addRow);

        var formCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Surface,
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 20, 0, 0),
            Child = formFields,
        };
        root.Children.Add(formCard);

        var listHost = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        root.Children.Add(listHost);

        var editingIds = new HashSet<string>(StringComparer.Ordinal);

        // Card whose inline projects editor is open on this page (at
        // most one; closed only by the editor's Close button).
        string? projectsOpenSiteId = null;

        // Card drag-to-reorder state + the move itself (list order is
        // persisted as sort_order by AppStore.Save).
        string? draggedSiteId = null;

        void MoveCatalogSite(string draggedId, string targetId)
        {
            if (!MoveCardInList(def.Entries(), draggedId, targetId, s => s.Id)) return;
            _store.Save();
            def.RefreshPanel();
            Rebuild();
        }

        /* ------------------------------------------------------------ Site rows */
        FrameworkElement SiteRow(SocialSite site, int index, int count)
        {
            var capturedSite = site;
            var stored = def.Entries().FirstOrDefault(s => s.Id == capturedSite.Key);
            string label = capturedSite.Label;

            var tile = CatalogSiteTile(stored?.Icon, capturedSite, 40);
            tile.VerticalAlignment = VerticalAlignment.Center;

            FrameworkElement middle;
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };

            AppEntry LaunchEntry() => new AppEntry
            {
                Id = def.Prefix + capturedSite.Key,
                AccountId = account.Id,
                Service = "other",
                Name = label,
                Url = capturedSite.Url,
            };

            actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Open, 14, Pal.Accent), null, 30,
                $"Launch {label} as app", () => LaunchAppAsWindow(LaunchEntry())));

            if (stored is not null && editingIds.Contains(stored.Id))
            {
                // Full edit: name / URL / brand color / icon, saved back
                // to the general database row.
                var editNameBox = new AppTextBox { Text = label, MinHeight = 36 };
                AutomationProperties.SetName(editNameBox, $"New name for {label}");
                var editUrlBox = new AppTextBox { Text = capturedSite.Url, MinHeight = 36 };
                AutomationProperties.SetName(editUrlBox, $"New URL for {label}");
                var editColorBox = new AppTextBox { Text = capturedSite.Color, MinHeight = 36 };
                AutomationProperties.SetName(editColorBox, $"New brand color for {label}");
                var editIconCombo = MakeIconCombo(capturedSite.Icon.ToString());

                var editFields = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                editFields.Children.Add(UiFactory.Field(Pal, "Site name", editNameBox));
                editFields.Children.Add(UiFactory.Field(Pal, "Site URL", editUrlBox));
                var editColorRow = new Grid { ColumnSpacing = 12 };
                editColorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                editColorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                editColorRow.Children.Add(UiFactory.Field(Pal, "Brand color (hex, optional)", editColorBox));
                var editIconField = new StackPanel { Spacing = 4 };
                editIconField.Children.Add(UiFactory.Text("Icon", 12, Pal.Muted, UiWeight.Medium));
                editIconField.Children.Add(editIconCombo);
                Grid.SetColumn(editIconField, 1);
                editColorRow.Children.Add(editIconField);
                editFields.Children.Add(editColorRow);
                middle = editFields;

                var saveBtn = UiFactory.PillButton(Pal, "Save", true, 30);
                saveBtn.Click += (_, _) =>
                {
                    string newName = editNameBox.Text.Trim();
                    if (newName.Length == 0)
                    {
                        editNameBox.BorderBrush = Pal.Brush("#B3261E");
                        editNameBox.Focus(FocusState.Programmatic);
                        return;
                    }
                    string newUrl = ServiceCatalog.NormalizeAddress(
                        editUrlBox.Text.Trim(), _store.Data.Settings.SearchEngine);
                    if (!ServiceCatalog.IsNavigableScheme(newUrl))
                    {
                        editUrlBox.BorderBrush = Pal.Brush("#B3261E");
                        editUrlBox.Focus(FocusState.Programmatic);
                        return;
                    }
                    if (!TryParseColor(editColorBox.Text, stored!.Color, out string newColor))
                    {
                        editColorBox.BorderBrush = Pal.Brush("#B3261E");
                        editColorBox.Focus(FocusState.Programmatic);
                        return;
                    }
                    stored!.Label = newName;
                    stored.Url = newUrl;
                    // A light brand color needs the dark tile icon; the
                    // rows auto-derive it from luminance when no
                    // override is set, so a changed color clears any
                    // stale override (an unchanged color keeps its own).
                    if (!string.Equals(stored.Color, newColor, StringComparison.OrdinalIgnoreCase))
                        stored.IconForeground = null;
                    stored.Color = newColor;
                    stored.Icon = def.IconChoices[
                        Math.Clamp(editIconCombo.SelectedIndex, 0, def.IconChoices.Length - 1)];
                    _store.Save();
                    editingIds.Remove(stored.Id);
                    def.RefreshPanel();
                    Rebuild();
                };
                actions.Children.Add(saveBtn);
                var cancelBtn = UiFactory.PillButton(Pal, "Cancel", false, 30);
                cancelBtn.Click += (_, _) => { editingIds.Remove(stored!.Id); Rebuild(); };
                actions.Children.Add(cancelBtn);
            }
            else
            {
                var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(UiFactory.Text(label, 14, Pal.Ink, UiWeight.SemiBold, trim: true));
                texts.Children.Add(UiFactory.Text(
                    ServiceCatalog.HostOf(capturedSite.Url),
                    11, Pal.Muted, trim: true));
                middle = texts;

                if (stored is not null)
                {
                    actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.FolderOpen, 14, Pal.Muted), null, 30,
                        Localizer.F("Projects for {0}", label), () => { projectsOpenSiteId = stored!.Id; Rebuild(); }));
                    var upBtn = BmMakeButton(false, true, UiFactory.Icon(MaterialIconKind.ChevronUp, 14, Pal.Muted), null, 30,
                        Localizer.F("Move {0} up", label), () =>
                        {
                            var entriesNow = def.Entries();
                            int at = entriesNow.FindIndex(s => s.Id == capturedSite.Key);
                            if (at > 0) MoveCatalogSite(capturedSite.Key, entriesNow[at - 1].Id);
                        });
                    upBtn.IsEnabled = index > 0;
                    actions.Children.Add(upBtn);
                    var downBtn = BmMakeButton(false, true, UiFactory.Icon(MaterialIconKind.ChevronDown, 14, Pal.Muted), null, 30,
                        Localizer.F("Move {0} down", label), () =>
                        {
                            var entriesNow = def.Entries();
                            int at = entriesNow.FindIndex(s => s.Id == capturedSite.Key);
                            if (at >= 0 && at + 1 < entriesNow.Count) MoveCatalogSite(capturedSite.Key, entriesNow[at + 1].Id);
                        });
                    downBtn.IsEnabled = index < count - 1;
                    actions.Children.Add(downBtn);
                    actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Edit, 14, Pal.Muted), null, 30,
                        $"Edit {label}", () => { editingIds.Add(stored!.Id); Rebuild(); }));
                    actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), null, 30,
                        $"Remove {label}", () =>
                        {
                            if (_appWindows.TryGetValue(def.Prefix + capturedSite.Key, out var appWin))
                            {
                                try { appWin.Close(); } catch { }
                            }
                            def.Entries().Remove(stored!);
                            ForgetAppWindowState(def.Prefix + capturedSite.Key);
                            _store.Save();
                            def.RefreshPanel();
                            Rebuild();
                        }));
                }
            }

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bool isEditing = stored is not null && editingIds.Contains(stored.Id);
            if (!isEditing)
            {
                row.Children.Add(CardDragHandle(label,
                    () => draggedSiteId = capturedSite.Key,
                    () => draggedSiteId = null));
            }
            Grid.SetColumn(tile, 1);
            row.Children.Add(tile);
            Grid.SetColumn(middle, 2);
            row.Children.Add(middle);
            Grid.SetColumn(actions, 3);
            row.Children.Add(actions);

            var cardBody = new StackPanel { Spacing = 0 };
            cardBody.Children.Add(row);
            if (projectsOpenSiteId is not null && projectsOpenSiteId == capturedSite.Key)
            {
                cardBody.Children.Add(BuildOwnerProjectsEditor(def.Prefix.TrimEnd(':'), capturedSite.Key, label,
                    () => { projectsOpenSiteId = null; Rebuild(); }));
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
            WireCardDropTarget(surface, surface, capturedSite.Key, () => draggedSiteId, MoveCatalogSite);
            return surface;
        }

        // Site cards in chunked equal-Star rows (the same construction
        // as the AI page): CardColumns cards per row — three across
        // on wide windows (15.6"), two on narrow ones (13") — instead
        // of one full-width card per row, and never squeezed.
        FrameworkElement SiteRows(IEnumerable<SocialSite> sitesList)
        {
            var rows = new StackPanel { Spacing = 12, Margin = new Thickness(0, 4, 0, 0) };
            var sites = sitesList.ToList();
            int cols = CardColumns();
            for (int i = 0; i < sites.Count; i += cols)
            {
                var row = new Grid { ColumnSpacing = 12 };
                for (int c = 0; c < cols; c++)
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int c = 0; c < cols && i + c < sites.Count; c++)
                {
                    var card = SiteRow(sites[i + c], i + c, sites.Count);
                    Grid.SetColumn(card, c);
                    row.Children.Add(card);
                }
                rows.Children.Add(row);
            }
            return rows;
        }

        void RebuildChips(int siteCount)
        {
            chipsHost.Children.Clear();
            chipsHost.Children.Add(BmChip($"{siteCount} sites"));
            var hint = UiFactory.Text(Localizer.T(def.HintKey), 12, Pal.Muted);
            hint.VerticalAlignment = VerticalAlignment.Center;
            chipsHost.Children.Add(hint);
        }

        void Rebuild()
        {
            listHost.Children.Clear();
            var sites = def.Entries().Select(CatalogSiteFromEntry).ToList();
            RebuildChips(sites.Count);

            var heading = UiFactory.Text(Localizer.T(def.HeadingKey), 13, Pal.Muted, UiWeight.SemiBold);
            heading.Margin = new Thickness(0, 16, 0, 0);
            listHost.Children.Add(heading);
            if (sites.Count == 0)
            {
                listHost.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(12),
                    BorderBrush = Pal.LineSoft,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 12, 14, 12),
                    Child = UiFactory.Text(Localizer.T(def.EmptyTextKey), 12, Pal.Muted),
                });
            }
            else
            {
                listHost.Children.Add(SiteRows(sites));
            }
            Localizer.Apply(listHost);
            Localizer.Apply(chipsHost);
        }

        addBtn.Click += (_, _) =>
        {
            string name = nameBox.Text.Trim();
            string rawUrl = urlBox.Text.Trim();
            if (name.Length == 0)
            {
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }
            if (rawUrl.Length == 0)
            {
                urlBox.BorderBrush = Pal.Brush("#B3261E");
                urlBox.Focus(FocusState.Programmatic);
                return;
            }
            if (!TryParseColor(colorBox.Text, def.DefaultColor, out string color))
            {
                colorBox.BorderBrush = Pal.Brush("#B3261E");
                colorBox.Focus(FocusState.Programmatic);
                return;
            }
            string url = ServiceCatalog.NormalizeAddress(rawUrl, _store.Data.Settings.SearchEngine);
            if (!ServiceCatalog.IsNavigableScheme(url))
            {
                urlBox.BorderBrush = Pal.Brush("#B3261E");
                urlBox.Focus(FocusState.Programmatic);
                return;
            }
            string iconName = def.IconChoices[Math.Clamp(iconCombo.SelectedIndex, 0, def.IconChoices.Length - 1)];
            var slug = new System.Text.StringBuilder();
            foreach (char ch in name.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) slug.Append(ch);
                else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
            }
            string slugText = slug.ToString().Trim('-');
            if (slugText.Length == 0) slugText = "site";

            def.Entries().Add(new CatalogSiteEntry
            {
                Id = $"custom-{slugText}-{Guid.NewGuid().ToString("N")[..8]}",
                Label = name,
                Url = url,
                Color = color,
                Icon = iconName,
            });
            _store.Save();
            def.RefreshPanel();
            nameBox.Text = "";
            urlBox.Text = "";
            colorBox.Text = "";
            iconCombo.SelectedIndex = Array.IndexOf(def.IconChoices, def.DefaultIcon);
            if (iconCombo.SelectedIndex < 0) iconCombo.SelectedIndex = 0;
            Rebuild();
        };

        Rebuild();
        Localizer.Apply(root);
        return PageShell(PageScroll(root, 1360, new Thickness(32, 24, 32, 24)));
    }
}
