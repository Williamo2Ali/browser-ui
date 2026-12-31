using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace BrowserUI.Services;

// Captures a text snapshot of one loaded web page for the per-tab Gemini
// chat panel (Controllers/GeminiChatPanel.cs): the selected text when
// there is a meaningful selection, otherwise the article/body text with
// navigation, forms and script/style stripped. Same host-side pattern
// as PageTranslator (ExecuteScriptAsync from the host process, no
// injected third-party script). Capture runs only on the user's
// explicit request from the panel, never automatically on navigation;
// pages containing a password field yield no body text at all (the
// selection, if any, is still usable).
public static class PageContextExtractor
{
    public const int MaxChars = 15000;

    private const string CaptureScript = """
        (function () {
          try {
            var title = document.title || "";
            var url = location.href || "";
            var hasPassword = !!document.querySelector('input[type="password"]');
            var sel = "";
            try { var s = window.getSelection(); if (s) sel = String(s).trim(); } catch (e) { }
            var MAX = 15000;
            if (sel.length >= 20) {
              var selTrunc = sel.length > MAX;
              if (selTrunc) sel = sel.slice(0, MAX);
              return JSON.stringify({ ok: true, title: title, url: url, selection: sel, text: "", fromSelection: true, hasPassword: hasPassword, truncated: selTrunc });
            }
            if (hasPassword) {
              return JSON.stringify({ ok: true, title: title, url: url, selection: "", text: "", fromSelection: false, hasPassword: true, truncated: false });
            }
            var root = document.querySelector('article')
              || document.querySelector('main')
              || document.querySelector('[role="main"]')
              || document.body || document.documentElement;
            if (!root) {
              return JSON.stringify({ ok: true, title: title, url: url, selection: "", text: "", fromSelection: false, hasPassword: false, truncated: false });
            }
            var skip = { SCRIPT:1, STYLE:1, NOSCRIPT:1, TEXTAREA:1, CODE:1, PRE:1, KBD:1, SAMP:1, SVG:1, CANVAS:1, IFRAME:1, OPTION:1, TITLE:1, NAV:1, HEADER:1, FOOTER:1, ASIDE:1, FORM:1, SELECT:1, BUTTON:1, INPUT:1 };
            var walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, null);
            var parts = [], total = 0, truncated = false, n;
            while ((n = walker.nextNode())) {
              var v = n.nodeValue;
              if (!v) continue;
              var t = v.trim();
              if (t.length < 2) continue;
              var p = n.parentElement;
              if (!p) continue;
              if (skip[p.tagName]) continue;
              if (p.isContentEditable) continue;
              if (p.closest('nav, header, footer, aside, form, [aria-hidden="true"]')) continue;
              if (total + t.length > MAX) {
                var room = MAX - total;
                if (room > 0) parts.push(t.slice(0, room));
                truncated = true;
                break;
              }
              parts.push(t);
              total += t.length;
            }
            return JSON.stringify({ ok: true, title: title, url: url, selection: "", text: parts.join("\n"), fromSelection: false, hasPassword: hasPassword, truncated: truncated });
          } catch (e) {
            return JSON.stringify({ ok: false, error: String(e) });
          }
        })()
        """;

    public sealed record Result(
        string Title,
        string Url,
        string Host,
        string Text,
        bool Truncated,
        bool FromSelection,
        bool HasPassword);

    public static async Task<Result?> CaptureAsync(CoreWebView2 core)
    {
        try
        {
            var raw = await core.ExecuteScriptAsync(CaptureScript);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return null;
            // ExecuteScriptAsync JSON-encodes its result: a script
            // returning JSON.stringify(...) arrives as a quoted JSON
            // string, so unwrap it before parsing the inner object
            // (same two-step as PageTranslator/DevToolsPage).
            var inner = JsonSerializer.Deserialize<string>(raw);
            if (string.IsNullOrWhiteSpace(inner)) return null;
            using var doc = JsonDocument.Parse(inner);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                return null;

            string Get(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? ""
                    : "";
            bool GetBool(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            bool fromSelection = GetBool("fromSelection");
            string text = fromSelection ? Get("selection") : Get("text");
            text = string.Join("\n",
                text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0));
            bool truncated = GetBool("truncated");
            if (text.Length > MaxChars)
            {
                text = text[..MaxChars];
                truncated = true;
            }

            string url = Get("url");
            string host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
            return new Result(
                Get("title"), url, host, text, truncated, fromSelection, GetBool("hasPassword"));
        }
        catch
        {
            return null;
        }
    }
}
