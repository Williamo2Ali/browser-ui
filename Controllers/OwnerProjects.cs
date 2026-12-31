using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

// Manually added project links under an owner item (a custom sidebar
// button or a catalog site card; see EntityProjectEntry). Two surfaces
// share the same list:
//   * ShowOwnerProjectsDialog — display only, opened from the right-
//     click menu of a custom sidebar button or a panel site card;
//     picking a project opens its full URL in a tab of the active
//     account.
//   * BuildOwnerProjectsEditor — the in-page editor embedded in the
//     owner's card from the Projects button on every card of the
//     management pages (social / AI / back-end / developer / design /
//     jobs / sidebar); projects are added (name + full URL) and
//     removed there. It lives inside that page only, never blocks
//     the rest of the window, and closes only via its Close button.
public sealed partial class MainWindow
{
    private const string OwnerKindSidebar = "sidebar";
    private const string OwnerKindSocial = "social";
    private const string OwnerKindAi = "ai";

    // After a project add/remove, rebuild the surface that shows the
    // Projects entry (sidebar strip or the owner's panel cards) so the
    // entry appears/disappears with the owner's project count. Closed
    // panels no-op here and rebuild on next open.
    private void RefreshOwnerSurfacesAfterProjectChange(string ownerKind)
    {
        switch (ownerKind)
        {
            case OwnerKindSidebar: RefreshSidebarCustomButtons(); break;
            case OwnerKindSocial: RefreshSocialPanelContent(); break;
            case OwnerKindAi: RefreshAiPanelContent(); break;
            case "backend": RefreshBackendPanelContent(); break;
            case "developer": RefreshDeveloperPanelContent(); break;
            case "design": RefreshDesignPanelContent(); break;
            case "jobs": RefreshJobsPanelContent(); break;
        }
    }

    private List<EntityProjectEntry> ProjectsForOwner(string ownerKind, string ownerId) =>
        _store.Data.EntityProjects
            .Where(p => p.OwnerKind == ownerKind && p.OwnerId == ownerId)
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // --- swapped-fields repair -------------------------------------------
    // Entering a project link in the name box and its title in the URL
    // box used to store Label=<the URL> and Url=<a search-engine URL
    // for the title> (NormalizeAddress turns bare text into a search).
    // These helpers derive the intended name/URL from such a row so
    // cards show the NAME only and open the real link; the add form
    // also detects and un-swaps the fields before saving new rows.
    private static bool LooksLikeProjectUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return true;
        return !t.Contains(' ') &&
            Uri.TryCreate("https://" + t, UriKind.Absolute, out var uri) &&
            uri.Host.Contains('.');
    }

    private static bool TryProjectSearchQuery(string? url, out string query)
    {
        query = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        bool searchHost = host == "duckduckgo.com" || host == "search.brave.com" ||
            host == "google.com" || host.EndsWith(".google.com", StringComparison.Ordinal) ||
            host == "bing.com" || host.EndsWith(".bing.com", StringComparison.Ordinal);
        if (!searchHost) return false;
        foreach (string part in uri.Query.TrimStart('?').Split('&'))
        {
            if (part.StartsWith("q=", StringComparison.Ordinal))
            {
                query = Uri.UnescapeDataString(part[2..]);
                return query.Length > 0;
            }
        }
        return false;
    }

    private static string EffectiveProjectUrl(EntityProjectEntry project)
    {
        string label = (project.Label ?? "").Trim();
        string url = (project.Url ?? "").Trim();
        if (LooksLikeProjectUrl(label) && TryProjectSearchQuery(url, out _))
            return label.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? "https://" + label
                : label;
        return url;
    }

    private static string EffectiveProjectName(EntityProjectEntry project)
    {
        string label = (project.Label ?? "").Trim();
        string url = EffectiveProjectUrl(project);
        if (LooksLikeProjectUrl(label) && TryProjectSearchQuery(project.Url, out string q) &&
            !LooksLikeProjectUrl(q))
            return q;
        if (LooksLikeProjectUrl(label))
        {
            // No separate name was stored: title from the URL's last
            // path segment (or its host), never the full link.
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                string? seg = uri.Segments.LastOrDefault(s => s.Trim('/').Length > 0)?.Trim('/');
                if (!string.IsNullOrWhiteSpace(seg)) return Uri.UnescapeDataString(seg);
                return uri.Host;
            }
            return label;
        }
        return label.Length > 0 ? label : ServiceCatalog.HostOf(url);
    }

    // Same open-in-tab behavior as a website custom sidebar button:
    // reuse the tab already showing the URL, else open a new one.
    private void OpenOwnerProjectUrl(string url)
    {
        var account = ActiveAccount;
        if (account is null || string.IsNullOrWhiteSpace(url)) return;
        var existing = TabsOf(account.Id)
            .FirstOrDefault(t => !t.IsInternal && t.Url == url);
        if (existing is not null) ActivateTab(existing);
        else CreateTab(account.Id, url);
    }

    // Open the project in its own app window (shared account profile),
    // like every catalog site card launch.
    private bool LaunchOwnerProjectWindow(EntityProjectEntry project)
    {
        var account = ActiveAccount;
        if (account is null) return false;
        LaunchAppAsWindow(new AppEntry
        {
            Id = "project:" + project.Id,
            AccountId = account.Id,
            Service = "other",
            Name = EffectiveProjectName(project),
            Url = EffectiveProjectUrl(project),
        });
        return true;
    }

    private Border ProjectRowSurface(FrameworkElement middle, FrameworkElement actions)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(middle);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        return new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Surface,
            Padding = new Thickness(12, 10, 12, 10),
            Child = row,
        };
    }

    private StackPanel ProjectTexts(EntityProjectEntry project)
    {
        // Name only — the link itself never appears on the card.
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(UiFactory.Text(EffectiveProjectName(project), 14, Pal.Ink, UiWeight.SemiBold, trim: true));
        return texts;
    }

    /* ------------------------------------------------------------ display dialog */

    private async void ShowOwnerProjectsDialog(string ownerKind, string ownerId,
        string ownerLabel, Action? onProjectOpened = null)
    {
        var projects = ProjectsForOwner(ownerKind, ownerId);
        var list = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        ContentDialog? dialog = null;
        if (projects.Count == 0)
        {
            var empty = UiFactory.Text(
                Localizer.T("No projects yet. Add them from the management page for this item."),
                13, Pal.Muted);
            empty.TextWrapping = TextWrapping.Wrap;
            list.Children.Add(empty);
        }
        foreach (var project in projects)
        {
            var captured = project;
            void OpenInTab()
            {
                dialog?.Hide();
                OpenOwnerProjectUrl(EffectiveProjectUrl(captured));
                onProjectOpened?.Invoke();
            }

            // Small card per project: the project NAME fills it (not the
            // URL); clicking the name opens the link in a tab, and the
            // two icon buttons open it as a standalone window or in a tab.
            var nameBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = Pal.Transparent,
                Content = UiFactory.Text(EffectiveProjectName(captured), 14, Pal.Ink, UiWeight.SemiBold, trim: true),
            };
            nameBtn.Resources["ButtonBackgroundPointerOver"] = Pal.Transparent;
            nameBtn.Resources["ButtonBackgroundPressed"] = Pal.Transparent;
            AutomationProperties.SetName(nameBtn, EffectiveProjectName(captured));
            nameBtn.Click += (_, _) => OpenInTab();

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };
            actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Open, 14, Pal.Accent), null, 30,
                Localizer.F("Launch {0} as app", EffectiveProjectName(captured)), () =>
                {
                    if (LaunchOwnerProjectWindow(captured))
                    {
                        dialog?.Hide();
                        onProjectOpened?.Invoke();
                    }
                }));
            actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Globe, 14, Pal.Muted), null, 30,
                Localizer.F("Open {0} in tab", EffectiveProjectName(captured)), OpenInTab));

            var card = ProjectRowSurface(nameBtn, actions);
            card.PointerEntered += (_, _) => card.Background = Pal.Hover;
            card.PointerExited += (_, _) => card.Background = Pal.Surface;
            AutomationProperties.SetName(card, EffectiveProjectName(captured));
            list.Children.Add(card);
        }

        var scroll = new ScrollViewer
        {
            Content = list,
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        dialog = new ContentDialog
        {
            Title = string.IsNullOrWhiteSpace(ownerLabel)
                ? Localizer.T("Projects")
                : $"{Localizer.T("Projects")} — {ownerLabel}",
            Content = scroll,
            CloseButtonText = Localizer.T("Close"),
            XamlRoot = RootGrid.XamlRoot,
            // Pin the template to the live palette like every other
            // dialog (WkDialog): otherwise it follows the system theme
            // and renders dark inside a light app (and vice versa).
            RequestedTheme = Pal.Dark ? ElementTheme.Dark : ElementTheme.Light,
        };
        dialog.Background = Pal.Surface;
        dialog.BorderBrush = Pal.LineSoft;
        dialog.Resources["TextFillColorPrimaryBrush"] = Pal.Ink;
        dialog.Resources["TextFillColorSecondaryBrush"] = Pal.Muted;
        dialog.Resources["ControlFillColorDefaultBrush"] = Pal.Surface;
        dialog.Resources["ControlFillColorSecondaryBrush"] = Pal.Hover;
        dialog.Resources["ControlFillColorTertiaryBrush"] = Pal.HoverStrong;
        try { await dialog.ShowAsync(); } catch { return; }
    }

    /* ------------------------------------------------------------ in-page editor */

    // Inline projects editor embedded in the owner's card on its
    // management page: scoped to that page only, never blocks the rest
    // of the window, and closes only via its Close button.
    private FrameworkElement BuildOwnerProjectsEditor(string ownerKind, string ownerId,
        string ownerLabel, Action onClose)
    {
        var listHost = new StackPanel { Spacing = 8 };
        var nameBox = new AppTextBox { PlaceholderText = "e.g. client-x dashboard" };
        var urlBox = new AppTextBox { PlaceholderText = "https://…" };

        void RebuildList()
        {
            listHost.Children.Clear();
            var projects = ProjectsForOwner(ownerKind, ownerId);
            if (projects.Count == 0)
            {
                listHost.Children.Add(UiFactory.Text(Localizer.T("No projects yet."), 12, Pal.Muted));
            }
            foreach (var project in projects)
            {
                var captured = project;
                var actions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Open, 14, Pal.Accent), null, 30,
                    Localizer.F("Launch {0} as app", EffectiveProjectName(captured)), () =>
                    {
                        LaunchOwnerProjectWindow(captured);
                    }));
                actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Globe, 14, Pal.Muted), null, 30,
                    Localizer.F("Open {0} in tab", EffectiveProjectName(captured)), () =>
                    {
                        OpenOwnerProjectUrl(EffectiveProjectUrl(captured));
                    }));
                actions.Children.Add(BmMakeButton(false, true, UiFactory.Icon(Glyphs.Delete, 14, Pal.Danger), null, 30,
                    Localizer.F("Remove {0}", EffectiveProjectName(captured)), () =>
                    {
                        // The row captures the project entry; the stored
                        // entry is the same instance held by the store.
                        _store.Data.EntityProjects.Remove(captured);
                        _store.Save();
                        RefreshOwnerSurfacesAfterProjectChange(ownerKind);
                        RebuildList();
                    }));
                var row = ProjectRowSurface(ProjectTexts(captured), actions);
                AutomationProperties.SetName(row, EffectiveProjectName(captured));
                listHost.Children.Add(row);
            }
        }

        var addBtn = UiFactory.PillButton(Pal, Localizer.T("Add project"), true, 36);
        AutomationProperties.SetName(addBtn, Localizer.F("Add project for {0}", ownerLabel));
        addBtn.Click += (_, _) =>
        {
            string name = nameBox.Text.Trim();
            if (name.Length == 0)
            {
                nameBox.BorderBrush = Pal.Brush("#B3261E");
                nameBox.Focus(FocusState.Programmatic);
                return;
            }
            string rawUrl = urlBox.Text.Trim();
            if (rawUrl.Length == 0)
            {
                urlBox.BorderBrush = Pal.Brush("#B3261E");
                urlBox.Focus(FocusState.Programmatic);
                return;
            }
            // Fields entered swapped (link as name, title as link):
            // un-swap so the card shows the title and opens the link.
            if (LooksLikeProjectUrl(name) && !LooksLikeProjectUrl(rawUrl))
                (name, rawUrl) = (rawUrl, name);
            string url = ServiceCatalog.NormalizeAddress(
                rawUrl, _store.Data.Settings.SearchEngine);
            if (!ServiceCatalog.IsNavigableScheme(url))
            {
                urlBox.BorderBrush = Pal.Brush("#B3261E");
                urlBox.Focus(FocusState.Programmatic);
                return;
            }
            var slug = new System.Text.StringBuilder();
            foreach (char ch in name.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch)) slug.Append(ch);
                else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
            }
            string slugText = slug.ToString().Trim('-');
            if (slugText.Length == 0) slugText = "project";

            int nextOrder = _store.Data.EntityProjects
                .Where(p => p.OwnerKind == ownerKind && p.OwnerId == ownerId)
                .Select(p => p.SortOrder)
                .DefaultIfEmpty(-1)
                .Max() + 1;
            _store.Data.EntityProjects.Add(new EntityProjectEntry
            {
                Id = $"project-{slugText}-{Guid.NewGuid().ToString("N")[..8]}",
                OwnerKind = ownerKind,
                OwnerId = ownerId,
                Label = name,
                Url = url,
                SortOrder = nextOrder,
            });
            _store.Save();
            RefreshOwnerSurfacesAfterProjectChange(ownerKind);
            nameBox.Text = "";
            urlBox.Text = "";
            nameBox.BorderBrush = Pal.Line;
            urlBox.BorderBrush = Pal.Line;
            RebuildList();
        };

        var addRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        addRow.Children.Add(addBtn);

        var formFields = new StackPanel { Spacing = 12 };
        formFields.Children.Add(UiFactory.Field(Pal, Localizer.T("Project name"), nameBox));
        formFields.Children.Add(UiFactory.Field(Pal, Localizer.T("Project URL"), urlBox));
        formFields.Children.Add(addRow);

        var heading = UiFactory.Text(
            string.IsNullOrWhiteSpace(ownerLabel)
                ? Localizer.T("Projects")
                : $"{Localizer.T("Projects")} — {ownerLabel}",
            15, Pal.Ink, UiWeight.SemiBold);
        heading.VerticalAlignment = VerticalAlignment.Center;
        var closeBtn = UiFactory.PillButton(Pal, Localizer.T("Close"), false, 30);
        AutomationProperties.SetName(closeBtn, Localizer.F("Close projects for {0}", ownerLabel));
        closeBtn.Click += (_, _) => onClose();
        var headerRow = new Grid { ColumnSpacing = 12 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(heading);
        Grid.SetColumn(closeBtn, 1);
        headerRow.Children.Add(closeBtn);

        var root = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        root.Children.Add(headerRow);
        root.Children.Add(listHost);
        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });
        var formHeading = UiFactory.Text(Localizer.T("Add project"), 13, Pal.Muted, UiWeight.SemiBold);
        root.Children.Add(formHeading);
        root.Children.Add(formFields);

        var panel = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderBrush = Pal.LineSoft,
            BorderThickness = new Thickness(1),
            Background = Pal.Chrome,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 10, 0, 0),
            Child = root,
        };
        AutomationProperties.SetName(panel,
            string.IsNullOrWhiteSpace(ownerLabel)
                ? Localizer.T("Projects")
                : $"{Localizer.T("Projects")} — {ownerLabel}");
        RebuildList();
        return panel;
    }
}
