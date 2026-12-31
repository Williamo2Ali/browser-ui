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

public sealed class DownloadRecord
{
    public string Id { get; init; } = "";
    public string FileName { get; set; } = "";
    public string Url { get; set; } = "";
    public string State { get; set; } = "inProgress"; // inProgress|completed|cancelled|interrupted
    public double? Progress { get; set; }
    public long BytesReceived { get; set; }
    public long? TotalBytes { get; set; }
    public string ResultFilePath { get; set; } = "";
    // http(s) downloads go through Services/DownloadEngine (segmented
    // HttpClient); blob:/data: downloads are written natively by
    // Chromium and marked "browser". Kept in global.db either way.
    public string Source { get; set; } = "engine";
    public string? Error { get; set; }
    // Antivirus scan outcome for the finished file: "" = not scanned yet,
    // scanning|clean|infected|unavailable|error|skipped (persisted).
    public string ScanStatus { get; set; } = "";
    public string CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("o");
    public double SpeedBps { get; set; }
    public long? EtaSeconds { get; set; }
}

public sealed partial class MainWindow
{
    /* --------------------------------------------------------------- downloads
       All downloads share this list and its surfaces (downloads page,
       toolbar popover) — and there is exactly one download mechanism:
         Services/DownloadEngine (segmented HttpClient). Every http(s)
         browser download is handed to it (with the site's cookies + UA,
         in memory only), every paste-link download starts there
         directly, blob:/data: drops are downloaded natively by
         Chromium (see RegisterNativeDownload), and any other scheme is
         cancelled into a visible interrupted record.
       Progress ticks update the registered ProgressBar/TextBlock pairs in
       place (UpdateLiveDownload); surfaces are rebuilt only on state
       changes, never per chunk. */

    private readonly DownloadEngine _downloadEngine = new();
    private bool _downloadEngineWired;
    // Live Chromium-native download operations (blob:/data: only — see
    // RegisterNativeDownload). Holding the operation here keeps its
    // StateChanged/BytesReceivedChanged events firing until a terminal
    // state removes it.
    private readonly Dictionary<string, CoreWebView2DownloadOperation> _nativeDownloads = new(StringComparer.Ordinal);
    // Manual link entry goes through the IDM-style info window now
    // (Controllers/DownloadManager/DownloadModal.cs): requests queue in
    // _pendingDownloadInfo and the window opens automatically.

    private enum LiveSurface { Page, Panel, Popover, Modal }

    // One live progress bar + status text pair bound to a download record.
    // Rebuilt surfaces re-register (RemoveAll per surface), so a tick only
    // ever touches controls that are currently on screen. The optional
    // OnTick lets the standalone progress window (DownloadModal.cs)
    // repaint its own fields from the same marshaled tick; its Bar/Status
    // stay null because its labels use the window's own formats.
    private sealed class LiveDownloadView
    {
        public required LiveSurface Surface { get; init; }
        public ProgressBar? Bar { get; init; }
        public TextBlock? Status { get; init; }
        public TextBlock? Percent { get; init; }
        public Action<DownloadRecord>? OnTick { get; init; }
    }

    private readonly Dictionary<string, List<LiveDownloadView>> _liveDownloads = new(StringComparer.Ordinal);

    private void RegisterLiveDownload(string id, LiveSurface surface, ProgressBar? bar, TextBlock? status, TextBlock? percent = null,
        Action<DownloadRecord>? onTick = null)
    {
        if (!_liveDownloads.TryGetValue(id, out var list))
        {
            list = new List<LiveDownloadView>();
            _liveDownloads[id] = list;
        }
        list.RemoveAll(v => v.Surface == surface);
        list.Add(new LiveDownloadView { Surface = surface, Bar = bar, Status = status, Percent = percent, OnTick = onTick });
    }

    private void ClearLiveDownloads(LiveSurface surface)
    {
        foreach (var list in _liveDownloads.Values)
            list.RemoveAll(v => v.Surface == surface);
    }

    private void RemoveLiveDownload(string id) => _liveDownloads.Remove(id);

    // Drops only one surface's view (a closing progress window) without
    // touching the page/popover views registered for the same record.
    private void RemoveLiveDownloadView(string id, LiveSurface surface)
    {
        if (_liveDownloads.TryGetValue(id, out var list))
            list.RemoveAll(v => v.Surface == surface);
    }

    // In-place tick update: bar value/indeterminate + status text only.
    // Safe to call for detached views (a just-rebuilt surface) — those
    // entries are replaced on the next build of that surface.
    private void UpdateLiveDownload(DownloadRecord rec)
    {
        if (!_liveDownloads.TryGetValue(rec.Id, out var list) || list.Count == 0) return;
        string? text = null;
        double? progress = EffectiveProgress(rec);
        foreach (var view in list)
        {
            if (view.Bar is not null)
            {
                view.Bar.IsIndeterminate = rec.State == "inProgress" && progress is null;
                if (progress is { } p) view.Bar.Value = p * 100;
                else if (rec.State is "paused" or "cancelled" or "interrupted") view.Bar.Value = 0;
            }
            if (view.Percent is not null)
                view.Percent.Text = progress is { } pct && (rec.State is "inProgress" or "paused")
                    ? $"{Math.Round(pct * 100)}%"
                    : "";
            if (view.Status is not null)
                view.Status.Text = text ??= DownloadStatusText(rec);
            view.OnTick?.Invoke(rec);
        }
    }

    private void RefreshDownloadSurfaces()
    {
        RefreshDownloadsPopover();
        if (ActiveTab is { InternalKind: "downloads" }) RefreshContentVisibility();
    }

    // Rebuilds are deferred out of the event that triggered them
    // (button clicks, DownloadStarting): rebuilding the tree that
    // contains the clicked element / inside the browser's COM callback
    // is what crashed the shell with COMException E_FAIL.
    private void DeferRefreshDownloadSurfaces() =>
        DispatcherQueue.TryEnqueue(() => RefreshDownloadSurfaces());

    private static bool IsHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri is not null &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // Engine events arrive on background threads (progress) or any thread
    // (state); marshal both onto the UI thread exactly once here.
    private void WireDownloadEngine()
    {
        if (_downloadEngineWired) return;
        _downloadEngineWired = true;
        // Capture the queue here, on the UI thread: the lambdas run on
        // engine threads, and resolving DispatcherQueue there is not
        // guaranteed thread-safe. A failing tick must never take the
        // app down mid-download — log it (type/HResult/stack only) and
        // let the next tick/state change repaint.
        var queue = DispatcherQueue;
        _downloadEngine.ProgressChanged += rec => queue.TryEnqueue(() =>
        {
            try { UpdateLiveDownload(rec); }
            catch (Exception ex) { LogDownloadUiFailure("tick", ex); }
        });
        _downloadEngine.StateChanged += rec => queue.TryEnqueue(() => OnDownloadStateChanged(rec));
    }

    private static void LogDownloadUiFailure(string where, Exception ex)
    {
        string stack = (ex.StackTrace ?? "").Replace("\r", " ").Replace("\n", " <= ");
        AppLog.Write($"Download UI failure ({where}) {ex.GetType().Name} 0x{ex.HResult:X8} | {stack}");
    }

    private void OnDownloadStateChanged(DownloadRecord rec)
    {
        if (!_downloads.Contains(rec)) return; // deleted while this was queued
        if (rec.State != "inProgress")
        {
            rec.SpeedBps = 0;
            if (rec.State != "paused") rec.EtaSeconds = null;
        }
        _store.SaveDownload(rec);
        if (rec.State == "completed") _ = ScanDownloadAsync(rec);

        UpdateLiveDownload(rec);
        // The record is already persisted above; a surface rebuild
        // failure must not kill the app mid-download.
        try { RefreshDownloadSurfaces(); }
        catch (Exception ex) { LogDownloadUiFailure("refresh", ex); }
    }

    private string DownloadsFolderPath()
    {
        var folder = !string.IsNullOrWhiteSpace(_store.Data.Settings.DownloadFolder)
            ? _store.Data.Settings.DownloadFolder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string SanitizeDownloadFileName(string? name)
    {
        string plain = Path.GetFileName(name ?? "")?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(plain) || plain == "." || plain == "..") return "download";
        return string.Concat(plain.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    }

    // The browser's own download drop is ALWAYS cancelled here: the
    // independent engine is the only downloader. Every http(s) request
    // first opens the IDM-style info window automatically (queued when
    // one is already open — see Controllers/DownloadManager/DownloadModal.cs); the user
    // may start it now, queue it as "queued" for later, or cancel it
    // entirely. Site cookies + UA for the handoff are collected only
    // when the download actually starts (in memory only, never on
    // disk). blob:/data: downloads (AI exports, in-page fetched media)
    // exist only inside the page session, so no HTTP engine can fetch
    // them: Chromium downloads those natively to the same folder/name
    // (Handled, no Cancel, paused until the info window confirms)
    // and StateChanged drives the record. Any
    // other scheme becomes a visible interrupted record. No surface is
    // rebuilt inside this COM callback — the modal enqueue is deferred
    // to the UI queue.
    private void RegisterDownload(BrowserTab? tab, CoreWebView2? core, CoreWebView2DownloadStartingEventArgs e)
    {
        _ = tab;
        try
        {
            e.Handled = true;
            var folder = DownloadsFolderPath();
            string url = "";
            try { url = e.DownloadOperation.Uri ?? ""; } catch { }
            var suggested = SanitizeDownloadFileName(e.ResultFilePath);
            var unique = MakeUniqueFileName(folder, suggested);

            if (!IsHttpUrl(url))
            {
                if (IsNativeDownloadUrl(url))
                {
                    RegisterNativeDownload(e, folder, unique, url);
                    return;
                }

                var blocked = new DownloadRecord
                {
                    Id = AppStore.NewId(),
                    FileName = unique,
                    Url = url,
                    ResultFilePath = Path.Combine(folder, unique),
                    Source = "engine",
                    State = "interrupted",
                    Error = "Only direct http(s) links can be downloaded.",
                };
                _downloads.Insert(0, blocked);
                _store.SaveDownload(blocked);
                try { e.Cancel = true; } catch { }
                DeferRefreshDownloadSurfaces();
                return;
            }

            try { e.Cancel = true; } catch { }
            // Automatic trigger: the request waits for the user's choice
            // in the info window. No record exists yet, so cancelling the
            // modal leaves nothing behind; "Download Later" creates the
            // queued record from the edited fields.
            EnqueueDownloadInfoRequest(new PendingDownloadRequest
            {
                Url = url,
                FileName = suggested,
                Folder = folder,
                Core = core,
            });
        }
        catch
        {
            // Default download UI stays suppressed (Handled already set).
        }
    }

    // blob:/data: downloads live inside the page's WebView2 session: an
    // HttpClient in this process can never fetch them (a blob: URL is
    // only resolvable by the origin that created it, and the page may
    // revoke it right after the click). So instead of cancelling, let
    // Chromium write the file itself — Handled (already set above)
    // hides its UI and ResultFilePath picks our folder/unique name —
    // and mirror the operation's progress/state onto a normal record.
    // The operation is PAUSED at creation and the usual info window
    // is queued: nothing is written until the user confirms (Start
    // resumes it, Download Later leaves it paused as "queued", Cancel
    // stops it and removes the record). Chromium keeps the download
    // item (and its blob reference) while paused; if the page revoked
    // the blob URL in the meantime, the resume surfaces as an
    // interrupted record rather than a silent loss. The operation is
    // kept in _nativeDownloads until a terminal state so its events
    // keep firing.
    private static bool IsNativeDownloadUrl(string url) =>
        url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private void RegisterNativeDownload(CoreWebView2DownloadStartingEventArgs e, string folder, string unique, string url)
    {
        var rec = new DownloadRecord
        {
            Id = AppStore.NewId(),
            FileName = unique,
            Url = url,
            ResultFilePath = Path.Combine(folder, unique),
            Source = "browser",
            State = "paused", // held until the info window confirms
        };
        _downloads.Insert(0, rec);
        _store.SaveDownload(rec);
        var operation = e.DownloadOperation;
        _nativeDownloads[rec.Id] = operation;
        long lastTick = 0;
        operation.BytesReceivedChanged += (_, _) =>
        {
            long now = Environment.TickCount64;
            if (now - lastTick < 250) return;
            lastTick = now;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_downloads.Contains(rec)) return;
                try
                {
                    if (rec.State == "cancelled")
                    {
                        try { operation.Cancel(); } catch { }
                        return;
                    }
                    var (received, total, _, _) = ReadNativeDownload(operation);
                    if (received > 0) rec.BytesReceived = received;
                    if (total > 0)
                    {
                        rec.TotalBytes = total;
                        rec.Progress = Math.Clamp((double)rec.BytesReceived / total, 0, 1);
                    }
                    UpdateLiveDownload(rec);
                }
                catch (Exception ex) { LogDownloadUiFailure("native-tick", ex); }
            });
        };
        operation.StateChanged += (_, _) => OnNativeDownloadStateChanged(rec, operation);
        try { e.ResultFilePath = rec.ResultFilePath; }
        catch
        {
            rec.State = "interrupted";
            rec.Error = "Could not set the download folder.";
            _nativeDownloads.Remove(rec.Id);
            _store.SaveDownload(rec);
            try { e.Cancel = true; } catch { }
            DeferRefreshDownloadSurfaces();
            return;
        }
        // Hold the download until the user confirms it in the same
        // info window every http(s) download gets (the enqueue defers
        // out of this COM callback like the http path). If Pause is
        // refused, fall back to the record running immediately — the
        // modal's Start/Cancel still work on the live operation.
        try { operation.Pause(); }
        catch
        {
            if (rec.State == "paused")
            {
                rec.State = "inProgress";
                _store.SaveDownload(rec);
            }
        }
        DeferRefreshDownloadSurfaces();
        EnqueueDownloadInfoRequest(new PendingDownloadRequest
        {
            Url = url,
            FileName = unique,
            Folder = folder,
            Core = null,
            NativeRecord = rec,
        });
    }

    // COM getters throw once the operation is gone; a failed read just
    // leaves the last known counters/state in place.
    private static (long Received, long Total, CoreWebView2DownloadState State, CoreWebView2DownloadInterruptReason Reason)
        ReadNativeDownload(CoreWebView2DownloadOperation operation)
    {
        long received = 0;
        long total = -1;
        var state = CoreWebView2DownloadState.InProgress;
        var reason = default(CoreWebView2DownloadInterruptReason);
        try { received = operation.BytesReceived; } catch { }
        try { total = operation.TotalBytesToReceive; } catch { }
        try { state = operation.State; } catch { }
        try { reason = operation.InterruptReason; } catch { }
        return (received, total, state, reason);
    }

    private void OnNativeDownloadStateChanged(DownloadRecord rec, CoreWebView2DownloadOperation operation)
    {
        // COM callback: marshal like engine events, never rebuild inside.
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (!_downloads.Contains(rec))
                {
                    // Deleted from the page while Chromium was still
                    // writing: stop the write and drop the reference.
                    _nativeDownloads.Remove(rec.Id);
                    try { operation.Cancel(); } catch { }
                    return;
                }
                var (received, total, state, reason) = ReadNativeDownload(operation);
                if (received > 0) rec.BytesReceived = received;
                if (total > 0)
                {
                    rec.TotalBytes = total;
                    rec.Progress = Math.Clamp((double)rec.BytesReceived / total, 0, 1);
                }
                if (rec.State is "completed" or "cancelled" or "interrupted")
                {
                    // Already settled from the page (e.g. Cancel): keep
                    // the user's state, just stop the native write.
                    if (state != CoreWebView2DownloadState.InProgress)
                        _nativeDownloads.Remove(rec.Id);
                    else
                        try { operation.Cancel(); } catch { }
                }
                else if (state == CoreWebView2DownloadState.Completed)
                {
                    rec.State = "completed";
                    rec.Progress = 1;
                    rec.Error = null;
                    if (total > 0) rec.BytesReceived = total;
                    // Chromium wrote to the path fixed at
                    // DownloadStarting (its ResultFilePath is
                    // get-only). If the user picked a different folder
                    // in the Download Manager window, the record points
                    // at that intended destination — move the finished
                    // file there so Open folder / the scan see the real
                    // location. A failed move keeps the actual path.
                    try
                    {
                        string? actual = null;
                        try { actual = operation.ResultFilePath; } catch { }
                        if (!string.IsNullOrWhiteSpace(actual) && File.Exists(actual) &&
                            !string.Equals(Path.GetFullPath(actual), Path.GetFullPath(rec.ResultFilePath),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            string target = rec.ResultFilePath;
                            string? dir = Path.GetDirectoryName(target);
                            if (!string.IsNullOrWhiteSpace(dir))
                            {
                                Directory.CreateDirectory(dir);
                                if (File.Exists(target))
                                    target = Path.Combine(dir, MakeUniqueFileName(dir, rec.FileName));
                                File.Move(actual, target);
                                rec.ResultFilePath = target;
                                rec.FileName = Path.GetFileName(target);
                            }
                        }
                    }
                    catch (Exception ex) { LogDownloadUiFailure("native-move", ex); }
                    _nativeDownloads.Remove(rec.Id);
                }
                else if (state == CoreWebView2DownloadState.Interrupted)
                {
                    // WebView2 reports Pause() as Interrupted/UserPaused
                    // (UserCanceled on older builds) and keeps the
                    // operation resumable — that is a hold, not a
                    // failure: keep the record paused/queued, clear the
                    // error, and KEEP the operation in _nativeDownloads
                    // so Start/Resume/Download Now can Resume() it to a
                    // real Completed state (which shows the success
                    // status and the Open folder button). A genuine
                    // cancel never reaches this branch: CancelDownload
                    // sets rec.State="cancelled" first (guard above)
                    // and the info-window Cancel removes the record
                    // (early return above).
                    if (reason is CoreWebView2DownloadInterruptReason.UserPaused
                        or CoreWebView2DownloadInterruptReason.UserCanceled)
                    {
                        if (rec.State == "inProgress") rec.State = "paused";
                        rec.Error = null;
                        rec.SpeedBps = 0;
                        rec.EtaSeconds = null;
                    }
                    else
                    {
                        rec.State = "interrupted";
                        rec.Error = $"Browser download interrupted ({reason}).";
                        _nativeDownloads.Remove(rec.Id);
                    }
                }
                _store.SaveDownload(rec);
                if (rec.State == "completed") _ = ScanDownloadAsync(rec);
                UpdateLiveDownload(rec);
                DeferRefreshDownloadSurfaces();
            }
            catch (Exception ex)
            {
                LogDownloadUiFailure("native-state", ex);
                _nativeDownloads.Remove(rec.Id);
            }
        });
    }

    // Site cookies + UA for a handoff (memory only, never persisted).
    // Shared by the engine start and the info window's size probe.
    private async Task<(Dictionary<string, string> Headers, string? UserAgent)> CollectSiteHeadersAsync(CoreWebView2? core, string url)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? userAgent = null;
        try
        {
            if (core is not null)
            {
                try { userAgent = core.Settings.UserAgent; } catch { }
                try
                {
                    var cookies = await core.CookieManager.GetCookiesAsync(url);
                    if (cookies is { Count: > 0 })
                        headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                }
                catch { }
            }
        }
        catch { }
        return (headers, userAgent);
    }

    // Collects the site cookies + UA for the handoff (memory only), then
    // starts the engine on the same URL the browser was about to fetch.
    private async Task StartEngineHandoffAsync(DownloadRecord rec, CoreWebView2? core, string url)
    {
        var (headers, userAgent) = await CollectSiteHeadersAsync(core, url);
        try
        {
            _downloadEngine.Start(rec, headers, userAgent);
        }
        catch (Exception ex)
        {
            LogDownloadUiFailure("engine-start", ex);
            rec.State = "interrupted";
            rec.Error = ex.Message;
            DispatcherQueue.TryEnqueue(() => OnDownloadStateChanged(rec));
        }
    }

    // Stored progress when present, otherwise derived from the byte
    // counters (records reloaded from disk store no progress fraction).
    private static double? EffectiveProgress(DownloadRecord rec) =>
        rec.Progress ?? (rec.TotalBytes is { } t && t > 0
            ? Math.Min(1.0, (double)rec.BytesReceived / t)
            : null);

    // "Download Now" on a queued ("Download Later") record: show its
    // progress window, then hand it to the engine (no site cookies are
    // kept for queued records, exactly like a pasted link).
    private void StartQueuedDownload(DownloadRecord rec)
    {
        if (rec.State != "queued") return;
        if (_nativeDownloads.TryGetValue(rec.Id, out var operation))
        {
            // Paused native (blob:/data:) download: Download Now just
            // resumes the Chromium operation held since the request.
            OpenDownloadProgressWindow(rec);
            rec.State = "inProgress";
            rec.Error = null;
            _store.SaveDownload(rec);
            try { operation.Resume(); } catch { }
            UpdateLiveDownload(rec);
            DeferRefreshDownloadSurfaces();
            return;
        }
        // Native record whose operation is gone (app restarted): the
        // blob only existed in the old page session, so there is
        // nothing to hand to the engine either.
        if (IsNativeDownloadUrl(rec.Url)) return;
        OpenDownloadProgressWindow(rec);
        _ = StartEngineHandoffAsync(rec, null, rec.Url);
    }

    private void PauseDownload(DownloadRecord rec)
    {
        // Native (blob:/data:) pause goes to the Chromium operation —
        // the engine has no job for it. Chromium reports the pause as
        // Interrupted/UserPaused, which OnNativeDownloadStateChanged
        // maps back to this record's "paused" flag (kept resumable).
        if (_nativeDownloads.TryGetValue(rec.Id, out var operation))
        {
            try { operation.Pause(); } catch { }
            if (rec.State == "inProgress")
            {
                rec.State = "paused";
                rec.SpeedBps = 0;
                rec.EtaSeconds = null;
                _store.SaveDownload(rec);
                UpdateLiveDownload(rec);
                DeferRefreshDownloadSurfaces();
            }
            return;
        }
        _downloadEngine.Pause(rec);
    }

    private void ResumeDownload(DownloadRecord rec)
    {
        if (_nativeDownloads.TryGetValue(rec.Id, out var operation))
        {
            if (rec.State != "paused") return;
            try { operation.Resume(); } catch { }
            rec.State = "inProgress";
            rec.Error = null;
            _store.SaveDownload(rec);
            UpdateLiveDownload(rec);
            DeferRefreshDownloadSurfaces();
            return;
        }
        // A native record whose operation is gone (app restarted) has
        // no resumable source: the blob only existed in the old page
        // session. Leave it paused instead of failing through HttpClient.
        if (IsNativeDownloadUrl(rec.Url)) return;
        _downloadEngine.Resume(rec);
    }

    private void RetryDownload(DownloadRecord rec)
    {
        if (rec.State == "inProgress") return;
        if (IsNativeDownloadUrl(rec.Url))
        {
            // blob:/data: content cannot be re-fetched here (it lived
            // only in the page session that started it); starting it
            // again through the engine would just fail on the URL.
            rec.State = "interrupted";
            rec.Error = "This download can only be started from the page again.";
            OnDownloadStateChanged(rec);
            return;
        }
        _downloadEngine.Retry(rec);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int i = 0;
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{value:0.#} {units[i]}";
    }

    private static string FormatSpeed(double bps) =>
        bps <= 0 ? "" : $"{FormatBytes((long)bps)}/s";

    private static string FormatEta(long? seconds)
    {
        if (seconds is null) return "";
        long s = Math.Max(0, seconds.Value);
        if (s >= 3600) return Localizer.F("{0}h {1}m left", s / 3600, (s % 3600) / 60);
        if (s >= 60) return Localizer.F("{0}m left", s / 60);
        return Localizer.F("{0}s left", s);
    }

    // A name is taken when the finished file exists, when a tracked
    // download already targets it, or when engine sidecars (".part*")
    // from an in-flight/interrupted attempt sit next to it. Checking
    // only the finished file let two concurrent downloads of the same
    // URL claim the same target+sidecars, corrupting each other's merge.
    private bool IsDownloadNameTaken(string folder, string candidate)
    {
        string full = Path.Combine(folder, candidate);
        if (File.Exists(full)) return true;
        if (_downloads.Any(r => string.Equals(r.ResultFilePath, full, StringComparison.OrdinalIgnoreCase)))
            return true;
        try { return Directory.EnumerateFiles(folder, candidate + ".part*").Any(); }
        catch { return false; }
    }

    private string MakeUniqueFileName(string folder, string fileName)
    {
        if (!IsDownloadNameTaken(folder, fileName)) return fileName;
        var name = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i < 1000; i++)
        {
            var candidate = $"{name} ({i}){ext}";
            if (!IsDownloadNameTaken(folder, candidate)) return candidate;
        }
        return fileName;
    }

}
