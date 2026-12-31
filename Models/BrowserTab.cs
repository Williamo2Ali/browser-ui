using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace BrowserUI.Models;

// Runtime tab (not serialized directly; SessionTabRow is the persisted form).
public sealed class BrowserTab
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public required string AccountId { get; init; }
    public bool IsInternal { get; set; }
    // internal pages (everything is a page): "home" | "history" | "bookmarks" | "settings" | "apps" | "downloads" | "tabs" (all-tabs overview)
    public string InternalKind { get; set; } = "home";
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public bool IsLoading { get; set; }
    public bool CanGoBack { get; set; }
    public bool CanGoForward { get; set; }
    public bool Crashed { get; set; }
    // Set when the Google home tab failed to load for a network reason;
    // drives the offline page overlay (Controllers/OfflinePage.cs).
    public bool OfflineFailed { get; set; }
    public bool Suspended { get; set; }
    // Experimental per-tab zoom (script-applied CSS zoom, session only).
    public double Zoom { get; set; } = 1.0;
    public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;
    public BitmapImage? Favicon { get; set; }
    public byte[]? FaviconPng { get; set; }
    // Latest screenshot preview (in-memory only, like Favicon; captured
    // via CDP Page.captureScreenshot after a navigation completes and
    // shown on the all-tabs overview page). Null until first capture.
    public BitmapImage? Thumbnail { get; set; }
    public byte[]? ThumbnailJpeg { get; set; }

    public WebView2? View { get; set; }
    public FrameworkElement? InternalPage { get; set; }
    public bool ViewCreated { get; set; }

    // In-app page translation (Services/PageTranslator): offered once per
    // loaded document; flags reset on navigation and language switches.
    public bool TranslationOffered { get; set; }
    public bool Translated { get; set; }
    public bool TranslationBusy { get; set; }
    public bool TranslationFailed { get; set; }
    public string TranslationLanguage { get; set; } = "";
    // Target language chosen in the translate popover (BCP-47-ish code
    // understood by Google Translate, e.g. "ar", "en", "fr").
    public string TranslationTarget { get; set; } = "ar";
    // Incremented per navigation so a slow translation/offer never leaks
    // onto a newly loaded document.
    public int NavigationVersion { get; set; }
}
