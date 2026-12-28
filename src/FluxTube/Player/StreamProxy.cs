using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FluxTube.Services;

namespace FluxTube.Player;

/// <summary>
/// One measured picture of the line, used everywhere a timeout, a chunk size or a prefetch was tuned by hand.
/// The numbers that make a fast line instant (600 ms hedges, 2.6 s timeouts, 1.5 MB prefetched per card) make a slow
/// line worse: every request gets doubled, good answers are cut off as timeouts, prefetch eats the playing video's
/// bandwidth. So the app measures download speed and answer time itself and switches between the two tunings.
/// "Slow internet mode" in Settings still forces the careful one.
/// </summary>
public static class NetProfile
{
    private static readonly object L = new();
    private static double _mbps, _latMs;
    private static int _nT, _nL;
    private static long _switchedTick = long.MinValue / 2;
    private static volatile bool _autoSlow = AppSettings.Current.NetAutoSlow;

    /// <summary>(slow, Mbps, answer ms): the measured profile changed.</summary>
    public static event Action<bool, double, double>? Changed;

    public static bool AutoSlow => _autoSlow;
    public static double Mbps { get { lock (L) return _mbps; } }
    public static double LatencyMs { get { lock (L) return _latMs; } }

    /// <summary>The careful tuning is in effect: forced in Settings, or measured.</summary>
    public static bool Slow
    {
        get { var s = AppSettings.Current; return s.SlowNetMode || (s.NetAuto && _autoSlow); }
    }

    /// <summary>A second parallel request goes out only after an answer is clearly late for this line, never earlier than <paramref name="floorMs"/>.</summary>
    public static int HedgeDelayMs(int floorMs)
    {
        double lat; int n;
        lock (L) { lat = _latMs; n = _nL; }
        if (n < 4) return floorMs;
        return (int)Math.Clamp(lat * 2.2, floorMs, 2_000);
    }

    /// <summary>Speed of one connection while it was really reading (128 KB or more).</summary>
    public static void ObserveThroughput(double mbps)
    {
        if (!(mbps > 0)) return;
        lock (L)
        {
            _mbps = _nT == 0 ? mbps : _mbps + (mbps - _mbps) * 0.25;
            if (_nT < 1000) _nT++;
        }
        Evaluate();
    }

    /// <summary>Time from sending a googlevideo request to its response headers.</summary>
    public static void ObserveLatency(double ms)
    {
        if (!(ms > 0)) return;
        lock (L)
        {
            _latMs = _nL == 0 ? ms : _latMs + (ms - _latMs) * 0.2;
            if (_nL < 1000) _nL++;
        }
        Evaluate();
    }

    internal static bool Decide(bool slowNow, double mbps, int nT, double latMs, int nL)
    {
        // into careful: one connection under 5 Mbit/s, or answers that take about a second
        // back to fast: clearly more than that (10 Mbit/s and answers under 0.55 s), so the two do not flip back and forth
        bool looksSlow = (nT >= 3 && mbps < 5.0) || (nL >= 4 && latMs > 900);
        bool looksFast = nT >= 3 && mbps > 10.0 && (nL < 4 || latMs < 550);
        if (!slowNow) return looksSlow;
        return !looksFast;
    }

    private static void Evaluate()
    {
        bool now, was; double mbps, lat;
        lock (L)
        {
            was = _autoSlow;
            long tick = Environment.TickCount64;
            if (tick - _switchedTick < 45_000) return; // stay a while after a switch
            now = Decide(was, _mbps, _nT, _latMs, _nL);
            if (now == was) return;
            _autoSlow = now;
            _switchedTick = tick;
            _nT = Math.Min(_nT, 1); _nL = Math.Min(_nL, 1); // the next decision needs fresh samples
            mbps = _mbps; lat = _latMs;
        }
        Paths.Log($"net profile: {(now ? "careful (slow line)" : "fast")} - {mbps:0.0} Mbit/s per connection, answers in {lat:0} ms{(AppSettings.Current.NetAuto ? "" : " (auto switching is off in Settings)")}");
        if (!AppSettings.Current.NetAuto) return;
        try { Changed?.Invoke(now, mbps, lat); } catch { }
    }
}

/// <summary>
/// Local HTTP server between mpv and googlevideo. It does what yt-dlp's downloader does:
///  - waits for the link's available_at (before it YouTube answers 403);
///  - asks only for bounded ranges (open-ended requests are throttled to ~0.1 MB/s, 10 MB ranges come at 30+ MB/s);
/// and adds a disk cache: every byte that passes through is stored (see MediaCache), later reads come from disk,
/// and a stream whose beginning is on disk starts playing before its fresh link has even been resolved.
/// </summary>
public sealed class StreamProxy
{
    public static StreamProxy Instance { get; } = new();

    /// <summary>Fired when a proxied YouTube video/audio stream aborts fatally after retries so PlaybackTracker can immediately recover instead of leaving frozen video while audio plays.</summary>
    public event Action<string, string>? StreamDied;

    /// <summary>Fired when sustained slow (&lt;4.4 Mbps) or fast (&gt;20 Mbps) throughput is detected, suggesting to toggle SlowNetMode (bool suggestSlow, double mbps).</summary>
    public static event Action<bool, double>? NetworkSpeedSuggestion;

    private static int _slowStreak;
    private static int _fastStreak;
    private static long _lastSlowSuggestTick;
    private static long _lastFastSuggestTick;
    private static long _sessionBytes;
    private static double _lastMbps;

    private static long _currentBytes;
    /// <summary>Bytes that arrived for the video on the main player only: a background tab's traffic is no sign that it is alive.</summary>
    public static long CurrentVideoBytes => Interlocked.Read(ref _currentBytes);
    public static long SessionBytes => Interlocked.Read(ref _sessionBytes);
    public static double LastMbps => Volatile.Read(ref _lastMbps);

    private static void ObserveThroughput(long bytes, long elapsedMs)
    {
        if (bytes < 128 * 1024 || elapsedMs < 40) return;
        long bps = bytes * 1000L / elapsedMs;
        double mbps = bps * 8.0 / 1_000_000.0;
        Volatile.Write(ref _lastMbps, mbps);
        NetProfile.ObserveThroughput(mbps);
        if (AppSettings.Current.NetAuto) return; // the profile switches by itself: no "click to enable" prompts
        long now = Environment.TickCount64;

        if (!NetProfile.Slow)
        {
            _fastStreak = 0;
            if (bps < 550_000) // < ~4.4 Mbps
            {
                if (Interlocked.Increment(ref _slowStreak) >= 3 && now - Interlocked.Read(ref _lastSlowSuggestTick) > 300_000)
                {
                    Interlocked.Exchange(ref _slowStreak, 0);
                    Interlocked.Exchange(ref _lastSlowSuggestTick, now);
                    try { NetworkSpeedSuggestion?.Invoke(true, mbps); } catch { }
                }
            }
            else Interlocked.Exchange(ref _slowStreak, 0);
        }
        else
        {
            _slowStreak = 0;
            if (bps > 2_500_000) // > ~20 Mbps
            {
                if (Interlocked.Increment(ref _fastStreak) >= 3 && now - Interlocked.Read(ref _lastFastSuggestTick) > 300_000)
                {
                    Interlocked.Exchange(ref _fastStreak, 0);
                    Interlocked.Exchange(ref _lastFastSuggestTick, now);
                    try { NetworkSpeedSuggestion?.Invoke(false, mbps); } catch { }
                }
            }
            else Interlocked.Exchange(ref _fastStreak, 0);
        }
    }

    // an entry is a link and a few fields; prepared starts (QuickStream keeps up to 300 videos) point at them,
    // so the table must hold at least as many, or a click lands on a forgotten address
    private const int MaxEntries = 700;

    private sealed class Entry
    {
        public required string Key;
        public string? Url;
        public TaskCompletionSource<bool> UrlReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTime AvailableAt;
        public Dictionary<string, string> Headers = new();
        public long Length;
        public string Mime = "application/octet-stream";
        public CachedStream? Cache;
        public int HeadBytes;
        /// <summary>A block being cached away from the head (the resume point): a reader at that position waits for it instead of fetching it twice.</summary>
        public (long From, long To, Task Done)? RangeFill;
        public byte[]? Head;       // only for streams that are not cached on disk
        public Task? HeadTask;
        public TaskCompletionSource<bool>? FirstChunkTcs;
        public CancellationTokenSource? PrefillCts;
        public volatile int FirstChunkReady;
        public volatile bool IsForeground;
        public long Chunk = 4 * 1024 * 1024;
        public bool Fragile;       // no retries on refusal
        public bool External;      // non-YouTube stream (e.g. Monochrome / hifi-api FLAC): never refresh via QuickStream
        public int Retries = 3;    // 0 until a link from a quick request has proved itself on the first bytes
        // token-less link from the quick player request: serves the beginning of the stream at once, then answers 403
        public string? StarterUrl;
        public Dictionary<string, string> StarterHeaders = new();
        public bool StarterDead;
        public DateTime Touched = DateTime.UtcNow;
        public DateTime RefreshedAt;
        public int AuthFails;
        public bool RefreshedQuick; // the last refresh asked the quick way only
        public int ServeSeq;       // as CachedStream.ServeSeq, for a stream without a cache file
        /// <summary>Its own way to a fresh link, for streams not named videoId.itag (a dubbed audio track).</summary>
        public Func<Task<(string Url, string? UA)?>>? Relink;
        public bool NoCache;       // its cache file belongs to another track of the same format number
    }

    private sealed class LiveDvrEntry
    {
        public required string Url;
        public Dictionary<string, string> Headers = new();
        public long FirstSq = -1;
        public long UsedAt = Environment.TickCount64;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, LiveDvrEntry> _dvr = new();
    private volatile HttpClient _http;
    private volatile HttpClient _hedgeDirectHttp;
    private volatile HttpClient? _hedgeSlicerHttp;
    private int _hedgeSlicerPort;
    private readonly object _hedgeLock = new();
    private TcpListener? _listener;
    private int _port;

    /// <summary>
    /// 6 when a googlevideo link is bound to an IPv6 client address (its <c>ip=</c> parameter), 4 for IPv4, 0 when it says nothing.
    /// YouTube signs the link for the address the player request came from. Fetching it from the other family is answered with
    /// a 302 to a far fallback node: the headers took 2.5 s instead of 0.3 s and the body crawled, so starts took 4-14 s.
    /// </summary>
    internal static int UrlIpFamily(string? url)
    {
        if (string.IsNullOrEmpty(url)) return 0;
        ReadOnlySpan<char> val = default;
        int q = url.IndexOf('?');
        int i = q;
        while (q >= 0)
        {
            i = url.IndexOf("ip=", i + 1, StringComparison.Ordinal);
            if (i < 0) break;
            if (url[i - 1] is not ('?' or '&')) continue;
            int end = url.IndexOf('&', i);
            val = end < 0 ? url.AsSpan(i + 3) : url.AsSpan(i + 3, end - i - 3);
            break;
        }
        if (val.IsEmpty)
        {
            // HLS manifests and segments carry it in the path: /ip/<address>/
            int p = url.IndexOf("/ip/", StringComparison.Ordinal);
            if (p < 0 || (q >= 0 && p > q)) return 0;
            int end = url.IndexOf('/', p + 4);
            val = end < 0 ? url.AsSpan(p + 4) : url.AsSpan(p + 4, end - p - 4);
        }
        if (val.IsEmpty) return 0;
        return val.Contains(':') || val.Contains("%3A", StringComparison.OrdinalIgnoreCase) ? 6 : 4;
    }

    private static long _newConnections;
    /// <summary>Set by the connect callback on the request a connection was opened for.</summary>
    private static readonly HttpRequestOptionsKey<System.Runtime.CompilerServices.StrongBox<bool>> OpenedKey = new("fluxtube.opened");
    /// <summary>TCP connections opened to googlevideo so far (a request on a pooled connection opens none).</summary>
    public static long NewConnections => Interlocked.Read(ref _newConnections);

    private static int _linkFamily;
    private static long _linkFamilyFlipTick;

    /// <summary>Remembers which family the current links are bound to; when it changes, pooled sockets of the old family are dropped.</summary>
    private void NoteLinkFamily(string url)
    {
        int fam = UrlIpFamily(url);
        if (fam == 0) return;
        int prev = Volatile.Read(ref _linkFamily);
        if (prev == fam) return;
        long now = Environment.TickCount64;
        // links of both families can be around for a while (saved ones from before a network change): do not rebuild on every request
        if (prev != 0 && now - Interlocked.Read(ref _linkFamilyFlipTick) < 20_000) return;
        if (Interlocked.CompareExchange(ref _linkFamily, fam, prev) != prev) return;
        Interlocked.Exchange(ref _linkFamilyFlipTick, now);
        DpiBypass.PreferIPv6Upstream = fam == 6;
        if (prev != 0)
        {
            Paths.Log($"proxy: links are now bound to IPv{fam} (were IPv{prev}), reconnecting on that family");
            _http = MakeStreamHttpClient();
            _hedgeDirectHttp = MakeHedgeDirectClient();
        }
        else if (fam == 6) Paths.Log("proxy: links are bound to IPv6, connecting to googlevideo over IPv6 first");
    }

    private static async ValueTask<Stream> ConnectLinkFamilyFirstAsync(SocketsHttpConnectionContext ctx, CancellationToken token)
    {
        IPAddress[] addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, token).ConfigureAwait(false);
        Exception? last = null;
        // The family the link is bound to goes first. With no hint: IPv4 first, so broken/unrouted ISP IPv6 never stalls
        // GGC handshakes for 2-4s. An IPv6-bound link proves IPv6 works: the player request that produced it went over it.
        int fam = UrlIpFamily(ctx.InitialRequestMessage.RequestUri?.OriginalString);
        if (fam == 0) fam = Volatile.Read(ref _linkFamily);
        var first = fam == 6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var second = fam == 6 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        for (int pass = 0; pass < 2; pass++)
        {
            var wantFamily = pass == 0 ? first : second;
            foreach (var ip in addrs)
            {
                if (ip.AddressFamily != wantFamily) continue;
                var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    long c0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    await sock.ConnectAsync(new IPEndPoint(ip, ctx.DnsEndPoint.Port), token).ConfigureAwait(false);
                    Interlocked.Increment(ref _newConnections);
                    if (ctx.InitialRequestMessage.Options.TryGetValue(OpenedKey, out var opened)) opened.Value = true;
                    Paths.LogVerbose($"proxy: new connection to {ctx.DnsEndPoint.Host} (tcp {System.Diagnostics.Stopwatch.GetElapsedTime(c0).TotalMilliseconds:0} ms)");
                    return new NetworkStream(sock, ownsSocket: true);
                }
                catch (Exception ex)
                {
                    sock.Dispose();
                    last = ex;
                }
            }
        }
        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    private static HttpClient MakeStreamHttpClient()
    {
        var prx = DpiBypass.GetEffectiveProxyForApp();
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 24,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(110),
            ConnectTimeout = TimeSpan.FromSeconds(4),
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
        };
        if (!string.IsNullOrWhiteSpace(prx))
        {
            handler.Proxy = DpiBypass.SafeProxy(prx);
            handler.UseProxy = true;
        }
        else
        {
            handler.ConnectCallback = ConnectLinkFamilyFirstAsync;
        }
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestVersion = HttpVersion.Version20, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
    }

    private static HttpClient MakeHedgeDirectClient()
    {
        var prx = DpiBypass.GetEffectiveProxyForApp();
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        if (!string.IsNullOrWhiteSpace(prx))
        {
            handler.Proxy = DpiBypass.SafeProxy(prx);
            handler.UseProxy = true;
        }
        else
        {
            handler.ConnectCallback = ConnectLinkFamilyFirstAsync;
        }
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestVersion = HttpVersion.Version11, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
    }

    private static long _directFailWindowStart, _directBlockedUntil;
    private static int _directFailsInWindow;
    private static readonly object _directLock = new();

    /// <summary>Direct requests to googlevideo failed twice within a minute: the network probably blocks YouTube. Lasts 15 minutes.</summary>
    internal static bool DirectLooksBlocked => Environment.TickCount64 < Interlocked.Read(ref _directBlockedUntil);

    internal static void NoteDirectFailure()
    {
        bool switched = false;
        lock (_directLock)
        {
            long now = Environment.TickCount64;
            if (now - _directFailWindowStart > 60_000) { _directFailWindowStart = now; _directFailsInWindow = 0; }
            if (++_directFailsInWindow >= 2)
            {
                switched = !DirectLooksBlocked;
                Interlocked.Exchange(ref _directBlockedUntil, now + 15 * 60_000);
            }
        }
        if (switched) Paths.Log("proxy: direct requests to googlevideo keep failing, adding the bypass route (DoH + TLS slicer) for 15 min");
    }

    private readonly ConcurrentDictionary<string, long> _preconnected = new();

    /// <summary>
    /// Opens connections to a googlevideo host before the click. A new connection costs TCP + TLS (two round trips,
    /// 0.2-0.6 s on a VPN); a request on an open one is a single round trip. Two tiny requests leave two pooled
    /// connections, one for the audio and one for the video of the next start. At most once per host per 25 s.
    /// </summary>
    public void Preconnect(string url)
    {
        if (_stopped || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return;
        long now = Environment.TickCount64;
        if (_preconnected.TryGetValue(u.Host, out var last) && now - last < 18_000) return;
        if (_preconnected.Count > 64) _preconnected.Clear();
        _preconnected[u.Host] = now;
        NoteLinkFamily(url);
        var http = _http;
        for (int i = 0; i < 2; i++)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                    using var cts = new CancellationTokenSource(5_000);
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    await resp.Content.CopyToAsync(Stream.Null, cts.Token).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    private HttpClient GetHedgeClient()
    {
        // The DoH + TLS slicer leg is for networks that block YouTube. It runs when a bypass is on in Settings, or by
        // itself once direct requests to googlevideo really fail (DirectLooksBlocked). On an open network it never starts:
        // there it only added a slower duplicate of every late request.
        var dpiMode = AppSettings.Current.DpiBypassMode;
        bool bypassOn = !string.IsNullOrEmpty(dpiMode) && dpiMode != "off";
        if (AppSettings.Current.DpiAutoHeal && (bypassOn || DirectLooksBlocked)
            && string.IsNullOrWhiteSpace(DpiBypass.GetEffectiveProxyForApp()))
        {
            try
            {
                int port = DpiBypass.EnsureLocalProxyStartedForTest();
                if (port > 0)
                {
                    if (_hedgeSlicerHttp != null && _hedgeSlicerPort == port) return _hedgeSlicerHttp;
                    lock (_hedgeLock)
                    {
                        if (_hedgeSlicerHttp != null && _hedgeSlicerPort == port) return _hedgeSlicerHttp;
                        var h = new SocketsHttpHandler
                        {
                            AutomaticDecompression = DecompressionMethods.None,
                            MaxConnectionsPerServer = 16,
                            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                            ConnectTimeout = TimeSpan.FromSeconds(3),
                            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                            UseProxy = true,
                        };
                        _hedgeSlicerPort = port;
                        return _hedgeSlicerHttp = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestVersion = HttpVersion.Version11, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
                    }
                }
            }
            catch { }
        }
        return _hedgeDirectHttp;
    }

    private StreamProxy()
    {
        _http = MakeStreamHttpClient();
        _hedgeDirectHttp = MakeHedgeDirectClient();
        DpiBypass.RouteChanged += () =>
        {
            _http = MakeStreamHttpClient();
            _hedgeDirectHttp = MakeHedgeDirectClient();
            lock (_hedgeLock) { _hedgeSlicerHttp = null; _hedgeSlicerPort = 0; }
        };
    }

    public void Start()
    {
        if (_listener != null) return;
        lock (this)
        {
            if (_listener != null) return;
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            _port = ((IPEndPoint)l.LocalEndpoint).Port;
            _listener = l;
            _ = Task.Run(AcceptLoop);
        }
    }

    private string Local(string key) => $"http://127.0.0.1:{_port}/{key}";

    /// <summary>
    /// Wraps a YouTube LIVE HLS manifest in a local DVR sliding-window playlist (up to 1 hour of rewind via sq/ segment numbering)
    /// so mpv starts at the live edge AND lets the user scrub back to watch earlier moments on the current stream!
    /// </summary>
    public string RegisterLiveDvr(string hlsUrl, Dictionary<string, string> headers)
    {
        Start();
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(hlsUrl)))[..16].ToLowerInvariant();
        _dvr[key] = new LiveDvrEntry { Url = hlsUrl, Headers = new Dictionary<string, string>(headers) };
        // Clearing everything also threw away the playlist of the stream being watched: its next reload got a 404 and
        // the broadcast stopped. Drop the entries nobody has asked for the longest instead.
        if (_dvr.Count > 32)
            foreach (var old in _dvr.Where(kv => kv.Key != key).OrderBy(kv => kv.Value.UsedAt).Take(_dvr.Count - 24).ToList())
                _dvr.TryRemove(old.Key, out _);
        _dvr[key] = new LiveDvrEntry { Url = hlsUrl, Headers = new Dictionary<string, string>(headers) };
        return $"http://127.0.0.1:{_port}/dvr/{key}.m3u8";
    }

    private async Task ServeLiveDvrAsync(NetworkStream net, string key, CancellationToken ct)
    {
        if (!_dvr.TryGetValue(key, out var d))
        {
            await WriteAsync(net, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            return;
        }
        d.UsedAt = Environment.TickCount64;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, d.Url);
            foreach (var (k, v) in d.Headers) req.Headers.TryAddWithoutValidation(k, v);
            // _http has no timeout and ct is never cancelled here: a hung upstream kept one task and one connection per
            // playlist reload. The player asks again every few seconds anyway.
            using var manifestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            manifestCts.CancelAfter(TimeSpan.FromSeconds(NetProfile.Slow ? 20 : 10));
            using var resp = await _http.SendAsync(req, manifestCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                await WriteAsync(net, $"HTTP/1.1 {(int)resp.StatusCode} Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            var raw = await resp.Content.ReadAsStringAsync(manifestCts.Token);
            string output = raw;
            var lines = raw.Split('\n');
            string? lastSeg = null;
            double segDur = 5.0;
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var l = lines[i].Trim();
                if (lastSeg == null && l.StartsWith("http", StringComparison.OrdinalIgnoreCase)) lastSeg = l;
                else if (lastSeg != null && l.StartsWith("#EXTINF:", StringComparison.Ordinal))
                {
                    var comma = l.IndexOf(',');
                    if (comma > 8 && double.TryParse(l[8..comma], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dd) && dd > 0.5)
                        segDur = dd;
                    break;
                }
            }
            if (lastSeg != null)
            {
                var sqIdx = lastSeg.IndexOf("/sq/", StringComparison.Ordinal);
                if (sqIdx > 0)
                {
                    var sqEnd = lastSeg.IndexOf('/', sqIdx + 4);
                    if (sqEnd > sqIdx + 4 && long.TryParse(lastSeg[(sqIdx + 4)..sqEnd], out var latestSq) && latestSq > 6)
                    {
                        string prefix = lastSeg[..(sqIdx + 4)];
                        string suffix = lastSeg[sqEnd..];
                        // Expose up to 1 hour (720 * 5s) of DVR rewind window while keeping live edge current
                        long maxBack = Math.Min(latestSq, (long)Math.Round(3600.0 / segDur));
                        long firstSq = Math.Max(0, latestSq - maxBack);
                        if (d.FirstSq < 0)
                        {
                            // Quick probe once on initial load to avoid requesting expired segments on shorter streams
                            if (firstSq > 0)
                            {
                                using var hreq = new HttpRequestMessage(HttpMethod.Head, prefix + firstSq + suffix);
                                foreach (var (k, v) in d.Headers) hreq.Headers.TryAddWithoutValidation(k, v);
                                try
                                {
                                    using var hresp = await _http.SendAsync(hreq, HttpCompletionOption.ResponseHeadersRead, manifestCts.Token);
                                    if (!hresp.IsSuccessStatusCode) firstSq = Math.Max(0, latestSq - Math.Min(latestSq, 120));
                                }
                                catch { firstSq = Math.Max(0, latestSq - Math.Min(latestSq, 120)); }
                            }
                            d.FirstSq = firstSq;
                        }
                        else if (latestSq - d.FirstSq > maxBack + 60)
                        {
                            d.FirstSq = firstSq;
                        }
                        firstSq = Math.Max(d.FirstSq, 0);
                        var sb = new StringBuilder((int)((latestSq - firstSq + 4) * (prefix.Length + suffix.Length + 30)));
                        sb.Append("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:").Append((int)Math.Ceiling(segDur))
                          .Append("\n#EXT-X-MEDIA-SEQUENCE:").Append(firstSq).Append('\n');
                        string extinf = "#EXTINF:" + segDur.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + ",\n";
                        for (long sq = firstSq; sq <= latestSq; sq++)
                        {
                            sb.Append(extinf).Append(prefix).Append(sq).Append(suffix).Append('\n');
                        }
                        output = sb.ToString();
                    }
                }
            }
            var bytes = Encoding.UTF8.GetBytes(output);
            var hdr = $"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.apple.mpegurl\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n";
            await WriteAsync(net, hdr);
            await net.WriteAsync(bytes, ct);
        }
        catch (Exception ex)
        {
            Paths.Log("live dvr proxy: " + ex.Message);
            try { await WriteAsync(net, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); } catch { }
        }
    }

    public static int ItagOf(string url)
    {
        var i = url.IndexOf("itag=", StringComparison.Ordinal);
        if (i < 0) return 0;
        i += 5;
        int n = 0;
        while (i < url.Length && char.IsAsciiDigit(url[i])) n = n * 10 + (url[i++] - '0');
        return n;
    }

    private static bool TryReadQueryParam(string url, string paramPrefix, out ReadOnlySpan<char> value)
    {
        int i = url.IndexOf(paramPrefix, StringComparison.Ordinal);
        if (i < 0) { value = default; return false; }
        i += paramPrefix.Length;
        int end = url.IndexOf('&', i);
        value = end >= 0 ? url.AsSpan(i, end - i) : url.AsSpan(i);
        return value.Length > 0;
    }

    private static void ParseClenAndMime(string url, out long clen, out string? mime)
    {
        clen = 0;
        mime = null;
        if (TryReadQueryParam(url, "clen=", out var cs)) long.TryParse(cs, out clen);
        if (TryReadQueryParam(url, "mime=", out var ms)) mime = Uri.UnescapeDataString(ms.ToString()); // the span overload needs .NET 9; the helper project is net8
    }

    /// <summary>
    /// Registers (or refreshes the link of) a stream and returns the local URL mpv opens.
    /// With videoId the stream is cached on disk under videoId+itag, so a new link for the same stream continues the same file.
    /// </summary>
    public string Register(string url, long availableAtUnix, Dictionary<string, string> headers, int headBytes, string? videoId, bool fragile = false, bool unproven = false, Func<Task<(string Url, string? UA)?>>? relink = null)
    {
        Start();
        ParseClenAndMime(url, out var clen, out var mimeParsed);
        var itag = ItagOf(url);
        var key = videoId != null && itag > 0 && !fragile
            ? $"{videoId}.{itag}"
            : Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..20].ToLowerInvariant();
        var e = _entries.GetOrAdd(key, k => new Entry { Key = k });
        lock (e)
        {
            e.Url = url;
            e.AvailableAt = availableAtUnix > 0 ? DateTimeOffset.FromUnixTimeSeconds(availableAtUnix).UtcDateTime : DateTime.UtcNow;
            e.Headers = headers;
            e.HeadBytes = headBytes;
            e.Fragile = fragile;
            e.Retries = unproven ? 0 : 3;
            if (e.HeadTask is { IsCompleted: true } && !HeadReadyLocked(e)) { e.HeadTask = null; e.FirstChunkTcs = null; e.FirstChunkReady = 0; } // an earlier attempt failed: allow another
            if (fragile) e.Chunk = 1024 * 1024;
            if (relink != null) e.Relink = relink;
            // Same videoId.itag, different length: another file under the same format number (the original track after a
            // dub with AudioLanguage set, or the reverse). Writing it into the old cache file mixed two tracks: no disk
            // cache for this entry from here on.
            if (e.Cache != null && clen > 0 && e.Length > 0 && clen != e.Length)
            {
                Paths.Log($"proxy {key}: new link has another length ({e.Length} -> {clen}), not using the old cache file");
                e.Cache = null;
                e.NoCache = true;
            }
            if (clen > 0) e.Length = clen;
            if (mimeParsed is { } mime) e.Mime = mime;
            if (e.Cache == null && !e.NoCache && videoId != null && !fragile) e.Cache = MediaCache.Open(videoId, itag, e.Length, e.Mime);
            e.Touched = DateTime.UtcNow;
        }
        e.UrlReady.TrySetResult(true);
        Trim();
        return Local(key);
    }

    /// <summary>
    /// The quick link for a stream: good for its beginning only. The proper link for the same videoId+itag,
    /// registered later with Register, takes over in the same entry and the same cache file.
    /// </summary>
    public string RegisterStarter(string url, Dictionary<string, string> headers, int headBytes, string videoId)
    {
        Start();
        ParseClenAndMime(url, out var clen, out var mimeParsed);
        var itag = ItagOf(url);
        var key = $"{videoId}.{itag}";
        var e = _entries.GetOrAdd(key, k => new Entry { Key = k });
        lock (e)
        {
            e.StarterUrl = url;
            e.StarterHeaders = headers;
            e.StarterDead = false;
            if (e.HeadBytes == 0) e.HeadBytes = headBytes;
            if (e.Length <= 0 && clen > 0) e.Length = clen;
            if (mimeParsed is { } mime && e.Mime == "application/octet-stream") e.Mime = mime;
            if (e.Cache == null && !e.NoCache) e.Cache = MediaCache.Open(videoId, itag, e.Length, e.Mime);
            if (e.HeadTask is { IsCompleted: true } && !HeadReadyLocked(e)) { e.HeadTask = null; e.FirstChunkTcs = null; e.FirstChunkReady = 0; } // an earlier attempt failed: allow another
            e.Touched = DateTime.UtcNow;
        }
        Trim();
        return Local(key);
    }

    /// <summary>Drops everything known about a video: the next play starts from fresh links.</summary>
    public void Forget(string videoId)
    {
        foreach (var k in _entries.Keys.Where(k => k.StartsWith(videoId + ".", StringComparison.Ordinal)).ToList())
            _entries.TryRemove(k, out _);
    }

    /// <summary>Invalidates one stale itag entry (e.g. when YouTube re-encoded the stream with a new byte length).</summary>
    public void InvalidateItag(string videoId, int itag)
    {
        if (itag <= 0) return;
        if (_entries.TryRemove($"{videoId}.{itag}", out var e))
            e.Cache?.Invalidate();
    }

    /// <summary>
    /// Registers an external lossless FLAC stream (Monochrome / hifi-api) under the dedicated virtual itag (9999)
    /// so it streams through the local proxy and caches seamlessly to MediaCache on disk.
    /// Optionally seeds the already-downloaded initial head bytes (0..128KB) straight into MediaCache (0 extra round-trips).
    /// </summary>
    public string RegisterLossless(string url, string videoId, long knownLength = 0, string mime = "audio/flac", Dictionary<string, string>? headers = null, byte[]? initialHead = null)
    {
        Start();
        const int itag = LosslessResolver.LosslessItag;
        var key = $"{videoId}.{itag}";
        var e = _entries.GetOrAdd(key, k => new Entry { Key = k });
        lock (e)
        {
            e.Url = url;
            e.AvailableAt = DateTime.UtcNow;
            e.Headers = headers ?? new Dictionary<string, string> { ["User-Agent"] = "FluxTube/9.2" };
            e.HeadBytes = 128 * 1024;
            e.Fragile = false;
            e.External = true;
            e.Retries = 4;
            e.Chunk = 2 * 1024 * 1024;
            if (knownLength > 0) e.Length = knownLength;
            e.Mime = string.IsNullOrWhiteSpace(mime) ? "audio/flac" : mime;
            if (e.Cache == null && e.Length > 0) e.Cache = MediaCache.Open(videoId, itag, e.Length, e.Mime);
            if (initialHead is { Length: > 0 })
            {
                if (e.Cache != null && e.Cache.Covered(0) < initialHead.Length)
                    e.Cache.Write(0, initialHead);
                else if (e.Cache == null)
                    e.Head = initialHead;
            }
            e.Touched = DateTime.UtcNow;
        }
        e.UrlReady.TrySetResult(true);
        Trim();
        return Local(key);
    }

    /// <summary>
    /// Downloads the entire Lossless FLAC file into MediaCache in parallel (3 concurrent 1.5 MB workers)
    /// while YouTube audio plays uninterrupted. Reports 0..100% progress and returns true once 100% of bytes
    /// are safely on SSD so mpv's FLAC binary-search seek happens in &lt;1ms with ZERO video/audio stalls!
    /// </summary>
    public async Task<bool> DownloadFullToCacheAsync(string localUrl, Action<int>? onProgress, CancellationToken ct)
    {
        var key = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        if (!_entries.TryGetValue(key, out var e) || !e.External) return false;
        try
        {
            if (e.Length <= 0) await ProbeLengthAsync(e, ct).ConfigureAwait(false);
            var cache = e.Cache;
            if (cache == null || e.Length <= 0) return false;
            if (cache.Complete) { onProgress?.Invoke(100); return true; }

            Interlocked.Increment(ref cache.Users);
            try
            {
                const long chunkSize = 1536 * 1024; // 1.5 MB chunks across 3 parallel HTTP/2 streams
                var jobs = new ConcurrentQueue<(long From, long To)>();
                long pos = 0;
                while (pos < e.Length)
                {
                    var cov = cache.Covered(pos);
                    if (cov > 0) { pos += cov; continue; }
                    long to = Math.Min(e.Length - 1, pos + chunkSize - 1);
                    to = Math.Min(to, cache.NextStart(pos) - 1);
                    if (to < pos) { pos++; continue; }
                    jobs.Enqueue((pos, to));
                    pos = to + 1;
                }

                int lastPct = -1;
                void Report()
                {
                    int pct = (int)Math.Clamp(cache.Bytes * 100L / Math.Max(1, e.Length), 0, 99);
                    if (pct > Volatile.Read(ref lastPct))
                    {
                        Volatile.Write(ref lastPct, pct);
                        onProgress?.Invoke(pct);
                    }
                }
                Report();

                int workers = Math.Min(3, Math.Max(1, jobs.Count));
                var tasks = new Task[workers];
                for (int w = 0; w < workers; w++)
                {
                    tasks[w] = Task.Run(async () =>
                    {
                        while (!ct.IsCancellationRequested && jobs.TryDequeue(out var job))
                        {
                            for (int attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
                            {
                                try
                                {
                                    using var resp = await FetchAsync(e, job.From, job.To, ct, forceNewConnection: attempt > 0).ConfigureAwait(false);
                                    if (!resp.IsSuccessStatusCode) { await Task.Delay(350 * (attempt + 1), ct).ConfigureAwait(false); continue; }
                                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                                    if (bytes.Length == job.To - job.From + 1 || (job.To == e.Length - 1 && bytes.Length > 0))
                                    {
                                        cache.Write(job.From, bytes);
                                        Report();
                                        break;
                                    }
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                                catch { await Task.Delay(400 * (attempt + 1), ct).ConfigureAwait(false); }
                            }
                        }
                    }, ct);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
                if (cache.Complete)
                {
                    onProgress?.Invoke(100);
                    return true;
                }
                return false;
            }
            finally { Interlocked.Decrement(ref cache.Users); }
        }
        catch { return false; }
    }

    /// <summary>
    /// Progressively caches an active Lossless FLAC stream to MediaCache in the background after a short grace delay
    /// so it never competes with mpv's initial seek/playback buffer, then makes all future seeks instant from SSD.
    /// </summary>
    public void StartBackgroundDownload(string localUrl)
    {
        var key = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        if (!_entries.TryGetValue(key, out var e) || !e.External) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                await Task.Delay(1800, cts.Token).ConfigureAwait(false);
                if (e.Length <= 0) await ProbeLengthAsync(e, cts.Token).ConfigureAwait(false);
                var cache = e.Cache;
                if (cache == null || e.Length <= 0 || cache.Complete) return;
                Interlocked.Increment(ref cache.Users);
                try
                {
                    long pos = 0;
                    const long chunk = 2 * 1024 * 1024;
                    while (pos < e.Length && !cts.IsCancellationRequested)
                    {
                        var cov = cache.Covered(pos);
                        if (cov > 0) { pos += cov; continue; }
                        long to = Math.Min(e.Length - 1, pos + chunk - 1);
                        to = Math.Min(to, cache.NextStart(pos) - 1);
                        if (to < pos) { pos++; continue; }
                        using var resp = await FetchAsync(e, pos, to, cts.Token).ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode) break;
                        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                        if (bytes.Length == 0) break;
                        cache.Write(pos, bytes);
                        pos += bytes.Length;
                        await Task.Delay(120, cts.Token).ConfigureAwait(false); // yield bandwidth to active mpv reads
                    }
                }
                finally { Interlocked.Decrement(ref cache.Users); }
            }
            catch { }
        });
    }

    /// <summary>Does this look like the start of an mp4, webm, flac, wav, ogg or id3 media file?</summary>
    private static bool PlausibleStart(ReadOnlySpan<byte> b)
        => b.Length >= 12 && ((b[4] == (byte)'f' && b[5] == (byte)'t' && b[6] == (byte)'y' && b[7] == (byte)'p')
                              || (b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3)
                              || (b[0] == (byte)'f' && b[1] == (byte)'L' && b[2] == (byte)'a' && b[3] == (byte)'C')
                              || (b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F')
                              || (b[0] == (byte)'O' && b[1] == (byte)'g' && b[2] == (byte)'g' && b[3] == (byte)'S')
                              || (b[0] == (byte)'I' && b[1] == (byte)'D' && b[2] == (byte)'3'));

    /// <summary>Length of a registered stream, 0 when unknown: lets the caller check a new link is for the same bytes.</summary>
    public long LengthOf(string videoId, int itag) => _entries.TryGetValue($"{videoId}.{itag}", out var e) ? e.Length : 0;

    private static bool HeadReadyLocked(Entry e)
        => e.Head != null || (e.Cache != null && e.Cache.Covered(0) >= Math.Min(Math.Max(1, e.HeadBytes), Math.Max(1, e.Length)));

    /// <summary>A stream that is (partly) on disk: playable now, its link can be supplied later with Register.</summary>
    public string RegisterCached(CachedStream cs)
    {
        Start();
        var key = $"{cs.VideoId}.{cs.Itag}";
        var e = _entries.GetOrAdd(key, k => new Entry { Key = k });
        lock (e)
        {
            e.Cache ??= cs;
            e.Length = cs.Length;
            e.Mime = cs.Mime;
            e.Touched = DateTime.UtcNow;
        }
        return Local(key);
    }

    /// <summary>
    /// Aborts any in-flight speculative hover/viewport prefill downloads for other videos the instant the user clicks,
    /// freeing 100% of ISP downstream bandwidth and GGC sockets for the clicked video's Frame #1.
    /// </summary>
    public void CancelBackgroundPrefills(string keepVideoId)
    {
        foreach (var (key, val) in _entries)
        {
            if (val.External) continue;
            var dot = key.IndexOf('.');
            var vid = dot > 0 ? key[..dot] : key;
            if (vid == keepVideoId)
            {
                val.IsForeground = true;
                continue;
            }
            if (MediaCache.Pinned == vid || (MediaCache.IsActive?.Invoke(vid) ?? false)) continue;
            val.IsForeground = false;
            if (val.HeadTask is { IsCompleted: false })
            {
                try { val.PrefillCts?.Cancel(); } catch { }
            }
        }
    }

    /// <summary>Downloads the first bytes ahead of the click (streaming progressively into MediaCache so mpv can cut through on byte 16KB!).</summary>
    public Task PrefillAsync(string localUrl)
    {
        StartPrefillCore(localUrl, foreground: false, out var ht, out _);
        return ht;
    }

    /// <summary>
    /// For a video that will resume in the middle: puts the bytes at the resume point into the disk cache, so the click is
    /// served from disk like a start from the beginning. The byte offset comes from the stream's own index (WebM Cues or
    /// MP4 sidx), which sits in the head that is prefilled first. Returns the number of bytes cached at that point.
    /// </summary>
    public async Task<long> PrefillAtTimeAsync(string localUrl, double seconds, int bytes, CancellationToken ct = default)
    {
        var key = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        if (!_entries.TryGetValue(key, out var e)) return 0;
        var headTask = PrefillAsync(localUrl);
        var cache = e.Cache;
        if (cache == null) return 0;
        // the index sits in the first kilobytes: parse as soon as it is there instead of waiting for the whole head
        long off = 0, next = 0;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            int headLen = (int)Math.Min(cache.Covered(0), 512 * 1024);
            if (headLen >= 64)
            {
                var head = new byte[headLen];
                headLen = cache.Read(0, head);
                off = SeekOffset(head.AsSpan(0, headLen), seconds, out next);
                if (off > 0) break;
            }
            if (headTask.IsCompleted || waited.ElapsedMilliseconds > 8_000 || ct.IsCancellationRequested) return 0;
            await Task.WhenAny(headTask, Task.Delay(15, ct)).ConfigureAwait(false);
        }
        // several blocks in a row: one block can be under a second of low-motion video, and playback reads on right after it
        long to = off + Math.Max(bytes, next > off ? next - off : 0) - 1;
        if (e.Length > 0) to = Math.Min(to, e.Length - 1);
        long have = cache.Covered(off);
        if (have >= to - off + 1) return have;
        long from = off + have;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        e.RangeFill = (from, to, done.Task);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(10_000);
            using var resp = await FetchAsync(e, from, to, limit.Token).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.PartialContent) return 0;
            await using var body = await resp.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                long pos = from;
                int n;
                while (pos <= to && (n = await body.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, to - pos + 1)), limit.Token).ConfigureAwait(false)) > 0)
                {
                    cache.Write(pos, buf.AsSpan(0, n));
                    pos += n;
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
        }
        catch { }
        finally
        {
            done.TrySetResult();
            if (e.RangeFill is { } rf && rf.Done == done.Task) e.RangeFill = null;
        }
        return cache.Covered(off);
    }

    /// <summary>Byte offset of the keyframe cluster/subsegment that holds <paramref name="seconds"/>, from WebM Cues or an MP4 sidx in the head. 0 when unknown.</summary>
    internal static long SeekOffset(ReadOnlySpan<byte> head, double seconds, out long nextOffset)
    {
        nextOffset = 0;
        try
        {
            if (head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3) return WebmSeek(head, seconds, out nextOffset);
            if (head.Length >= 8 && head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p') return Mp4Seek(head, seconds, out nextOffset);
        }
        catch { }
        return 0;
    }

    private static bool EbmlId(ReadOnlySpan<byte> b, ref int p, out uint id)
    {
        id = 0;
        if (p >= b.Length) return false;
        byte f = b[p];
        int len = f >= 0x80 ? 1 : f >= 0x40 ? 2 : f >= 0x20 ? 3 : f >= 0x10 ? 4 : 0;
        if (len == 0 || p + len > b.Length) return false;
        for (int i = 0; i < len; i++) id = (id << 8) | b[p + i];
        p += len;
        return true;
    }

    private static bool EbmlSize(ReadOnlySpan<byte> b, ref int p, out long size)
    {
        size = 0;
        if (p >= b.Length) return false;
        byte f = b[p];
        int len = 1;
        while (len <= 8 && (f & (0x80 >> (len - 1))) == 0) len++;
        if (len > 8 || p + len > b.Length) return false;
        long v = f & (0xFF >> len);
        bool allOnes = v == (0xFF >> len);
        for (int i = 1; i < len; i++) { v = (v << 8) | b[p + i]; if (b[p + i] != 0xFF) allOnes = false; }
        p += len;
        size = allOnes ? -1 : v; // -1: unknown size (a live segment)
        return true;
    }

    private static long EbmlUInt(ReadOnlySpan<byte> b, int p, long size)
    {
        long v = 0;
        for (int i = 0; i < size && i < 8; i++) v = (v << 8) | b[p + i];
        return v;
    }

    private static long WebmSeek(ReadOnlySpan<byte> b, double seconds, out long nextOffset)
    {
        nextOffset = 0;
        int p = 0;
        if (!EbmlId(b, ref p, out var id) || id != 0x1A45DFA3 || !EbmlSize(b, ref p, out var sz) || sz < 0) return 0;
        p += (int)sz;
        if (!EbmlId(b, ref p, out id) || id != 0x18538067 || !EbmlSize(b, ref p, out _)) return 0;
        long segData = p;
        long scale = 1_000_000; // TimecodeScale default: 1 ms
        while (p < b.Length)
        {
            int at = p;
            if (!EbmlId(b, ref p, out id) || !EbmlSize(b, ref p, out sz) || sz < 0) return 0;
            if (id == 0x1F43B675) return 0; // a cluster before the cues: the index is not in the head
            if (id == 0x1549A966) // Info
            {
                int q = p, end = (int)Math.Min(b.Length, p + sz);
                while (q < end)
                {
                    if (!EbmlId(b, ref q, out var cid) || !EbmlSize(b, ref q, out var csz) || csz < 0) break;
                    if (cid == 0x2AD7B1 && q + csz <= b.Length) scale = EbmlUInt(b, q, csz);
                    q += (int)csz;
                }
            }
            else if (id == 0x1C53BB6B) // Cues
            {
                if (p + sz > b.Length) return 0;
                long best = 0, after = 0;
                double target = seconds * 1e9 / Math.Max(1, scale);
                int q = p, end = (int)(p + sz);
                while (q < end)
                {
                    if (!EbmlId(b, ref q, out var cid) || !EbmlSize(b, ref q, out var csz) || csz < 0) break;
                    int cpEnd = (int)(q + csz);
                    if (cid == 0xBB)
                    {
                        long time = -1, pos = -1;
                        int r = q;
                        while (r < cpEnd)
                        {
                            if (!EbmlId(b, ref r, out var eid) || !EbmlSize(b, ref r, out var esz) || esz < 0) break;
                            if (eid == 0xB3) time = EbmlUInt(b, r, esz);
                            else if (eid == 0xB7)
                            {
                                int t = r, tEnd = (int)(r + esz);
                                while (t < tEnd)
                                {
                                    if (!EbmlId(b, ref t, out var tid) || !EbmlSize(b, ref t, out var tsz) || tsz < 0) break;
                                    if (tid == 0xF1 && pos < 0) pos = EbmlUInt(b, t, tsz);
                                    t += (int)tsz;
                                }
                            }
                            r += (int)esz;
                        }
                        if (time >= 0 && pos >= 0)
                        {
                            if (time <= target) best = segData + pos;
                            else if (after == 0) after = segData + pos;
                        }
                    }
                    q = cpEnd;
                }
                nextOffset = after;
                return best;
            }
            p = at;
            if (!EbmlId(b, ref p, out _) || !EbmlSize(b, ref p, out sz)) return 0;
            p += (int)sz;
        }
        return 0;
    }

    private static long Mp4Seek(ReadOnlySpan<byte> b, double seconds, out long nextOffset)
    {
        nextOffset = 0;
        long p = 0;
        while (p + 8 <= b.Length)
        {
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b[(int)p..]);
            var type = b.Slice((int)p + 4, 4);
            int hdr = 8;
            if (size == 1)
            {
                if (p + 16 > b.Length) return 0;
                size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b[((int)p + 8)..]);
                hdr = 16;
            }
            if (size < hdr) return 0;
            if (type.SequenceEqual("moof"u8) || type.SequenceEqual("mdat"u8)) return 0; // media before the index
            if (type.SequenceEqual("sidx"u8))
            {
                if (p + size > b.Length) return 0;
                var x = b.Slice((int)p + hdr, (int)size - hdr);
                int version = x[0];
                int q = 4 + 4; // version+flags, reference_ID
                long timescale = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x[q..]); q += 4;
                long ept, first;
                if (version == 0)
                {
                    ept = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x[q..]); first = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x[(q + 4)..]); q += 8;
                }
                else
                {
                    ept = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(x[q..]); first = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(x[(q + 8)..]); q += 16;
                }
                q += 2;
                int count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(x[q..]); q += 2;
                if (timescale <= 0) return 0;
                long off = p + size + first;
                double t = (double)ept / timescale;
                for (int i = 0; i < count && q + 12 <= x.Length; i++, q += 12)
                {
                    uint refWord = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x[q..]);
                    long rsize = refWord & 0x7FFFFFFF;
                    double dur = (double)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(x[(q + 4)..]) / timescale;
                    if (seconds < t + dur)
                    {
                        nextOffset = off + rsize;
                        return off;
                    }
                    off += rsize;
                    t += dur;
                }
                return 0;
            }
            p += size;
        }
        return 0;
    }

    /// <summary>
    /// Cut-through fast start for foreground clicks: returns true as soon as HTTP 206 + the first 16 KB container header
    /// (`ftyp`/`EBML`/`OggS`) lands (~25-40 ms), while the background worker continues streaming the full initial GOP into cache!
    /// </summary>
    public async Task<bool> PrefillFirstPacketAsync(string localUrl, bool foreground = true)
    {
        var key = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        if (!_entries.TryGetValue(key, out var e)) return false;
        if (foreground) e.IsForeground = true;
        if (HeadReady(localUrl) || e.FirstChunkReady != 0) return true;
        StartPrefillCore(localUrl, foreground, out _, out var firstTcs);
        return firstTcs != null && await firstTcs.Task.ConfigureAwait(false);
    }

    private void StartPrefillCore(string localUrl, bool foreground, out Task headTask, out TaskCompletionSource<bool>? firstChunkTcs)
    {
        var key = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        if (!_entries.TryGetValue(key, out var e))
        {
            headTask = Task.CompletedTask;
            firstChunkTcs = null;
            return;
        }
        lock (e)
        {
            if (foreground) e.IsForeground = true;
            // If a prior background prefill was cancelled before getting 16KB, allow a clean fresh start
            if (e.HeadTask is { IsCompleted: true } && !HeadReadyLocked(e) && e.FirstChunkReady == 0)
            {
                e.HeadTask = null;
                e.FirstChunkTcs = null;
            }
            if (e.FirstChunkTcs == null)
            {
                e.FirstChunkTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (HeadReadyLocked(e) || e.FirstChunkReady != 0) e.FirstChunkTcs.TrySetResult(true);
            }
            var tcs = e.FirstChunkTcs;
            firstChunkTcs = tcs;
            headTask = e.HeadTask ??= Task.Run(async () =>
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                lock (e) e.PrefillCts = limit;
                var rbuf = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
                var hdrBuf = new byte[16];
                try
                {
                    if (e.Length <= 0) await ProbeLengthAsync(e, limit.Token).ConfigureAwait(false);
                    var want = Math.Min(e.HeadBytes, e.Length > 0 ? (int)Math.Min(e.Length, int.MaxValue) : e.HeadBytes);
                    if (e.Cache != null)
                    {
                        var have = e.Cache.Covered(0);
                        if (have >= want)
                        {
                            e.FirstChunkReady = 1;
                            tcs.TrySetResult(true);
                            return;
                        }
                        using var resp = await FetchAsync(e, have, want - 1, limit.Token, starterOnly: e.Url == null, fastHedge: true).ConfigureAwait(false);
                        if (resp.StatusCode != HttpStatusCode.PartialContent && have > 0)
                        {
                            tcs.TrySetResult(have >= 16);
                            return;
                        }
                        await using var stm = await resp.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                        long pos = have;
                        while (pos < want)
                        {
                            int n = await stm.ReadAsync(rbuf.AsMemory(0, (int)Math.Min(rbuf.Length, want - pos)), limit.Token).ConfigureAwait(false);
                            if (n <= 0) break;
                            e.Cache.Write(pos, rbuf.AsSpan(0, n));
                            pos += n;
                            if (e.FirstChunkReady == 0 && (pos >= 16 * 1024 || pos >= want))
                            {
                                if (pos >= 16 && e.Cache.Read(0, hdrBuf) == 16 && PlausibleStart(hdrBuf))
                                {
                                    e.FirstChunkReady = 1;
                                    tcs.TrySetResult(true);
                                }
                            }
                        }
                        tcs.TrySetResult(e.Cache.Covered(0) >= Math.Min(16 * 1024, want));
                    }
                    else
                    {
                        using var resp = await FetchAsync(e, 0, want - 1, limit.Token, starterOnly: e.Url == null, fastHedge: true).ConfigureAwait(false);
                        if (resp.StatusCode != HttpStatusCode.PartialContent) { tcs.TrySetResult(false); return; }
                        var bytes = await resp.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
                        if (bytes.Length <= want + 4096)
                        {
                            e.Head = bytes;
                            bool ok = bytes.Length >= 16 && PlausibleStart(bytes);
                            if (ok) e.FirstChunkReady = 1;
                            tcs.TrySetResult(ok);
                        }
                        else tcs.TrySetResult(false);
                    }
                }
                catch (OperationCanceledException) when (limit.IsCancellationRequested)
                {
                    lock (e)
                    {
                        if (!HeadReadyLocked(e) && e.FirstChunkReady == 0)
                        {
                            e.HeadTask = null;
                            e.FirstChunkTcs = null;
                        }
                    }
                    tcs.TrySetResult(e.FirstChunkReady != 0);
                }
                catch (Exception ex)
                {
                    tcs.TrySetResult(false);
                    if (!e.Fragile && e.Url != null && e.Retries > 0) Paths.LogVerbose("prefill: " + ex.Message);
                }
                finally
                {
                    lock (e) { if (ReferenceEquals(e.PrefillCts, limit)) e.PrefillCts = null; }
                    System.Buffers.ArrayPool<byte>.Shared.Return(rbuf);
                }
            });
        }
    }

    /// <summary>The link served its first bytes: from now on a refusal is worth retrying.</summary>
    public void Confirm(string localUrl)
    {
        if (_entries.TryGetValue(localUrl[(localUrl.LastIndexOf('/') + 1)..], out var e)) e.Retries = 3;
    }

    /// <summary>True when the first bytes are already here (disk or memory): a click will start without a network round trip.</summary>
    public bool HeadReady(string localUrl)
    {
        var key = localUrl[(localUrl.LastIndexOf('/') + 1)..];
        if (!_entries.TryGetValue(key, out var e)) return false;
        return e.Head != null || (e.Cache != null && e.Cache.Covered(0) >= Math.Min(Math.Max(1, e.HeadBytes), Math.Max(1, e.Length)));
    }

    private void Trim()
    {
        if (_entries.Count <= MaxEntries) return;
        var pinned = MediaCache.Pinned;
        var snap = _entries.Select(kv => (kv.Key, kv.Value, Touched: kv.Value.Touched)).OrderByDescending(x => x.Touched).Skip(MaxEntries);
        foreach (var (key, val, _) in snap)
        {
            // never what is playing, in background tabs, or being read right now
            var dot = key.IndexOf('.');
            var vid = dot > 0 ? key[..dot] : key;
            if ((pinned != null && vid == pinned) || (MediaCache.IsActive?.Invoke(vid) ?? false)) continue;
            if (val.Cache is { } cs && Volatile.Read(ref cs.Users) > 0) continue;
            _entries.TryRemove(key, out _);
        }
    }

    private volatile bool _stopped;

    public void Dispose()
    {
        _stopped = true;
        try { _listener?.Stop(); } catch { }
    }

    private async Task ProbeLengthAsync(Entry e, CancellationToken ct = default)
    {
        using var own = ct.CanBeCanceled ? null : new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var resp = await FetchAsync(e, 0, 0, own?.Token ?? ct, fastHedge: !e.External);
        long len = resp.Content.Headers.ContentRange?.Length ?? resp.Content.Headers.ContentLength ?? 0;
        if (len > 0)
        {
            e.Length = len;
            if (e.External && e.Cache == null)
            {
                var dot = e.Key.IndexOf('.');
                if (dot > 0 && int.TryParse(e.Key[(dot + 1)..], out var itag))
                    e.Cache = MediaCache.Open(e.Key[..dot], itag, len, e.Mime);
            }
        }
    }

    /// <summary>Sends and waits for response headers (tight timeout so dropped GGC sockets fail over fast instead of hanging 5.5s).</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage req, int timeoutMs, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeoutMs);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        // opening a connection (DNS, TCP, TLS) is several round trips on top of the answer: counted in, lines of 50-170 Mbit/s
        // were taken for slow ones and lost their prefetch
        var opened = new System.Runtime.CompilerServices.StrongBox<bool>();
        req.Options.Set(OpenedKey, opened);
        try
        {
            var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!Volatile.Read(ref opened.Value)) NetProfile.ObserveLatency(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            return resp;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            NetProfile.ObserveLatency(timeoutMs); // no answer within the limit counts as a very slow answer
            throw new HttpRequestException("googlevideo did not answer");
        }
    }

    private static HttpRequestMessage BuildRangeRequest(string url, Dictionary<string, string> headers, long from, long to, bool http11, bool closeConn = false)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);
        if (http11 || closeConn)
        {
            if (closeConn) req.Headers.ConnectionClose = true;
            req.Version = HttpVersion.Version11;
            req.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
        return req;
    }

    /// <summary>
    /// Happy-Eyeballs hedged GGC sender for initial chunks: sends on the fast pooled HTTP/2 client immediately,
    /// and if a GGC node / TSPU flow stays silent past 600ms, races a fresh parallel HTTP/1.1 / TLS-sliced socket
    /// so blackholed GGC nodes recover in ~700ms instead of stalling 5.5-7.2 seconds!
    /// </summary>
    private async Task<HttpResponseMessage> SendHedgedAsync(string url, Dictionary<string, string> headers, long from, long to, bool allowHedge, bool forceNewConnection, CancellationToken ct)
    {
        bool slow = NetProfile.Slow;
        NoteLinkFamily(url);
        if (!allowHedge || forceNewConnection)
        {
            int tmo = slow ? 9_000 : 3_600;
            return await SendAsync(forceNewConnection ? GetHedgeClient() : _http, BuildRangeRequest(url, headers, from, to, http11: forceNewConnection, closeConn: forceNewConnection), tmo, ct).ConfigureAwait(false);
        }

        using var leg1Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var leg1 = SendAsync(_http, BuildRangeRequest(url, headers, from, to, http11: false), slow ? 6_500 : 2_600, leg1Cts.Token);
        _ = leg1.ContinueWith(static t => { if (t.IsFaulted) NoteDirectFailure(); }, TaskContinuationOptions.ExecuteSynchronously);
        int hedgeDelayMs = NetProfile.HedgeDelayMs(slow ? 1_300 : 600);

        var firstOrDelay = await Task.WhenAny(leg1, Task.Delay(hedgeDelayMs, ct)).ConfigureAwait(false);
        if (firstOrDelay == leg1 && leg1.IsCompletedSuccessfully)
            return leg1.Result;

        // Primary GGC socket stalled >600ms or faulted -> launch parallel hedge on fresh HTTP/1.1 / local TLS-slicer!
        using var leg2Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var leg2 = SendAsync(GetHedgeClient(), BuildRangeRequest(url, headers, from, to, http11: true), slow ? 7_500 : 3_200, leg2Cts.Token);

        static void DisposeLater(Task<HttpResponseMessage> loser)
            => _ = loser.ContinueWith(static t => { if (t.IsCompletedSuccessfully) try { t.Result.Dispose(); } catch { } }, TaskContinuationOptions.ExecuteSynchronously);

        if (leg1.IsCompleted) // leg1 finished before the hedge started
        {
            // It may have succeeded in the moment between the delay and this check: use it (it used to be taken for
            // a failure and its response, body unread, was never disposed: an HTTP/2 stream left open).
            if (leg1.IsCompletedSuccessfully)
            {
                leg2Cts.Cancel();
                DisposeLater(leg2);
                return leg1.Result;
            }
            _ = leg1.Exception;
            return await leg2.ConfigureAwait(false);
        }

        var winner = await Task.WhenAny(leg1, leg2).ConfigureAwait(false);
        var other = winner == leg1 ? leg2 : leg1;
        var otherCts = winner == leg1 ? leg2Cts : leg1Cts;
        if (winner.IsCompletedSuccessfully && winner.Result.IsSuccessStatusCode)
        {
            otherCts.Cancel();
            DisposeLater(other);
            return winner.Result;
        }
        if (winner.IsCompletedSuccessfully)
        {
            // e.g. HTTP 403/503 on leg1: wait for the other leg, and if that fails return winner's response code
            try
            {
                var alt = await other.ConfigureAwait(false);
                if (alt.IsSuccessStatusCode) { winner.Result.Dispose(); return alt; }
                alt.Dispose();
            }
            catch { }
            return winner.Result;
        }
        _ = winner.Exception;
        return await other.ConfigureAwait(false);
    }

    private static readonly ConcurrentDictionary<string, Task<bool>> _refreshing = new();

    /// <summary>
    /// The link stopped working or stalled in the middle of a video: ask for a fresh link for the same
    /// formats (QuickStream first, yt-dlp Resolver fallback). Deduplicated per videoId so audio + video sockets share one refresh.
    /// </summary>
    private static Task<bool> RefreshLinkAsync(Entry e, bool force = false, bool preferResolver = false)
    {
        if (e.External) return Task.FromResult(false);
        if (e.Relink is { } relink) return RelinkAsync(e, relink, force);
        var dot = e.Key.IndexOf('.');
        if (dot != 11) return Task.FromResult(false);
        var id = e.Key[..dot];

        if (_refreshing.TryGetValue(id, out var inflight))
        {
            Paths.LogVerbose($"[CONFLICT][Proxy] {e.Key}: joined in-flight link refresh for {id}");
            return inflight;
        }

        var cooldown = force ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(25);
        string? old;
        lock (e)
        {
            // (the quick way gave another refused link: yt-dlp is the next step, not a repeat to be held back)
            if (DateTime.UtcNow - e.RefreshedAt < cooldown && !(preferResolver && e.RefreshedQuick)) return Task.FromResult(false);
            e.RefreshedAt = DateTime.UtcNow;
            e.RefreshedQuick = false;
            old = e.Url;
        }

        var known = Db.CacheVideo(id);
        int vitag = known?.Vitag ?? (int.TryParse(e.Key[(dot + 1)..], out var parsedItag) ? parsedItag : 0);
        int aitag = known?.Aitag ?? 0;
        if (vitag <= 0) return Task.FromResult(false);

        return _refreshing.GetOrAdd(id, k => Task.Run(async () =>
        {
            try
            {
                StreamInfo? s = null;
                Resolver.Instance.ForgetLinks(id); // its remembered copy is this same dead link
                if (!preferResolver && e.AuthFails < 2 && !QuickStream.IsBlocked)
                {
                    QuickStream.Forget(id);
                    e.RefreshedQuick = true;
                    try { s = await QuickStream.GetExactAsync(id, vitag, aitag).WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
                    catch { }
                }
                if (s == null || e.Url == old)
                {
                    e.RefreshedQuick = false;
                    try { s = await Resolver.Instance.GetExactAsync(id, vitag, aitag).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false); }
                    catch { }
                }
                bool got = s != null && e.Url != old;
                Paths.Log($"proxy {e.Key}: link refreshed -> {(got ? "new link ok" : "no new link")}");
                return got;
            }
            catch (Exception ex)
            {
                Paths.Log($"proxy {e.Key}: link refresh failed: {ex.Message}");
                return false;
            }
            finally
            {
                _refreshing.TryRemove(k, out _);
            }
        }));
    }

    /// <summary>
    /// Fresh link through the entry's own refresher. A dubbed track is keyed by a hash of its link, so the videoId.itag
    /// path above refused it: on a 403 or a stall the video played on with no sound at all.
    /// </summary>
    private static Task<bool> RelinkAsync(Entry e, Func<Task<(string Url, string? UA)?>> relink, bool force)
    {
        if (_refreshing.TryGetValue(e.Key, out var inflight)) return inflight;
        var cooldown = force ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(25);
        string? old;
        lock (e)
        {
            if (DateTime.UtcNow - e.RefreshedAt < cooldown) return Task.FromResult(false);
            e.RefreshedAt = DateTime.UtcNow;
            old = e.Url;
        }
        return _refreshing.GetOrAdd(e.Key, k => Task.Run(async () =>
        {
            try
            {
                var r = await relink().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                var fresh = r?.Url;
                bool got = !string.IsNullOrEmpty(fresh) && fresh != old;
                if (got)
                {
                    ParseClenAndMime(fresh!, out var clen, out _);
                    lock (e)
                    {
                        e.Url = fresh;
                        // the new link comes from another client: googlevideo checks the User-Agent against its c=
                        if (!string.IsNullOrEmpty(r!.Value.UA)) e.Headers = new Dictionary<string, string>(e.Headers) { ["User-Agent"] = r.Value.UA! };
                        e.AvailableAt = DateTime.UtcNow;
                        if (clen > 0) e.Length = clen;
                        e.Touched = DateTime.UtcNow;
                    }
                }
                Paths.Log($"proxy {e.Key}: own relink -> {(got ? "new link ok" : "no new link")}");
                return got;
            }
            catch (Exception ex)
            {
                Paths.Log($"proxy {e.Key}: own relink failed: {ex.Message}");
                return false;
            }
            finally { _refreshing.TryRemove(k, out _); }
        }));
    }

    private async Task<HttpResponseMessage> FetchAsync(Entry e, long from, long to, CancellationToken ct, bool starterOnly = false, bool mayRefresh = false, bool forceNewConnection = false, bool fastHedge = false)
    {
        bool hedge = !e.External && (fastHedge || from == 0 || (e.Length > 0 && from >= e.Length - 131_072));
        // until the proper link exists and is allowed to be used, the quick link serves the beginning
        if ((e.Url == null || DateTime.UtcNow < e.AvailableAt) && e.StarterUrl != null && !e.StarterDead)
        {
            var sresp = await SendHedgedAsync(e.StarterUrl, e.StarterHeaders, from, to, allowHedge: hedge, forceNewConnection: false, ct).ConfigureAwait(false);
            if (sresp.IsSuccessStatusCode) return sresp;
            int scode = (int)sresp.StatusCode;
            sresp.Dispose();
            // past the free beginning (a refusal): from here on only the proper link works. A busy answer (429/5xx) is
            // not that, and used to kill the quick link for good.
            if (scode is 401 or 403 or 404 or 410 || !(scode == 429 || scode >= 500) || e.Url != null) e.StarterDead = true;
            else
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                var again = await SendHedgedAsync(e.StarterUrl, e.StarterHeaders, from, to, allowHedge: false, forceNewConnection: true, ct).ConfigureAwait(false);
                if (again.IsSuccessStatusCode) return again;
                again.Dispose();
                e.StarterDead = true;
            }
        }
        if (e.Url == null && starterOnly) throw new HttpRequestException("quick link refused");
        // a stream may be playing (from the quick link or from disk) before its proper link exists
        if (e.Url == null) await e.UrlReady.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
        var wait = e.AvailableAt - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait + TimeSpan.FromMilliseconds(40), ct);
        int refreshes = 0; // two fresh links refused in a row: give up and let the player start over, instead of asking for ever
        for (int attempt = 0; ; attempt++)
        {
            var resp = await SendHedgedAsync(e.Url!, e.Headers, from, to, allowHedge: hedge && attempt == 0, forceNewConnection: forceNewConnection || attempt > 0, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) { e.AuthFails = 0; return resp; }
            var code = (int)resp.StatusCode;
            resp.Dispose();
            if (code is 401 or 403) e.AuthFails++;
            if (e.Fragile || attempt >= e.Retries || code is not (401 or 403 or 404 or 410 or 429 or 500 or 502 or 503))
            {
                if (code is (401 or 403 or 404 or 410 or 429 or 503) && mayRefresh && !e.Fragile && refreshes < 2 && await RefreshLinkAsync(e, force: code is 401 or 403, preferResolver: e.AuthFails >= 2)) { refreshes++; attempt = -1; continue; }
                throw new HttpRequestException($"googlevideo {code}");
            }
            if (code is (401 or 403 or 410) && mayRefresh && !e.Fragile && (code is 401 or 403 || attempt == 1) && refreshes < 2 && await RefreshLinkAsync(e, force: code is 401 or 403, preferResolver: e.AuthFails >= 2)) { refreshes++; attempt = -1; continue; }
            await Task.Delay(180 * (attempt + 1), ct);
        }
    }

    // ---------------- tiny HTTP/1.1 server for mpv ----------------

    private async Task AcceptLoop()
    {
        while (true)
        {
            TcpClient c;
            try { c = await _listener!.AcceptTcpClientAsync(); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { return; } // listener stopped
            catch (SocketException) when (_stopped) { return; } // listener stopped while waiting (app exit)
            catch (Exception ex)
            {
                // One failed accept (a client that reset before it was accepted, a moment without buffers) used to end the
                // loop: the proxy stayed deaf and every video failed until the app was restarted.
                Paths.Log("proxy accept failed, still listening: " + ex.Message);
                await Task.Delay(50);
                continue;
            }
            _ = Task.Run(() => ServeAsync(c));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        var net = client.GetStream();
        using var cts = new CancellationTokenSource();
        CachedStream? user = null;
        Entry? served = null;
        int mySeq = 0;
        bool isProbe = false;
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            var (method, rawPath, range) = await ReadRequestAsync(net);
            isProbe = rawPath.Contains("probe=1", StringComparison.Ordinal);
            int qIdx = rawPath.IndexOf('?');
            var path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;
            if (path.StartsWith("/dvr/", StringComparison.Ordinal) && path.EndsWith(".m3u8", StringComparison.Ordinal))
            {
                await ServeLiveDvrAsync(net, path[5..^5], cts.Token);
                return;
            }
            var key = path.TrimStart('/');
            if (!_entries.TryGetValue(key, out var e)) { await WriteAsync(net, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); return; }
            e.Touched = DateTime.UtcNow;
            if (e.Length <= 0) await ProbeLengthAsync(e);

            long start = 0, end = e.Length - 1;
            if (range is { } r)
            {
                start = r.from;
                if (r.to is { } t && t < end) end = t;
            }
            if (start >= e.Length)
            {
                await WriteAsync(net, $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{e.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                return;
            }
            var status = range != null ? "206 Partial Content" : "200 OK";
            var head = $"HTTP/1.1 {status}\r\nContent-Type: {e.Mime}\r\nAccept-Ranges: bytes\r\nContent-Length: {end - start + 1}\r\n" +
                       (range != null ? $"Content-Range: bytes {start}-{end}/{e.Length}\r\n" : "") + "Connection: close\r\n\r\n";
            await WriteAsync(net, head);
            if (method == "HEAD") return;

            var cache = e.Cache;
            if (cache != null) { Interlocked.Increment(ref cache.Users); user = cache; mySeq = isProbe ? -1 : Interlocked.Increment(ref cache.ServeSeq); }
            else mySeq = isProbe ? -1 : Interlocked.Increment(ref e.ServeSeq);
            served = e;
            // a cached file that does not begin like a media file would make the player say "unrecognized file format"
            if (start == 0 && cache != null && cache.Covered(0) >= 16)
            {
                Span<byte> hdr = stackalloc byte[16];
                if (cache.Read(0, hdr) == 16 && !PlausibleStart(hdr))
                {
                    Paths.LogConflict("Proxy", $"{key}: cached start is not media data, invalidating cache");
                    cache.Invalidate();
                }
            }
            var pos = start;

            // Cut-through join: if a prefill is in flight for e.Head (non-disk), wait for it; for disk-backed e.Cache,
            // stream progressively as each 64 KB prefill read lands without blocking mpv on the full 512 KB!
            if (cache == null && pos < e.HeadBytes && e.HeadTask is { IsCompleted: false } htMem && e.Head == null)
            {
                try { await htMem.WaitAsync(TimeSpan.FromSeconds(12), cts.Token); }
                catch (TimeoutException) { }
            }

            if (cache == null && e.Head is { } mem && pos < mem.Length)
            {
                var n = (int)Math.Min(mem.Length - pos, end - pos + 1);
                await net.WriteAsync(mem.AsMemory((int)pos, n), cts.Token);
                pos += n;
            }

            var first = true;
            var stalls = 0;
            int urlWaitTimeouts = 0; // 45 s waits for a proper link that has not come
            var upstreamErrors = 0;
            long adaptiveChunk = NetProfile.Slow ? 256 * 1024 : Math.Min(e.Chunk, 1536 * 1024);
            while (pos <= end)
            {
                // 0. If PrefillAsync is actively streaming into cache right at `pos`, follow behind its write cursor instead of opening a duplicate socket!
                if (cache != null && pos < e.HeadBytes && cache.Covered(pos) == 0 && e.HeadTask is { IsCompleted: false } htDisk)
                {
                    int spins = 0;
                    while (cache.Covered(pos) == 0 && !htDisk.IsCompleted && spins++ < 250)
                        await Task.WhenAny(htDisk, Task.Delay(6, cts.Token));
                }
                // 0b. the same for a block being cached at the resume point
                if (cache != null && cache.Covered(pos) == 0 && e.RangeFill is { } rfill && !rfill.Done.IsCompleted && pos >= rfill.From && pos <= rfill.To)
                {
                    int spins = 0;
                    while (cache.Covered(pos) == 0 && !rfill.Done.IsCompleted && spins++ < 500)
                        await Task.WhenAny(rfill.Done, Task.Delay(6, cts.Token));
                }
                // 1. whatever the disk has
                var have = cache?.Covered(pos) ?? 0;
                if (have > 0)
                {
                    var n = (int)Math.Min(Math.Min(have, end - pos + 1), buf.Length);
                    n = cache!.Read(pos, buf.AsSpan(0, n));
                    if (n <= 0) break;
                    await net.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    pos += n;
                    continue;
                }
                // 2. adaptive chunk sizing: tiny 256 KB first chunk on mid-stream seeks for instant keyframe TTFB, full 1.5 MB stream on start=0 so 4K60 keyframes never pay 4 sequential RTTs!
                long maxChunk = NetProfile.Slow ? Math.Min(e.Chunk, 1024 * 1024) : e.Chunk;
                bool opening = first; // the first bytes after a seek are waited for: a silent server gets a second request beside it, as at a start
                var size = first ? Math.Min(maxChunk, (start > 0 || NetProfile.Slow) ? 256 * 1024 : 1536 * 1024) : Math.Clamp(adaptiveChunk, 256 * 1024, maxChunk);
                first = false;
                var to = Math.Min(end, pos + size - 1);
                if (cache != null) to = Math.Min(to, cache.NextStart(pos) - 1);

                var before = pos;
                long readTicks = 0; // upstream read time only: time blocked on mpv's full buffer is not network speed
                bool upstreamFailed = false;
                try
                {
                    using var resp = await FetchAsync(e, pos, to, cts.Token, mayRefresh: true, forceNewConnection: upstreamErrors > 0, fastHedge: opening);
                    // an answer that ignores the range would put the wrong bytes at this position, in the file and in the player
                    if (resp.StatusCode != HttpStatusCode.PartialContent && pos != 0) throw new HttpRequestException($"range ignored ({(int)resp.StatusCode})");
                    await using var body = await resp.Content.ReadAsStreamAsync(cts.Token);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    int idleTimeoutMs = e.External ? 14_000 : (NetProfile.Slow ? 10_000 : 6_000);
                    while (pos <= to)
                    {
                        int n;
                        idle.CancelAfter(idleTimeoutMs);
                        long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        try { n = await body.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, to - pos + 1)), idle.Token); }
                        catch (OperationCanceledException) when (!cts.IsCancellationRequested) { upstreamFailed = true; break; }
                        catch (Exception ex) when (ex is IOException or SocketException or HttpRequestException)
                        {
                            // Upstream TCP reset/drop MUST be retried here — never let it kill mpv's local socket!
                            Paths.Log($"proxy {key}: upstream read reset at {pos}, retrying ({ex.Message})");
                            upstreamFailed = true;
                            break;
                        }
                        // the idle timer guards the upstream read only; left armed it fires while mpv's buffer is full and kills a healthy response
                        idle.CancelAfter(Timeout.Infinite);
                        readTicks += System.Diagnostics.Stopwatch.GetTimestamp() - readStart;
                        if (n <= 0) break;
                        try { cache?.Write(pos, buf.AsSpan(0, n)); }
                        catch (IOException) { /* disk full or evicted: keep streaming cleanly without caching */ }
                        pos += n;
                        // Downstream write to mpv: IOException here means mpv closed the socket (seek/stop/switch Short) —
                        // exit immediately instead of falling into the upstream retry catch!
                        try { await net.WriteAsync(buf.AsMemory(0, n), cts.Token); }
                        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                        {
                            return;
                        }
                    }
                }
                catch (Exception ex) when (!cts.IsCancellationRequested && ex is HttpRequestException or IOException or SocketException or TimeoutException)
                {
                    if (upstreamErrors < 3) Paths.Log($"proxy {key}: upstream error at {pos}, retrying ({ex.Message})");
                    upstreamFailed = true;
                    // 45 s went by and the proper link for the uncached part never came. Six such rounds were about
                    // 4.5 minutes of a frozen or silent video before anyone recovered: give up now, the player reloads.
                    // The second wait, not the first: yt-dlp.exe (no Python server) may legitimately take up to 60 s.
                    if (ex is TimeoutException && e.Url == null && ++urlWaitTimeouts >= 2)
                        throw new HttpRequestException("the link for the rest of the stream never came");
                }

                if (pos > before)
                {
                    long elapsedMs = Math.Max(1, readTicks * 1000 / System.Diagnostics.Stopwatch.Frequency);
                    long gotBytes = pos - before;
                    Interlocked.Add(ref _sessionBytes, gotBytes);
                    if (!isProbe && MediaCache.Pinned is { Length: > 0 } cur && e.Key.StartsWith(cur, StringComparison.Ordinal)) Interlocked.Add(ref _currentBytes, gotBytes);
                    long bps = gotBytes * 1000L / elapsedMs;
                    ObserveThroughput(gotBytes, elapsedMs);
                    if (bps >= 2_500_000) adaptiveChunk = Math.Min(maxChunk, adaptiveChunk * 2);
                    else if (bps < 600_000) adaptiveChunk = Math.Max(256 * 1024, adaptiveChunk / 2);
                    stalls = 0;
                    // Some bytes came, then the connection went silent or broke: the next fetch must not go back to the
                    // same pooled HTTP/2 connection (that cost a second idle timeout before a fresh socket).
                    upstreamErrors = upstreamFailed ? 1 : 0;
                }
                else
                {
                    upstreamErrors++;
                    stalls++;
                    adaptiveChunk = 256 * 1024;
                    if (stalls >= 2) DpiBypass.ReportNetworkFailure();
                    if (stalls >= 2 && !e.Fragile)
                    {
                        bool refreshed = await RefreshLinkAsync(e, force: stalls >= 3 || e.AuthFails >= 2, preferResolver: e.AuthFails >= 2);
                        // Stop hammering a dead 401/403 link when refresh failed — let PlaybackTracker switch to full yt-dlp cleanly!
                        if (!refreshed && e.AuthFails >= 3)
                            throw new HttpRequestException("upstream auth failed after refresh");
                    }
                    if (stalls > 5) throw new HttpRequestException("upstream gives no data after retries");
                    if (upstreamFailed || stalls > 1)
                        await Task.Delay(Math.Min(1200, 250 * stalls), cts.Token);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // mpv closed the connection (seek or stop)
        }
        catch (HttpRequestException ex)
        {
            Paths.LogError("Proxy", $"request failed ({(user != null ? $"{user.VideoId}.{user.Itag}" : "untracked")}): {ex.Message}");
            // Notify PlaybackTracker if a non-external YouTube stream died mid-playback (prevents frozen/black video while --audio-file continues!)
            // A connection mpv already replaced (seek, sponsor skip) is not the stream dying: reporting it reloaded the
            // video right after the jump.
            bool orphaned = served != null && Volatile.Read(ref (user != null ? ref user.ServeSeq : ref served.ServeSeq)) != mySeq;
            if (orphaned && !isProbe) Paths.Log($"proxy {served!.Key}: an old connection failed after a newer one opened, not reloading");
            // (also with the disk cache off, or without room for it: such a video used to stay frozen)
            if (served is { External: false } dead && !isProbe && !orphaned && dead.Key.IndexOf('.') == 11
                && int.TryParse(dead.Key.AsSpan(12), out var deadItag) && deadItag != LosslessResolver.LosslessItag)
                StreamDied?.Invoke(dead.Key, ex.Message);
        }
        catch (Exception ex) { Paths.LogError("Proxy", "unexpected serve error", ex); }
        finally
        {
            cts.Cancel();
            if (user != null) Interlocked.Decrement(ref user.Users);
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static async Task<(string method, string path, (long from, long? to)? range)> ReadRequestAsync(NetworkStream net)
    {
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(8192);
        int len = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (true)
            {
                var n = await net.ReadAsync(buf.AsMemory(len, 8192 - len), timeout.Token);
                if (n == 0) throw new IOException("closed");
                len += n;
                var text = Encoding.ASCII.GetString(buf, 0, len);
                var endIdx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (endIdx < 0) { if (len == 8192) throw new IOException("header too big"); continue; }
                var lines = text[..endIdx].Split("\r\n");
                var first = lines[0].Split(' ');
                (long, long?)? range = null;
                foreach (var l in lines.Skip(1))
                {
                    if (!l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                    var v = l[6..].Trim();
                    if (!v.StartsWith("bytes=")) continue;
                    var parts = v[6..].Split('-');
                    if (long.TryParse(parts[0], out var a))
                        range = (a, parts.Length > 1 && long.TryParse(parts[1], out var b) ? b : null);
                }
                return (first[0], first.Length > 1 ? first[1] : "/", range);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static Task WriteAsync(NetworkStream net, string s) => net.WriteAsync(Encoding.ASCII.GetBytes(s)).AsTask();
}
