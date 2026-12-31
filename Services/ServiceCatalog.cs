namespace BrowserUI.Services;

// Service catalog + address normalization. Mirrors react/core/model.ts
// (SERVICES) and the AccountModal SERVICE_PRESETS from the original project.
public static class ServiceCatalog
{
    public sealed record ServiceMeta(string Key, string Label, string Color, string Glyph, string DefaultUrl);

    public static readonly ServiceMeta[] All =
    {
        new("cloudflare", "Cloudflare", "#F38020", "C", "https://dash.cloudflare.com"),
        new("supabase", "Supabase", "#2FB27A", "S", "https://supabase.com/dashboard"),
        new("vercel", "Vercel", "#17171C", "V", "https://vercel.com/dashboard"),
        new("firebase", "Firebase", "#F5A200", "F", "https://console.firebase.google.com"),
        new("gemini", "Gemini", "#4B7BEC", "G", "https://aistudio.google.com"),
        new("github", "GitHub", "#2B3137", "GH", "https://github.com"),
        new("other", "Other", "#7A7B88", "•", ""),
    };

    public static ServiceMeta Meta(string key) =>
        All.FirstOrDefault(m => m.Key == key) ?? All[^1];

    // Search engines (Settings > Search engine). Single source of truth for
    // the search URL template, the home/start URL and the built-in home
    // page's branding (Controllers/Home/ChromeHomePage) — the address bar,
    // the home page, address normalization and standalone windows all read
    // from here instead of repeating their own switch.
    // SupportsGoogleExtras: the home page's AI Mode / voice / Lens buttons
    // and prompt chips are Google services, so they show only for Google.
    // AccentHex "" keeps the theme accent (Google's multicolour wordmark
    // has no single colour); the others use their brand colour.
    public sealed record SearchEngineMeta(
        string Id,
        string Label,
        string SearchUrlTemplate,
        string HomeUrl,
        string LogoText,
        string Placeholder,
        string AccentHex,
        bool SupportsGoogleExtras);

    public static readonly SearchEngineMeta[] SearchEngines =
    {
        new("google", "Google", "https://www.google.com/search?q={0}", "https://www.google.com/",
            "Google", "Ask Google", "", true),
        new("bing", "Bing", "https://www.bing.com/search?q={0}", "https://www.bing.com/",
            "Bing", "Search Bing", "#008373", false),
        new("duckduckgo", "DuckDuckGo", "https://duckduckgo.com/?q={0}", "https://duckduckgo.com/",
            "DuckDuckGo", "Search DuckDuckGo", "#DE5833", false),
        new("brave", "Brave", "https://search.brave.com/search?q={0}", "https://search.brave.com/",
            "Brave", "Search Brave", "#FB542B", false),
    };

    public static SearchEngineMeta SearchEngineFor(string? id) =>
        SearchEngines.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? SearchEngines[0];

    public static string SearchUrlTemplateFor(string? id) => SearchEngineFor(id).SearchUrlTemplate;

    public static string SearchHomeUrlFor(string? id) => SearchEngineFor(id).HomeUrl;

    public static int SearchEngineIndex(string? id)
    {
        int index = Array.FindIndex(SearchEngines, e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : 0;
    }

    // Home-page quick-start cards (react/core/dashboard.tsx).
    public static readonly (string Label, string Url, string Color, string Glyph)[] QuickLinks =
    {
        ("Gmail", "https://mail.google.com", "#EA4335", "G"),
        ("YouTube", "https://www.youtube.com", "#D92323", "Y"),
        ("GitHub", "https://github.com", "#24292F", "GH"),
        ("Drive", "https://drive.google.com", "#188038", "D"),
        ("WhatsApp", "https://web.whatsapp.com", "#25D366", "W"),
        ("X", "https://x.com", "#14171A", "X"),
    };

    public static string HostOf(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        return url;
    }

    // Known-service detection by host (wrong-account guard + add-to-apps prompt).
    public static string? MatchService(string host)
    {
        host = host.ToLowerInvariant();
        if (host == "github.com") return "github";
        if (host.EndsWith("cloudflare.com", StringComparison.Ordinal)) return "cloudflare";
        if (host.EndsWith("supabase.com", StringComparison.Ordinal)) return "supabase";
        if (host.EndsWith("vercel.com", StringComparison.Ordinal)) return "vercel";
        if (host.EndsWith("firebase.google.com", StringComparison.Ordinal)) return "firebase";
        if (host is "aistudio.google.com" or "gemini.google.com" or "bard.google.com") return "gemini";
        return null;
    }

    // Address-bar input -> navigable URL. Blocks non-web schemes like the
    // original validator did for navigation commands.
    public static string NormalizeAddress(string input, string searchEngine)
    {
        input = input.Trim();
        if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return input;
        if (input.Contains("://", StringComparison.Ordinal))
            return input; // blocked later by the navigation guard

        bool looksLikeHost = !input.Contains(' ') && input.Contains('.') && !input.Contains(',');
        if (looksLikeHost)
            return "https://" + input;

        string q = Uri.EscapeDataString(input);
        return SearchUrlTemplateFor(searchEngine).Replace("{0}", q);
    }

    public static bool IsNavigableScheme(string url)
    {
        return url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
               url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               url.Equals("about:blank", StringComparison.OrdinalIgnoreCase);
    }
}
