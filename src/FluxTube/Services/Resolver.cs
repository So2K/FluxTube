using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace FluxTube.Services;

public sealed record StreamInfo(string VideoId, string Video, string? Audio, Dictionary<string, string> Headers,
    string? Title, double Duration, DateTime ResolvedAt)
{
    public int Vitag { get; init; }
    public int Aitag { get; init; }
    /// <summary>Quick-start stand-in: good for the first seconds only.</summary>
    public bool Preview { get; init; }
    /// <summary>True for active YouTube LIVE broadcasts (HLS manifest, live edge playback, LIVE HUD badge).</summary>
    public bool IsLive { get; init; }
    /// <summary>YouTube ITU-R BS.1770-4 content loudness relative to -14 LKFS (>0 means hotter than -14 LUFS -> attenuate by -LoudnessDb for 1:1 YouTube Web parity).</summary>
    public double? LoudnessDb { get; init; }
    /// <summary>Optional low-res (-2 tiers, &lt;=720p) local proxy URL for instant first-frame ABR start before seamless upgrade to full Video.</summary>
    public string? AbrStarterVideo { get; init; }
    public int AbrStarterHeight { get; init; }
    // googlevideo links live ~6 h; refresh well before that
    public bool Fresh => DateTime.UtcNow - ResolvedAt < TimeSpan.FromHours(4);
}

/// <summary>One warm Python yt-dlp process answering JSON lines (Assets/ytsrv.py). Leaves after two idle minutes.</summary>
internal sealed class PyServer(string name, int threads, int idleSeconds)
{
    private Process? _proc;
    private StreamWriter? _in;
    private readonly object _lock = new();
    // Jobs of the running process. A fresh map per process: the reader of an exited one used to fail and clear the
    // jobs already sent to its successor ("resolver exited", or an answer dropped and a 25 s wait for nothing).
    private ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> _waiting = new();
    private long _lastUse;
    private Timer? _idle;
    private bool _failed;
    private int _seq;

    public bool Ensure()
    {
        lock (_lock)
        {
            _lastUse = Environment.TickCount64;
            _idle ??= new Timer(_ => IdleCheck(), null, 30_000, 30_000);
            if (_failed) return false;
            if (_proc is { HasExited: false }) return true;
            var script = Path.Combine(AppContext.BaseDirectory, "Assets", "ytsrv.py");
            if (!File.Exists(Paths.PyExe) || !File.Exists(script)) return false;
            try
            {
                var psi = new ProcessStartInfo(Paths.PyExe)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                foreach (var a in new[] { "-I", "-u", script, Paths.YtCache, Paths.Deno ?? "", threads.ToString() }) psi.ArgumentList.Add(a);
                _proc = Process.Start(psi)!;
                _in = _proc.StandardInput;
                _in.AutoFlush = true;
                Paths.LogDiag("Resolver", $"ytsrv {name} started pid={_proc.Id} threads={threads} deno={(string.IsNullOrEmpty(Paths.Deno) ? "none" : "ok")}");
                _proc.ErrorDataReceived += (_, e) => { if (e.Data != null) Paths.Log($"[WARN][ytsrv:{name}] {e.Data}"); };
                _proc.BeginErrorReadLine();
                var proc = _proc;
                var waiting = _waiting = new ConcurrentDictionary<string, TaskCompletionSource<JsonNode>>();
                _ = Task.Run(async () =>
                {
                    string? line;
                    while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
                    {
                        try
                        {
                            var n = JsonNode.Parse(line)!;
                            if (n.S("id") is { } rid && waiting.TryRemove(rid, out var w)) w.TrySetResult(n);
                        }
                        catch { }
                    }
                    if (!waiting.IsEmpty)
                    {
                        int exitCode = -1;
                        try { if (proc.HasExited) exitCode = proc.ExitCode; } catch { }
                        Paths.LogConflict("Resolver", $"ytsrv {name} exited (code={exitCode}) with {waiting.Count} pending job(s): {string.Join(", ", waiting.Keys.Take(5))}");
                    }
                    foreach (var w in waiting.Values) w.TrySetException(new IOException("resolver exited"));
                    waiting.Clear();
                });
                return true;
            }
            catch (Exception e)
            {
                Paths.Log($"ytsrv {name} start: {e.Message}");
                _failed = true;
                return false;
            }
        }
    }

    /// <summary>Sends a job and waits for its answer. tag only makes the request id readable in logs.</summary>
    public async Task<JsonNode> Ask(JsonObject req, string tag, int timeoutSeconds = 25)
    {
        var rid = tag + "#" + name + Interlocked.Increment(ref _seq);
        req["id"] = rid;
        var w = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> waiting;
        lock (_lock)
        {
            // registered and written under the same lock: the job lands in the map of the process that receives it
            waiting = _waiting;
            waiting[rid] = w;
        }
        try
        {
            lock (_lock)
            {
                _lastUse = Environment.TickCount64;
                // the process was replaced since the job was registered: move the job to the new one's map
                if (!ReferenceEquals(waiting, _waiting)) { waiting.TryRemove(rid, out _); waiting = _waiting; waiting[rid] = w; }
                _in!.WriteLine(req.ToJsonString());
            }
            try { return await w.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)); }
            catch (TimeoutException)
            {
                Paths.LogConflict("Resolver", $"ytsrv {name} timed out after {timeoutSeconds}s for {tag} (inFlight={waiting.Count})");
                throw new TimeoutException($"resolver {name} timed out after {timeoutSeconds}s");
            }
        }
        finally { waiting.TryRemove(rid, out _); }
    }

    public void Tell(JsonObject req)
    {
        req["id"] = "tell#" + Interlocked.Increment(ref _seq);
        lock (_lock) { _lastUse = Environment.TickCount64; _in?.WriteLine(req.ToJsonString()); }
    }

    private void IdleCheck()
    {
        lock (_lock)
        {
            if (_proc is not { HasExited: false }) return;
            if (Environment.TickCount64 - _lastUse < idleSeconds * 1000L || !_waiting.IsEmpty) return;
            try { _proc.Kill(true); } catch { }
            _proc = null;
            Paths.Log($"resolver {name} idle: stopped");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { if (_proc is { HasExited: false }) _proc.Kill(true); } catch { }
        }
    }
}

/// <summary>
/// Turns a video id into full-quality stream links.
/// Two yt-dlp processes: one reserved for what the user just clicked (it never waits behind anything),
/// one for background prefetch (visible cards, related videos). Separate processes, because parallel
/// extractions inside one Python process slow each other down several times over.
/// </summary>
public sealed class Resolver
{
    public static Resolver Instance { get; } = new();

    private Resolver()
    {
        DpiBypass.RouteChanged += Invalidate;
        foreach (var bg in _bgPool) _freeBg.Enqueue(bg);
        ThreadPool.QueueUserWorkItem(_ => LoadDiskLinkCache());
    }

    private readonly ConcurrentDictionary<string, Task<StreamInfo?>> _cache = new();
    private readonly ConcurrentDictionary<string, (JsonObject Raw, DateTime ResolvedAt)> _diskRaw = new();
    private readonly ConcurrentDictionary<string, string> _failures = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<StreamInfo?>> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _onClickServer = new();
    private readonly LinkedList<string> _queue = new(); // front = most urgent
    private readonly object _qLock = new();
    private int _savePending;
    private static string LinkCachePath => Path.Combine(Paths.Data, "stream_links.json");
    private readonly SemaphoreSlim _slots = new(4, 4);
    private readonly PyServer _click = new("click", 3, 6 * 60);
    private readonly ConcurrentDictionary<string, Task<StreamInfo?>> _exactPending = new();
    // 4 separate GIL-free Python workers (1 thread each) -> 4x faster background prefetching with zero Python GIL contention!
    private readonly PyServer[] _bgPool = [new("bg0", 1, 3 * 60), new("bg1", 1, 3 * 60), new("bg2", 1, 3 * 60), new("bg3", 1, 3 * 60)];
    private readonly ConcurrentQueue<PyServer> _freeBg = new();
    private bool _clickWarmed;

    /// <summary>
    /// The first extraction in a fresh process is slow (player script download, new connections).
    /// Spend it on a card the user is looking at, so the reserved process is hot before the first real click.
    /// </summary>
    public void WarmClickWith(string videoId)
    {
        if (_clickWarmed || videoId.Length != 11) return;
        _clickWarmed = true;
        _ = GetAsync(videoId);
    }
    private const int MaxQueued = 16;

    public string Format => AppSettings.Current.PlayerFormat;

    private static bool Usable(Task<StreamInfo?> t) => !t.IsFaulted && !(t.IsCompletedSuccessfully && t.Result is not { Fresh: true });

    /// <summary>Ready stream if it is already resolved (RAM or persisted 3h disk link cache), without waiting.</summary>
    public StreamInfo? TryGet(string videoId)
    {
        if (_cache.TryGetValue(videoId, out var t) && t.IsCompletedSuccessfully && t.Result is { Fresh: true } s)
            return s;
        return TryMaterializeFromDisk(videoId);
    }

    private StreamInfo? TryMaterializeFromDisk(string videoId)
    {
        if (!_diskRaw.TryGetValue(videoId, out var entry)) return null;
        if (DateTime.UtcNow - entry.ResolvedAt >= TimeSpan.FromHours(3))
        {
            _diskRaw.TryRemove(videoId, out _);
            return null;
        }
        var s = ToStream(videoId, entry.Raw, entry.ResolvedAt, saveToDisk: false);
        if (s != null) _cache[videoId] = Task.FromResult<StreamInfo?>(s);
        return s;
    }

    private void LoadDiskLinkCache()
    {
        try
        {
            if (!File.Exists(LinkCachePath)) return;
            var root = JsonNode.Parse(File.ReadAllText(LinkCachePath)) as JsonObject;
            if (root == null) return;
            if ((root.S("q") ?? "") != AppSettings.Current.PlayerQuality) return;
            if ((root["auth"]?.GetValue<bool>() ?? false) != CookieStore.IsLoggedIn) return;
            if (root["items"] is not JsonObject items) return;
            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(3);
            foreach (var kv in items)
            {
                if (kv.Value is not JsonObject obj) continue;
                var at = DateTime.FromBinary(obj["at"]?.GetValue<long>() ?? 0);
                if (at < cutoff) continue;
                _diskRaw[kv.Key] = ((JsonObject)obj.DeepClone(), at);
            }
        }
        catch { }
    }

    private void RememberDiskLink(string id, JsonNode n, DateTime at)
    {
        try
        {
            var video = n.S("video");
            if (string.IsNullOrEmpty(video)) return;
            var obj = new JsonObject
            {
                ["at"] = at.ToBinary(),
                ["video"] = video,
                ["audio"] = n.S("audio"),
                ["abr_video"] = n.S("abr_video"),
                ["abr_height"] = n["abr_height"]?.DeepClone(),
                ["title"] = n.S("title"),
                ["duration"] = n["duration"]?.DeepClone(),
                ["loudness_db"] = n["loudness_db"]?.DeepClone(),
                ["headers"] = n["headers"]?.DeepClone(),
            };
            _diskRaw[id] = (obj, at);
            if (_diskRaw.Count > 140)
            {
                foreach (var old in _diskRaw.OrderBy(x => x.Value.ResolvedAt).Take(30).Select(x => x.Key).ToList())
                    _diskRaw.TryRemove(old, out _);
            }
            if (Interlocked.Exchange(ref _savePending, 1) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(3000).ConfigureAwait(false);
                        Interlocked.Exchange(ref _savePending, 0);
                        var items = new JsonObject();
                        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(3);
                        foreach (var kv in _diskRaw)
                            if (kv.Value.ResolvedAt >= cutoff) items[kv.Key] = kv.Value.Raw.DeepClone();
                        var root = new JsonObject
                        {
                            ["q"] = AppSettings.Current.PlayerQuality,
                            ["auth"] = CookieStore.IsLoggedIn,
                            ["items"] = items,
                        };
                        File.WriteAllText(LinkCachePath, root.ToJsonString());
                    }
                    catch { Interlocked.Exchange(ref _savePending, 0); }
                });
            }
        }
        catch { }
    }

    public string? FailureFor(string videoId) => _failures.TryGetValue(videoId, out var reason) ? reason : null;

    /// <summary>The user wants this one now: it goes straight to the reserved process, whatever the background is doing.</summary>
    public Task<StreamInfo?> GetAsync(string videoId)
    {
        // (a disk copy whose link the proxy found dead is dropped by ForgetLinks, so it is not registered again here)
        if (TryMaterializeFromDisk(videoId) is { } diskHit)
            return Task.FromResult<StreamInfo?>(diskHit);
        TaskCompletionSource<StreamInfo?> tcs;
        lock (_qLock)
        {
            if (_cache.TryGetValue(videoId, out var t) && Usable(t))
            {
                if (t.IsCompleted || !_pending.TryGetValue(videoId, out tcs!)) return t;
            }
            else
            {
                if (_cache.Count > 256)
                {
                    foreach (var k in _cache.Keys.Take(64).ToList())
                        if (!_pending.ContainsKey(k)) _cache.TryRemove(k, out _);
                }
                tcs = new TaskCompletionSource<StreamInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _cache[videoId] = tcs.Task;
                _pending[videoId] = tcs;
            }
            _queue.Remove(videoId); // not started in the background yet: no need to do it twice
        }
        if (_onClickServer.TryAdd(videoId, 0))
            _ = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                StreamInfo? s = null;
                try { s = _click.Ensure() ? await ViaServerAsync(_click, videoId, null) : await ViaExeAsync(videoId); }
                finally
                {
                    _onClickServer.TryRemove(videoId, out _);
                    Paths.Log($"resolve {videoId} {(s != null ? "ok" : "fail")} {sw.ElapsedMilliseconds} ms (click)");
                    Finish(videoId, tcs, s);
                    // Forget() during the job replaced the pending entry: whoever waits on the new one must get this result too
                    if (_pending.TryGetValue(videoId, out var later) && !ReferenceEquals(later, tcs)) Finish(videoId, later, s);
                }
            });
        return tcs.Task;
    }

    /// <summary>Background hint. Most recent hints win; old ones drop off when the queue is full.</summary>
    public void Prefetch(string videoId, bool urgent = false)
    {
        if (string.IsNullOrEmpty(videoId) || videoId.Length != 11) return;
        if (_cache.TryGetValue(videoId, out var t) && Usable(t))
        {
            if (urgent) lock (_qLock) { if (_queue.Remove(videoId)) _queue.AddFirst(videoId); }
            return;
        }
        var tcs = new TaskCompletionSource<StreamInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _cache[videoId] = tcs.Task;
        _pending[videoId] = tcs;
        lock (_qLock)
        {
            _queue.Remove(videoId);
            _queue.AddFirst(videoId); // LIFO: the newest hint is what the user looks at now
            while (_queue.Count > MaxQueued)
            {
                var old = _queue.Last!.Value;
                _queue.RemoveLast();
                if (_pending.TryRemove(old, out var dropped)) { _cache.TryRemove(old, out _); dropped.TrySetResult(null); }
            }
        }
        _ = Task.Run(Pump);
    }

    public void Invalidate()
    {
        _cache.Clear(); _failures.Clear(); _diskRaw.Clear();
        try { if (File.Exists(LinkCachePath)) File.Delete(LinkCachePath); } catch { }
    } // quality or cookies changed

    /// <summary>The remembered links of this video stopped working (the proxy is refreshing them): never hand them out again.</summary>
    public void ForgetLinks(string videoId)
    {
        _diskRaw.TryRemove(videoId, out _);
        if (_cache.TryGetValue(videoId, out var t) && t.IsCompleted) _cache.TryRemove(videoId, out _);
    }

    public void Forget(string videoId) { _cache.TryRemove(videoId, out _); _diskRaw.TryRemove(videoId, out _); _pending.TryRemove(videoId, out _); _failures.TryRemove(videoId, out _); }

    /// <summary>Starts the click and background Python processes early so their import cost is paid before the first click.</summary>
    public void Warm() { _click.Ensure(); foreach (var bg in _bgPool) bg.Ensure(); }

    public void Dispose() { _click.Dispose(); foreach (var bg in _bgPool) bg.Dispose(); }

    /// <summary>First finished attempt wins; a failure only counts when nobody else is still trying.</summary>
    private void Finish(string id, TaskCompletionSource<StreamInfo?> tcs, StreamInfo? s)
    {
        if (s != null) { _failures.TryRemove(id, out _); tcs.TrySetResult(s); }
        else if (!_onClickServer.ContainsKey(id) && !_running.ContainsKey(id)) tcs.TrySetResult(null);
        if (tcs.Task.IsCompleted)
        {
            _pending.TryRemove(new KeyValuePair<string, TaskCompletionSource<StreamInfo?>>(id, tcs));
            if (tcs.Task.Result == null) _cache.TryRemove(new KeyValuePair<string, Task<StreamInfo?>>(id, tcs.Task));
        }
    }

    private readonly ConcurrentDictionary<string, byte> _running = new();

    private async Task Pump()
    {
        while (true)
        {
            if (!await _slots.WaitAsync(0)) return;
            string? id;
            lock (_qLock)
            {
                id = _queue.First?.Value;
                if (id != null) _queue.RemoveFirst();
            }
            if (id == null || !_pending.TryGetValue(id, out var tcs)) { _slots.Release(); if (id == null) return; continue; }
            if (!_freeBg.TryDequeue(out var srv)) srv = _bgPool[0];
            _running[id] = 0;
            _ = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                StreamInfo? s = null;
                try { s = srv.Ensure() ? await ViaServerAsync(srv, id, null) : await ViaExeAsync(id); }
                finally
                {
                    _freeBg.Enqueue(srv);
                    _running.TryRemove(id, out _);
                    Paths.Log($"resolve {id} {(s != null ? "ok" : "fail")} {sw.ElapsedMilliseconds} ms");
                    Finish(id, tcs, s);
                    _slots.Release();
                    _ = Task.Run(Pump);
                }
            });
        }
    }

    /// <summary>Tells YouTube the video was watched (history and recommendations), off the critical path.</summary>
    public void MarkWatched(string videoId)
    {
        if (!AppSettings.Current.MarkWatched || !CookieStore.IsLoggedIn || videoId.Length != 11) return;
        _ = Task.Run(() =>
        {
            var srv = _bgPool[0];
            if (!srv.Ensure()) return;
            srv.Tell(new JsonObject
            {
                ["url"] = "https://www.youtube.com/watch?v=" + videoId,
                ["format"] = Format,
                ["cookies"] = Paths.Cookies,
                ["proxy"] = YtDlp.EffectiveProxy,
                ["mark"] = true,
            });
        });
    }

    /// <summary>
    /// A fresh link for exactly these formats: used to continue a stream that is partly in the disk cache
    /// (a new link for the same itag continues the same file). Deduplicated per videoId+itags.
    /// </summary>
    public Task<StreamInfo?> GetExactAsync(string videoId, int vitag, int aitag)
    {
        var fmt = aitag > 0 ? $"{vitag}+{aitag}" : vitag.ToString();
        var key = $"{videoId}:{fmt}";
        return _exactPending.GetOrAdd(key, k => Task.Run(async () =>
        {
            // without the Python server (no venv on this PC) a mid-video refresh had no way at all: playback died on
            // the first 403 or link expiry. The standalone yt-dlp.exe can answer the same exact formats.
            try
            {
                if (_click.Ensure()) return await ViaServerAsync(_click, videoId, fmt, timeoutSeconds: 20).ConfigureAwait(false);
                return File.Exists(Paths.YtDlp) ? await ViaExeAsync(videoId, fmt).ConfigureAwait(false) : null;
            }
            finally { _exactPending.TryRemove(k, out _); }
        }));
    }

    // ---------------- backends ----------------

    private async Task<StreamInfo?> ViaServerAsync(PyServer srv, string id, string? format, int timeoutSeconds = 25)
    {
        var req = new JsonObject
        {
            ["url"] = "https://www.youtube.com/watch?v=" + id,
            ["format"] = format ?? Format,
            ["exact"] = format != null,
            ["cookies"] = CookieStore.IsLoggedIn ? Paths.Cookies : null,
            ["proxy"] = YtDlp.EffectiveProxy,
        };
        try
        {
            var n = await srv.Ask(req, id, timeoutSeconds);
            if (n["ok"]?.GetValue<bool>() != true)
            {
                var error = n.S("error") ?? "YouTube не вернул ссылку на видео";
                _failures[id] = error;
                Paths.Log($"resolve {id}: {error}");
                return null;
            }
            return ToStream(id, n);
        }
        catch (TimeoutException e)
        {
            Paths.Log($"resolve {id}: {e.Message}");
            return null;
        }
        catch (Exception e)
        {
            Paths.Log($"resolve {id}: {e.Message}");
            return format == null ? await ViaExeAsync(id) : null;
        }
    }

    private async Task<StreamInfo?> ViaExeAsync(string id, string? exactFormat = null)
    {
        var psi = new ProcessStartInfo(Paths.YtDlp)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "--no-warnings", "--no-playlist", "-f", exactFormat ?? Format + "/b", "--extractor-args", "youtube:skip=translated_subs",
                     "--cache-dir", Paths.YtCache, "-j" }) psi.ArgumentList.Add(a);
        foreach (var a in YtDlp.CommonArgs(forPlayer: false).Where(a => a != "--impersonate" && a != "chrome")) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("https://www.youtube.com/watch?v=" + id);
        try
        {
            using var p = Process.Start(psi)!;
            // nobody reads the errors, but an unread pipe fills up and blocks the process; and never wait forever
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string json;
            try
            {
                json = await p.StandardOutput.ReadToEndAsync(limit.Token);
                await p.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                Paths.Log($"resolve {id}: yt-dlp gave no answer in 60 s");
                return null;
            }
            if (p.ExitCode != 0 || json.Length == 0) return null;
            var info = JsonNode.Parse(json)!;
            var n = new JsonObject { ["title"] = info.S("title"), ["duration"] = info["duration"]?.DeepClone() };
            if (info["formats"] is JsonArray allFmts)
            {
                var qList = new List<QuickStream.VideoQualityOption>();
                foreach (var f in allFmts)
                {
                    var vc = f.S("vcodec");
                    if (string.IsNullOrEmpty(vc) || vc == "none") continue;
                    int fw = (int)Long(f!, "width"), fh = (int)Long(f!, "height");
                    var lbl = f.S("format_note");
                    int tier = QuickStream.NormalizeTierHeight(fw, fh, lbl);
                    if (tier < 100) continue;
                    int fps = (int)Math.Round(f?["fps"]?.GetValue<double>() ?? 0);
                    bool hdr = (f.S("dynamic_range")?.Contains("HDR", StringComparison.OrdinalIgnoreCase) == true)
                        || (lbl?.Contains("HDR", StringComparison.OrdinalIgnoreCase) == true);
                    qList.Add(new QuickStream.VideoQualityOption(tier, fps, hdr));
                }
                if (qList.Count > 0) QuickStream.SetQualities(id, qList);
            }
            if (info["requested_formats"] is JsonArray rf && rf.Count > 0)
            {
                n["video"] = rf[0].S("url");
                n["audio"] = rf.Count > 1 ? rf[1].S("url") : null;
                n["video_avail"] = rf[0]?["available_at"]?.DeepClone();
                n["audio_avail"] = rf.Count > 1 ? rf[1]?["available_at"]?.DeepClone() : null;
                n["loudness_db"] = (rf.Count > 1 ? rf[1]?["loudness_db"] : rf[0]?["loudness_db"])?.DeepClone();
                n["headers"] = rf[0]?["http_headers"]?.DeepClone();
            }
            else
            {
                n["video"] = info.S("url");
                n["loudness_db"] = info["loudness_db"]?.DeepClone();
                n["headers"] = info["http_headers"]?.DeepClone();
            }
            return ToStream(id, n);
        }
        catch (Exception e)
        {
            Paths.Log("yt-dlp exe resolve: " + e.Message);
            return null;
        }
    }

    private StreamInfo? ToStream(string id, JsonNode n, DateTime? resolvedAt = null, bool saveToDisk = true)
    {
        if (n["qualities"] is JsonArray qArr && qArr.Count > 0)
        {
            var qList = new List<QuickStream.VideoQualityOption>();
            foreach (var q in qArr)
            {
                if (q == null) continue;
                int fw = (int)Long(q, "w"), fh = (int)Long(q, "h");
                var lbl = q.S("label");
                int tier = QuickStream.NormalizeTierHeight(fw, fh, lbl);
                if (tier < 100) continue;
                int fps = (int)Long(q, "fps");
                bool hdr = q["hdr"] is JsonValue hv && hv.TryGetValue<bool>(out var hb) && hb;
                qList.Add(new QuickStream.VideoQualityOption(tier, fps, hdr));
            }
            if (qList.Count > 0) QuickStream.SetQualities(id, qList);
        }
        var video = n.S("video");
        if (video == null) return null;
        var headers = new Dictionary<string, string>();
        if (n["headers"] is JsonObject h)
            foreach (var kv in h) if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) headers[kv.Key] = s;
        double dur = 0;
        try { dur = n["duration"]?.GetValue<double>() ?? 0; } catch { }
        var audio = n.S("audio");
        // HLS manifests (live streams & HLS-only videos) must go straight to mpv — StreamProxy only proxies byte-range VOD streams!
        bool isHls = video.Contains("hls_playlist", StringComparison.OrdinalIgnoreCase)
            || video.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            || video.Contains("/manifest/", StringComparison.OrdinalIgnoreCase);
        bool isLive = (n["is_live"] is JsonValue lv && lv.TryGetValue<bool>(out var lvb) && lvb) || (isHls && dur <= 0);
        if (isHls)
        {
            var playUrl = isLive ? Player.StreamProxy.Instance.RegisterLiveDvr(video, headers) : video;
            return new StreamInfo(id, playUrl, audio, headers, n.S("title"), dur, DateTime.UtcNow) { Vitag = 0, Aitag = 0, IsLive = isLive };
        }

        // mpv talks to our local proxy, which handles available_at and bounded ranges (see StreamProxy)
        var proxy = Player.StreamProxy.Instance;
        int vitag = Player.StreamProxy.ItagOf(video), aitag = audio != null ? Player.StreamProxy.ItagOf(audio) : 0;
        static long Clen(string url) => long.TryParse(System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["clen"], out var l) ? l : 0;
        // If YouTube re-encoded this itag with a different byte length, drop stale cache cleanly instead of failing playback!
        if (proxy.LengthOf(id, vitag) is > 0 and var have && Clen(video) is > 0 and var got && have != got)
        {
            Paths.LogConflict("Resolver", $"{id}: itag {vitag} content-length mismatch ({have} -> {got}), invalidating stale cache");
            proxy.InvalidateItag(id, vitag);
        }
        double? ldb = null;
        try { if (n["loudness_db"] is JsonValue lvDb && lvDb.TryGetValue<double>(out var ldVal) && !double.IsNaN(ldVal)) ldb = ldVal; } catch { }
        ldb ??= QuickStream.LoudnessOf(id) ?? Db.CacheVideo(id)?.LoudnessDb;
        // the cache index knows the video before any of its bytes land on disk (zero plays: cleaned up first)
        if (Db.CacheVideo(id) is not { } known || known.Vitag != vitag || known.Aitag != aitag)
            MediaCache.NoteSeen(id, AppSettings.Current.PlayerQuality, vitag, aitag, ldb);
        else if (ldb.HasValue && known.LoudnessDb == null)
            Db.CacheSetLoudness(id, ldb.Value);
        var localVideo = proxy.Register(video, Long(n, "video_avail"), headers, 256 * 1024, id);
        var localAudio = audio != null ? proxy.Register(audio, Long(n, "audio_avail"), headers, 96 * 1024, id) : null;
        string? localAbr = null;
        int abrH = (int)Long(n, "abr_height");
        if (AppSettings.Current.AbrFastStart && n.S("abr_video") is { Length: > 0 } abrUrl && abrUrl != video)
        {
            localAbr = proxy.Register(abrUrl, Long(n, "abr_avail"), headers, 128 * 1024, id);
            _ = proxy.PrefillAsync(localAbr);
        }
        _ = proxy.PrefillAsync(localVideo);
        if (localAudio != null) _ = proxy.PrefillAsync(localAudio);
        var at = resolvedAt ?? DateTime.UtcNow;
        if (saveToDisk) RememberDiskLink(id, n, at);
        return new StreamInfo(id, localVideo, localAudio, headers, n.S("title"), dur, at)
        {
            Vitag = vitag, Aitag = aitag, LoudnessDb = ldb,
            AbrStarterVideo = localAbr, AbrStarterHeight = abrH,
        };
    }

    private static long Long(JsonNode n, string key)
    {
        try { return (long)(n[key]?.GetValue<double>() ?? 0); } catch { return 0; }
    }

    // ---------------- python provisioning ----------------

    /// <summary>Creates/updates the private Python env with yt-dlp in the background. Daily pip -U keeps up with YouTube.</summary>
    public static async Task ProvisionAsync()
    {
        try
        {
            var python = Paths.FindOnPath("python.exe");
            if (python == null || python.Contains("WindowsApps")) return;
            if (!File.Exists(Paths.PyExe))
            {
                await Run(python, "-m", "venv", Paths.PyEnv);
                await Run(Paths.PyExe, "-m", "pip", "install", "-q", "--disable-pip-version-check", "yt-dlp[default]");
            }
            else if ((DateTime.UtcNow - AppSettings.Current.LastPyUpdate).TotalHours > 20)
            {
                await Run(Paths.PyExe, "-m", "pip", "install", "-q", "--disable-pip-version-check", "-U", "yt-dlp[default]");
                AppSettings.Current.LastPyUpdate = DateTime.UtcNow;
                AppSettings.Current.Save();
            }
        }
        catch (Exception e) { Paths.Log("python provision: " + e.Message); }
    }

    private static async Task Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        var e = (await err).Trim();
        Paths.Log($"{Path.GetFileName(exe)} {string.Join(' ', args)} -> {p.ExitCode} {e[..Math.Min(200, e.Length)]}");
    }
}
