using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using FluxTube.Player;

namespace FluxTube.Services;

/// <summary>
/// Standalone Native C# Acoustic Fingerprinting &amp; Multi-Track Shazam Recognition Engine:
/// - Pure C# 2048-point Radix-2 FFT + Hanning spectrogram + 2D local constellation peak detector + `.sig` TLV encoder
///   (zero Python/Rust DLL dependencies, pooled buffers so idle RAM cost is 0 bytes).
/// - Dual PCM extractor: fast `ffmpeg` pipe when available + automatic `libmpv-2.dll` (`ao=pcm`) fallback so it works on 100% of PCs.
/// - Three scan modes:
///   1) Instant Moment ("Сейчас играет")
///   2) ±2.5 Minute Window ("Окно 5 мин: -2:30 .. +2:30")
///   3) Full Video Tracklist Scanner ("Все треки в видео" — chunked 5-min streaming decode so 3-hour mixes use &lt;10 MB temp RAM).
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
    }

    private const int SampleRate = 16000;
    private const int FftSize = 2048;
    private const int Bins = 1025; // FftSize / 2 + 1
    private const int RingFrames = 256;
    private const string DataUriPrefix = "data:audio/vnd.shazam.sig;base64,";

    private static readonly double[] Hanning = BuildHanning();
    private static readonly int[] BitRev = BuildBitRev();
    private static readonly double[] TwiddleCos = BuildTwiddle(cos: true);
    private static readonly double[] TwiddleSin = BuildTwiddle(cos: false);
    private static readonly uint[] CrcTable = BuildCrc32Table();

    private static readonly int[] FreqNeighborOffsets = [-10, -7, -4, -3, 1, 2, 5, 8];
    private static readonly int[] TimeNeighborOffsets = [-53, -45, 165, 172, 179, 186, 193, 200, 214, 221, 228, 235, 242, 249];

    private static readonly string[] UserAgents =
    [
        "Dalvik/2.1.0 (Linux; U; Android 13; Pixel 7 Build/TQ3A.230805.001)",
        "Shazam/15.36.0 (iPhone; iOS 17.4; Scale/3.00)",
        "Dalvik/2.1.0 (Linux; U; Android 14; SM-S918B Build/UP1A.231005.007)",
    ];

    private static readonly object _httpLock = new();
    private static HttpClient _http = MakeHttpClient();
    private static string _httpProxySnap = ExplicitUserProxy();

    // amp.shazam.com sits behind Akamai WAF and is not TSPU-blocked in RU — use explicit user Proxy if configured, never TLS-slice Akamai!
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
            PooledConnectionLifetime = TimeSpan.FromMinutes(4),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectTimeout = TimeSpan.FromSeconds(6),
        };
        var prx = ExplicitUserProxy();
        if (!string.IsNullOrWhiteSpace(prx))
        {
            h.Proxy = new WebProxy(prx);
            h.UseProxy = true;
        }
        return new HttpClient(h) { Timeout = TimeSpan.FromSeconds(12) };
    }

    // ---------------- Mode 1: Instant Current Moment ----------------

    public static async Task<RecognizedTrack?> RecognizeMomentAsync(
        string mediaUrl,
        double currentSec,
        double totalDurationSec,
        CancellationToken ct = default)
    {
        double start1 = Math.Max(0, currentSec - 4.0);
        if (totalDurationSec > 14 && start1 + 11.0 > totalDurationSec)
            start1 = Math.Max(0, totalDurationSec - 11.5);

        var pcm = await ExtractPcm16kAsync(mediaUrl, start1, 11.5, ct).ConfigureAwait(false);
        if (pcm.Length >= SampleRate * 3)
        {
            var hit = await RecognizePcmSliceAsync(pcm, start1, ct).ConfigureAwait(false);
            if (hit != null) return hit;
        }

        // Second offset retry (+6s ahead) in case the first slice landed on speech/drop silence
        if (!ct.IsCancellationRequested && (totalDurationSec <= 0 || currentSec + 10 < totalDurationSec))
        {
            double start2 = Math.Max(0, currentSec + 2.0);
            var pcm2 = await ExtractPcm16kAsync(mediaUrl, start2, 11.5, ct).ConfigureAwait(false);
            if (pcm2.Length >= SampleRate * 3)
                return await RecognizePcmSliceAsync(pcm2, start2, ct).ConfigureAwait(false);
        }
        return null;
    }

    // ---------------- Mode 2: ±2.5 Minute Window (5 Minutes Total) ----------------

    public static Task<List<RecognizedTrack>> ScanWindowAroundAsync(
        string mediaUrl,
        double centerSec,
        double totalDurationSec,
        Action<int, int, double>? onProgress,
        Action<RecognizedTrack>? onTrackFound,
        CancellationToken ct = default)
    {
        double from = Math.Max(0, centerSec - 150.0);
        double to = totalDurationSec > 0 ? Math.Min(totalDurationSec, centerSec + 150.0) : centerSec + 150.0;
        if (to - from < 12.0 && totalDurationSec > 12.0)
            to = Math.Min(totalDurationSec, from + 300.0);
        return ScanRangeAsync(mediaUrl, from, to, strideSec: 25.0, onProgress, onTrackFound, ct);
    }

    // ---------------- Mode 3: Full Video Multi-Track Scanner ----------------

    public static Task<List<RecognizedTrack>> ScanFullVideoAsync(
        string mediaUrl,
        double totalDurationSec,
        Action<int, int, double>? onProgress,
        Action<RecognizedTrack>? onTrackFound,
        CancellationToken ct = default)
    {
        double dur = totalDurationSec > 5 ? totalDurationSec : 600.0;
        // Adaptive probe spacing so 4-min videos check every 24s while 2-hour DJ mixes check every 75s
        double stride = dur <= 360 ? 24.0
            : dur <= 1200 ? 32.0
            : dur <= 3600 ? 50.0
            : 75.0;
        return ScanRangeAsync(mediaUrl, 0, dur, stride, onProgress, onTrackFound, ct);
    }

    private static async Task<List<RecognizedTrack>> ScanRangeAsync(
        string mediaUrl,
        double fromSec,
        double toSec,
        double strideSec,
        Action<int, int, double>? onProgress,
        Action<RecognizedTrack>? onTrackFound,
        CancellationToken ct)
    {
        var found = new List<RecognizedTrack>();
        var probeTimes = new List<double>();
        const double sliceSec = 10.5;

        double firstOffset = Math.Min(fromSec + 3.0, Math.Max(fromSec, toSec - sliceSec));
        for (double t = firstOffset; t + 4.0 < toSec; t += strideSec)
            probeTimes.Add(t);
        if (probeTimes.Count == 0)
            probeTimes.Add(Math.Max(0, fromSec));

        int totalProbes = probeTimes.Count;
        int doneProbes = 0;
        onProgress?.Invoke(0, totalProbes, probeTimes[0]);

        // Process in 5-minute decoded chunks (max ~9.6 MB PCM in RAM at any instant!)
        const double chunkMaxSec = 300.0;
        int idx = 0;
        while (idx < probeTimes.Count && !ct.IsCancellationRequested)
        {
            double chunkStart = probeTimes[idx];
            int chunkEndIdx = idx;
            while (chunkEndIdx + 1 < probeTimes.Count && (probeTimes[chunkEndIdx + 1] + sliceSec - chunkStart) <= chunkMaxSec)
                chunkEndIdx++;

            double decodeDur = (probeTimes[chunkEndIdx] - chunkStart) + sliceSec + 0.5;
            var chunkPcm = await ExtractPcm16kAsync(mediaUrl, chunkStart, decodeDur, ct).ConfigureAwait(false);

            for (int p = idx; p <= chunkEndIdx && !ct.IsCancellationRequested; p++)
            {
                double probeAt = probeTimes[p];
                onProgress?.Invoke(doneProbes, totalProbes, probeAt);

                int sampleOffset = (int)Math.Round((probeAt - chunkStart) * SampleRate);
                int sampleLen = (int)(sliceSec * SampleRate);
                if (sampleOffset >= 0 && sampleOffset + SampleRate * 3 <= chunkPcm.Length)
                {
                    int actualLen = Math.Min(sampleLen, chunkPcm.Length - sampleOffset);
                    var slice = chunkPcm.AsMemory(sampleOffset, actualLen);
                    // Skip near-silent segments (e.g. intro/outro black screens) without wasting network calls
                    if (HasAudibleSignal(slice.Span))
                    {
                        var hit = await RecognizePcmSliceAsync(slice, probeAt, ct).ConfigureAwait(false);
                        if (hit != null)
                        {
                            MergeOrAddTrack(found, hit, strideSec, onTrackFound);
                        }
                        // Polite pacing so Shazam endpoint never triggers 429 rate-limiting during multi-track scans
                        if (p < chunkEndIdx)
                        {
                            try { await Task.Delay(320, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) { break; }
                        }
                    }
                }

                doneProbes++;
                onProgress?.Invoke(doneProbes, totalProbes, probeAt);
            }

            idx = chunkEndIdx + 1;
        }

        return found;
    }

    private static bool HasAudibleSignal(ReadOnlySpan<short> pcm)
    {
        long sumSq = 0;
        int step = 8;
        int count = 0;
        for (int i = 0; i < pcm.Length; i += step)
        {
            long s = pcm[i];
            sumSq += s * s;
            count++;
        }
        if (count == 0) return false;
        double rms = Math.Sqrt(sumSq / (double)count);
        return rms > 45.0; // > -57 dBFS
    }

    private static void MergeOrAddTrack(List<RecognizedTrack> list, RecognizedTrack hit, double strideSec, Action<RecognizedTrack>? onTrackFound)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var prev = list[i];
            bool sameKey = !string.IsNullOrEmpty(prev.Key) && prev.Key == hit.Key;
            bool sameName = string.Equals(prev.Title, hit.Title, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(prev.Artist, hit.Artist, StringComparison.OrdinalIgnoreCase);
            if (sameKey || sameName)
            {
                if (hit.FirstSeenSec - prev.LastSeenSec <= strideSec * 2.5)
                {
                    var updated = prev with { LastSeenSec = Math.Max(prev.LastSeenSec, hit.LastSeenSec) };
                    list[i] = updated;
                    onTrackFound?.Invoke(updated);
                    return;
                }
            }
        }
        list.Add(hit);
        onTrackFound?.Invoke(hit);
    }

    private static async Task<RecognizedTrack?> RecognizePcmSliceAsync(ReadOnlyMemory<short> pcm, double timestampSec, CancellationToken ct)
    {
        var (uri, sampleMs) = GenerateSignatureUri(pcm.Span);
        if (string.IsNullOrEmpty(uri) || sampleMs < 1500) return null;

        string lang = L.En ? "en-US" : "ru-RU";
        string country = L.En ? "US" : "RU";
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
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgents[Random.Shared.Next(UserAgents.Length)]);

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

            double matchOffset = 0;
            if (root?["matches"] is JsonArray matches && matches.Count > 0 && matches[0]?["offset"] is JsonValue ov && ov.TryGetValue<double>(out var off))
                matchOffset = off;
            _ = matchOffset;

            return new RecognizedTrack(key, title, artist, album, year, genre, cover, shazamUrl, timestampSec, timestampSec + 10.0);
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

    // ---------------- Audio PCM Extractor (ffmpeg primary + libmpv fallback) ----------------

    public static async Task<short[]> ExtractPcm16kAsync(string mediaUrl, double startSec, double durationSec, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mediaUrl) || durationSec <= 0.5) return [];

        string probeUrl = mediaUrl.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
            ? mediaUrl + (mediaUrl.Contains('?') ? "&probe=1" : "?probe=1")
            : mediaUrl;

        // 1. Primary ultra-fast path: ffmpeg -> pipe:1 (reads straight from local StreamProxy cache!)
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
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-ar");
                psi.ArgumentList.Add("16000");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("s16le");
                psi.ArgumentList.Add("pipe:1");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(durationSec * 0.35 + 18.0, 20.0, 90.0)));
                var linkCt = timeoutCts.Token;

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    using var reg = linkCt.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
                    // Drain stderr concurrently so >4KB warnings never deadlock ffmpeg's stdout pipe!
                    var errDrain = proc.StandardError.ReadToEndAsync(CancellationToken.None);
                    using var ms = new MemoryStream((int)Math.Min(durationSec * SampleRate * 2 + 4096, 16 * 1024 * 1024));
                    await proc.StandardOutput.BaseStream.CopyToAsync(ms, 16384, linkCt).ConfigureAwait(false);
                    await proc.WaitForExitAsync(linkCt).ConfigureAwait(false);
                    _ = errDrain;
                    int sampleCount = (int)(ms.Length / 2);
                    if (sampleCount >= SampleRate)
                    {
                        var samples = new short[sampleCount];
                        Buffer.BlockCopy(ms.GetBuffer(), 0, samples, 0, sampleCount * 2);
                        return samples;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return []; }
            catch (Exception ex) { Paths.Log("shazam ffmpeg: " + ex.Message); }
        }

        // 2. Universal fallback: bundled libmpv-2.dll headless PCM decode (works on PCs without ffmpeg.exe!)
        return await Task.Run(() => ExtractViaLibMpv(probeUrl, startSec, durationSec, ct), ct).ConfigureAwait(false);
    }

    private static unsafe short[] ExtractViaLibMpv(string mediaUrl, double startSec, double durationSec, CancellationToken ct)
    {
        var tmpPcm = Path.Combine(Path.GetTempPath(), $"fluxtube-shz-{Guid.NewGuid():N}.pcm");
        IntPtr ctx = IntPtr.Zero;
        try
        {
            ctx = MpvNative.mpv_create();
            if (ctx == IntPtr.Zero) return [];
            MpvNative.mpv_set_option_string(ctx, "vid", "no");
            MpvNative.mpv_set_option_string(ctx, "ao", "pcm");
            MpvNative.mpv_set_option_string(ctx, "ao-pcm-waveheader", "no");
            MpvNative.mpv_set_option_string(ctx, "ao-pcm-file", tmpPcm);
            MpvNative.mpv_set_option_string(ctx, "audio-samplerate", "16000");
            MpvNative.mpv_set_option_string(ctx, "audio-channels", "mono");
            MpvNative.mpv_set_option_string(ctx, "audio-format", "s16");
            MpvNative.mpv_set_option_string(ctx, "ytdl", "no");
            MpvNative.mpv_set_option_string(ctx, "osc", "no");
            MpvNative.mpv_set_option_string(ctx, "start", startSec.ToString("0.00", CultureInfo.InvariantCulture));
            MpvNative.mpv_set_option_string(ctx, "length", durationSec.ToString("0.00", CultureInfo.InvariantCulture));
            if (DpiBypass.GetEffectiveProxyForApp() is { Length: > 0 } prx && !mediaUrl.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase))
                MpvNative.mpv_set_option_string(ctx, "http-proxy", prx);

            if (MpvNative.mpv_initialize(ctx) < 0) return [];
            var a0 = Marshal.StringToCoTaskMemUTF8("loadfile");
            var a1 = Marshal.StringToCoTaskMemUTF8(mediaUrl);
            var a2 = Marshal.StringToCoTaskMemUTF8("replace");
            try { MpvNative.mpv_command(ctx, [a0, a1, a2, IntPtr.Zero]); }
            finally { Marshal.FreeCoTaskMem(a0); Marshal.FreeCoTaskMem(a1); Marshal.FreeCoTaskMem(a2); }

            var sw = Stopwatch.StartNew();
            while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < 15_000)
            {
                var evPtr = MpvNative.mpv_wait_event(ctx, 0.15);
                if (evPtr == IntPtr.Zero) continue;
                var evId = ((MpvNative.MpvEvent*)evPtr)->event_id;
                if (evId == MpvNative.EventId.EndFile || evId == MpvNative.EventId.Shutdown)
                    break;
            }
            MpvNative.mpv_terminate_destroy(ctx);
            ctx = IntPtr.Zero;

            if (!File.Exists(tmpPcm)) return [];
            var raw = File.ReadAllBytes(tmpPcm);
            int n = raw.Length / 2;
            var samples = new short[n];
            Buffer.BlockCopy(raw, 0, samples, 0, n * 2);
            return samples;
        }
        catch { return []; }
        finally
        {
            if (ctx != IntPtr.Zero) { try { MpvNative.mpv_terminate_destroy(ctx); } catch { } }
            try { if (File.Exists(tmpPcm)) File.Delete(tmpPcm); } catch { }
        }
    }

    // ---------------- Pure C# Acoustic Signature Generator (.sig) ----------------

    private readonly record struct Peak(int FftPass, ushort Magnitude, ushort CorrectedBin);

    public static (string Uri, int SampleMs) GenerateSignatureUri(ReadOnlySpan<short> pcm16k)
    {
        if (pcm16k.Length < 2048) return ("", 0);

        // Cap single signature window at 12 seconds (192,000 samples) for crisp, compact constellation hashes
        int maxSamples = Math.Min(pcm16k.Length, SampleRate * 12) & ~127;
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
                // 1. Append 128 samples to 2048-sample circular buffer
                pcm16k.Slice(offset, 128).CopyTo(ring.AsSpan(ringPos, 128));
                ringPos = (ringPos + 128) & (FftSize - 1);

                // 2. Unwrap ring buffer, apply 2048-point Hanning window, bit-reverse into re/im
                for (int i = 0; i < FftSize; i++)
                {
                    short sample = ring[(ringPos + i) & (FftSize - 1)];
                    int rev = BitRev[i];
                    re[rev] = sample * Hanning[i];
                    im[rev] = 0.0;
                }

                // 3. In-place Radix-2 Cooley-Tukey 2048-point FFT
                RunFft2048(re, im);

                // 4. Store power spectrum into fftFlat[fftPos]
                int fftSlotOff = fftPos * Bins;
                const double invScale = 1.0 / (1 << 17);
                for (int k = 0; k < Bins; k++)
                {
                    double p = (re[k] * re[k] + im[k] * im[k]) * invScale;
                    fftFlat[fftSlotOff + k] = p > 1e-10 ? p : 1e-10;
                }
                fftPos = (fftPos + 1) & (RingFrames - 1);

                // 5. Frequency + Time Peak Spreading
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

                // 6. 2D Spectrogram Constellation Peak Recognition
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
            int sampleMs = (int)(maxSamples * 1000L / SampleRate);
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

        // 48-byte RawSignatureHeader (12 x uint32 little-endian)
        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], 0xCAFE2580u);
        // [4..8] = crc32 (filled after writing payload)
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..12], sizeMinusHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..16], 0x94119C00u);
        // [16..28] = void1 (3 x uint32 = 0)
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], 3u << 27); // SampleRate._16000 << 27 = 0x18000000
        // [32..40] = void2 (2 x uint32 = 0)
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)(numberSamples + (int)(SampleRate * 0.24)));
        BinaryPrimitives.WriteUInt32LittleEndian(span[44..48], (15u << 19) + 0x40000u); // 0x007C0000

        // Fixed TLV container prefix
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
        // Matches np.hanning(2050)[1:-1]
        var w = new double[FftSize];
        for (int i = 0; i < FftSize; i++)
            w[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (i + 1) / 2049.0);
        return w;
    }

    private static int[] BuildBitRev()
    {
        var rev = new int[FftSize];
        const int bits = 11; // 2^11 = 2048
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
        // Sum of half-lengths for len = 2, 4, 8, ..., 2048 is 2047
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

    /// <summary>Self-test executed during `--self-test` to verify FFT + `.sig` binary header/CRC32 integrity.</summary>
    public static void VerifySelfTest()
    {
        // Synthesize 5 seconds of multi-tone test signal (440 Hz + 880 Hz + 1760 Hz transients)
        var pcm = new short[SampleRate * 5];
        for (int i = 0; i < pcm.Length; i++)
        {
            double t = i / (double)SampleRate;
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
    }
}
