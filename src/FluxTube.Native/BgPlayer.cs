using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FluxTube.Player;
using FluxTube.Services;
using static FluxTube.Player.MpvNative;

namespace FluxTube;

public readonly record struct BgHandoffHint(string? DirectAudioUrl, double? LoudnessDb, bool IsLossless, double Speed = 0);

/// <summary>
/// Lightweight audio-only libmpv instances for background tabs so up to 4 videos can play
/// simultaneously, be paused/muted/volume-adjusted smoothly directly from the tab strip,
/// and seamlessly hand off their exact playback position &amp; 0.00 dB gain when switching tabs.
/// </summary>
public static class BgPlayers
{
    private const int MaxInstances = 4;

    private static IntPtr _standbyCtx;
    private static int _standbyWarming;
    private static volatile bool _shuttingDown;

    private static IntPtr CreateConfiguredContext()
    {
        var ctx = mpv_create();
        if (ctx == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            mpv_set_option_string(ctx, "vid", "no");
            mpv_set_option_string(ctx, "vo", "null");
            mpv_set_option_string(ctx, "idle", "yes");
            mpv_set_option_string(ctx, "keep-open", "yes");
            mpv_set_option_string(ctx, "osc", "no");
            mpv_set_option_string(ctx, "osd-bar", "no");
            mpv_set_option_string(ctx, "cache", "yes");
            mpv_set_option_string(ctx, "demuxer-max-bytes", "4MiB");
            mpv_set_option_string(ctx, "demuxer-max-back-bytes", "1MiB");
            mpv_set_option_string(ctx, "demuxer-seekable-cache", "no");
            mpv_set_option_string(ctx, "cache-pause-initial", "no");
            mpv_set_option_string(ctx, "network-timeout", "15");
            mpv_set_option_string(ctx, "stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_delay_max=2");
            mpv_set_option_string(ctx, "ad-lavc-threads", "1");
            MpvPlayer.ApplyCoreAudioOptions(ctx);
            mpv_set_option_string(ctx, "ytdl", "yes");
            mpv_set_option_string(ctx, "ytdl-format", "ba/b");
            mpv_set_option_string(ctx, "script-opts", "ytdl_hook-ytdl_path=" + Paths.YtDlp.Replace('\\', '/'));
            foreach (var kv in YtDlp.CommonRawOptions(forPlayer: true))
                mpv_set_option_string(ctx, "ytdl-raw-options-append", kv);

            if (mpv_initialize(ctx) < 0)
            {
                mpv_terminate_destroy(ctx);
                return IntPtr.Zero;
            }
            return ctx;
        }
        catch
        {
            try { mpv_terminate_destroy(ctx); } catch { }
            return IntPtr.Zero;
        }
    }

    /// <summary>Pre-warms one idle audio-only WASAPI mpv context in the background so tab handoffs skip ~45ms cold init.</summary>
    public static void PrewarmStandby()
    {
        if (_shuttingDown || Volatile.Read(ref _standbyCtx) != IntPtr.Zero) return;
        if (Interlocked.CompareExchange(ref _standbyWarming, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (_shuttingDown || Volatile.Read(ref _standbyCtx) != IntPtr.Zero) return;
                var ctx = CreateConfiguredContext();
                if (ctx == IntPtr.Zero) return;
                if (_shuttingDown || Interlocked.CompareExchange(ref _standbyCtx, ctx, IntPtr.Zero) != IntPtr.Zero)
                    mpv_terminate_destroy(ctx);
            }
            finally
            {
                Volatile.Write(ref _standbyWarming, 0);
            }
        });
    }

    private static IntPtr AcquireContext()
    {
        var ctx = Interlocked.Exchange(ref _standbyCtx, IntPtr.Zero);
        if (ctx != IntPtr.Zero)
        {
            PrewarmStandby();
            return ctx;
        }
        ctx = CreateConfiguredContext();
        PrewarmStandby();
        return ctx;
    }

    private static bool IsLosslessPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".alac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ape", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".wv", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Instance : IDisposable
    {
        public readonly string VideoId;
        public readonly string Key;
        public readonly long CreatedAt = Environment.TickCount64;
        public readonly TaskCompletionSource<bool> ReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _stateLock = new();
        private IntPtr _ctx;
        private Thread? _thread;
        private volatile bool _disposed;
        private volatile bool _fileLoaded;
        private bool _wantPaused;
        private bool _wantMuted;
        private int _wantVol = -1;
        private int _volRampGen;
        private double _timePos;
        private double _duration;
        private double? _loudnessDb;
        private bool _isLossless;

        public volatile bool Paused;
        public volatile bool Muted;
        public volatile bool Loading = true;
        public volatile int Volume = 100;
        public long PausedSince;
        public double Speed; // chosen in the player before the hand-off; 0 = the usual one

        public Instance(string key, string videoId, double initialPos, int? volumeOverride = null, bool? muteOverride = null)
        {
            Key = key;
            VideoId = videoId;
            Volatile.Write(ref _timePos, initialPos);
            var liveVol = volumeOverride ?? (MpvPlayer.Instance.IsReady ? (int)Math.Round(MpvPlayer.Instance.Volume) : AppSettings.Current.Volume);
            Volume = Math.Clamp(liveVol, 0, MpvPlayer.MaxVolume);
            _wantMuted = muteOverride ?? (App.Mute || Shell.UserMuted);
            Muted = _wantMuted;
        }

        public double TimePos => Volatile.Read(ref _timePos);
        public double Duration => Volatile.Read(ref _duration);
        public IntPtr RawHandle => Volatile.Read(ref _ctx);

        /// <summary>Zero-lock, zero-IPC cached live position (updated continuously by mpv's event thread).</summary>
        public double LivePos() => Volatile.Read(ref _timePos);

        public void Start(string? localFile, StreamInfo? stream, string fallbackUrl, double startSeconds, bool isLossless = false, double? loudnessOverride = null)
        {
            if (_disposed) { ReadyTcs.TrySetResult(false); return; }
            var ctx = AcquireContext();
            if (ctx == IntPtr.Zero) { ReadyTcs.TrySetResult(false); return; }
            try
            {
                int vol;
                bool muted, paused;
                lock (_stateLock)
                {
                    if (_disposed) { mpv_terminate_destroy(ctx); ReadyTcs.TrySetResult(false); return; }
                    vol = _wantVol >= 0 ? _wantVol : Volume;
                    Volume = vol;
                    muted = _wantMuted;
                    paused = _wantPaused;
                    var resolvedLdb = loudnessOverride ?? stream?.LoudnessDb ?? MpvPlayer.ResolveLoadLoudnessDb(VideoId);
                    _isLossless = isLossless || (resolvedLdb == null && IsLosslessPath(localFile));
                    _loudnessDb = resolvedLdb;
                }
                double gainDb = MpvPlayer.ComputeEffectiveVolumeGainDb(vol, _loudnessDb, _isLossless, wasapiExclusive: false);
                SetProp(ctx, "volume", vol.ToString(CultureInfo.InvariantCulture));
                SetProp(ctx, "volume-gain", gainDb.ToString("0.##", CultureInfo.InvariantCulture));
                SetProp(ctx, "mute", muted ? "yes" : "no");
                var s = AppSettings.Current;
                var af = AudioDsp.BuildFilterGraph(s, bypassStableVol: s.AudioOnlyMode || _isLossless);
                SetProp(ctx, "af", af);
                SetProp(ctx, "audio-pitch-correction", (s.AudioFxEnabled && s.FxTapePitch) ? "no" : "yes");
                SetProp(ctx, "speed", (Speed > 0.1 ? Speed : s.AudioFxEnabled ? Math.Clamp(s.FxSpeed, 0.5f, 2.0f) : 1.0).ToString("0.###", CultureInfo.InvariantCulture));
                SetProp(ctx, "pause", paused ? "yes" : "no");

                mpv_observe_property(ctx, 1, "time-pos", Format.Double);
                mpv_observe_property(ctx, 2, "duration", Format.Double);
                mpv_observe_property(ctx, 3, "pause", Format.Flag);
                mpv_observe_property(ctx, 4, "mute", Format.Flag);

                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        mpv_terminate_destroy(ctx);
                        ReadyTcs.TrySetResult(false);
                        return;
                    }
                    Volatile.Write(ref _ctx, ctx);
                    // SetMute / SetPause / SetVolume that arrived while the options above were being applied found no
                    // handle and only stored the wish. Without this re-check the tab handoff's "unmute" was lost: the
                    // background player stayed muted while the main one had just been muted and paused, so the sound
                    // went away until the next tab switch.
                    if (_wantMuted != muted)
                    {
                        muted = _wantMuted;
                        SetProp(ctx, "mute", muted ? "yes" : "no");
                    }
                    if (_wantPaused != paused)
                    {
                        paused = _wantPaused;
                        SetProp(ctx, "pause", paused ? "yes" : "no");
                    }
                    if (_wantVol >= 0 && _wantVol != vol)
                    {
                        vol = _wantVol;
                        Volume = vol;
                        SetProp(ctx, "volume-gain", MpvPlayer.ComputeEffectiveVolumeGainDb(vol, _loudnessDb, _isLossless, wasapiExclusive: false).ToString("0.##", CultureInfo.InvariantCulture));
                        SetProp(ctx, "volume", vol.ToString(CultureInfo.InvariantCulture));
                    }
                    Paused = paused;
                    Muted = muted;
                    Loading = false;
                }

                var startOpt = startSeconds > 0.3 ? "start=" + startSeconds.ToString("0.00", CultureInfo.InvariantCulture) : "start=0";
                var effProxy = DpiBypass.GetEffectiveProxyForApp();
                if (!string.IsNullOrEmpty(localFile))
                {
                    Cmd("set", "http-proxy", "");
                    Cmd("loadfile", localFile, "replace", "-1", startOpt);
                }
                else if (stream != null)
                {
                    var target = stream.Audio ?? stream.Video;
                    bool isLocalProxy = target.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase);
                    Cmd("set", "http-proxy", !isLocalProxy && !string.IsNullOrEmpty(effProxy) ? effProxy : "");
                    Cmd("loadfile", target, "replace", "-1", startOpt);
                }
                else
                {
                    Cmd("set", "http-proxy", !string.IsNullOrEmpty(effProxy) ? effProxy : "");
                    Cmd("loadfile", fallbackUrl, "replace", "-1", startOpt);
                }
                Cmd("set", "pause", paused ? "yes" : "no");

                _thread = new Thread(Loop) { IsBackground = true, Name = "mpv-bg-" + VideoId };
                _thread.Start();
                App.WakeUi();
            }
            catch
            {
                ReadyTcs.TrySetResult(false);
                lock (_stateLock)
                {
                    if (Volatile.Read(ref _ctx) == IntPtr.Zero)
                        try { mpv_terminate_destroy(ctx); } catch { }
                }
                throw;
            }
        }

        public void UpdateLoudness(double loudnessDb)
        {
            double vol;
            bool isLossless;
            lock (_stateLock)
            {
                if (_disposed) return;
                _loudnessDb = loudnessDb;
                vol = Volume;
                isLossless = _isLossless;
                if (Volatile.Read(ref _ctx) == IntPtr.Zero) return;
            }
            double gainDb = MpvPlayer.ComputeEffectiveVolumeGainDb(vol, loudnessDb, isLossless, wasapiExclusive: false);
            Cmd("set", "volume-gain", gainDb.ToString("0.##", CultureInfo.InvariantCulture));
        }

        private void SyncVolumeGainCmd(double vol)
        {
            double? ldb;
            bool isLossless;
            lock (_stateLock)
            {
                ldb = _loudnessDb;
                isLossless = _isLossless;
            }
            double gainDb = MpvPlayer.ComputeEffectiveVolumeGainDb(vol, ldb, isLossless, wasapiExclusive: false);
            Cmd("set", "volume-gain", gainDb.ToString("0.##", CultureInfo.InvariantCulture));
        }

        private void Loop()
        {
            while (!_disposed)
            {
                var ctx = Volatile.Read(ref _ctx);
                if (ctx == IntPtr.Zero) { ReadyTcs.TrySetResult(false); return; }
                var evPtr = mpv_wait_event(ctx, 0.5);
                if (evPtr == IntPtr.Zero) continue;
                var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);
                if (ev.event_id == EventId.Shutdown) { ReadyTcs.TrySetResult(false); return; }
                if (ev.event_id == EventId.FileLoaded)
                {
                    _fileLoaded = true;
                    if (Paused) ReadyTcs.TrySetResult(true);
                    continue;
                }
                if (ev.event_id == EventId.PlaybackRestart)
                {
                    ReadyTcs.TrySetResult(true);
                    App.WakeUi();
                    continue;
                }
                if (ev.event_id == EventId.EndFile)
                {
                    var ef = Marshal.PtrToStructure<MpvEventEndFile>(ev.data);
                    if (ef.reason == 4)
                    {
                        ReadyTcs.TrySetResult(false);
                        var key = Key;
                        App.Post(() => { if (_all.TryGetValue(key, out var now) && ReferenceEquals(now, this)) Stop(key, saveToDb: false); });
                        return;
                    }
                    continue;
                }
                if (ev.event_id == EventId.PropertyChange)
                {
                    var p = Marshal.PtrToStructure<MpvEventProperty>(ev.data);
                    if (p.data == IntPtr.Zero) continue;
                    switch (ev.reply_userdata)
                    {
                        case 1:
                            if (_fileLoaded) Volatile.Write(ref _timePos, Marshal.PtrToStructure<double>(p.data));
                            break;
                        case 2:
                            Volatile.Write(ref _duration, Marshal.PtrToStructure<double>(p.data));
                            break;
                        case 3:
                            Paused = Marshal.ReadInt32(p.data) != 0;
                            PausedSince = Paused ? Environment.TickCount64 : 0;
                            App.WakeUi();
                            break;
                        case 4:
                            Muted = Marshal.ReadInt32(p.data) != 0;
                            App.WakeUi();
                            break;
                    }
                }
            }
            ReadyTcs.TrySetResult(false);
        }

        private static void SetProp(IntPtr ctx, string n, string v) => mpv_set_property_string(ctx, n, v);

        public void Cmd(params string[] args)
        {
            lock (_stateLock)
            {
                var ctx = Volatile.Read(ref _ctx);
                if (ctx == IntPtr.Zero || _disposed) return;
                var ptrs = new IntPtr[args.Length + 1];
                try
                {
                    for (int i = 0; i < args.Length; i++) ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                    mpv_command_async(ctx, 0, ptrs);
                }
                finally
                {
                    for (int i = 0; i < args.Length; i++) Marshal.FreeCoTaskMem(ptrs[i]);
                }
            }
        }

        public void TogglePause()
        {
            bool next;
            lock (_stateLock)
            {
                next = !Paused;
                _wantPaused = next;
                Paused = next;
                if (Volatile.Read(ref _ctx) == IntPtr.Zero) return;
            }
            Cmd("set", "pause", next ? "yes" : "no");
        }

        public void SetPause(bool p)
        {
            lock (_stateLock)
            {
                _wantPaused = p;
                Paused = p;
                if (Volatile.Read(ref _ctx) == IntPtr.Zero) return;
            }
            Cmd("set", "pause", p ? "yes" : "no");
        }

        public void SetMute(bool m)
        {
            lock (_stateLock)
            {
                _wantMuted = m;
                Muted = m;
                if (Volatile.Read(ref _ctx) == IntPtr.Zero) { App.WakeUi(); return; }
            }
            Cmd("set", "mute", m ? "yes" : "no");
            App.WakeUi();
        }

        public void ToggleMute()
        {
            bool next;
            lock (_stateLock)
            {
                next = !Muted;
                _wantMuted = next;
                Muted = next;
                if (Volatile.Read(ref _ctx) == IntPtr.Zero) return;
            }
            Cmd("set", "mute", next ? "yes" : "no");
        }

        public void SetVolumeSmooth(int target, bool autoUnmute = true)
        {
            target = Math.Clamp(target, 0, MpvPlayer.MaxVolume);
            int start;
            lock (_stateLock)
            {
                start = Volume;
                _wantVol = target;
                Volume = target;
                if (autoUnmute && target > 0 && Muted)
                {
                    Muted = false;
                    _wantMuted = false;
                    if (Volatile.Read(ref _ctx) != IntPtr.Zero) Cmd("set", "mute", "no");
                }
                if (Volatile.Read(ref _ctx) == IntPtr.Zero) { App.WakeUi(); return; }
            }
            var delta = target - start;
            if (Math.Abs(delta) <= 2)
            {
                Interlocked.Increment(ref _volRampGen);
                if (delta > 0) SyncVolumeGainCmd(target);
                Cmd("set", "volume", target.ToString(CultureInfo.InvariantCulture));
                if (delta <= 0) SyncVolumeGainCmd(target);
                App.WakeUi();
                return;
            }
            var gen = Interlocked.Increment(ref _volRampGen);
            _ = Task.Run(async () =>
            {
                const int steps = 5;
                for (int i = 1; i <= steps; i++)
                {
                    if (gen != Volatile.Read(ref _volRampGen) || _disposed) return;
                    double t = (double)i / steps;
                    double v = i == steps ? target : Math.Round(start + delta * (1.0 - (1.0 - t) * (1.0 - t)), 1);
                    if (delta > 0) SyncVolumeGainCmd(v);
                    Cmd("set", "volume", v.ToString("0.#", CultureInfo.InvariantCulture));
                    if (delta <= 0) SyncVolumeGainCmd(v);
                    if (i < steps) await Task.Delay(16);
                }
            });
            App.WakeUi();
        }

        public void Dispose()
        {
            ReadyTcs.TrySetResult(false);
            IntPtr ctx;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                ctx = Interlocked.Exchange(ref _ctx, IntPtr.Zero);
            }
            if (ctx != IntPtr.Zero)
            {
                try
                {
                    mpv_wakeup(ctx);
                    _thread?.Join(800);
                    mpv_terminate_destroy(ctx);
                }
                catch { }
            }
        }
    }

    private static readonly ConcurrentDictionary<string, Instance> _all = new();

    public static bool Has(string key) => _all.ContainsKey(key);
    public static bool HasVideo(string videoId) => _all.Values.Any(i => i.VideoId == videoId);
    public static bool IsPlaying(string videoId) => _all.TryGetValue(videoId, out var i) && !i.Paused;
    public static bool IsPaused(string videoId) => _all.TryGetValue(videoId, out var i) && i.Paused;
    public static bool IsMuted(string videoId) => _all.TryGetValue(videoId, out var i) && i.Muted;
    public static bool IsLoading(string videoId) => _all.TryGetValue(videoId, out var i) && i.Loading;
    public static int GetVolume(string videoId) => _all.TryGetValue(videoId, out var i) ? i.Volume : Math.Clamp(AppSettings.Current.Volume, 0, MpvPlayer.MaxVolume);
    public static double GetTimePos(string videoId) => _all.TryGetValue(videoId, out var i) ? i.LivePos() : 0;
    public static double GetDuration(string videoId) => _all.TryGetValue(videoId, out var i) ? i.Duration : 0;
    /// <summary>Test hook: the speed mpv really plays this background tab at (0 = no player).</summary>
    internal static double SpeedOf(string key)
        => _all.TryGetValue(key, out var i) && i.RawHandle is var h && h != IntPtr.Zero && mpv_get_property(h, "speed", Format.Double, out double v) >= 0 ? v : 0;
    public static void SetMute(string key, bool mute)
    {
        if (_all.TryGetValue(key, out var inst)) inst.SetMute(mute);
    }
    public static void AdjustVolume(string videoId, int delta, bool autoUnmute = true)
    {
        if (_all.TryGetValue(videoId, out var i)) i.SetVolumeSmooth(i.Volume + delta, autoUnmute);
    }
    public static int ActiveCount => _all.Values.Count(i => !i.Paused);

    /// <summary>Highest volume among actively playing (unpaused &amp; unmuted) background instances, or 0 if none.</summary>
    public static int MaxAudibleVolume()
    {
        int best = 0;
        foreach (var inst in _all.Values)
        {
            if (!inst.Paused && !inst.Muted && inst.Volume > best)
                best = inst.Volume;
        }
        return best;
    }

    /// <summary>The background player for this key gave up (no instance, or its start ended without sound, e.g. the main
    /// player holds the device in WASAPI exclusive mode). A start that is only slow is not a failure.</summary>
    public static bool Failed(string key)
        => !_all.TryGetValue(key, out var inst) || (inst.ReadyTcs.Task.IsCompleted && !inst.ReadyTcs.Task.Result);

    public static async Task<bool> WaitReadyAsync(string key, int timeoutMs = 65)
    {
        if (!_all.TryGetValue(key, out var inst)) return false;
        if (inst.ReadyTcs.Task.IsCompleted) return inst.ReadyTcs.Task.Result;
        var completed = await Task.WhenAny(inst.ReadyTcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        return ReferenceEquals(completed, inst.ReadyTcs.Task) && inst.ReadyTcs.Task.Result;
    }

    public static bool TryGetActive(out string videoId, out double pos, out double dur)
    {
        foreach (var inst in _all.Values)
        {
            if (!inst.Paused && !inst.Loading)
            {
                videoId = inst.VideoId;
                pos = inst.LivePos();
                dur = inst.Duration;
                return true;
            }
        }
        videoId = ""; pos = 0; dur = 0;
        return false;
    }

    private static bool TryResolveSync(string videoId, BgHandoffHint hint, out string? local, out StreamInfo? stream, out bool isLossless, out double? loudnessDb)
    {
        local = null;
        stream = null;
        isLossless = false;
        loudnessDb = hint.LoudnessDb ?? MpvPlayer.ResolveLoadLoudnessDb(videoId);

        if (!string.IsNullOrEmpty(hint.DirectAudioUrl))
        {
            if (File.Exists(hint.DirectAudioUrl))
            {
                local = hint.DirectAudioUrl;
                isLossless = hint.IsLossless || (loudnessDb == null && IsLosslessPath(local));
                return true;
            }
            isLossless = hint.IsLossless;
            stream = new StreamInfo(videoId, hint.DirectAudioUrl, hint.DirectAudioUrl, new Dictionary<string, string>(), "", 0, DateTime.UtcNow)
            {
                LoudnessDb = loudnessDb
            };
            return true;
        }

        if ((AppSettings.Current.LosslessAutoUpgrade || AppSettings.Current.AudioOnlyMode)
            && MediaCache.FindLossless(videoId) is { Complete: true } flac)
        {
            var flacUrl = StreamProxy.Instance.RegisterCached(flac);
            stream = new StreamInfo(videoId, flacUrl, flacUrl, new Dictionary<string, string>(), "", 0, DateTime.UtcNow);
            isLossless = true;
            loudnessDb = null;
            return true;
        }

        if (Downloader.Instance.IsDownloaded(videoId, out var dl) && !string.IsNullOrEmpty(dl?.File))
        {
            local = dl.File;
            isLossless = loudnessDb == null && IsLosslessPath(local);
            return true;
        }

        if (QuickStream.TryGet(videoId) is { } qs)
        {
            stream = qs;
            loudnessDb = qs.LoudnessDb ?? loudnessDb;
            return true;
        }

        if (Resolver.Instance.TryGet(videoId) is { } rs)
        {
            stream = rs;
            loudnessDb = rs.LoudnessDb ?? loudnessDb;
            return true;
        }

        if (MediaCache.Find(videoId, AppSettings.Current.PlayerQuality) is { } cached)
        {
            var proxy = StreamProxy.Instance;
            var targetCached = cached.Audio ?? cached.Video;
            var cUrl = proxy.RegisterCached(targetCached);
            loudnessDb = cached.LoudnessDb ?? loudnessDb;
            stream = new StreamInfo(videoId, cUrl, cUrl, new Dictionary<string, string>(), "", 0, DateTime.UtcNow)
            {
                Vitag = cached.Video.Itag,
                Aitag = cached.Audio?.Itag ?? 0,
                LoudnessDb = loudnessDb,
            };
            if (!targetCached.Complete)
            {
                int vi = cached.Video.Itag, ai = cached.Audio?.Itag ?? 0;
                _ = Task.Run(async () => { try { await QuickStream.GetExactAsync(videoId, vi, ai).ConfigureAwait(false); } catch { } });
            }
            return true;
        }

        return false;
    }

    /// <summary>Starts playing videoId in a background audio player (or resumes it if already loaded).</summary>
    public static void Play(string key, double? startOverride = null, int? volumeOverride = null, bool? muteOverride = null, BgHandoffHint hint = default)
    {
        var split = key.IndexOf('|');
        var videoId = split >= 0 ? key[(split + 1)..] : key;
        if (string.IsNullOrEmpty(videoId)) return;
        W.SetEcoQoS(false); // sound is about to play: never on throttled cores
        if (_all.TryGetValue(key, out var existing))
        {
            if (volumeOverride.HasValue) existing.SetVolumeSmooth(volumeOverride.Value);
            if (muteOverride.HasValue) existing.SetMute(muteOverride.Value);
            existing.SetPause(false);
            App.Invalidate();
            return;
        }
        // Keep RAM bounded: cap simultaneous background mpv instances
        while (_all.Count >= MaxInstances)
        {
            var victim = _all.Values.OrderByDescending(i => i.Paused).ThenBy(i => i.CreatedAt).FirstOrDefault();
            if (victim == null) break;
            var victimKey = _all.FirstOrDefault(kv => ReferenceEquals(kv.Value, victim)).Key;
            if (victimKey != null) Stop(victimKey);
        }
        var start = startOverride ?? Shell.GetSavedTabPos(videoId) ?? Db.ResumePosition(videoId) ?? 0;
        var inst = new Instance(key, videoId, start, volumeOverride, muteOverride) { Speed = hint.Speed };
        if (!_all.TryAdd(key, inst)) return;
        App.Invalidate();

        if (TryResolveSync(videoId, hint, out var syncLocal, out var syncStream, out bool syncLossless, out double? syncLdb))
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_all.TryGetValue(key, out var current) || !ReferenceEquals(current, inst))
                    {
                        inst.Dispose();
                        return;
                    }
                    inst.Start(syncLocal, syncStream, "https://www.youtube.com/watch?v=" + videoId, start, syncLossless, syncLdb);
                    if (!syncLossless && syncLdb == null && videoId.Length == 11)
                    {
                        _ = Task.Run(async () =>
                        {
                            var fetched = await QuickStream.EnsureLoudnessAsync(videoId).ConfigureAwait(false);
                            if (fetched is { } val)
                            {
                                Db.CacheSetLoudness(videoId, val);
                                inst.UpdateLoudness(val);
                            }
                        });
                    }
                }
                catch (Exception e)
                {
                    Paths.Log($"bg play {videoId}: {e.Message}");
                    if (_all.TryGetValue(key, out var current) && ReferenceEquals(current, inst))
                        App.Post(() => { if (_all.TryGetValue(key, out var now) && ReferenceEquals(now, inst)) Stop(key, saveToDb: false); });
                    else
                        inst.Dispose();
                }
            });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                StreamInfo? stream = null;
                try { stream = await QuickStream.GetAsync(videoId).ConfigureAwait(false); } catch { }
                if (stream == null)
                {
                    try { stream = await Resolver.Instance.GetAsync(videoId).ConfigureAwait(false); } catch { }
                }
                if (!_all.TryGetValue(key, out var current) || !ReferenceEquals(current, inst))
                {
                    inst.Dispose();
                    return;
                }
                inst.Start(null, stream, "https://www.youtube.com/watch?v=" + videoId, start, isLossless: false, stream?.LoudnessDb);
            }
            catch (Exception e)
            {
                Paths.Log($"bg play {videoId}: {e.Message}");
                if (_all.TryGetValue(key, out var current) && ReferenceEquals(current, inst))
                    App.Post(() => { if (_all.TryGetValue(key, out var now) && ReferenceEquals(now, inst)) Stop(key, saveToDb: false); });
                else
                    inst.Dispose();
            }
        });
    }

    public static void TogglePause(string videoId)
    {
        if (_all.TryGetValue(videoId, out var inst)) inst.TogglePause();
        else Play(videoId);
        App.Invalidate();
    }

    public static void ToggleMute(string videoId)
    {
        if (_all.TryGetValue(videoId, out var inst)) inst.ToggleMute();
        App.Invalidate();
    }

    /// <summary>Stops the background player for videoId and optionally saves its position to DB (without creating ghost rows).</summary>
    public static double Stop(string videoId, bool saveToDb = true)
    {
        if (!_all.TryRemove(videoId, out var inst)) return 0;
        var pos = inst.LivePos();
        var dur = inst.Duration;
        Shell.BgStopped(videoId, pos, inst.Paused);
        if (saveToDb && pos > 2)
        {
            var id = inst.VideoId;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Db.UpdateLatestPosition(id, pos, dur); }
                catch { }
            });
        }
        inst.Cmd("set", "mute", "yes");
        inst.Cmd("set", "pause", "yes");
        ThreadPool.QueueUserWorkItem(_ => inst.Dispose());
        App.Invalidate();
        return pos;
    }

    /// <summary>Frees any background player that has been paused for >15 seconds (its position stays saved in DB).</summary>
    public static void ReapIdle()
    {
        var now = Environment.TickCount64;
        foreach (var kv in _all)
        {
            var inst = kv.Value;
            if (!inst.Loading && inst.Paused && inst.PausedSince > 0 && now - inst.PausedSince > 15_000)
                Stop(kv.Key);
        }
    }

    public static void ApplyAudioDsp(bool syncSpeed = false)
    {
        var s = AppSettings.Current;
        var pitchCorr = (s.AudioFxEnabled && s.FxTapePitch) ? "no" : "yes";
        var spd = (s.AudioFxEnabled ? Math.Clamp(s.FxSpeed, 0.5f, 2.0f) : 1.0f).ToString("0.###", CultureInfo.InvariantCulture);
        foreach (var inst in _all.Values)
        {
            var af = AudioDsp.BuildFilterGraph(s, bypassStableVol: s.AudioOnlyMode);
            inst.Cmd("set", "af", af);
            inst.Cmd("set", "audio-pitch-correction", pitchCorr);
            if (syncSpeed) inst.Cmd("set", "speed", spd);
        }
    }

    public static void StopAll()
    {
        foreach (var id in _all.Keys.ToArray()) Stop(id);
    }

    public static void DisposeAll()
    {
        _shuttingDown = true;
        foreach (var kv in _all.ToArray())
        {
            if (_all.TryRemove(kv.Key, out var inst)) inst.Dispose();
        }
        var sctx = Interlocked.Exchange(ref _standbyCtx, IntPtr.Zero);
        if (sctx != IntPtr.Zero)
        {
            try { mpv_terminate_destroy(sctx); } catch { }
        }
    }

    /// <summary>
    /// End-to-end verification of:
    /// 1) Downloaded-video SQLite loudness upsert (`Db.CacheSetLoudness` without prior `cache_video` row)
    ///    and 0.000 dB gain parity between `MpvPlayer.Load` (`ResolveLoadLoudnessDb`) and `BgPlayers` at 118% and 200% Turbo Volume.
    /// 2) Pre-warmed standby `BgPlayers` live WASAPI handoff (`PlaybackRestart` readiness latency &amp; exact live `volume-gain` readback).
    /// </summary>
    public static (bool Ok, string Summary) SelfTestSeamlessHandoff()
    {
        const string testVid = "__bgtest01_";
        const string testKey = "selftest|" + testVid;
        var tmpWav = Path.Combine(Path.GetTempPath(), $"flux-bghandoff-{Guid.NewGuid():N}.wav");
        try
        {
            // 1. Verify SQLite upsert for downloaded videos & exact 0.00 dB MpvPlayer <-> BgPlayers gain parity
            Db.CacheDelete(testVid);
            Db.CacheSetLoudness(testVid, 6.66);
            Db.Flush();
            double? resolvedLdb = MpvPlayer.ResolveLoadLoudnessDb(testVid);
            if (resolvedLdb == null || Math.Abs(resolvedLdb.Value - 6.66) > 0.01)
                return (false, $"ResolveLoadLoudnessDb failed after CacheSetLoudness: got {resolvedLdb?.ToString("0.##") ?? "null"}");

            double mpvGain118 = MpvPlayer.ComputeEffectiveVolumeGainDb(118, resolvedLdb, isLossless: false, wasapiExclusive: false);
            double mpvGain200 = MpvPlayer.ComputeEffectiveVolumeGainDb(200, resolvedLdb, isLossless: false, wasapiExclusive: false);
            double flacGain118 = MpvPlayer.ComputeEffectiveVolumeGainDb(118, resolvedLdb, isLossless: true, wasapiExclusive: false);
            if (Math.Abs(mpvGain118 - (-8.708)) > 0.03 || Math.Abs(flacGain118 - (-3.548)) > 0.03)
                return (false, $"unexpected gain formula: mpv118={mpvGain118:0.00}dB, flac118={flacGain118:0.00}dB");

            // 2. Synthesize 0.8s 48kHz stereo WAV and warm standby context
            const int sr = 48000, ch = 2, frames = 38400;
            using (var bw = new BinaryWriter(File.Create(tmpWav)))
            {
                int dataBytes = frames * ch * 2;
                bw.Write("RIFF"u8); bw.Write(36 + dataBytes); bw.Write("WAVEfmt "u8);
                bw.Write(16); bw.Write((short)1); bw.Write((short)ch); bw.Write(sr);
                bw.Write(sr * ch * 2); bw.Write((short)(ch * 2)); bw.Write((short)16);
                bw.Write("data"u8); bw.Write(dataBytes);
                for (int f = 0; f < frames; f++)
                {
                    short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * f / sr) * 12000.0);
                    bw.Write(s); bw.Write(s);
                }
            }

            PrewarmStandby();
            var warmWait = Stopwatch.StartNew();
            while (Volatile.Read(ref _standbyCtx) == IntPtr.Zero && warmWait.ElapsedMilliseconds < 1500)
                Thread.Sleep(5);

            var sw = Stopwatch.StartNew();
            Play(testKey, startOverride: 0.0, volumeOverride: 118, muteOverride: true, hint: new BgHandoffHint(tmpWav, null, IsLossless: false));
            bool ready = WaitReadyAsync(testKey, timeoutMs: 1200).GetAwaiter().GetResult();
            double readyMs = sw.Elapsed.TotalMilliseconds;
            if (!ready || !_all.TryGetValue(testKey, out var inst) || inst.RawHandle == IntPtr.Zero)
                return (false, $"BgPlayers WaitReadyAsync failed (ready={ready}, ms={readyMs:0.0})");

            static string? ReadProp(IntPtr c, string n)
            {
                var p = mpv_get_property_string(c, n);
                if (p == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUTF8(p); }
                finally { mpv_free(p); }
            }

            var ctx = inst.RawHandle;
            string ao = ReadProp(ctx, "current-ao") ?? "";
            mpv_get_property(ctx, "volume", Format.Double, out double liveVol118);
            mpv_get_property(ctx, "volume-gain", Format.Double, out double liveGain118);
            double diff118 = Math.Abs(liveGain118 - mpvGain118);
            if (ao != "wasapi" || Math.Abs(liveVol118 - 118.0) > 0.5 || diff118 > 0.05)
                return (false, $"BgPlayers live mismatch at 118%: ao='{ao}', vol={liveVol118:0.#}, bgGain={liveGain118:0.00}dB vs mpvGain={mpvGain118:0.00}dB");

            // 3. Verify background Turbo Volume adjustment (118% -> 200%) updates volume-gain in lockstep (100% silent!)
            AdjustVolume(testKey, +82, autoUnmute: false);
            var rampWait = Stopwatch.StartNew();
            double liveVol200 = 0, liveGain200 = 0;
            while (rampWait.ElapsedMilliseconds < 350)
            {
                mpv_get_property(ctx, "volume", Format.Double, out liveVol200);
                mpv_get_property(ctx, "volume-gain", Format.Double, out liveGain200);
                if (Math.Abs(liveVol200 - 200.0) < 0.5 && Math.Abs(liveGain200 - mpvGain200) < 0.06)
                    break;
                Thread.Sleep(12);
            }
            if (Math.Abs(liveVol200 - 200.0) > 0.5 || Math.Abs(liveGain200 - mpvGain200) > 0.06)
                return (false, $"BgPlayers turbo 200% mismatch: vol={liveVol200:0.#}, bgGain={liveGain200:0.00}dB vs mpvGain={mpvGain200:0.00}dB");

            return (true, $"ao={ao}, handoffReady={readyMs:0.0}ms, gain118={liveGain118:0.00}dB (diff={diff118:0.00}dB), turbo200={liveGain200:0.00}dB");
        }
        finally
        {
            Stop(testKey, saveToDb: false);
            try { Db.CacheDelete(testVid); } catch { }
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }
}
