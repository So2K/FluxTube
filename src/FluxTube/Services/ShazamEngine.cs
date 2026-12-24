using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using FluxTube.Player;

namespace FluxTube.Services;

/// <summary>
/// Official Shazam Browser Extension (`sigx.wasm` + `match_extensionv2`) + Stereo Mid/Side Voice-Cancelled Recognition Engine:
/// - Primary engine: exact Apple/Shazam WebAssembly fingerprinter (`Assets/shazam/sigx.wasm` + `sigx.js` via warm `deno`/`node` stdio worker,
///   auto-stopping after 90s idle so idle RAM cost is 0 MB) paired with `https://www.shazam.com/services/webrec/match_extensionv2`.
/// - Automatic Stereo Mid/Side Vocal Cancellation: decodes 44.1 kHz stereo float32 once; tests standard Mid `(L+R)/2` first,
///   and when speech/commentary masks quiet background music, automatically extracts `Side = (L-R)/2` with 150ms dynamic AGC
///   (cancelling center-panned YouTuber voiceovers by 30–50 dB so quiet vlog OSTs are caught reliably!).
/// - Universal fallback: pure C# 2048-point Radix-2 FFT `.sig` encoder + `amp.shazam.com` (`US` catalog) if no JS runtime is present.
/// </summary>
public static class ShazamEngine
{
    public sealed record RecognizedTrack(
        string Key,
        string Title,
        string Artist,
        string? Album,
        string? Year,
        string? Genre,
        string? CoverUrl,
        string? ShazamUrl,
        double FirstSeenSec,
        double LastSeenSec)
    {
        public string SearchQuery => $"{Artist} - {Title}";
        /// <summary>Shazam's time skew of the match (0 = same speed as the catalog recording).</summary>
        public double TimeSkew { get; init; }
        /// <summary>How many times Shazam users tagged this track: random look-alike matches are obscure uploads.</summary>
        public long TagCount { get; init; }
        /// <summary>The track is in the Apple Music catalog (numeric id), not only a user upload.</summary>
        public bool Catalog { get; init; }
        /// <summary>Playback-speed factor the audio was corrected by before the match (1 = as heard).</summary>
        public double SpeedFix { get; init; } = 1.0;
        /// <summary>The correction was tempo only (pitch kept), not pitch and speed together.</summary>
        public bool TempoOnly { get; init; }
        /// <summary>For a pitch-and-tempo combination: the tempo part applied after the pitch part (1 = none).</summary>
        public double ThenTempo { get; init; } = 1.0;
        /// <summary>In a scan: how many probes found this track.</summary>
        public int Seen { get; init; } = 1;
        /// <summary>Where the answer comes from when not from the fingerprint: the video's own music data (null = heard).</summary>
        public KnownMusic.From? KnownFrom { get; init; }
        /// <summary>The fingerprint's answer is also a song the video is known to contain.</summary>
        public bool KnownConfirmed { get; init; }
    }

    /// <summary>A song the video is known to contain, shown as an answer when the fingerprint found nothing.</summary>
    public static RecognizedTrack FromKnown(KnownMusic.Track k, double atSec) =>
        new("known:" + KnownMusic.Bare(k.Artist + " " + k.Title), k.Title, k.Artist, null, null, null,
            k.SongVideoId is { Length: 11 } id ? $"https://i.ytimg.com/vi/{id}/mqdefault.jpg" : null, null, atSec, atSec)
        { KnownFrom = k.Source, Catalog = k.Source == KnownMusic.From.YouTube };

    /// <summary>The one song the video is known to contain, if there is exactly one (YouTube's own list first).</summary>
    private static KnownMusic.Track? SingleKnown(IReadOnlyList<KnownMusic.Track>? known)
    {
        if (known == null) return null;
        // YouTube's own list only: a lone description line may be anything ("Music: link below")
        var yt = known.Where(k => k.Source == KnownMusic.From.YouTube).ToList();
        return yt.Count == 1 ? yt[0] : null;
    }

    private static RecognizedTrack? WithKnown(RecognizedTrack? h, IReadOnlyList<KnownMusic.Track>? known) =>
        h != null && KnownMusic.Match(known, h.Title, h.Artist) != null ? h with { KnownConfirmed = true } : null;

    public const int SampleRate44k = 44100;
    private const int SampleRate16k = 16000;
    private const int FftSize = 2048;
    private const int Bins = 1025; // FftSize / 2 + 1
    private const int RingFrames = 256;
    private const string DataUriPrefix = "data:audio/vnd.shazam.sig;base64,";
    private const string ExtensionMatchUrl = "https://www.shazam.com/services/webrec/match_extensionv2";
    private const string ExtensionOrigin = "chrome-extension://mmioliijnhnoblpgimnlajmefafdfilb";
    private const string ChromeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly string SessionInid = Guid.NewGuid().ToString();
    private static readonly ConcurrentDictionary<string, (string? Album, string? Year, string? Genre)> ItunesMetaCache = new();

    private static readonly double[] Hanning = BuildHanning();
    private static readonly int[] BitRev = BuildBitRev();
    private static readonly double[] TwiddleCos = BuildTwiddle(cos: true);
    private static readonly double[] TwiddleSin = BuildTwiddle(cos: false);
    private static readonly uint[] CrcTable = BuildCrc32Table();

    private static readonly int[] FreqNeighborOffsets = [-10, -7, -4, -3, 1, 2, 5, 8];
    private static readonly int[] TimeNeighborOffsets = [-53, -45, 165, 172, 179, 186, 193, 200, 214, 221, 228, 235, 242, 249];

    private static readonly string[] FallbackUserAgents =
    [
        "Dalvik/2.1.0 (Linux; U; Android 13; Pixel 7 Build/TQ3A.230805.001)",
        "Shazam/15.36.0 (iPhone; iOS 17.4; Scale/3.00)",
        "Dalvik/2.1.0 (Linux; U; Android 14; SM-S918B Build/UP1A.231005.007)",
    ];

    private static readonly object _httpLock = new();
    private static HttpClient _http = MakeHttpClient();
    private static string _httpProxySnap = ExplicitUserProxy();

    // Shazam endpoints sit behind Akamai/Apple CDN and are not TSPU-blocked in RU — use explicit user Proxy if configured, never TLS-slice Akamai!
    private static string ExplicitUserProxy() => (AppSettings.Current.Proxy ?? "").Trim();

    private static HttpClient GetHttp()
    {
        var cur = ExplicitUserProxy();
        if (cur != _httpProxySnap)
        {
            lock (_httpLock)
            {
                if (cur != _httpProxySnap)
                {
                    _httpProxySnap = cur;
                    _http = MakeHttpClient();
                }
            }
        }
        return _http;
    }

    private static HttpClient MakeHttpClient()
    {
        var h = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(4),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectTimeout = TimeSpan.FromSeconds(6),
        };
        var prx = ExplicitUserProxy();
        if (!string.IsNullOrWhiteSpace(prx))
        {
            h.Proxy = DpiBypass.SafeProxy(prx);
            h.UseProxy = true;
        }
        return new HttpClient(h) { Timeout = TimeSpan.FromSeconds(12) };
    }

    public static void Shutdown() => SigxWorker.Shutdown();

    // ---------------- Warm Persistent sigx.wasm Worker (0 MB when idle > 90s) ----------------

    private static class SigxWorker
    {
        private static readonly object LockObj = new();
        private static readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> Waiting = new();
        private static Process? _proc;
        private static StreamWriter? _stdin;
        private static Timer? _idleTimer;
        private static long _lastUsedTick;
        private static int _reqSeq;
        private static bool _unavailableLogged;

        private static string? ResolveWorkerScript()
        {
            string rel = Path.Combine("Assets", "shazam", "sigx_worker.cjs");
            string p1 = Path.Combine(AppContext.BaseDirectory, rel);
            if (File.Exists(p1) && File.Exists(Path.Combine(Path.GetDirectoryName(p1)!, "sigx.wasm")))
                return p1;

            var trimmed = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            if (Path.GetDirectoryName(trimmed) is { } parent)
            {
                string p2 = Path.Combine(parent, rel);
                if (File.Exists(p2) && File.Exists(Path.Combine(Path.GetDirectoryName(p2)!, "sigx.wasm")))
                    return p2;
            }

            string p3 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "FluxTube", rel);
            if (File.Exists(p3) && File.Exists(Path.Combine(Path.GetDirectoryName(p3)!, "sigx.wasm")))
                return p3;

            return null;
        }

        private static bool EnsureStartedLocked()
        {
            _lastUsedTick = Environment.TickCount64;
            _idleTimer ??= new Timer(_ => CheckIdle(), null, 30_000, 30_000);
            if (_proc is { HasExited: false } && _stdin != null)
                return true;

            KillLocked();
            var script = ResolveWorkerScript();
            string? runtime = Paths.Deno;
            bool isDeno = true;
            if (string.IsNullOrEmpty(runtime) || !File.Exists(runtime))
            {
                runtime = Paths.Node;
                isDeno = false;
            }
            if (script == null || string.IsNullOrEmpty(runtime) || !File.Exists(runtime))
            {
                if (!_unavailableLogged)
                {
                    _unavailableLogged = true;
                    Paths.Log($"shazam sigx worker unavailable (script={script != null}, runtime={runtime ?? "none"}), using native C# fallback");
                }
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo(runtime)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    StandardOutputEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetDirectoryName(script)!,
                };
                if (isDeno)
                {
                    psi.ArgumentList.Add("run");
                    psi.ArgumentList.Add("--allow-read");
                }
                psi.ArgumentList.Add(script);

                var proc = Process.Start(psi);
                if (proc == null) return false;
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

                _proc = proc;
                _stdin = proc.StandardInput;
                _stdin.AutoFlush = true;

                _ = Task.Run(async () =>
                {
                    try { await proc.StandardError.ReadToEndAsync().ConfigureAwait(false); } catch { }
                });

                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? line;
                        while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                        {
                            try
                            {
                                var node = JsonNode.Parse(line);
                                var id = node?.S("id");
                                if (id != null && Waiting.TryRemove(id, out var tcs))
                                {
                                    bool ok = node?["ok"]?.GetValue<bool>() == true;
                                    tcs.TrySetResult(ok ? node?.S("sig") : null);
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                    finally
                    {
                        foreach (var kv in Waiting)
                            kv.Value.TrySetResult(null);
                        Waiting.Clear();
                    }
                });

                return true;
            }
            catch (Exception ex)
            {
                Paths.Log("shazam sigx start: " + ex.Message);
                KillLocked();
                return false;
            }
        }

        public static async Task<string?> ExtractSignatureAsync(ReadOnlyMemory<float> monoSamples, int sampleRate, CancellationToken ct)
        {
            if (monoSamples.Length < 4096) return null;

            string reqId = "s" + Interlocked.Increment(ref _reqSeq).ToString(CultureInfo.InvariantCulture);
            string tmpPcm = Path.Combine(Path.GetTempPath(), $"flux-sigx-{Environment.ProcessId}-{reqId}.f32");
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Waiting[reqId] = tcs;

            try
            {
                await using (var fs = new FileStream(tmpPcm, FileMode.Create, FileAccess.Write, FileShare.Read, 32768))
                {
                    int byteLen = monoSamples.Length * sizeof(float);
                    byte[] rented = ArrayPool<byte>.Shared.Rent(byteLen);
                    try
                    {
                        MemoryMarshal.AsBytes(monoSamples.Span).CopyTo(rented.AsSpan(0, byteLen));
                        await fs.WriteAsync(rented.AsMemory(0, byteLen), ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                var reqJson = new JsonObject
                {
                    ["id"] = reqId,
                    ["sampleRate"] = sampleRate,
                    ["pcmFile"] = tmpPcm,
                }.ToJsonString();

                lock (LockObj)
                {
                    if (!EnsureStartedLocked() || _stdin == null)
                    {
                        Waiting.TryRemove(reqId, out _);
                        return null;
                    }
                    _lastUsedTick = Environment.TickCount64;
                    _stdin.WriteLine(reqJson);
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Paths.Log("shazam sigx ask: " + ex.Message);
                return null;
            }
            finally
            {
                Waiting.TryRemove(reqId, out _);
                try { if (File.Exists(tmpPcm)) File.Delete(tmpPcm); } catch { }
            }
        }

        private static void CheckIdle()
        {
            lock (LockObj)
            {
                if (_proc is not { HasExited: false }) return;
                if (!Waiting.IsEmpty || Environment.TickCount64 - _lastUsedTick < 90_000L) return;
                KillLocked();
            }
        }

        private static void KillLocked()
        {
            try { _stdin?.Close(); } catch { }
            _stdin = null;
            if (_proc != null)
            {
                try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
                try { _proc.Dispose(); } catch { }
                _proc = null;
            }
        }

        public static void Shutdown()
        {
            lock (LockObj)
            {
                try { _idleTimer?.Dispose(); } catch { }
                _idleTimer = null;
                KillLocked();
            }
        }
    }

    // ---------------- Mode 0: Instant Current Moment (Progressive Multi-Slice + Voice Cancellation) ----------------

    public static async Task<RecognizedTrack?> RecognizeMomentAsync(
        string mediaUrl,
        double currentSec,
        double totalDurationSec,
        CancellationToken ct = default,
        IReadOnlyList<KnownMusic.Track>? known = null)
    {
        var sw = Stopwatch.StartNew();
        var hit = await RecognizeMomentCoreAsync(mediaUrl, currentSec, totalDurationSec, ct, known).ConfigureAwait(false);
        if (hit == null && !ct.IsCancellationRequested && SingleKnown(known) is { } only)
        {
            // nothing heard that can be trusted, but the video names its one song: that is the answer
            hit = FromKnown(only, -1); // not heard here: no time, no seek
        }
        Paths.Log($"shazam moment @{currentSec:0.#}s: {(hit != null ? $"{hit.Artist} - {hit.Title} (x{hit.SpeedFix:0.##}, skew {hit.TimeSkew:0.####}, tags {hit.TagCount}, known {(hit.KnownFrom?.ToString() ?? (hit.KnownConfirmed ? "confirmed" : "-"))})" : "nothing")} in {sw.ElapsedMilliseconds} ms, decoded {_lastDecodedSec:0.#} s");
        return hit;
    }

    private static double _lastDecodedSec;

    private static async Task<RecognizedTrack?> RecognizeMomentCoreAsync(string mediaUrl, double currentSec, double totalDurationSec, CancellationToken ct,
        IReadOnlyList<KnownMusic.Track>? known)
    {
        _lastDecodedSec = 0;
        double decodeStart = Math.Max(0, currentSec - 6.0);
        double decodeDur = 18.0;
        if (totalDurationSec > 20.0 && decodeStart + decodeDur > totalDurationSec)
            decodeStart = Math.Max(0, totalDurationSec - decodeDur);

        RecognizedTrack? heldBack = null; // a doubtful answer that did not come back on another part of the sound
        var (stereo, channels) = await ExtractStereo44kAsync(mediaUrl, decodeStart, decodeDur, ct).ConfigureAwait(false);
        int totalFrames = channels > 0 ? stereo.Length / channels : 0;
        _lastDecodedSec = totalFrames / (double)SampleRate44k; // 0 here means the sound could not be read at all
        if (totalFrames >= SampleRate44k * 3)
        {
            double centerRel = Math.Clamp(currentSec - decodeStart, 0, Math.Max(0, totalFrames / (double)SampleRate44k - 4.0));

            // Progressive Chrome-extension style probes around the playhead (short 6s clean slice -> 10.5s full slice -> adjacent offsets)
            (double RelStart, double WinSec)[] candidates =
            [
                (Math.Max(0, centerRel - 3.0), 6.5),
                (Math.Max(0, centerRel - 4.5), 10.5),
                (0.0, Math.Min(8.5, totalFrames / (double)SampleRate44k)),
                (Math.Max(0, centerRel + 1.5), 9.5),
            ];

            // A doubtful answer (a re-upload, a "slowed + reverb" edit, an obscure upload) is kept while the other slices look
            // for the catalog original; two slices giving the same doubtful answer settle it.
            RecognizedTrack? provisional = null;
            int sliceNo = 0;
            foreach (var (relStart, winSec) in candidates)
            {
                if (ct.IsCancellationRequested) break;
                int fStart = (int)Math.Round(relStart * SampleRate44k);
                int fLen = Math.Min((int)Math.Round(winSec * SampleRate44k), totalFrames - fStart);
                if (fLen < SampleRate44k * 3) continue;

                bool first = provisional == null && sliceNo++ < 2;
                bool deep = first && winSec >= 10.0; // the long slice also tries sped-up / slowed versions
                var hit = await RecognizeStereoFramesAsync(stereo, channels, fStart, fLen, decodeStart + relStart, ct, deep,
                    checkWeak: first, allowSweep: first).ConfigureAwait(false);
                if (hit == null) continue;
                if (WithKnown(hit, known) is { } named) return named; // a song the video is known to contain needs no second hearing
                if (provisional != null && (SameSong(provisional, hit) || SameTitle(provisional, hit))) return provisional;
                // (a doubtful upload gets the same check: a live recording or an obscure but real track comes back)
                if (Obvious(hit) || await ConfirmInBufferAsync(hit, stereo, channels, totalFrames, decodeStart, ct).ConfigureAwait(false))
                    return hit;
                provisional ??= hit;
            }
            heldBack = provisional;
        }

        // Fallback check 14s earlier if the exact playhead was inside a pure music pause/SFX gap
        if (!ct.IsCancellationRequested && decodeStart >= 10.0)
        {
            double backStart = Math.Max(0, currentSec - 18.0);
            var (stBack, chBack) = await ExtractStereo44kAsync(mediaUrl, backStart, 11.0, ct).ConfigureAwait(false);
            int backFrames = chBack > 0 ? stBack.Length / chBack : 0;
            if (backFrames >= SampleRate44k * 3)
            {
                var back = await RecognizeStereoFramesAsync(stBack, chBack, 0, backFrames, backStart, ct).ConfigureAwait(false);
                if (WithKnown(back, known) is { } namedBack) return namedBack;
                if (back != null && (Obvious(back) || await ConfirmInBufferAsync(back, stBack, chBack, backFrames, backStart, ct).ConfigureAwait(false)))
                    return back;
                heldBack ??= back;
            }
        }

        return heldBack != null ? Unconfirmed(heldBack) : null;
    }

    /// <summary>A popular catalog track at almost exactly the catalog speed: Shazam does not land there by chance.</summary>
    private static bool Obvious(RecognizedTrack h) =>
        h.Catalog && h.TagCount >= 50_000 && Math.Abs(h.TimeSkew) < 0.002 && !LooksLikeEdit(h);

    /// <summary>
    /// Measured on 120 moments of real videos: most wrong answers were obscure tracks Shazam matched to speech, game sound
    /// or another song by chance. Such an answer is heard again on another part of the sound already decoded; one that
    /// does not come back is not shown (the panel then offers the window scan).
    /// </summary>
    private static RecognizedTrack? Unconfirmed(RecognizedTrack h)
    {
        Paths.Log($"shazam moment: unconfirmed {h.Artist} - {h.Title} (skew {h.TimeSkew:0.####}, tags {h.TagCount}, catalog {h.Catalog})");
        return Environment.GetEnvironmentVariable("FLUX_SHZ_KEEP") is { Length: > 0 } ? h : null;
    }

    private static async Task<bool> ConfirmInBufferAsync(RecognizedTrack hit, float[] stereo, int channels, int totalFrames, double bufStartSec, CancellationToken ct)
    {
        double total = totalFrames / (double)SampleRate44k;
        double rel = hit.FirstSeenSec - bufStartSec;
        var tried = new List<double>(3);
        foreach (double off in new[] { rel + 5.0, rel - 5.0, rel + 8.0 })
        {
            if (ct.IsCancellationRequested) return false;
            double start = Math.Clamp(off, 0, Math.Max(0, total - 7.0));
            if (Math.Abs(start - rel) < 3.0 || tried.Any(s => Math.Abs(s - start) < 1.0)) continue;
            tried.Add(start);
            int f0 = (int)(start * SampleRate44k);
            int len = Math.Min(SampleRate44k * 8, totalFrames - f0);
            if (len < SampleRate44k * 5) continue;
            RecognizedTrack? again;
            if (hit.SpeedFix == 1.0)
                again = await RecognizeStereoFramesAsync(stereo, channels, f0, len, bufStartSec + start, ct, allowSweep: false).ConfigureAwait(false);
            else
            {
                var mid = BuildMidMono(stereo, channels, f0, len, out _);
                double pitch = hit.ThenTempo != 1.0 ? hit.SpeedFix / hit.ThenTempo : hit.SpeedFix;
                again = await QueryCorrectedAsync(mid, pitch, hit.TempoOnly, bufStartSec + start, len / (double)SampleRate44k, ct, hit.ThenTempo).ConfigureAwait(false);
            }
            if (again != null && (SameSong(again, hit) || SameTitle(again, hit))) return true;
        }
        return false;
    }

    // ---------------- Mode 1: ±2.5 Minute Window (5 Minutes Total) ----------------

    public static Task<List<RecognizedTrack>> ScanWindowAroundAsync(
        string mediaUrl,
        double centerSec,
        double totalDurationSec,
        Action<int, int, double>? onProgress,
        Action<RecognizedTrack>? onTrackFound,
        CancellationToken ct = default,
        IReadOnlyList<KnownMusic.Track>? known = null)
    {
        double from = Math.Max(0, centerSec - 150.0);
        double to = totalDurationSec > 0 ? Math.Min(totalDurationSec, centerSec + 150.0) : centerSec + 150.0;
        if (to - from < 12.0 && totalDurationSec > 12.0)
            to = Math.Min(totalDurationSec, from + 300.0);
        return ScanRangeAsync(mediaUrl, from, to, strideSec: 15.0, onProgress, onTrackFound, ct, known, addUnheard: false);
    }

    // ---------------- Mode 2: Full Video Multi-Track Scanner ----------------

    public static Task<List<RecognizedTrack>> ScanFullVideoAsync(
        string mediaUrl,
        double totalDurationSec,
        Action<int, int, double>? onProgress,
        Action<RecognizedTrack>? onTrackFound,
        CancellationToken ct = default,
        IReadOnlyList<KnownMusic.Track>? known = null)
    {
        double dur = totalDurationSec > 5 ? totalDurationSec : 600.0;
        double stride = dur <= 480 ? 18.0
            : dur <= 1800 ? 24.0
            : dur <= 5400 ? 40.0
            : 60.0;
        return ScanRangeAsync(mediaUrl, 0, dur, stride, onProgress, onTrackFound, ct, known, addUnheard: true);
    }

    private static async Task<List<RecognizedTrack>> ScanRangeAsync(
        string mediaUrl,
        double fromSec,
        double toSec,
        double strideSec,
        Action<int, int, double>? onProgress,
        Action<RecognizedTrack>? onTrackFound,
        CancellationToken ct,
        IReadOnlyList<KnownMusic.Track>? known = null,
        bool addUnheard = false)
    {
        var found = new List<RecognizedTrack>();
        var foundLock = new object();
        var probeTimes = new List<double>();
        const double sliceSec = 10.0;

        for (double t = fromSec; t + 4.0 < toSec; t += strideSec)
            probeTimes.Add(t);
        if (probeTimes.Count == 0)
            probeTimes.Add(Math.Max(0, fromSec));

        int totalProbes = probeTimes.Count;
        int doneProbes = 0;
        onProgress?.Invoke(0, totalProbes, probeTimes[0]);

        // Decode in 105-second stereo chunks (~37 MB temp buffer, freed immediately per chunk so first hits appear in ~1s!)
        const double chunkMaxSec = 105.0;
        int idx = 0;
        while (idx < probeTimes.Count && !ct.IsCancellationRequested)
        {
            double chunkStart = probeTimes[idx];
            int chunkEndIdx = idx;
            while (chunkEndIdx + 1 < probeTimes.Count && (probeTimes[chunkEndIdx + 1] + sliceSec - chunkStart) <= chunkMaxSec)
                chunkEndIdx++;

            double decodeDur = (probeTimes[chunkEndIdx] - chunkStart) + sliceSec + 0.5;
            var (chunkStereo, channels) = await ExtractStereo44kAsync(mediaUrl, chunkStart, decodeDur, ct).ConfigureAwait(false);
            int chunkFrames = channels > 0 ? chunkStereo.Length / channels : 0;

            // Bounded 2-worker concurrency per chunk so 5-min windows scan 2x faster without triggering 429
            using var gate = new SemaphoreSlim(2, 2);
            var tasks = new List<Task>(chunkEndIdx - idx + 1);

            for (int p = idx; p <= chunkEndIdx && !ct.IsCancellationRequested; p++)
            {
                double probeAt = probeTimes[p];
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (ct.IsCancellationRequested) return;
                        onProgress?.Invoke(Volatile.Read(ref doneProbes), totalProbes, probeAt);

                        int fOffset = (int)Math.Round((probeAt - chunkStart) * SampleRate44k);
                        int fLen = (int)Math.Round(sliceSec * SampleRate44k);
                        if (fOffset >= 0 && fOffset + SampleRate44k * 3 <= chunkFrames)
                        {
                            int actualFrames = Math.Min(fLen, chunkFrames - fOffset);
                            var hit = await RecognizeStereoFramesAsync(chunkStereo, channels, fOffset, actualFrames, probeAt, ct).ConfigureAwait(false);
                            if (hit != null)
                            {
                                lock (foundLock)
                                {
                                    MergeOrAddTrack(found, hit, strideSec, onTrackFound);
                                }
                            }
                            try { await Task.Delay(140, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { }
                        }
                    }
                    finally
                    {
                        int doneNow = Interlocked.Increment(ref doneProbes);
                        onProgress?.Invoke(doneNow, totalProbes, probeAt);
                        gate.Release();
                    }
                }, ct));
            }

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }

            idx = chunkEndIdx + 1;
        }

        List<RecognizedTrack> result;
        lock (foundLock) result = [.. found];
        if (!ct.IsCancellationRequested)
            result = await ConfirmSingleHitsAsync(mediaUrl, result, ct, known).ConfigureAwait(false);
        for (int i = 0; i < result.Count; i++)
            if (WithKnown(result[i], known) is { } named) result[i] = named;
        if (addUnheard && known != null)
            // the whole video was listened to: songs it names that no probe heard still belong in its list (no time)
            foreach (var k in known)
                if (!result.Any(r => KnownMusic.Match([k], r.Title, r.Artist) != null))
                    result.Add(FromKnown(k, -1));
        // unheard songs (no time) go after the timed list
        result.Sort((a, b) => (a.FirstSeenSec < 0) != (b.FirstSeenSec < 0) ? (a.FirstSeenSec < 0 ? 1 : -1) : a.FirstSeenSec.CompareTo(b.FirstSeenSec));
        return result;
    }

    /// <summary>
    /// A song in a video plays for longer than one probe; a look-alike (Shazam matching speech, noise or another song by
    /// chance) turns up once. A track found by one probe only, and nowhere else in the list, is listened to again a few
    /// seconds later and earlier; if neither finds it, it is dropped (measured on real vlogs: most single hits were wrong).
    /// </summary>
    private static async Task<List<RecognizedTrack>> ConfirmSingleHitsAsync(string mediaUrl, List<RecognizedTrack> tracks, CancellationToken ct,
        IReadOnlyList<KnownMusic.Track>? known = null)
    {
        // (the same song also turns up credited to a featured artist or as a fan edit: "Timeless" by The Weeknd,
        // by Playboi Carti and "Timeless (geeked)" in one montage; a matching title elsewhere in the list counts)
        // (a short title alone is common, "Intro", "Love"; three hits sharing it are not chance)
        var single = tracks.Where(tr => tr.Seen < 2 && KnownMusic.Match(known, tr.Title, tr.Artist) == null && !tracks.Any(o => !ReferenceEquals(o, tr) && (SameSong(o, tr) || SameTitle(o, tr)))
                                        && tracks.Count(o => !ReferenceEquals(o, tr) && BareTitle(o.Title) is { Length: >= 4 } bt && bt == BareTitle(tr.Title)) < 2)
                           .ToList();
        // two at a time and paced like the scan itself (Shazam answers 429 to bursts); past 24 a long video keeps the rest
        // as found rather than spending minutes on them
        var drop = new System.Collections.Concurrent.ConcurrentDictionary<RecognizedTrack, bool>();
        using var gate = new SemaphoreSlim(2, 2);
        var jobs = single.Take(24).Select(async tr =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (double shift in new[] { 4.0, -5.0 })
                {
                    if (ct.IsCancellationRequested) return;
                    double at = Math.Max(0, tr.FirstSeenSec + shift);
                    var (st, ch) = await ExtractStereo44kAsync(mediaUrl, at, 10.0, ct).ConfigureAwait(false);
                    int frames = ch > 0 ? st.Length / ch : 0;
                    if (frames < SampleRate44k * 4) continue;
                    RecognizedTrack? again;
                    if (tr.SpeedFix == 1.0)
                        again = await RecognizeStereoFramesAsync(st, ch, 0, frames, at, ct, allowSweep: false).ConfigureAwait(false);
                    else
                    {
                        var mid = BuildMidMono(st, ch, 0, frames, out _);
                        double pitch = tr.ThenTempo != 1.0 ? tr.SpeedFix / tr.ThenTempo : tr.SpeedFix;
                        again = await QueryCorrectedAsync(mid, pitch, tr.TempoOnly, at, frames / (double)SampleRate44k, ct, tr.ThenTempo).ConfigureAwait(false);
                    }
                    if (again != null && (SameSong(again, tr) || SameTitle(again, tr))) return;
                    await Task.Delay(140, ct).ConfigureAwait(false);
                }
                if (!ct.IsCancellationRequested) drop[tr] = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { gate.Release(); }
        }).ToArray();
        try { await Task.WhenAll(jobs).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        foreach (var tr in drop.Keys)
            Paths.Log($"shazam scan: dropped single unconfirmed hit {tr.Artist} - {tr.Title} @{tr.FirstSeenSec:0}s");
        return tracks.Where(tr => !drop.ContainsKey(tr)).ToList();
    }
    private static void MergeOrAddTrack(List<RecognizedTrack> list, RecognizedTrack hit, double strideSec, Action<RecognizedTrack>? onTrackFound)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var prev = list[i];
            bool sameKey = !string.IsNullOrEmpty(prev.Key) && prev.Key == hit.Key;
            bool sameName = string.Equals(prev.Title, hit.Title, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(prev.Artist, hit.Artist, StringComparison.OrdinalIgnoreCase);
            if (sameKey || sameName)
            {
                double gap = Math.Max(hit.FirstSeenSec - prev.LastSeenSec, prev.FirstSeenSec - hit.LastSeenSec);
                if (gap <= strideSec * 2.6)
                {
                    var updated = prev with
                    {
                        FirstSeenSec = Math.Min(prev.FirstSeenSec, hit.FirstSeenSec),
                        LastSeenSec = Math.Max(prev.LastSeenSec, hit.LastSeenSec),
                        Seen = prev.Seen + hit.Seen,
                        Album = prev.Album ?? hit.Album,
                        Year = prev.Year ?? hit.Year,
                        Genre = prev.Genre ?? hit.Genre,
                        CoverUrl = prev.CoverUrl ?? hit.CoverUrl,
                    };
                    list[i] = updated;
                    // Coalesce any other split segment of the same track now bridged by this update
                    for (int j = list.Count - 1; j >= 0; j--)
                    {
                        if (j == i) continue;
                        var other = list[j];
                        bool matchOther = (!string.IsNullOrEmpty(other.Key) && other.Key == updated.Key)
                            || (string.Equals(other.Title, updated.Title, StringComparison.OrdinalIgnoreCase) && string.Equals(other.Artist, updated.Artist, StringComparison.OrdinalIgnoreCase));
                        if (matchOther && Math.Max(other.FirstSeenSec - updated.LastSeenSec, updated.FirstSeenSec - other.LastSeenSec) <= strideSec * 2.6)
                        {
                            updated = updated with
                            {
                                FirstSeenSec = Math.Min(updated.FirstSeenSec, other.FirstSeenSec),
                                LastSeenSec = Math.Max(updated.LastSeenSec, other.LastSeenSec),
                                Seen = updated.Seen + other.Seen,
                                Album = updated.Album ?? other.Album,
                                Year = updated.Year ?? other.Year,
                                Genre = updated.Genre ?? other.Genre,
                                CoverUrl = updated.CoverUrl ?? other.CoverUrl,
                            };
                            list[i] = updated;
                            list.RemoveAt(j);
                            if (j < i) i--;
                        }
                    }
                    onTrackFound?.Invoke(updated);
                    return;
                }
            }
        }
        list.Add(hit);
        onTrackFound?.Invoke(hit);
    }

    // ---------------- Stereo Mid + Vocal-Cancelled Side Recognition ----------------

    private static async Task<RecognizedTrack?> RecognizeStereoFramesAsync(
        float[] stereo,
        int channels,
        int startFrame,
        int frameCount,
        double timestampSec,
        CancellationToken ct,
        bool deep = false,
        bool checkWeak = false,
        bool allowSweep = true)
    {
        if (frameCount < SampleRate44k * 3) return null;

        // 1. Standard Mid mix: (L + R) * 0.5
        float[] mid = BuildMidMono(stereo, channels, startFrame, frameCount, out float rmsMid);
        if (rmsMid < 0.00045f) return null; // near-digital silence

        // For 10s slices where speech might pollute only half the slice, try a crisp 6.5s Mid sub-window first, or full Mid
        // A doubtful answer (an upload, not a catalog track at normal speed) from any pass is kept and weighed at the end
        // against the speed-corrected tries, which always run on the plain mix (the voice-cancelled one is too thin for them).
        double sliceSec = frameCount / (double)SampleRate44k;
        bool sweepAllowed = allowSweep && (deep || checkWeak);
        RecognizedTrack? doubtful = null;

        var hitMid = await RecognizeMono44kAsync(mid, timestampSec, sliceSec, ct, noSweep: true).ConfigureAwait(false);
        if (hitMid != null && (IsStrong(hitMid) || !allowSweep || (!sweepAllowed && !LooksLikeEdit(hitMid)))) return hitMid;
        doubtful = hitMid;

        if (doubtful == null && frameCount >= SampleRate44k * 9 && !ct.IsCancellationRequested)
        {
            // Quick 6s Mid sub-slice (matches Chrome extension's capture6s behavior between narrator sentences!)
            int subLen = SampleRate44k * 6;
            var hitSub = await RecognizeMono44kAsync(mid.AsMemory(0, subLen), timestampSec, 6.0, ct, noSweep: true).ConfigureAwait(false);
            if (hitSub != null && (IsStrong(hitSub) || !allowSweep || (!sweepAllowed && !LooksLikeEdit(hitSub)))) return hitSub;
            doubtful = hitSub;
        }

        // 2. Stereo Side (L - R) Vocal-Cancelled Pass: cancels center-panned YouTuber commentary by 30–50 dB!
        if (doubtful == null && !ct.IsCancellationRequested && channels >= 2 && TryBuildSideVocalCancelled(stereo, startFrame, frameCount, rmsMid, out float[] side))
        {
            var hitSide = await RecognizeMono44kAsync(side, timestampSec, sliceSec, ct, noSweep: true).ConfigureAwait(false);
            if (hitSide != null && (IsStrong(hitSide) || !allowSweep || (!sweepAllowed && !LooksLikeEdit(hitSide)))) return hitSide;
            doubtful = hitSide;
        }

        // 3. A doubtful answer, or (on the long slice) nothing at all: maybe a sped-up / slowed edit
        if (allowSweep && !ct.IsCancellationRequested && ((doubtful != null && (sweepAllowed || LooksLikeEdit(doubtful))) || deep))
            return await SpeedSweepAsync(mid, timestampSec, sliceSec, doubtful, ct).ConfigureAwait(false);

        return doubtful;
    }

    private static float[] BuildMidMono(float[] buf, int channels, int startFrame, int frameCount, out float rms)
    {
        var mid = new float[frameCount];
        double sumSq = 0;
        if (channels >= 2)
        {
            int idx = startFrame * channels;
            for (int i = 0; i < frameCount; i++, idx += channels)
            {
                float m = 0.5f * (buf[idx] + buf[idx + 1]);
                mid[i] = m;
                sumSq += (double)m * m;
            }
        }
        else
        {
            Array.Copy(buf, startFrame, mid, 0, frameCount);
            for (int i = 0; i < frameCount; i++)
            {
                float m = mid[i];
                sumSq += (double)m * m;
            }
        }

        rms = (float)Math.Sqrt(sumSq / frameCount);
        if (rms > 0.0005f && rms < 0.06f)
        {
            float gain = Math.Min(12.0f, 0.12f / rms);
            for (int i = 0; i < frameCount; i++)
                mid[i] = Math.Clamp(mid[i] * gain, -0.98f, 0.98f);
        }
        return mid;
    }

    /// <summary>
    /// Extracts stereo Side `(L - R) * 0.5` to cancel center-panned speech/voiceovers (`L == R`), followed by a
    /// 150ms windowed dynamic RMS normalizer (`maxGain = 22x`, 7-frame Gaussian smoothing, soft-knee ceiling) so quiet
    /// `-32 LUFS` background OSTs under loud `-12 LUFS` commentary emerge cleanly for `sigx.wasm`.
    /// </summary>
    private static bool TryBuildSideVocalCancelled(float[] stereo, int startFrame, int frameCount, float rmsMid, out float[] side)
    {
        side = [];
        double sumSqSide = 0;
        var rawSide = new float[frameCount];
        int idx = startFrame * 2;
        for (int i = 0; i < frameCount; i++, idx += 2)
        {
            float s = 0.5f * (stereo[idx] - stereo[idx + 1]);
            rawSide[i] = s;
            sumSqSide += (double)s * s;
        }

        float rmsSide = (float)Math.Sqrt(sumSqSide / frameCount);
        // Skip if source is effectively dual-mono (no stereo side content)
        if (rmsSide < 0.00045f || rmsSide < rmsMid * 0.005f)
            return false;

        // 150ms windowed dynamic normalizer (mirrors ffmpeg dynaudnorm=f=150:g=15:m=20.0)
        const int winLen = SampleRate44k * 150 / 1000; // 6615 samples
        int numWins = Math.Max(1, (frameCount + winLen - 1) / winLen);
        Span<float> rawGains = numWins <= 128 ? stackalloc float[numWins] : new float[numWins];
        Span<float> smoothGains = numWins <= 128 ? stackalloc float[numWins] : new float[numWins];

        const float targetRms = 0.16f;
        const float maxGain = 22.0f;
        for (int w = 0; w < numWins; w++)
        {
            int s0 = w * winLen;
            int s1 = Math.Min(frameCount, s0 + winLen);
            double wSq = 0;
            for (int i = s0; i < s1; i++)
                wSq += (double)rawSide[i] * rawSide[i];
            float wRms = (float)Math.Sqrt(wSq / Math.Max(1, s1 - s0));
            rawGains[w] = wRms > 0.00025f ? Math.Clamp(targetRms / wRms, 0.5f, maxGain) : 1.0f;
        }

        // 7-window Gaussian-weighted smoothing so gain never pumps on transients
        ReadOnlySpan<float> kernel = [0.06f, 0.12f, 0.20f, 0.24f, 0.20f, 0.12f, 0.06f];
        for (int w = 0; w < numWins; w++)
        {
            float acc = 0, wSum = 0;
            for (int k = -3; k <= 3; k++)
            {
                int nw = Math.Clamp(w + k, 0, numWins - 1);
                float kw = kernel[k + 3];
                acc += rawGains[nw] * kw;
                wSum += kw;
            }
            smoothGains[w] = acc / wSum;
        }

        for (int i = 0; i < frameCount; i++)
        {
            float pos = i / (float)winLen;
            int w0 = Math.Clamp((int)pos, 0, numWins - 1);
            int w1 = Math.Min(numWins - 1, w0 + 1);
            float frac = pos - w0;
            float g = smoothGains[w0] + (smoothGains[w1] - smoothGains[w0]) * frac;
            float v = rawSide[i] * g;
            // Smooth soft-clipper above ±0.75 so loud stereo fx spikes never clip harshly
            if (v > 0.75f) v = 0.75f + 0.23f * MathF.Tanh((v - 0.75f) * 2.5f);
            else if (v < -0.75f) v = -0.75f + 0.23f * MathF.Tanh((v + 0.75f) * 2.5f);
            rawSide[i] = v;
        }

        side = rawSide;
        return true;
    }

    // ---------------- Official Shazam Chrome Extension API (`match_extensionv2`) + Native Fallback ----------------

    // Speed factors of common edits: sped up 1.06-1.33x (pitch rises with it), slowed 0.8-0.92x. The clip is handed to
    // the fingerprinter with its sample rate divided by the factor, which plays it back at the original speed and pitch.
    private static readonly double[] SpeedFixes = [1.12, 1.25, 0.85, 1.06, 1.18, 0.92, 1.33, 0.8];

    private static readonly double[] TempoFixes = [1.2, 1.1, 0.85];
    private static readonly (double Pitch, double Tempo)[] ComboFixes = [(1.12, 1.06), (1.18, 1.06), (1.12, 1.12), (1.06, 1.1), (1.25, 1.06), (0.9, 0.94)];

    /// <summary>Slows a clip that was sped up by <paramref name="factor"/> without changing its pitch (ffmpeg atempo).</summary>
    private static async Task<float[]?> StretchTempoAsync(string ffmpeg, ReadOnlyMemory<float> mono, double factor, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-f", "f32le", "-ar", "44100", "-ac", "1", "-i", "pipe:0",
                         "-af", "atempo=" + (1.0 / factor).ToString("0.#####", CultureInfo.InvariantCulture), "-f", "f32le", "pipe:1" })
                psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc == null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var reg = timeout.Token.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
            _ = proc.StandardError.ReadToEndAsync(CancellationToken.None);
            var bytes = MemoryMarshal.AsBytes(mono.Span).ToArray();
            var write = Task.Run(async () =>
            {
                // (a killed or failed ffmpeg breaks the pipe: that is reported by the read side, not as a stray task error)
                try { await proc.StandardInput.BaseStream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false); }
                catch { }
                finally { try { proc.StandardInput.Close(); } catch { } }
            });
            using var ms = new MemoryStream(bytes.Length * 2);
            await proc.StandardOutput.BaseStream.CopyToAsync(ms, 65536, timeout.Token).ConfigureAwait(false);
            await write.ConfigureAwait(false);
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            int n = (int)(ms.Length / sizeof(float));
            if (n < 4096) return null;
            var outF = new float[n];
            Buffer.BlockCopy(ms.GetBuffer(), 0, outF, 0, n * sizeof(float));
            return outF;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Paths.Log("shazam atempo: " + ex.Message); return null; }
    }

    /// <summary>The answer itself says the clip runs at another speed: a skewed match or a "sped up" re-upload.</summary>
    private static bool SpeedSignal(RecognizedTrack t) => Math.Abs(t.TimeSkew) >= SkewOk || LooksLikeEdit(t);

    private static bool LooksLikeEdit(RecognizedTrack t)
    {
        var s = (t.Title + " " + t.Artist).ToLowerInvariant();
        return s.Contains("sped up") || s.Contains("speed up") || s.Contains("spedup") || s.Contains("slowed")
            || s.Contains("nightcore") || s.Contains("reverb") || s.Contains("speed)") || s.Contains("ускор") || s.Contains("замедл");
    }

    /// <summary>
    /// Plays a clip that was sped up by <paramref name="factor"/> (pitch with it) back at the original speed: the output is
    /// factor times longer, linear interpolation (the fingerprint only looks below 5.5 kHz, so the aliasing does not matter).
    /// </summary>
    private static float[] UndoSpeed(ReadOnlySpan<float> src, double factor)
    {
        int outLen = (int)(src.Length * factor);
        var dst = new float[outLen];
        double step = 1.0 / factor;
        for (int i = 0; i < outLen; i++)
        {
            double pos = i * step;
            int idx = (int)pos;
            if (idx >= src.Length - 1) { dst[i] = src[^1]; continue; }
            float frac = (float)(pos - idx);
            dst[i] = src[idx] + (src[idx + 1] - src[idx]) * frac;
        }
        return dst;
    }

    /// <summary>A catalog track at normal speed that is not a fan re-upload of a sped/slowed edit.</summary>
    // (a true match at the same speed skews by 1e-4 or less; a look-alike on a slowed clip came back at 0.015)
    private const double SkewOk = 0.008;
    private static bool IsStrong(RecognizedTrack t) => t.Catalog && Math.Abs(t.TimeSkew) < SkewOk && !LooksLikeEdit(t);

    /// <summary>One try on a corrected clip: pitch-and-speed undone by resampling, or (tempo) only the speed by ffmpeg atempo.</summary>
    private static async Task<RecognizedTrack?> QueryCorrectedAsync(
        ReadOnlyMemory<float> mono44k, double factor, bool tempo, double timestampSec, double sliceDurationSec, CancellationToken ct,
        double thenTempo = 1.0)
    {
        ReadOnlyMemory<float> clip = mono44k;
        if (factor != 1.0)
        {
            if (tempo)
            {
                if (Paths.Ffmpeg is not { Length: > 0 } ff || !File.Exists(ff)) return null;
                var stretched = await StretchTempoAsync(ff, mono44k, factor, ct).ConfigureAwait(false);
                if (stretched == null) return null;
                clip = stretched;
            }
            else clip = UndoSpeed(mono44k.Span, factor); // (sigx's own sample-rate argument does not undo it: measured)
        }
        if (thenTempo != 1.0)
        {
            // pitch and tempo changed by different amounts: after the pitch is undone, the rest of the speed-up remains
            if (Paths.Ffmpeg is not { Length: > 0 } ff2 || !File.Exists(ff2)) return null;
            var stretched = await StretchTempoAsync(ff2, clip, thenTempo, ct).ConfigureAwait(false);
            if (stretched == null) return null;
            clip = stretched;
        }
        var sig = await SigxWorker.ExtractSignatureAsync(clip, SampleRate44k, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(sig)) return null;
        var h = await QueryMatchExtensionV2Async(sig, timestampSec, sliceDurationSec, ct).ConfigureAwait(false);
        return h == null ? null : h with { SpeedFix = factor * thenTempo, TempoOnly = tempo, ThenTempo = thenTempo };
    }

    private static async Task<RecognizedTrack?> SpeedSweepAsync(
        ReadOnlyMemory<float> mono44k, double timestampSec, double sliceDurationSec, RecognizedTrack? asHeard, CancellationToken ct)
    {
        var hits = new List<RecognizedTrack>();
        if (asHeard != null) hits.Add(asHeard);
        try
        {
            for (int batch = 0; batch < SpeedFixes.Length && !ct.IsCancellationRequested; batch += 4)
            {
                var got = await Task.WhenAll(SpeedFixes.Skip(batch).Take(4)
                    .Select(f => QueryCorrectedAsync(mono44k, f, false, timestampSec, sliceDurationSec, ct))).ConfigureAwait(false);
                foreach (var h in got) if (h != null) hits.Add(h);
                if (hits.Any(IsStrong)) break;
            }
            // Tempo-only edits (faster, same pitch), only when the pitch tries found no catalog track at normal speed
            if (!hits.Any(IsStrong) && !ct.IsCancellationRequested)
            {
                var got = await Task.WhenAll(TempoFixes
                    .Select(f => QueryCorrectedAsync(mono44k, f, true, timestampSec, sliceDurationSec, ct))).ConfigureAwait(false);
                foreach (var h in got) if (h != null) hits.Add(h);
            }
            // Nothing heard at all yet (the long slice of "playing now"): pitch and tempo raised by different amounts
            if (asHeard == null && !hits.Any(IsStrong) && !ct.IsCancellationRequested)
            {
                var got = await Task.WhenAll(ComboFixes
                    .Select(c => QueryCorrectedAsync(mono44k, c.Pitch, false, timestampSec, sliceDurationSec, ct, c.Tempo))).ConfigureAwait(false);
                foreach (var h in got) if (h != null) hits.Add(h);
            }

            // A look-alike comes from one try on one piece of sound; the real track is found again on another part of the
            // clip with the same correction. Answers that more than one try agreed on need no such check.
            foreach (var (cand, agreed) in RankHits(hits).Take(2))
            {
                if (ct.IsCancellationRequested) break;
                // a popular catalog track landing on almost exactly zero skew is not a look-alike (those skewed 0.01-0.1;
                // the confirmation on a shorter piece missed a true slowed match once)
                // (two neighbouring corrections can return the same look-alike, so against an answer as heard they still confirm)
                bool ok = (agreed && (asHeard == null || cand.SpeedFix == 1.0)) || (cand.Catalog && cand.TagCount >= 50_000 && Math.Abs(cand.TimeSkew) < 0.002 && !LooksLikeEdit(cand));
                if (!ok)
                {
                    int len = mono44k.Length;
                    var part = len >= SampleRate44k * 9 ? mono44k[(int)(len * 0.35)..] : mono44k[..(int)(len * 0.65)];
                    var again = await QueryCorrectedAsync(part, cand.ThenTempo != 1.0 ? cand.SpeedFix / cand.ThenTempo : cand.SpeedFix, cand.TempoOnly, timestampSec, sliceDurationSec, ct, cand.ThenTempo).ConfigureAwait(false);
                    ok = again != null && SameSong(again, cand);
                }
                if (ok)
                {
                    if (!ReferenceEquals(cand, asHeard))
                        Paths.Log($"shazam speed fix x{cand.SpeedFix:0.##}{(cand.TempoOnly ? " tempo" : "")}: {cand.Artist} - {cand.Title}"
                                  + (asHeard != null ? $" (as heard: {asHeard.Artist} - {asHeard.Title})" : ""));
                    return cand;
                }
                Paths.Log($"shazam: unconfirmed {cand.Artist} - {cand.Title} (x{cand.SpeedFix:0.##}, skew {cand.TimeSkew:0.####})");
            }
            // Nothing better and nothing confirmed: the answer as heard stands, as before the speed tries existed. A live or
            // other recording of the same piece matches with a real tempo skew and is often too fragile to confirm on less sound.
            return asHeard;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return asHeard; }
    }

    private static string BareTitle(string t) =>
        System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(t.ToLowerInvariant(), @"\(.*?\)|\[.*?\]|\bfeat\..*|\bft\..*", " "), @"[^\p{L}\p{N}]+", " ").Trim();

    private static bool SameTitle(RecognizedTrack a, RecognizedTrack b)
    {
        var x = BareTitle(a.Title);
        if (x.Length < 4 || x != BareTitle(b.Title)) return false;
        // "Intro", "Love", "Home" by two different artists are two songs: a short title also needs an artist in common
        if (x.Length >= 8 && x.Contains(' ')) return true;
        var aa = BareTitle(a.Artist).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var ba = BareTitle(b.Artist).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return aa.Any(w => w.Length >= 3 && ba.Contains(w));
    }

    private static bool SameSong(RecognizedTrack a, RecognizedTrack b) =>
        (!string.IsNullOrEmpty(a.Key) && a.Key == b.Key)
        || (string.Equals(a.Title, b.Title, StringComparison.OrdinalIgnoreCase) && string.Equals(a.Artist, b.Artist, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Several answers for one clip (as heard + corrected tries), best first: the same track from more than one try, then a
    /// catalog track over an upload, a popular one over an obscure one, the original over a "sped up" re-upload, less skew.
    /// </summary>
    private static IEnumerable<(RecognizedTrack Hit, bool Agreed)> RankHits(List<RecognizedTrack> hits) =>
        hits.GroupBy(h => (h.Artist + "|" + h.Title).ToLowerInvariant())
            .Select(g =>
            {
                var rep = g.OrderBy(h => Math.Abs(h.TimeSkew)).First();
                int n = g.Count();
                double score = n * 6 + (rep.Catalog ? 6 : 0) + 2 * Math.Log10(rep.TagCount + 1) - (LooksLikeEdit(rep) ? 5 : 0) - Math.Abs(rep.TimeSkew) * 40;
                return (Hit: rep, Agreed: n >= 2, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .Select(x => (x.Hit, x.Agreed));
    private static async Task<RecognizedTrack?> RecognizeMono44kAsync(
        ReadOnlyMemory<float> mono44k,
        double timestampSec,
        double sliceDurationSec,
        CancellationToken ct,
        bool sweepOnMiss = false,
        bool sweepOnWeak = false,
        bool noSweep = false)
    {
        // 1. Primary path: Official Shazam Browser Extension sigx.wasm + match_extensionv2
        string? sigB64 = await SigxWorker.ExtractSignatureAsync(mono44k, SampleRate44k, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(sigB64))
        {
            var hit = await QueryMatchExtensionV2Async(sigB64, timestampSec, sliceDurationSec, ct).ConfigureAwait(false);
            bool sweep = !noSweep && (hit == null
                ? sweepOnMiss
                : !IsStrong(hit) && (sweepOnWeak || SpeedSignal(hit)));
            if (!sweep) return hit;
            // Nothing, or a doubtful look-alike: the clip may be a sped-up / slowed edit (Shorts, TikTok, nightcore)
            return await SpeedSweepAsync(mono44k, timestampSec, sliceDurationSec, hit, ct).ConfigureAwait(false);
        }

        // 2. Fallback path (if neither deno.exe nor node.exe exists): downsample 44.1k -> 16k and run pure C# .sig v1
        short[] pcm16k = Downsample44kTo16kS16(mono44k.Span);
        return await RecognizeFallbackV1Async(pcm16k, timestampSec, sliceDurationSec, ct).ConfigureAwait(false);
    }

    private static async Task<RecognizedTrack?> QueryMatchExtensionV2Async(
        string sigBase64,
        double timestampSec,
        double sliceDurationSec,
        CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["data"] = sigBase64,
            ["sessionId"] = Guid.NewGuid().ToString(),
            ["inid"] = SessionInid,
            ["lang"] = "en",
            ["country"] = "US",
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, ExtensionMatchUrl)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            // Note: Shazam's Varnish WAF returns 405 Not Allowed if a non-browser TLS client spoofs Chrome User-Agent/Origin;
            // plain Content-Type: application/json passes Varnish cleanly with HTTP 200 OK.
            using var resp = await GetHttp().SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Paths.Log($"shazam extv2 http {(int)resp.StatusCode}");
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (Environment.GetEnvironmentVariable("FLUX_SHZLOG") is { Length: > 0 })
                Paths.Log("shazam raw: " + json[..Math.Min(4000, json.Length)]);
            var root = JsonNode.Parse(json);
            if (root?["results"]?["matches"] is not JsonArray matches || matches.Count == 0)
                return null;

            var m = matches[0];
            if (m == null) return null;
            var attrs = m["attributes"];
            string title = attrs.S("title") ?? "";
            string artist = attrs.S("primaryArtist") ?? attrs.S("artist") ?? "";
            if (string.IsNullOrWhiteSpace(title)) return null;

            string trackId = m.S("trackId") ?? $"{artist}:{title}";
            string? adamId = m.S("id");
            string? cover = attrs.S("images", "coverArtHq") ?? attrs.S("images", "coverArt");
            string? webUrl = attrs.S("webUrl");
            if (!string.IsNullOrEmpty(webUrl))
            {
                int q = webUrl.IndexOf('?');
                if (q > 0) webUrl = webUrl[..q];
            }

            string? album = attrs.S("albumName");
            string? year = null;
            string? genre = null;

            if (!string.IsNullOrEmpty(adamId) && adamId.All(char.IsAsciiDigit))
            {
                var (iAlbum, iYear, iGenre) = await LookupItunesMetaAsync(adamId, ct).ConfigureAwait(false);
                album ??= iAlbum;
                year ??= iYear;
                genre ??= iGenre;
            }

            double skew = 0;
            if (attrs.S("webUrl") is { } fullUrl)
            {
                int si = fullUrl.IndexOf("timeSkew=", StringComparison.Ordinal);
                if (si >= 0)
                {
                    int se = fullUrl.IndexOf('&', si);
                    var sv = se > si ? fullUrl[(si + 9)..se] : fullUrl[(si + 9)..];
                    double.TryParse(sv, NumberStyles.Float, CultureInfo.InvariantCulture, out skew);
                }
            }
            long tags = 0;
            try { tags = m["tagCount"]?.GetValue<long>() ?? 0; } catch { }

            return new RecognizedTrack(
                trackId,
                title,
                artist,
                album,
                year,
                genre,
                cover,
                webUrl,
                timestampSec,
                timestampSec + Math.Max(6.0, sliceDurationSec))
            {
                TimeSkew = skew,
                TagCount = tags,
                Catalog = !string.IsNullOrEmpty(adamId) && adamId.All(char.IsAsciiDigit),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Paths.Log("shazam extv2: " + ex.Message);
            return null;
        }
    }

    private static async Task<(string? Album, string? Year, string? Genre)> LookupItunesMetaAsync(string adamId, CancellationToken ct)
    {
        if (ItunesMetaCache.TryGetValue(adamId, out var cached))
            return cached;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(2200));
            using var resp = await GetHttp().GetAsync($"https://itunes.apple.com/lookup?id={adamId}", timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return default;

            var json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var root = JsonNode.Parse(json);
            if (root?["results"] is JsonArray arr && arr.Count > 0 && arr[0] is { } item)
            {
                string? album = item.S("collectionName");
                string? rel = item.S("releaseDate");
                string? year = !string.IsNullOrEmpty(rel) && rel.Length >= 4 ? rel[..4] : null;
                string? genre = item.S("primaryGenreName");
                var res = (album, year, genre);
                ItunesMetaCache[adamId] = res;
                return res;
            }
        }
        catch { }

        return default;
    }

    private static short[] Downsample44kTo16kS16(ReadOnlySpan<float> src44k)
    {
        int outLen = (int)((long)src44k.Length * SampleRate16k / SampleRate44k);
        if (outLen <= 0) return [];
        var dst = new short[outLen];
        const double ratio = (double)SampleRate44k / SampleRate16k; // 2.75625
        for (int i = 0; i < outLen; i++)
        {
            double srcPos = i * ratio;
            int idx = (int)srcPos;
            float frac = (float)(srcPos - idx);
            float s0 = src44k[Math.Min(idx, src44k.Length - 1)];
            float s1 = src44k[Math.Min(idx + 1, src44k.Length - 1)];
            float v = s0 + (s1 - s0) * frac;
            dst[i] = (short)Math.Clamp(v * 32767.0f, -32767.0f, 32767.0f);
        }
        return dst;
    }

    private static async Task<RecognizedTrack?> RecognizeFallbackV1Async(ReadOnlyMemory<short> pcm16k, double timestampSec, double sliceSec, CancellationToken ct)
    {
        var (uri, sampleMs) = GenerateSignatureUri(pcm16k.Span);
        if (string.IsNullOrEmpty(uri) || sampleMs < 1500) return null;

        string lang = L.En ? "en-US" : "ru-RU";
        // Always query US catalog so international & post-2022 releases are never missing!
        const string country = "US";
        string u1 = Guid.NewGuid().ToString().ToUpperInvariant();
        string u2 = Guid.NewGuid().ToString().ToUpperInvariant();
        string url = $"https://amp.shazam.com/discovery/v5/{lang}/{country}/iphone/-/tag/{u1}/{u2}?sync=true&webv3=true&sampling=true&connected=&shazamapiversion=v3&sharehub=true&hubv5minorversion=v5.1&hidelb=true&video=v3";

        var payload = new JsonObject
        {
            ["timezone"] = "UTC",
            ["signature"] = new JsonObject
            {
                ["uri"] = uri,
                ["samplems"] = sampleMs,
            },
            ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["context"] = new JsonObject(),
            ["geolocation"] = new JsonObject(),
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Shazam-Platform", "IPHONE");
            req.Headers.TryAddWithoutValidation("X-Shazam-AppVersion", "15.36.0");
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("Accept-Language", lang);
            req.Headers.TryAddWithoutValidation("User-Agent", FallbackUserAgents[Random.Shared.Next(FallbackUserAgents.Length)]);

            using var resp = await GetHttp().SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var root = JsonNode.Parse(json);
            var track = root?["track"];
            if (track == null) return null;

            string title = track.S("title") ?? "";
            string artist = track.S("subtitle") ?? "";
            if (string.IsNullOrWhiteSpace(title)) return null;

            string key = track.S("key") ?? $"{artist}:{title}";
            string? cover = track.S("images", "coverarthq") ?? track.S("images", "coverart") ?? track.S("images", "background");
            string? shazamUrl = track.S("url");
            string? genre = track.S("genres", "primary");
            string? album = null, year = null;

            if (track["sections"] is JsonArray sections)
            {
                foreach (var sec in sections)
                {
                    if (sec?["metadata"] is not JsonArray meta) continue;
                    foreach (var m in meta)
                    {
                        var mt = m.S("title") ?? "";
                        var tx = m.S("text");
                        if (string.IsNullOrWhiteSpace(tx)) continue;
                        if (album == null && (mt.Contains("Album", StringComparison.OrdinalIgnoreCase) || mt.Contains("Альбом", StringComparison.OrdinalIgnoreCase)))
                            album = tx;
                        else if (year == null && (mt.Contains("Released", StringComparison.OrdinalIgnoreCase) || mt.Contains("Выпущено", StringComparison.OrdinalIgnoreCase) || mt.Contains("Год", StringComparison.OrdinalIgnoreCase)))
                            year = tx;
                    }
                }
            }

            return new RecognizedTrack(key, title, artist, album, year, genre, cover, shazamUrl, timestampSec, timestampSec + Math.Max(6.0, sliceSec));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Paths.Log("shazam req: " + ex.Message);
            return null;
        }
    }

    // ---------------- Audio Stereo 44.1 kHz Float32 Extractor (ffmpeg primary + libmpv fallback) ----------------

    public static async Task<(float[] Samples, int Channels)> ExtractStereo44kAsync(
        string mediaUrl,
        double startSec,
        double durationSec,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl) || durationSec <= 0.5)
            return ([], 0);

        string probeUrl = mediaUrl.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
            ? mediaUrl + (mediaUrl.Contains('?') ? "&probe=1" : "?probe=1")
            : mediaUrl;

        // 1. Primary ultra-fast path: ffmpeg -> 44.1kHz 2ch f32le pipe:1 (seeks via HTTP Range straight through StreamProxy!)
        if (Paths.Ffmpeg is { Length: > 0 } ff && File.Exists(ff))
        {
            try
            {
                var psi = new ProcessStartInfo(ff)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-loglevel");
                psi.ArgumentList.Add("error");
                if (startSec > 0.05)
                {
                    psi.ArgumentList.Add("-ss");
                    psi.ArgumentList.Add(startSec.ToString("0.00", CultureInfo.InvariantCulture));
                }
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(durationSec.ToString("0.00", CultureInfo.InvariantCulture));
                if (probeUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !probeUrl.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
                {
                    if (DpiBypass.GetEffectiveProxyForApp() is { Length: > 0 } prx)
                    {
                        psi.ArgumentList.Add("-http_proxy");
                        psi.ArgumentList.Add(prx);
                    }
                }
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(probeUrl);
                psi.ArgumentList.Add("-vn");
                psi.ArgumentList.Add("-sn");
                psi.ArgumentList.Add("-ac");
                psi.ArgumentList.Add("2");
                psi.ArgumentList.Add("-ar");
                psi.ArgumentList.Add("44100");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("f32le");
                psi.ArgumentList.Add("pipe:1");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(durationSec * 0.4 + 20.0, 22.0, 95.0)));
                var linkCt = timeoutCts.Token;

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    using var reg = linkCt.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
                    var errDrain = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                    int capHint = (int)Math.Min(durationSec * SampleRate44k * 2 * 4 + 8192, 48 * 1024 * 1024);
                    using var ms = new MemoryStream(capHint);
                    await proc.StandardOutput.BaseStream.CopyToAsync(ms, 32768, linkCt).ConfigureAwait(false);
                    await proc.WaitForExitAsync(linkCt).ConfigureAwait(false);
                    _ = errDrain;

                    int floatCount = (int)(ms.Length / sizeof(float)) & ~1;
                    if (floatCount >= SampleRate44k * 2)
                    {
                        var samples = new float[floatCount];
                        Buffer.BlockCopy(ms.GetBuffer(), 0, samples, 0, floatCount * sizeof(float));
                        return (samples, 2);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return ([], 0); }
            catch (Exception ex) { Paths.Log("shazam ffmpeg: " + ex.Message); }
        }

        // 2. Universal fallback: bundled libmpv-2.dll headless stereo float32 PCM decode
        return await Task.Run(() => ExtractStereoViaLibMpv(probeUrl, startSec, durationSec, ct), ct).ConfigureAwait(false);
    }

    private static unsafe (float[] Samples, int Channels) ExtractStereoViaLibMpv(
        string mediaUrl,
        double startSec,
        double durationSec,
        CancellationToken ct)
    {
        var tmpPcm = Path.Combine(Path.GetTempPath(), $"fluxtube-shz-{Guid.NewGuid():N}.f32");
        IntPtr ctx = IntPtr.Zero;
        try
        {
            ctx = MpvNative.mpv_create();
            if (ctx == IntPtr.Zero) return ([], 0);
            MpvNative.mpv_set_option_string(ctx, "vid", "no");
            MpvNative.mpv_set_option_string(ctx, "ao", "pcm");
            MpvNative.mpv_set_option_string(ctx, "ao-pcm-waveheader", "no");
            MpvNative.mpv_set_option_string(ctx, "ao-pcm-file", tmpPcm);
            MpvNative.mpv_set_option_string(ctx, "audio-samplerate", "44100");
            MpvNative.mpv_set_option_string(ctx, "audio-channels", "stereo");
            MpvNative.mpv_set_option_string(ctx, "audio-format", "float");
            MpvNative.mpv_set_option_string(ctx, "ytdl", "no");
            MpvNative.mpv_set_option_string(ctx, "osc", "no");
            MpvNative.mpv_set_option_string(ctx, "start", startSec.ToString("0.00", CultureInfo.InvariantCulture));
            MpvNative.mpv_set_option_string(ctx, "length", durationSec.ToString("0.00", CultureInfo.InvariantCulture));
            if (DpiBypass.GetEffectiveProxyForApp() is { Length: > 0 } prx && !mediaUrl.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
                MpvNative.mpv_set_option_string(ctx, "http-proxy", prx);

            if (MpvNative.mpv_initialize(ctx) < 0) return ([], 0);
            var a0 = Marshal.StringToCoTaskMemUTF8("loadfile");
            var a1 = Marshal.StringToCoTaskMemUTF8(mediaUrl);
            var a2 = Marshal.StringToCoTaskMemUTF8("replace");
            try { MpvNative.mpv_command(ctx, [a0, a1, a2, IntPtr.Zero]); }
            finally { Marshal.FreeCoTaskMem(a0); Marshal.FreeCoTaskMem(a1); Marshal.FreeCoTaskMem(a2); }

            long maxWaitMs = (long)Math.Clamp(durationSec * 450 + 18_000, 20_000, 95_000);
            var sw = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < maxWaitMs)
            {
                var evPtr = MpvNative.mpv_wait_event(ctx, 0.15);
                if (evPtr == IntPtr.Zero) continue;
                var evId = ((MpvNative.MpvEvent*)evPtr)->event_id;
                if (evId == MpvNative.EventId.EndFile || evId == MpvNative.EventId.Shutdown)
                    break;
            }
            MpvNative.mpv_terminate_destroy(ctx);
            ctx = IntPtr.Zero;

            if (!File.Exists(tmpPcm)) return ([], 0);
            var raw = File.ReadAllBytes(tmpPcm);
            int n = (raw.Length / sizeof(float)) & ~1;
            var samples = new float[n];
            Buffer.BlockCopy(raw, 0, samples, 0, n * sizeof(float));
            return (samples, 2);
        }
        catch { return ([], 0); }
        finally
        {
            if (ctx != IntPtr.Zero) { try { MpvNative.mpv_terminate_destroy(ctx); } catch { } }
            try { if (File.Exists(tmpPcm)) File.Delete(tmpPcm); } catch { }
        }
    }

    // ---------------- Pure C# Fallback Signature Generator (.sig v1) ----------------

    private readonly record struct Peak(int FftPass, ushort Magnitude, ushort CorrectedBin);

    public static (string Uri, int SampleMs) GenerateSignatureUri(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.Length < 2048) return ("", 0);

        int maxSamples = Math.Min(pcm16k.Length, SampleRate16k * 12) & ~127;
        if (maxSamples < 2048) return ("", 0);

        var ring = ArrayPool<short>.Shared.Rent(FftSize);
        var fftFlat = ArrayPool<double>.Shared.Rent(RingFrames * Bins);
        var spreadFlat = ArrayPool<double>.Shared.Rent(RingFrames * Bins);
        var re = ArrayPool<double>.Shared.Rent(FftSize);
        var im = ArrayPool<double>.Shared.Rent(FftSize);
        var curSpread = ArrayPool<double>.Shared.Rent(Bins);

        try
        {
            Array.Clear(ring, 0, FftSize);
            Array.Clear(fftFlat, 0, RingFrames * Bins);
            Array.Clear(spreadFlat, 0, RingFrames * Bins);

            int ringPos = 0;
            int fftPos = 0;
            int spreadPos = 0;
            int spreadWritten = 0;

            var bands = new List<Peak>[4];
            for (int b = 0; b < 4; b++) bands[b] = new List<Peak>(128);

            for (int offset = 0; offset + 128 <= maxSamples; offset += 128)
            {
                pcm16k.Slice(offset, 128).CopyTo(ring.AsSpan(ringPos, 128));
                ringPos = (ringPos + 128) & (FftSize - 1);

                for (int i = 0; i < FftSize; i++)
                {
                    short sample = ring[(ringPos + i) & (FftSize - 1)];
                    int rev = BitRev[i];
                    re[rev] = sample * Hanning[i];
                    im[rev] = 0.0;
                }

                RunFft2048(re, im);

                int fftSlotOff = fftPos * Bins;
                const double invScale = 1.0 / (1 << 17);
                for (int k = 0; k < Bins; k++)
                {
                    double p = (re[k] * re[k] + im[k] * im[k]) * invScale;
                    fftFlat[fftSlotOff + k] = p > 1e-10 ? p : 1e-10;
                }
                fftPos = (fftPos + 1) & (RingFrames - 1);

                for (int k = 0; k < Bins - 3; k++)
                {
                    double m = fftFlat[fftSlotOff + k];
                    double m1 = fftFlat[fftSlotOff + k + 1];
                    double m2 = fftFlat[fftSlotOff + k + 2];
                    if (m1 > m) m = m1;
                    if (m2 > m) m = m2;
                    curSpread[k] = m;
                }
                for (int k = Bins - 3; k < Bins; k++)
                    curSpread[k] = fftFlat[fftSlotOff + k];

                int i1 = ((spreadPos - 1) & (RingFrames - 1)) * Bins;
                int i2 = ((spreadPos - 3) & (RingFrames - 1)) * Bins;
                int i3 = ((spreadPos - 6) & (RingFrames - 1)) * Bins;
                for (int k = 0; k < Bins; k++)
                {
                    double s0 = curSpread[k];
                    double s1 = spreadFlat[i1 + k];
                    if (s0 > s1) { s1 = s0; spreadFlat[i1 + k] = s1; }
                    double s2 = spreadFlat[i2 + k];
                    if (s1 > s2) { s2 = s1; spreadFlat[i2 + k] = s2; }
                    double s3 = spreadFlat[i3 + k];
                    if (s2 > s3) { spreadFlat[i3 + k] = s2; }
                }
                Array.Copy(curSpread, 0, spreadFlat, spreadPos * Bins, Bins);
                spreadPos = (spreadPos + 1) & (RingFrames - 1);
                spreadWritten++;

                if (spreadWritten >= 46)
                {
                    int offM46 = ((fftPos - 46) & (RingFrames - 1)) * Bins;
                    int offM49 = ((spreadPos - 49) & (RingFrames - 1)) * Bins;
                    int fftNumber = spreadWritten - 46;

                    for (int bin = 10; bin < 1015; bin++)
                    {
                        double val = fftFlat[offM46 + bin];
                        if (val < (1.0 / 64.0) || val < spreadFlat[offM49 + bin - 1])
                            continue;

                        double maxFreqNeighbor = 0.0;
                        for (int ni = 0; ni < FreqNeighborOffsets.Length; ni++)
                        {
                            double nv = spreadFlat[offM49 + bin + FreqNeighborOffsets[ni]];
                            if (nv > maxFreqNeighbor) maxFreqNeighbor = nv;
                        }
                        if (val <= maxFreqNeighbor) continue;

                        double maxTimeNeighbor = maxFreqNeighbor;
                        for (int ti = 0; ti < TimeNeighborOffsets.Length; ti++)
                        {
                            int tOff = ((spreadPos + TimeNeighborOffsets[ti]) & (RingFrames - 1)) * Bins;
                            double tv = spreadFlat[tOff + bin - 1];
                            if (tv > maxTimeNeighbor) maxTimeNeighbor = tv;
                        }
                        if (val <= maxTimeNeighbor) continue;

                        double peakMag = Math.Log(Math.Max(1.0 / 64.0, val)) * 1477.3 + 6144.0;
                        double magBefore = Math.Log(Math.Max(1.0 / 64.0, fftFlat[offM46 + bin - 1])) * 1477.3 + 6144.0;
                        double magAfter = Math.Log(Math.Max(1.0 / 64.0, fftFlat[offM46 + bin + 1])) * 1477.3 + 6144.0;

                        double var1 = peakMag * 2.0 - magBefore - magAfter;
                        if (var1 <= 0.0) continue;
                        double var2 = (magAfter - magBefore) * 32.0 / var1;
                        double corrBin = bin * 64.0 + var2;
                        double freqHz = corrBin * (16000.0 / 2.0 / 1024.0 / 64.0);

                        int band = freqHz > 250.0 && freqHz < 520.0 ? 0
                            : freqHz >= 520.0 && freqHz < 1450.0 ? 1
                            : freqHz >= 1450.0 && freqHz < 3500.0 ? 2
                            : freqHz >= 3500.0 && freqHz <= 5500.0 ? 3
                            : -1;
                        if (band < 0) continue;

                        bands[band].Add(new Peak(
                            fftNumber,
                            (ushort)Math.Clamp((int)peakMag, 0, 65535),
                            (ushort)Math.Clamp((int)corrBin, 0, 65535)));
                    }
                }
            }

            var binary = EncodeSignatureBinary(maxSamples, bands);
            int sampleMs = (int)(maxSamples * 1000L / SampleRate16k);
            return (DataUriPrefix + Convert.ToBase64String(binary), sampleMs);
        }
        finally
        {
            ArrayPool<short>.Shared.Return(ring);
            ArrayPool<double>.Shared.Return(fftFlat);
            ArrayPool<double>.Shared.Return(spreadFlat);
            ArrayPool<double>.Shared.Return(re);
            ArrayPool<double>.Shared.Return(im);
            ArrayPool<double>.Shared.Return(curSpread);
        }
    }

    private static byte[] EncodeSignatureBinary(int numberSamples, List<Peak>[] bands)
    {
        using var contents = new MemoryStream(2048);
        using var peaksBuf = new MemoryStream(512);
        Span<byte> tmp4 = stackalloc byte[4];
        Span<byte> tmp2 = stackalloc byte[2];

        for (int bandId = 0; bandId < 4; bandId++)
        {
            var list = bands[bandId];
            if (list.Count == 0) continue;

            peaksBuf.SetLength(0);
            int lastPass = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var pk = list[i];
                int delta = pk.FftPass - lastPass;
                if (delta >= 255)
                {
                    peaksBuf.WriteByte(0xFF);
                    BinaryPrimitives.WriteInt32LittleEndian(tmp4, pk.FftPass);
                    peaksBuf.Write(tmp4);
                    lastPass = pk.FftPass;
                    delta = 0;
                }
                peaksBuf.WriteByte((byte)delta);
                BinaryPrimitives.WriteUInt16LittleEndian(tmp2, pk.Magnitude);
                peaksBuf.Write(tmp2);
                BinaryPrimitives.WriteUInt16LittleEndian(tmp2, pk.CorrectedBin);
                peaksBuf.Write(tmp2);
                lastPass = pk.FftPass;
            }

            int pLen = (int)peaksBuf.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(tmp4, 0x60030040u + (uint)bandId);
            contents.Write(tmp4);
            BinaryPrimitives.WriteInt32LittleEndian(tmp4, pLen);
            contents.Write(tmp4);
            contents.Write(peaksBuf.GetBuffer(), 0, pLen);
            int pad = (4 - (pLen & 3)) & 3;
            for (int z = 0; z < pad; z++) contents.WriteByte(0);
        }

        int contentsLen = (int)contents.Length;
        uint sizeMinusHeader = (uint)(contentsLen + 8);

        var total = new byte[48 + 8 + contentsLen];
        var span = total.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], 0xCAFE2580u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], sizeMinusHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], 0x94119C00u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], 3u << 27);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)(numberSamples + (int)(SampleRate16k * 0.24)));
        BinaryPrimitives.WriteUInt32LittleEndian(span[44..48], (15u << 19) + 0x40000u);

        BinaryPrimitives.WriteUInt32LittleEndian(span[48..52], 0x40000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(span[52..56], sizeMinusHeader);

        Buffer.BlockCopy(contents.GetBuffer(), 0, total, 56, contentsLen);

        uint crc = ComputeCrc32(span[8..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], crc);
        return total;
    }

    private static void RunFft2048(double[] re, double[] im)
    {
        int twIdx = 0;
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            for (int i = 0; i < FftSize; i += len)
            {
                for (int j = 0; j < half; j++)
                {
                    double wr = TwiddleCos[twIdx + j];
                    double wi = TwiddleSin[twIdx + j];
                    int a = i + j;
                    int b = a + half;
                    double tr = wr * re[b] - wi * im[b];
                    double ti = wr * im[b] + wi * re[b];
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
            twIdx += half;
        }
    }

    private static double[] BuildHanning()
    {
        var w = new double[FftSize];
        for (int i = 0; i < FftSize; i++)
            w[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (i + 1) / 2049.0);
        return w;
    }

    private static int[] BuildBitRev()
    {
        var rev = new int[FftSize];
        const int bits = 11;
        for (int i = 0; i < FftSize; i++)
        {
            int x = i, r = 0;
            for (int b = 0; b < bits; b++) { r = (r << 1) | (x & 1); x >>= 1; }
            rev[i] = r;
        }
        return rev;
    }

    private static double[] BuildTwiddle(bool cos)
    {
        var arr = new double[FftSize];
        int idx = 0;
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            int half = len >> 1;
            double angStep = -2.0 * Math.PI / len;
            for (int j = 0; j < half; j++)
            {
                double ang = angStep * j;
                arr[idx++] = cos ? Math.Cos(ang) : Math.Sin(ang);
            }
        }
        return arr;
    }

    private static uint[] BuildCrc32Table()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            t[i] = c;
        }
        return t;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    /// <summary>Self-test executed during `--self-test` to verify official `sigx.wasm` worker + fallback `.sig` CRC32 + stereo Side cancellation.</summary>
    public static void VerifySelfTest()
    {
        // 1. Verify fallback FFT + .sig CRC32
        var pcm = new short[SampleRate16k * 5];
        for (int i = 0; i < pcm.Length; i++)
        {
            double t = i / (double)SampleRate16k;
            double env = (i % 4000) < 1200 ? 1.0 : 0.15;
            double s = env * (Math.Sin(2 * Math.PI * 440 * t) + 0.7 * Math.Sin(2 * Math.PI * 987.77 * t) + 0.5 * Math.Sin(2 * Math.PI * 2150 * t));
            pcm[i] = (short)Math.Clamp(s * 14000, -32000, 32000);
        }
        var (uri, ms) = GenerateSignatureUri(pcm);
        if (!uri.StartsWith(DataUriPrefix, StringComparison.Ordinal) || ms != 5000)
            throw new InvalidOperationException("ShazamEngine self-test failed to generate valid signature URI");
        var raw = Convert.FromBase64String(uri[DataUriPrefix.Length..]);
        if (raw.Length < 56 || BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4)) != 0xCAFE2580u)
            throw new InvalidOperationException("ShazamEngine self-test header magic mismatch");
        uint expectedCrc = ComputeCrc32(raw.AsSpan(8));
        if (BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4)) != expectedCrc)
            throw new InvalidOperationException("ShazamEngine self-test CRC32 mismatch");

        // 2. Verify Stereo Mid/Side Vocal Cancellation cancels loud center speech and recovers quiet stereo music
        int frames = SampleRate44k * 4;
        var stereo = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            double t = i / (double)SampleRate44k;
            float monoVoice = 0.70f * MathF.Sin((float)(2 * Math.PI * 210.0 * t)); // loud center voiceover (L == R)
            float musicL = 0.03f * MathF.Sin((float)(2 * Math.PI * 523.25 * t));   // quiet -30 dB stereo music
            float musicR = -0.03f * MathF.Sin((float)(2 * Math.PI * 523.25 * t));
            stereo[i * 2] = monoVoice + musicL;
            stereo[i * 2 + 1] = monoVoice + musicR;
        }
        _ = BuildMidMono(stereo, 2, 0, frames, out float rmsMid);
        if (!TryBuildSideVocalCancelled(stereo, 0, frames, rmsMid, out float[] side) || side.Length != frames)
            throw new InvalidOperationException("ShazamEngine Side vocal cancellation failed to activate on stereo mix");

        // 3. Verify bundled official Shazam Chrome Extension sigx.wasm worker extracts encrypted v2 signature
        string? sigB64 = SigxWorker.ExtractSignatureAsync(side, SampleRate44k, CancellationToken.None).GetAwaiter().GetResult();
        if (string.IsNullOrEmpty(sigB64) || Convert.FromBase64String(sigB64).Length < 200)
            throw new InvalidOperationException("Official Shazam sigx.wasm worker failed to extract v2 signature");
    }
}
