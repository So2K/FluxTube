using FluxTube.Models;
using FluxTube.Services;

namespace FluxTube.Player;

/// <summary>Starts playback, remembers position per video, skips SponsorBlock segments.</summary>
public sealed class PlaybackTracker
{
    public static PlaybackTracker Instance { get; } = new();

    private readonly MpvPlayer _p = MpvPlayer.Instance;
    private long _sessionId;
    private double _lastSavedAt;
    private double _lastPos;
    private DateTime _lastSaveTime;
    private List<Extras.Segment> _segments = [];
    private readonly HashSet<int> _skipped = [];
    // every Play gets a number: whatever an older Play left running (link lookups, segment requests) sees a newer
    // number and drops its result, also when the same video was started again
    private int _gen;
    // the player's clock belongs to this session only after its file has loaded and reported a time of its own;
    // before that it still shows the previous video, and saving it would move this video's resume point
    private bool _fileLoaded, _timeValid;
    private double _startPos;

    public VideoItem? Current { get; private set; }
    public string? CurrentSource { get; private set; }
    public bool IsLocal { get; private set; }
    public event Action? CurrentChanged;
    public event Action<string>? PlaybackUnavailable;
    public event Action? VerificationRequired;

    private long _clickAt, _clickAt2;
    private bool _frameLogged = true;
    private double Elapsed() => System.Diagnostics.Stopwatch.GetElapsedTime(_clickAt != 0 ? _clickAt : _clickAt2).TotalMilliseconds;

    private PlaybackTracker()
    {
        _p.TimeChanged += OnTime;
        _p.EndOfFile += _ =>
        {
            Save(force: true);
            // Detect premature stream truncation (e.g. expired URL cutting off mid-video) and recover cleanly
            if (!IsLocal && _timeValid && _p.Duration > 20 && _p.Duration - _p.TimePos > 4.0)
                OnLoadFailed("stream truncated early");
        };
        _p.FileLoaded += () =>
        {
            if (Current == null || _p.CurrentVideoId != Current.VideoId) return;
            if (_clickAt != 0) Paths.Log($"ttff {Current.VideoId}: first frame data {Elapsed():0} ms after click");
            Retrying = false;
            _fileLoaded = true;
            if (_clickAt != 0) _frameLogged = false;
            _clickAt2 = _clickAt != 0 ? _clickAt : _clickAt2; _clickAt = 0;
        };
        _p.LoadFailed += OnLoadFailed;
        _p.BufferingChanged += OnBufferingChanged;
        _p.VideoStalled += OnVideoStalled;
        _p.PlaybackHealthy += () => { _retryCount = 0; };
        StreamProxy.Instance.StreamDied += (key, reason) =>
        {
            var vid = key[..11];
            UiThread.Post(() =>
            {
                if (IsLocal || Current == null || Current.VideoId != vid || _p.IsLiveStream || !_fileLoaded) return;
                // a connection of the quality that was switched away from may fail late: the new stream is fine
                bool InUse(string? url) => url == null || !url.Contains("127.0.0.1", StringComparison.Ordinal) || url.Contains("/" + key, StringComparison.Ordinal);
                if (!InUse(_p.CurrentUrl) && !InUse(_p.CurrentAudioUrl) && (_p.StarterUrl == null || !InUse(_p.StarterUrl))) { Paths.Log($"proxy {key}: failed, but it is not the stream being played"); return; }
                Paths.Log($"proxy stream died {vid} at {_p.TimePos:F1}s ({reason}): triggering seamless recovery");
                OnLoadFailed("proxy stream died: " + reason);
            });
        };
        _p.PlaybackStarted += () =>
        {
            QuickStream.ClearForegroundStarting();
            if (Current == null || _p.CurrentVideoId != Current.VideoId) return;
            if (_frameLogged || _clickAt2 == 0) return;
            _frameLogged = true;
            int ms = (int)Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(_clickAt2).TotalMilliseconds);
            Paths.Log($"frame {Current.VideoId}: picture on screen {ms} ms after click");
            try { VideoStartMeasured?.Invoke(Current.VideoId, ms, _lastPlayVia); } catch { }
        };
    }

    public event Action<string, int, string>? VideoStartMeasured;

    /// <summary>The last failure is being retried, so the shell leaves the message to us.</summary>
    public bool Retrying { get; private set; }
    private string? _retried;
    private long _retriedAt;
    private int _retryCount;
    private int _bufGen;
    private string _lastPlayVia = "";
    private string? _lastPlayId;
    private long _lastPlayTick;

    /// <summary>Watchdog: if mpv gets stuck in paused-for-cache for >10s while playing, seamlessly refresh links and resume at the exact second.</summary>
    private void OnBufferingChanged(bool buffering)
    {
        var bg = Interlocked.Increment(ref _bufGen);
        if (!buffering || IsLocal || Current == null || _p.Paused) return;
        var gen = _gen;
        var id = Current.VideoId;
        var posAtStart = _timeValid ? _p.TimePos : _startPos;
        _ = Task.Run(async () =>
        {
            // A line slower than the video keeps buffering for a long time while data still arrives. Reloading then throws
            // the buffered part away and starts over: on a slow connection that became an endless loop. Only a link that
            // delivers (almost) nothing for 10 s is treated as dead.
            long bytesBefore = StreamProxy.CurrentVideoBytes;
            for (int round = 0; ; round++)
            {
                await Task.Delay(10_000);
                if (bg != Volatile.Read(ref _bufGen) || gen != _gen) return;
                long bytesNow = StreamProxy.CurrentVideoBytes;
                bool flowing = bytesNow - bytesBefore >= 192 * 1024;
                bytesBefore = bytesNow;
                if (flowing && round < 12)
                {
                    if (round == 0) Paths.Log($"buffering {id}: data is arriving, the line is slower than the video; waiting instead of reloading");
                    continue;
                }
                break;
            }
            UiThread.Post(() =>
            {
                if (bg != Volatile.Read(ref _bufGen) || gen != _gen || Current?.VideoId != id || IsLocal) return;
                if (!_p.Buffering || _p.Paused) return;
                if (Math.Abs(_p.TimePos - posAtStart) > 0.35) return; // making progress
                Paths.Log($"buffer stall {id} at {_p.TimePos:0.0}s: forcing fresh stream recovery");
                OnLoadFailed("prolonged buffer stall");
            });
        });
    }

    private void OnVideoStalled(string msg)
    {
        var v = Current;
        if (v == null) return;
        if (IsLocal)
        {
            // Local file wedged decoder: reload cleanly at exact timestamp (hwdec already switched to software by watchdog)
            var pos = _timeValid && _p.TimePos > 0.5 ? _p.TimePos : _lastPos;
            if (!string.IsNullOrEmpty(_p.CurrentUrl))
            {
                Paths.Log($"local video stall {v.VideoId} at {pos:F1}s: reloading with software decode");
                _p.Load(_p.CurrentUrl, v.VideoId, pos, _p.Paused);
            }
            return;
        }
        OnLoadFailed(msg);
    }

    /// <summary>
    /// The player could not make sense of what we fed it (a half-written cache file, a link that died mid-stream, or a prolonged stall).
    /// Forget everything known about this video and start it again from fresh links at the exact playback position.
    /// </summary>
    private void OnLoadFailed(string msg)
    {
        var v = Current;
        if (v == null || IsLocal) return;
        var id = v.VideoId;
        var now = Environment.TickCount64;
        bool escalateToResolver = _lastPlayVia == "quick" || _retryCount >= 1;
        if (_retried == id)
        {
            // Allow immediate escalation from QuickStream -> full yt-dlp Resolver; throttle later repeats cleanly.
            long minGap = (_retryCount == 1 && _lastPlayVia == "quick") ? 1_200 : 12_000;
            if (now - _retriedAt < minGap || _retryCount >= 3)
            {
                Paths.LogError("Playback", $"load failed {id}: {msg} -> retry stopped (count={_retryCount}, gap={now - _retriedAt}ms, via={_lastPlayVia})");
                bool inFlight = Retrying && _retryCount < 3; // a second report of the failure that is being dealt with
                if (inFlight) return;
                Retrying = false;
                if (TryPlayDownloadedSound(msg, _timeValid && _p.TimePos > 0.5 ? _p.TimePos : _lastPos, _p.Paused)) return;
                if (_retryCount >= 3)
                {
                    // Given up for good: say so instead of leaving a frozen picture with no message.
                    PlaybackUnavailable?.Invoke(L.T("Поток оборвался и не восстановился. Проверьте подключение и откройте видео ещё раз.",
                                                    "The stream broke and could not be recovered. Check your connection and open the video again."));
                }
                return;
            }
            _retryCount++;
        }
        else
        {
            _retried = id;
            _retryCount = 1;
        }
        Paths.LogConflict("Playback", $"load failed {id}: {msg} (attempt={_retryCount}, via={_lastPlayVia}, escalate={escalateToResolver})");
        _retriedAt = now;
        Retrying = true;
        var src = CurrentSource ?? "home";
        var resumeAt = _timeValid && _p.TimePos > 0.5 ? _p.TimePos : (_lastPos > 0.5 ? _lastPos : (double?)null);
        var gen = _gen;
        // A dead link, a stall or no network says nothing about the bytes on disk. Dropping the cache here deleted the
        // offline copy (and the downloaded FLAC) exactly when there was no network to fetch it again.
        bool dropCache = !msg.StartsWith("proxy stream died", StringComparison.Ordinal) && msg != "prolonged buffer stall";
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (dropCache) try { MediaCache.Drop(id); } catch (Exception e) { Paths.Log("drop cache: " + e.Message); }
            QuickStream.Forget(id);
            Resolver.Instance.Forget(id);
            StreamProxy.Instance.Forget(id);
            UiThread.Post(() =>
            {
                if (gen != _gen) return;
                Paths.Log($"retrying {id} with fresh links at {resumeAt ?? 0:0.0}s (attempt {_retryCount}{(escalateToResolver ? ", full yt-dlp" : "")})");
                Play(v, src, resumeAt, startPaused: _p.Paused, bypassQuickStream: escalateToResolver);
            });
        });
    }

    internal bool TestGiveUp(string why) => TryPlayDownloadedSound(why, _p.TimePos, _p.Paused);

    /// <summary>
    /// The stream is given up (offline, blocked, broken for good) but the sound of this video is downloaded: play that
    /// rather than nothing. Only as the last resort: a single hiccup of the stream must not cost the picture.
    /// </summary>
    private bool TryPlayDownloadedSound(string why, double pos, bool paused)
    {
        if (Current is not { } v || IsLocal) return false;
        if (!Downloader.Instance.IsDownloaded(v.VideoId, out var dl) || !dl!.IsAudioOnly || string.IsNullOrEmpty(dl.File)) return false;
        Paths.Log($"play {v.VideoId}: no stream ({why}), playing the downloaded sound");
        _gen++; // links still on their way belong to the stream that was given up
        IsLocal = true;
        IsPreview = false;
        Retrying = false;
        _lastPlayVia = "local";
        _p.Load(dl.File, v.VideoId, Math.Max(0, pos), paused);
        CurrentChanged?.Invoke();
        return true;
    }

    public void Play(VideoItem v, string source, double? startOverride = null, bool startPaused = false, bool bypassQuickStream = false)
    {
        var playNow = Environment.TickCount64;
        if (_lastPlayId == v.VideoId && playNow - _lastPlayTick < 1500 && !bypassQuickStream)
            Paths.LogConflict("Playback", $"duplicate Play({v.VideoId}, source={source}) within {playNow - _lastPlayTick}ms (prevGen={_gen})");
        _lastPlayId = v.VideoId;
        _lastPlayTick = playNow;
        // A Play long after the last failure is the user's, not a retry: start with a clean slate, or the next failure of
        // this video stopped at once without a single attempt.
        if (playNow - _retriedAt > 15_000) { _retried = null; _retryCount = 0; }
        Flush();
        var gen = ++_gen;
        Interlocked.Increment(ref _losslessGen);
        try { _losslessCts?.Cancel(); } catch { }
        _losslessAttemptedId = null;
        Retrying = false;
        _fileLoaded = _timeValid = false;
        Current = v;
        CurrentSource = source;
        _segments = [];
        _skipped.Clear();
        var start = startOverride ?? (v.IsShort ? 0 : Db.ResumePosition(v.VideoId) ?? 0); // a short always plays from its first frame
        _startPos = _lastPos = _lastSavedAt = start;
        _sessionId = Db.StartWatch(v, source);
        // the new history row carries the resume point from the start: a session that never gets to play keeps it
        if (start > 0) Db.UpdateWatch(_sessionId, null, null, start, 0, 0);
        _lastSaveTime = DateTime.UtcNow;

        _clickAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _frameLogged = false;
        QuickStream.NotifyForegroundStarting(v.VideoId, 1600);
        // a download of the sound only plays as the video only when sound is all that is wanted: otherwise the watch
        // page showed a black picture for a downloaded mix (the stream below has the picture)
        if (Downloader.Instance.IsDownloaded(v.VideoId, out var local)
            && (!local!.IsAudioOnly || AppSettings.Current.AudioOnlyMode || AppSettings.Current.PlayerQuality == "audio" || !_p.VideoEnabled))
        {
            IsLocal = true;
            IsPreview = false;
            _lastPlayVia = "local";
            MediaCache.Pinned = null;
            _p.Load(local!.File!, v.VideoId, start, startPaused);
            var dlId = v.VideoId;
            if (dlId.Length == 11 && QuickStream.LoudnessOf(dlId) == null && Db.CacheVideo(dlId)?.LoudnessDb == null)
            {
                _ = Task.Run(async () =>
                {
                    var ldb = await QuickStream.EnsureLoudnessAsync(dlId).ConfigureAwait(false);
                    if (ldb is { } val)
                    {
                        Db.CacheSetLoudness(dlId, val);
                        UiThread.Post(() => { if (gen == _gen) _p.UpdateContentLoudness(dlId, val); });
                    }
                });
            }
        }
        else
        {
            IsLocal = false;
            var id = v.VideoId;
            var quality = AppSettings.Current.PlayerQuality;
            MediaCache.Pinned = id;
            IsPreview = false;
            var quickReady = bypassQuickStream ? null : QuickStream.TryGet(id);
            var ready = quickReady ?? (bypassQuickStream ? null : Resolver.Instance.TryGet(id));
            var cached = (ready == null && !bypassQuickStream) ? MediaCache.Find(id, quality) : null;
            if (ready != null)
            {
                // 1. the link was resolved ahead of the click (QuickStream hover/viewport/disk cache or Resolver) -> 0ms synchronous start!
                _lastPlayVia = quickReady != null ? "quick-warm" : "resolver";
                IsPreview = ready.Preview;
                LoadFull(ready, v.Title, start, startPaused);
                Paths.Log($"play {id}: prefetched ({_lastPlayVia})");
                if (ready.Preview)
                {
                    // Same follow-up as the cold path: this quick link serves only the beginning of the video. Without it
                    // playback ran into the end of the preview, stalled and went through a full reload.
                    var pv = ready;
                    _ = Task.Run(async () =>
                    {
                        StreamInfo? full = null;
                        try { full = await Resolver.Instance.GetExactAsync(id, pv.Vitag, pv.Aitag); } catch { }
                        var same = full != null;
                        if (!same) try { full = await Resolver.Instance.GetAsync(id); } catch { }
                        UiThread.Post(() =>
                        {
                            if (gen != _gen) return;
                            IsPreview = false;
                            if (!same && full != null) LoadFull(full, v.Title, _timeValid ? _p.TimePos : _startPos, _p.Paused);
                            CurrentChanged?.Invoke();
                        });
                    });
                }
            }
            else if (cached != null)
            {
                // 2. played before: start from disk right now; a fresh link is only needed for parts not on disk
                _lastPlayVia = "cache";
                var proxy = StreamProxy.Instance;
                var cachedLoudness = cached.LoudnessDb ?? QuickStream.LoudnessOf(id);
                var s = new StreamInfo(id, proxy.RegisterCached(cached.Video), cached.Audio != null ? proxy.RegisterCached(cached.Audio) : null,
                    new Dictionary<string, string>(), v.Title, 0, DateTime.UtcNow) { Vitag = cached.Video.Itag, Aitag = cached.Audio?.Itag ?? 0, LoudnessDb = cachedLoudness };
                LoadFull(s, v.Title, start, startPaused);
                Paths.Log($"play {id}: from disk cache{(cached.Complete ? " (complete, offline)" : "")}");
                if (cachedLoudness == null)
                {
                    _ = Task.Run(async () =>
                    {
                        var ldb = await QuickStream.EnsureLoudnessAsync(id).ConfigureAwait(false);
                        if (ldb is { } val)
                            UiThread.Post(() => { if (gen == _gen) _p.UpdateContentLoudness(id, val); });
                    });
                }
                if (!cached.Complete)
                    _ = Task.Run(async () =>
                    {
                        if (gen != Volatile.Read(ref _gen)) return;
                        // a link for the same formats fills the gaps: one direct request, well under a second
                        StreamInfo? link = null;
                        if (!QuickStream.IsBlocked)
                            try { link = await QuickStream.GetExactAsync(id, s.Vitag, s.Aitag); } catch { }
                        if (gen != Volatile.Read(ref _gen)) return;
                        if (link != null)
                        {
                            if (link.LoudnessDb is { } ldbLink)
                                UiThread.Post(() => { if (gen == _gen) _p.UpdateContentLoudness(id, ldbLink); });
                            Paths.Log($"play {id}: link for the uncached parts ready after {Elapsed():0} ms");
                            return;
                        }
                        // The direct request was skipped (backoff, clients blocked) or refused: yt-dlp can still give a link
                        // for the very same formats. It lands in the same proxy entries, so nothing needs reloading.
                        try { link = await Resolver.Instance.GetExactAsync(id, s.Vitag, s.Aitag); } catch { }
                        if (gen != Volatile.Read(ref _gen)) return;
                        if (link != null) return;
                        // those exact formats are not offered any more: take what is (direct request first, yt-dlp last)
                        // and carry on from the same position
                        StreamInfo? fresh = null;
                        if (!QuickStream.IsBlocked)
                            try { fresh = await QuickStream.GetAsync(id); } catch { }
                        if (gen != Volatile.Read(ref _gen)) return;
                        if (fresh == null) try { fresh = await Resolver.Instance.GetAsync(id); } catch { }
                        if (gen != Volatile.Read(ref _gen)) return;
                        Paths.Log($"play {id}: cached formats are gone, {(fresh != null ? "switching to current ones" : "no link available")} after {Elapsed():0} ms");
                        if (fresh == null)
                        {
                            UiThread.Post(() => { if (gen == _gen) _p.ShowText(L.T("Нет связи с YouTube: доступна только сохранённая часть видео", "No connection to YouTube: only cached portion is available"), 5000); });
                            return;
                        }
                        UiThread.Post(() =>
                        {
                            if (gen != _gen) return;
                            if (fresh.Vitag == s.Vitag && fresh.Aitag == s.Aitag && !fresh.Preview && !fresh.IsLive) return; // same streams: the proxy already has the new link
                            LoadFull(fresh, v.Title, _timeValid ? _p.TimePos : _startPos, _p.Paused);
                        });
                    });
            }
            else
            {
                // 3. never opened: keep mpv's gpu-next VO/WASAPI pipeline warm (pause instead of tearing down via Stop!) while cut-through link resolves
                _p.SetPause(true);
                _ = Task.Run(async () =>
                {
                    StreamInfo? q = null;
                    if (!bypassQuickStream && AppSettings.Current.QuickStart)
                        try { q = await QuickStream.GetAsync(id); } catch { }
                    if (q != null)
                    {
                        UiThread.Post(() =>
                        {
                            if (gen != _gen) return;
                            _lastPlayVia = "quick";
                            IsPreview = q.Preview;
                            LoadFull(q, v.Title, start, startPaused);
                            Paths.Log($"play {id}: started after {Elapsed():0} ms ({(q.Preview ? "beginning only, proper link follows" : "direct link")})");
                        });
                        if (!q.Preview) return;
                        // only the beginning is served by that link: get the proper one for the same formats, the proxy carries on with it
                        StreamInfo? s = null;
                        try { s = await Resolver.Instance.GetExactAsync(id, q.Vitag, q.Aitag); } catch { }
                        var same = s != null;
                        if (!same) try { s = await Resolver.Instance.GetAsync(id); } catch { }
                        UiThread.Post(() =>
                        {
                            if (gen != _gen) return;
                            IsPreview = false;
                            if (same) Paths.Log($"play {id}: proper link after {Elapsed():0} ms, same formats, nothing to switch");
                            else if (s != null)
                            {
                                LoadFull(s, v.Title, _timeValid ? _p.TimePos : _startPos, _p.Paused);
                                Paths.Log($"play {id}: switched formats after {Elapsed():0} ms");
                            }
                            else _p.ShowText(L.T("Полная ссылка не получена: видео может остановиться. Обновите страницу (F5).", "Full stream link unavailable: playback may stop. Press F5 to refresh."), 6000);
                            CurrentChanged?.Invoke();
                        });
                    }
                    else
                    {
                        if (gen != Volatile.Read(ref _gen)) return;
                        StreamInfo? s = null;
                        try { s = await Resolver.Instance.GetAsync(id); } catch { }
                        if (gen != Volatile.Read(ref _gen)) return;
                        UiThread.Post(() =>
                        {
                            if (gen != _gen) return;
                            _lastPlayVia = "resolver";
                            if (s != null) LoadFull(s, v.Title, start, startPaused);
                            else
                            {
                                QuickStream.ClearForegroundStarting();
                                if (TryPlayDownloadedSound("no link", start, startPaused)) return;
                                _p.Stop();
                                var error = Resolver.Instance.FailureFor(id);
                                var needsLogin = error?.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase) == true
                                    || error?.Contains("not a bot", StringComparison.OrdinalIgnoreCase) == true;
                                PlaybackUnavailable?.Invoke(needsLogin
                                    ? L.T("YouTube запросил проверку. Пройдите её в открывшемся окне — FluxTube сохранит вход автоматически.",
                                          "YouTube requested verification. Complete it in the sign-in window — FluxTube will save your session automatically.")
                                    : L.T("Не удалось получить видеопоток YouTube. Проверьте подключение и попробуйте ещё раз.",
                                          "Could not load the YouTube video stream. Check your connection and try again."));
                                if (needsLogin) VerificationRequired?.Invoke();
                            }
                            Paths.Log($"play {id}: {(s != null ? "yt-dlp link" : "no playable link")} after {Elapsed():0} ms (no quick start)");
                        });
                    }
                });
            }
            Resolver.Instance.MarkWatched(v.VideoId);
        }
        if (start > 0 && startOverride == null) _p.ShowText(L.T($"Продолжение с {Fmt.Time(start)}", $"Resuming at {Fmt.Time(start)}"), 2000);
        CurrentChanged?.Invoke();

        if (AppSettings.Current.SponsorBlock || (source == "shorts" && ShortsAdBlocker.Enabled))
        {
            var id = v.VideoId;
            var isShort = source == "shorts";
            _ = Task.Run(async () =>
            {
                var segs = isShort
                    ? await Extras.ShortsSponsorSegmentsAsync(id)
                    : await Extras.SponsorSegmentsAsync(id);
                UiThread.Post(() =>
                {
                    if (gen != _gen) return;
                    _segments = segs;
                    CurrentChanged?.Invoke();
                    // If playback is already inside a sponsor segment when SponsorBlock responds, skip it immediately
                    if (_timeValid && !_p.Paused && !_p.IsLiveStream) OnTime(_p.TimePos);
                });
            });
        }
    }

    /// <summary>True while the quick 360p stand-in is on screen and full quality is still on its way.</summary>
    public bool IsPreview { get; private set; }
    public IReadOnlyList<Extras.Segment> Segments => _segments;
    private string? _countedPlay;
    private string? _losslessAttemptedId;
    private int _losslessGen;

    private void LoadFull(StreamInfo s, string? title, double start, bool keepPause)
    {
        _p.LoadStream(s, title, s.IsLive ? 0 : start, keepPause);
        if (s.IsLive) CurrentChanged?.Invoke();
        if (!s.IsLive && !IsLocal && s.VideoId.Length == 11 && _p.ContentLoudnessDb == null)
        {
            // Loudness unknown (yt-dlp path, or the fast path was in a backoff): keep asking until YouTube answers, so the
            // track does not stay at full level for its whole length.
            var lid = s.VideoId;
            var lgen = _gen;
            _ = Task.Run(async () =>
            {
                foreach (var waitMs in new[] { 0, 2500, 8000, 17000 })
                {
                    if (waitMs > 0) await Task.Delay(waitMs).ConfigureAwait(false);
                    if (lgen != _gen) return;
                    double? ldb = null;
                    try { ldb = await QuickStream.EnsureLoudnessAsync(lid).ConfigureAwait(false); } catch { }
                    if (ldb is { } val)
                    {
                        UiThread.Post(() => { if (lgen == _gen) _p.UpdateContentLoudness(lid, val); });
                        return;
                    }
                }
            });
        }
        if (_countedPlay != s.VideoId)
        {
            _countedPlay = s.VideoId;
            var q = AppSettings.Current.PlayerQuality;
            var ldb = s.LoudnessDb;
            ThreadPool.QueueUserWorkItem(_ => MediaCache.NotePlay(s.VideoId, q, s.Vitag, s.Aitag, ldb));
        }
        bool wantLossless = (AppSettings.Current.LosslessAutoUpgrade || AppSettings.Current.AudioOnlyMode)
            && !IsLocal && Current != null && !Current.IsShort && !Current.IsLive && _losslessAttemptedId != s.VideoId;
        if (wantLossless)
        {
            _losslessAttemptedId = s.VideoId;
            double dur = s.Duration > 0 ? s.Duration : ParseDuration(Current!.Duration);
            StartLosslessUpgrade(Current!, dur, manual: AppSettings.Current.AudioOnlyMode);
        }
    }

    /// <summary>Called when user enables Headphones / Audio-Only mode: immediately switches to attached FLAC or searches for it now.</summary>
    public void EnsureBestAudioForMusicMode()
    {
        if (Current == null || IsLocal || Current.IsShort || Current.IsLive) return;
        if (_p.IsLosslessAudio) return;
        if (_p.HasLosslessTrack)
        {
            _p.ToggleLosslessAB();
            CurrentChanged?.Invoke();
            return;
        }
        if (_p.LosslessSearching) return;
        _losslessAttemptedId = Current.VideoId;
        double dur = _p.Duration > 0 ? _p.Duration : ParseDuration(Current.Duration);
        StartLosslessUpgrade(Current, dur, manual: true);
    }

    private static double ParseDuration(string? d)
    {
        if (string.IsNullOrWhiteSpace(d)) return 0;
        var parts = d.Split(':');
        double total = 0;
        foreach (var p in parts)
        {
            if (!int.TryParse(p.Trim(), out var v) || v < 0) return 0;
            total = total * 60 + v;
        }
        return total;
    }

    /// <summary>
    /// Manual 1-click action from UI badge:
    ///  - if FLAC is already attached -> instant A/B toggle between FLAC and YouTube Opus;
    ///  - otherwise -> searches public/custom lossless sources right now and switches immediately when found.
    /// </summary>
    public string RequestOrToggleLossless()
    {
        if (Current == null || IsLocal) return "unavailable";
        if (_p.HasLosslessTrack)
        {
            bool nowFlac = _p.ToggleLosslessAB();
            CurrentChanged?.Invoke();
            return nowFlac ? "flac" : "youtube";
        }
        if (_p.LosslessSearching) return "searching";
        _losslessAttemptedId = Current.VideoId;
        double dur = _p.Duration > 0 ? _p.Duration : ParseDuration(Current.Duration);
        StartLosslessUpgrade(Current, dur, manual: true);
        return "searching";
    }

    public event Action<string, bool>? LosslessNotice;
    private CancellationTokenSource? _losslessCts;
    private static bool _shownOfflineFlacNotice;

    private void StartLosslessUpgrade(VideoItem v, double durationSec, bool manual)
    {
        var playGen = _gen;
        var lGen = Interlocked.Increment(ref _losslessGen);
        try { _losslessCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _losslessCts = cts;
        var ct = cts.Token;

        var id = v.VideoId;
        var title = v.Title;
        var channel = v.Channel;
        _p.LosslessSearching = true;
        _p.LosslessDownloadPercent = -1;
        CurrentChanged?.Invoke();

        _ = Task.Run(async () =>
        {
            try
            {
                // 1. Instant 0ms hit if 100% of FLAC is already in MediaCache on SSD!
                var cachedFlac = MediaCache.FindLossless(id);
                if (cachedFlac != null && cachedFlac.Complete)
                {
                    // Also mirror into permanent LocalLosslessFolder in background so it survives cache eviction
                    var cfPath = cachedFlac.Path;
                    var cfMime = cachedFlac.Mime;
                    _ = Task.Run(() => LosslessResolver.ArchiveToLocalFolder(id, cfPath, channel, title, cfMime));
                    var localUrl = StreamProxy.Instance.RegisterCached(cachedFlac);
                    int estKbps = (cachedFlac.Length > 0 && durationSec > 1) ? (int)Math.Round(cachedFlac.Length * 8.0 / durationSec / 1000.0) : 0;
                    UiThread.Post(() =>
                    {
                        if (playGen != _gen || lGen != Volatile.Read(ref _losslessGen)) return;
                        if (_p.CurrentVideoId != id)
                        {
                            _p.LosslessSearching = false;
                            CurrentChanged?.Invoke();
                            return;
                        }
                        _p.AttachLosslessTrack(localUrl, "Cache", autoSelect: true, expectedBitrateKbps: estKbps);
                        Paths.Log($"lossless {id}: instant 100% SSD attach ({estKbps} kbps)");
                        CurrentChanged?.Invoke();
                    });
                    return;
                }

                // 2. Resolve FLAC URL in background while YouTube Opus plays completely uninterrupted!
                var match = await LosslessResolver.ResolveAsync(id, title, channel, durationSec, manualRequest: manual, ct: ct).ConfigureAwait(false);
                if (match == null || ct.IsCancellationRequested)
                {
                    UiThread.Post(() =>
                    {
                        if (playGen != _gen || lGen != Volatile.Read(ref _losslessGen)) return;
                        _p.LosslessSearching = false;
                        _p.LosslessDownloadPercent = -1;
                        if (manual)
                        {
                            if (LosslessResolver.LastAllSourcesOffline)
                            {
                                if (!_shownOfflineFlacNotice)
                                {
                                    _shownOfflineFlacNotice = true;
                                    var msg = L.T("Публичные FLAC-серверы сейчас недоступны — укажите свой HiFi API в Настройках", "Public FLAC servers are currently offline — set custom HiFi API in Settings");
                                    _p.ShowText(msg, 2500);
                                    LosslessNotice?.Invoke(msg, false);
                                }
                            }
                            else
                            {
                                var msg = L.T("FLAC для этого трека не найден", "No Lossless FLAC found for this track");
                                _p.ShowText(msg, 2200);
                                LosslessNotice?.Invoke(msg, false);
                            }
                        }
                        CurrentChanged?.Invoke();
                    });
                    return;
                }

                // 2b. Local / NAS FLAC file: instant 0ms attach directly from disk/SMB with ZERO HTTP download!
                if (!match.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !match.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    double refDurLocal = match.DurationSec > 1 ? match.DurationSec : durationSec;
                    int localKbps = (match.ContentLength > 0 && refDurLocal > 1) ? (int)Math.Round(match.ContentLength * 8.0 / refDurLocal / 1000.0) : 0;
                    UiThread.Post(() =>
                    {
                        if (playGen != _gen || lGen != Volatile.Read(ref _losslessGen)) return;
                        if (_p.CurrentVideoId != id) { _p.LosslessSearching = false; CurrentChanged?.Invoke(); return; }
                        _p.AttachLosslessTrack(match.Url, match.SourceLabel, autoSelect: true, timingDiff: !match.ExactTiming, expectedBitrateKbps: localKbps);
                        _p.ShowText($"ULTRA FLAC · {match.SourceLabel}", 2000);
                        LosslessNotice?.Invoke($"ULTRA FLAC · {match.SourceLabel}", true);
                        CurrentChanged?.Invoke();
                    });
                    return;
                }

                long knownLen = cachedFlac?.Length > 0 ? cachedFlac.Length : match.ContentLength;
                var proxyUrl = StreamProxy.Instance.RegisterLossless(match.Url, id, knownLen, match.Mime, initialHead: match.InitialHead);
                double refDur = match.DurationSec > 1 ? match.DurationSec : durationSec;
                int matchKbps = (knownLen > 0 && refDur > 1) ? (int)Math.Round(knownLen * 8.0 / refDur / 1000.0) : 0;

                // 3. Download 100% of the FLAC to SSD in 3 parallel streams while YouTube keeps playing (ZERO interruptions!)
                UiThread.Post(() =>
                {
                    if (playGen != _gen || lGen != Volatile.Read(ref _losslessGen)) return;
                    _p.LosslessSearching = false;
                    _p.LosslessDownloadPercent = 1;
                    CurrentChanged?.Invoke();
                });

                bool ok = await StreamProxy.Instance.DownloadFullToCacheAsync(proxyUrl, pct =>
                {
                    if (playGen != _gen || lGen != Volatile.Read(ref _losslessGen)) return;
                    _p.LosslessDownloadPercent = pct;
                    UiThread.Post(() =>
                    {
                        if (playGen == _gen && lGen == Volatile.Read(ref _losslessGen)) CurrentChanged?.Invoke();
                    });
                }, ct).ConfigureAwait(false);

                if (!ok || ct.IsCancellationRequested)
                {
                    UiThread.Post(() =>
                    {
                        if (playGen == _gen && lGen == Volatile.Read(ref _losslessGen))
                        {
                            _p.LosslessDownloadPercent = -1;
                            CurrentChanged?.Invoke();
                        }
                    });
                    return;
                }

                // 4. 100% of FLAC is now on SSD! Archive permanently to LocalLosslessFolder (if configured) so it works offline forever!
                var doneCached = MediaCache.FindLossless(id);
                if (doneCached != null && doneCached.Complete)
                {
                    var dcPath = doneCached.Path;
                    var dcMime = doneCached.Mime;
                    var mArt = match.MatchedArtist;
                    var mTitle = match.MatchedTitle;
                    _ = Task.Run(() => LosslessResolver.ArchiveToLocalFolder(id, dcPath, mArt, mTitle, dcMime));
                }

                // Smoothly blend from YouTube Opus -> SSD FLAC with ZERO video/audio stall!
                UiThread.Post(() =>
                {
                    if (playGen != _gen || lGen != Volatile.Read(ref _losslessGen) || _p.CurrentVideoId != id) return;
                    // If the track is already in its last 5 seconds, keep it cached for next play instead of blending at the very end
                    bool nearEnd = _p.Duration > 15 && (_p.Duration - _p.TimePos) < 5.0;
                    bool autoSelect = !nearEnd && (manual || match.ExactTiming || AppSettings.Current.AudioOnlyMode);
                    _p.AttachLosslessTrack(proxyUrl, match.SourceLabel, autoSelect, timingDiff: !match.ExactTiming, expectedBitrateKbps: matchKbps);
                    if (autoSelect)
                        _p.ShowText($"ULTRA FLAC · {match.SourceLabel}", 2000);
                    CurrentChanged?.Invoke();
                });
            }
            catch (Exception ex)
            {
                Paths.Log($"lossless upgrade {id}: {ex.Message}");
                UiThread.Post(() =>
                {
                    if (playGen == _gen && lGen == Volatile.Read(ref _losslessGen))
                    {
                        _p.LosslessSearching = false;
                        _p.LosslessDownloadPercent = -1;
                        CurrentChanged?.Invoke();
                    }
                });
            }
        });
    }

    public void PlayFile(DownloadItem d)
    {
        // a piece is not the video: under the video's id it took over its place in the history and its resume point
        var ownId = d.IsClip ? null : d.VideoId;
        var v = new VideoItem { VideoId = ownId ?? d.File ?? d.Url, Title = d.Title, Channel = d.Channel };
        Flush();
        ++_gen;
        Interlocked.Increment(ref _losslessGen);
        _losslessAttemptedId = null;
        Retrying = false;
        _fileLoaded = _timeValid = false;
        Current = v;
        CurrentSource = "downloads";
        IsLocal = true;
        IsPreview = false;
        MediaCache.Pinned = null;
        _segments = [];
        _skipped.Clear();
        var start = ownId != null ? Db.ResumePosition(ownId) ?? 0 : 0;
        _startPos = _lastPos = _lastSavedAt = start;
        _sessionId = ownId != null ? Db.StartWatch(v, "downloads") : 0;
        if (_sessionId != 0 && start > 0) Db.UpdateWatch(_sessionId, null, null, start, 0, 0);
        _lastSaveTime = DateTime.UtcNow;
        _p.Load(d.File!, v.VideoId, start);
        CurrentChanged?.Invoke();
    }

    public void UpdateMeta(string? title, string? channel)
    {
        if (Current != null)
        {
            if (!string.IsNullOrWhiteSpace(title)) Current.Title = title;
            if (!string.IsNullOrWhiteSpace(channel)) Current.Channel = channel;
        }
        if (_sessionId == 0) return;
        Db.UpdateWatch(_sessionId, title, channel, _timeValid ? _p.TimePos : _startPos, _timeValid ? _p.Duration : 0, 0);
    }

    private long _lastSkipTick;

    private void OnTime(double t)
    {
        if (!_fileLoaded) return; // still the previous video's clock
        _timeValid = true;
        // Wait until at least one real video frame has rendered (in video mode) before auto-skipping SponsorBlock segments:
        // seeking while D3D11VA is still initializing frame 0 causes a frozen picture while audio jumps ahead!
        bool videoReadyForSkip = !_p.VideoEnabled || (_p.HasActiveVideo && _frameLogged);
        if (videoReadyForSkip && _segments.Count > 0 && !_p.IsLiveStream && Environment.TickCount64 - _lastSkipTick > 350)
        {
            for (int i = 0; i < _segments.Count; i++)
            {
                var s = _segments[i];
                if (s.ActionType != "skip") continue;
                if (t >= s.Start && t < s.End - 0.35 && !_skipped.Contains(i))
                {
                    _skipped.Add(i);
                    _lastSkipTick = Environment.TickCount64;
                    Save(force: true);  // what was watched up to the segment counts, the jump over it does not
                    var dur = _p.Duration;
                    double dest = s.End;
                    // Chain any immediately adjacent/overlapping skip segments into ONE single seek (prevents double-seek decoder stalls!)
                    bool chained;
                    do
                    {
                        chained = false;
                        for (int j = 0; j < _segments.Count; j++)
                        {
                            if (_skipped.Contains(j)) continue;
                            var next = _segments[j];
                            if (next.ActionType == "skip" && dest >= next.Start - 0.5 && dest < next.End - 0.35)
                            {
                                _skipped.Add(j);
                                dest = next.End;
                                chained = true;
                            }
                        }
                    } while (chained);

                    if (CurrentSource == "shorts" && dur > 2 && dest >= dur - 1.2) dest = 0.0;
                    else if (dur > 2 && dest >= dur - 0.4) dest = Math.Max(0, dur - 0.3);
                    _lastPos = dest;
                    // Exact seek. A keyframe seek (the global hr-seek=no) put the picture on the keyframe before the end of
                    // the segment, up to a whole GOP early, while mpv held the sound back until the real target: the last
                    // seconds of the ad played in silence (measured 2.4 s on a 4 s GOP). Exact starts both at the end.
                    _p.SeekExact(dest);
                    Paths.Log($"sponsorblock: skip {s.Category ?? "sponsor"} {t:F1}s -> {dest:F1}s");
                    _p.Command("script-message-to", "fluxosc", "flux-skipped",
                        s.Start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
                        s.Category ?? "sponsor");
                    break;
                }
            }
        }
        if (Math.Abs(t - _lastSavedAt) >= 5) Save(force: false);
    }

    /// <summary>Seeks back to a just-skipped SponsorBlock segment so the user can watch it without auto-skipping again.</summary>
    public void UnskipSegment(double startSeconds)
    {
        for (int i = 0; i < _segments.Count; i++)
        {
            if (Math.Abs(_segments[i].Start - startSeconds) < 2.0)
                _skipped.Add(i); // keep marked as skipped so OnTime never re-skips it
        }
        _lastPos = Math.Max(0, startSeconds);
        _p.SeekExact(_lastPos); // exact for the same reason as the skip: no silent run-in before the segment
    }

    /// <summary>When the user manually clicks/scrubs directly into a SponsorBlock ad segment, let them watch it without auto-skipping.</summary>
    public void OnManualSeek(double seconds)
    {
        for (int i = 0; i < _segments.Count; i++)
        {
            var s = _segments[i];
            if (seconds >= s.Start - 0.5 && seconds <= s.End)
                _skipped.Add(i);
        }
    }

    private void Save(bool force)
    {
        if (_sessionId == 0 || !_timeValid) return;
        var pos = _p.TimePos;
        var now = DateTime.UtcNow;
        var delta = Math.Max(0, Math.Min(pos - _lastPos, (now - _lastSaveTime).TotalSeconds * 4 + 1));
        if (!force && Math.Abs(pos - _lastSavedAt) < 5) return;
        Db.UpdateWatch(_sessionId, null, null, pos, _p.Duration, delta);
        _lastSavedAt = pos;
        _lastPos = pos;
        _lastSaveTime = now;
    }

    public void Flush()
    {
        Save(force: true);
        _sessionId = 0;
    }

    public void Stop()
    {
        Flush();
        ++_gen;
        Interlocked.Increment(ref _losslessGen);
        _losslessAttemptedId = null;
        Retrying = false;
        _fileLoaded = _timeValid = false;
        _p.Stop();
        MediaCache.Pinned = null;
        _countedPlay = null;
        Current = null;
        CurrentChanged?.Invoke();
    }
}
