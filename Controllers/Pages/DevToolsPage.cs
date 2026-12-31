using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // Developer tools page (app://devtools): native WebView2 DevTools plus
    // on-demand, memory-only extraction (cookies / storage / live headers /
    // token scan) from a chosen tab of this account. Nothing extracted here
    // is persisted (no database, no logs): values stay masked on screen and
    // reach the clipboard only through an explicit Copy click (WkCopy, which
    // keeps secrets out of clipboard history and clears them after 30s).
    private string? _devtoolsTabId;
    private readonly HashSet<string> _devHeaderCaptureOn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DevHeaderEntry>> _devHeaders = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<CoreWebView2, string> _devCoreTab = new();
    private IReadOnlyList<CoreWebView2Cookie> _devLastCookies = new List<CoreWebView2Cookie>();
    private string? _devLastCookiesTabId;

    private sealed class DevHeaderEntry
    {
        public required string Kind { get; init; }      // "Request" | "Response"
        public required string Method { get; init; }    // HTTP method, or status code
        public required string Url { get; init; }
        public required string Name { get; init; }
        public required string Value { get; init; }     // memory only, shown masked
    }

    private sealed class DevFound
    {
        public required string Label { get; init; }
        public required string Source { get; init; }
        public required string Value { get; init; }     // memory only, shown masked
    }

    private static readonly Regex DevRxJwt = new(
        @"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}\b", RegexOptions.Compiled);
    private static readonly Regex DevRxBearer = new(
        @"\bBearer\s+([A-Za-z0-9._~+/=-]{12,})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DevRxKeyValue = new(
        @"\b(access[_-]?token|auth[_-]?token|api[_-]?key|x-api-key|client[_-]?secret|secret|token)\b\s*[:=]\s*['""]?([A-Za-z0-9._~+/=-]{8,})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DevRxKnown = new(
        @"\b(sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|AIza[A-Za-z0-9_-]{20,})\b", RegexOptions.Compiled);

    private const string DevStorageScript = """
        (() => {
          const dump = (s) => { const o = {}; try { for (let i = 0; i < s.length; i++) { const k = s.key(i); o[k] = s.getItem(k); } } catch (e) {} return o; };
          let cookie = '';
          try { cookie = document.cookie || ''; } catch (e) {}
          return JSON.stringify({ local: dump(localStorage), session: dump(sessionStorage), cookie: cookie });
        })()
        """;

    private FrameworkElement BuildDevToolsPage(Account account)
    {
        var webTabs = TabsOf(account.Id).Where(t => !t.IsInternal).ToList();
        BrowserTab? Target()
        {
            var picked = webTabs.FirstOrDefault(t => t.Id == _devtoolsTabId);
            return picked ?? webTabs.OrderByDescending(t => t.LastActiveUtc).FirstOrDefault();
        }

        var root = new StackPanel { Spacing = 12 };
        root.Children.Add(UiFactory.Text("Developer tools", 20, Pal.Ink, UiWeight.SemiBold));
        var note = UiFactory.Text(
            "Inspect a tab of this account: native DevTools, or extract its cookies, storage, live headers and likely tokens. Extraction runs only when you click, stays in memory, is never saved to the database or logs, and values stay masked until you copy them.",
            12, Pal.Muted);
        note.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(note);

        /* --------------------------------------------------------- target tab */

        var targetLabel = UiFactory.Text("Target tab", 12, Pal.Muted, UiWeight.Medium);
        root.Children.Add(targetLabel);
        var targetUrl = UiFactory.Text("", 11, Pal.Muted, trim: true);
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
            Background = Pal.Surface,
            Foreground = Pal.Ink,
            BorderBrush = Pal.Line,
            BorderThickness = new Thickness(1),
            MinHeight = 36,
        };
        foreach (var t in webTabs)
        {
            var host = ServiceCatalog.HostOf(t.Url);
            combo.Items.Add($"{(string.IsNullOrWhiteSpace(t.Title) ? host : t.Title)} — {host}");
        }
        var initialTarget = Target();
        if (initialTarget is not null)
        {
            _devtoolsTabId = initialTarget.Id;
            combo.SelectedIndex = webTabs.IndexOf(initialTarget);
            targetUrl.Text = initialTarget.Url;
        }
        else
        {
            combo.IsEnabled = false;
            targetUrl.Text = Localizer.T("No website tab is open in this account.");
        }
        AutomationProperties.SetName(combo, "Target tab");
        ToolTipService.SetToolTip(combo, Localizer.T("Target tab"));
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0 || combo.SelectedIndex >= webTabs.Count) return;
            var t = webTabs[combo.SelectedIndex];
            _devtoolsTabId = t.Id;
            targetUrl.Text = t.Url;
        };
        root.Children.Add(combo);
        root.Children.Add(targetUrl);

        /* ------------------------------------------------------------- helpers */

        Button DevButton(string text, Action click, bool primary = false)
        {
            var b = UiFactory.PillButton(Pal, text, primary, 34);
            AutomationProperties.SetName(b, text);
            ToolTipService.SetToolTip(b, text);
            b.Click += (_, _) => click();
            return b;
        }

        StackPanel DevButtonsRow(params Button[] buttons)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var b in buttons) row.Children.Add(b);
            return row;
        }

        TextBlock DevStatus(string initial = "")
        {
            var tb = UiFactory.Text(initial, 12, Pal.Muted);
            tb.TextWrapping = TextWrapping.Wrap;
            return tb;
        }

        FrameworkElement DevValueRow(string title, string meta, string secret)
        {
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 2, 0, 2) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(UiFactory.Text(title, 13, Pal.Ink, UiWeight.Medium, trim: true));
            var metaText = string.IsNullOrEmpty(meta) ? DevMask(secret) : $"{DevMask(secret)}  ·  {meta}";
            texts.Children.Add(UiFactory.Text(metaText, 11, Pal.Muted, trim: true));
            Grid.SetColumn(texts, 0);
            grid.Children.Add(texts);
            var copy = DevButton("Copy", () => WkCopy(secret));
            AutomationProperties.SetName(copy, $"Copy {title}");
            ToolTipService.SetToolTip(copy, Localizer.T("Copy"));
            copy.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(copy, 1);
            grid.Children.Add(copy);
            return grid;
        }

        Border DevSection(string heading, string? description, params UIElement[] children)
        {
            var inner = new StackPanel { Spacing = 8, Padding = new Thickness(16) };
            inner.Children.Add(UiFactory.Text(heading, 14, Pal.Ink, UiWeight.SemiBold));
            if (!string.IsNullOrEmpty(description))
            {
                var d = UiFactory.Text(description!, 12, Pal.Muted);
                d.TextWrapping = TextWrapping.Wrap;
                inner.Children.Add(d);
            }
            foreach (var child in children) inner.Children.Add(child);
            return CardShell(Pal, inner);
        }

        async Task<CoreWebView2?> DevCoreOfAsync(BrowserTab target)
        {
            await EnsureTabViewAsync(target);
            return target.View?.CoreWebView2;
        }

        bool DevNeedTarget(TextBlock status)
        {
            if (Target() is not null) return true;
            status.Text = Localizer.T("Open a website tab first.");
            return false;
        }

        /* ------------------------------------------------------- native DevTools */

        var nativeStatus = DevStatus();
        var nativeSection = DevSection("Native DevTools",
            "Opens the full Chromium DevTools window (Elements, Console, Network, Sources, Application) for the target tab.",
            DevButtonsRow(DevButton("Open DevTools (F12)", () => _ = DevOpenNativeUiAsync(Target(), nativeStatus), primary: true)),
            nativeStatus);
        root.Children.Add(nativeSection);

        /* ---------------------------------------------------------------- cookies */

        var cookieStatus = DevStatus();
        var cookieResults = new StackPanel { Spacing = 4 };
        async Task ExtractCookiesAsync()
        {
            if (!DevNeedTarget(cookieStatus)) return;
            var t = Target()!;
            var core = await DevCoreOfAsync(t);
            if (core is null) { cookieStatus.Text = Localizer.T("The target tab has not loaded yet."); return; }
            string url = string.IsNullOrWhiteSpace(core.Source) ? t.Url : core.Source;
            IReadOnlyList<CoreWebView2Cookie> cookies;
            try { cookies = await core.CookieManager.GetCookiesAsync(url); }
            catch { cookieStatus.Text = Localizer.T("Could not read this site's cookies."); return; }
            _devLastCookies = cookies;
            _devLastCookiesTabId = t.Id;
            cookieResults.Children.Clear();
            foreach (var c in cookies)
            {
                var meta = new List<string> { c.Domain ?? "", c.Path ?? "" };
                meta.Add(c.IsSession ? Localizer.T("Session") : c.Expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                if (c.IsHttpOnly) meta.Add("HttpOnly");
                if (c.IsSecure) meta.Add("Secure");
                cookieResults.Children.Add(DevValueRow(c.Name ?? "", string.Join(" · ", meta.Where(m => m.Length > 0)), c.Value ?? ""));
            }
            if (cookies.Count == 0)
                cookieResults.Children.Add(UiFactory.Text("No cookies for this URL.", 12, Pal.Muted));
            cookieStatus.Text = Localizer.F("{0} cookies found for this site.", cookies.Count);
        }
        var cookiesSection = DevSection("Cookies",
            "All cookies for the target site, read by the host — including HttpOnly cookies that page JavaScript cannot see.",
            DevButtonsRow(
                DevButton("Extract cookies", () => _ = ExtractCookiesAsync()),
                DevButton("Copy Cookie header", () =>
                {
                    var t = Target();
                    if (t is null || _devLastCookiesTabId != t.Id || _devLastCookies.Count == 0)
                    {
                        cookieStatus.Text = Localizer.T("Extract cookies first.");
                        return;
                    }
                    WkCopy(string.Join("; ", _devLastCookies.Select(c => $"{c.Name}={c.Value}")));
                    cookieStatus.Text = Localizer.T("Copied");
                })),
            cookieStatus,
            cookieResults);
        root.Children.Add(cookiesSection);

        /* ---------------------------------------------------------------- storage */

        var storageStatus = DevStatus();
        var storageResults = new StackPanel { Spacing = 4 };
        async Task ExtractStorageAsync()
        {
            if (!DevNeedTarget(storageStatus)) return;
            var t = Target()!;
            var core = await DevCoreOfAsync(t);
            if (core is null) { storageStatus.Text = Localizer.T("The target tab has not loaded yet."); return; }
            var inner = await DevExecStringAsync(core, DevStorageScript);
            var entries = DevParseStorage(inner);
            storageResults.Children.Clear();
            foreach (var (store, key, value) in entries)
                storageResults.Children.Add(DevValueRow(key, store, value));
            if (entries.Count == 0)
                storageResults.Children.Add(UiFactory.Text("No storage entries found.", 12, Pal.Muted));
            storageStatus.Text = Localizer.F("{0} storage entries found.", entries.Count);
        }
        var storageSection = DevSection("Storage",
            "localStorage, sessionStorage and the page-visible cookies (document.cookie) of the target tab's main frame.",
            DevButtonsRow(DevButton("Extract storage", () => _ = ExtractStorageAsync())),
            storageStatus,
            storageResults);
        root.Children.Add(storageSection);

        /* ------------------------------------------------------------ live headers */

        var headerStatus = DevStatus();
        var headerResults = new StackPanel { Spacing = 4 };
        var toggleBtn = DevButton("Start capture", () => { });
        void FillHeaders()
        {
            var t = Target();
            headerResults.Children.Clear();
            if (t is null) { headerStatus.Text = ""; return; }
            var list = _devHeaders.TryGetValue(t.Id, out var l) ? l : new List<DevHeaderEntry>();
            bool on = _devHeaderCaptureOn.Contains(t.Id);
            if (toggleBtn.Content is TextBlock tb) tb.Text = Localizer.T(on ? "Stop capture" : "Start capture");
            AutomationProperties.SetName(toggleBtn, on ? "Stop capture" : "Start capture");
            headerStatus.Text = on
                ? Localizer.F("Capturing — {0} entries so far.", list.Count)
                : list.Count == 0 ? Localizer.T("Capture is off.") : Localizer.F("{0} entries captured.", list.Count);
            foreach (var e in list.AsEnumerable().Reverse().Take(60))
            {
                var meta = $"{e.Method} · {ServiceCatalog.HostOf(e.Url)}";
                headerResults.Children.Add(DevValueRow($"{e.Kind} · {e.Name}", meta, e.Value));
            }
            if (list.Count == 0)
                headerResults.Children.Add(UiFactory.Text("No headers captured yet.", 12, Pal.Muted));
        }
        async Task ToggleCaptureAsync()
        {
            if (!DevNeedTarget(headerStatus)) return;
            var t = Target()!;
            var core = t.View?.CoreWebView2;
            if (_devHeaderCaptureOn.Contains(t.Id))
            {
                _devHeaderCaptureOn.Remove(t.Id);
                try { core?.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All); } catch { }
                FillHeaders();
                return;
            }
            core = await DevCoreOfAsync(t);
            if (core is null) { headerStatus.Text = Localizer.T("The target tab has not loaded yet."); return; }
            DevWireHeaderCapture(core, t.Id);
            try { core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All); }
            catch { headerStatus.Text = Localizer.T("Could not start header capture."); return; }
            _devHeaderCaptureOn.Add(t.Id);
            FillHeaders();
        }
        toggleBtn.Click += (_, _) => _ = ToggleCaptureAsync();
        var headersSection = DevSection("Live headers",
            "Captures interesting request/response headers (Authorization, Cookie, API keys…) while the target tab browses. Switch to the target tab, load pages, then come back here. Memory only.",
            DevButtonsRow(toggleBtn, DevButton("Clear captured", () =>
            {
                var t = Target();
                if (t is not null && _devHeaders.TryGetValue(t.Id, out var l)) l.Clear();
                FillHeaders();
            })),
            headerStatus,
            headerResults);
        root.Children.Add(headersSection);
        FillHeaders();

        /* -------------------------------------------------------------- token scan */

        var scanStatus = DevStatus();
        var scanResults = new StackPanel { Spacing = 4 };
        async Task ScanTokensAsync()
        {
            if (!DevNeedTarget(scanStatus)) return;
            var t = Target()!;
            var core = await DevCoreOfAsync(t);
            if (core is null) { scanStatus.Text = Localizer.T("The target tab has not loaded yet."); return; }
            scanStatus.Text = Localizer.T("Scanning…");
            var found = new List<DevFound>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string label, string source, string? value)
            {
                if (found.Count >= 120 || string.IsNullOrWhiteSpace(value)) return;
                var v = value.Trim().Trim('"', '\'', ',', ';');
                if (v.Length < 8) return;
                if (seen.Add(v)) found.Add(new DevFound { Label = label, Source = source, Value = v });
            }
            void ScanText(string label, string source, string? text)
            {
                if (string.IsNullOrEmpty(text)) return;
                if (text!.Length > 2_000_000) text = text[..2_000_000];
                foreach (Match m in DevRxJwt.Matches(text)) Add("JWT", source, m.Value);
                foreach (Match m in DevRxBearer.Matches(text)) Add("Bearer token", source, m.Groups[1].Value);
                foreach (Match m in DevRxKeyValue.Matches(text)) Add(m.Groups[1].Value, source, m.Groups[2].Value);
                foreach (Match m in DevRxKnown.Matches(text)) Add("Known token format", source, m.Groups[1].Value);
            }

            string url = string.IsNullOrWhiteSpace(core.Source) ? t.Url : core.Source;

            // Page HTML (inline scripts, __NEXT_DATA__ and friends included).
            ScanText("Page HTML", "DOM", await DevExecStringAsync(core,
                "document.documentElement ? document.documentElement.outerHTML.slice(0, 1500000) : ''"));

            // Storage values.
            foreach (var (store, key, value) in DevParseStorage(await DevExecStringAsync(core, DevStorageScript)))
                ScanText(key, store, value);

            // Cookies (host-side, HttpOnly included).
            try
            {
                foreach (var c in await core.CookieManager.GetCookiesAsync(url))
                    ScanText($"Cookie {c.Name}", "Cookies", c.Value);
            }
            catch { }

            // Live-captured headers, if any.
            if (_devHeaders.TryGetValue(t.Id, out var captured))
                foreach (var e in captured.ToList())
                    ScanText($"Header {e.Name}", "Captured headers", e.Value);

            // External scripts referenced by the page (public bundles).
            var scriptUrls = (await DevExecStringAsync(core,
                "Array.from(document.scripts).map(s => s.src).filter(Boolean).slice(0, 25).join('\\n')"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (scriptUrls.Length > 0)
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                foreach (var scriptUrl in scriptUrls)
                {
                    if (found.Count >= 120) break;
                    try
                    {
                        var text = await client.GetStringAsync(scriptUrl);
                        ScanText("External script", ServiceCatalog.HostOf(scriptUrl),
                            text.Length > 500_000 ? text[..500_000] : text);
                    }
                    catch { }
                }
            }

            scanResults.Children.Clear();
            foreach (var f in found)
                scanResults.Children.Add(DevValueRow(f.Label, f.Source, f.Value));
            if (found.Count == 0)
                scanResults.Children.Add(UiFactory.Text("No token patterns found.", 12, Pal.Muted));
            scanStatus.Text = Localizer.F("Found {0} possible tokens.", found.Count);
        }
        var scanSection = DevSection("Token scan",
            "Searches the page HTML, its scripts, storage, cookies and captured headers for common token patterns (JWT, Bearer, API keys…).",
            DevButtonsRow(DevButton("Scan page for tokens", () => _ = ScanTokensAsync(), primary: true)),
            scanStatus,
            scanResults);
        root.Children.Add(scanSection);

        Localizer.Apply(root);
        return PageShell(PageScroll(root, 880, new Thickness(32, 24, 32, 24)));
    }

    /* ------------------------------------------------------------ native DevTools */

    private async Task DevOpenNativeUiAsync(BrowserTab? target, TextBlock status)
    {
        if (target is null)
        {
            status.Text = Localizer.T("Open a website tab first.");
            return;
        }
        await DevOpenNativeForTabAsync(target);
    }

    private async Task DevOpenNativeForCurrentAsync()
    {
        var account = ActiveAccount;
        if (account is null) return;
        var target = ActiveTab is { IsInternal: false } ? ActiveTab
            : _tabs.FirstOrDefault(t => t.Id == _devtoolsTabId && !t.IsInternal)
            ?? TabsOf(account.Id).Where(t => !t.IsInternal).OrderByDescending(t => t.LastActiveUtc).FirstOrDefault();
        if (target is null)
        {
            OpenInternalPage("devtools");
            return;
        }
        await DevOpenNativeForTabAsync(target);
    }

    private async Task DevOpenNativeForTabAsync(BrowserTab target)
    {
        await EnsureTabViewAsync(target);
        var core = target.View?.CoreWebView2;
        if (core is null) return;
        try { core.Settings.AreDevToolsEnabled = true; } catch { }
        try { core.OpenDevToolsWindow(); } catch { }
        // The DevTools window belongs to the WebView2 browser process and
        // can open behind this window (taskbar flash only). Raise it once
        // it appears; when already open this also lifts the existing window.
        await DevBringDevToolsToFrontAsync(target);
    }

    private delegate bool DevEnumWindowsCallback(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "EnumWindows")]
    private static extern bool DevEnumWindows(DevEnumWindowsCallback callback, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int DevGetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static extern bool DevIsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    private static extern bool DevIsIconic(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool DevShowWindow(IntPtr hWnd, int cmdShow);

    private static async Task DevBringDevToolsToFrontAsync(BrowserTab target)
    {
        try
        {
            var host = ServiceCatalog.HostOf(target.Url);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var hwnd = DevFindDevToolsWindow(host);
                if (hwnd != IntPtr.Zero)
                {
                    try
                    {
                        if (DevIsIconic(hwnd)) DevShowWindow(hwnd, 9); // SW_RESTORE
                        // Same foreground technique as FocusAppWindow
                        // (AppsPages.cs): attach to the foreground thread,
                        // a brief topmost pulse, then drop back to the top
                        // of the normal band (never left always-on-top).
                        uint current = GetCurrentThreadId();
                        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                        bool attached = false;
                        try
                        {
                            if (fgThread != 0 && fgThread != current)
                                attached = AttachThreadInput(current, fgThread, true);
                            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
                            BringWindowToTop(hwnd);
                            SetForegroundWindow(hwnd);
                            SetWindowPos(hwnd, HwndNoTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize);
                        }
                        finally
                        {
                            if (attached) AttachThreadInput(current, fgThread, false);
                        }
                    }
                    catch { }
                    return;
                }
                await Task.Delay(100);
            }
        }
        catch { }
    }

    private static IntPtr DevFindDevToolsWindow(string host)
    {
        var found = IntPtr.Zero;
        try
        {
            DevEnumWindowsCallback callback = (hWnd, _) =>
            {
                try
                {
                    if (!DevIsWindowVisible(hWnd)) return true;
                    var text = new StringBuilder(512);
                    if (DevGetWindowText(hWnd, text, text.Capacity) <= 0) return true;
                    var title = text.ToString();
                    if (!title.StartsWith("DevTools", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!string.IsNullOrEmpty(host) && !title.Contains(host, StringComparison.OrdinalIgnoreCase)) return true;
                    GetWindowThreadProcessId(hWnd, out var pid);
                    using var process = Process.GetProcessById((int)pid);
                    if (!string.Equals(process.ProcessName, "msedgewebview2", StringComparison.OrdinalIgnoreCase)) return true;
                    found = hWnd;
                    return false;
                }
                catch { return true; }
            };
            DevEnumWindows(callback, IntPtr.Zero);
        }
        catch { }
        return found;
    }

    /* ------------------------------------------------------------- header capture */

    private void DevWireHeaderCapture(CoreWebView2 core, string tabId)
    {
        if (!_devCoreTab.TryAdd(core, tabId)) return;
        core.WebResourceRequested += (_, e) => DevOnRequest(tabId, e);
        core.WebResourceResponseReceived += (_, e) => DevOnResponse(tabId, e);
    }

    private static bool DevIsInterestingHeader(string name)
    {
        var n = name.ToLowerInvariant();
        return n is "authorization" or "cookie" or "set-cookie" or "proxy-authorization"
            || n.Contains("token") || n.Contains("auth") || n.Contains("api")
            || n.Contains("secret") || n.EndsWith("key", StringComparison.Ordinal);
    }

    private void DevAddHeader(string tabId, DevHeaderEntry entry)
    {
        if (!DevIsInterestingHeader(entry.Name)) return;
        if (entry.Value.Length > 8192) entry = new DevHeaderEntry
        {
            Kind = entry.Kind, Method = entry.Method, Url = entry.Url,
            Name = entry.Name, Value = entry.Value[..8192],
        };
        if (!_devHeaders.TryGetValue(tabId, out var list))
        {
            list = new List<DevHeaderEntry>();
            _devHeaders[tabId] = list;
        }
        list.Add(entry);
        while (list.Count > 300) list.RemoveAt(0);
        _devtoolsTabId ??= tabId;
    }

    private void DevOnRequest(string tabId, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!_devHeaderCaptureOn.Contains(tabId)) return;
        try
        {
            var req = e.Request;
            foreach (var h in req.Headers)
                DevAddHeader(tabId, new DevHeaderEntry
                {
                    Kind = "Request", Method = req.Method ?? "", Url = req.Uri ?? "",
                    Name = h.Key ?? "", Value = h.Value ?? "",
                });
        }
        catch { }
    }

    private void DevOnResponse(string tabId, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (!_devHeaderCaptureOn.Contains(tabId)) return;
        try
        {
            var resp = e.Response;
            string status = resp.StatusCode.ToString(CultureInfo.InvariantCulture);
            foreach (var h in resp.Headers)
                DevAddHeader(tabId, new DevHeaderEntry
                {
                    Kind = "Response", Method = status, Url = e.Request.Uri ?? "",
                    Name = h.Key ?? "", Value = h.Value ?? "",
                });
        }
        catch { }
    }

    /* ------------------------------------------------------------------- helpers */

    private static string DevMask(string value)
    {
        if (value.Length == 0) return "(empty)";
        if (value.Length <= 8) return "••••••••";
        return $"{value[..4]}••••{value[^4..]}  ({value.Length})";
    }

    private static async Task<string> DevExecStringAsync(CoreWebView2 core, string script)
    {
        try
        {
            var result = await core.ExecuteScriptAsync(script);
            if (string.IsNullOrWhiteSpace(result) || result == "null") return "";
            using var doc = JsonDocument.Parse(result);
            return doc.RootElement.ValueKind == JsonValueKind.String
                ? doc.RootElement.GetString() ?? ""
                : result;
        }
        catch { return ""; }
    }

    // Parses the DevStorageScript JSON: local/session stores + document.cookie.
    private static List<(string Store, string Key, string Value)> DevParseStorage(string innerJson)
    {
        var rows = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(innerJson)) return rows;
        try
        {
            using var doc = JsonDocument.Parse(innerJson);
            var root = doc.RootElement;
            void Dump(string property, string storeLabel)
            {
                if (!root.TryGetProperty(property, out var obj) || obj.ValueKind != JsonValueKind.Object) return;
                foreach (var prop in obj.EnumerateObject())
                {
                    var v = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? ""
                        : prop.Value.GetRawText();
                    rows.Add((storeLabel, prop.Name, v));
                }
            }
            Dump("local", "Local storage");
            Dump("session", "Session storage");
            if (root.TryGetProperty("cookie", out var cookieEl)
                && cookieEl.ValueKind == JsonValueKind.String)
            {
                foreach (var part in (cookieEl.GetString() ?? "").Split(';'))
                {
                    var eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    var name = part[..eq].Trim();
                    var value = part[(eq + 1)..].Trim();
                    if (name.Length > 0) rows.Add(("Document cookie", name, value));
                }
            }
        }
        catch { }
        return rows;
    }
}
