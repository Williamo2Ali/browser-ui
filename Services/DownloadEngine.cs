using System.Net;
using System.Net.Http.Headers;

namespace BrowserUI.Services;

// Independent segmented download engine (IDM-style), built only on the
// framework HttpClient: a small Range probe decides between a multi-
// connection segmented download (Range honored, total known), a single
// stream (server ignores Range), and failure (error status, or an HTML
// page where a file was expected). Segments download to "<file>.partN"
// sidecars and are merged into the final file on completion, so a pause
// keeps per-segment offsets in the job and a resume re-requests only the
// missing ranges. All work runs on thread-pool tasks with async streams;
// ProgressChanged is raised at most every 200 ms per download and always
// from a background thread (the UI owner marshals it to the UI thread and
// updates progress bars in place, never rebuilding pages per chunk).
// Cookies/UA handed over from WebView2 live in memory only, never on disk.
public sealed class DownloadEngine
{
    private sealed class Segment
    {
        public long Start;
        public long End; // inclusive
        public long Downloaded;
        public string PartPath = "";
    }

    private sealed class Job
    {
        public required DownloadRecord Record { get; init; }
        public string Url = "";
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public string? UserAgent;
        public CancellationTokenSource? Cts;
        public List<Segment> Segments = new();
        public string? SinglePartPath;
        public bool Planned;
        public bool Running;
        public bool CancelRequested;
        public long SampleBytes;
        public DateTime SampleTime = DateTime.UtcNow;
        public DateTime LastNotify = DateTime.MinValue;
    }

    // ~80 KB copy buffers and at most this many simultaneous connections
    // across every download, so many parallel downloads cannot saturate
    // the machine's sockets.
    private const int MaxConnections = 16;

    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(MaxConnections, MaxConnections);

    // Raised on background threads (except the initial notification from
    // Start/Resume, which may come from the caller's thread): handlers
    // must marshal to the UI thread themselves.
    public event Action<DownloadRecord>? ProgressChanged;
    public event Action<DownloadRecord>? StateChanged;

    public bool HasJob(string id) => _jobs.ContainsKey(id);

    // Starts a fresh download of rec.Url into rec.ResultFilePath (the
    // caller has already chosen a unique final name). Any stale ".part*"
    // sidecars of a previous attempt at the same final path are removed.
    public void Start(DownloadRecord rec, IReadOnlyDictionary<string, string>? headers = null, string? userAgent = null)
    {
        Job? old = null;
        if (_jobs.TryGetValue(rec.Id, out var previous))
        {
            old = previous;
            try { previous.Cts?.Cancel(); } catch { }
        }
        var job = new Job
        {
            Record = rec,
            Url = rec.Url,
            UserAgent = userAgent ?? old?.UserAgent,
        };
        if (headers is not null)
            foreach (var kv in headers) job.Headers[kv.Key] = kv.Value;
        else if (old is not null)
            foreach (var kv in old.Headers) job.Headers[kv.Key] = kv.Value;
        _jobs[rec.Id] = job;

        CleanupPartsFor(rec.ResultFilePath);
        rec.State = "inProgress";
        rec.Error = null;
        rec.SpeedBps = 0;
        rec.EtaSeconds = null;
        rec.BytesReceived = 0;
        rec.Progress = null;
        job.Running = true;
        job.Cts = new CancellationTokenSource();
        StateChanged?.Invoke(rec);
        var ct = job.Cts.Token;
        _ = Task.Run(() => RunFreshAsync(job, ct));
    }

    // Pause keeps the sidecar files and per-segment offsets; the run task
    // unwinds and reports State = "paused". A record still marked
    // inProgress but with no running job (loaded from disk after an app
    // exit) is paused immediately instead of silently doing nothing.
    public void Pause(DownloadRecord rec)
    {
        if (!_jobs.TryGetValue(rec.Id, out var job) || !job.Running)
        {
            if (rec.State == "inProgress")
            {
                rec.State = "paused";
                rec.SpeedBps = 0;
                rec.EtaSeconds = null;
                StateChanged?.Invoke(rec);
            }
            return;
        }
        job.CancelRequested = false;
        try { job.Cts?.Cancel(); } catch { }
    }

    // Resumes in place when the previous run's Range plan and sidecars
    // still exist (same app session); otherwise restarts from the URL.
    public void Resume(DownloadRecord rec)
    {
        if (rec.State == "inProgress") return;
        if (_jobs.TryGetValue(rec.Id, out var job) && job.Segments.Count > 0 && PartsExist(job))
        {
            job.CancelRequested = false;
            rec.State = "inProgress";
            rec.Error = null;
            job.Running = true;
            job.Cts = new CancellationTokenSource();
            StateChanged?.Invoke(rec);
            var ct = job.Cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunSegmentsAsync(job, ct);
                    await MergePartsAsync(job, ct);
                    FinishCompleted(job);
                }
                catch (OperationCanceledException) { FinishPausedOrCancelled(job); }
                catch (Exception ex) { FinishInterrupted(job, ex); }
            });
            return;
        }
        // No resumable in-memory plan (app was restarted, or the single
        // stream had no known total): restart cleanly from the URL.
        Start(rec, job?.Headers, job?.UserAgent);
    }

    // Cancel removes the sidecars; the run task reports "cancelled" as it
    // unwinds. With no live job (e.g. a paused record loaded from disk)
    // the state is reported immediately.
    public void Cancel(DownloadRecord rec)
    {
        bool live = false;
        if (_jobs.TryGetValue(rec.Id, out var job))
        {
            live = job.Running;
            job.CancelRequested = true;
            try { job.Cts?.Cancel(); } catch { }
            CleanupParts(job);
            if (!live)
            {
                _jobs.Remove(rec.Id);
                CleanupPartsFor(rec.ResultFilePath);
            }
        }
        rec.State = "cancelled";
        rec.SpeedBps = 0;
        rec.EtaSeconds = null;
        if (!live) StateChanged?.Invoke(rec);
    }

    // Restart from scratch (sidecars deleted, counters reset), reusing the
    // last in-memory headers when the caller does not supply new ones.
    public void Retry(DownloadRecord rec, IReadOnlyDictionary<string, string>? headers = null, string? userAgent = null)
    {
        if (rec.State == "inProgress") return;
        _jobs.TryGetValue(rec.Id, out var job);
        rec.TotalBytes = null;
        Start(rec, headers ?? job?.Headers, userAgent ?? job?.UserAgent);
    }

    /* ------------------------------------------------------------ run paths */

    private async Task RunFreshAsync(Job job, CancellationToken ct)
    {
        var rec = job.Record;
        try
        {
            using var client = CreateClient();
            await _gate.WaitAsync(ct);
            try
            {
                using var probeReq = new HttpRequestMessage(HttpMethod.Get, job.Url);
                ApplyHeaders(probeReq, job);
                probeReq.Headers.Range = new RangeHeaderValue(0, 0);
                using var probe = await client.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct);

                if (probe.StatusCode == HttpStatusCode.PartialContent)
                {
                    long? total = probe.Content.Headers.ContentRange?.Length;
                    AdoptDispositionFileName(job, probe);
                    if (total is > 0)
                    {
                        PlanSegments(job, total.Value);
                    }
                    else
                    {
                        // Range honored but total unknown: one open-ended
                        // segment still streams and resumes by offset.
                        job.Segments.Add(new Segment
                        {
                            Start = 0,
                            End = -1,
                            Downloaded = 0,
                            PartPath = rec.ResultFilePath + ".part0",
                        });
                        job.Planned = true;
                    }
                }
                else if (probe.StatusCode == HttpStatusCode.OK)
                {
                    // The probe response itself is the single-stream
                    // download (the server ignored Range or sent the
                    // whole body at once).
                    await DownloadSingleAsync(job, probe, ct);
                    FinishCompleted(job);
                    return;
                }
                else
                {
                    throw new InvalidOperationException($"Server returned HTTP {(int)probe.StatusCode}.");
                }
            }
            finally
            {
                _gate.Release();
            }

            await RunSegmentsAsync(job, ct);
            await MergePartsAsync(job, ct);
            FinishCompleted(job);
        }
        catch (OperationCanceledException) { FinishPausedOrCancelled(job); }
        catch (Exception ex) { FinishInterrupted(job, ex); }
    }

    private void PlanSegments(Job job, long total)
    {
        // Small files gain nothing from extra connections; the count
        // grows with size (8 MB per segment, capped at 8).
        int count = total <= 4L * 1024 * 1024
            ? 1
            : (int)Math.Clamp(total / (8L * 1024 * 1024), 2, 8);
        long size = total / count;
        job.Segments.Clear();
        for (int i = 0; i < count; i++)
        {
            long start = i * size;
            long end = i == count - 1 ? total - 1 : start + size - 1;
            job.Segments.Add(new Segment
            {
                Start = start,
                End = end,
                Downloaded = 0,
                PartPath = job.Record.ResultFilePath + ".part" + i,
            });
        }
        job.Planned = true;
        job.Record.TotalBytes = total;
        job.Record.Progress = 0;
    }

    private async Task RunSegmentsAsync(Job job, CancellationToken ct)
    {
        using var client = CreateClient();
        await Task.WhenAll(job.Segments.Select(s => DownloadSegmentAsync(job, client, s, ct)));
    }

    private async Task DownloadSegmentAsync(Job job, HttpClient client, Segment seg, CancellationToken ct)
    {
        var rec = job.Record;
        await _gate.WaitAsync(ct);
        try
        {
            long from = seg.Start + seg.Downloaded;
            using var req = new HttpRequestMessage(HttpMethod.Get, job.Url);
            ApplyHeaders(req, job);
            if (seg.End >= 0)
                req.Headers.Range = new RangeHeaderValue(from, seg.End);
            else if (from > 0)
                req.Headers.Range = new RangeHeaderValue(from, null);

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.OK && from > 0)
                throw new InvalidOperationException("Server stopped honoring Range requests.");
            if (resp.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                throw new InvalidOperationException($"Server returned HTTP {(int)resp.StatusCode}.");

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var fs = new FileStream(
                seg.PartPath,
                seg.Downloaded > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.Read, 81920, useAsync: true);
            var buffer = new byte[81920];
            int n;
            while ((n = await src.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                seg.Downloaded += n;
                rec.BytesReceived = job.Segments.Sum(s => s.Downloaded);
                Sample(job, n);
                UpdateProgress(job);
                MaybeNotify(job);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // Single-stream path: streams an already-open 200 response to
    // "<file>.part". A text/html body without a download disposition is a
    // web page (login/challenge), not the requested file: fail before any
    // progress so the caller can fall back to the browser download.
    private async Task DownloadSingleAsync(Job job, HttpResponseMessage resp, CancellationToken ct)
    {
        var rec = job.Record;
        AdoptDispositionFileName(job, resp);
        string? mediaType = resp.Content.Headers.ContentType?.MediaType;
        bool hasDisposition = resp.Content.Headers.ContentDisposition is not null;
        if (!hasDisposition && mediaType is not null &&
            mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The server returned a web page instead of a file.");

        rec.TotalBytes = resp.Content.Headers.ContentLength;
        job.SinglePartPath = rec.ResultFilePath + ".part";
        job.Planned = true;
        var buffer = new byte[81920];
        string partPath = job.SinglePartPath;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var fs = new FileStream(partPath, FileMode.Create,
            FileAccess.Write, FileShare.Read, 81920, useAsync: true))
        {
            int n;
            while ((n = await src.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                rec.BytesReceived += n;
                Sample(job, n);
                UpdateProgress(job);
                MaybeNotify(job);
            }
            await fs.FlushAsync(ct);
        }
        // Both streams are disposed here; move the finished sidecar onto
        // the final path (the caller then reports completion).
        File.Move(partPath, rec.ResultFilePath, overwrite: true);
        job.SinglePartPath = null;
    }

    private async Task MergePartsAsync(Job job, CancellationToken ct)
    {
        var rec = job.Record;
        await using var dest = new FileStream(rec.ResultFilePath, FileMode.Create,
            FileAccess.Write, FileShare.None, 81920, useAsync: true);
        foreach (var seg in job.Segments)
        {
            await using var src = new FileStream(seg.PartPath, FileMode.Open,
                FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            await src.CopyToAsync(dest, ct);
        }
        foreach (var seg in job.Segments) TryDelete(seg.PartPath);
    }

    /* ------------------------------------------------------------ finishing */

    // A job superseded by Retry/Start (its token was cancelled) must not
    // touch the record/dialog: the new job owns the id now.
    private bool IsCurrent(Job job) =>
        _jobs.TryGetValue(job.Record.Id, out var current) && ReferenceEquals(current, job);

    private void FinishCompleted(Job job)
    {
        if (!IsCurrent(job)) { job.Running = false; return; }
        var rec = job.Record;
        job.Running = false;
        rec.State = "completed";
        rec.Error = null;
        rec.Progress = 1;
        if (rec.TotalBytes is { } t && t > 0) rec.BytesReceived = t;
        rec.SpeedBps = 0;
        rec.EtaSeconds = null;
        _jobs.Remove(rec.Id);
        StateChanged?.Invoke(rec);
    }

    private void FinishPausedOrCancelled(Job job)
    {
        if (!IsCurrent(job)) { job.Running = false; return; }
        var rec = job.Record;
        job.Running = false;
        rec.SpeedBps = 0;
        rec.EtaSeconds = null;
        if (job.CancelRequested)
        {
            CleanupParts(job);
            _jobs.Remove(rec.Id);
            rec.State = "cancelled";
        }
        else
        {
            rec.State = "paused";
        }
        StateChanged?.Invoke(rec);
    }

    private void FinishInterrupted(Job job, Exception ex)
    {
        if (!IsCurrent(job)) { job.Running = false; return; }
        var rec = job.Record;
        job.Running = false;
        rec.State = "interrupted";
        rec.Error = ex.Message;
        rec.SpeedBps = 0;
        rec.EtaSeconds = null;
        StateChanged?.Invoke(rec);
    }

    /* ------------------------------------------------------------ helpers */

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static void ApplyHeaders(HttpRequestMessage req, Job job)
    {
        foreach (var kv in job.Headers)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
                req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }
        if (!string.IsNullOrWhiteSpace(job.UserAgent))
        {
            try { req.Headers.UserAgent.ParseAdd(job.UserAgent); } catch { }
        }
    }

    // When the server names the file (Content-Disposition), prefer that
    // name over the one guessed from the URL, keeping it unique.
    private static void AdoptDispositionFileName(Job job, HttpResponseMessage resp)
    {
        var rec = job.Record;
        string? name = resp.Content.Headers.ContentDisposition?.FileName;
        if (string.IsNullOrWhiteSpace(name)) return;
        name = Path.GetFileName(name.Trim().Trim('"')) ?? "";
        if (name.Length == 0) return;
        name = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.Equals(name, rec.FileName, StringComparison.OrdinalIgnoreCase)) return;
        string? dir = Path.GetDirectoryName(rec.ResultFilePath);
        if (string.IsNullOrEmpty(dir)) return;
        string candidate = Path.Combine(dir, name);
        if (File.Exists(candidate))
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 1; i < 1000; i++)
            {
                string trial = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!File.Exists(trial)) { candidate = trial; break; }
            }
        }
        rec.FileName = Path.GetFileName(candidate);
        rec.ResultFilePath = candidate;
    }

    private static void Sample(Job job, int bytes)
    {
        var rec = job.Record;
        job.SampleBytes += bytes;
        var now = DateTime.UtcNow;
        double dt = (now - job.SampleTime).TotalSeconds;
        if (dt < 0.25) return;
        double instant = job.SampleBytes / dt;
        rec.SpeedBps = rec.SpeedBps <= 0 ? instant : rec.SpeedBps * 0.6 + instant * 0.4;
        job.SampleBytes = 0;
        job.SampleTime = now;
        UpdateEta(job);
    }

    private static void UpdateProgress(Job job)
    {
        var rec = job.Record;
        if (rec.TotalBytes is { } t && t > 0)
            rec.Progress = Math.Min(1.0, (double)rec.BytesReceived / t);
        UpdateEta(job);
    }

    private static void UpdateEta(Job job)
    {
        var rec = job.Record;
        rec.EtaSeconds = rec.State == "inProgress" && rec.SpeedBps > 0 &&
            rec.TotalBytes is { } t && t > rec.BytesReceived
            ? (long)((t - rec.BytesReceived) / rec.SpeedBps)
            : null;
    }

    private void MaybeNotify(Job job)
    {
        var now = DateTime.UtcNow;
        if ((now - job.LastNotify).TotalMilliseconds < 200) return;
        job.LastNotify = now;
        ProgressChanged?.Invoke(job.Record);
    }

    private static bool PartsExist(Job job)
    {
        if (job.Segments.Count > 0)
            return job.Segments.All(s => File.Exists(s.PartPath));
        return job.SinglePartPath is not null && File.Exists(job.SinglePartPath);
    }

    private static void CleanupParts(Job job)
    {
        foreach (var seg in job.Segments) TryDelete(seg.PartPath);
        if (job.SinglePartPath is not null) TryDelete(job.SinglePartPath);
    }

    private static void CleanupPartsFor(string finalPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(finalPath);
            string name = Path.GetFileName(finalPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (string part in Directory.EnumerateFiles(dir, name + ".part*"))
                TryDelete(part);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
