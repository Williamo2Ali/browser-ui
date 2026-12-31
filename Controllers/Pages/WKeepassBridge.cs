using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using BrowserUI.Common;
using BrowserUI.Models;
using BrowserUI.Services;

namespace BrowserUI;

public sealed partial class MainWindow
{
    // Web capture + autofill bridge (plan §9-10). A document-created script
    // (main world: WebView2 here offers no isolated-world registration)
    // watches login forms for capture and fills credentials on host request;
    // entries are offered from the host-owned toolbar WKeepass flyout, never
    // as an in-page bar. Every message is re-validated host-side against the
    // sending page's own source host before use, secrets are never logged,
    // and nothing is filled or saved without an explicit user action in a
    // prompt. Attached from the tab path (WorkspaceController) and the
    // app-window path (AppsPages).
    private const string WkScript = """
        (() => {
          if (!/^https?:$/i.test(location.protocol)) return;
          if (window.__wkInstalled) return;
          window.__wkInstalled = true;
          const post = (o) => { try { window.chrome.webview.postMessage(JSON.stringify(o)); } catch (e) {} };
          const host = location.hostname;
          const isUserField = (el) => {
            if (!el || el.disabled) return false;
            if (el.type === 'email') return true;
            const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
            const idn = ((el.id || '') + ' ' + (el.name || '')).toLowerCase();
            if (ac.includes('username') || ac.includes('email') || /(user|email|login|account)/.test(idn)) return true;
            const labels = el.labels ? Array.from(el.labels).map(l => l.textContent || '').join(' ').toLowerCase() : '';
            return /(mail|user)/.test(labels);
          };
          const wkCaptureAt = new WeakMap();
          const wkMarkCapture = (form) => {
            const now = Date.now();
            if (now - (wkCaptureAt.get(form) || 0) < 1500) return false;
            wkCaptureAt.set(form, now);
            return true;
          };
          const userFieldIn = (form) => {
            const fields = Array.from(form.querySelectorAll('input'));
            let cand = fields.find(el => isUserField(el) && el.offsetParent !== null) || fields.find(el => isUserField(el));
            if (cand) return cand;
            const pw = fields.find(el => el.type === 'password');
            const textLike = fields.filter(el => !el.disabled && el !== pw && ['text', 'email', 'tel', ''].includes(el.type || 'text'));
            const before = pw ? textLike.filter(el => (el.compareDocumentPosition(pw) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0) : textLike;
            return before[0] || textLike[0] || null;
          };
          const collect = (form) => {
            const pws = Array.from(form.querySelectorAll('input[type=password]')).filter(el => !el.disabled && el.value);
            if (!pws.length) return null;
            const acs = pws.map(el => (el.getAttribute('autocomplete') || '').toLowerCase());
            let kind = 'login';
            if (acs.some(a => a.includes('new-password'))) kind = 'signup';
            else if (pws.length >= 3) kind = 'change';
            const user = userFieldIn(form);
            return { wk: 'capture', formKind: kind, url: location.href, host: host,
                     username: user ? user.value : '', password: pws[pws.length - 1].value };
          };
          document.addEventListener('submit', (ev) => {
            const f = ev.target;
            if (!f || !f.querySelectorAll) return;
            const data = collect(f);
            if (data && wkMarkCapture(f)) post(data);
          }, true);
          document.addEventListener('click', (ev) => {
            const btn = ev.target.closest ? ev.target.closest('button, input[type=submit], [role=button]') : null;
            if (!btn || !btn.closest) return;
            const form = btn.closest('form');
            if (!form) return;
            const t = (btn.type || '').toLowerCase();
            if (!(t === 'submit' || btn.tagName === 'BUTTON')) return;
            setTimeout(() => { const d = collect(form); if (d && wkMarkCapture(form)) post(d); }, 300);
          }, true);
          const setVal = (el, v) => {
            if (!el) return;
            const proto = el instanceof HTMLInputElement ? HTMLInputElement.prototype : HTMLTextAreaElement.prototype;
            const desc = Object.getOwnPropertyDescriptor(proto, 'value');
            if (desc && desc.set) desc.set.call(el, v); else el.value = v;
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
          };
          window.__wkFill = (username, password) => {
            const fields = Array.from(document.querySelectorAll('input'));
            const pw = fields.find(el => el.type === 'password' && !el.disabled
                        && !(el.getAttribute('autocomplete') || '').toLowerCase().includes('new-password'))
                     || fields.find(el => el.type === 'password' && !el.disabled);
            let user = null;
            if (pw && pw.form) user = userFieldIn(pw.form);
            if (!user) user = fields.find(el => isUserField(el) && !el.disabled) || null;
            if (user && username) setVal(user, username);
            if (pw && password) { setVal(pw, password); pw.focus(); }
            return !!(pw && pw.value);
          };
        })();
        """;

    private static readonly ConditionalWeakTable<CoreWebView2, string> _wkScriptIds = new();

    private async System.Threading.Tasks.Task AttachWKeepassAsync(string accountId, CoreWebView2 core, FrameworkElement anchor)
    {
        if (_wkScriptIds.TryGetValue(core, out _)) return;
        try
        {
            var scriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(WkScript);
            if (!_wkScriptIds.TryAdd(core, scriptId))
            {
                core.RemoveScriptToExecuteOnDocumentCreated(scriptId);
                return;
            }
        }
        catch { return; }
        core.WebMessageReceived += async (_, e) => await OnWKeepassMessageAsync(accountId, core, e, anchor);
    }

    private static string WkMsgString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private async System.Threading.Tasks.Task OnWKeepassMessageAsync(
        string accountId, CoreWebView2 core, CoreWebView2WebMessageReceivedEventArgs e, FrameworkElement anchor)
    {
        try
        {
            string raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw)) return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string kind = WkMsgString(root, "wk");
            if (kind.Length == 0) return;

            string srcHost;
            bool fillAllowed;
            try
            {
                var src = new Uri(e.Source);
                if (src.Scheme != Uri.UriSchemeHttp && src.Scheme != Uri.UriSchemeHttps) return;
                srcHost = src.Host;
                fillAllowed = src.Scheme == Uri.UriSchemeHttps
                    || src.Host is "localhost" or "127.0.0.1" or "::1";
            }
            catch { return; }

            // The claimed host must match the sending page's real source.
            string claimed = AppStore.NormalizeHost(WkMsgString(root, "host"));
            if (claimed.Length == 0 || claimed != AppStore.NormalizeHost(srcHost)) return;

            switch (kind)
            {
                case "fillRequest" when fillAllowed:
                    await WkFillRequestAsync(accountId, core, srcHost, WkMsgString(root, "entryId"), anchor);
                    break;
                case "copyTotp" when fillAllowed:
                    await WkCopyTotpRequestAsync(accountId, srcHost, WkMsgString(root, "entryId"), anchor);
                    break;
                case "capture":
                    await WkCaptureAsync(accountId, root, anchor);
                    break;
            }
        }
        catch (Exception ex)
        {
            // Never log message contents (usernames/passwords ride here).
            try { AppLog.Write($"WKeepass message failed {ex.GetType().Name}"); } catch { }
        }
    }

    private WKeepassEntry? WkEntryForHost(string accountId, string entryId, string srcHost)
    {
        var entry = _store.ListWKeepassEntries(accountId).FirstOrDefault(x => x.Id == entryId);
        if (entry is null) return null;
        string entryHost = entry.Host.Length > 0 ? AppStore.NormalizeHost(entry.Host) : AppStore.NormalizeHost(entry.Url);
        return entryHost.Length > 0 && entryHost == AppStore.NormalizeHost(srcHost) ? entry : null;
    }

    private async System.Threading.Tasks.Task WkFillRequestAsync(
        string accountId, CoreWebView2 core, string srcHost, string entryId, FrameworkElement anchor)
    {
        if (entryId.Length == 0) return;
        if (!await WkEnsureUnlockedAsync(accountId, anchor)) return;
        var entry = WkEntryForHost(accountId, entryId, srcHost);
        if (entry is null) return;
        WkTouch(accountId);
        _store.TouchWKeepassLastUsed(accountId, entry.Id);
        string u = JsonSerializer.Serialize(entry.Username);
        string p = JsonSerializer.Serialize(entry.Password);
        await core.ExecuteScriptAsync($"window.__wkFill && window.__wkFill({u},{p});");
    }

    private async System.Threading.Tasks.Task WkCopyTotpRequestAsync(
        string accountId, string srcHost, string entryId, FrameworkElement anchor)
    {
        if (entryId.Length == 0) return;
        if (!await WkEnsureUnlockedAsync(accountId, anchor)) return;
        var entry = WkEntryForHost(accountId, entryId, srcHost);
        if (entry is null || entry.TotpSecret.Length == 0) return;
        string code = TotpGenerator.GetCode(
            TotpGenerator.DecodeBase32(entry.TotpSecret), entry.TotpDigits,
            entry.TotpPeriod, entry.TotpHash, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        WkCopyAndUse(accountId, entry, code);
    }

    private Flyout? _wkFlyout;

    // Toolbar WKeepass button: a native dropdown of the current site's
    // entries, owned by the host (like the language popover). It works on
    // every web page regardless of the page script lifecycle (SPA logout,
    // focus, reload) and never injects a bar into the page itself.
    private void ToggleWKeepassFlyout(FrameworkElement anchor)
    {
        if (_wkFlyout is { IsOpen: true })
        {
            _wkFlyout.Hide();
            return;
        }
        var tab = ActiveTab;
        var account = ActiveAccount;
        if (tab is null || account is null || tab.IsInternal || tab.View?.CoreWebView2 is null) return;
        var core = tab.View.CoreWebView2;
        string host = AppStore.NormalizeHost(core.Source);
        if (host.Length == 0) host = AppStore.NormalizeHost(tab.Url);
        if (host.Length == 0) return;

        var flyout = new Flyout();
        flyout.Content = BuildWKeepassFlyoutContent(account.Id, host, core, (FrameworkElement)tab.View, anchor, flyout);
        _wkFlyout = flyout;
        flyout.Closed += (_, _) => { if (_wkFlyout == flyout) _wkFlyout = null; };
        flyout.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Bottom });
    }

    private UIElement BuildWKeepassFlyoutContent(
        string accountId, string host, CoreWebView2 core, FrameworkElement anchorView, FrameworkElement navAnchor, Flyout flyout)
    {
        void Close() { try { flyout.Hide(); } catch { } }

        var root = new StackPanel { Width = 320, Spacing = 8 };
        root.Children.Add(UiFactory.Text("WKeepass", 14, Pal.Ink, UiWeight.SemiBold));
        root.Children.Add(UiFactory.Text(host, 12, Pal.Muted));

        var state = _store.GetWKeepassState(accountId);
        var suggestions = _store.ListWKeepassSuggestions(accountId, host);
        if (suggestions.Count == 0)
        {
            root.Children.Add(UiFactory.Text("No saved passwords for this site.", 13, Pal.Muted));
        }
        foreach (var suggestion in suggestions)
        {
            var entryId = suggestion.Id;
            var row = new Grid { ColumnSpacing = 8, MinHeight = 40 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = UiFactory.Text(suggestion.Title, 13, Pal.Ink, UiWeight.Normal, trim: true);
            title.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(title, 0);
            row.Children.Add(title);

            var fillBtn = UiFactory.PillButton(Pal, "Fill", true, 32);
            AutomationProperties.SetName(fillBtn, Localizer.T("Fill"));
            fillBtn.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(fillBtn, 1);
            fillBtn.Click += (_, _) =>
            {
                Close();
                _ = WkFillRequestAsync(accountId, core, host, entryId, anchorView);
            };
            row.Children.Add(fillBtn);

            if (suggestion.HasTotp)
            {
                var copyBtn = UiFactory.IconButton(Pal, Glyphs.Copy, "Copy", 36, 16);
                copyBtn.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(copyBtn, 2);
                copyBtn.Click += async (_, _) => await WkCopyTotpRequestAsync(accountId, host, entryId, anchorView);
                row.Children.Add(copyBtn);
            }
            root.Children.Add(row);
        }

        root.Children.Add(new Border { Height = 1, Background = Pal.LineSoft });

        if (state == WKeepassState.Locked)
        {
            var unlockBtn = UiFactory.PillButton(Pal, "Unlock WKeepass", true, 36);
            AutomationProperties.SetName(unlockBtn, Localizer.T("Unlock WKeepass"));
            unlockBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            unlockBtn.Click += async (_, _) =>
            {
                Close();
                if (await WkEnsureUnlockedAsync(accountId, anchorView))
                    ToggleWKeepassFlyout(navAnchor);
            };
            root.Children.Add(unlockBtn);
        }
        else if (state == WKeepassState.NotInitialized)
        {
            root.Children.Add(UiFactory.Text("WKeepass is not set up yet.", 13, Pal.Muted));
        }

        var openBtn = UiFactory.PillButton(Pal, "Open WKeepass", false, 34);
        AutomationProperties.SetName(openBtn, Localizer.T("Open WKeepass"));
        openBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        openBtn.Click += (_, _) =>
        {
            Close();
            OpenInternalPage("wkeepass");
        };
        root.Children.Add(openBtn);

        Localizer.Apply(root);
        return root;
    }

    private async System.Threading.Tasks.Task WkCaptureAsync(string accountId, JsonElement root, FrameworkElement anchor)
    {
        string formKind = WkMsgString(root, "formKind");
        if (formKind == "change") return; // password-change forms are never auto-saved
        string password = WkMsgString(root, "password");
        if (password.Length == 0) return;
        string host = AppStore.NormalizeHost(WkMsgString(root, "host"));
        if (host.Length == 0) return;
        if (_store.IsWKeepassNeverAsk(accountId, host) || _wkPromptOpen) return;
        if (!await WkEnsureUnlockedAsync(accountId, anchor)) return;
        if (_store.IsWKeepassNeverAsk(accountId, host) || _wkPromptOpen) return;

        string username = WkMsgString(root, "username").Trim();
        string url = WkMsgString(root, "url");
        var xamlRoot = anchor.XamlRoot ?? RootGrid.XamlRoot;
        _wkPromptOpen = true;
        try
        {
            var existing = _store.ListWKeepassEntries(accountId).FirstOrDefault(x =>
            {
                string h = x.Host.Length > 0 ? AppStore.NormalizeHost(x.Host) : AppStore.NormalizeHost(x.Url);
                return h == host && string.Equals(x.Username.Trim(), username, StringComparison.OrdinalIgnoreCase);
            });
            bool isUpdate = existing is not null && existing.Password != password;
            // Identical credentials are already saved: stay silent instead
            // of prompting (and re-saving) on every login.
            if (existing is not null && !isUpdate) return;

            var hostLine = UiFactory.Text(host, 13, Pal.Ink, UiWeight.SemiBold);
            var userBox = new TextBox { Header = "Username", Text = username };
            var passBox = new PasswordBox { Header = "Password", Password = password };
            var form = new StackPanel { Spacing = 8, Width = 360 };
            form.Children.Add(hostLine); form.Children.Add(userBox); form.Children.Add(passBox);
            Localizer.Apply(form);

            var dialog = new ContentDialog
            {
                Title = Localizer.T(isUpdate ? "Update saved password?" : "Save password?"),
                Content = form,
                PrimaryButtonText = Localizer.T(isUpdate ? "Update" : "Save"),
                SecondaryButtonText = Localizer.T("Never ask for this site"),
                CloseButtonText = Localizer.T("No"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRoot
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Secondary)
            {
                _store.AddWKeepassNeverAsk(accountId, host);
                return;
            }
            if (result != ContentDialogResult.Primary) return;

            string finalPass = passBox.Password;
            if (finalPass.Length == 0) return;
            if (existing is null)
            {
                _store.SaveWKeepassEntry(accountId, new WKeepassEntry
                {
                    Title = host,
                    Url = AppStore.NormalizeHost(url) == host ? url : host,
                    Username = userBox.Text,
                    Password = finalPass,
                });
            }
            else
            {
                existing.Username = userBox.Text;
                existing.Password = finalPass;
                if (existing.Url.Length == 0) existing.Url = url;
                _store.SaveWKeepassEntry(accountId, existing);
            }
            WkTouch(accountId);
        }
        finally { _wkPromptOpen = false; }
    }
}
