using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;

namespace BrowserUI.Services;

// Hides Google's own 64px left navigation rail so it does not duplicate the
// app sidebar. Single source of truth for both the workspace tabs
// (Controllers/WorkspaceController.cs) and the installed-app windows
// (Controllers/AppsPages.cs).
//
// Selectors stay narrow and were verified on the google.com DOM:
//   .PnNbc = collapsed rail, .X1pLC = expanded drawer.
// Google renames these classes regularly: re-verify on google.com and
// google.com/search before adding or replacing a selector, and never fall back
// to attribute/geometry guesses ([role=navigation], aside[aria-label],
// "wide left column" heuristics): those also hide Gmail, Drive and the
// search-filter bar.
public static class GoogleRailGuard
{
    // Apex Search hosts only: google.com, www.google.com, google.co.uk, ...
    // Service subdomains (mail./drive./docs./calendar./maps./news./...) never
    // match, so their own side navigation is never touched.
    private const string Script = """
        (() => {
          if (!/^(www\.)?google\.[a-z.]{2,}$/i.test(location.hostname)) return;

          const STYLE_ID = 'browserui-hide-google-rail';
          const CSS = '.PnNbc,.X1pLC{display:none!important}';

          const apply = () => {
            let s = document.getElementById(STYLE_ID);
            if (!s) {
              s = document.createElement('style');
              s.id = STYLE_ID;
              (document.head || document.documentElement).appendChild(s);
            }
            if (s.textContent !== CSS) s.textContent = CSS;
          };

          apply();

          // rAF-throttled: Google streams results in, so a raw MutationObserver
          // callback would re-run apply() thousands of times per page.
          let queued = false;
          new MutationObserver(() => {
            if (queued) return;
            queued = true;
            requestAnimationFrame(() => { queued = false; apply(); });
          }).observe(document.documentElement, { childList: true, subtree: true });
        })();
        """;

    // Live toggle off: drops the injected style from the loaded page.
    private const string RemoveScript =
        "(() => { const s = document.getElementById('browserui-hide-google-rail'); if (s) s.remove(); })();";

    // CoreWebView2 -> id returned by AddScriptToExecuteOnDocumentCreatedAsync.
    private static readonly ConditionalWeakTable<CoreWebView2, string> RegisteredIds = new();

    // Registers the document-created script once per web view instance so a
    // web view created with the feature off never hides anything later.
    public static async Task AttachAsync(CoreWebView2 core, bool enabled)
    {
        if (!enabled) return;
        if (RegisteredIds.TryGetValue(core, out _)) return;
        try
        {
            var scriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(Script);
            if (!RegisteredIds.TryAdd(core, scriptId))
                core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
        }
        catch (Exception ex)
        {
            AppLog.Write($"GoogleRailGuard attach failed {ex.GetType().Name}");
        }
    }

    // Applies the current flag to a live web view (Settings toggle):
    // enabling registers for future navigations and injects into the loaded
    // page; disabling unregisters and removes the style from the loaded page.
    public static async Task ApplyAsync(CoreWebView2 core, bool enabled)
    {
        try
        {
            if (enabled)
            {
                await AttachAsync(core, true);
                await core.ExecuteScriptAsync(Script);
            }
            else
            {
                if (RegisteredIds.TryGetValue(core, out var scriptId))
                {
                    RegisteredIds.Remove(core);
                    core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
                }
                await core.ExecuteScriptAsync(RemoveScript);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"GoogleRailGuard apply failed {ex.GetType().Name}");
        }
    }
}
