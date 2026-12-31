using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using System.Text.Json;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;
using Material.Icons;
using Material.Icons.WinUI3;

namespace BrowserUI;

public sealed partial class MainWindow
{
    /* --------------------------------------------------------------- fullscreen + suspend */

    private Windows.Graphics.PointInt32 _fsPrevPos;
    private Windows.Graphics.SizeInt32 _fsPrevSize;

    private void UpdateFullscreen(bool fullscreen)
    {
        var presenter = AppWin.Presenter as Microsoft.UI.Windowing.OverlappedPresenter;
        if (presenter is null) return;
        if (fullscreen)
        {
            if (_fullScreenActive) return;
            _fsPrevPos = AppWin.Position;
            _fsPrevSize = AppWin.Size;
            _fullScreenActive = true;
            presenter.SetBorderAndTitleBar(false, false);
            var display = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
                AppWin.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            AppWin.MoveAndResize(display.OuterBounds);
        }
        else if (_fullScreenActive)
        {
            _fullScreenActive = false;
            presenter.SetBorderAndTitleBar(true, false);
            AppWin.MoveAndResize(new Windows.Graphics.RectInt32(
                _fsPrevPos.X, _fsPrevPos.Y, _fsPrevSize.Width, _fsPrevSize.Height));
        }
    }

    private void StartSuspendTimer()
    {
        _suspendTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _suspendTimer.Tick += (_, _) => SuspendIdleTabs();
        _suspendTimer.Start();
    }

    private void SuspendIdleTabs()
    {
        int minutes = _store.Data.Settings.SuspendAfterMinutes;
        if (minutes <= 0) return;
        var deadline = DateTime.UtcNow.AddMinutes(-minutes);
        foreach (var tab in _tabs.ToList())
        {
            if (tab.IsInternal || !tab.ViewCreated || tab.Suspended) continue;
            if (tab == ActiveTab) continue;
            if (tab.LastActiveUtc > deadline) continue;
            _ = SuspendTabAsync(tab);
        }
    }

    private async Task SuspendTabAsync(BrowserTab tab)
    {
        try
        {
            var core = tab.View?.CoreWebView2;
            if (core is null) return;
            if (!core.IsSuspended) await core.TrySuspendAsync();
            tab.Suspended = true;
        }
        catch
        {
            // Suspension is best-effort; the tab simply stays alive.
        }
    }

    /* --------------------------------------------------------------- find in page + zoom */

    // NOTE: this WebView2 projection exposes no native find API. The old
    // fallback (window.find(text) on Enter/Next only) never searched while
    // typing and did not wrap around, so it looked completely broken.
    // Find now runs live as the user types: the page script collects every
    // match as a Range, paints all of them plus the current one through the
    // CSS Highlight API (which draws regardless of the host text box having
    // focus), and reports total/current for the count label. window.find
    // with wrap-around stays as the fallback where Highlight is missing.
    private const string FindScript = """
        (function () {
          var holder = window.__buiFindState || (window.__buiFindState = { q: '', idx: -1 });
          function cleanup() {
            try {
              if (window.CSS && CSS.highlights) {
                CSS.highlights.delete('bui-find-all');
                CSS.highlights.delete('bui-find-cur');
              }
            } catch (e) { }
          }
          function buildRanges(q) {
            var ranges = [];
            var root = document.body || document.documentElement;
            if (!root) return ranges;
            var skip = { SCRIPT: 1, STYLE: 1, NOSCRIPT: 1, TEXTAREA: 1, TEMPLATE: 1 };
            var walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, null);
            var needle = q.toLowerCase();
            var node;
            while ((node = walker.nextNode())) {
              var v = node.nodeValue || '';
              var p = node.parentElement;
              if (!p || skip[p.tagName] || p.isContentEditable) continue;
              var hay = v.toLowerCase();
              var at = hay.indexOf(needle);
              while (at >= 0) {
                var r = document.createRange();
                r.setStart(node, at);
                r.setEnd(node, at + q.length);
                ranges.push(r);
                at = hay.indexOf(needle, at + Math.max(1, q.length));
              }
            }
            return ranges;
          }
          window.__buiFind = function (q, mode) {
            try {
              cleanup();
              if (!q) { holder.q = ''; holder.idx = -1; return JSON.stringify({ total: 0, current: 0 }); }
              var ranges = buildRanges(q);
              if (!ranges.length) { holder.q = q; holder.idx = -1; return JSON.stringify({ total: 0, current: 0 }); }
              var idx = 0;
              if (holder.q === q && holder.idx >= 0) {
                if (mode === 'next') idx = (holder.idx + 1) % ranges.length;
                else if (mode === 'prev') idx = (holder.idx - 1 + ranges.length) % ranges.length;
                else idx = Math.min(holder.idx, ranges.length - 1);
              }
              holder.q = q;
              holder.idx = idx;
              var done = false;
              try {
                if (window.CSS && CSS.highlights && typeof Highlight !== 'undefined') {
                  var st = document.getElementById('__buiFindStyle');
                  if (!st) {
                    st = document.createElement('style');
                    st.id = '__buiFindStyle';
                    (document.head || document.documentElement).appendChild(st);
                  }
                  st.textContent = '::highlight(bui-find-all){background-color:#ffe58a;color:#111111}::highlight(bui-find-cur){background-color:#ff8a3d;color:#111111}';
                  var all = new Highlight();
                  for (var i = 0; i < ranges.length; i++) all.add(ranges[i]);
                  var cur = new Highlight();
                  cur.add(ranges[idx]);
                  CSS.highlights.set('bui-find-all', all);
                  CSS.highlights.set('bui-find-cur', cur);
                  done = true;
                }
              } catch (e) { }
              if (!done) {
                try { window.getSelection().removeAllRanges(); window.find(q, false, false, true); } catch (e) { }
              }
              try {
                var el = ranges[idx].startContainer.parentElement;
                if (el && el.scrollIntoView) el.scrollIntoView({ block: 'nearest' });
              } catch (e) { }
              return JSON.stringify({ total: ranges.length, current: idx + 1 });
            } catch (e) {
              return JSON.stringify({ total: 0, current: 0 });
            }
          };
        })()
        """;

    private DispatcherTimer? _findTimer;

    private DispatcherTimer FindTimer => _findTimer ??= CreateFindTimer();

    private DispatcherTimer CreateFindTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        timer.Tick += (_, _) => { timer.Stop(); _ = RunFindAsync(FindBox.Text, "first"); };
        return timer;
    }

    private void OpenFindBar()
    {
        if (ActiveTab is not { IsInternal: false }) return;
        FindBarHost.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
        if (!string.IsNullOrWhiteSpace(FindBox.Text)) _ = RunFindAsync(FindBox.Text, "first");
    }

    private void CloseFindBar()
    {
        FindBarHost.Visibility = Visibility.Collapsed;
        _ = StopFindAsync();
    }

    private async Task RunFindAsync(string text, string mode = "next")
    {
        try
        {
            var core = ActiveTab?.View?.CoreWebView2;
            if (core is null) return;
            if (string.IsNullOrEmpty(text))
            {
                await core.ExecuteScriptAsync(FindScript + "\nwindow.__buiFind('', 'clear');");
                UpdateFindCount(0, 0, text);
                return;
            }
            var q = JsonSerializer.Serialize(text);
            var m = JsonSerializer.Serialize(mode);
            var raw = await core.ExecuteScriptAsync(FindScript + $"\nwindow.__buiFind({q}, {m});");
            int total = 0, current = 0;
            var json = JsonSerializer.Deserialize<string>(raw);
            if (!string.IsNullOrEmpty(json))
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("total", out var t)) total = t.GetInt32();
                if (doc.RootElement.TryGetProperty("current", out var c)) current = c.GetInt32();
            }
            UpdateFindCount(total, current, text);
        }
        catch { }
    }

    private void UpdateFindCount(int total, int current, string query)
    {
        if (total <= 0)
        {
            FindCount.Text = string.IsNullOrEmpty(query) ? "" : Localizer.T("No results");
            FindCount.Foreground = Pal.Danger;
        }
        else
        {
            FindCount.Text = $"{current}/{total}";
            FindCount.Foreground = Pal.Muted;
        }
    }

    private async Task StopFindAsync()
    {
        try
        {
            var core = ActiveTab?.View?.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync(FindScript + "\nwindow.__buiFind('', 'clear'); window.getSelection()?.removeAllRanges();");
        }
        catch { }
        UpdateFindCount(0, 0, "");
    }

    // Experimental zoom/print for the Chrome menu (⋮): this WebView2
    // projection exposes no ZoomFactor and no print API, so both fall
    // back to page script — CSS `zoom` on the document element (Chromium
    // honors it, unlike a transform, without breaking layout) and
    // window.print() for the print dialog, mirroring the find fallback.
    private double AdjustActiveTabZoom(double delta)
    {
        var tab = ActiveTab;
        if (tab is null || tab.IsInternal) return 1.0;
        tab.Zoom = Math.Clamp(Math.Round(tab.Zoom + delta, 2), 0.5, 2.0);
        _ = ApplyZoomAsync(tab);
        return tab.Zoom;
    }

    private async Task ApplyZoomAsync(BrowserTab tab)
    {
        try
        {
            var core = tab.View?.CoreWebView2;
            if (core is null) return;
            // Effective zoom = the tab's page zoom (seeded from the
            // Default page zoom setting, adjustable per tab from the ⋮
            // menu) times the font size preset from Settings.
            double fontFactor = _store.Data.Settings.FontSizePercent / 100.0;
            double effective = Math.Round(tab.Zoom * fontFactor, 2);
            var script = effective == 1.0
                ? "document.documentElement.style.zoom = '';"
                : $"document.documentElement.style.zoom = '{effective.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}';";
            await core.ExecuteScriptAsync(script);
        }
        catch { }
    }

    private async Task PrintActiveTabAsync()
    {
        try
        {
            var core = ActiveTab?.View?.CoreWebView2;
            if (core is null || ActiveTab is not { IsInternal: false }) return;
            await core.ExecuteScriptAsync("window.print();");
        }
        catch { }
    }

    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = RunFindAsync(FindBox.Text);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseFindBar();
        }
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Live search while typing (debounced): the old bar only searched
        // on Enter/Next, so typing alone appeared to do nothing at all.
        FindTimer.Stop();
        if (string.IsNullOrEmpty(FindBox.Text))
        {
            _ = RunFindAsync("", "clear");
            return;
        }
        FindTimer.Start();
    }

    private void FindNext_Click(object sender, RoutedEventArgs e) => _ = RunFindAsync(FindBox.Text, "next");

    private void FindPrev_Click(object sender, RoutedEventArgs e) => _ = RunFindAsync(FindBox.Text, "prev");

    private void FindClose_Click(object sender, RoutedEventArgs e) => CloseFindBar();

}
