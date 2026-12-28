using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluxTube.Player;

namespace FluxTube.Services;

/// <summary>
/// Stream links from one direct player request, no yt-dlp on the way:
///  1. as the Vision Pro client: plain links to every format that serve the whole stream at full speed, with no
///     JavaScript challenge, no token and no pre-roll ad delay. One request, well under a second. This is the normal path.
///  2. as the Quest client, when the first refuses a video: links that serve only the beginning of each stream
///     (4-20 MB). Playback starts on them, and the proper link for the same format from yt-dlp continues the same file.
/// Both are the same client identities yt-dlp itself uses. yt-dlp stays as the last resort.
/// </summary>
public static class QuickStream
{
    private sealed record Client(string Name, int Id, string Version, string UA, string DeviceMake, string DeviceModel, string OsName, string OsVersion, int? AndroidSdk, bool WholeStream);

    private static readonly Client Vision = new("VISIONOS", 101, "1.02",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15",
        "Apple", "RealityDevice17,1", "visionOS", "26.5.23O471", null, WholeStream: true);

    private static readonly Client Quest = new("ANDROID_VR", 28, "1.65.10",
        "com.google.android.apps.youtube.vr.oculus/1.65.10 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip",
        "Oculus", "Quest 3", "Android", "12L", 32, WholeStream: false);

    private static readonly Client Tv = new("TVHTML5", 7, "7.20260114.12.00",
        "Mozilla/5.0 (ChromiumStylePlatform) Cobalt/Version",
        "Cobalt", "SmartTV", "Linux", "6.1", null, WholeStream: true);

    private static volatile HttpClient Http = Make();
    private static readonly ConcurrentDictionary<string, Task<StreamInfo?>> _cache = new();
    private static long _visionBlockedUntil;
    private static long _questBlockedUntil;
    private static long _tvBlockedUntil;
    private static long _netBackoffUntil;
    private static bool IsVisionBlocked => Environment.TickCount64 < Interlocked.Read(ref _visionBlockedUntil);
    private static bool IsQuestBlocked => Environment.TickCount64 < Interlocked.Read(ref _questBlockedUntil);
    private static bool IsTvBlocked => !CookieStore.IsLoggedIn || Environment.TickCount64 < Interlocked.Read(ref _tvBlockedUntil);
    private static bool IsNetBackedOff => Environment.TickCount64 < Interlocked.Read(ref _netBackoffUntil);
    public static bool IsBlocked => IsNetBackedOff || (IsVisionBlocked && IsQuestBlocked && IsTvBlocked);
    private static readonly object _visitorLock = new();
    private static Task<string?>? _visitor;
    private static DateTime _visitorAt;
    private static long _fgPriorityUntilTick;

    private sealed record DiskQuickLink(string VideoUrl, string? AudioUrl, int Vitag, int Aitag, double? LoudnessDb, string? Title, double Duration, string UA, DateTime At);
    private static readonly ConcurrentDictionary<string, DiskQuickLink> _diskLinks = new();
    private static int _diskSavePending;
    private static int _diskLoaded;
    private static string QuickLinkCachePath => Path.Combine(Paths.Data, "quick_links.json");

    /// <summary>Pauses background card prefetches and aborts competing speculative downloads so 100% of bandwidth goes to Frame #1.</summary>
    public static void NotifyForegroundStarting(int holdMs = 1500)
        => Interlocked.Exchange(ref _fgPriorityUntilTick, Environment.TickCount64 + holdMs);

    public static void NotifyForegroundStarting(string videoId, int holdMs = 1600)
    {
        Interlocked.Exchange(ref _fgPriorityUntilTick, Environment.TickCount64 + holdMs);
        _latestUrgentId = null;
        StreamProxy.Instance.CancelBackgroundPrefills(videoId);
    }

    public static void ClearForegroundStarting()
        => Interlocked.Exchange(ref _fgPriorityUntilTick, 0);

    static QuickStream()
    {
        DpiBypass.RouteChanged += () => { Http = Make(); lock (_visitorLock) _visitor = null; Invalidate(); };
    }

    private static HttpClient Make()
    {
        var h = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All, UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10), PooledConnectionIdleTimeout = TimeSpan.FromMinutes(4), EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            KeepAlivePingDelay = TimeSpan.FromSeconds(25),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(8),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            Proxy = DpiBypass.DynamicProxy,
            UseProxy = true,
        };
        return new HttpClient(h) { Timeout = TimeSpan.FromSeconds(15), DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
    }

    /// <summary>Restores persisted 3.5h quick stream links, pre-connects HTTP/2 TLS to YouTube, and shares VisitorData with InnerTube.</summary>
    public static void Warm()
    {
        if (Interlocked.Exchange(ref _diskLoaded, 1) == 0)
            ThreadPool.QueueUserWorkItem(_ => LoadDiskLinks());
        _ = VisitorAsync();
        // Pre-establish TLS 1.3 + HTTP/2 connection on QuickStream.Http so the very first click pays 0ms handshake cost (~150ms vs ~400ms!)
        _ = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, "https://www.youtube.com/generate_204");
                req.Headers.TryAddWithoutValidation("User-Agent", Vision.UA);
                using var _ = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private static void LoadDiskLinks()
    {
        try
        {
            var path = QuickLinkCachePath;
            if (!File.Exists(path)) return;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return;
            if ((root.S("q") ?? "") != AppSettings.Current.PlayerQuality) return;
            if ((root.S("lang") ?? "") != AppSettings.Current.AudioLanguage) return;
            if (root["items"] is not JsonObject items) return;
            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(3.5);
            foreach (var kv in items)
            {
                if (kv.Value is not JsonObject o) continue;
                var at = DateTime.FromBinary(o["at"]?.GetValue<long>() ?? 0);
                if (at < cutoff) continue;
                var vUrl = o.S("v");
                if (string.IsNullOrEmpty(vUrl)) continue;
                double? ldb = o["ldb"] is JsonValue lv && lv.TryGetValue<double>(out var ld) ? ld : null;
                double dur = o["dur"] is JsonValue dv && dv.TryGetValue<double>(out var dd) ? dd : 0;
                int vi = o["vi"] is JsonValue viv && viv.TryGetValue<int>(out var vii) ? vii : 0;
                int ai = o["ai"] is JsonValue aiv && aiv.TryGetValue<int>(out var aii) ? aii : 0;
                var dl = new DiskQuickLink(vUrl, o.S("a"), vi, ai, ldb, o.S("t"), dur, o.S("ua") ?? Vision.UA, at);
                _diskLinks[kv.Key] = dl;
                if (ldb is { } val) _loudness.TryAdd(kv.Key, val);
            }
        }
        catch { }
    }

    private static void SaveDiskLink(string id, DiskQuickLink link)
    {
        _diskLinks[id] = link;
        if (_diskLinks.Count > 180)
        {
            foreach (var old in _diskLinks.OrderBy(x => x.Value.At).Take(40).Select(x => x.Key).ToList())
                _diskLinks.TryRemove(old, out _);
        }
        if (Interlocked.Exchange(ref _diskSavePending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500).ConfigureAwait(false);
                Interlocked.Exchange(ref _diskSavePending, 0);
                var items = new JsonObject();
                var cutoff = DateTime.UtcNow - TimeSpan.FromHours(3.5);
                foreach (var kv in _diskLinks)
                {
                    var d = kv.Value;
                    if (d.At < cutoff) continue;
                    var o = new JsonObject
                    {
                        ["at"] = d.At.ToBinary(),
                        ["v"] = d.VideoUrl,
                        ["a"] = d.AudioUrl,
                        ["vi"] = d.Vitag,
                        ["ai"] = d.Aitag,
                        ["t"] = d.Title,
                        ["dur"] = d.Duration,
                        ["ua"] = d.UA,
                    };
                    if (d.LoudnessDb is { } ldb) o["ldb"] = ldb;
                    items[kv.Key] = o;
                }
                var root = new JsonObject
                {
                    ["q"] = AppSettings.Current.PlayerQuality,
                    ["lang"] = AppSettings.Current.AudioLanguage,
                    ["items"] = items,
                };
                var path = QuickLinkCachePath;
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, root.ToJsonString());
                File.Move(tmp, path, overwrite: true);
            }
            catch { Interlocked.Exchange(ref _diskSavePending, 0); }
        });
    }

    private static Task<string?> VisitorAsync()
    {
        if (InnerTube.Instance.CachedVisitorData is { Length: > 0 } sharedVisitor)
            return Task.FromResult<string?>(sharedVisitor);
        lock (_visitorLock)
        {
            if (_visitor != null && (DateTime.UtcNow - _visitorAt).TotalHours < 5 && !_visitor.IsFaulted && !(_visitor.IsCompleted && _visitor.Result == null))
                return _visitor;
            _visitorAt = DateTime.UtcNow;
            return _visitor = Task.Run(async () =>
            {
                // Wait for InnerTube's single session boot / cached session first so we NEVER download ~1.5 MB youtube.com HTML twice!
                var fromYt = await InnerTube.Instance.GetOrWarmVisitorAsync().ConfigureAwait(false);
                if (!string.IsNullOrEmpty(fromYt)) return fromYt;
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/");
                    req.Headers.TryAddWithoutValidation("User-Agent", InnerTube.UserAgent);
                    req.Headers.TryAddWithoutValidation("Accept-Language", "ru,en;q=0.8");
                    req.Headers.TryAddWithoutValidation("Cookie", "SOCS=CAI");
                    using var resp = await Http.SendAsync(req);
                    var html = await resp.Content.ReadAsStringAsync();
                    const string mark = "\"VISITOR_DATA\":\"";
                    var i = html.IndexOf(mark, StringComparison.Ordinal);
                    if (i < 0) { Paths.Log($"quick visitor: no VISITOR_DATA in {html.Length} chars, http {(int)resp.StatusCode}"); return null; }
                    i += mark.Length;
                    var end = html.IndexOf('"', i);
                    return end > i ? html[i..end] : null;
                }
                catch (Exception e) { Paths.Log("quick visitor: " + e.Message); return (string?)null; }
            });
        }
    }

    private static bool Good(Task<StreamInfo?> t) => !(t.IsCompleted && (t.IsFaulted || t.IsCanceled || t.Result == null || (DateTime.UtcNow - t.Result.ResolvedAt).TotalHours >= 4));

    public static StreamInfo? TryGet(string videoId)
    {
        if (_cache.TryGetValue(videoId, out var t) && t.IsCompletedSuccessfully && Good(t))
            return t.Result;
        if (_diskLinks.TryRemove(videoId, out var dl) && (DateTime.UtcNow - dl.At).TotalHours < 3.5)
        {
            var headers = new Dictionary<string, string> { ["User-Agent"] = dl.UA };
            var proxy = StreamProxy.Instance;
            var vLocal = proxy.Register(dl.VideoUrl, 0, headers, 512 * 1024, videoId, unproven: false);
            var aLocal = !string.IsNullOrEmpty(dl.AudioUrl) ? proxy.Register(dl.AudioUrl!, 0, headers, 128 * 1024, videoId, unproven: false) : null;
            var si = new StreamInfo(videoId, vLocal, aLocal, headers, dl.Title, dl.Duration, dl.At)
            {
                Vitag = dl.Vitag, Aitag = dl.Aitag, Preview = false, LoudnessDb = dl.LoudnessDb,
            };
            _cache[videoId] = Task.FromResult<StreamInfo?>(si);
            return si;
        }
        return null;
    }

    private sealed class InFlight
    {
        public volatile int Started;
        public volatile int Stolen;
        public readonly TaskCompletionSource<StreamInfo?> CutThrough = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static readonly SemaphoreSlim Gate = new(2, 2);
    private static readonly SemaphoreSlim UrgentGate = new(2, 2);
    private static readonly ConcurrentDictionary<string, byte> Waiting = new();
    private static readonly ConcurrentDictionary<string, byte> UrgentRunning = new();
    private static readonly ConcurrentDictionary<string, InFlight> _inflight = new();
    private static volatile string? _latestUrgentId;

    private static void TrimCache<T>(ConcurrentDictionary<string, T> dict, int cap)
    {
        if (dict.Count <= cap) return;
        int remove = dict.Count - cap * 3 / 4;
        foreach (var k in dict.Keys)
        {
            if (remove-- <= 0) break;
            dict.TryRemove(k, out _);
        }
    }

    // Player API answers kept for a while (links stay valid for hours): a click on a card whose answer is already here
    // skips the 0.15-0.25 s API round trip, and the card's googlevideo host is already connected.
    private static readonly ConcurrentDictionary<string, (long Until, Task<JsonNode?> Task)> _apiCache = new();
    private static readonly SemaphoreSlim ApiGate = new(3, 3);
    private static readonly object _warmLock = new();
    private static long _warmWindowStart;
    private static int _warmInWindow;

    private static Task<JsonNode?> PlayerCachedAsync(Client c, string id, string visitor)
    {
        var key = c.Name + ":" + id;
        long now = Environment.TickCount64;
        if (_apiCache.TryGetValue(key, out var e) && now < e.Until
            && !(e.Task.IsCompleted && (!e.Task.IsCompletedSuccessfully || e.Task.Result == null)))
            return e.Task;
        var t = PlayerAsync(c, id, visitor);
        // A parsed player answer is a JsonNode tree of several hundred KB: 300 of them (every warmed card over a long
        // session) were a big share of the managed heap. The cards on screen and the last few clicked are what pays off.
        // Oldest first (smallest Until = stored earliest): a trim in hash order dropped cards that were on screen.
        if (_apiCache.Count > 64)
            foreach (var old in _apiCache.OrderBy(x => x.Value.Until).Take(_apiCache.Count - 48).Select(x => x.Key).ToList())
                _apiCache.TryRemove(old, out _);
        _apiCache[key] = (now + 40 * 60_000, t);
        return t;
    }

    private static void ForgetApi(Client c, string id) => _apiCache.TryRemove(c.Name + ":" + id, out _);

    // Cards warmed most recently (what is on screen now). Their hosts are re-connected every 20 s while the app is used,
    // because idle connections get closed and a click on a card with a closed one pays TCP + TLS again (measured:
    // 0.11-0.13 s ready with an open connection, 0.48-0.62 s without).
    private static readonly LinkedList<(string Id, long At)> _recentWarm = new();
    private static Timer? _keepWarmTimer;

    private static void NoteWarm(string id)
    {
        lock (_recentWarm)
        {
            for (var node = _recentWarm.First; node != null; node = node.Next)
                if (node.Value.Id == id) { _recentWarm.Remove(node); break; }
            _recentWarm.AddFirst((id, Environment.TickCount64));
            while (_recentWarm.Count > 16) _recentWarm.RemoveLast();
        }
        _keepWarmTimer ??= new Timer(_ => KeepWarm(), null, 20_000, 20_000);
    }

    private static void KeepWarm()
    {
        (string Id, long At)[] list;
        lock (_recentWarm) list = _recentWarm.ToArray();
        long now = Environment.TickCount64;
        foreach (var (id, at) in list)
        {
            if (now - at > 180_000) continue; // nobody looked at these cards for 3 minutes
            if (_apiCache.TryGetValue(Vision.Name + ":" + id, out var e) && now < e.Until && e.Task.IsCompletedSuccessfully && e.Task.Result is { } n)
                PreconnectFor(n);
        }
    }

    /// <summary>
    /// Cheap readiness for a card the user may click: only the player API answer (a few KB) and open connections to its
    /// video host, no media bytes, so many cards can be ready without taking bandwidth from what is playing.
    /// Limited to 24 new cards per 10 s, to look like a person browsing and not like a bot.
    /// </summary>
    public static void WarmApi(string videoId)
    {
        if (videoId.Length != 11 || !AppSettings.Current.QuickStart || IsBlocked || IsVisionBlocked) return;
        NoteWarm(videoId);
        if (_apiCache.TryGetValue(Vision.Name + ":" + videoId, out var e) && Environment.TickCount64 < e.Until && !e.Task.IsFaulted)
        {
            // already answered: only make sure its video host is still connected (idle connections close after a while)
            if (e.Task.IsCompletedSuccessfully && e.Task.Result is { } known) PreconnectFor(known);
            return;
        }
        if (TryGet(videoId) != null) return;
        lock (_warmLock)
        {
            long now = Environment.TickCount64;
            if (now - _warmWindowStart > 10_000) { _warmWindowStart = now; _warmInWindow = 0; }
            if (++_warmInWindow > 24) return;
        }
        _ = Task.Run(async () =>
        {
            await ApiGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (IsVisionBlocked) return;
                var visitor = await VisitorAsync().ConfigureAwait(false);
                if (visitor == null) return;
                var n = await PlayerCachedAsync(Vision, videoId, visitor).ConfigureAwait(false);
                if (n == null) return;
                var status = n["playabilityStatus"]?["status"]?.GetValue<string>();
                if (status != "OK")
                {
                    ForgetApi(Vision, videoId); // the click path decides what a refusal means
                    return;
                }
                PreconnectFor(n);
            }
            catch { }
            finally { ApiGate.Release(); }
        });
    }

    private static void PreconnectFor(JsonNode n)
    {
        try
        {
            if (n["playabilityStatus"]?["status"]?.GetValue<string>() != "OK") return;
            var fmts = n["streamingData"]?["adaptiveFormats"]?.AsArray();
            if (fmts == null) return;
            foreach (var f in fmts)
            {
                var u = f?["url"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(u)) { FluxTube.Player.StreamProxy.Instance.Preconnect(u); break; }
            }
        }
        catch { }
    }

    /// <summary>
    /// A video that will continue from a saved position starts reading there, not at byte 0: the head prefetched above
    /// does not help it. Cache the keyframe block at the resume point too (video and audio), so its click is as instant.
    /// </summary>
    internal static async Task PrefillResumePointAsync(StreamInfo s, bool clicked = false)
    {
        try
        {
            if (s.IsLive || Db.ResumePosition(s.VideoId) is not { } at || at <= 0) return;
            if (!clicked && Environment.TickCount64 < Interlocked.Read(ref _fgPriorityUntilTick)) return;
            var rsw = System.Diagnostics.Stopwatch.StartNew();
            var proxy = FluxTube.Player.StreamProxy.Instance;
            bool slow = FluxTube.Player.NetProfile.Slow;
            var v = proxy.PrefillAtTimeAsync(s.Video, at, slow ? 512 * 1024 : 2 * 1024 * 1024);
            var a = s.Audio != null ? proxy.PrefillAtTimeAsync(s.Audio, at, 256 * 1024) : Task.FromResult(0L);
            await Task.WhenAll(v, a).ConfigureAwait(false);
            Paths.LogVerbose($"quick {s.VideoId}: resume point {at:0}s cached ({v.Result / 1024} KB video, {a.Result / 1024} KB audio) in {rsw.ElapsedMilliseconds} ms{(clicked ? " after the click" : "")}");
        }
        catch { }
    }

    /// <summary>Background hint (a card in view, or an urgent hovered/mouse-down card on its own express lane).</summary>
    public static void Prefetch(string videoId, bool urgent = false)
    {
        if (videoId.Length != 11) return;
        WarmApi(videoId);
        if (!urgent && FluxTube.Player.NetProfile.Slow) return;
        if (!AppSettings.Current.QuickStart || IsBlocked)
        {
            Resolver.Instance.Prefetch(videoId, urgent: urgent);
            return;
        }
        if (TryGet(videoId) != null) return;
        if (urgent)
        {
            // Express lane for settled hover / LBUTTONDOWN card: keeps only the LATEST hovered target queued so mouse sweeps never backlog UrgentGate!
            _latestUrgentId = videoId;
            if (_inflight.TryGetValue(videoId, out var activeInf) && activeInf.Started != 0) return;
            if (!UrgentRunning.TryAdd(videoId, 0)) return;
            var inf = new InFlight();
            _inflight[videoId] = inf;
            TrimCache(_cache, 240);
            _cache[videoId] = Task.Run(async () =>
            {
                await UrgentGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (inf.Stolen != 0)
                    {
                        inf.CutThrough.TrySetResult(null);
                        return null; // the entry in _cache can still be this very task: awaiting it never returned and leaked a gate slot
                    }
                    // Drop superseded mouse-sweep hovers or defer while a foreground clicked video is opening Frame #1
                    if (_latestUrgentId != videoId || Environment.TickCount64 < Interlocked.Read(ref _fgPriorityUntilTick))
                    {
                        _cache.TryRemove(videoId, out _);
                        inf.CutThrough.TrySetResult(null);
                        return null;
                    }
                    Interlocked.Exchange(ref inf.Started, 1);
                    Waiting.TryRemove(videoId, out _);
                    var s = await ResolveAsync(videoId, 0, 0, fastClick: false, cutThroughTcs: inf.CutThrough).ConfigureAwait(false);
                    inf.CutThrough.TrySetResult(s);
                    if (s == null) { if (!Preempted.TryRemove(videoId, out _)) Resolver.Instance.Prefetch(videoId, urgent: true); }
                    else await PrefillResumePointAsync(s).ConfigureAwait(false);
                    return s;
                }
                finally
                {
                    _inflight.TryRemove(new KeyValuePair<string, InFlight>(videoId, inf));
                    UrgentRunning.TryRemove(videoId, out _);
                    UrgentGate.Release();
                }
            });
            return;
        }
        if (Waiting.Count >= 4) return;
        if (_cache.TryGetValue(videoId, out var t) && Good(t)) return;
        TrimCache(_cache, 240);
        if (!Waiting.TryAdd(videoId, 0)) return;
        var bgInf = new InFlight();
        _inflight[videoId] = bgInf;
        _cache[videoId] = Task.Run(async () =>
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Yield bandwidth while a foreground clicked video is opening its first frame!
                int yields = 0;
                while (Environment.TickCount64 < Interlocked.Read(ref _fgPriorityUntilTick) && yields++ < 18)
                    await Task.Delay(100).ConfigureAwait(false);
                if (bgInf.Stolen != 0 || !Waiting.TryRemove(videoId, out _))
                {
                    bgInf.CutThrough.TrySetResult(null);
                    return null; // see above
                }
                Interlocked.Exchange(ref bgInf.Started, 1);
                var s = await ResolveAsync(videoId, 0, 0, fastClick: false, cutThroughTcs: bgInf.CutThrough).ConfigureAwait(false);
                bgInf.CutThrough.TrySetResult(s);
                if (s == null) { if (!Preempted.TryRemove(videoId, out _)) Resolver.Instance.Prefetch(videoId, urgent: false); }
                else await PrefillResumePointAsync(s).ConfigureAwait(false);
                return s;
            }
            finally
            {
                _inflight.TryRemove(new KeyValuePair<string, InFlight>(videoId, bgInf));
                Gate.Release();
            }
        });
    }

    public static void Invalidate()
    {
        _cache.Clear();
        _apiCache.Clear();
        _diskLinks.Clear();
        Interlocked.Exchange(ref _visionBlockedUntil, 0);
        Interlocked.Exchange(ref _questBlockedUntil, 0);
        Interlocked.Exchange(ref _tvBlockedUntil, 0);
        Interlocked.Exchange(ref _netBackoffUntil, 0);
        try { if (File.Exists(QuickLinkCachePath)) File.Delete(QuickLinkCachePath); } catch { }
    } // quality or account changed

    // ---- subtitles, dubbed audio & real available video qualities: listed in the player answer we already have ----
    public sealed record CaptionTrack(string Lang, string Name, bool Auto, string Url);
    public sealed record AudioTrack(string Id, string Lang, string Name, bool IsDefault, string Url, double? LoudnessDb = null, bool IsAutoDub = false);
    public sealed record VideoQualityOption(int Height, int Fps, bool Hdr)
    {
        public string Key => Height.ToString();
        public string ShortLabel => Height switch
        {
            >= 4320 => Fps >= 48 ? $"8K{Fps}" : "8K",
            >= 2160 => Fps >= 48 ? $"4K{Fps}" : "4K",
            >= 1440 => Fps >= 48 ? $"2K{Fps}" : "2K",
            _ => Fps >= 48 ? $"{Height}p{Fps}" : $"{Height}p",
        };
        public string MenuLabel => Height switch
        {
            >= 4320 => $"8K ({Height}p{(Fps >= 48 ? Fps.ToString() : "")}{(Hdr ? " HDR" : "")})",
            >= 2160 => $"4K ({Height}p{(Fps >= 48 ? Fps.ToString() : "")}{(Hdr ? " HDR" : "")})",
            >= 1440 => $"2K ({Height}p{(Fps >= 48 ? Fps.ToString() : "")}{(Hdr ? " HDR" : "")})",
            _ => $"{Height}p{(Fps >= 48 ? Fps.ToString() : "")}{(Hdr ? " HDR" : "")}",
        };
    }
    public sealed class Extras
    {
        public List<CaptionTrack> Captions { get; } = [];
        public List<AudioTrack> Audio { get; } = [];
        public string UA = "";
        public bool WebChecked;
    }

    private static readonly ConcurrentDictionary<string, Extras> _extras = new();
    private static readonly ConcurrentDictionary<string, double> _loudness = new();
    private static readonly ConcurrentDictionary<string, List<VideoQualityOption>> _qualities = new();
    private static readonly ConcurrentDictionary<string, Task<IReadOnlyList<VideoQualityOption>?>> _qualityTasks = new();
    public static event Action<string>? QualitiesUpdated;

    public static Extras? ExtrasOf(string videoId) => _extras.TryGetValue(videoId, out var e) ? e : null;
    public static double? LoudnessOf(string videoId) => _loudness.TryGetValue(videoId, out var ldb) ? ldb : null;

    internal static double? ExtractLoudnessDb(JsonNode? fmt, JsonNode? playerRoot)
    {
        static double? ReadDouble(JsonNode? node)
        {
            if (node is not JsonValue jv) return null;
            if (jv.TryGetValue<double>(out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return d;
            if (jv.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pd) && !double.IsNaN(pd) && !double.IsInfinity(pd)) return pd;
            return null;
        }
        if (ReadDouble(fmt?["loudnessDb"]) is { } fdb) return fdb;
        if (ReadDouble(playerRoot.P("playerConfig", "audioConfig", "loudnessDb")) is { } adb) return adb;
        // VISIONOS playerConfig.audioConfig carries perceptualLoudnessDb (LKFS) + loudnessTargetLkfs (-14): loudnessDb = target - perceptual (-14 - (-7.34) = +6.66 dB)
        if (ReadDouble(playerRoot.P("playerConfig", "audioConfig", "perceptualLoudnessDb")) is { } pldb)
        {
            double target = ReadDouble(playerRoot.P("playerConfig", "audioConfig", "loudnessTargetLkfs")) ?? -14.0;
            return -(target - pldb);
        }
        return null;
    }

    private static void RememberLoudness(string id, JsonNode n, JsonNode? chosenAudio = null)
    {
        var ldb = ExtractLoudnessDb(chosenAudio, n);
        if (ldb == null && n.P("streamingData", "adaptiveFormats") is JsonArray af)
        {
            var firstClean = af.FirstOrDefault(f => IsAudio(f) && !IsDrcFormat(f) && !IsAutoDubbedFormat(f))
                ?? af.FirstOrDefault(IsAudio);
            ldb = ExtractLoudnessDb(firstClean, n);
        }
        if (ldb is { } val)
        {
            TrimCache(_loudness, 512);
            _loudness[id] = val;
            Db.CacheSetLoudness(id, val);
        }
    }

    /// <summary>Ensures YouTube content loudness (loudnessDb) is known for legacy disk-cached videos (~150 ms once, then persisted in SQLite forever).</summary>
    public static async Task<double?> EnsureLoudnessAsync(string videoId)
    {
        if (LoudnessOf(videoId) is { } mem) return mem;
        if (videoId.Length != 11 || IsBlocked) return null;
        await EnsureSpecAsync(videoId).ConfigureAwait(false);
        return LoudnessOf(videoId);
    }

    public static IReadOnlyList<VideoQualityOption>? QualitiesOf(string videoId)
        => _qualities.TryGetValue(videoId, out var list) && list.Count > 0 ? list : null;

    /// <summary>Canonical YouTube resolution tier (handles 16:9, vertical 9:16, and 21:9 ultrawide streams accurately).</summary>
    public static int NormalizeTierHeight(int w, int h, string? qualityLabel)
    {
        if (!string.IsNullOrEmpty(qualityLabel))
        {
            int digits = 0;
            while (digits < qualityLabel.Length && char.IsDigit(qualityLabel[digits])) digits++;
            if (digits >= 3 && digits <= 4 && digits < qualityLabel.Length && (qualityLabel[digits] == 'p' || qualityLabel[digits] == 'P')
                && int.TryParse(qualityLabel.AsSpan(0, digits), out var parsed) && parsed >= 100 && parsed <= 8640)
                return parsed;
        }
        int shortSide = (w > 0 && h > 0) ? Math.Min(w, h) : Math.Max(w, h);
        int longSide = Math.Max(w, h);
        if (shortSide <= 0) return 0;
        if (shortSide >= 4000 || longSide >= 7000) return 4320;
        if (shortSide >= 2000 || longSide >= 3600) return 2160;
        if (shortSide >= 1350 || longSide >= 2400) return 1440;
        if (shortSide >= 1000 || longSide >= 1800) return 1080;
        if (shortSide >= 680 || longSide >= 1200) return 720;
        if (shortSide >= 450 || longSide >= 800) return 480;
        if (shortSide >= 330 || longSide >= 600) return 360;
        if (shortSide >= 220 || longSide >= 400) return 240;
        if (shortSide >= 100) return 144;
        return shortSide;
    }

    public static void SetQualities(string videoId, IEnumerable<VideoQualityOption> raw)
    {
        var grouped = raw
            .Where(q => q.Height >= 100)
            .GroupBy(q => q.Height)
            .Select(g =>
            {
                int maxFps = g.Max(x => x.Fps);
                if (maxFps is >= 58 and <= 62) maxFps = 60;
                else if (maxFps is >= 48 and <= 52) maxFps = 50;
                bool hdrOnly = g.All(x => x.Hdr);
                return new VideoQualityOption(g.Key, maxFps, hdrOnly);
            })
            .OrderByDescending(q => q.Height)
            .ToList();
        if (grouped.Count == 0) return;
        // Keep the richest known ladder for this video so partial/fallback responses never shrink an already-known full list
        if (_qualities.TryGetValue(videoId, out var prev) && prev.Count > grouped.Count && prev[0].Height >= grouped[0].Height)
            return;
        TrimCache(_qualities, 240);
        _qualities[videoId] = grouped;
        QualitiesUpdated?.Invoke(videoId);
    }

    private static void RememberQualities(string id, JsonNode n)
    {
        var found = new List<VideoQualityOption>();
        void Scan(JsonArray? arr)
        {
            if (arr == null) return;
            foreach (var f in arr)
            {
                if (f == null || IsAudio(f)) continue;
                var mime = f.S("mimeType") ?? "";
                if (!mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) continue;
                int w = (int)Num(f, "width");
                int h = (int)Num(f, "height");
                var qLabel = f.S("qualityLabel");
                int tier = NormalizeTierHeight(w, h, qLabel);
                if (tier < 100) continue;
                int fps = (int)Num(f, "fps");
                bool hdr = (qLabel?.Contains("HDR", StringComparison.OrdinalIgnoreCase) == true)
                    || (f.S("colorInfo", "transferCharacteristics")?.Contains("SMPTEST2084", StringComparison.OrdinalIgnoreCase) == true);
                found.Add(new VideoQualityOption(tier, fps, hdr));
            }
        }
        Scan(n.P("streamingData", "adaptiveFormats") as JsonArray);
        Scan(n.P("streamingData", "formats") as JsonArray);
        if (found.Count > 0) SetQualities(id, found);
    }

    /// <summary>Ensures the real available quality ladder for a video is loaded (used when playback started from disk cache).</summary>
    public static Task<IReadOnlyList<VideoQualityOption>?> EnsureQualitiesAsync(string videoId)
    {
        if (QualitiesOf(videoId) is { } ready) return Task.FromResult<IReadOnlyList<VideoQualityOption>?>(ready);
        if (videoId.Length != 11 || IsBlocked) return Task.FromResult<IReadOnlyList<VideoQualityOption>?>(null);
        return _qualityTasks.GetOrAdd(videoId, id => Task.Run(async () =>
        {
            try
            {
                var visitor = await VisitorAsync();
                if (visitor != null)
                {
                    foreach (var client in new[] { Vision, Quest })
                    {
                        if (client == Vision && IsVisionBlocked) continue;
                        if (client == Quest && IsQuestBlocked) continue;
                        JsonNode? n;
                        try { n = await PlayerAsync(client, id, visitor); } catch { continue; }
                        if (n == null || n.S("playabilityStatus", "status") != "OK") continue;
                        Remember(client, id, n);
                        RememberQualities(id, n);
                        if (QualitiesOf(id) is { } got) return got;
                    }
                }
            }
            catch (Exception e) { Paths.Log($"qualities {id}: {e.Message}"); }
            finally { _qualityTasks.TryRemove(id, out _); }
            return QualitiesOf(id);
        }));
    }

    /// <summary>True Hi-Fi audio priority: 256k Opus (774) &gt; 256k AAC (141) &gt; 160k Opus 48kHz (251) &gt; 128k AAC (140) &gt; fallback.</summary>
    private static int AudioRank(JsonNode? f) => (int)Num(f, "itag") switch
    {
        774 => 6, // Opus 256 kbps Hi-Fi
        141 => 5, // AAC 256 kbps Hi-Fi
        251 => 4, // Opus ~160 kbps 48 kHz
        140 => 3, // AAC 128 kbps 44.1 kHz
        250 => 2, // Opus ~70 kbps
        249 => 1, // Opus ~50 kbps
        _ => 0,
    };

    /// <summary>
    /// Detects YouTube server-side Dynamic Range Compressed ("Stable Volume" DRC) streams across ALL InnerTube clients:
    /// WEB sets `isDrc: true`, whereas VISIONOS / ANDROID_VR omit `isDrc` and hide `drc=1` inside `url`'s `xtags` query parameter!
    /// Without this check, DRC streams often report a slightly higher VBR bitrate than the clean master and win `OrderByDescending(bitrate)`.
    /// </summary>
    internal static bool IsDrcFormat(JsonNode? f)
    {
        if (f == null) return false;
        if (f["isDrc"] is JsonValue dv && (!dv.TryGetValue<bool>(out var b) || b))
            return true;
        var tid = f.S("audioTrack", "id");
        if (!string.IsNullOrEmpty(tid) && tid.Contains("drc", StringComparison.OrdinalIgnoreCase))
            return true;
        var url = f.S("url");
        if (!string.IsNullOrEmpty(url) &&
            (url.Contains("drc%3D1", StringComparison.OrdinalIgnoreCase)
             || url.Contains("drc=1", StringComparison.OrdinalIgnoreCase)
             || url.Contains("%3Adrc", StringComparison.OrdinalIgnoreCase)
             || url.Contains(":drc", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    /// <summary>
    /// Detects YouTube synthetic AI auto-dubbed tracks (`isAutoDubbed: true` / `xtags=acont=dubbed-auto`), which duck the stereo mix
    /// into a muffled low-bitrate stem. Never auto-select AI dubs via `AudioLanguage` (keep original or real studio human dubs!).
    /// </summary>
    internal static bool IsAutoDubbedFormat(JsonNode? f)
    {
        if (f == null) return false;
        if (f.P("audioTrack", "isAutoDubbed") is JsonValue av && av.TryGetValue<bool>(out var autoDub) && autoDub)
            return true;
        var url = f.S("url");
        return !string.IsNullOrEmpty(url) && url.Contains("dubbed-auto", StringComparison.OrdinalIgnoreCase);
    }

    private static void Remember(Client c, string id, JsonNode n)
    {
        if (!c.WholeStream) return; // the other client's links stop after the beginning and it lists no dubs
        var x = new Extras { UA = c.UA };
        if (n.P("captions", "playerCaptionsTracklistRenderer", "captionTracks") is JsonArray caps)
            foreach (var t in caps)
                if (t.S("baseUrl") is { } url)
                    x.Captions.Add(new CaptionTrack(t.S("languageCode") ?? "", t.P("name").Text() ?? t.S("languageCode") ?? "?", t.S("kind") == "asr", url));
        if (n.P("streamingData", "adaptiveFormats") is JsonArray formats)
        {
            // one entry per language: highest-bitrate non-DRC Opus/AAC (774/141/251/140)
            foreach (var g in formats.Where(f => IsAudio(f) && f?["audioTrack"] != null && f.S("url") != null && !IsDrcFormat(f)).GroupBy(f => f.S("audioTrack", "id") ?? ""))
            {
                var best = g.OrderByDescending(AudioRank).ThenByDescending(f => Num(f, "bitrate")).First();
                var isDef = best.P("audioTrack", "audioIsDefault") is JsonValue dv && dv.TryGetValue<bool>(out var d) && d;
                bool isAuto = IsAutoDubbedFormat(best);
                var dispName = best.S("audioTrack", "displayName") ?? g.Key;
                if (isAuto && !dispName.Contains("AI", StringComparison.OrdinalIgnoreCase) && !dispName.Contains("авто", StringComparison.OrdinalIgnoreCase))
                    dispName += " [AI]";
                x.Audio.Add(new AudioTrack(g.Key, g.Key.Split('.')[0], dispName, isDef, best.S("url")!, ExtractLoudnessDb(best, n), isAuto));
            }
            x.Audio.Sort((a, b) => a.IsDefault != b.IsDefault ? (a.IsDefault ? -1 : 1) : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));
        }
        if (_extras.Count > 200) _extras.Clear();
        _extras[id] = x;
    }

    /// <summary>A dubbed audio track as a local address the player can add (not kept on disk: it shares its format number with the original).</summary>
    public static string AudioUrl(string videoId, Extras x, AudioTrack t)
        => StreamProxy.Instance.Register(t.Url, 0, new Dictionary<string, string> { ["User-Agent"] = x.UA }, 128 * 1024, null,
            relink: () => FreshDubUrlAsync(videoId, t.Id));

    /// <summary>A new link for one dubbed track: its old one expired or was refused mid-video.</summary>
    private static async Task<(string Url, string? UA)?> FreshDubUrlAsync(string videoId, string trackId)
    {
        // the old lists are put back unless the new answer really has the track: a failed refetch used to leave the
        // dub menu empty and the seek bar without previews for the rest of the session
        _extras.TryRemove(videoId, out var oldExtras);
        _specs.TryRemove(videoId, out var oldSpec);
        var suffix = ":" + videoId;
        foreach (var k in _apiCache.Keys)
            if (k.EndsWith(suffix, StringComparison.Ordinal)) _apiCache.TryRemove(k, out _);
        try { await EnsureExtrasAsync(videoId).ConfigureAwait(false); } catch { }
        var nx = ExtrasOf(videoId);
        var url = nx?.Audio.FirstOrDefault(a => a.Id == trackId)?.Url;
        if (url == null && oldExtras != null) _extras[videoId] = oldExtras;
        if (!_specs.ContainsKey(videoId) && !string.IsNullOrEmpty(oldSpec)) _specs[videoId] = oldSpec;
        return url == null ? null : (url, nx!.UA);
    }

    /// <summary>
    /// Downloads one subtitle track (optionally machine-translated by YouTube) and writes it as an .srt file.
    /// YouTube's own formats carry rolling duplicates for automatic captions; plain timed lines are what a player wants.
    /// </summary>
    /// <summary>Ensures subtitle &amp; dubbed-audio tracks are loaded for videoId (queries VISIONOS first, then falls back to WEB player captions).</summary>
    public static async Task EnsureExtrasAsync(string videoId)
    {
        if (_extras.TryGetValue(videoId, out var existing) && (existing.Captions.Count > 0 || existing.WebChecked)) return;
        await EnsureSpecAsync(videoId);
        if (_extras.TryGetValue(videoId, out existing) && (existing.Captions.Count > 0 || existing.WebChecked)) return;

        // 1. Try authenticated TVHTML5 first: its timedtext URLs work directly without WEB PO-tokens!
        if (CookieStore.IsLoggedIn)
        {
            try
            {
                var visitor = await VisitorAsync();
                if (visitor != null)
                {
                    var tvNode = await PlayerAsync(Tv, videoId, visitor, withCookies: true);
                    if (tvNode != null && tvNode.P("captions", "playerCaptionsTracklistRenderer", "captionTracks") is JsonArray tvCaps && tvCaps.Count > 0)
                    {
                        var x = _extras.TryGetValue(videoId, out var prev) ? prev : new Extras { UA = Tv.UA };
                        x.UA = Tv.UA;
                        foreach (var t in tvCaps)
                        {
                            if (t.S("baseUrl") is { } url)
                            {
                                var lang = t.S("languageCode") ?? "";
                                bool isAuto = t.S("kind") == "asr";
                                if (!x.Captions.Any(c => c.Lang == lang && c.Auto == isAuto))
                                    x.Captions.Add(new CaptionTrack(lang, t.P("name").Text() ?? lang, isAuto, url));
                            }
                        }
                        if (x.Captions.Count > 0)
                        {
                            x.WebChecked = true;
                            _extras[videoId] = x;
                            return;
                        }
                    }
                }
            }
            catch (Exception e) { Paths.Log($"captions tv fallback {videoId}: {e.Message}"); }
        }

        // 2. Fallback to WEB player captions
        try
        {
            var webNode = await InnerTube.Instance.FetchWebPlayerAsync(videoId);
            var x = _extras.TryGetValue(videoId, out var prev) ? prev : new Extras { UA = InnerTube.UserAgent };
            x.WebChecked = true;
            if (webNode != null && webNode.P("captions", "playerCaptionsTracklistRenderer", "captionTracks") is JsonArray caps)
            {
                foreach (var t in caps)
                {
                    if (t.S("baseUrl") is { } url)
                    {
                        var lang = t.S("languageCode") ?? "";
                        bool isAuto = t.S("kind") == "asr";
                        if (!x.Captions.Any(c => c.Lang == lang && c.Auto == isAuto))
                            x.Captions.Add(new CaptionTrack(lang, t.P("name").Text() ?? lang, isAuto, url));
                    }
                }
            }
            _extras[videoId] = x;
        }
        catch (Exception e) { Paths.Log($"captions web fallback {videoId}: {e.Message}"); }
    }

    public static async Task<string?> CaptionFileAsync(string videoId, Extras x, CaptionTrack t, string? translateTo)
    {
        var dir = Path.Combine(Paths.Data, "subs");
        var file = Path.Combine(dir, $"{videoId}.{t.Lang}{(t.Auto ? ".auto" : "")}{(translateTo != null ? "." + translateTo : "")}.srt");
        if (File.Exists(file) && new FileInfo(file).Length > 0) return file;

        static string WithFmt(string rawUrl, string fmt, string? tlang = null)
        {
            int qIdx = rawUrl.IndexOf('?');
            string basePart = qIdx >= 0 ? rawUrl[..qIdx] : rawUrl;
            var kept = new List<string>(16);
            if (qIdx >= 0 && qIdx + 1 < rawUrl.Length)
            {
                foreach (var kv in rawUrl[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (kv.StartsWith("fmt=", StringComparison.OrdinalIgnoreCase) ||
                        kv.StartsWith("tlang=", StringComparison.OrdinalIgnoreCase))
                        continue;
                    kept.Add(kv);
                }
            }
            kept.Add("fmt=" + Uri.EscapeDataString(fmt));
            if (!string.IsNullOrEmpty(tlang))
                kept.Add("tlang=" + Uri.EscapeDataString(tlang));
            return basePart + "?" + string.Join('&', kept);
        }

        async Task<string?> Get(string url)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("User-Agent", attempt == 0 ? x.UA : InnerTube.UserAgent);
                    req.Headers.TryAddWithoutValidation("Accept-Language", "ru,en;q=0.9");
                    req.Headers.TryAddWithoutValidation("Referer", $"https://www.youtube.com/watch?v={videoId}");
                    req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
                    var cookie = CookieStore.HeaderFor("www.youtube.com");
                    if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
                    using var resp = await Http.SendAsync(req);
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync();
                        if (!string.IsNullOrWhiteSpace(body)) return body;
                    }
                    else if ((int)resp.StatusCode != 429)
                        Paths.Log($"captions {videoId}: http {(int)resp.StatusCode}");
                }
                catch { }
                if (attempt == 0) await Task.Delay(180);
            }
            return null;
        }

        List<(double Start, double End, string Text)>? cues = null;

        // 1. Try YouTube native json3 / srv1 translated track first
        if (translateTo != null && await Get(WithFmt(t.Url, "json3", translateTo)) is { } trJson)
        {
            cues = ParseJson3Cues(trJson);
            if (t.Auto && cues.Count > 0) cues = MergeShortAutoCues(cues);
        }
        if ((cues == null || cues.Count == 0) && translateTo != null && await Get(WithFmt(t.Url, "srv1", translateTo)) is { } done)
        {
            cues = ParseCues(done);
            if (t.Auto && cues.Count > 0) cues = MergeShortAutoCues(cues);
        }

        // 2. Fetch source track via json3 -> srv1 -> srv3, then machine-translate with [#k] anchor alignment if requested
        if (cues == null || cues.Count == 0)
        {
            if (await Get(WithFmt(t.Url, "json3")) is { } j3)
                cues = ParseJson3Cues(j3);
            if (cues == null || cues.Count == 0)
            {
                var xml = await Get(WithFmt(t.Url, "srv1")) ?? await Get(WithFmt(t.Url, "srv3")) ?? await Get(t.Url);
                if (xml != null) cues = ParseCues(xml);
            }
            // 3. Bulletproof yt-dlp subtitle fallback (handles YouTube PO-token gated timedtext URLs 100%!)
            if (cues == null || cues.Count == 0)
            {
                cues = await FetchCuesViaYtDlpAsync(videoId, t.Lang, t.Auto, dir).ConfigureAwait(false);
            }
            if (cues == null || cues.Count == 0)
            {
                Paths.Log($"captions {videoId}: empty track ({t.Lang})");
                return null;
            }
            if (t.Auto) cues = MergeShortAutoCues(cues);
            if (translateTo != null && !await TranslateAsync(cues, translateTo))
            {
                Paths.Log($"captions {videoId}: translation failed");
                return null;
            }
        }
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(file, WriteSrt(cues), Encoding.UTF8);
        try { foreach (var old in new DirectoryInfo(dir).GetFiles("*.srt").OrderByDescending(f => f.LastWriteTimeUtc).Skip(80)) old.Delete(); } catch { }
        return file;
    }

    private static async Task<List<(double Start, double End, string Text)>?> FetchCuesViaYtDlpAsync(string videoId, string lang, bool auto, string dir)
    {
        try
        {
            if (!File.Exists(Paths.YtDlp)) return null;
            Directory.CreateDirectory(dir);
            string stem = Path.Combine(dir, $"_tmp_{videoId}_{Environment.TickCount64}");
            var psi = new System.Diagnostics.ProcessStartInfo(Paths.YtDlp)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--skip-download");
            psi.ArgumentList.Add(auto ? "--write-auto-subs" : "--write-subs");
            psi.ArgumentList.Add("--write-auto-subs");
            psi.ArgumentList.Add("--sub-langs");
            psi.ArgumentList.Add($"{lang},en");
            psi.ArgumentList.Add("--sub-format");
            psi.ArgumentList.Add("json3/srv1/vtt/best");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(stem + ".%(ext)s");
            foreach (var a in YtDlp.CommonArgs(forPlayer: false).Where(a => a != "--impersonate" && a != "chrome"))
                psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("https://www.youtube.com/watch?v=" + videoId);

            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch { try { p.Kill(true); } catch { } return null; }

            var prefix = Path.GetFileName(stem);
            var files = Directory.GetFiles(dir, prefix + ".*");
            List<(double Start, double End, string Text)>? parsed = null;
            try
            {
                var preferred = files.OrderByDescending(f => f.Contains($".{lang}.", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => f.EndsWith(".json3", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                if (preferred != null && new FileInfo(preferred).Length > 0)
                {
                    var text = await File.ReadAllTextAsync(preferred, Encoding.UTF8).ConfigureAwait(false);
                    if (preferred.EndsWith(".json3", StringComparison.OrdinalIgnoreCase))
                        parsed = ParseJson3Cues(text);
                    else if (preferred.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
                        parsed = ParseVttCues(text);
                    else
                        parsed = ParseCues(text);
                    Paths.Log($"captions {videoId}: yt-dlp fallback ok ({parsed?.Count ?? 0} cues from {Path.GetFileName(preferred)})");
                }
            }
            finally
            {
                foreach (var f in files) { try { File.Delete(f); } catch { } }
            }
            return parsed;
        }
        catch (Exception ex)
        {
            Paths.Log($"captions {videoId}: yt-dlp fallback error: {ex.Message}");
            return null;
        }
    }

    private static List<(double Start, double End, string Text)> ParseVttCues(string vtt)
    {
        var cues = new List<(double Start, double End, string Text)>();
        static double ParseTs(string raw)
        {
            var p = raw.Trim().Replace(',', '.').Split(':');
            if (p.Length == 3 && double.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var h)
                && double.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m)
                && double.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s))
                return h * 3600 + m * 60 + s;
            if (p.Length == 2 && double.TryParse(p[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m2)
                && double.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s2))
                return m2 * 60 + s2;
            return -1;
        }
        var lines = vtt.Replace("\r", "").Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i++];
            int arrow = line.IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 0) continue;
            double st = ParseTs(line[..arrow]);
            var rest = line[(arrow + 3)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            double en = rest.Length > 0 ? ParseTs(rest[0]) : -1;
            if (st < 0 || en <= st) continue;
            var sb = new StringBuilder();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                var clean = System.Text.RegularExpressions.Regex.Replace(lines[i++], "<[^>]+>", "").Trim();
                if (clean.Length > 0)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(WebUtility.HtmlDecode(clean));
                }
            }
            if (sb.Length > 0) cues.Add((st, en, sb.ToString()));
        }
        return cues;
    }

    internal static List<(double Start, double End, string Text)> ParseJson3Cues(string json)
    {
        var cues = new List<(double Start, double End, string Text)>();
        try
        {
            var root = JsonNode.Parse(json);
            if (root?["events"] is not JsonArray events) return cues;
            var sb = new StringBuilder();
            string prevLine = "";
            foreach (var ev in events)
            {
                if (ev?["segs"] is not JsonArray segs) continue;
                double tMs = Num(ev, "tStartMs");
                double dMs = Num(ev, "dDurationMs");
                if (tMs < 0) continue;
                sb.Clear();
                double maxOffsetMs = 0;
                foreach (var s in segs)
                {
                    var u = s.S("utf8");
                    if (!string.IsNullOrEmpty(u))
                    {
                        sb.Append(u);
                        double off = Num(s, "tOffsetMs");
                        if (off > maxOffsetMs) maxOffsetMs = off;
                    }
                }
                var text = sb.ToString().Replace("\r", "").Trim();
                if (text.Length == 0 || text == "\n") continue;

                // Strip rolling 2-line YouTube ASR prefix when the first line merely repeats the previous cue verbatim
                if (prevLine.Length > 0 && text.StartsWith(prevLine, StringComparison.Ordinal))
                {
                    var rest = text[prevLine.Length..].Trim();
                    if (rest.Length == 0) continue;
                    text = rest;
                }
                int lastNl = text.LastIndexOf('\n');
                prevLine = lastNl >= 0 ? text[(lastNl + 1)..].Trim() : text;

                double start = tMs / 1000.0;
                double dur;
                if (maxOffsetMs > 0)
                {
                    double speechDur = (maxOffsetMs + 750.0) / 1000.0;
                    dur = dMs > 0 ? Math.Min(dMs / 1000.0, Math.Max(0.8, speechDur)) : Math.Max(0.8, speechDur);
                }
                else
                {
                    dur = dMs > 0 ? Math.Min(dMs / 1000.0, 6.5) : 3.0;
                }
                cues.Add((start, start + dur, text));
            }
        }
        catch { }
        return cues;
    }

    /// <summary>Merges word-by-word ASR fragments into natural readable phrases without over-merging already-phrased cues.</summary>
    private static List<(double Start, double End, string Text)> MergeShortAutoCues(List<(double Start, double End, string Text)> cues)
    {
        var res = new List<(double, double, string)>(cues.Count);
        int i = 0;
        while (i < cues.Count)
        {
            var (start, end, text) = cues[i++];
            text = text.Replace('\n', ' ').Trim();
            while (i < cues.Count && text.Length < 42 && text.Length + cues[i].Text.Length < 84
                   && cues[i].Start - start < 5.0 && cues[i].Start - end < 0.9)
            {
                var nextTxt = cues[i].Text.Replace('\n', ' ').Trim();
                if (nextTxt.Length > 0 && !string.Equals(text, nextTxt, StringComparison.OrdinalIgnoreCase))
                    text += " " + nextTxt;
                end = Math.Max(end, cues[i].End);
                i++;
            }
            if (text.Length > 0)
                res.Add((start, end, text));
        }
        return res;
    }

    /// <summary>
    /// Translates cues via Google Translate's gtx endpoint using explicit `[#k]` index anchors so sentence-splitting
    /// punctuation never shifts subtitle alignment across cues.
    /// </summary>
    private static async Task<bool> TranslateAsync(List<(double Start, double End, string Text)> cues, string to)
    {
        int at = 0;
        while (at < cues.Count)
        {
            int n = 0, chars = 0;
            while (at + n < cues.Count && (n == 0 || chars + cues[at + n].Text.Length + 8 < 1750))
            {
                chars += cues[at + n].Text.Length + 8;
                n++;
            }
            var sbReq = new StringBuilder(chars + 32);
            for (int k = 0; k < n; k++)
            {
                if (k > 0) sbReq.Append('\n');
                sbReq.Append("[#").Append(k).Append("] ").Append(cues[at + k].Text.Replace('\n', ' '));
            }
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://translate.googleapis.com/translate_a/single")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client"] = "gtx", ["sl"] = "auto", ["tl"] = to, ["dt"] = "t", ["q"] = sbReq.ToString(),
                }),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", InnerTube.UserAgent);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return false;
            var d = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
            if (d?[0] is not JsonArray segs) return false;
            var sbOut = new StringBuilder();
            foreach (var s in segs)
                if (s?[0] is JsonValue v && v.TryGetValue<string>(out var piece))
                    sbOut.Append(piece);

            var full = sbOut.ToString();
            var matches = System.Text.RegularExpressions.Regex.Matches(full, @"\[\s*#\s*(\d+)\s*\]");
            if (matches.Count > 0)
            {
                for (int m = 0; m < matches.Count; m++)
                {
                    if (!int.TryParse(matches[m].Groups[1].Value, out int idx) || idx < 0 || idx >= n) continue;
                    int valStart = matches[m].Index + matches[m].Length;
                    int valEnd = m + 1 < matches.Count ? matches[m + 1].Index : full.Length;
                    var translated = full[valStart..valEnd].Trim();
                    if (translated.Length > 0)
                        cues[at + idx] = (cues[at + idx].Start, cues[at + idx].End, translated);
                }
            }
            else
            {
                var lines = full.Split('\n');
                for (int k = 0; k < n && k < lines.Length; k++)
                    if (lines[k].Trim().Length > 0)
                        cues[at + k] = (cues[at + k].Start, cues[at + k].End, lines[k].Trim());
            }
            at += n;
        }
        return true;
    }

    /// <summary>Both shapes YouTube answers with: &lt;text start dur&gt; in seconds, or &lt;p t d&gt; in milliseconds.</summary>
    private static List<(double Start, double End, string Text)> ParseCues(string xml)
    {
        var cues = new List<(double Start, double End, string Text)>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(xml,
                     @"<(text|p)\b([^>]*)>(.*?)</\1>", System.Text.RegularExpressions.RegexOptions.Singleline))
        {
            var attrs = m.Groups[2].Value;
            double A(string name)
            {
                var a = System.Text.RegularExpressions.Regex.Match(attrs, "\\b" + name + "=\"([0-9.]+)\"");
                return a.Success && double.TryParse(a.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : -1;
            }
            double start, dur;
            if (m.Groups[1].Value == "text") { start = A("start"); dur = A("dur"); }
            else { start = A("t") / 1000; dur = A("d") / 1000; }
            if (start < 0) continue;
            var text = System.Text.RegularExpressions.Regex.Replace(m.Groups[3].Value, "<[^>]+>", "");
            text = WebUtility.HtmlDecode(WebUtility.HtmlDecode(text)).Replace("\r", "").Trim();
            if (text.Length == 0) continue;
            cues.Add((start, start + (dur > 0 ? dur : 3), text));
        }
        return cues;
    }

    internal static string WriteSrt(List<(double Start, double End, string Text)> cues)
    {
        var sb = new StringBuilder(cues.Count * 64);
        static string T(double s) { var t = TimeSpan.FromSeconds(Math.Max(0, s)); return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}"; }
        double prevEnd = 0;
        int written = 0;
        for (int i = 0; i < cues.Count; i++)
        {
            double start = Math.Max(cues[i].Start, prevEnd);
            double maxEnd = i + 1 < cues.Count ? Math.Max(start + 0.18, cues[i + 1].Start - 0.02) : cues[i].End;
            double end = Math.Max(start + 0.18, Math.Min(cues[i].End, maxEnd));
            prevEnd = end;
            sb.Append(++written).Append('\n').Append(T(start)).Append(" --> ").Append(T(end)).Append('\n').Append(cues[i].Text).Append("\n\n");
        }
        return sb.ToString();
    }

    public static void Forget(string videoId)
    {
        _cache.TryRemove(videoId, out _);
        _diskLinks.TryRemove(videoId, out _);
        _specs.TryRemove(videoId, out _);
        _extras.TryRemove(videoId, out _);
        // The cached player answers hold the same googlevideo links (40 min): a link refresh after a 403 or a stall
        // got the dead link back from here, and fell through to yt-dlp every time.
        var suffix = ":" + videoId;
        foreach (var k in _apiCache.Keys)
            if (k.EndsWith(suffix, StringComparison.Ordinal)) _apiCache.TryRemove(k, out _);
    }

    // the player response also carries the seek-bar frame previews ("storyboards")
    private static readonly ConcurrentDictionary<string, string> _specs = new();

    public static string? StoryboardSpec(string videoId) => _specs.TryGetValue(videoId, out var s) && s.Length > 0 ? s : null;

    private static readonly ConcurrentDictionary<string, Task> _specTasks = new();
    private static readonly ConcurrentDictionary<string, long> _specFailUntil = new();
    private static readonly ConcurrentDictionary<string, Task<StreamInfo?>> _exactTasks = new();

    /// <summary>
    /// Makes sure we know where the seek-bar frame previews are. A video played from the disk cache may never
    /// have needed a player request, so this asks for one (half a second) and keeps only the storyboard line.
    /// </summary>
    public static Task EnsureSpecAsync(string videoId)
    {
        if (_specs.ContainsKey(videoId)) return Task.CompletedTask;
        if (_specFailUntil.TryGetValue(videoId, out var until) && Environment.TickCount64 < until) return Task.CompletedTask;
        return _specTasks.GetOrAdd(videoId, id => Task.Run(async () =>
        {
            try
            {
                string? spec = null;
                bool answeredOk = false; // a real answer without a storyboard means "no previews"; anything else may be a hiccup
                if (!IsVisionBlocked && !IsNetBackedOff)
                {
                    var visitor = await VisitorAsync();
                    if (visitor != null)
                    {
                        var n = await PlayerAsync(Vision, id, visitor);
                        if (n != null)
                        {
                            if (n.S("playabilityStatus", "status") == "OK") { answeredOk = true; Remember(Vision, id, n); RememberQualities(id, n); RememberLoudness(id, n); }
                            spec = n.S("storyboards", "playerStoryboardSpecRenderer", "spec")
                                ?? n.S("storyboards", "playerLiveStoryboardSpecRenderer", "spec");
                        }
                    }
                }
                if (string.IsNullOrEmpty(spec))
                    spec = await InnerTube.Instance.StoryboardSpecAsync(id);
                if (!string.IsNullOrEmpty(spec))
                {
                    TrimCache(_specs, 180);
                    _specs[id] = spec;
                    _specFailUntil.TryRemove(id, out _);
                }
                else if (answeredOk)
                {
                    TrimCache(_specs, 180);
                    _specs[id] = "";
                }
                else
                {
                    // No answer (back-off window, Vision blocked, the InnerTube fallback swallowed a timeout): this used
                    // to be stored as "no previews" and the seek bar stayed empty for the whole session. Ask again later.
                    TrimCache(_specFailUntil, 180);
                    _specFailUntil[id] = Environment.TickCount64 + 60_000;
                }
            }
            catch (OperationCanceledException)
            {
                TrimCache(_specFailUntil, 180);
                _specFailUntil[id] = Environment.TickCount64 + 60_000;
                Paths.LogVerbose($"storyboard spec {id}: timed out");
            }
            catch (Exception e)
            {
                TrimCache(_specFailUntil, 180);
                _specFailUntil[id] = Environment.TickCount64 + 60_000;
                Paths.Log($"storyboard spec {id}: {e.Message}");
            }
            finally { _specTasks.TryRemove(id, out _); }
        }));
    }

    /// <summary>Known to have no previews (asked and answered), as opposed to not asked yet.</summary>
    public static bool SpecKnown(string videoId) => _specs.ContainsKey(videoId);
    /// <summary>The last attempt failed and the next one waits: asking now returns at once with nothing.</summary>
    public static bool SpecRetryPending(string videoId) => _specFailUntil.TryGetValue(videoId, out var until) && Environment.TickCount64 < until;

    /// <summary>
    /// The user clicked: NEVER waits behind Gate or UrgentGate, cancels competing background prefills immediately,
    /// and promotes any already-started hover request straight to 16 KB cut-through!
    /// </summary>
    public static Task<StreamInfo?> GetAsync(string videoId)
    {
        NotifyForegroundStarting(videoId, 1600);
        if (TryGet(videoId) is { } hit) return Task.FromResult<StreamInfo?>(hit);
        if (IsBlocked) return Task.FromResult<StreamInfo?>(null);

        // Only join an in-flight prefetch if it has ALREADY acquired its gate and started resolving —
        // and await its 16 KB CutThrough signal instead of waiting for a 1.5 MB background prefill!
        if (_inflight.TryGetValue(videoId, out var inf))
        {
            if (inf.Started != 0 && inf.Stolen == 0)
            {
                return JoinOrFallbackAsync(videoId, inf);
            }
            Interlocked.Exchange(ref inf.Stolen, 1);
        }

        Waiting.TryRemove(videoId, out _);
        TrimCache(_cache, 240);
        return _cache[videoId] = Task.Run(() => ResolveAsync(videoId, 0, 0, fastClick: true));
    }

    private static async Task<StreamInfo?> JoinOrFallbackAsync(string videoId, InFlight inf)
    {
        var cut = await inf.CutThrough.Task.ConfigureAwait(false);
        if (cut != null) return cut;
        if (TryGet(videoId) is { } hit) return hit;
        var fresh = await ResolveAsync(videoId, 0, 0, fastClick: true).ConfigureAwait(false);
        if (fresh != null) _cache[videoId] = Task.FromResult<StreamInfo?>(fresh);
        return fresh;
    }

    /// <summary>
    /// A link for exactly these formats, for a stream that is partly in the disk cache: the same videoId+itag continues the same file.
    /// </summary>
    public static Task<StreamInfo?> GetExactAsync(string videoId, int vitag, int aitag)
    {
        if (IsBlocked) return Task.FromResult<StreamInfo?>(null);
        var key = $"{videoId}:{vitag}:{aitag}";
        return _exactTasks.GetOrAdd(key, k => Task.Run(async () =>
        {
            try { return await ResolveAsync(videoId, vitag, aitag, fastClick: true).ConfigureAwait(false); }
            finally { _exactTasks.TryRemove(k, out _); }
        }));
    }

    private static long Num(JsonNode? f, string k)
    {
        try
        {
            var v = f?[k];
            if (v == null) return 0;
            return v.GetValueKind() == System.Text.Json.JsonValueKind.String ? long.Parse(v.GetValue<string>()) : v.GetValue<long>();
        }
        catch { return 0; }
    }

    internal static bool IsPremiumVideoFormat(JsonNode? f)
    {
        var q = f.S("qualityLabel");
        return !string.IsNullOrEmpty(q) && (q.Contains("Premium", StringComparison.OrdinalIgnoreCase)
            || q.Contains("Enhanced", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// VMAF-equivalent perceptual bitrate (`AV1 * 1.38`, `VP9 * 1.18`, `H.264 * 1.00`) so a crisp high-bitrate VP9/Premium stream
    /// is never beaten by a bitrate-starved AV1 encode, while normal/high-bitrate AV1 still wins cleanly at equal visual quality.
    /// </summary>
    internal static long EffectiveVideoBitrate(JsonNode? f)
    {
        long br = Num(f, "bitrate");
        if (br <= 0) return 0;
        var m = f.S("mimeType") ?? "";
        double mult = m.Contains("av01", StringComparison.OrdinalIgnoreCase) ? 1.38
            : (m.Contains("vp09", StringComparison.OrdinalIgnoreCase) || m.Contains("vp9", StringComparison.OrdinalIgnoreCase)) ? 1.18
            : 1.00;
        return (long)Math.Round(br * mult);
    }
    private static int CodecRank(JsonNode? f)
    {
        var m = f.S("mimeType") ?? "";
        return m.Contains("av01") ? 3 : m.Contains("vp09") || m.Contains("vp9") ? 2 : 1;
    }

    private static bool IsAudio(JsonNode? f) => f.S("mimeType")?.StartsWith("audio/") == true;

    private static async Task<JsonNode?> PlayerAsync(Client c, string id, string visitor, bool withCookies = false)
    {
        var client = new JsonObject
        {
            ["clientName"] = c.Name, ["clientVersion"] = c.Version, ["deviceMake"] = c.DeviceMake, ["deviceModel"] = c.DeviceModel,
            ["userAgent"] = c.UA, ["osName"] = c.OsName, ["osVersion"] = c.OsVersion,
            ["hl"] = AppSettings.Current.Hl, ["timeZone"] = "UTC", ["utcOffsetMinutes"] = 0, ["visitorData"] = visitor,
        };
        if (c.AndroidSdk is { } sdk) client["androidSdkVersion"] = sdk;
        var body = new JsonObject { ["videoId"] = id, ["contentCheckOk"] = true, ["racyCheckOk"] = true, ["context"] = new JsonObject { ["client"] = client } };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false");
        req.Headers.TryAddWithoutValidation("User-Agent", c.UA);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", c.Id.ToString());
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", c.Version);
        req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", visitor);
        req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");
        if (withCookies && CookieStore.IsLoggedIn)
        {
            var cookie = CookieStore.HeaderFor("www.youtube.com");
            if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            var auth = CookieStore.AuthorizationHeader("https://www.youtube.com");
            if (!string.IsNullOrEmpty(auth))
            {
                req.Headers.TryAddWithoutValidation("Authorization", auth);
                req.Headers.TryAddWithoutValidation("X-Goog-AuthUser", "0");
            }
        }
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var cts = new CancellationTokenSource(FluxTube.Player.NetProfile.Slow ? 9_000 : 5_500);
        using var resp = await Http.SendAsync(req, cts.Token);
        return JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
    }

    private static async Task<StreamInfo?> ResolveAsync(string id, int wantV, int wantA, bool fastClick = false, TaskCompletionSource<StreamInfo?>? cutThroughTcs = null)
    {
        if (IsBlocked) return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var visitor = await VisitorAsync();
            if (visitor == null) { Paths.Log($"quick {id}: no visitor id"); return null; }
            // Try whole-stream Vision -> Quest (anonymous) -> authenticated TVHTML5 (bypasses LOGIN_REQUIRED in ~200ms!)
            var clients = wantV == 0 ? new[] { Vision, Quest, Tv } : new[] { Vision, Tv };
            bool triedAny = false;
            foreach (var client in clients)
            {
                if (client == Vision && IsVisionBlocked) continue;
                if (client == Quest && IsQuestBlocked) continue;
                if (client == Tv && IsTvBlocked) continue;
                triedAny = true;
                JsonNode? n;
                try { n = client == Tv ? await PlayerAsync(client, id, visitor, withCookies: true) : await PlayerCachedAsync(client, id, visitor); }
                catch (Exception e)
                {
                    Paths.LogError("QuickStream", $"{id} {client.Name} failed -> 15s net backoff", e);
                    // Network timeout / socket block affects all clients equally: back off briefly instead of stalling 24s!
                    Interlocked.Exchange(ref _netBackoffUntil, Environment.TickCount64 + 15_000);
                    break;
                }
                if (n == null) { ForgetApi(client, id); continue; }
                var apiMs = sw.ElapsedMilliseconds;
                var s = await FromResponse(client, id, n, wantV, wantA, previewMaxHeight: 0, fastClick: fastClick, cutThroughTcs: cutThroughTcs);
                if (s == null) ForgetApi(client, id); // a refusal or dead links: ask again next time
                if (s != null)
                {
                    // a click on a video that continues from the middle: its first read is the resume point, start that now
                    if (fastClick && wantV == 0) _ = PrefillResumePointAsync(s, clicked: true);
                    Paths.Log($"quick {id} ok {sw.ElapsedMilliseconds} ms ({client.Name} api {apiMs} ms, itags {s.Vitag}+{s.Aitag}{(s.Preview ? ", beginning only" : "")}{(fastClick ? ", cut-through" : "")})");
                    return s;
                }
                // only a click proves it: a background prefetch also comes back empty when its first bytes were slow
                if (client == Tv && fastClick) Interlocked.Exchange(ref _tvBlockedUntil, Environment.TickCount64 + 5 * 60_000);
            }
            if (triedAny) Paths.Log($"quick {id}: no client gave a playable stream ({sw.ElapsedMilliseconds} ms)");
            return null;
        }
        catch (PreemptedException e)
        {
            Paths.LogVerbose($"quick {id}: {e.Message}");
            if (Preempted.Count > 200) Preempted.Clear();
            Preempted[id] = 0;
            return null;
        }
        catch (Exception e)
        {
            Paths.Log($"quick {id}: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// A card's prefetch gave way to a click. That says nothing about the card, but it used to count as "the quick way
    /// failed": every click started yt-dlp for the cards it had pushed aside, right while its own first frame loaded.
    /// </summary>
    private sealed class PreemptedException() : OperationCanceledException("background prefill preempted by a click");
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Preempted = new();

    /// <summary>Lightweight 360p/480p video-only stream for fast hovered card previews (never wastes 4K bandwidth).</summary>
    public static async Task<StreamInfo?> GetPreviewAsync(string videoId)
    {
        if (TryGet(videoId) is { } ready) return ready;
        if (Resolver.Instance.TryGet(videoId) is { } resReady) return resReady;
        if (IsBlocked) return null;
        try
        {
            var visitor = await VisitorAsync();
            if (visitor == null) return null;
            foreach (var client in new[] { Vision, Quest })
            {
                if (client == Vision && IsVisionBlocked) continue;
                if (client == Quest && IsQuestBlocked) continue;
                JsonNode? n;
                try { n = await PlayerAsync(client, videoId, visitor); } catch { continue; }
                if (n == null) continue;
                var s = await FromResponse(client, videoId, n, wantV: 0, wantA: 0, previewMaxHeight: 480);
                if (s != null) return s;
            }
        }
        catch { }
        return null;
    }

    private static async Task<StreamInfo?> FromResponse(Client c, string id, JsonNode n, int wantV, int wantA, int previewMaxHeight = 0, bool fastClick = false, TaskCompletionSource<StreamInfo?>? cutThroughTcs = null)
    {
        if (n.S("playabilityStatus", "status") != "OK")
        {
            var status = n.S("playabilityStatus", "status");
            var reason = n.S("playabilityStatus", "reason") ?? "";
            bool isAgeGate = reason.Contains("age", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("возраст", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("18", StringComparison.OrdinalIgnoreCase);
            // Only the bot check concerns the whole client. "Please sign in" on a private or members-only video is about that
            // one video: it used to switch both fast clients off for 5 minutes, and every other video started the slow way.
            bool isBotCheck = reason.Contains("bot", StringComparison.OrdinalIgnoreCase)
                || reason.Contains("не бот", StringComparison.OrdinalIgnoreCase);
            if (status == "LOGIN_REQUIRED" && !isAgeGate && isBotCheck)
            {
                if (c == Vision) Interlocked.Exchange(ref _visionBlockedUntil, Environment.TickCount64 + 5 * 60_000);
                else if (c == Quest) Interlocked.Exchange(ref _questBlockedUntil, Environment.TickCount64 + 5 * 60_000);
                else if (c == Tv) Interlocked.Exchange(ref _tvBlockedUntil, Environment.TickCount64 + 5 * 60_000);
                Paths.LogConflict("QuickStream", $"{id} {c.Name}: {status} ({reason}) -> cooldown 5m");
                // the check is tied to the visitor id as much as to the address: come back after the pause as a new visitor
                lock (_visitorLock) _visitor = null;
            }
            else
            {
                Paths.LogWarn("QuickStream", $"{id} {c.Name}: {status} {reason}");
            }
            return null;
        }
        if (n.S("storyboards", "playerStoryboardSpecRenderer", "spec") is { Length: > 0 } spec)
        {
            if (_specs.Count > 200) _specs.Clear();
            _specs[id] = spec;
        }
        Remember(c, id, n);
        RememberQualities(id, n);
        double.TryParse(n.S("videoDetails", "lengthSeconds"), out var dur);
        var title = n.S("videoDetails", "title");
        var headers = new Dictionary<string, string> { ["User-Agent"] = c.UA };

        // LIVE streams & HLS-only broadcasts: hand the HLS manifest straight to mpv (libmpv demuxes HLS natively!).
        bool isLive = n.P("videoDetails", "isLive") is JsonValue lv && lv.TryGetValue<bool>(out var lvb) && lvb;
        var hlsUrl = n.S("streamingData", "hlsManifestUrl");
        var adaptive = n.P("streamingData", "adaptiveFormats") as JsonArray;
        if ((isLive || adaptive == null) && !string.IsNullOrEmpty(hlsUrl) && wantV == 0)
        {
            Paths.Log($"quick {id} {c.Name}: direct HLS stream{(isLive ? " (LIVE)" : "")}");
            var playUrl = isLive ? StreamProxy.Instance.RegisterLiveDvr(hlsUrl, headers) : hlsUrl;
            return new StreamInfo(id, playUrl, null, headers, title, dur, DateTime.UtcNow) { Vitag = 0, Aitag = 0, Preview = false, IsLive = isLive };
        }
        if (adaptive == null) return null;

        var quality = AppSettings.Current.PlayerQuality;
        var cap = previewMaxHeight > 0 ? previewMaxHeight : (int.TryParse(quality, out var q) ? q : 100000);
        // Do not drop formats missing contentLength (StreamProxy probes length via Range 0-0 when needed!)
        // Strip YouTube's server-side DRC-squashed audio (`isDrc` AND VISIONOS `xtags=drc=1`) whenever clean masters exist.
        var allWithUrl = adaptive.Where(f => f.S("url") != null).ToList();
        bool hasCleanAudio = allWithUrl.Any(f => IsAudio(f) && !IsDrcFormat(f));
        var usable = hasCleanAudio ? allWithUrl.Where(f => !IsDrcFormat(f)).ToList() : allWithUrl;
        List<JsonNode?> videos, audios;
        if (wantV > 0)
        {
            videos = wantA > 0 ? usable.Where(f => Num(f, "itag") == wantV).Take(1).ToList() : [];
            var prefLangExact = AppSettings.Current.AudioLanguage;
            audios = usable.Where(f => Num(f, "itag") == (wantA > 0 ? wantA : wantV))
                .OrderByDescending(f =>
                {
                    if (!string.IsNullOrEmpty(prefLangExact))
                    {
                        var lang = (f.S("audioTrack", "id") ?? "").Split('.')[0];
                        if (lang.Equals(prefLangExact, StringComparison.OrdinalIgnoreCase)
                            || lang.StartsWith(prefLangExact + "-", StringComparison.OrdinalIgnoreCase))
                            return IsAutoDubbedFormat(f) ? 2 : 3; // Human dub > Auto-dub in user's chosen language > Default original
                    }
                    return !IsAutoDubbedFormat(f) && (f?["audioTrack"] == null || (f.P("audioTrack", "audioIsDefault") is JsonValue ov && ov.TryGetValue<bool>(out var od) && od)) ? 1 : 0;
                }).Take(1).ToList();
            if (audios.Count == 0 || (wantA > 0 && videos.Count == 0)) return null;
        }
        else
        {
            var allVideo = usable.Where(f => !IsAudio(f)).ToList();
            static int TierOf(JsonNode? f) => NormalizeTierHeight((int)Num(f, "width"), (int)Num(f, "height"), f.S("qualityLabel"));
            videos = allVideo.Where(f => TierOf(f) <= cap && f.S("qualityLabel")?.Contains("HDR") != true)
                .OrderByDescending(TierOf)
                .ThenByDescending(f => IsPremiumVideoFormat(f) ? 1 : 0)
                .ThenByDescending(f => Num(f, "fps"))
                .ThenByDescending(EffectiveVideoBitrate)
                .ThenByDescending(CodecRank)
                .ThenByDescending(f => Num(f, "contentLength") > 0 ? 1 : 0)
                .Take(3).ToList();
            // Fallback 1: HDR-only videos (never reject a video just because all streams are HDR!)
            if (videos.Count == 0 && allVideo.Count > 0)
                videos = allVideo.Where(f => TierOf(f) <= cap)
                    .OrderByDescending(TierOf).ThenByDescending(CodecRank).Take(3).ToList();
            // Fallback 2: smallest available resolution if cap was lower than any available stream
            if (videos.Count == 0 && allVideo.Count > 0)
                videos = allVideo.OrderBy(TierOf).ThenByDescending(CodecRank).Take(2).ToList();

            var prefLang = AppSettings.Current.AudioLanguage;
            var allAudio = usable.Where(IsAudio).ToList();
            List<JsonNode?> preferred = [];
            if (!string.IsNullOrEmpty(prefLang))
            {
                // 1:1 YouTube dubbing priority when user configured Default Audio Language (e.g. "ru"):
                // 1st choice: official studio human dub / native original in prefLang;
                // 2nd choice: YouTube's non-DRC Opus 251 auto-dub in prefLang when no human dub exists!
                var langMatches = allAudio.Where(f =>
                {
                    var tid = f.S("audioTrack", "id") ?? "";
                    var lang = tid.Split('.')[0];
                    return lang.Equals(prefLang, StringComparison.OrdinalIgnoreCase)
                        || lang.StartsWith(prefLang + "-", StringComparison.OrdinalIgnoreCase);
                }).ToList();
                var humanDubs = langMatches.Where(f => !IsAutoDubbedFormat(f)).ToList();
                preferred = humanDubs.Count > 0 ? humanDubs : langMatches;
            }
            // When AudioLanguage is "" (Original), strictly pick the original default track (never an AI auto-dub!)
            if (preferred.Count == 0)
                preferred = allAudio.Where(f => !IsAutoDubbedFormat(f) && (f?["audioTrack"] == null || (f.P("audioTrack", "audioIsDefault") is JsonValue dv && dv.TryGetValue<bool>(out var isDef) && isDef))).ToList();
            if (preferred.Count == 0) preferred = allAudio;
            audios = preferred
                .OrderByDescending(AudioRank).ThenByDescending(f => Num(f, "contentLength") > 0 ? 1 : 0).ThenByDescending(f => Num(f, "bitrate"))
                .Take(2).ToList();
            if (quality == "audio" && previewMaxHeight == 0) videos.Clear();
        }

        // Preview-only fast path: we only need video (muted card hover!), zero audio download wasted!
        if (previewMaxHeight > 0 && videos.Count > 0)
        {
            var pProxy = StreamProxy.Instance;
            foreach (var f in videos)
            {
                var url = f.S("url")!;
                var itag = (int)Num(f, "itag");
                var local = c.WholeStream ? pProxy.Register(url, 0, headers, 256 * 1024, id, fragile: true, unproven: true) : pProxy.RegisterStarter(url, headers, 256 * 1024, id);
                await pProxy.PrefillAsync(local);
                if (pProxy.HeadReady(local)) { pProxy.Confirm(local); return new StreamInfo(id, local, null, headers, title, dur, DateTime.UtcNow) { Vitag = itag, Preview = true }; }
            }
            if (!string.IsNullOrEmpty(hlsUrl))
                return new StreamInfo(id, hlsUrl, null, headers, title, dur, DateTime.UtcNow) { Preview = true };
            return null;
        }

        var audioOnly = videos.Count == 0;
        if (audios.Count == 0 || (audioOnly && quality != "audio" && wantV == 0))
        {
            // Fallback 3: try muxed streamingData.formats (itag 18/22) or HLS manifest before giving up!
            if (wantV == 0 && n.P("streamingData", "formats") is JsonArray muxed)
            {
                var mf = muxed.Where(f => f.S("url") != null).OrderByDescending(f => Num(f, "height")).FirstOrDefault();
                if (mf != null)
                {
                    var mUrl = mf.S("url")!;
                    var mItag = (int)Num(mf, "itag");
                    var mp = StreamProxy.Instance;
                    var mLocal = mp.Register(mUrl, 0, headers, 512 * 1024, id, unproven: true);
                    await mp.PrefillAsync(mLocal);
                    if (mp.HeadReady(mLocal))
                    {
                        mp.Confirm(mLocal);
                        return new StreamInfo(id, mLocal, null, headers, title, dur, DateTime.UtcNow) { Vitag = mItag, Aitag = 0, Preview = !c.WholeStream };
                    }
                }
            }
            if (wantV == 0 && !string.IsNullOrEmpty(hlsUrl))
                return new StreamInfo(id, hlsUrl, null, headers, title, dur, DateTime.UtcNow);
            return null;
        }

        var proxy = StreamProxy.Instance;
        // Cut-through on foreground click (`fastClick: true`): verify HTTP 206 + first 16 KB header (~25ms) so mpv starts decoding in parallel,
        // and race candidate[1] at 700ms if candidate[0]'s GGC shard stalls!
        // On background prefetch (`fastClick: false`): also publish `cutThroughTcs` at 16 KB so a mid-hover click starts in 0ms while full GOP finishes caching!
        async Task<(string Local, string RawUrl, int Itag, double? LoudnessDb)?> TryCandidateAsync(JsonNode? f, int head)
        {
            if (f == null) return null;
            var url = f.S("url")!;
            var itag = (int)Num(f, "itag");
            long clen = Num(f, "contentLength");
            if (clen > 0 && proxy.LengthOf(id, itag) is > 0 and var have && have != clen)
            {
                if (wantV > 0) return null; // exact continuation must match bytes
                proxy.InvalidateItag(id, itag);
            }
            var local = c.WholeStream ? proxy.Register(url, 0, headers, head, id, unproven: true) : proxy.RegisterStarter(url, headers, head, id);
            bool ok = await proxy.PrefillFirstPacketAsync(local, foreground: fastClick).ConfigureAwait(false);
            if (!ok) return null;
            proxy.Confirm(local);
            return (local, url, itag, ExtractLoudnessDb(f, n));
        }

        async Task<(string Local, string RawUrl, int Itag, double? LoudnessDb)?> StartFirstPacketAsync(List<JsonNode?> candidates, int head)
        {
            if (candidates.Count == 0) return null;
            var t0 = TryCandidateAsync(candidates[0], head);
            // candidate[0] failing while a click elsewhere owns the line means its prefill was cancelled, not that the format
            // is bad. Falling through picked candidate[1] (AAC instead of Opus, or a lower video) and saved it for hours.
            bool Preempted() => !fastClick && Environment.TickCount64 < Interlocked.Read(ref _fgPriorityUntilTick);
            if (candidates.Count == 1)
            {
                var only = await t0.ConfigureAwait(false);
                if (only == null && Preempted()) throw new PreemptedException();
                return only;
            }

            // Happy-Eyeballs candidate hedge: if candidate[0] hasn't delivered 16 KB within 700ms, race candidate[1] in parallel!
            int hedgeMs = FluxTube.Player.NetProfile.Slow ? 1400 : 700;
            var firstOrTimer = await Task.WhenAny(t0, Task.Delay(hedgeMs)).ConfigureAwait(false);
            if (firstOrTimer == t0 && t0.IsCompletedSuccessfully && t0.Result != null)
                return t0.Result;

            if (t0.IsCompleted && Preempted()) throw new PreemptedException();
            var t1 = TryCandidateAsync(candidates[1], head);
            if (t0.IsCompleted)
            {
                var r1 = await t1.ConfigureAwait(false);
                if (r1 != null) return r1;
            }
            else
            {
                var won = await Task.WhenAny(t0, t1).ConfigureAwait(false);
                var other = won == t0 ? t1 : t0;
                if (won.IsCompletedSuccessfully && won.Result != null) return won.Result;
                var alt = await other.ConfigureAwait(false);
                if (alt != null) return alt;
            }

            for (int i = 2; i < candidates.Count; i++)
            {
                var ri = await TryCandidateAsync(candidates[i], head).ConfigureAwait(false);
                if (ri != null) return ri;
            }
            return null;
        }

        // on a slow line a 1.5 MB head per card takes seconds and competes with the video that is playing
        bool slowLine = FluxTube.Player.NetProfile.Slow;
        int vHead = slowLine ? 384 * 1024 : cap >= 1440 ? 1536 * 1024 : 1024 * 1024;
        var audioTask = StartFirstPacketAsync(audios, slowLine ? 96 * 1024 : 192 * 1024);
        var videoTask = audioOnly ? Task.FromResult<(string Local, string RawUrl, int Itag, double? LoudnessDb)?>(null) : StartFirstPacketAsync(videos, vHead);
        await Task.WhenAll(audioTask, videoTask).ConfigureAwait(false);
        var a = audioTask.Result;
        var v = videoTask.Result;
        if (a == null || (v == null && !audioOnly))
        {
            // A background prefetch whose first bytes did not arrive (a click took the line, a slow moment) must not settle for
            // the HLS variant: that link stayed with the card for hours and the video then opened in a lower quality.
            if (!fastClick)
            {
                if (Environment.TickCount64 < Interlocked.Read(ref _fgPriorityUntilTick))
                    throw new PreemptedException();
                return null;
            }
            if (wantV == 0 && !string.IsNullOrEmpty(hlsUrl))
                Paths.Log($"quick {id} {c.Name}: first bytes of the chosen formats did not arrive, playing the HLS variant");
            if (wantV == 0 && !string.IsNullOrEmpty(hlsUrl))
                return new StreamInfo(id, hlsUrl, null, headers, title, dur, DateTime.UtcNow) { LoudnessDb = ExtractLoudnessDb(null, n) };
            return null;
        }

        var chosenLoudness = a.Value.LoudnessDb ?? ExtractLoudnessDb(null, n);
        if (chosenLoudness is { } cldb)
        {
            TrimCache(_loudness, 512);
            _loudness[id] = cldb;
        }
        int vitag = v?.Itag ?? a.Value.Itag, aitag = v != null ? a.Value.Itag : 0;
        if (Db.CacheVideo(id) is not { } known || known.Vitag != vitag || known.Aitag != aitag) MediaCache.NoteSeen(id, quality, vitag, aitag, chosenLoudness);
        else if (chosenLoudness is { } kldb && known.LoudnessDb == null) Db.CacheSetLoudness(id, kldb);
        var nowUtc = DateTime.UtcNow;
        if (c.WholeStream && wantV == 0 && previewMaxHeight == 0)
        {
            SaveDiskLink(id, new DiskQuickLink(v?.RawUrl ?? a.Value.RawUrl, v != null ? a.Value.RawUrl : null, vitag, aitag, chosenLoudness, title, dur, c.UA, nowUtc));
        }
        var streamInfo = new StreamInfo(id, v?.Local ?? a.Value.Local, v != null ? a.Value.Local : null, headers, title, dur, nowUtc)
            { Vitag = vitag, Aitag = aitag, Preview = !c.WholeStream, LoudnessDb = chosenLoudness };

        // Signal 16 KB cut-through readiness immediately so any mid-hover click starts in 0ms!
        cutThroughTcs?.TrySetResult(streamInfo);

        // On background prefetch (`fastClick: false`), finish streaming the initial GOP into MediaCache before releasing the prefetch gate
        // so hovered/prefetched cards have 100% of their opening GOP on SSD when clicked later.
        if (!fastClick && Environment.TickCount64 >= Interlocked.Read(ref _fgPriorityUntilTick))
        {
            try
            {
                if (v != null)
                    await Task.WhenAll(proxy.PrefillAsync(a.Value.Local), proxy.PrefillAsync(v.Value.Local)).ConfigureAwait(false);
                else
                    await proxy.PrefillAsync(a.Value.Local).ConfigureAwait(false);
            }
            catch { }
        }
        return streamInfo;
    }
}
