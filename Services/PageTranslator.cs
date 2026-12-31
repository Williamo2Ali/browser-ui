using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace BrowserUI.Services;

// Translates the DOM text of a loaded web page into Arabic (or any target
// language) through Google's free translate endpoint. Requests are made
// from the host process (HttpClient), not from the page, so no CORS and
// no injected third-party script is needed; only plain text nodes are
// replaced, keeping the page layout and links intact. Originals are kept
// on the page (window.__buiTr) so "Show original" can restore them.
public static class PageTranslator
{
    private const string Endpoint = "https://translate.googleapis.com/translate_a/single";
    private static readonly HttpClient Http = CreateHttp();

    // A browser User-Agent: the bare HttpClient UA gets the Google endpoint's
    // HTML "automated queries" page more often than a browser UA does.
    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        return client;
    }
    private const int MaxNodes = 900;
    private const int MaxChars = 45000;
    // Batching: up to this many texts (or total source chars) ride in a
    // single request, joined by newlines (see TranslateBatchAsync).
    private const int MaxBatchTexts = 25;
    private const int MaxBatchChars = 1000;
    // MyMemory accepts roughly 500 chars per call, so its batches are
    // re-chunked to this size when Google is unreachable.
    private const int MaxMyMemoryBatchChars = 450;

    private const string CollectScript = """
        (function () {
          try {
            if (window.__buiTr && window.__buiTr.nodes && window.__buiTr.nodes.length) {
              return JSON.stringify({ texts: window.__buiTr.texts || [], already: true });
            }
            var skip = { SCRIPT:1, STYLE:1, NOSCRIPT:1, TEXTAREA:1, CODE:1, PRE:1, KBD:1, SAMP:1, SVG:1, CANVAS:1, IFRAME:1, OPTION:1, TITLE:1 };
            var root = document.body || document.documentElement;
            if (!root) return JSON.stringify({ texts: [], already: false });
            var isHidden = function (el) {
              var e = el;
              while (e && e.nodeType === 1) {
                var cs = null;
                try { cs = window.getComputedStyle(e); } catch (err) { }
                if (cs && (cs.display === 'none' || cs.visibility === 'hidden')) return true;
                e = e.parentElement;
              }
              return false;
            };
            var walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, null);
            var nodes = [], texts = [], total = 0, n;
            while ((n = walker.nextNode())) {
              if (nodes.length >= 900 || total >= 45000) break;
              var v = n.nodeValue;
              if (!v) continue;
              var t = v.trim();
              if (t.length < 2) continue;
              if (!/[A-Za-z\u00C0-\u024F\u0400-\u04FF\u0600-\u06FF\u0900-\u097F\u4E00-\u9FFF\u3040-\u30FF\uAC00-\uD7AF]/.test(t)) continue;
              var p = n.parentElement;
              if (!p) continue;
              if (skip[p.tagName]) continue;
              if (p.isContentEditable) continue;
              if (p.closest('[translate="no"], .notranslate, [contenteditable="true"], [aria-hidden="true"]')) continue;
              if (isHidden(p)) continue;
              nodes.push(n);
              texts.push(t);
              total += t.length;
            }
            window.__buiTr = { nodes: nodes, originals: nodes.map(function (x) { return x.nodeValue; }), texts: texts };
            return JSON.stringify({ texts: texts, already: false });
          } catch (e) { return JSON.stringify({ texts: [], already: false }); }
        })()
        """;

    private const string RestoreScript = """
        (function () {
          try {
            var tr = window.__buiTr;
            if (!tr || !tr.nodes) return false;
            for (var i = 0; i < tr.nodes.length; i++) {
              try { tr.nodes[i].nodeValue = tr.originals[i]; } catch (e) { }
            }
            window.__buiTr = null;
            return true;
          } catch (e) { return false; }
        })()
        """;

    private const string PageLangScript = """
        (function () {
          var l = (document.documentElement.getAttribute('lang') || '').toLowerCase();
          return l;
        })()
        """;

    // Returns the page's declared language code ("" when undeclared).
    public static async Task<string> GetPageLanguageAsync(CoreWebView2 core)
    {
        try
        {
            var raw = await core.ExecuteScriptAsync(PageLangScript);
            var value = JsonSerializer.Deserialize<string>(raw) ?? "";
            return value.Trim();
        }
        catch
        {
            return "";
        }
    }

    // True when the page already declares the target language.
    public static async Task<bool> IsPageInLanguageAsync(CoreWebView2 core, string language)
    {
        var lang = await GetPageLanguageAsync(core);
        return lang.StartsWith(language, StringComparison.OrdinalIgnoreCase);
    }

    // Translates the page in place. Returns false when the page has no
    // translatable text or the service could not be reached.
    public static async Task<bool> TranslateAsync(CoreWebView2 core, string targetLanguage = "ar")
    {
        var raw = await core.ExecuteScriptAsync(CollectScript);
        var collected = JsonSerializer.Deserialize<string>(raw);
        if (string.IsNullOrEmpty(collected)) return false;
        using var doc = JsonDocument.Parse(collected);
        var root = doc.RootElement;
        // "already" only means this document was collected once (its nodes
        // and texts are stored on the page). It must NOT short-circuit to
        // success: a previous attempt can collect and then fail every
        // request, and returning true here claimed a translation that never
        // happened. Fall through and translate the stored texts.
        if (!root.TryGetProperty("texts", out var textsEl)) return false;
        var texts = new List<string>();
        foreach (var t in textsEl.EnumerateArray())
        {
            var s = t.GetString();
            if (!string.IsNullOrEmpty(s)) texts.Add(s);
        }
        if (texts.Count == 0) return true;

        // Deduplicate: pages repeat the same labels many times. Texts that
        // are already in the target (pure Arabic when translating to
        // Arabic) are excluded from the requests; applying by source
        // text (see ApplyTranslationsAsync) leaves them untouched.
        var unique = texts
            .Where(s => !(targetLanguage == "ar" && IsArabicText(s)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (unique.Count == 0) return true; // every text is already in the target language
        // Texts travel in batches (one request per batch, not per text)
        // and each finished batch is applied to the page immediately, so
        // the translation appears progressively instead of after every
        // request has completed.
        var translated = new Dictionary<string, string>(StringComparer.Ordinal);
        var batches = BuildBatches(unique, MaxBatchTexts, MaxBatchChars);
        using var gate = new SemaphoreSlim(8);
        var pending = batches.Select(async batch =>
        {
            await gate.WaitAsync();
            try
            {
                return await TranslateBatchAsync(batch, targetLanguage);
            }
            catch
            {
                // A single failed batch simply stays untranslated.
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            Dictionary<string, string> part;
            try { part = await done; }
            catch { continue; }
            if (part.Count == 0) continue;
            foreach (var kv in part) translated[kv.Key] = kv.Value;
            await ApplyTranslationsAsync(core, part);
        }
        return translated.Count > 0;
    }

    private static List<List<string>> BuildBatches(List<string> texts, int maxTexts, int maxChars)
    {
        var batches = new List<List<string>>();
        var current = new List<string>();
        int chars = 0;
        foreach (string text in texts)
        {
            int len = text.Length + 1; // +1 for the newline joining it
            if (current.Count > 0 && (current.Count >= maxTexts || chars + len > maxChars))
            {
                batches.Add(current);
                current = new List<string>();
                chars = 0;
            }
            current.Add(text);
            chars += len;
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    // Translates one batch with as few requests as possible: the whole
    // batch joined by newlines to Google first; if the answer's line
    // count does not line up 1:1 with the batch (endpoint blocked,
    // lines merged/split), the batch is retried in MyMemory-sized
    // chunks, and a chunk that still does not line up falls back to one
    // request per text. Correctness always wins over speed: a mapping
    // is only accepted when every source text got its own line back.
    private static async Task<Dictionary<string, string>> TranslateBatchAsync(List<string> batch, string target)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (batch.Count == 0) return result;
        if (batch.Count == 1)
        {
            var single = await TranslateTextAsync(batch[0], target);
            if (!string.IsNullOrEmpty(single)) result[batch[0]] = single;
            return result;
        }

        string joined = JoinBatch(batch);
        if (TryMapBatch(await TryGoogleAsync(joined, target), batch, result)) return result;

        foreach (var chunk in BuildBatches(batch, MaxBatchTexts, MaxMyMemoryBatchChars))
        {
            if (TryMapBatch(await TryMyMemoryAsync(JoinBatch(chunk), target), chunk, result))
                continue;
            foreach (string source in chunk)
            {
                var one = await TranslateTextAsync(source, target);
                if (!string.IsNullOrEmpty(one)) result[source] = one;
            }
        }
        return result;
    }

    // Batch texts are trimmed single lines; flatten any internal
    // newlines so the joined text has exactly one line per source text.
    private static string JoinBatch(List<string> batch) =>
        string.Join("\n", batch.Select(s => s.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ")));

    private static bool TryMapBatch(string? translated, List<string> batch, Dictionary<string, string> result)
    {
        if (string.IsNullOrWhiteSpace(translated)) return false;
        var lines = translated.TrimEnd('\r', '\n').Split('\n')
            .Select(line => line.TrimEnd('\r').Trim())
            .ToList();
        if (lines.Count != batch.Count || lines.Any(line => line.Length == 0)) return false;
        for (int i = 0; i < batch.Count; i++) result[batch[i]] = lines[i];
        return true;
    }

    // Applies one finished batch to the collected nodes right away.
    // Lookup is by the collected (trimmed) source text, so duplicate
    // nodes sharing a text are all updated by the same entry.
    private static async Task ApplyTranslationsAsync(CoreWebView2 core, Dictionary<string, string> mapping)
    {
        if (mapping.Count == 0) return;
        var payload = JsonSerializer.Serialize(mapping);
        var applyScript =
            "(function (m) { try { var tr = window.__buiTr; if (!tr || !tr.nodes) return 0; var c = 0;" +
            " for (var i = 0; i < tr.nodes.length; i++) {" +
            " if (!Object.prototype.hasOwnProperty.call(m, tr.texts[i])) continue; var t = m[tr.texts[i]]; if (!t) continue;" +
            " var node = tr.nodes[i]; var v = node.nodeValue; if (!v) continue;" +
            " var lead = (v.match(/^\\s*/) || [''])[0]; var trail = (v.match(/\\s*$/) || [''])[0];" +
            " var next = lead + t + trail; if (v !== next) { node.nodeValue = next; c++; } }" +
            " return c; } catch (e) { return 0; } })(" + payload + ")";
        try { await core.ExecuteScriptAsync(applyScript); }
        catch { }
    }

    public static async Task RestoreAsync(CoreWebView2 core)
    {
        try { await core.ExecuteScriptAsync(RestoreScript); }
        catch { }
    }

    private static bool IsArabicText(string text) =>
        text.Any(c => c >= '\u0600' && c <= '\u06FF') && !text.Any(char.IsAsciiLetter);

    // One phrase through the free endpoints. Google ("client=gtx", no key)
    // first because it auto-detects the source language; MyMemory is the
    // fallback for networks where Google's endpoint answers with an HTML
    // "automated queries" page instead of JSON (parsing that threw and
    // failed every single phrase, which made translation to Arabic look
    // completely broken). Very long nodes go straight to Google - MyMemory
    // rejects them.
    private static async Task<string> TranslateTextAsync(string text, string target)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var viaGoogle = await TryGoogleAsync(text, target);
        if (!string.IsNullOrEmpty(viaGoogle)) return viaGoogle;
        if (text.Length > 450) return "";
        return await TryMyMemoryAsync(text, target);
    }

    private static async Task<string> TryGoogleAsync(string text, string target)
    {
        try
        {
            var url = $"{Endpoint}?client=gtx&sl=auto&tl={Uri.EscapeDataString(target)}&dt=t&q={Uri.EscapeDataString(text)}";
            using var response = await Http.GetAsync(url);
            if (!response.IsSuccessStatusCode) return "";
            var body = await response.Content.ReadAsStringAsync();
            // A blocked request comes back as an HTML page, not JSON.
            if (!body.TrimStart().StartsWith("[", StringComparison.Ordinal)) return "";
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return "";
            var sb = new StringBuilder();
            foreach (var segment in doc.RootElement[0].EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Array || segment.GetArrayLength() == 0) continue;
                if (segment[0].ValueKind == JsonValueKind.String)
                    sb.Append(segment[0].GetString());
            }
            return sb.Length == 0 ? "" : sb.ToString();
        }
        catch { return ""; }
    }

    // MyMemory free endpoint (no key): langpair=<source>|<target>. The
    // source language is guessed from the phrase's script (the endpoint
    // has no auto-detect); Latin-script phrases are assumed English, which
    // covers the overwhelming majority of pages opened for translation.
    private static async Task<string> TryMyMemoryAsync(string text, string target)
    {
        try
        {
            var source = DetectSourceLanguage(text);
            var targetPrimary = target.Split('-', '_')[0];
            if (string.Equals(source, targetPrimary, StringComparison.OrdinalIgnoreCase))
                return "";
            var url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={source}|{Uri.EscapeDataString(target)}";
            using var response = await Http.GetAsync(url);
            if (!response.IsSuccessStatusCode) return "";
            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";
            if (root.TryGetProperty("quotaFinished", out var quota) && quota.ValueKind == JsonValueKind.True)
                return "";
            if (root.TryGetProperty("responseData", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("translatedText", out var translated)
                && translated.ValueKind == JsonValueKind.String)
            {
                var value = translated.GetString();
                if (!string.IsNullOrWhiteSpace(value) && !value.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
                    return value.Trim();
            }
            return "";
        }
        catch { return ""; }
    }

    private static string DetectSourceLanguage(string text)
    {
        foreach (var c in text)
        {
            if (c >= '\u0600' && c <= '\u06FF') return "ar";
            if (c >= '\u0400' && c <= '\u04FF') return "ru";
            if (c >= '\u0590' && c <= '\u05FF') return "he";
            if (c >= '\u0900' && c <= '\u097F') return "hi";
            if (c >= '\u3040' && c <= '\u30FF') return "ja";
            if (c >= '\uAC00' && c <= '\uD7AF') return "ko";
            if (c >= '\u4E00' && c <= '\u9FFF') return "zh";
        }
        return "en";
    }
}
