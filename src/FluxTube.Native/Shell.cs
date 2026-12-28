using System.Diagnostics;
using FluxTube.Models;
using FluxTube.Pages;
using FluxTube.Player;
using FluxTube.Services;
using FeedPage = FluxTube.Pages.FeedPage;

namespace FluxTube;

public interface IPage
{
    string Tag { get; }
    int MainScroll { get; }
    void Draw(R r);
    void Shown();
    void Hidden();
    void Refresh();
}

/// <summary>Window chrome, navigation, the video surface placement and everything global.</summary>
public static class Shell
{
    private static readonly MpvPlayer P = MpvPlayer.Instance;
    private static readonly PlaybackTracker T = PlaybackTracker.Instance;

    private static readonly List<IPage> _back = [];
    private static readonly List<IPage> _forward = [];
    private static readonly Dictionary<string, IPage> _roots = new();
    private static IPage? _cur;
    private static Edit _search = null!;
    private static R _searchBox;
    private static int _suggestGen;
    private static Task? _mpvInit;
    private static int _playReqGen;

    private static bool _fullscreen;
    private static W.WINDOWPLACEMENT _savedPlacement;
    private static nint _savedStyle;

    private static R _videoRect, _videoClip, _hostRect;
    private static R? _miniVideoRect;
    private static float _videoRadius;
    private static long _fsAnimAt;
    private static R _fsFromRect;
    private static float _fsFromRadius;
    private static bool _videoWanted, _hostVisible;
    private static bool _npDragSeek, _npDragVol;
    private static double _npDragSeekTarget;
    private static long _npLastSeekAt, _npLastVolAt;
    private static string? _videoFor;
    private static W.RECT _hostPx;
    public static bool VideoReady { get; set; }

    private static string _toast = "";
    private static uint _toastColor;
    private static Action? _toastAction;
    private static long _toastUntil;
    private static R _toastRect;

    private static Process? _helper;
    private static DateTime _cookieStamp;
    private static bool _wasLoggedIn;
    private static bool _awaitingLogin;
    private static long _helperExitedAt;
    private static long _lastVolSfxAt, _volSaveDueAt, _suppressVolSfxUntil;
    private static bool _userMuted, _handoffMute, _pendingVideoRestore;
    private static int _handoffMuteGen;
    private static long _videoHiddenSince;

    /// <summary>Sets mpv mute programmatically with generation-guarded suppression so async libmpv events NEVER poison _userMuted.</summary>
    internal static void SetProgrammaticMute(bool mute, bool holdUntilFileLoaded = false)
    {
        int gen = ++_handoffMuteGen;
        _handoffMute = true;
        P.Command("set", "mute", mute ? "yes" : "no");
        if (!holdUntilFileLoaded)
            App.After(220, () => { if (_handoffMuteGen == gen) _handoffMute = false; });
    }

    private static void ClearPendingHandoff(bool restoreMute = true)
    {
        _pendingBgHandoff = null;
        _pendingBgVideoId = null;
        if (restoreMute && _handoffMute)
        {
            var owner = _mainTabKey != null ? _tabs.FirstOrDefault(t => t.Key == _mainTabKey) : null;
            SetProgrammaticMute(App.Mute || _userMuted || (owner is { CustomMuted: true }));
        }
    }
    public static bool UserMuted => _userMuted;
    public static string? MainTabKey => _mainTabKey;
    public static string? ActiveTabKey => _tab >= 0 && _tab < _tabs.Count ? _tabs[_tab].Key : null;

    /// <summary>Toggles zero-GPU Audio-Only Music Mode (suspends mpv video decoder immediately while keeping audio & waves).</summary>
    /// <summary>Completely reopens the currently open/playing video from scratch with fresh links (Ctrl+R / Reload button).</summary>
    public static void ReopenCurrentVideo()
    {
        var v = (_cur as WatchPage)?.Video ?? T.Current;
        if (v == null || string.IsNullOrEmpty(v.VideoId)) return;
        if (Pip.Active && T.Current?.VideoId != v.VideoId) return; // the floating window keeps its own video
        double pos = (P.CurrentVideoId == v.VideoId && P.TimePos > 1.0 && (P.Duration <= 0 || P.TimePos < P.Duration - 2.0)) ? P.TimePos : 0;
        bool wasPaused = P.Paused;
        QuickStream.Forget(v.VideoId);
        Resolver.Instance.Forget(v.VideoId);
        Toast(L.T("Переоткрываю видео…", "Reloading video…"), Th.Brand, 1600);
        // the player may be holding another tab's video: that one has to be handed over first, not just replaced
        if (_cur is WatchPage && (!CurrentTabOwnsMainPlayer || T.Current?.VideoId != v.VideoId)) { Play(v, "reload"); return; }
        T.Play(v, T.CurrentSource ?? "reload", pos, wasPaused);
    }

    public static void ToggleAudioOnlyMode()
    {
        var s = AppSettings.Current;
        s.AudioOnlyMode = !s.AudioOnlyMode;
        if (_tab >= 0 && _tab < _tabs.Count && _tabs[_tab].Kind == "video")
            _tabs[_tab].AudioOnly = s.AudioOnlyMode;
        s.Save();
        if (s.AudioOnlyMode)
        {
            _pendingVideoRestore = false;
            if (Pip.Active) Pip.Exit();
            if (_cur is not ShortsPage) P.SetVideoEnabled(false);
            PlaybackTracker.Instance.EnsureBestAudioForMusicMode();
            Toast(L.T("Режим «Только звук» включён — максимум качества (0% GPU)", "Audio-only mode on — maximum audio quality (0% GPU)"), Th.Good, 2400);
        }
        else
        {
            // a downloaded sound has no picture to bring back: take the stream, at the same place
            if (T.IsLocal && T.Current is { } snd && Downloader.Instance.IsDownloaded(snd.VideoId, out var sdl) && sdl!.IsAudioOnly && P.HasMedia)
            {
                var (at, wasPaused) = (P.TimePos, P.Paused);
                P.SetVideoEnabled(true); // first: with the picture off the tracker picks the sound file again
                VideoReady = false;
                T.Play(snd, T.CurrentSource ?? "tab", at, wasPaused);
            }
            // When switching back to video on WatchPage, defer SetVideoEnabled(true) until AfterFrame() makes
            // App.VideoHwnd visible & sized so mpv's D3D11 gpu-next VO never initializes on a hidden SW_HIDE HWND!
            if (!Pip.Active && _cur is WatchPage && P.HasMedia)
                _pendingVideoRestore = true;
            else
            {
                _pendingVideoRestore = false;
                P.SetVideoEnabled(true);
            }
            Toast(L.T("Видео возвращено", "Video restored"), Th.Sub, 1600);
        }
        PushPlayerState();
        Themes.SyncAdaptiveFromOpenVideo();
        App.Invalidate();
    }

    public static void StepVideoFrame(float wheelDelta)
    {
        if (!P.IsReady || !P.HasMedia || MathF.Abs(wheelDelta) < 0.01f) return;
        int steps = Math.Max(1, (int)MathF.Round(MathF.Abs(wheelDelta)));
        P.StepFrame(wheelDelta > 0 ? steps : -steps);
        Sfx.Tick();
        App.Invalidate();
    }

    public static void OnLanguageChanged()
    {
        Gfx.ClearTextCache();
        _search?.SetPlaceholder(L.T("Поиск или ссылка YouTube…", "Search or YouTube link…"));
        Updater.RefreshStatusText();
        PushPlayerState();
        Themes.SyncAdaptiveFromOpenVideo();
        App.Invalidate();
    }

    private static void UpdateVideoSuspension()
    {
        if (!P.IsReady || !P.HasMedia) return;
        var s = AppSettings.Current;
        if (s.AudioOnlyMode && !Pip.Active && _cur is not ShortsPage && !_fullscreen)
        {
            _videoHiddenSince = 0;
            if (P.VideoEnabled) P.SetVideoEnabled(false);
            return;
        }
        // Game Mode owns the picture while a game hides the window. Without this the next frame switched video
        // straight back on (vid=no, vid=auto, exact seek): a black flash and an audio hiccup on every activation.
        if (GameMode.Active && !Pip.Active)
        {
            _videoHiddenSince = 0;
            if (P.VideoEnabled) P.SetVideoEnabled(false);
            return;
        }
        // Only suspend video when the window is genuinely minimized to taskbar OR on a completely different non-video tab for >= 15s;
        // NEVER kill video decode simply because the user scrolled down to read comments on WatchPage (destroying DASH video mid-play causes black screens!).
        bool minimized = W.IsIconic(App.Hwnd);
        bool onActiveWatch = _cur is WatchPage || _cur is ShortsPage;
        bool visibleNow = Pip.Active || (_videoWanted && !minimized) || (onActiveWatch && !minimized);
        if (visibleNow || !s.AutoSuspendVideoWhenHidden)
        {
            _videoHiddenSince = 0;
            if (!P.VideoEnabled && !_pendingVideoRestore) P.SetVideoEnabled(true);
        }
        else
        {
            var now = Environment.TickCount64;
            if (_videoHiddenSince == 0) _videoHiddenSince = now;
            else if (P.VideoEnabled && now - _videoHiddenSince >= 15_000) P.SetVideoEnabled(false);
        }
    }
    private static string[] _args = [];
    private static int _benchStep = -1;
    private static double _testNextAt = -1, _testClickAt = -1;
    private static int _testClickIndex = 7;

    public const float TopH = 52, SideW = 84, BarH = 62, TabH = 36;

    /// <summary>
    /// A tab is three strings plus background-playback state. Only the tab you are looking at has a page object;
    /// switching drops the other one and builds it again from this reference (feeds and links are cached, so it is instant).
    /// Video tabs can also keep playing in the background via BgPlayers so 2+ videos run simultaneously.
    /// </summary>
    public sealed class Tab
    {
        public required string Kind;  // video | root | search | channel | playlist
        public required string Arg;
        public string Title = "";
        public string Sub = "";
        public bool KeepInBg = true;
        public bool StartPaused;
        public bool AudioOnly;
        public int CustomVolume = -1;
        public bool CustomMuted;
        public double Position;
        public readonly string Key = Guid.NewGuid().ToString("N");
        public string PlayKey => Key + "|" + Arg;
    }

    private static readonly List<Tab> _tabs = [];
    private static readonly List<Tab> _closedTabs = [];
    private static int _tab = -1;
    private static int _hoverTab = -1;
    private static R _hoverTabRect, _tabPreviewRect;
    private static long _hoverTabSince, _tabVolBoostUntil;
    private static string? _dragTabKey;
    private static float _dragStartX, _dragGrabOffset;
    private static bool _draggingTab;

    public static IReadOnlyList<Tab> Tabs => _tabs;
    public static bool CurrentTabOwnsMainPlayer => _tab >= 0 && _tab < _tabs.Count && _mainTabKey == _tabs[_tab].Key;
    public static bool IsAudioOnlyActive => AppSettings.Current.AudioOnlyMode && !Pip.Active && _cur is not ShortsPage && !_fullscreen;
    private static string? _lastAdaptiveVideoId;

    public static string? CurrentWatchVideoId()
        => _cur is WatchPage wp && !string.IsNullOrEmpty(wp.Video.VideoId) ? wp.Video.VideoId
         : (_cur is ShortsPage sp && !string.IsNullOrEmpty(sp.CurrentId) ? sp.CurrentId : null);

    public static bool HasAnyOpenOrPlayingVideo()
    {
        if (P.HasMedia || T.Current != null || _cur is WatchPage or ShortsPage) return true;
        for (int i = 0; i < _tabs.Count; i++)
            if (_tabs[i].Kind == "video" && !string.IsNullOrEmpty(_tabs[i].Arg)) return true;
        return false;
    }

    public static bool TryGetTabMeta(string videoId, out string title, out string channel)
    {
        for (int i = 0; i < _tabs.Count; i++)
        {
            var t = _tabs[i];
            if (t.Kind == "video" && t.Arg == videoId)
            {
                title = t.Title;
                channel = t.Sub;
                return true;
            }
        }
        title = ""; channel = "";
        return false;
    }

    /// <summary>
    /// Returns the currently open video's id (WatchPage / ShortsPage / active video tab / playing track / playing bg tab / first video tab)
    /// and remembers the last seen video for the Adaptive (Video) theme so Settings / non-video pages preserve its palette.
    /// </summary>
    public static string? AdaptiveVideoId()
    {
        string? vid = null;
        if (_cur is WatchPage wp && !string.IsNullOrEmpty(wp.Video.VideoId))
            vid = wp.Video.VideoId;
        else if (_cur is ShortsPage sp && !string.IsNullOrEmpty(sp.CurrentId))
            vid = sp.CurrentId;
        else if (_tab >= 0 && _tab < _tabs.Count && _tabs[_tab].Kind == "video" && !string.IsNullOrEmpty(_tabs[_tab].Arg))
            vid = _tabs[_tab].Arg;
        else if (!string.IsNullOrEmpty(T.Current?.VideoId))
            vid = T.Current!.VideoId;
        else
        {
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i].Kind == "video" && !string.IsNullOrEmpty(_tabs[i].Arg) && BgPlayers.IsPlaying(_tabs[i].PlayKey))
                {
                    vid = _tabs[i].Arg;
                    break;
                }
            }
            if (vid == null)
            {
                for (int i = 0; i < _tabs.Count; i++)
                {
                    if (_tabs[i].Kind == "video" && !string.IsNullOrEmpty(_tabs[i].Arg))
                    {
                        vid = _tabs[i].Arg;
                        break;
                    }
                }
            }
        }
        if (!string.IsNullOrEmpty(vid))
        {
            _lastAdaptiveVideoId = vid;
            return vid;
        }
        return Themes.IsAdaptiveVideo ? _lastAdaptiveVideoId : null;
    }
    public static R TabPreviewRect => _tabPreviewRect;
    public static void SyncCookieStamp() { _cookieStamp = CookieStamp(); _wasLoggedIn = CookieStore.IsLoggedIn; }

    private static string TabLabel(Tab t) => t.Title.Length > 0 ? t.Title : t.Kind switch
    {
        "root" => RootName(t.Arg),
        "search" => "«" + t.Arg + "»",
        "channel" => L.T("Канал", "Channel"),
        "playlist" => L.T("Плейлист", "Playlist"),
        _ => L.T("Видео", "Video"),
    };

    private static string RootName(string tag) => tag switch
    {
        "home" => L.T("Главная", "Home"),
        "subs" => L.T("Подписки", "Subscriptions"),
        "wl" => L.T("Смотреть позже", "Watch later"),
        "liked" => L.T("Понравившиеся", "Liked"),
        "history" => L.T("История", "History"),
        "seen" => L.T("Что я видел", "Seen"),
        "shorts" => "Shorts",
        "downloads" => L.T("Загрузки", "Downloads"),
        "settings" => L.T("Настройки", "Settings"),
        _ => tag,
    };

    private static string TabGlyph(Tab t) => t.Kind switch { "video" => Th.Play, "search" => Th.Search, "channel" => Th.Account, "playlist" => Th.Later, _ => Th.Home };

    /// <summary>The active tab now points here (the user navigated inside it).</summary>
    private static void SetTab(string kind, string arg, string title, string sub = "")
    {
        if (_tab >= 0 && _tab < _tabs.Count)
        {
            var t = _tabs[_tab];
            if (t.Kind != kind || t.Arg != arg)
            {
                if (t.Kind == "video") BgPlayers.Stop(t.PlayKey);
                t.Position = 0;
                t.StartPaused = false;
            }
            t.Kind = kind; t.Arg = arg; t.Title = title; t.Sub = sub;
        }
        else
        {
            _tabs.Add(new Tab { Kind = kind, Arg = arg, Title = title, Sub = sub });
            _tab = _tabs.Count - 1;
        }
    }

    /// <summary>Opens a new tab (default: Home) and optionally switches to it immediately.</summary>
    public static void NewTab(string kind = "root", string arg = "home", string title = "", string sub = "", bool activate = true)
    {
        Sfx.Tab();
        if (_tab < 0) SetTab("root", "home", "");
        var idx = Math.Min(_tab + 1, _tabs.Count);
        _tabs.Insert(idx, new Tab { Kind = kind, Arg = arg, Title = title, Sub = sub, StartPaused = kind == "video" && !activate });
        if (activate) GoTab(idx);
        else App.Invalidate();
    }

    /// <summary>Parks something for later without leaving what is on screen.</summary>
    public static void OpenInNewTab(string kind, string arg, string title, string sub = "", bool activate = false)
    {
        var existing = _tabs.FindIndex(t => t.Kind == kind && t.Arg == arg);
        if (existing >= 0)
        {
            if (activate) GoTab(existing);
            else Toast(L.T("Это уже открыто во вкладке", "Already open in a tab"));
            return;
        }
        Sfx.Tab();
        if (_tab < 0) SetTab("root", "home", "");
        var idx = Math.Min(_tab + 1, _tabs.Count);
        _tabs.Insert(idx, new Tab { Kind = kind, Arg = arg, Title = title, Sub = sub, StartPaused = kind == "video" && !activate });
        if (activate) GoTab(idx);
        else
        {
            Toast(L.T("Открыто во вкладке: ", "Opened in tab: ") + (title.Length > 0 ? title : arg));
            App.Invalidate();
        }
    }

    public static void OpenVideoInNewTab(VideoItem v, bool activate = false) => NewTab("video", v.VideoId, v.Title, v.Channel, activate);

    /// <summary>Opens a video in a background tab wired with tab.PlayKey so tab controls &amp; close manage its BgPlayer cleanly.</summary>
    public static void OpenVideoInBgTab(VideoItem v)
    {
        Sfx.Tab();
        if (_tab < 0) SetTab("root", "home", "");
        var existing = _tabs.Find(t => t.Kind == "video" && t.Arg == v.VideoId);
        if (existing != null) { existing.KeepInBg = true; existing.StartPaused = false; }
        // the main player already has it (its tab, or the mini-player over Home): a second player would only double the sound
        if (T.Current?.VideoId == v.VideoId && MainPos(v.VideoId) != null)
        {
            // it needs a tab of its own: the one it was started in has moved on to another page and would drop it
            if (!_tabs.Any(t => t.Key == _mainTabKey && t.Kind == "video" && t.Arg == v.VideoId))
            {
                if (existing == null)
                {
                    existing = new Tab { Kind = "video", Arg = v.VideoId, Title = v.Title, Sub = v.Channel, KeepInBg = true };
                    _tabs.Insert(Math.Min(_tab + 1, _tabs.Count), existing);
                }
                _mainTabKey = existing.Key;
            }
            P.SetPause(false);
            App.Invalidate();
            return;
        }
        if (existing != null)
        {
            BgPlayers.Play(existing.PlayKey);
            App.Invalidate();
            return;
        }
        var tab = new Tab { Kind = "video", Arg = v.VideoId, Title = v.Title, Sub = v.Channel, KeepInBg = true, StartPaused = false };
        var idx = Math.Min(_tab + 1, _tabs.Count);
        _tabs.Insert(idx, tab);
        BgPlayers.Play(tab.PlayKey);
        App.Invalidate();
    }

    /// <summary>Test hook: the index of the video tab for this id, or -1.</summary>
    internal static int TabIndexOf(string videoId) => _tabs.FindIndex(t => t.Kind == "video" && t.Arg == videoId);

    public static void ReopenClosedTab()
    {
        if (_closedTabs.Count == 0) return;
        Sfx.Tab();
        var t = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        var idx = Math.Clamp(_tab + 1, 0, _tabs.Count);
        _tabs.Insert(idx, t);
        GoTab(idx);
    }

    public static void DuplicateTab(int i)
    {
        if (i < 0 || i >= _tabs.Count) return;
        Sfx.Tab();
        var s = _tabs[i];
        _tabs.Insert(i + 1, new Tab { Kind = s.Kind, Arg = s.Arg, Title = s.Title, Sub = s.Sub, KeepInBg = s.KeepInBg, AudioOnly = s.AudioOnly,
            Position = s.Kind == "video" && s.Key == _mainTabKey ? MainPos(s.Arg) ?? s.Position : s.Position,
            StartPaused = s.Kind == "video" && s.Key == _mainTabKey && MainPos(s.Arg) != null ? P.Paused : s.StartPaused });
        if (_tab > i) _tab++; // the active tab moved right; without this the copy counted as already open
        GoTab(i + 1);
    }

    public static void MoveTab(int from, int to)
    {
        if (from < 0 || from >= _tabs.Count || to < 0 || to >= _tabs.Count || from == to) return;
        var item = _tabs[from];
        _tabs.RemoveAt(from);
        _tabs.Insert(to, item);
        if (_tab == from) _tab = to;
        else if (from < _tab && to >= _tab) _tab--;
        else if (from > _tab && to <= _tab) _tab++;
        Sfx.Tick();
        App.Invalidate();
    }

    private static bool ShouldStartPaused(Tab t)
    {
        if (t.Kind != "video" || AppSettings.Current.AutoPlayOpenedTabs) return false;
        if (BgPlayers.Has(t.PlayKey)) return BgPlayers.IsPaused(t.PlayKey);
        return t.StartPaused;
    }

    private static IPage PageFor(Tab t) => t.Kind switch
    {
        "video" => new WatchPage(new VideoItem { VideoId = t.Arg, Title = t.Title, Channel = t.Sub }, "tab", _listOf.GetValueOrDefault(t.Arg), ShouldStartPaused(t)),
        "search" => new FeedPage("search", t.Arg, null),
        "channel" => new ChannelPage(t.Arg, t.Title),
        "playlist" => new FeedPage("playlist", "VL" + t.Arg, t.Title),
        _ => RootPage(t.Arg),
    };

    // Exact live playback position per video tab (bounded to avoid unbounded growth)
    private static readonly Dictionary<string, double> _tabPos = new();
    private static string? _pendingBgHandoff;
    private static string? _pendingBgVideoId, _mainTabKey;
    private static string? _outgoingBgKey;
    private static bool _outgoingBgFinalMute;
    private static int _outgoingBgGen;

    private static void BeginOutgoingBgHandoff(Tab owner, double pos)
    {
        int handoffVol = owner.CustomVolume >= 0 ? owner.CustomVolume : Math.Clamp((int)Math.Round(P.Volume), 0, MpvPlayer.MaxVolume);
        bool handoffMuted = App.Mute || _userMuted || owner.CustomMuted;
        var hint = new BgHandoffHint(P.ActiveAudioUrl, P.ContentLoudnessDb, P.IsLosslessAudio, _space2x ? _spaceSavedSpeed : P.Speed); // a held key's 2x stays with the key
        var outKey = owner.PlayKey;
        int outGen = ++_outgoingBgGen;
        _outgoingBgKey = outKey;
        _outgoingBgFinalMute = handoffMuted;
        // Start BgPlayer muted on the pre-warmed WASAPI handle (+28ms lookahead) while MpvPlayer keeps playing seamlessly
        // until PlaybackRestart fires (eliminates both the 80ms silence gap AND any +6 dB double-audio overlap).
        BgPlayers.Play(outKey, pos > 0.05 ? pos + 0.028 : pos, handoffVol, muteOverride: true, hint: hint);
        _ = Task.Run(async () =>
        {
            // The main player keeps playing while this waits, so a slow start of the background one (cold handle,
            // WASAPI open, link still resolving) is no longer heard as a hole. 70 ms was shorter than a normal start.
            await BgPlayers.WaitReadyAsync(outKey, timeoutMs: 2500).ConfigureAwait(false);
            App.Post(() =>
            {
                if (_outgoingBgGen != outGen || _outgoingBgKey != outKey) return;
                _outgoingBgKey = null;
                // The background player could not start (exclusive WASAPI held by the main player, a dead link): the
                // main one was muted and paused anyway and the tab went silent. Keep the main player playing instead.
                if (BgPlayers.Failed(outKey))
                {
                    Paths.Log($"tab handoff: background player for {owner.Arg} did not start, main player keeps playing");
                    return;
                }
                if (!handoffMuted) BgPlayers.SetMute(outKey, false);
                if (_mainTabKey == owner.Key && T.Current?.VideoId == owner.Arg)
                {
                    SetProgrammaticMute(true, holdUntilFileLoaded: true);
                    P.SetPause(true);
                }
            });
        });
    }

    private static long _pendingBgHandoffAt;
    private static void CompleteIncomingBgHandoff()
    {
        var id = _pendingBgHandoff;
        if (id == null || P.CurrentVideoId != _pendingBgVideoId) return;
        _pendingBgHandoff = null;
        _pendingBgVideoId = null;
        var ownerTab = _mainTabKey != null ? _tabs.FirstOrDefault(t => t.Key == _mainTabKey) : (_tab >= 0 && _tab < _tabs.Count ? _tabs[_tab] : null);
        bool wantMute = App.Mute || _userMuted || (ownerTab is { CustomMuted: true });
        SetProgrammaticMute(wantMute);
        var live = BgPlayers.Stop(id, saveToDb: false);
        if (live > 0.5 && Math.Abs(live - P.TimePos) > 1.2) P.SeekExact(live); // a keyframe seek landed on the same early keyframe again
    }

    private static void SaveTabPos(string videoId, double pos)
    {
        if (pos <= 0.3) return;
        if (_tabPos.Count > 64 && !_tabPos.ContainsKey(videoId))
        {
            var first = _tabPos.Keys.FirstOrDefault();
            if (first != null) _tabPos.Remove(first);
        }
        _tabPos[videoId] = pos;
    }

    public static double? GetSavedTabPos(string videoId)
        => _tabPos.TryGetValue(videoId, out var p) && p > 0.3 ? p : null;

    /// <summary>
    /// Where the main player is in this video, or null while it has not got to it yet. Right after a switch the player
    /// still holds the previous video, and its time used to be saved as the place in the new one.
    /// </summary>
    private static double? MainPos(string videoId)
        => P.CurrentVideoId == videoId && P.PosIsCurrent && P.TimePos > 0.05 ? P.TimePos : null;

    /// <summary>A background player went away (stopped, pushed out by a newer one, freed after a long pause): its tab
    /// remembers the place, or it would open where it was when it was sent to the background.</summary>
    internal static void BgStopped(string key, double pos, bool paused)
    {
        if (pos <= 0.3 || _tabs.Find(t => t.PlayKey == key) is not { } tab) return;
        tab.Position = pos;
        if (paused && tab.Key != ActiveTabKey) tab.StartPaused = true;
        SaveTabPos(tab.Arg, pos);
    }

    /// <summary>
    /// Back to a tab before its hand-off to the background was over: the main player still holds its video. The background
    /// one goes away and the main one carries on (before, the two raced and the tab was left paused or silent).
    /// </summary>
    internal static void ReclaimMainFromBg()
    {
        if (_tab < 0 || _tab >= _tabs.Count || !CurrentTabOwnsMainPlayer) return;
        var tab = _tabs[_tab];
        if (tab.Kind != "video") return;
        // the other way round: this tab's video is still on its way from the background into the main player, which holds
        // another one. That hand-over ends by itself.
        if (_pendingBgHandoff == tab.PlayKey || P.CurrentVideoId != tab.Arg) return;
        _playReqGen++;      // the load of the other tab's video is off
        _outgoingBgGen++;
        _outgoingBgKey = null;
        if (!BgPlayers.Has(tab.PlayKey)) return;
        bool paused = BgPlayers.IsPaused(tab.PlayKey);
        var live = BgPlayers.Stop(tab.PlayKey, saveToDb: false);
        SetProgrammaticMute(App.Mute || _userMuted || tab.CustomMuted);
        if (live > P.TimePos + 1.2) P.SeekExact(live);
        P.SetPause(paused);
        VideoReady = true;
    }

    /// <summary>The floating window is gone while another video's page is open: its own video takes the player, paused.</summary>
    private static void AfterPip()
    {
        if (Pip.Active || _cur is not WatchPage w || T.Current?.VideoId == w.Video.VideoId && P.HasMedia) return;
        // (one that was already heard in the background just goes on)
        var tab = _tab >= 0 && _tab < _tabs.Count ? _tabs[_tab] : null;
        bool heard = tab != null && BgPlayers.Has(tab.PlayKey) && !BgPlayers.IsPaused(tab.PlayKey);
        Play(w.Video, "tab", startPaused: !heard);
    }

    public static void TogglePip()
    {
        bool was = Pip.Active;
        Pip.Toggle();
        if (was) AfterPip();
    }

    private static bool VideoStillOpenInOtherTab(string videoId, int excludeIdx)
    {
        for (int i = 0; i < _tabs.Count; i++)
            if (i != excludeIdx && _tabs[i].Kind == "video" && _tabs[i].Arg == videoId) return true;
        return false;
    }

    /// <summary>
    /// If another open tab owns the video currently playing (unpaused) in the main player (and KeepInBg is enabled),
    /// seamlessly hand it off to a lightweight audio-only BgPlayer before the main player switches to newVideoId.
    /// Never spawns duplicate players for the same video.
    /// </summary>
    private static void MaybeHandoffToBg(string newVideoId)
    {
        var cur = T.Current;
        if (cur == null || cur.VideoId == newVideoId || T.CurrentSource == "shorts") return;
        if (MainPos(cur.VideoId) is not { } pos) return;
        SaveTabPos(cur.VideoId, pos);
        if (_tabs.Find(t => t.Key == _mainTabKey) is { Kind: "video" } mt && mt.Arg == cur.VideoId) mt.Position = pos;
        if (Pip.Active || P.Paused) return;
        // Only keep playing in background if that video is open in another tab with KeepInBg enabled
        bool allowBg = false;
        for (int i = 0; i < _tabs.Count; i++)
        {
            if (i != _tab && _tabs[i].Kind == "video" && _tabs[i].Arg == cur.VideoId && _tabs[i].KeepInBg)
            {
                allowBg = !BgPlayers.Has(_tabs[i].PlayKey);
                break;
            }
        }
        if (!allowBg) return;
        var owner = _tabs.FirstOrDefault(t => t.Key == _mainTabKey);
        if (owner?.Kind == "video" && owner.Arg == cur.VideoId)
        {
            BeginOutgoingBgHandoff(owner, pos);
        }
    }

    public static void GoTab(int i)
    {
        if (i < 0 || i >= _tabs.Count || i == _tab) return;
        Sfx.Tab();
        var target = _tabs[i];
        // Save exact live position of the tab we are leaving, and if it is playing + we're moving to another video tab, hand it off to BgPlayers!
        // When PiP is active, leave the pinned PiP video completely untouched in its floating window.
        if (!Pip.Active && _tab >= 0 && _tab < _tabs.Count)
        {
            var prev = _tabs[_tab];
            if (prev.Kind == "video" && _mainTabKey == prev.Key && T.Current?.VideoId == prev.Arg
                && !BgPlayers.Has(prev.PlayKey) && MainPos(prev.Arg) is { } pos)
            {
                prev.Position = pos;
                prev.StartPaused = P.Paused;
                SaveTabPos(prev.Arg, pos);
                // the other tab with the same video is about to play it itself
                if (target.Kind == "video" && target.Arg != prev.Arg && !P.Paused && prev.KeepInBg)
                {
                    BeginOutgoingBgHandoff(prev, pos);
                }
            }
        }
        // If target video tab is currently playing in background, capture its exact live position & audio state before switching
        if (!Pip.Active && target.Kind == "video" && BgPlayers.Has(target.PlayKey))
        {
            var pos = BgPlayers.GetTimePos(target.PlayKey);
            if (pos > 0.3) target.Position = pos;
            target.StartPaused = BgPlayers.IsPaused(target.PlayKey);
            SaveTabPos(target.Arg, pos);
        }
        int prevTabIdx = _tab;
        if (prevTabIdx >= 0 && prevTabIdx < _tabs.Count && _tabs[prevTabIdx].Kind == "video")
            _tabs[prevTabIdx].AudioOnly = AppSettings.Current.AudioOnlyMode;
        _tab = i;
        _navTabDir = prevTabIdx >= 0 && prevTabIdx != i ? (i > prevTabIdx ? 1 : -1) : 0;
        if (target.Kind == "video")
        {
            if (AppSettings.Current.AudioOnlyMode != target.AudioOnly)
            {
                AppSettings.Current.AudioOnlyMode = target.AudioOnly;
                if (target.AudioOnly)
                {
                    _pendingVideoRestore = false;
                    if (!Pip.Active) P.SetVideoEnabled(false);
                }
                else if (!Pip.Active)
                {
                    _pendingVideoRestore = true;
                }
                else
                {
                    _pendingVideoRestore = false;
                    P.SetVideoEnabled(true);
                }
            }
        }
        _back.Clear();
        _forward.Clear();
        SharePanel.Close();
        Navigate(PageFor(target), push: false, keepTabDir: true);
        if (target.Kind == "video")
        {
            if (target.AudioOnly && !Pip.Active) PlaybackTracker.Instance.EnsureBestAudioForMusicMode();
            PushPlayerState();
            Themes.SyncAdaptiveFromOpenVideo();
        }
    }

    public static void CloseTab(int i)
    {
        if (i < 0 || i >= _tabs.Count) return;
        Sfx.Back();
        var removed = _tabs[i];
        var wasActive = i == _tab;
        bool pip = Pip.Active;
        bool bg = removed.Kind == "video" && BgPlayers.Has(removed.PlayKey);
        double? livePos = bg ? BgPlayers.GetTimePos(removed.PlayKey) : removed.Kind == "video" && _mainTabKey == removed.Key ? MainPos(removed.Arg) : null;
        var wasPaused = bg ? BgPlayers.IsPaused(removed.PlayKey) : livePos != null ? P.Paused : removed.StartPaused;
        _tabs.RemoveAt(i);

        if (removed.Kind == "video")
        {
            BgPlayers.Stop(removed.PlayKey);
            if (!VideoStillOpenInOtherTab(removed.Arg, -1)) _tabPos.Remove(removed.Arg);
            // If this closed tab was the last owner of the main player's video, stop main player cleanly (no ghost mini-player!)
            if (_mainTabKey == removed.Key && T.CurrentSource != "shorts")
            {
                if (Pip.Active) Pip.Exit();
                if (wasActive) _playReqGen++; // otherwise the request on its way is the active tab's own
                ClearPendingHandoff(restoreMute: true);
                T.Stop();
                _mainTabKey = null;
                VideoReady = false;
            }
        }
        else if (_mainTabKey == removed.Key)
        {
            _mainTabKey = null;
            ClearPendingHandoff(restoreMute: true);
        }
        _closedTabs.Add(new Tab { Kind = removed.Kind, Arg = removed.Arg, Title = removed.Title, Sub = removed.Sub, KeepInBg = removed.KeepInBg, AudioOnly = removed.AudioOnly, StartPaused = wasPaused, Position = livePos is > 0.3 ? livePos.Value : removed.Position });
        if (_closedTabs.Count > 12) _closedTabs.RemoveAt(0);

        if (_tabs.Count == 0) { _tab = -1; _back.Clear(); OpenRoot("home"); return; }
        if (wasActive)
        {
            _tab = -1;
            GoTab(Math.Min(i, _tabs.Count - 1));
        }
        else
        {
            if (i < _tab) _tab--;
            if (pip) AfterPip(); // the floating window went with its tab: the open page's own video takes the player
        }
        App.Invalidate();
    }

    public static void CloseOtherTabs(int keep)
    {
        if (keep < 0 || keep >= _tabs.Count) return;
        Sfx.Back();
        var kept = _tabs[keep];
        bool needSwitch = _tab != keep, pip = Pip.Active;
        for (int i = _tabs.Count - 1; i >= 0; i--)
        {
            if (i == keep) continue;
            var rem = _tabs[i];
            if (rem.Kind == "video")
            {
                BgPlayers.Stop(rem.PlayKey);
                if (rem.Arg != kept.Arg) _tabPos.Remove(rem.Arg);
                if (_mainTabKey == rem.Key && T.CurrentSource != "shorts")
                {
                    if (Pip.Active) Pip.Exit();
                    if (needSwitch) _playReqGen++;
                    ClearPendingHandoff(restoreMute: true);
                    T.Stop();
                    _mainTabKey = null;
                    VideoReady = false;
                }
            }
            _tabs.RemoveAt(i);
        }
        _tab = 0;
        if (_cur == null || needSwitch)
        {
            if (kept.Kind == "video" && !Pip.Active)
            {
                if (AppSettings.Current.AudioOnlyMode != kept.AudioOnly)
                {
                    AppSettings.Current.AudioOnlyMode = kept.AudioOnly;
                    if (kept.AudioOnly) { _pendingVideoRestore = false; P.SetVideoEnabled(false); }
                    else _pendingVideoRestore = true;
                }
                if (BgPlayers.Has(kept.PlayKey))
                {
                    var pos = BgPlayers.GetTimePos(kept.PlayKey);
                    kept.Position = pos;
                    kept.StartPaused = BgPlayers.IsPaused(kept.PlayKey);
                    SaveTabPos(kept.Arg, pos);
                }
            }
            _back.Clear();
            _forward.Clear();
            SharePanel.Close();
            Navigate(PageFor(kept), push: false);
        }
        else if (pip) AfterPip();
        App.Invalidate();
    }

    public static void CloseTabsRight(int from)
    {
        if (from < 0 || from >= _tabs.Count - 1) return;
        Sfx.Back();
        bool needGo = _tab > from, pip = Pip.Active;
        for (int i = _tabs.Count - 1; i > from; i--)
        {
            var rem = _tabs[i];
            _tabs.RemoveAt(i);
            if (rem.Kind == "video")
            {
                BgPlayers.Stop(rem.PlayKey);
                if (!VideoStillOpenInOtherTab(rem.Arg, -1)) _tabPos.Remove(rem.Arg);
                if (_mainTabKey == rem.Key && T.CurrentSource != "shorts")
                {
                    if (Pip.Active) Pip.Exit();
                    if (needGo) _playReqGen++;
                    ClearPendingHandoff(restoreMute: true);
                    T.Stop();
                    _mainTabKey = null;
                    VideoReady = false;
                }
            }
        }
        if (needGo) { _tab = -1; GoTab(from); }
        else if (pip) AfterPip();
        App.Invalidate();
    }

    private static void TabContextMenu(int i)
    {
        if (i < 0 || i >= _tabs.Count) return;
        var t = _tabs[i];
        var items = new List<MenuItem>();
        if (t.Kind == "video")
        {
            var isMain = _mainTabKey == t.Key && T.Current?.VideoId == t.Arg && P.HasMedia;
            var isBg = BgPlayers.Has(t.PlayKey);
            if (isMain)
            {
                items.Add(new(P.Paused ? L.T("Продолжить воспроизведение", "Resume playback") : L.T("Поставить на паузу", "Pause"), P.TogglePause, icon: P.Paused ? Th.Play : Th.Pause, shortcut: "Space"));
                items.Add(new(L.T("Продолжать в фоне при переключении", "Keep playing in background on switch"), () => { t.KeepInBg = !t.KeepInBg; Toast(t.KeepInBg ? L.T("Видео продолжит играть в фоне", "Video will keep playing in background") : L.T("Фоновое воспроизведение выключено", "Background playback off"), Th.Good, 2200); }, check: t.KeepInBg, icon: Th.Headphones));
            }
            else if (isBg)
            {
                var bgPaused = BgPlayers.IsPaused(t.PlayKey);
                items.Add(new(bgPaused ? L.T("Продолжить в фоне", "Resume in background") : L.T("Пауза (в фоне)", "Pause (background)"), () => { BgPlayers.TogglePause(t.PlayKey); t.StartPaused = BgPlayers.IsPaused(t.PlayKey); }, icon: bgPaused ? Th.Play : Th.Pause));
                items.Add(new(BgPlayers.IsMuted(t.PlayKey) ? L.T("Включить звук", "Unmute") : L.T("Выключить звук", "Mute"), () => BgPlayers.ToggleMute(t.PlayKey), icon: BgPlayers.IsMuted(t.PlayKey) ? Th.Volume : Th.Mute));
                items.Add(new(L.T("Остановить фоновое воспроизведение", "Stop background playback"), () => { BgPlayers.Stop(t.PlayKey); t.StartPaused = true; }, icon: Th.Stop));
            }
            else
            {
                items.Add(new(L.T("Запустить в фоне (звук)", "Play in background (audio)"), () => { t.KeepInBg = true; t.StartPaused = false; BgPlayers.Play(t.PlayKey); Toast(L.T("Играет в фоне: ", "Playing in background: ") + TabLabel(t), Th.Good, 2000); }, icon: Th.Headphones));
            }
            items.Add(MenuItem.Sep);
        }
        items.Add(new(L.T("Новая вкладка", "New tab"), () => { NewTab(); _search.Focus(); }, icon: Th.Add, shortcut: "Ctrl+T"));
        items.Add(new(L.T("Дублировать вкладку", "Duplicate tab"), () => DuplicateTab(i), icon: Th.Copy));
        if (_tabs.Count > 1)
        {
            if (i > 0) items.Add(new(L.T("Переместить влево", "Move left"), () => MoveTab(i, i - 1), icon: Th.Back, shortcut: "Ctrl+Shift+PgUp"));
            if (i < _tabs.Count - 1) items.Add(new(L.T("Переместить вправо", "Move right"), () => MoveTab(i, i + 1), icon: Th.ChevronRight, shortcut: "Ctrl+Shift+PgDn"));
        }
        if (_closedTabs.Count > 0) items.Add(new(L.T("Открыть закрытую вкладку", "Reopen closed tab"), ReopenClosedTab, icon: Th.Restart, shortcut: "Ctrl+Shift+T"));
        items.Add(MenuItem.Sep);
        items.Add(new(L.T("Закрыть вкладку", "Close tab"), () => CloseTab(i), icon: Th.Close, shortcut: "Ctrl+W", danger: true));
        if (_tabs.Count > 1) items.Add(new(L.T("Закрыть другие вкладки", "Close other tabs"), () => CloseOtherTabs(i), icon: Th.Close));
        if (i < _tabs.Count - 1) items.Add(new(L.T("Закрыть вкладки справа", "Close tabs to the right"), () => CloseTabsRight(i), icon: Th.Close));
        Menus.Popup(items);
    }

    /// <summary>The page learned the real title: the tab shows it too.</summary>
    public static void UpdateTabTitle(string kind, string arg, string title, string sub = "")
    {
        foreach (var t in _tabs)
            if (t.Kind == kind && t.Arg == arg && (t.Title != title || t.Sub != sub))
            {
                t.Title = title;
                if (sub.Length > 0) t.Sub = sub;
                App.Invalidate();
            }
    }

    private static int _tabFirst; // the first tab shown when they do not all fit

    private static void DrawTabs(R strip)
    {
        Gfx.FillFrosted(strip, Th.Panel, 0, opacity: 0.84f);
        Gfx.Fill(new R(strip.X, strip.Bottom - 1, strip.W, 1), Th.Line);
        const float addW = 28;
        float xStart = strip.X + 24;
        float maxRight = strip.Right - addW - 24;
        float avail = MathF.Max(100, strip.W - 48 - addW - 8);
        float tw = Math.Clamp(avail / Math.Max(1, _tabs.Count), 68, 250);
        // more tabs than fit: the strip shows the part with the active one (it used to stay on the first ones, and a tab
        // opened at the end could be neither seen nor closed)
        int fit = Math.Max(1, (int)MathF.Floor((maxRight + 1f - xStart) / tw));
        if (_tabs.Count <= fit) _tabFirst = 0;
        else
        {
            if (!_draggingTab && _tab >= 0) _tabFirst = Math.Clamp(_tabFirst, _tab - fit + 1, _tab);
            _tabFirst = Math.Clamp(_tabFirst, 0, _tabs.Count - fit);
        }
        int firstTab = _tabFirst;
        float stripX = xStart;
        xStart -= firstTab * tw; // the place of tab i is xStart + i * tw either way
        int visibleCount = Math.Min(_tabs.Count, firstTab + fit); // index after the last one shown

        // Liquid spring-gliding active tab pill & glowing accent underline
        if (_tab >= firstTab && _tab < visibleCount)
        {
            float tgtPillX = (_draggingTab && _dragTabKey == _tabs[_tab].Key)
                ? Math.Clamp(UI.MX - _dragGrabOffset, stripX, xStart + Math.Max(0, visibleCount - 1) * tw)
                : xStart + _tab * tw;
            float tgtPillW = tw - 6;
            if (_activePillX < 0 || _activePillW <= 0)
            {
                _activePillX = tgtPillX;
                _activePillW = tgtPillW;
                _activePillVelX = 0;
            }
            else if (_draggingTab && _dragTabKey == _tabs[_tab].Key)
            {
                _activePillX = tgtPillX;
                _activePillW = tgtPillW;
                _activePillVelX = 0;
            }
            else
            {
                float dt = (float)Math.Clamp(UI.Dt, 0.001, 0.04);
                float accel = (tgtPillX - _activePillX) * 320f - _activePillVelX * 30f;
                _activePillVelX += accel * dt;
                _activePillX += _activePillVelX * dt;
                _activePillW += (tgtPillW - _activePillW) * (1f - MathF.Exp(-dt * 24f));
                if (MathF.Abs(tgtPillX - _activePillX) > 0.25f || MathF.Abs(_activePillVelX) > 2f || MathF.Abs(tgtPillW - _activePillW) > 0.25f)
                    UI.Animate();
                else
                {
                    _activePillX = tgtPillX;
                    _activePillW = tgtPillW;
                    _activePillVelX = 0;
                }
            }
            if (!_draggingTab)
            {
                float stretch = Math.Clamp(MathF.Abs(_activePillVelX) * 0.012f, 0f, 10f);
                var pillR = new R(Gfx.Snap(_activePillX - stretch * 0.5f), strip.Y + 4, _activePillW + stretch, TabH - 8);
                float pr = Gfx.Corner(8);
                Gfx.Fill(pillR, Th.A(0.125f), pr);
                Gfx.Stroke(pillR, Gfx.Fade(Th.Brand, 0.26f), pr, 1f);
                var barW = MathF.Max(16f, pillR.W * 0.48f + stretch * 0.8f);
                var barR = new R(pillR.X + (pillR.W - barW) * 0.5f, pillR.Bottom - 2.2f, barW, 2.2f);
                uint b2 = Th.Brand2 != 0 ? Th.Brand2 : Th.Brand;
                Gfx.Fill(barR, Gfx.Mix(Th.Brand, b2, 0.35f), 1.1f);
                if (AppSettings.Current.UiNeonGlow)
                    Gfx.NeonGlow(barR, 1.1f, Th.Brand, 0.55f);
            }
        }

        int hoveredNow = -1;
        R hoveredRect = default;
        Action? deferred = null;

        // Release drag cleanly when LMB is released
        bool droppedDragThisFrame = false;
        if (!UI.Down && _dragTabKey != null)
        {
            droppedDragThisFrame = _draggingTab;
            _dragTabKey = null;
            _draggingTab = false;
        }

        // Update active tab drag & live swap as cursor crosses neighbour midpoints
        int dragIdx = -1;
        float dragVisualX = 0;
        if (_dragTabKey != null && UI.Down)
        {
            dragIdx = _tabs.FindIndex(t => t.Key == _dragTabKey);
            if (dragIdx < firstTab || dragIdx >= visibleCount || visibleCount <= 1)
            {
                _dragTabKey = null;
                _draggingTab = false;
                dragIdx = -1;
            }
            else
            {
                if (!_draggingTab && MathF.Abs(UI.MX - _dragStartX) > 6f)
                    _draggingTab = true;
                if (_draggingTab)
                {
                    float minX = stripX;
                    float maxX = xStart + Math.Max(0, visibleCount - 1) * tw;
                    dragVisualX = Math.Clamp(UI.MX - _dragGrabOffset, minX, maxX);
                    int targetIdx = Math.Clamp((int)MathF.Floor((dragVisualX - xStart + tw * 0.5f) / tw), firstTab, visibleCount - 1);
                    if (targetIdx != dragIdx)
                    {
                        MoveTab(dragIdx, targetIdx);
                        dragIdx = targetIdx;
                    }
                    UI.Hand();
                    UI.Animate();
                }
            }
        }

        void DrawOneTab(int i, bool elevated)
        {
            var t = _tabs[i];
            int tabIdx = i;
            float slotX = xStart + i * tw;
            float drawX = elevated
                ? UI.Smooth(UI.Id("tabx:" + t.Key), dragVisualX, 1000f)
                : UI.Smooth(UI.Id("tabx:" + t.Key), slotX, 26);
            if (elevated) drawX = dragVisualX;
            var r = new R(Gfx.Snap(drawX), strip.Y + 4, tw - 6, TabH - 8);
            var active = i == _tab;
            var id = UI.Id("tab:" + t.Key);
            var over = !_draggingTab && UI.Hover(r);
            if (over) { hoveredNow = i; hoveredRect = r; }
            var sel = UI.Smooth(id ^ 0x4242, active ? 1 : 0, 20);
            var tabTf = elevated ? Gfx.DC.Transform : MusicBounce.Push(r, (i * 5 + 3) % 26, amp: 0.68f, rotAmp: 0.45f);

            if (elevated)
            {
                Gfx.Fill(new R(r.X + 1, r.Y + 3, r.W, r.H), Gfx.Fade(0xFF000000, 0.34f), 8);
                Gfx.FillFrosted(r, Th.Menu, 8, opacity: 0.96f);
                Gfx.Stroke(r, Gfx.Fade(Th.Brand, 0.72f), 8, 1.2f);
            }
            else
            {
                if (!active) UI.Glow(id, r, Gfx.Corner(8), over);
            }

            var isVideo = t.Kind == "video";
            var isMainPlaying = isVideo && _mainTabKey == t.Key && T.Current?.VideoId == t.Arg && P.HasMedia;
            var isBg = isVideo && BgPlayers.Has(t.PlayKey);
            var playingNow = (isMainPlaying && !P.Paused) || (isBg && BgPlayers.IsPlaying(t.PlayKey));
            var bgLoading = isBg && BgPlayers.IsLoading(t.PlayKey);

            // Mouse wheel over any video tab smoothly adjusts THAT tab's volume with video-scaled volume SFX!
            if (over && isVideo && UI.Wheel != 0)
            {
                int delta = UI.Wheel > 0 ? 5 : -5;
                UI.Wheel = 0;
                _tabVolBoostUntil = UI.Now + 1400;
                if (isMainPlaying)
                {
                    var nv = Math.Clamp((int)Math.Round(P.Volume) + delta, 0, MpvPlayer.MaxVolume);
                    AppSettings.Current.Volume = nv;
                    t.CustomVolume = -1;
                    _volSaveDueAt = UI.Now + 450;
                    _suppressVolSfxUntil = UI.Now + 260;
                    P.SetVolumeSmooth(nv);
                    PlayVolumeSfx(nv);
                }
                else if (isBg)
                {
                    BgPlayers.AdjustVolume(t.PlayKey, delta);
                    t.CustomVolume = BgPlayers.GetVolume(t.PlayKey);
                    PlayVolumeSfx(t.CustomVolume);
                }
            }

            // Subtle accent indicator bar at bottom of active or playing tab
            if (playingNow && !active && !elevated)
                Gfx.Fill(new R(r.X + 10, r.Bottom - 2, r.W - 20, 2), Gfx.Fade(Th.Brand, 0.85f), 1);

            // Left icon slot: for video tabs, interactive Play/Pause button right on the tab!
            var iconR = new R(r.X + 4, r.Y + (r.H - 22) / 2, 22, 22);
            bool btnHandled = false;
            if (isVideo)
            {
                if (bgLoading)
                {
                    UI.Spinner(iconR.X + 11, iconR.Y + 11, 5.5f, Th.Brand);
                }
                else
                {
                    var glyph = playingNow ? Th.Pause : Th.Play;
                    var col = playingNow ? Th.Brand : (isMainPlaying || isBg ? Th.Warn : Gfx.Mix(Th.Dim, Th.Text, MathF.Max(sel, over ? 0.7f : 0)));
                    if (!_draggingTab && !droppedDragThisFrame && UI.IconButton(UI.Id(id, 2), iconR, glyph, 10, col))
                    {
                        btnHandled = true;
                        if (isMainPlaying) deferred ??= P.TogglePause;
                        else if (isBg) deferred ??= () => { BgPlayers.TogglePause(t.PlayKey); t.StartPaused = BgPlayers.IsPaused(t.PlayKey); };
                        else deferred ??= () => GoTab(tabIdx);
                    }
                    else if (_draggingTab || droppedDragThisFrame)
                    {
                        Gfx.Icon(glyph, iconR, 10, col);
                    }
                }
            }
            else
            {
                Gfx.Icon(TabGlyph(t), iconR, 11, Gfx.Mix(Th.Dim, Th.Brand, sel));
            }

            // Right buttons: Close (and Mute when playing in background)
            var close = new R(r.Right - 24, r.Y + (r.H - 21) / 2, 21, 21);
            R muteR = default;
            float rightUsed = 26;
            if (isBg)
            {
                muteR = new R(close.X - 22, r.Y + (r.H - 21) / 2, 21, 21);
                var muted = BgPlayers.IsMuted(t.PlayKey);
                if (!_draggingTab && !droppedDragThisFrame && UI.IconButton(UI.Id(id, 3), muteR, muted ? Th.Mute : Th.Volume, 10.5f, muted ? Th.Warn : Th.Brand))
                {
                    btnHandled = true;
                    deferred ??= () => { BgPlayers.ToggleMute(t.PlayKey); t.CustomMuted = BgPlayers.IsMuted(t.PlayKey); };
                }
                else if (_draggingTab || droppedDragThisFrame)
                {
                    Gfx.Icon(muted ? Th.Mute : Th.Volume, muteR, 10.5f, muted ? Th.Warn : Th.Brand);
                }
                rightUsed += 22;
            }

            var run = Gfx.Text(TabLabel(t), 12.5f, active || playingNow || elevated ? 600 : 400, MathF.Max(10, r.W - 28 - rightUsed));
            Gfx.Draw(run, r.X + 28, Gfx.Snap(r.Y + (r.H - run.H) / 2), Gfx.Mix(Th.Sub, Th.Text, MathF.Max(sel, playingNow || elevated ? 0.9f : 0)));

            if (!_draggingTab && !droppedDragThisFrame)
            {
                if (UI.IconButton(UI.Id(id, 1), close, Th.Close, 9, Th.Sub)) { btnHandled = true; deferred ??= () => CloseTab(tabIdx); }
            }
            else
            {
                Gfx.Icon(Th.Close, close, 9, Th.Sub);
            }

            // Start potential drag when pressing on tab body (excluding close / mute / active play buttons)
            bool overSubBtn = UI.Hover(close) || (muteR.W > 0 && UI.Hover(muteR)) || (isVideo && active && isMainPlaying && UI.Hover(iconR));
            if (UI.Pressed && over && !overSubBtn && visibleCount > 1)
            {
                _dragTabKey = t.Key;
                _dragStartX = UI.MX;
                _dragGrabOffset = UI.MX - slotX;
                _draggingTab = false;
            }

            if (!btnHandled && !_draggingTab && !droppedDragThisFrame)
            {
                if (UI.MiddleClick(r)) deferred ??= () => CloseTab(tabIdx);
                else if (UI.RightClick(r)) deferred ??= () => TabContextMenu(tabIdx);
                else if (UI.Click(id, r)) deferred ??= () => GoTab(tabIdx);
            }
            MusicBounce.Pop(tabTf);
        }

        // Draw stationary/sliding tabs first, then the dragged tab on top!
        for (int i = firstTab; i < visibleCount; i++)
        {
            if (_draggingTab && i == dragIdx) continue;
            DrawOneTab(i, elevated: false);
        }
        if (_draggingTab && dragIdx >= 0 && dragIdx < visibleCount)
            DrawOneTab(dragIdx, elevated: true);

        // "+" New Tab button — always drawn without single-frame flicker
        var addR = new R(Gfx.Snap(xStart + visibleCount * tw + 2), strip.Y + 4, addW, TabH - 9);
        var addTf = MusicBounce.Push(addR, 27, amp: 0.85f);
        if (UI.IconButton(UI.Id("tab:add"), addR, Th.Add, 12, Th.Sub))
            deferred ??= () => { NewTab(); _search.Focus(); };
        MusicBounce.Pop(addTf);

        if (deferred != null) App.Post(deferred);

        if (_draggingTab)
        {
            _hoverTab = -1;
            _hoverTabSince = 0;
        }
        else if (hoveredNow != _hoverTab)
        {
            _hoverTab = hoveredNow;
            _hoverTabSince = hoveredNow >= 0 ? UI.Now : 0;
        }
        if (!_draggingTab && hoveredNow >= 0) _hoverTabRect = hoveredRect;
    }

    /// <summary>Floating preview card under the hovered tab (crisp HD thumbnail, live playback state, per-tab smooth wheel volume).</summary>
    private static void DrawTabPreview()
    {
        _tabPreviewRect = default;
        if (_draggingTab || _hoverTab < 0 || _hoverTab >= _tabs.Count || Menus.Open || AccountMenu.Open) return;
        bool instant = UI.Now < _tabVolBoostUntil;
        long elapsed = UI.Now - _hoverTabSince;
        if (!instant && elapsed < 220) { UI.Animate(); return; }

        var t = _tabs[_hoverTab];
        float a = instant ? 1f : Math.Clamp((elapsed - 220) / 110f, 0, 1);
        if (a < 1f) UI.Animate();
        float ease = 1f - (1f - a) * (1f - a);

        if (t.Kind == "video")
        {
            const float cw = 276, pad = 10, tw = cw - pad * 2, th = 144;
            var isMain = _mainTabKey == t.Key && T.Current?.VideoId == t.Arg && P.HasMedia;
            var isBg = BgPlayers.Has(t.PlayKey);
            bool hasAudio = isMain || isBg;
            var title = TabLabel(t);
            var titleRun = Gfx.Text(title, 13, 600, tw, 2);
            float ch = pad + th + 8 + titleRun.H + (t.Sub.Length > 0 ? 18 : 0) + (hasAudio ? 34 : 0) + pad;

            float cx = Math.Clamp(_hoverTabRect.X + (_hoverTabRect.W - cw) / 2, 8, MathF.Max(8, Gfx.W - cw - 8));
            float cy = TopH + TabH + 4 + (1f - ease) * 6;
            var card = new R(Gfx.Snap(cx), Gfx.Snap(cy), cw, ch);
            _tabPreviewRect = card;

            Gfx.Fill(card.Inset(-3), Gfx.Fade(0xFF000000, 0.30f * ease), 14);
            Gfx.Fill(card, Gfx.Fade(Th.Menu, 0.98f * ease), 12);
            Gfx.Stroke(card, Gfx.Fade(Th.Line, ease), 12, 1f);

            var thumbR = new R(card.X + pad, card.Y + pad, tw, th);
            // Crisp 720p HD thumbnail (Images.Worker automatically falls back to hqdefault.jpg if absent)
            var thumbUrl = t.Arg.Length == 11 ? $"https://i.ytimg.com/vi/{t.Arg}/hq720.jpg" : null;
            Cards.ThumbUrl(thumbR, thumbUrl, 8, Th.Menu);

            string? status = isMain ? (P.Paused ? L.T("Пауза", "Paused") : L.T("Играет", "Playing")) : isBg ? (BgPlayers.IsPaused(t.PlayKey) ? L.T("Пауза (фон)", "Paused (bg)") : L.T("В фоне", "Background")) : (!AppSettings.Current.AutoPlayOpenedTabs && t.StartPaused ? L.T("На паузе", "Paused") : null);
            if (status != null)
            {
                var sr = Gfx.Text(status, 11, 600);
                var sb = new R(thumbR.X + 7, thumbR.Y + 7, sr.W + 14, sr.H + 5);
                bool activePlay = (isMain && !P.Paused) || (isBg && BgPlayers.IsPlaying(t.PlayKey));
                Gfx.Fill(sb, Gfx.Fade(activePlay ? Th.Brand : 0xFF141418, 0.88f * ease), 5);
                Gfx.Draw(sr, sb.X + 7, sb.Y + 2.5f, Gfx.Fade(0xFFFFFFFF, ease));
            }

            double pos = isMain ? P.TimePos : isBg ? BgPlayers.GetTimePos(t.PlayKey) : t.Position;
            double dur = isMain ? P.Duration : isBg ? BgPlayers.GetDuration(t.PlayKey) : 0;
            if (dur > 1 && pos > 0)
                UI.Progress(new R(thumbR.X + 6, thumbR.Bottom - 5, thumbR.W - 12, 3), pos / dur, Th.A(0.28f));

            float ty = thumbR.Bottom + 8;
            Gfx.Draw(titleRun, card.X + pad, ty, Gfx.Fade(Th.Text, ease));
            ty += titleRun.H + 2;
            if (t.Sub.Length > 0)
            {
                Gfx.Draw(t.Sub, card.X + pad, ty, 11.5f, Gfx.Fade(Th.Sub, ease), 400, tw);
                ty += 17;
            }
            if (hasAudio)
            {
                ty += 4;
                int vol = isMain ? Math.Clamp((int)Math.Round(P.Volume), 0, MpvPlayer.MaxVolume) : BgPlayers.GetVolume(t.PlayKey);
                bool muted = isMain ? P.Muted : BgPlayers.IsMuted(t.PlayKey);
                var rowR = new R(card.X + pad, ty, tw, 24);
                Gfx.Fill(rowR, Gfx.Fade(Th.A(0.08f), ease), 6);
                Gfx.Icon(muted || vol == 0 ? Th.Mute : Th.Volume, new R(rowR.X + 6, rowR.Y + 4, 16, 16), 11, Gfx.Fade(muted ? Th.Warn : Th.Brand, ease));
                var vTxt = Gfx.Text(muted ? L.T("Выкл", "Mute") : $"{vol}%", 11.5f, 600);
                Gfx.Draw(vTxt, rowR.Right - vTxt.W - 8, rowR.Y + (rowR.H - vTxt.H) / 2, Gfx.Fade(Th.Text, ease));
                float barX = rowR.X + 26, barW = MathF.Max(20, rowR.Right - vTxt.W - 16 - barX);
                UI.Progress(new R(barX, rowR.Y + 10, barW, 4), muted ? 0 : Math.Clamp(vol / 100.0, 0, 1), Th.A(0.22f));
            }
        }
        else
        {
            var title = TabLabel(t);
            var tr = Gfx.Text(title, 12.5f, 600, 240);
            float cw = MathF.Max(120, tr.W + 34), ch = tr.H + 16;
            float cx = Math.Clamp(_hoverTabRect.X + (_hoverTabRect.W - cw) / 2, 8, MathF.Max(8, Gfx.W - cw - 8));
            float cy = TopH + TabH + 4 + (1f - ease) * 5;
            var card = new R(Gfx.Snap(cx), Gfx.Snap(cy), cw, ch);
            _tabPreviewRect = card;
            Gfx.Fill(card, Gfx.Fade(Th.Menu, 0.96f * ease), 8);
            Gfx.Stroke(card, Gfx.Fade(Th.Line, ease), 8, 1f);
            Gfx.Icon(TabGlyph(t), new R(card.X + 8, card.Y + (ch - 14) / 2, 14, 14), 11, Gfx.Fade(Th.Brand, ease));
            Gfx.Draw(tr, card.X + 26, card.Y + 8, Gfx.Fade(Th.Text, ease));
        }
    }

    private static IPage RootPage(string tag)
    {
        if (!_roots.TryGetValue(tag, out var p))
        {
            p = tag switch
            {
                "history" => new HistoryPage(),
                "seen" => new TimelinePage(true),
                "downloads" => new DownloadsPage(),
                "settings" => new SettingsPage(),
                "shorts" => new ShortsPage(),
                _ => new FeedPage(tag, null, null),
            };
            _roots[tag] = p;
        }
        return p;
    }
    public static bool IsFullscreen => _fullscreen;

    /// <summary>True when fullscreen video fully covers the window with no modals/menus open and transition settled (0% UI CPU/GPU).</summary>
    public static bool IsFullscreenIdle
        => _fullscreen
        && !AnyModalOpen
        && !Menus.Open
        && _rgnHash == 0
        && Environment.TickCount64 >= _toastUntil
        && _hostVisible
        && T.Current is { } cur
        && VideoShown(cur.VideoId)
        && (Environment.TickCount64 - _fsAnimAt >= 360);

    // rectangles of the controls in the top bar: everything else there drags the window
    private static readonly List<R> _topHits = new(8);
    private static readonly List<R> _holes = new(8);
    /// <summary>Corner radius (DIP) of each hole in _holes: overlays are rounded, so a square cut-out leaves black corners over the video.</summary>
    private static readonly List<float> _holeRad = new(8);
    private static long _navAt, _toastAt;
    private static int _navTabDir; // -1 = switched to left tab, +1 = switched to right tab, 0 = vertical page nav
    private static float _activePillX = -1f, _activePillW = -1f, _activePillVelX;
    private static float _markY = -1, _markShown, _prevSideW = SideW;
    private static int _markIdx = -1;
    public static R MusicStageRect;
    public static bool OverMusicStage(float x, float y) => !AnyModalOpen && MusicStageRect.W > 0 && MusicStageRect.Contains(x, y);
    private static long _musicVolHudUntil;
    public static int MusicVolHudValue { get; private set; }
    public static bool MusicVolHudActive => UI.Now < _musicVolHudUntil;

    private static float _shakeBassAvg, _shakeEnergy;
    public static R MusicAccent(R r, float strength = 1f) => r;

    public static void SetMusicVolume(int volume)
    {
        int value = Math.Clamp(volume, 0, MpvPlayer.MaxVolume);
        if (value != AppSettings.Current.Volume) PlayVolumeSfx(value);
        AppSettings.Current.Volume = value;
        if (_tabs.Find(t => t.Key == _mainTabKey) is { } mt) mt.CustomVolume = -1; // or the next switch brings the old volume back
        _volSaveDueAt = UI.Now + 450;
        MusicVolHudValue = value;
        _musicVolHudUntil = UI.Now + 1150;
        if (P.Muted && value > 0) P.Command("set", "mute", "no");
        P.SetVolumeSmooth(value, 0);
        App.Invalidate();
    }

    public static bool TopBarControlAt(float x, float y)
    {
        foreach (var r in _topHits) if (r.Contains(x, y)) return true;
        return false;
    }

    public static bool AnyModalOpen => Menus.Open || AccountMenu.Open || SharePanel.Open || ThemeCodeEditor.Open || AudioStudioPanel.Open || LoginModal.Open || WhatsNewModal.Open || AnalyticsPanel.Open || ShazamPanel.Open || ClipPanel.Open;

    /// <summary>Closes top-most floating modal/menu when clicking outside it (e.g. on VideoHwnd backdrop). Returns true if consumed.</summary>
    public static bool CloseModalOnOutsideClick()
    {
        if (Menus.Open) { Menus.Close(); return true; }
        if (AccountMenu.Open) { AccountMenu.Close(); return true; }
        if (SharePanel.Open) { SharePanel.Close(); return true; }
        if (AudioStudioPanel.Open) { AudioStudioPanel.Close(); return true; }
        if (AnalyticsPanel.Open) { AnalyticsPanel.Close(); return true; }
        if (ShazamPanel.Open) { ShazamPanel.Close(); return true; }
        if (ClipPanel.Open) { ClipPanel.Close(); return true; }
        if (WhatsNewModal.Open) { WhatsNewModal.Close(); return true; }
        if (LoginModal.Open) { LoginModal.Close(); return true; }
        if (ThemeCodeEditor.Open) return true; // never dismiss unsaved code editor on stray click
        return false;
    }

    private static bool CaptionButton(string id, R r, string glyph, bool close = false)
    {
        _topHits.Add(r);
        var over = UI.Hover(r);
        // Full edge-to-edge Fitts-Law hitbox, sleek modern centered rounded pill visual (matches topbar aesthetic!)
        var pill = new R(Gfx.Snap(r.X + 4), Gfx.Snap(r.Y + 9), MathF.Max(26, r.W - 8), MathF.Max(26, r.H - 18));
        float rad = Gfx.Corner(9);
        float hov = UI.Anim(UI.Id(id) ^ 0x11, over ? 1 : 0, 26);
        if (close)
        {
            if (hov > 0.01f)
            {
                Gfx.Fill(pill, Gfx.Fade(0xFFE53945, 0.92f * hov), rad);
                if (AppSettings.Current.UiNeonGlow) Gfx.NeonGlow(pill, rad, 0xFFE53945, 0.45f * hov);
            }
            else
            {
                Gfx.Fill(pill, Th.A(0.05f), rad);
            }
            Gfx.Icon(glyph, pill, 10.5f, Gfx.Mix(Th.Icon, 0xFFFFFFFF, hov));
        }
        else
        {
            Gfx.Fill(pill, Th.A(0.05f + 0.11f * hov), rad);
            Gfx.Icon(glyph, pill, 10.5f, Gfx.Mix(Th.Icon, Th.Text, hov));
        }
        return UI.Click(UI.Id(id), r, hand: false);
    }

    public static void PlayVolumeSfx(double? videoVolPct = null)
    {
        var now = Environment.TickCount64;
        if (now - _lastVolSfxAt < 65) return;
        _lastVolSfxAt = now;
        Sfx.Volume(videoVolPct);
    }

    /// <summary>Smoothly adjusts the main player's volume (used by wheel over video/mini-player/PiP/music stage) with scaled volume SFX.</summary>
    public static void AdjustMainVolume(int delta)
    {
        if (!P.IsReady) return;
        SetMainVolume((int)Math.Round(P.Volume) + delta, instant: false);
    }

    /// <summary>Adjusts the main player's playback speed in clean 0.25× steps (0.25×..4×) with OSD/toast feedback.</summary>
    public static void AdjustMainSpeed(float wheelDelta)
    {
        if (!P.IsReady || !P.HasMedia || MathF.Abs(wheelDelta) < 0.01f) return;
        double cur = P.Speed > 0.05 ? P.Speed : 1.0;
        double next = wheelDelta > 0
            ? Math.Floor(cur * 4.0 + 1e-6) / 4.0 + 0.25
            : Math.Ceiling(cur * 4.0 - 1e-6) / 4.0 - 0.25;
        next = Math.Clamp(Math.Round(next * 100.0) / 100.0, 0.25, 4.0);
        if (Math.Abs(next - cur) < 0.001) return;
        P.SetSpeed(next);
        var label = Math.Abs(next - 1.0) < 0.01 ? "1×" : $"{next.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}×";
        if (AppSettings.Current.AudioOnlyMode && !Pip.Active)
            Toast($"{L.T("Скорость", "Speed")}: {label}", Th.Brand, 1100);
        else
            P.ShowText($"{L.T("Скорость", "Speed")}: {label}", 1000);
        var now = Environment.TickCount64;
        if (now - _lastVolSfxAt >= 65) { _lastVolSfxAt = now; Sfx.Tick(); }
        PushPlayerState();
        App.Invalidate();
    }

    /// <summary>Sets the main player's volume (0..150%), updates settings &amp; tab override, and plays scaled SFX.</summary>
    public static void SetMainVolume(int vol, bool instant = true)
    {
        if (!P.IsReady) return;
        var nv = Math.Clamp(vol, 0, MpvPlayer.MaxVolume);
        AppSettings.Current.Volume = nv;
        if (_tab >= 0 && _tab < _tabs.Count && _tabs[_tab].Key == _mainTabKey) _tabs[_tab].CustomVolume = -1;
        _volSaveDueAt = Environment.TickCount64 + 450;
        _suppressVolSfxUntil = Environment.TickCount64 + 260;
        if (P.Muted && nv > 0) P.Command("set", "mute", "no");
        P.SetVolumeSmooth(nv, instant ? 0 : 120);
        PlayVolumeSfx(nv);
        App.Invalidate();
    }

    public static void Init(string[] args)
    {
        _args = args;
        ThumbPack.Open();
        if (!App.Test) DpiBypass.InitFromSettings();
        if (!App.Test)
        {
            GameMode.Changed += (on, game) =>
            {
                if (on)
                {
                    if (!Pip.Active && P.HasMedia && P.VideoEnabled)
                        P.SetVideoEnabled(false);
                }
                else
                {
                    if (!AppSettings.Current.AudioOnlyMode && P.HasMedia && !P.VideoEnabled)
                        P.SetVideoEnabled(true);
                }
            };
            GameMode.Start();
            BrowserYouTubeInterceptor.Start();
        }
        if (AppSettings.Current.AudioFxEnabled && AppSettings.Current.FxReverb > 0)
            ImpulseBank.PrewarmAllAsync();
        MediaCache.IsActive = BgPlayers.HasVideo;
        ThreadPool.SetMinThreads(8, 4);
        _search = new Edit(L.T("Поиск или ссылка YouTube…", "Search or YouTube link…")) { Bg = () => Th.Card };
        _search.Enter = () => Submit(_search.Text);
        _search.Changed = OnSearchChanged;
        _search.Escape = Suggest.Hide;
        _search.Arrow = d =>
        {
            var s = Suggest.Move(d);
            if (s == null) return false;
            _search.Text = s;
            return true;
        };
        Suggest.Chosen = s => { _search.Text = s; Submit(s); };

        Downloader.Instance.InitAsync();
        _userMuted = App.Mute;
        P.FullscreenChanged += SetFullscreen;
        P.PlaybackStarted += () => { CompleteIncomingBgHandoff(); VideoReady = true; PushPlayerState(); Themes.PumpLiveVideoSample(); App.Invalidate(); };
        P.VideoRecoveredSoft += () =>
        {
            VideoReady = true;
            _hostVisible = false; // force SetWindowPos + SWP_SHOWWINDOW on next frame
            App.Invalidate();
        };
        P.FrameSampled += () => { Themes.SyncAdaptiveFromOpenVideo(); App.WakeUi(); };
        P.DurationChanged += _ => PushPlayerState();
        P.SpeedChanged += _ => { PushPlayerState(); App.Invalidate(); };
        P.VideoParamsChanged += () => { PushPlayerState(); App.Invalidate(); };
        QuickStream.QualitiesUpdated += vid => { if (T.Current?.VideoId == vid) App.Post(() => { PushPlayerState(); App.Invalidate(); }); };
        P.Message += OnPlayerMessage;
        P.VolumeChanged += v =>
        {
            var iv = Math.Clamp((int)Math.Round(v), 0, MpvPlayer.MaxVolume);
            if (Environment.TickCount64 >= _suppressVolSfxUntil)
            {
                if (AppSettings.Current.Volume != iv)
                {
                    AppSettings.Current.Volume = iv;
                    if (_tabs.Find(t => t.Key == _mainTabKey) is { } mt) mt.CustomVolume = -1;
                    _volSaveDueAt = Environment.TickCount64 + 500;
                }
                PlayVolumeSfx(v);
            }
            App.Invalidate();
        };
        // Minimizing a paused player turns on EcoQoS. Playback resumed from a media key, the taskbar or a script while
        // still minimized would otherwise decode and feed audio on throttled cores.
        P.PauseChanged += paused => { if (!paused) W.SetEcoQoS(false); };
        P.MuteChanged += m =>
        {
            // Every mute flip leaves a trace: "the sound went away" must be answerable from the log
            Paths.Log($"mute -> {(m ? "on" : "off")} ({(_handoffMute ? "tab handoff" : "user")}, tab muted={(_mainTabKey != null && _tabs.FirstOrDefault(t => t.Key == _mainTabKey) is { CustomMuted: true })}, user muted={_userMuted})");
            if (_handoffMute) return;
            _userMuted = m;
            var ownerTab = _mainTabKey != null ? _tabs.FirstOrDefault(t => t.Key == _mainTabKey) : null;
            if (ownerTab != null && !m) ownerTab.CustomMuted = false;
            Sfx.Toggle(!m);
            App.Invalidate();
        };
        T.PlaybackUnavailable += msg => { ClearPendingHandoff(restoreMute: true); Toast(msg, Th.Brand, 9000); };
        T.LosslessNotice += (msg, ok) => Toast(msg, ok ? 0xFF20F0BEu : Th.Warn, 3800);
        T.VideoStartMeasured += (vid, ms, via) =>
        {
            if (AppSettings.Current.DevPerfOverlay)
                App.Post(() => Toast(L.T($"Старт видео: {ms} мс ({via})", $"Video start: {ms} ms ({via})"), ms <= 400 ? Th.Good : Th.Brand, 2600));
        };
        FluxTube.Player.NetProfile.Changed += (slow, mbps, latMs) => App.Post(() =>
        {
            // remembered, so the next launch starts with the tuning that fits this line
            AppSettings.Current.NetAutoSlow = slow;
            AppSettings.Current.SaveAsync(400);
            P.ApplyNetBudget();
            if (AppSettings.Current.SlowNetMode) return; // careful tuning is forced in Settings: nothing changes for the user
            string spd = mbps < 0.1 ? "<0.1" : mbps.ToString("0.0");
            if (slow)
                Toast(L.T($"Интернет медленный (~{spd} Мбит/с). Включил бережную загрузку, вернётся сама",
                          $"Slow internet (~{spd} Mbps). Careful loading is on and will switch back by itself"), Th.Warn, 4600);
            else
                Toast(L.T("Интернет снова быстрый. Вернул быструю загрузку", "Internet is fast again. Fast loading is back"), Th.Good, 3200);
        });
        StreamProxy.NetworkSpeedSuggestion += (suggestSlow, mbps) => App.Post(() =>
        {
            if (suggestSlow && !AppSettings.Current.SlowNetMode)
            {
                string spd = mbps < 0.1 ? "<0.1" : mbps.ToString("0.0");
                Toast(L.T($"Медленный интернет (~{spd} Мбит/с) — нажмите, чтобы включить режим слабого интернета",
                          $"Slow internet (~{spd} Mbps) — click to enable Slow Internet Mode"),
                    Th.Warn, 8500, () =>
                    {
                        AppSettings.Current.SlowNetMode = true;
                        AppSettings.Current.Save();
                        P.ApplySettings();
                        Toast(L.T("Режим слабого интернета включён", "Slow Internet Mode enabled"), Th.Good, 2400);
                        App.Invalidate();
                    });
            }
            else if (!suggestSlow && AppSettings.Current.SlowNetMode)
            {
                string spd = Math.Round(mbps).ToString("0");
                Toast(L.T($"Интернет снова быстрый (~{spd} Мбит/с) — нажмите, чтобы выключить режим слабого интернета",
                          $"Fast internet restored (~{spd} Mbps) — click to disable Slow Internet Mode"),
                    Th.Good, 8500, () =>
                    {
                        AppSettings.Current.SlowNetMode = false;
                        AppSettings.Current.Save();
                        P.ApplySettings();
                        Toast(L.T("Режим слабого интернета выключен", "Slow Internet Mode disabled"), Th.Good, 2400);
                        App.Invalidate();
                    });
            }
        });
        T.VerificationRequired += VerifyYouTube;
        P.LoadFailed += msg =>
        {
            if (T.Retrying) Toast(L.T("Поток оборвался, открываю заново…", "Stream interrupted, reconnecting…"), Th.Warn, 2500);
            else
            {
                ClearPendingHandoff(restoreMute: true);
                Toast(L.T($"Видео не открылось ({msg}). Попробуйте другое качество в настройках или обновите страницу.",
                          $"Could not open video ({msg}). Try another quality in Settings or refresh the page."), Th.Brand, 9000);
            }
        };
        P.EndOfFile += OnEnded;
        P.TimeChanged += t =>
        {
            // time-pos is reported as soon as the start seek is issued, before any audio is decoded. Completing the handoff
            // here muted the background player too early: a hole in the sound on every return to a tab. PlaybackStarted
            // does it at the right moment; this stays only as a late fallback.
            if (_pendingBgHandoff != null && !P.Paused && Environment.TickCount64 - _pendingBgHandoffAt > 2500) CompleteIncomingBgHandoff();
            // Never allow VideoReady to stay stuck false while audio is actively playing with a valid video track!
            if (!VideoReady && P.VideoEnabled && (P.HasActiveVideo || (t > 0.2 && !P.Buffering)))
            {
                VideoReady = true;
                PushPlayerState();
                App.Invalidate();
            }
            if (_cur is WatchPage near) near.NearEnd(t, P.Duration);
            Themes.PumpLiveVideoSample();
        };
        T.CurrentChanged += () => { PushPlayerState(); Themes.SyncAdaptiveFromOpenVideo(); };

        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Google\Chrome\BLBeacon")
                          ?? Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Edge\BLBeacon");
            if (k?.GetValue("version") is string v && int.TryParse(v.Split('.')[0], out var major)) InnerTube.ChromeMajor = major;
        }
        catch { }

        // warm only what Frame #1 + the first video click need immediately; defer maintenance storms to idle (+6..12s)
        _ = Task.Run(() => { Db.Warm(); App.Post(App.Invalidate); });
        _ = Task.Run(() => InnerTube.Instance.WarmAsync());
        _ = Task.Run(QuickStream.Warm);
        // Pre-warm libmpv + D3D11 gpu-next + Lua OSC right after Frame #1 renders so the very first video click pays 0ms init cost!
        App.After(120, () => _ = WarmPlayer());
        P.FileLoaded += () =>
        {
            BgPlayers.PrewarmStandby();
            Storyboard.Forget();
            if (T.Current?.VideoId is { Length: 11 } loadedVid) Storyboard.Prewarm(loadedVid);
            if (P.Paused || P.HasActiveVideo) { VideoReady = true; PushPlayerState(); App.Invalidate(); }
            Themes.SyncAdaptiveFromOpenVideo();
            if (P.Paused) CompleteIncomingBgHandoff();
        };
        if (!App.Test)
        {
            App.After(6000, () => _ = Task.Run(Images.CleanDisk));
            App.After(7500, () => _ = Task.Run(MediaCache.Enforce));
            App.After(9000, () => _ = Task.Run(Resolver.ProvisionAsync));
            App.After(12000, () => _ = Task.Run(YtDlp.UpdateIfStaleAsync));
        }
        _cookieStamp = CookieStamp();
        _wasLoggedIn = CookieStore.IsLoggedIn;
        AccountMenu.LoadCached();
        AccountMenu.Refresh();
        if (!App.Test)
        {
            App.After(3800, () => App.TrimProcessMemory(aggressive: false));
            App.After(4000, () => Updater.Check(manual: false));
        }
        if (!App.Test && !App.Bench) App.After(650, WhatsNewModal.ShowIfUpdated);

        OpenRoot("home");
        for (int i = 0; i + 1 < args.Length; i++)
        {
            var v = args[i + 1];
            switch (args[i])
            {
                case "--watch":
                {
                    var wl = System.Text.RegularExpressions.Regex.Match(v, @"[?&]list=([A-Za-z0-9_-]{10,})");
                    OpenVideo(new VideoItem { VideoId = ExtractYouTubeId(v) ?? v }, "link", wl.Success ? wl.Groups[1].Value : null);
                    break;
                }
                case "--test-copylink": App.After(int.Parse(v), () => CopyPageLink(false)); break;
                case "--search": OpenSearch(v); break;
                case "--channel": OpenChannel(v, ""); break;
                case "--test-tracks": App.After(7000, () => (_cur as WatchPage)?.TestTracks(v)); break;
                case "--test-sort": FeedPage.TestSort = int.Parse(v); break;
                case "--test-tab": ChannelPage.TestTab = int.Parse(v); break;
                case "--test-chip": ChannelPage.TestChip = v; break;
                case "--test-pip-alpha": Pip.TestAlpha = int.Parse(v); break;
                case "--test-autoplay": AppSettings.Current.Autoplay = v == "1"; break;
                case "--theme": Themes.Apply(theme: v, save: !App.Test); break;
                case "--test-shader": if (App.Test) AppSettings.Current.UiGlassShader = v; break;
                case "--test-effect": if (App.Test) AppSettings.Current.SeasonalEffect = v; break;
                case "--test-pattern": if (App.Test) AppSettings.Current.BgPattern = v; break;
                case "--test-musicbg": if (App.Test) AppSettings.Current.MusicStageBg = v; break;
                case "--test-menu": App.After(int.Parse(v), () => AccountMenu.Toggle(Gfx.W - 46 * 3 - 8, TopH - 2)); break;
                case "--test-theater" when App.Test: AppSettings.Current.TheaterMode = v == "1"; break;
                case "--test-player" when App.Test: AppSettings.Current.PlayerStyle = v == "flux" ? "flux" : "youtube"; break;
                case "--test-music" when App.Test:
                    AppSettings.Current.AudioOnlyMode = v == "1";
                    if (_tab >= 0 && _tab < _tabs.Count) _tabs[_tab].AudioOnly = v == "1";
                    P.SetVideoEnabled(v != "1");
                    break;
                case "--test-msmenu" when App.Test:
                {
                    var parts = v.Split(':');
                    int ms = int.Parse(parts[0]);
                    string kind = parts.Length > 1 ? parts[1] : "view";
                    App.After(ms, () => (_cur as WatchPage)?.TestOpenMusicMenu(kind));
                    break;
                }
                case "--test-dsp": App.After(int.Parse(v), AudioStudioPanel.Show); break;
                case "--test-dj": App.After(int.Parse(v), AudioStudioPanel.ShowDj); break;
                case "--test-login": App.After(int.Parse(v), () => LoginModal.Show()); break;
                case "--test-whatsnew": App.After(int.Parse(v), WhatsNewModal.Show); break;
                case "--lang": AppSettings.Current.UiLanguage = v; OnLanguageChanged(); break;
                case "--test-pip": App.After(int.Parse(v), Pip.Enter); break;
                case "--test-pip-lock": App.After(int.Parse(v), () => { Pip.Enter(); App.After(1500, () => Pip.SetLocked(true)); }); break;
                case "--test-scroll": App.After(3500, () => UI.ScrollJump(_cur?.MainScroll ?? 0, float.Parse(v, System.Globalization.CultureInfo.InvariantCulture))); break;
                case "--page": OpenRoot(v); break;
                case "--test-click": _testClickAt = Environment.TickCount64 + double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) * 1000; break;
                case "--test-next": _testNextAt = Environment.TickCount64 + double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) * 1000; break;
                case "--bench-video" when App.Test:
                {
                    var bVid = v;
                    // Benchmark 1) 100% cold uncached cut-through start, 2) warm hovered/prefetched click, 3) SSD MediaCache click!
                    App.After(650, () =>
                    {
                        T.Stop();
                        MediaCache.Drop(bVid);
                        OpenVideo(new VideoItem { VideoId = bVid, Title = "Bench Cold" }, "bench-cold");
                    });
                    App.After(3600, () =>
                    {
                        T.Stop();
                        OpenRoot("home");
                        QuickStream.Forget(bVid);
                        Resolver.Instance.Forget(bVid);
                        QuickStream.Prefetch(bVid, urgent: true);
                    });
                    App.After(5200, () =>
                    {
                        OpenVideo(new VideoItem { VideoId = bVid, Title = "Bench Prefetched" }, "bench-warm");
                    });
                    App.After(6500, () =>
                    {
                        T.Stop();
                        OpenRoot("home");
                        QuickStream.Forget(bVid);
                        Resolver.Instance.Forget(bVid);
                        Db.Flush();
                    });
                    App.After(7000, () =>
                    {
                        OpenVideo(new VideoItem { VideoId = bVid, Title = "Bench SSD Cache" }, "bench-cache");
                    });
                    App.After(8300, () => W.PostQuitMessage(0));
                    break;
                }
                case "--bench-rapid" when App.Test:
                {
                    // Rapid-click stress benchmark: simulates sweeping 4 unrelated cards (`Prefetch(urgent: true)`) right before clicking
                    // each of the 4 videos from the user's bug report (`ggZsG7ixR8o,fNzvlQlsg1o,qq8ievhs0FA,1SiRPG0lxgU`),
                    // followed by a settled-hover click!
                    var vids = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    string[] sweepDecoys = ["wXq0mnIEELk", "YCCfVbmEVHw", "Q8xU1phNRkk", "QS1ySSRSTHQ"];
                    int stepMs = 700;
                    foreach (var vid in vids)
                    {
                        var targetVid = vid;
                        int fireAt = stepMs;
                        App.After(fireAt, () =>
                        {
                            MediaCache.Drop(targetVid);
                            QuickStream.Forget(targetVid);
                            Resolver.Instance.Forget(targetVid);
                            StreamProxy.Instance.Forget(targetVid);
                            // Flood UrgentGate with decoy mouse-sweep cards + targetVid itself 35ms before clicking targetVid!
                            foreach (var d in sweepDecoys) QuickStream.Prefetch(d, urgent: true);
                            QuickStream.Prefetch(targetVid, urgent: true);
                        });
                        App.After(fireAt + 35, () =>
                        {
                            OpenVideo(new VideoItem { VideoId = targetVid, Title = "Rapid " + targetVid }, "bench-rapid");
                        });
                        stepMs += 2100;
                    }
                    // Final test: 250ms settled hover before click on the last video!
                    if (vids.Length > 0)
                    {
                        var hovVid = vids[0];
                        App.After(stepMs, () =>
                        {
                            T.Stop();
                            OpenRoot("home");
                            MediaCache.Drop(hovVid);
                            QuickStream.Forget(hovVid);
                            StreamProxy.Instance.Forget(hovVid);
                            QuickStream.Prefetch(hovVid, urgent: true);
                        });
                        App.After(stepMs + 350, () =>
                        {
                            OpenVideo(new VideoItem { VideoId = hovVid, Title = "Hovered " + hovVid }, "bench-hover");
                        });
                        stepMs += 1700;
                    }
                    App.After(stepMs, () => W.PostQuitMessage(0));
                    break;
                }
            }
        }
        if (App.Bench) _benchStep = 0;
        if (App.Test && args.Contains("--test-sc"))
        {
            AppSettings.Current.SoundCloudWave = true;
            App.After(5500, () => P.Command("script-message", "flux-show", "yes"));
        }
        if (args.Contains("--test-tabs"))
        {
            OpenInNewTab("video", "kJQP7kiw5Fk", "Luis Fonsi - Despacito ft. Daddy Yankee", "Luis Fonsi");
            OpenInNewTab("root", "downloads", "");
        }
        if (LinkRouter.StartupUrl is { Length: > 0 } startUrl)
        {
            _ = WarmPlayer();
            App.Post(() => HandleDropped(startUrl, newTab: false, backgroundTab: false));
        }
    }

    private static DateTime CookieStamp() => File.Exists(Paths.Cookies) ? File.GetLastWriteTimeUtc(Paths.Cookies) : default;

    // ---------------- navigation ----------------

    public static IPage? Current => _cur;

    public static void Navigate(IPage page, bool push = true, bool keepTabDir = false)
    {
        if (_cur == page) return;
        if (!keepTabDir) _navTabDir = 0;
        PreviewPlayer.HideNow();
        if (_cur != null)
        {
            _cur.Hidden();
            if (push)
            {
                _back.Remove(_cur);
                _back.Add(_cur);
                if (_back.Count > 16) _back.RemoveAt(0);
                _forward.Clear();
            }
        }
        _cur = page;
        _navAt = Environment.TickCount64;
        page.Shown();
        App.Invalidate();
    }

    public static void Back()
    {
        if (_fullscreen) { P.SetFullscreenFlag(false); return; }
        if (_back.Count == 0) return;
        Sfx.Back();
        var prev = _back[^1];
        _back.RemoveAt(_back.Count - 1);
        if (_cur != null)
        {
            _forward.Remove(_cur);
            _forward.Add(_cur);
            if (_forward.Count > 16) _forward.RemoveAt(0);
        }
        SyncTab(prev);
        Navigate(prev, push: false);
    }

    public static void Forward()
    {
        if (_fullscreen || _forward.Count == 0) return;
        Sfx.Tab();
        var next = _forward[^1];
        _forward.RemoveAt(_forward.Count - 1);
        if (_cur != null)
        {
            _back.Remove(_cur);
            _back.Add(_cur);
            if (_back.Count > 16) _back.RemoveAt(0);
        }
        SyncTab(next);
        Navigate(next, push: false);
    }

    /// <summary>The active tab follows the page on screen, also when the user steps back.</summary>
    private static void SyncTab(IPage p)
    {
        switch (p)
        {
            case WatchPage w: SetTab("video", w.Video.VideoId, w.Title, w.Video.Channel); break;
            case ChannelPage c: SetTab("channel", c.ChannelId, c.Name); break;
            case FeedPage { Kind: "search" } f: SetTab("search", f.Arg ?? "", ""); break;
            case FeedPage { Kind: "playlist" } f: SetTab("playlist", f.Arg is { Length: > 2 } a && a.StartsWith("VL") ? a[2..] : f.Arg ?? "", f.Caption ?? ""); break;
            default: if (p.Tag.Length > 0) SetTab("root", p.Tag, ""); break;
        }
    }

    public static void OpenRoot(string tag)
    {
        if (tag == "tiktok") return;
        var p = RootPage(tag);
        SetTab("root", tag, "");
        if (_cur == p) { UI.ScrollBy(p.MainScroll, -1e9f); p.Refresh(); }
        else Navigate(p);
    }

    // the playlist a video was last opened in, so a parked tab comes back with its list (bounded)
    private static readonly Dictionary<string, string> _listOf = new();

    /// <param name="playlistId">Watch inside this playlist or mix: its items show beside the video and follow one another.</param>
    public static void OpenVideo(VideoItem v, string source, string? playlistId = null, double? startAt = null)
    {
        Sfx.VideoOpen();
        if (playlistId == null && source.StartsWith("playlist:VL", StringComparison.Ordinal)) playlistId = source[11..];
        if (playlistId != null)
        {
            if (_listOf.Count > 64 && !_listOf.ContainsKey(v.VideoId))
            {
                var first = _listOf.Keys.FirstOrDefault();
                if (first != null) _listOf.Remove(first);
            }
            _listOf[v.VideoId] = playlistId;
        }
        else _listOf.Remove(v.VideoId);
        bool wasVideoTab = _tab >= 0 && _tab < _tabs.Count && _tabs[_tab].Kind == "video";
        SetTab("video", v.VideoId, v.Title, v.Channel);
        if (_tab >= 0 && _tab < _tabs.Count)
        {
            _tabs[_tab].StartPaused = false;
            if (!wasVideoTab)
            {
                _tabs[_tab].AudioOnly = false;
                if (AppSettings.Current.AudioOnlyMode)
                {
                    AppSettings.Current.AudioOnlyMode = false;
                    P.SetVideoEnabled(true);
                }
            }
            else
            {
                AppSettings.Current.AudioOnlyMode = _tabs[_tab].AudioOnly;
            }
        }
        var existing = _back.OfType<WatchPage>().LastOrDefault(w => w.Video.VideoId == v.VideoId && w.PlaylistId == playlistId);
        if (startAt is { } from)
        {
            // a link with a time in it: that is the place, whatever was watched before
            if (_tab >= 0 && _tab < _tabs.Count) _tabs[_tab].Position = from;
            SaveTabPos(v.VideoId, from);
        }
        Navigate(existing ?? new WatchPage(v, source, playlistId));
        // the video is already playing in this tab: nothing was loaded anew, so go to the time of the link
        if (startAt is { } to && CurrentTabOwnsMainPlayer && MainPos(v.VideoId) != null) P.SeekAbsolute(to);
    }

    /// <summary>Ctrl+C with nothing selected: the link to what is on screen, ready to send to someone.</summary>
    private static bool CopyPageLink(bool withTime)
    {
        string? url = null, what = L.T("Ссылка на страницу скопирована", "Page link copied");
        switch (_cur)
        {
            case WatchPage w:
                url = w.PageLink(withTime);
                what = w.PlaylistId != null ? L.T("Ссылка на видео в плейлисте скопирована", "Playlist video link copied")
                     : withTime ? L.T("Ссылка на видео с текущего момента скопирована", "Timestamped video link copied")
                     : L.T("Ссылка на видео скопирована", "Video link copied");
                break;
            case ChannelPage c: url = "https://www.youtube.com/channel/" + c.ChannelId; what = L.T("Ссылка на канал скопирована", "Channel link copied"); break;
            case ShortsPage { CurrentId: { } sid }: url = "https://www.youtube.com/shorts/" + sid; what = L.T("Ссылка на Shorts скопирована", "Short link copied"); break;
            case FeedPage { Kind: "search", Arg: { } q }: url = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(q); what = L.T("Ссылка на поиск скопирована", "Search link copied"); break;
            case FeedPage { Kind: "playlist", Arg: { Length: > 2 } pl }: url = "https://www.youtube.com/playlist?list=" + pl[2..]; what = L.T("Ссылка на плейлист скопирована", "Playlist link copied"); break;
        }
        if (url == null) return false;
        if (App.Test) { Paths.Log("copy link: " + url); return true; }
        W.SetClipboardText(App.Hwnd, url);
        Toast(what, Th.Good, 2200);
        return true;
    }

    public static void OpenChannel(string id, string name)
    {
        Sfx.Channel();
        SetTab("channel", id, name);
        Navigate(new ChannelPage(id, name));
    }

    /// <summary>A list of shorts (a channel's Shorts tab) in the Shorts player, starting at one of them.</summary>
    public static void OpenShorts(List<VideoItem> items, int index)
    {
        Sfx.VideoOpen();
        SetTab("root", "shorts", "");
        Navigate(new ShortsPage(items, index));
    }

    public static void OpenPlaylist(string id, string title)
    {
        Sfx.Tab();
        SetTab("playlist", id, title);
        Navigate(new FeedPage("playlist", "VL" + id, title));
    }

    public static void OpenSearch(string q)
    {
        SetTab("search", q, "");
        Navigate(new FeedPage("search", q, null));
    }

    /// <summary>mpv starts off the UI thread the first time a card is hovered or opened.</summary>
    public static Task WarmPlayer() => _mpvInit ??= Task.Run(() =>
    {
        try { P.Mute = App.Mute; P.ScriptOpts = "fluxosc-iconfont=" + Gfx.IconFont; P.Init(App.VideoHwnd); }
        catch (Exception e) { Paths.Log("mpv init: " + e); }
    });

    public static void Play(VideoItem v, string source, bool startPaused = false, bool forceReplacePip = false, double? startAt = null)
    {
        // Never silently hijack an active Picture-in-Picture window when user switches tabs or opens another video!
        if (Pip.Active && !forceReplacePip && T.Current?.VideoId != v.VideoId) return;
        W.SetEcoQoS(false);
        CancelSpace2x();
        MaybeHandoffToBg(v.VideoId);
        double? exactStart = null;
        var tab = _tab >= 0 && _tab < _tabs.Count ? _tabs[_tab] : null;
        var playKey = tab?.Kind == "video" && tab.Arg == v.VideoId ? tab.PlayKey : v.VideoId;
        var fromBackground = BgPlayers.Has(playKey);
        if (fromBackground)
        {
            var pos = BgPlayers.GetTimePos(playKey);
            if (pos > 0.3) { exactStart = startPaused ? pos : pos + 0.038; P.NextLoadExactStart = true; }
            if (startPaused)
            {
                BgPlayers.Stop(playKey, saveToDb: false);
                fromBackground = false;
            }
        }
        else if (!v.IsShort && tab != null && _mainTabKey == tab.Key && MainPos(v.VideoId) is > 0.3 and var livePos)
        {
            // the same video loaded again (another quality, another list): it goes on from here, not from where the tab was
            // last left. At its very end it starts over.
            exactStart = P.Duration > 0 && livePos >= P.Duration - 2 ? 0 : livePos;
        }
        else if (!v.IsShort && tab?.Position is > 0.3)
        {
            exactStart = tab.Position;
        }
        else if (!v.IsShort && _tabPos.TryGetValue(v.VideoId, out var savedPos) && savedPos > 0.3)
        {
            exactStart = savedPos;
        }

        // another tab may be playing this very video in the background: one video, one sound
        foreach (var o in _tabs)
            if (o.Kind == "video" && o.Arg == v.VideoId && o.PlayKey != playKey && BgPlayers.Has(o.PlayKey)) BgPlayers.Stop(o.PlayKey, saveToDb: false); // (a late write would land in the new session)

        if (startAt is { } wanted)
        {
            exactStart = wanted;
            P.NextLoadExactStart = true;
            if (fromBackground) { BgPlayers.Stop(playKey, saveToDb: false); fromBackground = false; } // or the hand-off would jump to its place
        }
        int reqGen = ++_playReqGen;
        VideoReady = false;
        bool StartNow()
        {
            if (reqGen != _playReqGen || !P.IsReady) return false;
            if (tab != null && (_tab < 0 || _tab >= _tabs.Count || _tabs[_tab].Key != tab.Key)) return false;
            _mainTabKey = tab?.Key;
            if (Pip.Active && forceReplacePip) Pip.UpdatePinned(v.VideoId, tab?.Key);
            _pendingBgHandoff = fromBackground ? playKey : null;
            _pendingBgHandoffAt = Environment.TickCount64;
            _pendingBgVideoId = fromBackground ? v.VideoId : null;

            // Keep exact volume consistent across tab switches (never auto-unmute before handoff mute is configured!)
            int wantVol = tab is { CustomVolume: >= 0 } ? tab.CustomVolume : Math.Clamp(AppSettings.Current.Volume, 0, MpvPlayer.MaxVolume);
            if (Math.Abs(P.Volume - wantVol) > 0.5)
            {
                _suppressVolSfxUntil = Environment.TickCount64 + 350;
                P.SetVolumeSmooth(wantVol, 0, autoUnmute: false);
            }

            if (fromBackground)
            {
                SetProgrammaticMute(true, holdUntilFileLoaded: true);
            }
            else
            {
                bool wantMute = App.Mute || _userMuted || (tab is { CustomMuted: true });
                SetProgrammaticMute(wantMute);
            }
            if (v.IsShort && source == "shorts") P.Command("set", "loop-file", "inf");
            else if (T.Current?.VideoId != v.VideoId || T.CurrentSource == "shorts") P.Command("set", "loop-file", "no");
            // Always restore video decoding BEFORE loadfile when not in Audio-Only mode (and ALWAYS for Shorts!)
            _videoHiddenSince = 0;
            if (!AppSettings.Current.AudioOnlyMode || Pip.Active || (v.IsShort && source == "shorts")) { _pendingVideoRestore = false; P.SetVideoEnabled(true); }
            T.Play(v, source, exactStart, startPaused);
            return true;
        }

        var outKey = _outgoingBgKey;
        var outFinalMute = _outgoingBgFinalMute;
        if (outKey != null) _outgoingBgKey = null;

        var warm = WarmPlayer();
        if (outKey != null && warm.IsCompleted)
        {
            _ = Task.Run(async () =>
            {
                // Here the main player is about to load the next video, so the wait is bounded: long enough for a warm
                // background start, short enough not to hold the click.
                await BgPlayers.WaitReadyAsync(outKey, timeoutMs: 350).ConfigureAwait(false);
                App.Post(() =>
                {
                    if (BgPlayers.Failed(outKey)) Paths.Log($"tab handoff: background player {outKey} did not start (its tab stays silent)");
                    if (!outFinalMute) BgPlayers.SetMute(outKey, false);
                    if (reqGen != _playReqGen) return;
                    SetProgrammaticMute(true, holdUntilFileLoaded: true);
                    P.SetPause(true);
                    // The user moved on within the wait: nothing will load, so nothing would ever release the hold.
                    // The player stayed muted and every later press of M was ignored for the remembered mute.
                    if (!StartNow()) SetProgrammaticMute(App.Mute || _userMuted);
                });
            });
        }
        else if (warm.IsCompleted) StartNow();
        else _ = warm.ContinueWith(_ => App.Post(() =>
        {
            if (outKey != null && !outFinalMute) BgPlayers.SetMute(outKey, false);
            StartNow();
        }));
    }

    public static void PlayFile(DownloadItem d)
    {
        W.SetEcoQoS(false);
        CancelSpace2x();
        int reqGen = ++_playReqGen;
        VideoReady = false;
        void StartNow()
        {
            if (reqGen != _playReqGen || !P.IsReady) return;
            // the file belongs to no tab: the tab that had the player keeps its place and stops being its owner
            if (_tabs.Find(t => t.Key == _mainTabKey) is { Kind: "video" } mt && MainPos(mt.Arg) is { } at)
            {
                mt.Position = at;
                mt.StartPaused = P.Paused;
                SaveTabPos(mt.Arg, at);
            }
            _mainTabKey = null;
            ClearPendingHandoff();
            SetProgrammaticMute(App.Mute || _userMuted); // not the mute of the tab that was here
            _videoHiddenSince = 0;
            if (!AppSettings.Current.AudioOnlyMode || Pip.Active) P.SetVideoEnabled(true);
            P.Command("set", "loop-file", "no");
            T.PlayFile(d);
        }
        var warm = WarmPlayer();
        if (warm.IsCompleted) StartNow();
        else _ = warm.ContinueWith(_ => App.Post(StartNow));
    }

    /// <summary>Returns the real active playing quality label (e.g. "4K60", "1080p") instead of a hardcoded preset.</summary>
    public static string CurrentQualityLabel(string? videoId = null)
    {
        var vid = videoId ?? T.Current?.VideoId;
        var avail = !string.IsNullOrEmpty(vid) ? QuickStream.QualitiesOf(vid) : null;
        if (P.HasActiveVideo && (vid == null || P.CurrentVideoId == vid) && (P.VideoWidth > 0 || P.VideoHeight > 0))
        {
            int liveTier = QuickStream.NormalizeTierHeight(P.VideoWidth, P.VideoHeight, null);
            if (liveTier >= 100)
            {
                var matched = avail?.FirstOrDefault(a => a.Height == liveTier);
                if (matched != null) return matched.ShortLabel;
                return liveTier switch
                {
                    >= 4320 => "8K",
                    >= 2160 => "4K",
                    >= 1440 => "2K",
                    _ => $"{liveTier}p",
                };
            }
        }
        var pq = AppSettings.Current.PlayerQuality;
        if (pq == "best")
            return avail is { Count: > 0 } ? avail[0].ShortLabel : L.T("Макс", "Max");
        if (avail is { Count: > 0 } && int.TryParse(pq, out var cap))
        {
            var eff = avail.FirstOrDefault(a => a.Height <= cap) ?? avail[^1];
            return eff.ShortLabel;
        }
        return Cards.QualityName(pq);
    }

    /// <summary>Tells the player's controls what only the app knows: is there a next video, quality, speed, title, sponsor segments.</summary>
    public static void PushPlayerState()
    {
        if (!P.IsReady) return;
        var w = _cur as WatchPage;
        var sp = _cur as ShortsPage;
        var q = T.IsLocal ? "" : CurrentQualityLabel(T.Current?.VideoId);
        var segs = new System.Text.Json.Nodes.JsonArray();
        foreach (var s in T.Segments)
            segs.Add(new System.Text.Json.Nodes.JsonArray(
                System.Text.Json.Nodes.JsonValue.Create(s.Start),
                System.Text.Json.Nodes.JsonValue.Create(s.End),
                System.Text.Json.Nodes.JsonValue.Create(s.Category)));
        var shortOv = sp != null && AppSettings.Current.ShortsPanelHidden && AppSettings.Current.ShortsInfoOverlay;
        var curSpeed = P.Speed;
        var speedTxt = Math.Abs(curSpeed - 1.0) < 0.01 ? "1×" : $"{curSpeed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}×";
        var o = new System.Text.Json.Nodes.JsonObject
        {
            ["next"] = w?.NextUp() != null,
            ["quality"] = T.IsLocal ? "" : q,
            ["speed"] = speedTxt,
            ["title"] = sp != null ? sp.CurrentTitle : (T.Current?.Title ?? ""),
            ["channel"] = sp != null ? sp.CurrentChannel : "",
            ["likes"] = sp != null ? sp.CurrentLikes : "",
            ["short_overlay"] = shortOv,
            ["is_short"] = sp != null,
            ["is_live"] = P.IsLiveStream || (T.Current?.IsLive ?? false),
            ["lang"] = AppSettings.Current.UiLanguage,
            ["segments"] = segs,
            ["rclick"] = AppSettings.Current.RightClickPause ? "pause" : "menu",
            ["accent"] = Themes.Hex(Th.Brand),
            ["accent2"] = Themes.Hex(Th.Brand2 != 0 ? Th.Brand2 : Th.Brand),
            ["panel"] = Themes.Hex(Th.Panel),
            ["card"] = Themes.Hex(Th.Card),
            ["text"] = Themes.Hex(Th.Text),
            ["light"] = Th.Light,
            ["ui_scale"] = AppSettings.Current.UiScale,
            ["corners"] = AppSettings.Current.UiCornerStyle,
            ["card_style"] = AppSettings.Current.UiCardStyle,
            ["font"] = Gfx.ActiveFontName(),
            ["neon_glow"] = AppSettings.Current.UiNeonGlow,
            ["player_style"] = string.IsNullOrEmpty(AppSettings.Current.PlayerStyle) ? "flux" : AppSettings.Current.PlayerStyle,
            ["theater"] = AppSettings.Current.TheaterMode,
            ["pip"] = Pip.Active,
            ["subs"] = w?.SubsOn ?? false,
            ["chapters"] = w?.ChaptersJson() ?? new System.Text.Json.Nodes.JsonArray(),
            ["heatmap"] = w?.HeatmapJson() ?? new System.Text.Json.Nodes.JsonArray(),
            ["sc_on"] = AppSettings.Current.SoundCloudWave && !AppSettings.Current.AudioOnlyMode && !Pip.Active && sp == null,
            ["sc_comments"] = w?.PlayerCommentsJson() ?? new System.Text.Json.Nodes.JsonArray(),
        };
        P.Command("script-message-to", "fluxosc", "flux-state", o.ToJsonString());
    }

    /// <summary>Ultra-cheap live accent push to mpv OSC scrubber + glass dock during real-time video theme morphing.</summary>
    public static void PushPlayerAccent()
    {
        if (!P.IsReady || !P.HasMedia) return;
        uint b2 = Th.Brand2 != 0 ? Th.Brand2 : Th.Brand;
        P.Command("script-message-to", "fluxosc", "flux-accent", Themes.Hex(Th.Brand), Themes.Hex(b2), Themes.Hex(Th.Panel));
    }

    private static void OnPlayerMessage(string what, string arg)
    {
        var w = _cur as WatchPage;
        switch (what)
        {
            case "thumb":
                Storyboard.Request(T.Current?.VideoId,
                    double.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : 0);
                break;
            case "next": w?.GoNext(); break;
            case "theater": w?.ToggleTheater(); break;
            case "pip": TogglePip(); break;
            case "pip-lock": Pip.SetLocked(!Pip.Locked); break;
            case "pip-back": Pip.BackToApp(); break;
            case "pip-close": Pip.Exit(); T.Stop(); VideoReady = false; AfterPip(); break;
            case "menu-quality": w?.QualityMenu(); break;
            case "menu-speed": w?.SpeedMenu(); break;
            case "menu-subs": w?.TracksMenu(); break;
            case "toggle-loop":
                if (_cur is ShortsPage sh) sh.ToggleLoop();
                else P.Command("cycle-values", "loop-file", "inf", "no");
                break;
            case "toggle-sc":
                AppSettings.Current.SoundCloudWave = !AppSettings.Current.SoundCloudWave;
                AppSettings.Current.Save();
                PushPlayerState();
                App.Invalidate();
                break;
            case "toggle-style":
                SetPlayerStyle(AppSettings.Current.PlayerStyle == "youtube" ? "flux" : "youtube");
                break;
            case "unskip":
                if (double.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var unskipAt))
                    T.UnskipSegment(unskipAt);
                break;
            case "seek": // the on-video bar: "<seconds> exact|scrub"
            {
                var sp = arg.Split(' ');
                if (double.TryParse(sp[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seekAt))
                {
                    if (sp.Length > 1 && sp[1] == "scrub") P.SeekScrub(Math.Max(0, seekAt));
                    else P.SeekExact(Math.Max(0, seekAt));
                }
                break;
            }
            case "manual-seek":
                if (double.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var manualAt))
                    T.OnManualSeek(manualAt);
                break;
            case "menu":
                if (w != null) w.MoreMenu();
                else (_cur as ShortsPage)?.OpenContextMenu();
                break;
        }
    }

    private static void OnEnded(bool eof)
    {
        CancelSpace2x();
        Paths.Log($"ended {T.Current?.VideoId}: autoplay {(AppSettings.Current.Autoplay ? "on" : "off")}");
        if (!eof) return;
        if (T.Current is { } ended) _tabPos.Remove(ended.VideoId);
        if (_cur is ShortsPage sp) { sp.OnShortEnded(); return; }
        if (_cur is WatchPage w && w.Video.VideoId == T.Current?.VideoId && (w.ContinuesList || AppSettings.Current.Autoplay)) w.GoNext();
    }

    // ---------------- search ----------------

    private static void OnSearchChanged()
    {
        var q = _search.Text.Trim();
        var gen = ++_suggestGen;
        if (q.Length == 0 || q.StartsWith("http")) { Suggest.Hide(); return; }
        App.After(110, () =>
        {
            if (gen != _suggestGen) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var list = await InnerTube.Instance.SuggestAsync(q);
                    App.Post(() => { if (gen == _suggestGen && _search.Focused) Suggest.Show(list, _searchBox); });
                }
                catch { }
            });
        });
    }

    private static void Submit(string text)
    {
        var q = text.Trim();
        _suggestGen++;
        Suggest.Hide();
        if (q.Length == 0) return;
        W.SetFocus(App.Hwnd);
        var vid = ExtractYouTubeId(q);
        var list = System.Text.RegularExpressions.Regex.Match(q, @"[?&]list=([A-Za-z0-9_-]{10,})");
        if (vid != null) OpenVideo(new VideoItem { VideoId = vid }, "link", list.Success ? list.Groups[1].Value : null, ExtractYouTubeTime(q) is > 1 and var at ? at : null);
        else if (list.Success && q.Contains("youtube.com/")) OpenPlaylist(list.Groups[1].Value, "");
        else if (Uri.TryCreate(q, UriKind.Absolute, out var u) && u.Scheme.StartsWith("http"))
        {
            Downloader.Instance.Enqueue(q);
            OpenRoot("downloads");
            Toast(L.T("Ссылка добавлена в загрузки", "Link added to downloads"), Th.Good);
        }
        else OpenSearch(q);
    }

    public static string? ExtractYouTubeId(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s, @"(?:(?:youtube(?:-nocookie)?\.com)/(?:watch\?(?:.*&)?v=|shorts/|live/|embed/)|youtu\.be/)([A-Za-z0-9_-]{11})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static double ExtractYouTubeTime(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s, @"[?&#](?:t|start)=([0-9hms]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return 0;
        var raw = m.Groups[1].Value.ToLowerInvariant();
        if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var secs)) return secs;
        double total = 0;
        foreach (System.Text.RegularExpressions.Match part in System.Text.RegularExpressions.Regex.Matches(raw, @"(\d+)([hms])"))
        {
            if (!double.TryParse(part.Groups[1].Value, out var n)) continue;
            total += part.Groups[2].Value[0] switch { 'h' => n * 3600, 'm' => n * 60, _ => n };
        }
        return total;
    }

    /// <summary>Handles links, playlists, channels, local media files, or search text dropped via OLE Drag-and-Drop.</summary>
    public static void HandleDropped(string raw, bool newTab, bool backgroundTab)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (W.IsIconic(App.Hwnd)) W.ShowWindow(App.Hwnd, W.SW_SHOWNORMAL);
        W.SetForegroundWindow(App.Hwnd);

        if (raw.StartsWith("localfile:", StringComparison.Ordinal))
        {
            var path = raw[10..];
            if (!File.Exists(path)) return;
            Sfx.VideoOpen();
            var title = Path.GetFileNameWithoutExtension(path);
            PlayFile(new DownloadItem { File = path, Title = title, Url = path });
            Toast(L.T("Открыт файл: ", "Opened file: ") + title, Th.Good, 2400);
            return;
        }

        var url = DropTarget.ExtractUrl(raw) ?? raw.Trim();
        var vid = ExtractYouTubeId(url);
        var list = System.Text.RegularExpressions.Regex.Match(url, @"[?&]list=([A-Za-z0-9_-]{10,})");
        if (vid != null)
        {
            var at = ExtractYouTubeTime(url);
            if (at > 1) SaveTabPos(vid, at);
            var pl = list.Success ? list.Groups[1].Value : null;
            if (pl != null) _listOf[vid] = pl;
            if (newTab)
            {
                OpenVideoInNewTab(new VideoItem { VideoId = vid }, activate: !backgroundTab);
                if (backgroundTab) Toast(L.T("Видео добавлено в фоновую вкладку", "Video added to background tab"), Th.Good, 2000);
            }
            else
            {
                OpenVideo(new VideoItem { VideoId = vid }, "drop", pl);
            }
            return;
        }

        if (list.Success && url.Contains("youtube.com/", StringComparison.OrdinalIgnoreCase))
        {
            if (newTab) OpenInNewTab("playlist", list.Groups[1].Value, "", "", activate: !backgroundTab);
            else OpenPlaylist(list.Groups[1].Value, "");
            return;
        }

        var ch = System.Text.RegularExpressions.Regex.Match(url, @"youtube\.com/channel/(UC[A-Za-z0-9_-]{16,})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (ch.Success)
        {
            if (newTab) OpenInNewTab("channel", ch.Groups[1].Value, "", "", activate: !backgroundTab);
            else OpenChannel(ch.Groups[1].Value, "");
            return;
        }

        var handle = System.Text.RegularExpressions.Regex.Match(url, @"youtube\.com/(@[A-Za-z0-9_.-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (handle.Success)
        {
            var h = handle.Groups[1].Value;
            _search.Text = h;
            if (newTab) OpenInNewTab("search", h, "", "", activate: !backgroundTab);
            else OpenSearch(h);
            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            Downloader.Instance.Enqueue(url);
            OpenRoot("downloads");
            Toast(L.T("Ссылка добавлена в загрузки", "Link added to downloads"), Th.Good);
            return;
        }

        var q = raw.Trim();
        _search.Text = q;
        if (newTab) OpenInNewTab("search", q, "", "", activate: !backgroundTab);
        else OpenSearch(q);
    }

    /// <summary>Handles a YouTube URL automatically intercepted from any browser window.</summary>
    public static void HandleBrowserInterceptUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (W.IsIconic(App.Hwnd)) W.ShowWindow(App.Hwnd, W.SW_SHOWNORMAL);
        W.SetForegroundWindow(App.Hwnd);

        // Video, Shorts ID, Playlist, Channel, or @handle -> open directly
        if (ExtractYouTubeId(url) != null
            || System.Text.RegularExpressions.Regex.IsMatch(url, @"[?&]list=[A-Za-z0-9_-]{10,}")
            || System.Text.RegularExpressions.Regex.IsMatch(url, @"youtube\.com/(?:channel/UC|@[A-Za-z0-9_.-]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            HandleDropped(url, newTab: false, backgroundTab: false);
            Toast(L.T("Открыто из браузера", "Opened from browser"), Th.Brand, 2000);
            return;
        }

        // YouTube Search results -> open in FluxTube Search
        var sm = System.Text.RegularExpressions.Regex.Match(url, @"[?&]search_query=([^&]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (sm.Success)
        {
            var sq = Uri.UnescapeDataString(sm.Groups[1].Value.Replace('+', ' ')).Trim();
            if (sq.Length > 0)
            {
                _search.Text = sq;
                OpenSearch(sq);
                Toast(L.T("Поиск открыт из браузера", "Search opened from browser"), Th.Brand, 2000);
                return;
            }
        }

        // YouTube Shorts feed or Home
        if (url.Contains("/shorts", StringComparison.OrdinalIgnoreCase))
            OpenRoot("shorts");
        else
            OpenRoot("home");
        Toast(L.T("YouTube открыт в FluxTube", "YouTube opened in FluxTube"), Th.Brand, 2000);
    }

    private static void DrawDropOverlay(float w, float h)
    {
        if (!DropTarget.IsDragging) return;
        bool onTabs = DropTarget.DragToNewTab;
        Gfx.Fill(new R(0, 0, w, h), Gfx.Fade(0xFF000000, Th.Light ? 0.20f : 0.48f));
        if (onTabs)
        {
            var tabZone = new R(0, TopH, w, TabH);
            Gfx.Fill(tabZone, Gfx.Fade(Th.Brand, 0.24f));
            Gfx.Stroke(tabZone.Inset(2), Th.Brand, 6, 2f);
        }
        else
        {
            Gfx.Stroke(new R(12, TopH + TabH + 10, w - 24, MathF.Max(60, h - TopH - TabH - 22)), Gfx.Fade(Th.Brand, 0.72f), 14, 2f);
        }

        float cw = MathF.Min(460, w - 48), ch = 122;
        var card = new R(Gfx.Snap((w - cw) / 2), Gfx.Snap((h - ch) / 2), cw, ch);
        Gfx.Fill(card.Inset(-4), Gfx.Fade(0xFF000000, 0.34f), 20);
        Gfx.FillFrosted(card, Th.Panel, 16, opacity: 0.96f);
        Gfx.Stroke(card, Gfx.Fade(Th.Brand, 0.75f), 16, 1.5f);

        var badge = new R(card.X + 20, card.Y + (ch - 48) / 2, 48, 48);
        Gfx.Fill(badge, Gfx.Fade(Th.Brand, 0.18f), 12);
        Gfx.Icon(onTabs ? Th.Add : Th.Play, badge, 20, Th.Brand);

        float tx = badge.Right + 16, tw = card.Right - tx - 20;
        var title = Gfx.Text(DropTarget.DragTitle, 16, 600, tw, 1);
        Gfx.Draw(title, tx, card.Y + 22, Th.Text);
        if (DropTarget.DragSubtitle.Length > 0)
        {
            var sub = Gfx.Text(DropTarget.DragSubtitle, 12.5f, 400, tw, 1);
            Gfx.Draw(sub, tx, card.Y + 48, Th.Sub);
        }
        var hint = Gfx.Text(onTabs ? L.T("Отпустите — откроется в новой вкладке", "Drop to open in a new tab") : L.T("На панель вкладок или Ctrl — открыть в новой вкладке", "Drop on tab bar or hold Ctrl to open in a new tab"), 11.5f, 500, tw, 1);
        Gfx.Draw(hint, tx, card.Bottom - 30, Th.Brand);
    }

    // ---------------- the frame ----------------

    public static void WantVideo(R r, string videoId, R? clipRect = null, float radius = 0)
    {
        if (_fsAnimAt > 0 && _fsFromRect.W > 10 && _fsFromRect.H > 10)
        {
            float dur = _fullscreen ? 320f : 290f;
            float t = Math.Clamp((UI.Now - _fsAnimAt) / dur, 0f, 1f);
            if (t < 1f)
            {
                float inv = 1f - t;
                float e = 1f - inv * inv * inv * inv * inv; // quintic ease-out for silky seamless zoom
                r = new R(
                    Gfx.Snap(_fsFromRect.X + (r.X - _fsFromRect.X) * e),
                    Gfx.Snap(_fsFromRect.Y + (r.Y - _fsFromRect.Y) * e),
                    Gfx.Snap(_fsFromRect.W + (r.W - _fsFromRect.W) * e),
                    Gfx.Snap(_fsFromRect.H + (r.H - _fsFromRect.H) * e));
                radius = _fsFromRadius + (radius - _fsFromRadius) * e;
                clipRect = _fullscreen ? r : (clipRect ?? r);
                UI.Animate();
            }
            else
            {
                _fsAnimAt = 0;
            }
        }
        _videoRect = r; _videoClip = clipRect ?? r; _videoRadius = radius; _videoWanted = true; _videoFor = videoId;
    }

    public static void ToggleSidebar()
    {
        var s = AppSettings.Current;
        s.SidebarCollapsed = !s.SidebarCollapsed;
        s.Save();
        App.Invalidate();
    }

    public static void SetZoom(float scale)
    {
        var s = AppSettings.Current;
        var next = MathF.Round(Math.Clamp(scale, 0.75f, 1.50f) * 20f) / 20f;
        if (MathF.Abs(next - s.UiScale) < 0.001f) return;
        s.UiScale = next;
        s.SaveAsync();
        Gfx.ApplyScale();
        PushPlayerState();
        Toast($"{L.T("Масштаб", "Zoom")}: {(int)MathF.Round(next * 100)}%", Th.Sub, 1600);
    }

    public static void AdjustZoom(float delta) => SetZoom(AppSettings.Current.UiScale + delta);

    public static bool VideoShown(string videoId) => VideoReady && P.IsReady && T.Current?.VideoId == videoId;

    public static bool OverVideo(float x, float y)
    {
        if (Pip.Active || !_hostVisible || !_hostRect.Contains(x, y)) return false;
        if (Menus.Open || AccountMenu.Open || SharePanel.Open || ThemeCodeEditor.Open || AudioStudioPanel.Open || LoginModal.Open || WhatsNewModal.Open || AnalyticsPanel.Open || ShazamPanel.Open || ClipPanel.Open) return false;
        if (_tabPreviewRect.W > 0 && _tabPreviewRect.Contains(x, y)) return false;
        if (_toastRect.W > 0 && _toastRect.Contains(x, y)) return false;
        return true;
    }

    public static System.Numerics.Vector2 VideoBeatShift { get; private set; }
    public static float VideoBeatGlow { get; private set; }
    public static float VideoBeatPhase => _vbPhase;
    private static float _vbBassAvg, _vbKick, _vbPhase, _vbX, _vbY, _vbVx, _vbVy;
    private static float _vbW0, _vbW1 = 1f, _vbW2, _vbW3, _vbW4;
    private static long _vbLastBeat;
    private static int _vbSign = 1;

    public static void ToggleVideoBeatShake()
    {
        AppSettings.Current.VideoBeatShake = !AppSettings.Current.VideoBeatShake;
        AppSettings.Current.SaveAsync();
        UpdateVideoBeat();
        App.Invalidate();
    }

    public static void SetPlayerStyle(string style)
    {
        var clean = style == "youtube" ? "youtube" : "flux";
        AppSettings.Current.PlayerStyle = clean;
        AppSettings.Current.Save();
        PushPlayerState();
        Toast(clean == "youtube"
            ? L.T("Стиль плеера: YouTube (сохранено)", "Player style: YouTube (saved)")
            : L.T("Стиль плеера: FluxTube (сохранено)", "Player style: FluxTube (saved)"), Th.Good, 2000);
        App.Invalidate();
    }

    /// <summary>
    /// Zero-freeze hardware DWM child-sprite beat bounce ("Видео в бит"):
    /// Uses pure v9.2.2 FFT bass transient physics to translate App.VideoHwnd with SWP_NOSIZE (0.00ms GPU,
    /// ZERO libmpv video-pan/video-zoom VO reconfigurations, ZERO ResizeBuffers, ZERO idle spin during quiet dialogue!).
    /// </summary>
    private static void UpdateVideoBeat()
    {
        bool enabled = AppSettings.Current.VideoBeatShake && !AppSettings.Current.AudioOnlyMode
            && P.IsReady && P.HasMedia && !P.Paused && !P.Muted && P.Volume > 0 && !App.Test
            && !W.IsIconic(App.Hwnd) && !Gfx.Occluded && !_fullscreen && !Pip.Active
            && CurrentTabOwnsMainPlayer && _cur is WatchPage wpVb && wpVb.Video.VideoId == T.Current?.VideoId;
        if (!enabled)
        {
            VideoBeatShift = default;
            VideoBeatGlow = 0f;
            _vbKick = _vbBassAvg = _vbX = _vbY = _vbVx = _vbVy = 0f;
            return;
        }

        AudioAnalyzer.RequestFrame(force: true, visual: false);
        float dt = (float)Math.Clamp(UI.Dt, 0.003, 0.035);
        float bass = AudioAnalyzer.BassEnergy;
        float loudGain = AudioAnalyzer.LoudnessGain;
        float dyn = AudioAnalyzer.TrackDynamics;
        _vbBassAvg += (bass - _vbBassAvg) * (1f - MathF.Exp(-dt * 6.5f));
        float kickRaw = (MathF.Max(0f, bass - _vbBassAvg * 0.84f) * 2.85f
                      + MathF.Max(0f, bass - 0.22f) * 0.92f
                      + AudioAnalyzer.BeatMotionStrength * 0.58f) * loudGain;
        _vbKick = MathF.Max(_vbKick * MathF.Exp(-dt * (13.0f + (1f - Math.Clamp(dyn - 0.6f, 0f, 1f)) * 4.5f)), Math.Clamp(kickRaw, 0f, 1.65f));

        // Branchless continuous mode-weight crossfade + 2D Spring-Damper (ZERO teleports!)
        int mode = AudioAnalyzer.PatternMode;
        float wBlend = 1f - MathF.Exp(-dt * 4.2f);
        _vbW0 += ((mode == 0 ? 1f : 0f) - _vbW0) * wBlend;
        _vbW1 += ((mode == 1 ? 1f : 0f) - _vbW1) * wBlend;
        _vbW2 += ((mode == 2 ? 1f : 0f) - _vbW2) * wBlend;
        _vbW3 += ((mode == 3 ? 1f : 0f) - _vbW3) * wBlend;
        _vbW4 += ((mode == 4 ? 1f : 0f) - _vbW4) * wBlend;

        float domAng = AudioAnalyzer.DominantAngle;
        float pan = AudioAnalyzer.StereoPan;
        float buildup = AudioAnalyzer.BuildupLevel;
        float drop = AudioAnalyzer.DropImpact;
        long beatStamp = AudioAnalyzer.BeatStamp;
        if (beatStamp != _vbLastBeat && beatStamp > 0)
        {
            _vbLastBeat = beatStamp;
            _vbSign = -_vbSign;
            float power = Math.Clamp((0.55f + AudioAnalyzer.BeatMotionStrength * 0.85f) * loudGain, 0.15f, 1.75f);
            float impY = -(125f * _vbW0 + 85f * _vbW1 + 105f * _vbW2 + 45f * _vbW3 + 165f * _vbW4) * power;
            float impX = (_vbSign * 85f * _vbW2
                        + MathF.Cos(domAng) * (42f * _vbW1 + 75f * _vbW4)
                        + pan * (32f * _vbW0 + 68f * _vbW1 + 65f * _vbW4)) * power;
            _vbVx = Math.Clamp(_vbVx + impX, -210f, 210f);
            _vbVy = Math.Clamp(_vbVy + impY, -240f, 200f);
        }

        float tgtX = pan * (4.2f * (_vbW1 + _vbW4) + 1.6f * (_vbW0 + _vbW2)) * loudGain;
        float tgtY = -buildup * 4.5f * _vbW3 - AudioAnalyzer.SubBass * 1.6f * loudGain;
        float subDt = dt * 0.5f;
        const float k = 215f, c = 22.5f;
        for (int s = 0; s < 2; s++)
        {
            _vbVx += ((tgtX - _vbX) * k - _vbVx * c) * subDt;
            _vbVy += ((tgtY - _vbY) * k - _vbVy * c) * subDt;
            _vbX = Math.Clamp(_vbX + _vbVx * subDt, -11.5f, 11.5f);
            _vbY = Math.Clamp(_vbY + _vbVy * subDt, -13.5f, 9.0f);
        }

        if (_vbKick <= 0.015f && MathF.Abs(_vbX) < 0.08f && MathF.Abs(_vbY) < 0.08f)
        {
            VideoBeatShift = default;
            VideoBeatGlow = 0f;
            return;
        }

        _vbPhase += dt * (9.0f + _vbKick * 14.0f);
        VideoBeatShift = new System.Numerics.Vector2(Gfx.Snap(_vbX), Gfx.Snap(_vbY));
        VideoBeatGlow = Math.Clamp(_vbKick * (mode == 4 ? 0.92f : 0.72f) + drop * 0.35f, 0f, 1.0f);
        UI.Animate();
    }

    public static void Draw()
    {
        float w = Gfx.W, h = Gfx.H;
        _videoWanted = false;
        _miniVideoRect = null;
        _toastRect = default;
        if (AnyModalOpen) UI.Modal = new R(-1e6f, -1e6f, 0, 0);
        var cur = T.Current;
        if (_fullscreen)
        {
            VideoBeatShift = default;
            VideoBeatGlow = 0f;
            if (cur != null)
            {
                WantVideo(new R(0, 0, w, h), cur.VideoId);
                if (!VideoShown(cur.VideoId)) UI.Spinner(w / 2, h / 2, 18, Th.Text);
            }
            _search.Hide();
            DrawToast(w, h);
            UI.Modal = null;
            Menus.Draw();
            return;
        }
        UpdateVideoBeat();

        // Single-instance active-tab shake: ONLY shake/render beat physics when THIS active WatchPage tab owns the playing audio!
        MusicStageRect = default;
        bool onActivePlayingWatch = CurrentTabOwnsMainPlayer && _cur is WatchPage wpCur && wpCur.Video.VideoId == cur?.VideoId;
        bool stagePlaying = onActivePlayingWatch && P.HasMedia && !P.Paused && !P.Muted && P.Volume > 0 && !App.Test;
        bool overdriveVol = P.Volume >= 295;
        bool shakeEnabled = (AppSettings.Current.MusicBassShake && AppSettings.Current.MusicShakeLevel != "off") || overdriveVol;
        bool musicBounceOn = AppSettings.Current.AudioOnlyMode && shakeEnabled && stagePlaying;
        MusicBounce.Update(musicBounceOn, (float)UI.Dt);
        MusicStageEffects.Update(AppSettings.Current.AudioOnlyMode && AppSettings.Current.MusicImpactEffects && stagePlaying);
        _shakeEnergy = musicBounceOn ? MusicBounce.Kick : 0f;
        _shakeBassAvg = musicBounceOn ? MusicBounce.Bass : 0f;

        // Tactile frosted/matte glass backdrop behind the entire window + GPU stylization
        Gfx.Probe("beat");
        Gfx.DrawFrostedBackdrop(w, h);
        Gfx.StylizeBackdropIfNeeded();
        Gfx.Probe("backdrop");
        // Pass 1 is only needed when the page itself draws frosted glass cards (skip wasted full-screen blur on FeedPage & normal video WatchPage!)
        bool pageNeedsGlass = _cur is not FeedPage && !(_cur is WatchPage && !AppSettings.Current.AudioOnlyMode && !SharePanel.Open);
        if (pageNeedsGlass) Gfx.CaptureGlassLayer();
        Gfx.Probe("glass");

        var playing = cur != null && P.HasMedia;
        var onWatch = (_cur is WatchPage wp && wp.Video.VideoId == cur?.VideoId)
                   || (_cur is ShortsPage shP && shP.CurrentId != null && shP.CurrentId == cur?.VideoId);
        var bar = playing && !onWatch;
        var barA = UI.Anim(UI.Id("npbar"), bar ? 1 : 0, 16);
        var barH = BarH * barA;
        var sideW = UI.Smooth(UI.Id("sidew"), AppSettings.Current.SidebarCollapsed ? 0 : SideW, 18);
        float sideVelX = (sideW - _prevSideW) / MathF.Max(0.002f, (float)UI.Dt);
        _prevSideW = sideW;

        float navDurMs = _navTabDir != 0 ? 250f : 190f;
        var navT = Math.Clamp((UI.Now - _navAt) / navDurMs, 0f, 1f);
        float inv = 1f - navT;
        float inv2 = inv * inv;
        float rem = inv2 * inv2; // quartic ease-out tail (1 -> 0)
        float ease = 1f - rem;

        var tabsH = TabH;
        var contentR = new R(sideW, TopH + tabsH, w - sideW, h - TopH - tabsH - barH);
        float dx = _navTabDir != 0 ? _navTabDir * rem * 60f : 0f;
        float dy = _navTabDir == 0 ? rem * 16f : 0f;
        float navVelX = navT < 1f && _navTabDir != 0 ? -_navTabDir * 4f * inv * inv2 * 60f / (navDurMs / 1000f) * 0.45f : 0f;
        float navVelY = navT < 1f && _navTabDir == 0 ? -4f * inv * inv2 * 16f / (navDurMs / 1000f) * 1.2f : 0f;
        bool navMb = Gfx.PushMotionBlur(contentR, navVelX, navVelY);
        Gfx.PushClip(contentR);
        var savedNavTf = Gfx.DC.Transform;
        if (navT < 1f)
        {
            float sc = (_navTabDir != 0 ? 0.980f : 0.988f) + (_navTabDir != 0 ? 0.020f : 0.012f) * ease;
            var center = new System.Numerics.Vector2(contentR.X + contentR.W * 0.5f, contentR.Y + contentR.H * 0.5f);
            Gfx.DC.Transform = System.Numerics.Matrix3x2.CreateScale(sc, sc, center)
                             * System.Numerics.Matrix3x2.CreateTranslation(dx, dy)
                             * savedNavTf;
        }
        _cur?.Draw(contentR);
        Gfx.Probe("page");
        if (navT < 1f) Gfx.DC.Transform = savedNavTf;
        if (navT < 1f)
        {
            Gfx.Fill(contentR, Gfx.Fade(Th.Bg, rem * 0.42f));
            if (_navTabDir != 0)
            {
                // Sleek leading-edge accent light sweep during horizontal tab transitions
                float sweepX = _navTabDir > 0 ? contentR.X + (1f - ease) * contentR.W * 0.25f : contentR.Right - (1f - ease) * contentR.W * 0.25f - 3f;
                uint b2 = Th.Brand2 != 0 ? Th.Brand2 : Th.Brand;
                Gfx.Fill(new R(sweepX, contentR.Y, 3f, contentR.H), Gfx.Fade(Gfx.Mix(Th.Brand, b2, ease), rem * 0.48f));
            }
            UI.Animate();
        }
        Gfx.PopClip();
        Gfx.PopMotionBlur(navMb);
        // Pass 2: capture live blurred/stylized page content (scrolling thumbnails, artwork, aurora) strictly under chrome!
        Gfx.CaptureGlassLayer();
        Gfx.Probe("glass 2");
        DrawTabs(new R(sideW, TopH, w - sideW, TabH));
        Gfx.Probe("tabs");

        // top bar: clean 8px symmetric grid with theme Panel tint (strawberry pink on Kawaii, obsidian on Neon, etc.)
        _topHits.Clear();
        Gfx.FillFrosted(new R(0, 0, w, TopH), Th.Panel, 0, opacity: 0.88f);
        var menuR = new R(16, 8, 36, 36);
        _topHits.Add(menuR);
        var tfM = MusicBounce.Push(menuR, 2, amp: 0.85f);
        if (UI.IconButton(UI.Id("sidebar:toggle"), menuR, Th.Hamburger, 15, AppSettings.Current.SidebarCollapsed ? Th.Sub : Th.Text)) App.Post(ToggleSidebar);
        MusicBounce.Pop(tfM);
        var backR = new R(56, 8, 34, 36);
        _topHits.Add(backR);
        var tfB = MusicBounce.Push(backR, 5, amp: 0.85f);
        if (UI.IconButton(UI.Id("back"), backR, Th.Back, 14, Th.Text, _back.Count > 0)) App.Post(Back);
        MusicBounce.Pop(tfB);
        var fwdR = new R(92, 8, 34, 36);
        _topHits.Add(fwdR);
        var tfF = MusicBounce.Push(fwdR, 8, amp: 0.85f);
        if (UI.IconButton(UI.Id("fwd"), fwdR, "\uE72A", 14, Th.Text, _forward.Count > 0)) App.Post(Forward);
        MusicBounce.Pop(tfF);
        var logo = new R(132, 8, 122, 36);
        _topHits.Add(logo);
        var logoId = UI.Id("logo");
        var tfLogo = MusicBounce.Push(logo, 1, amp: 1.15f);
        UI.Glow(logoId, logo, 8, UI.Hover(logo));
        Gfx.Fill(new R(140, 17, 27, 18), Th.Brand, 5);
        Gfx.Icon("\uF5B0", new R(140, 17, 27, 18), 9, Th.OnBrand);
        Gfx.Draw("FluxTube", 175, 15, 15.5f, Th.Text, 600);
        if (UI.MiddleClick(logo)) App.Post(() => { NewTab("root", "home", activate: false); Toast(L.T("Открыта новая вкладка: Главная", "Opened new tab: Home"), Th.Sub, 1800); });
        else if (UI.Click(logoId, logo)) App.Post(() => OpenRoot("home"));
        MusicBounce.Pop(tfLogo);

        const float cbw = 46, cbh = TopH;
        var zoomed = W.IsZoomed(App.Hwnd);
        if (CaptionButton("cap:close", new R(w - cbw, 0, cbw, cbh), "\uE8BB", close: true)) App.Post(() => W.PostMessageW(App.Hwnd, W.WM_CLOSE, 0, 0));
        if (CaptionButton("cap:max", new R(w - cbw * 2, 0, cbw, cbh), zoomed ? "\uE923" : "\uE922")) App.Post(() => W.ShowWindow(App.Hwnd, zoomed ? 9 : 3));
        if (CaptionButton("cap:min", new R(w - cbw * 3, 0, cbw, cbh), "\uE921")) App.Post(() => W.ShowWindow(App.Hwnd, 6));
        var rightEdge = w - cbw * 3 - 12;

        var logged = CookieStore.IsLoggedIn;
        var signInText = L.T("Войти", "Sign in");
        float accReserve = logged ? 50 : UI.PillWidth(Th.Account, signInText) + 18;
        float maxSearchW = MathF.Max(140, rightEdge - accReserve - (logo.Right + 24));
        var sw = Math.Clamp(MathF.Min(w - 720, maxSearchW), MathF.Min(140, maxSearchW), MathF.Min(600, maxSearchW));
        float contentCenter = sideW + (w - sideW) * 0.5f;
        float searchX = Math.Clamp(contentCenter - sw * 0.5f, logo.Right + 16, MathF.Max(logo.Right + 16, rightEdge - sw - accReserve));
        _searchBox = new R(Gfx.Snap(searchX), 10, sw, 34);
        float searchRad = Gfx.Corner(17);
        Gfx.FillFrosted(_searchBox, Th.Card, searchRad, opacity: 0.76f);
        if (_search.Focused)
        {
            if (AppSettings.Current.UiNeonGlow) Gfx.NeonGlow(_searchBox, searchRad, Th.Brand, 0.9f);
            else Gfx.Stroke(_searchBox, Gfx.Fade(Th.Brand, 0.85f), searchRad, 1.35f);
        }
        else if (AppSettings.Current.UiCardStyle == "dashed") Gfx.StrokeDashed(_searchBox, Gfx.Fade(Th.Brand, 0.42f), searchRad, 1.25f);
        else if (AppSettings.Current.UiCardStyle == "brutal") Gfx.Stroke(_searchBox, Gfx.Fade(Th.Ink, 0.7f), searchRad, 1.4f);
        else if (AppSettings.Current.UiCardStyle == "framed") Gfx.Stroke(_searchBox, Th.Line, searchRad, 1f);
        else if (AppSettings.Current.UiCardStyle == "neon" && AppSettings.Current.UiNeonGlow) Gfx.Stroke(_searchBox, Gfx.Fade(Th.Brand2, 0.42f), searchRad, 1f);
        else Gfx.Stroke(_searchBox, Th.A(0.14f), searchRad, 1f);
        _topHits.Add(_searchBox);
        _search.Place(_searchBox, 18, 44);
        if (UI.IconButton(UI.Id("go"), new R(_searchBox.Right - 39, 11, 32, 32), Th.Search, 14, Th.Sub)) App.Post(() => Submit(_search.Text));

        float accLeft;
        if (logged)
        {
            var ar = new R(rightEdge - 40, 8, 36, 36);
            accLeft = ar.X;
            _topHits.Add(ar);
            var tfAcc = MusicBounce.Push(ar, 22, amp: 0.78f);
            var aid = UI.Id("acc");
            var ring = UI.Anim(aid ^ 0x1313, UI.Hover(ar) || AccountMenu.Open ? 1 : 0, 22);
            if (ring > 0.01f) Gfx.Circle(ar.X + 18, ar.Y + 18, 18, Th.A(0.18f * ring));
            var acc = AccountMenu.Current;
            Cards.Avatar(ar.X + 3, ar.Y + 3, 30, acc?.Photo, acc?.Name is { Length: > 0 } nm ? nm : "?");
            if (UI.Click(aid, ar)) AccountMenu.Toggle(rightEdge, TopH - 2);
            MusicBounce.Pop(tfAcc);
        }
        else
        {
            var accW = UI.PillWidth(Th.Account, signInText);
            accLeft = rightEdge - accW;
            var accR = new R(accLeft, 9, accW, 34);
            _topHits.Add(accR);
            var tfAcc = MusicBounce.Push(accR, 22, amp: 0.75f);
            if (UI.Pill(UI.Id("acc"), accLeft, 9, 34, Th.Account, signInText, out _, Th.A(0.10f))) LoginModal.Show();
            MusicBounce.Pop(tfAcc);
        }

        var fxBtnLbl = AppSettings.Current.AudioFxEnabled ? AudioDsp.DisplayPresetName(AppSettings.Current) : "EQ";
        var fxBtnW = UI.PillWidth(Th.Headphones, fxBtnLbl);
        var fxBtnX = accLeft - fxBtnW - 8;
        if (fxBtnX > _searchBox.Right + 10)
        {
            var fxR = new R(fxBtnX, 9, fxBtnW, 34);
            _topHits.Add(fxR);
            var tfFx = MusicBounce.Push(fxR, 16, amp: 1.1f);
            if (UI.Pill(UI.Id("top:eq"), fxBtnX, 9, 34, Th.Headphones, fxBtnLbl, out _,
                AppSettings.Current.AudioFxEnabled ? Th.Brand : Th.A(0.08f),
                AppSettings.Current.AudioFxEnabled ? Th.OnBrand : Th.Text))
            {
                AudioStudioPanel.Toggle();
            }
            MusicBounce.Pop(tfFx);

            // Shazam button in the top bar whenever media is active (recognizes current track, ±2.5m window, or full video!)
            if (P.HasMedia || BgPlayers.ActiveCount > 0)
            {
                const string shzLbl = "Shazam";
                var shzW = UI.PillWidth(null, shzLbl);
                var shzX = fxBtnX - shzW - 8;
                if (shzX > _searchBox.Right + 10)
                {
                    var shzR = new R(shzX, 9, shzW, 34);
                    _topHits.Add(shzR);
                    var tfShz = MusicBounce.Push(shzR, 14, amp: 0.95f);
                    if (UI.Pill(UI.Id("top:shazam"), shzX, 9, 34, null, shzLbl, out _,
                        ShazamPanel.Open ? 0xFF0088FF : Th.A(0.08f), ShazamPanel.Open ? 0xFFFFFFFF : Th.Text))
                        ShazamPanel.Toggle();
                    MusicBounce.Pop(tfShz);
                    fxBtnX = shzX;
                }
            }

            // Analytics sits next to EQ on a video page (moved up from the row under the player); hidden when turned off in settings.
            if (_cur is WatchPage wpAn && AppSettings.Current.AnalyticsEnabled)
            {
                var anLbl = L.T("Аналитика", "Analytics");
                var anW = UI.PillWidth(null, anLbl);
                var anX = fxBtnX - anW - 8;
                if (anX > _searchBox.Right + 10)
                {
                    var anR = new R(anX, 9, anW, 34);
                    _topHits.Add(anR);
                    if (UI.Pill(UI.Id("top:analytics"), anX, 9, 34, null, anLbl, out _,
                        AnalyticsPanel.Open ? Th.Brand : Th.A(0.08f), AnalyticsPanel.Open ? Th.OnBrand : Th.Text))
                        wpAn.OpenAnalytics();
                    fxBtnX = anX; // the update pill (below) lays out to the left of whatever is leftmost
                }
            }
            accLeft = fxBtnX;
        }

        if (Updater.HasUpdate || Updater.Downloading)
        {
            var upLabel = Updater.Downloading ? $"{(int)(Updater.Progress * 100)}%" : $"{L.T("Обновить", "Update")} {Updater.AvailableVersion}";
            var upW = UI.PillWidth(Th.Download, upLabel);
            var upX = accLeft - upW - 10;
            if (upX > _searchBox.Right + 10)
            {
                var upR = new R(upX, 9, upW, 34);
                _topHits.Add(upR);
                var tfUp = MusicBounce.Push(upR, 19, amp: 0.95f);
                if (UI.Pill(UI.Id("top:upd"), upX, 9, 34, Th.Download, upLabel, out _, accent: true) && !Updater.Downloading)
                    App.Post(Updater.DownloadAndInstall);
                MusicBounce.Pop(tfUp);
            }
        }

        // side bar
        if (sideW > 0.5f)
        {
            var sideClip = new R(0, TopH, sideW, h - TopH);
            bool sideMb = Gfx.PushMotionBlur(sideClip, sideVelX, 0f);
            Gfx.PushClip(sideClip);
            float sx = sideW - SideW;
            Gfx.FillFrosted(new R(sx, TopH, SideW, h - TopH), Th.Panel, 0, opacity: 0.88f);
            Gfx.Fill(new R(sx + SideW - 1, TopH, 1, h - TopH), Gfx.Fade(Th.Line, 0.7f));
            float availSideH = MathF.Max(200, h - TopH - barH - 12);
            float sideStep = Math.Clamp((availSideH - 26) / 9f, 40f, 52f);
            float itemH = MathF.Min(48f, sideStep - 3f);
            float divGap = sideStep < 46f ? 3f : 6f;
            float y = TopH + 4;
            var tag = _cur?.Tag ?? "";
            SideItem(sx, ref y, Th.Home, L.T("Главная", "Home"), "home", tag, idx: 0, itemH: itemH, step: sideStep);
            SideItem(sx, ref y, Th.Subs, L.T("Подписки", "Subs"), "subs", tag, idx: 1, itemH: itemH, step: sideStep);
            SideItem(sx, ref y, Th.Later, L.T("Позже", "Later"), "wl", tag, idx: 2, itemH: itemH, step: sideStep);
            SideItem(sx, ref y, Th.Like, L.T("Лайки", "Liked"), "liked", tag, idx: 3, itemH: itemH, step: sideStep);
            y += divGap; Gfx.Fill(new R(sx + 18, y, SideW - 36, 1), Th.Line); y += divGap + 1;
            SideItem(sx, ref y, Th.History, L.T("История", "History"), "history", tag, idx: 4, itemH: itemH, step: sideStep);
            SideItem(sx, ref y, Th.Eye, L.T("Видел", "Seen"), "seen", tag, idx: 5, itemH: itemH, step: sideStep);
            SideItem(sx, ref y, Th.Download, L.T("Загрузки", "Saved"), "downloads", tag, Downloader.Instance.Items.Any(i => i.IsActive), idx: 6, itemH: itemH, step: sideStep);
            y += divGap; Gfx.Fill(new R(sx + 18, y, SideW - 36, 1), Th.Line); y += divGap + 1;
            SideItem(sx, ref y, "\uE714", "Shorts", "shorts", tag, idx: 7, itemH: itemH, step: sideStep);
            var sy = MathF.Max(y + 2, h - itemH - 8 - barH);
            SideItem(sx, ref sy, Th.Settings, L.T("Настройки", "Settings"), "settings", tag, idx: 8, itemH: itemH, step: sideStep);
            var markA = UI.Anim(UI.Id("sidemark:a"), _markY >= 0 ? 1 : 0, 18);
            if (_markY >= 0) _markShown = UI.Smooth(UI.Id("sidemark:y"), _markY, 20);
            if (markA > 0.01f)
            {
                var markR = new R(sx + 2, _markShown, 3, 22);
                var tfMark = _markIdx >= 0 ? MusicBounce.Push(markR, (_markIdx * 3 + 1) % 28, amp: 1.0f, rotAmp: 0.35f) : Gfx.DC.Transform;
                Gfx.Fill(markR, Gfx.Fade(Th.Brand, markA), Gfx.Corner(1.5f));
                if (AppSettings.Current.UiNeonGlow) Gfx.NeonGlow(markR, Gfx.Corner(1.5f), Th.Brand, 0.45f * markA);
                MusicBounce.Pop(tfMark);
            }
            _markY = -1;
            _markIdx = -1;
            Gfx.PopClip();
            Gfx.PopMotionBlur(sideMb);
        }
        else { _markY = -1; _markIdx = -1; }

        if (barA > 0.01f)
        {
            var slideDown = BarH * (1 - barA);
            if (bar) NowPlaying(cur!, sideW, w, h + slideDown);
            else Gfx.Fill(new R(sideW, h - barH, w - sideW, barH), Th.Panel);
        }

        // Audio-Only cinema UI dimming veil over app chrome ONLY on WatchPage (and never muddy-darkens Light themes or Settings/Home!)
        bool wantChromeDim = IsAudioOnlyActive && _cur is WatchPage && MusicStageRect.W > 10f && MusicStageRect.H > 10f && !Th.Light;
        float chromeDim = UI.Anim(UI.Id("shell:audiodim"), wantChromeDim ? 1f : 0f, 10);
        float quietUiDim = (wantChromeDim && stagePlaying) ? AudioAnalyzer.QuietDim * 0.24f : 0f;
        if (chromeDim > 0.01f || quietUiDim > 0.01f)
        {
            float baseVeil = chromeDim * 0.22f + quietUiDim;
            uint veil = Gfx.Fade(0xFF020206, Math.Clamp(baseVeil, 0f, 0.62f));
            // Top bar + Tab strip
            Gfx.Fill(new R(0, 0, w, TopH + tabsH), veil);
            // Sidebar
            if (sideW > 0.5f) Gfx.Fill(new R(0, TopH + tabsH, sideW, h - TopH - tabsH), veil);
            // Content area outside the Music Stage (e.g. bright comments/description/recommendations below the stage)
            if (MusicStageRect.W > 10f && MusicStageRect.H > 10f)
            {
                float msT = MathF.Max(TopH + tabsH, MusicStageRect.Y);
                float msB = MathF.Min(h, MusicStageRect.Bottom);
                float msL = MathF.Max(sideW, MusicStageRect.X);
                float msR = MathF.Min(w, MusicStageRect.Right);
                if (msT > TopH + tabsH) Gfx.Fill(new R(sideW, TopH + tabsH, w - sideW, msT - (TopH + tabsH)), veil);
                if (msB < h) Gfx.Fill(new R(sideW, msB, w - sideW, h - msB), veil);
                if (msL > sideW && msB > msT) Gfx.Fill(new R(sideW, msT, msL - sideW, msB - msT), veil);
                if (msR < w && msB > msT) Gfx.Fill(new R(msR, msT, w - msR, msB - msT), veil);
            }
            else
            {
                Gfx.Fill(new R(sideW, TopH + tabsH, w - sideW, h - TopH - tabsH), veil);
            }
        }

        DrawToast(w, h - barH);
        DrawDropOverlay(w, h);
        var eff = AppSettings.Current.SeasonalEffect;
        if (eff == "halloween") DrawHalloweenFestive(w, h);
        else if (eff == "newyear") DrawNewYearFestive(w, h);
        else if (eff == "kawaii") DrawKawaiiAmbient(w, h);
        else if (eff == "neon") DrawNeonAmbient(w, h);
        UI.DrawAutoScrollIndicator();
        UI.Modal = null;
        // Pass 3: only when a frosted-glass modal/overlay is actually open (never on tab hover or opaque popup menu!)
        if (ThemeCodeEditor.Open || AudioStudioPanel.Open || AnalyticsPanel.Open || LoginModal.Open || WhatsNewModal.Open || AccountMenu.Open || ShazamPanel.Open || ClipPanel.Open || DropTarget.IsDragging)
            Gfx.CaptureGlassLayer();
        DrawTabPreview();
        ThemeCodeEditor.Draw();
        AudioStudioPanel.Draw();
        AnalyticsPanel.Draw();
        ShazamPanel.Draw();
        ClipPanel.Draw();
        LoginModal.Draw();
        WhatsNewModal.Draw();
        AccountMenu.Draw();
        Menus.Draw();
    }

    private static readonly (float X, float Y, float R, float Spd, float Phase, float Alpha, byte Kind)[] _snow = InitSnow();
    private static readonly uint[] _garlandCols = [0xFFFFD166, 0xFFFF4D6D, 0xFF2EC4B6, 0xFF56CFE1, 0xFFFF9F1C, 0xFF80ED99, 0xFFC77DFF];
    private static readonly uint[] _halloCols = [0xFFFF6D00, 0xFF9D4EDD, 0xFFFFB703, 0xFF70E000, 0xFFFF006E];
    private static readonly uint[] _kawaiiCols = [0xFFFF7EB6, 0xFFFFB3D9, 0xFFC7A4FF, 0xFF93E5FF, 0xFFFFD6E8, 0xFFFFA8C8];

    /// <summary>Dreamy ultra-cheap kawaii pastel ambient: soft fairy-sparkle ribbon + drifting sakura petals &amp; twinkling anime stars.</summary>
    private static void DrawKawaiiAmbient(float w, float h)
    {
        float t = (UI.Now - UI.StartTick) / 1000f;
        DrawFullWidthGarland(w, t, _kawaiiCols, 1.8f);
        for (int i = 0; i < 34; i++)
        {
            var f = _snow[i];
            float y = (f.Y * h + t * (f.Spd * 0.72f)) % (h + 28) - 14;
            float x = (f.X * w + MathF.Sin(t * 0.85f + f.Phase) * 34f + t * 9f + w * 4f) % w;
            uint col = _kawaiiCols[i % _kawaiiCols.Length];
            float a = f.Alpha * (Th.Light ? 0.88f : 0.75f);
            if (f.Kind == 2)
            {
                // Twinkling 4-point pastel anime star
                float pulse = 0.65f + 0.35f * MathF.Sin(t * 3.1f + f.Phase);
                float r = f.R * 1.45f;
                Gfx.Circle(x, y, r * 1.8f, Gfx.Fade(col, 0.14f * a * pulse));
                Gfx.Fill(new R(x - r, y - 0.7f, r * 2f, 1.4f), Gfx.Fade(col, a * pulse), 0.7f);
                Gfx.Fill(new R(x - 0.7f, y - r, 1.4f, r * 2f), Gfx.Fade(col, a * pulse), 0.7f);
                Gfx.Circle(x, y, r * 0.38f, Gfx.Fade(0xFFFFFFFF, a * pulse));
            }
            else
            {
                // Soft sakura petal oval
                float pr = 2.6f + f.R * 0.9f;
                Gfx.Circle(x, y, pr * 1.5f, Gfx.Fade(col, 0.14f * a));
                Gfx.Fill(new R(x - pr, y - pr * 0.58f, pr * 2f, pr * 1.16f), Gfx.Fade(col, a * 0.86f), pr * 0.58f);
            }
        }
        UI.Animate();
    }

    /// <summary>Ultra-cheap cyberpunk neon ambient: full-width dual-accent top laser strip + rising neon bokeh sparks.</summary>
    private static void DrawNeonAmbient(float w, float h)
    {
        float t = (UI.Now - UI.StartTick) / 1000f;
        uint c1 = Th.Brand, c2 = Th.Brand2 != 0 ? Th.Brand2 : Th.Brand;
        // Thin dual-tone pulsing neon plasma rail along the top edge (16 cheap segments)
        int segs = 16;
        float segW = w / segs;
        for (int s = 0; s < segs; s++)
        {
            float mix = 0.5f + 0.5f * MathF.Sin(t * 1.6f + s * 0.45f);
            uint col = Gfx.Mix(c1, c2, mix);
            Gfx.Fill(new R(s * segW, 0, segW + 1, 2.2f), Gfx.Fade(col, 0.88f));
            Gfx.Fill(new R(s * segW, 2, segW + 1, 5f), Gfx.Fade(col, 0.16f));
        }
        // Slow rising neon sparks
        for (int i = 0; i < 32; i++)
        {
            var f = _snow[i];
            float y = h - ((f.Y * h + t * (f.Spd * 0.85f)) % (h + 24)) + 12;
            float x = (f.X * w + MathF.Sin(t * 0.9f + f.Phase) * 20f + w) % w;
            uint col = (i & 1) == 0 ? c1 : c2;
            float pulse = 0.55f + 0.45f * MathF.Sin(t * 3.4f + f.Phase);
            float a = f.Alpha * pulse;
            Gfx.Circle(x, y, f.R * 2.4f, Gfx.Fade(col, 0.14f * a));
            Gfx.Circle(x, y, f.R * 0.95f, Gfx.Fade(col, 0.90f * a));
        }
        UI.Animate();
    }

    private static (float, float, float, float, float, float, byte)[] InitSnow()
    {
        var rng = new Random(2026);
        var arr = new (float, float, float, float, float, float, byte)[256];
        for (int i = 0; i < arr.Length; i++)
        {
            byte kind = (byte)(i < 12 ? 2 : i < 24 ? 1 : 0); // 2 = crisp star/pumpkin, 1 = mid/bat, 0 = soft dot/ember
            float r = kind == 2 ? 2.4f + (float)rng.NextDouble() * 2.2f : 1.1f + (float)rng.NextDouble() * 1.9f;
            float spd = kind == 2 ? 22f + (float)rng.NextDouble() * 20f : 13f + (float)rng.NextDouble() * 24f;
            arr[i] = ((float)rng.NextDouble(), (float)rng.NextDouble(), r, spd,
                (float)(rng.NextDouble() * Math.PI * 2), 0.22f + (float)rng.NextDouble() * 0.42f, kind);
        }
        return arr;
    }

    /// <summary>Full-width draped festive fairy-light garland spanning edge-to-edge across the entire top bar.</summary>
    private static void DrawFullWidthGarland(float w, float t, uint[] palette, float twinkleSpeed)
    {
        const float span = 112f;
        const float step = 28f;
        float maxW = MathF.Max(120f, w);
        float prevX = 0f, prevY = 1.0f;
        for (float x = 8f; x <= maxW; x += 8f)
        {
            float u = (x % span) / span;
            float sag = MathF.Sin(u * MathF.PI) * 3.1f;
            float ny = 1.0f + sag;
            Gfx.Line(prevX, prevY, x, ny, Gfx.Fade(Th.Ink, 0.22f), 1.05f);
            prevX = x; prevY = ny;
        }
        if (prevX < maxW)
        {
            float uEnd = (maxW % span) / span;
            Gfx.Line(prevX, prevY, maxW, 1.0f + MathF.Sin(uEnd * MathF.PI) * 3.1f, Gfx.Fade(Th.Ink, 0.22f), 1.05f);
        }

        int idx = 0;
        for (float gx = 14f; gx < maxW - 6f; gx += step, idx++)
        {
            float u = (gx % span) / span;
            float sag = MathF.Sin(u * MathF.PI) * 3.1f;
            float cy = 2.8f + sag;
            float wave = 0.5f + 0.5f * MathF.Sin(t * twinkleSpeed + idx * 1.15f);
            float tw = 0.44f + 0.56f * wave;
            var col = palette[idx % palette.Length];

            // Tiny socket cap hanging from the cord
            Gfx.Fill(new R(gx - 1.1f, cy - 2.4f, 2.2f, 1.8f), Gfx.Fade(0xFF1A1E28, 0.72f), 0.7f);
            // Soft outer glow halo (sized cleanly so bulbs stay tucked above the search bar border at Y=10)
            Gfx.Circle(gx, cy + 0.4f, 6.2f, Gfx.Fade(col, 0.11f * tw));
            Gfx.Circle(gx, cy + 0.4f, 3.8f, Gfx.Fade(col, 0.24f * tw));
            // Crisp jewel bulb body + specular core
            Gfx.Circle(gx, cy + 0.5f, 2.1f, Gfx.Fade(col, 0.94f * tw));
            Gfx.Circle(gx - 0.45f, cy, 0.85f, Gfx.Fade(0xFFFFFFFF, 0.82f * tw));
        }
    }

    /// <summary>Full-width draped garland + multi-depth snowflakes &amp; sparkling ice crystals (strictly monotonic left-to-right tempo-reactive wind).</summary>
    private static float _snowTravel, _snowDriftX, _snowStorm, _snowTempo;
    private static void DrawNewYearFestive(float w, float h)
    {
        float t = (UI.Now - UI.StartTick) / 1000f;
        DrawFullWidthGarland(w, t, _garlandCols, 2.3f);

        bool audioPlaying = (P.HasMedia && !P.Paused && !P.Muted) || BgPlayers.ActiveCount > 0;
        if (audioPlaying && !App.Test) AudioAnalyzer.RequestFrame(force: true);

        float dt = (float)Math.Clamp(UI.Dt, 0, 0.05);
        float tempoTarget = audioPlaying
            ? Math.Clamp(AudioAnalyzer.LiveTempo * 0.78f + AudioAnalyzer.BuildupLevel * 0.35f + AudioAnalyzer.DropImpact * 0.55f, 0f, 1.25f)
            : 0f;
        _snowTempo += (tempoTarget - _snowTempo) * (1f - MathF.Exp(-dt * (tempoTarget > _snowTempo ? 4.2f : 1.8f)));

        float target = audioPlaying
            ? Math.Clamp(AudioAnalyzer.BoomEnergy * 0.85f + AudioAnalyzer.DropImpact * 0.80f + AudioAnalyzer.BuildupLevel * 0.45f + MusicStageEffects.Intensity * 0.50f, 0f, 1f)
            : 0f;
        _snowStorm += (target - _snowStorm) * (1f - MathF.Exp(-dt * (target > _snowStorm ? 5.5f : 1.6f)));

        // Strictly monotonic forward integrals -> snow ALWAYS flows smoothly left-to-right and downward, NEVER jumps or reverses!
        _snowTravel += dt * (0.72f + _snowTempo * 2.40f + _snowStorm * 1.85f);
        _snowDriftX += dt * (18f + _snowTempo * 105f + _snowStorm * 95f);

        for (int i = 0; i < _snow.Length; i++)
        {
            var f = _snow[i];
            float visibility = i < 96 ? 1f : Math.Clamp((_snowStorm + _snowTempo * 0.45f) * 140f - (i - 96), 0f, 1f);
            if (visibility <= 0) continue;
            float alpha = f.Alpha * visibility;
            float depth = f.Kind == 2 ? 1.18f : (f.Kind == 1 ? 0.96f : 0.78f);
            float y = (f.Y * h + _snowTravel * f.Spd) % (h + 26) - 13;
            float x = (f.X * w + _snowDriftX * depth) % (w + 26) - 13;

            if (f.Kind == 2)
            {
                // Sparkling crystal snowflake (soft halo + crisp cross/star core)
                float pulse = 0.72f + 0.28f * MathF.Sin(t * 2.8f + f.Phase);
                float a = alpha * pulse;
                float r = f.R;
                Gfx.Circle(x, y, r * 2.2f, Gfx.Fade(0xFFBDE0FE, 0.14f * a));
                Gfx.Fill(new R(x - r * 1.15f, y - 0.65f, r * 2.3f, 1.3f), Gfx.Fade(0xFFFFFFFF, a * 0.92f), 0.6f);
                Gfx.Fill(new R(x - 0.65f, y - r * 1.15f, 1.3f, r * 2.3f), Gfx.Fade(0xFFFFFFFF, a * 0.92f), 0.6f);
                Gfx.Circle(x, y, r * 0.55f, Gfx.Fade(0xFFFFFFFF, a));
            }
            else
            {
                Gfx.Circle(x, y, f.R * 1.6f, Gfx.Fade(0xFFCAF0F8, alpha * 0.15f));
                Gfx.Circle(x, y, f.R, Gfx.Fade(0xFFF0F8FF, alpha * 0.85f));
            }
        }
        UI.Animate();
    }

    /// <summary>Full-width spooky garland + glowing jack-o'-lantern pumpkins + fluttering mini bats + embers.</summary>
    private static void DrawHalloweenFestive(float w, float h)
    {
        float t = (UI.Now - UI.StartTick) / 1000f;
        DrawFullWidthGarland(w, t, _halloCols, 3.0f);

        for (int i = 0; i < 48; i++)
        {
            var f = _snow[i];
            float y = (f.Y * h + t * (f.Spd * 0.82f)) % (h + 36) - 18;
            float x = (f.X * w + MathF.Sin(t * 0.72f + f.Phase) * 26f + w) % w;

            if (f.Kind == 2)
            {
                // Carved glowing jack-o'-lantern pumpkin
                float pr = 5.0f + (f.R - 2.4f) * 1.8f;
                float flick = 0.78f + 0.22f * MathF.Sin(t * 5.2f + f.Phase);
                float a = MathF.Min(0.85f, f.Alpha * 1.35f);
                // Warm candle aura
                Gfx.Circle(x, y, pr * 2.1f, Gfx.Fade(0xFFFF6D00, 0.11f * a * flick));
                // Ribbed pumpkin body (3 overlapping ovals/circles)
                Gfx.Circle(x - pr * 0.32f, y, pr * 0.85f, Gfx.Fade(0xFFE85D04, a));
                Gfx.Circle(x + pr * 0.32f, y, pr * 0.85f, Gfx.Fade(0xFFDC2F02, a));
                Gfx.Circle(x, y, pr * 0.88f, Gfx.Fade(0xFFFF7B00, a));
                // Stem
                Gfx.Fill(new R(x - 1.2f, y - pr * 1.22f, 2.4f, pr * 0.48f), Gfx.Fade(0xFF4CAF50, a), 1f);
                // Glowing amber carved eyes + grin
                uint glow = Gfx.Fade(0xFFFFEA00, a * flick);
                Gfx.Circle(x - pr * 0.30f, y - pr * 0.16f, MathF.Max(1.1f, pr * 0.18f), glow);
                Gfx.Circle(x + pr * 0.30f, y - pr * 0.16f, MathF.Max(1.1f, pr * 0.18f), glow);
                Gfx.Fill(new R(x - pr * 0.36f, y + pr * 0.18f, pr * 0.72f, MathF.Max(1.3f, pr * 0.18f)), glow, 1f);
            }
            else if (f.Kind == 1)
            {
                // Fluttering purple-shadow mini bat
                float flap = MathF.Sin(t * 9.5f + f.Phase) * 2.4f;
                float a = f.Alpha * 0.85f;
                uint batCol = Gfx.Fade(0xFF9D4EDD, a);
                Gfx.Circle(x, y, 2.2f, batCol);
                Gfx.Fill(new R(x - 7.5f, y - 1.2f + flap * 0.5f, 6.2f, 2.2f), batCol, 1f);
                Gfx.Fill(new R(x + 1.3f, y - 1.2f + flap * 0.5f, 6.2f, 2.2f), batCol, 1f);
            }
            else
            {
                // Glowing autumn / violet embers
                uint col = (i & 1) == 0 ? 0xFFFF9F1C : 0xFFC77DFF;
                Gfx.Circle(x, y, f.R * 1.5f, Gfx.Fade(col, f.Alpha * 0.16f));
                Gfx.Circle(x, y, f.R * 0.85f, Gfx.Fade(col, f.Alpha * 0.85f));
            }
        }
        UI.Animate();
    }

    private static void SideItem(float sx, ref float y, string glyph, string label, string tag, string current, bool dot = false, int idx = 0, float itemH = 48f, float step = 52f)
    {
        var r = new R(sx + 10, y, SideW - 18, itemH);
        var sel = tag == current;
        var id = UI.Id(tag, 77);
        var selA = UI.Anim(id ^ 0x77, sel ? 1 : 0, 18);
        var tf = MusicBounce.Push(r, (idx * 3 + 1) % 28, amp: 0.72f, rotAmp: 0.7f);
        float cr = Gfx.Corner(10);
        if (selA > 0.01f) Gfx.Fill(r, Th.A(0.095f * selA), cr);
        if (!sel) UI.Glow(id, r, cr, UI.Hover(r));
        if (sel) { _markY = y + (itemH - 22f) * 0.5f; _markIdx = idx; }
        float iconY = y + (itemH < 44f ? 3f : 5f);
        float lblY = y + (itemH < 44f ? 23f : 29f);
        Gfx.Icon(glyph, new R(r.X, iconY, r.W, 20), itemH < 44f ? 16 : 18, sel ? Th.Text : Th.Icon);
        var run = Gfx.Text(label, itemH < 44f ? 9.5f : 10f, sel ? 600 : 400, r.W - 8);
        Gfx.Draw(run, Gfx.Snap(r.X + (r.W - run.W) / 2), lblY, sel ? Th.Text : Th.Sub);
        if (dot) Gfx.Circle(r.X + r.W / 2 + 12, y + 9, 3.5f, Th.Brand);
        MusicBounce.Pop(tf);
        if (UI.MiddleClick(r)) App.Post(() => OpenInNewTab("root", tag, ""));
        else if (UI.Click(id, r)) App.Post(() => OpenRoot(tag));
        y += step;
    }

    private static void NowPlaying(VideoItem cur, float sideW, float w, float h)
    {
        // Commit final seek accurately when user releases the mini-player seek scrubber
        if (!UI.Down)
        {
            if (_npDragSeek) { _npDragSeek = false; if (P.Duration > 0) P.SeekAbsolute(_npDragSeekTarget); }
            _npDragVol = false;
        }

        var r = new R(sideW, h - BarH, w - sideW, BarH);
        Gfx.FillFrosted(r, Th.Panel, 0, opacity: 0.86f);
        Gfx.Fill(new R(r.X, r.Y, r.W, 1), Th.A(0.14f));

        // Wheel over the mini-player bar smoothly adjusts playback volume
        if (UI.Wheel != 0 && UI.Hover(r))
        {
            AdjustMainVolume(UI.Wheel > 0 ? 5 : -5);
            UI.Wheel = 0;
        }

        var thumb = new R(r.X + 14, r.Y + 9, 78, 44);
        var tfTh = MusicBounce.Push(thumb, 1, amp: 1.25f, textSafe: false);
        Cards.Thumb(thumb, cur, false, 7, badge: false, behind: Th.Panel);
        MusicBounce.Pop(tfTh);
        if (UI.Click(UI.Id("np:thumb"), thumb)) App.Post(OpenCurrentVideo);

        // Right controls: optional inline volume slider + EQ button + transport buttons
        bool showVol = r.W > 740;
        float volW = showVol ? 132 : 0;
        float bx = r.Right - 14 - 6 * 40;
        float volX = bx - volW - (showVol ? 10 : 0);
        float tx = thumb.Right + 12, tw = (showVol ? volX : bx) - tx - 14;

        bool showWaves = !P.Paused && !P.Muted && AppSettings.Current.VisualizerStyle != "off" && tw > 140;
        float waveW = showWaves ? 30 : 0;
        if (showWaves)
            AudioAnalyzer.DrawMiniWaves(new R(tx, r.Y + 11, 24, 15));

        var titleText = string.IsNullOrEmpty(cur.Title) ? L.T("Видео", "Video") : cur.Title;
        var titleRun = Gfx.Text(titleText, 14, 600, MathF.Max(40, tw - waveW));
        var titleR = new R(tx + waveW, r.Y + 8, MathF.Min(titleRun.W, MathF.Max(40, tw - waveW)), titleRun.H + 2);
        Gfx.Draw(titleRun, titleR.X, titleR.Y, UI.Hover(titleR) ? Th.Brand : Th.Text);
        if (UI.Click(UI.Id("np:title"), titleR)) App.Post(OpenCurrentVideo);

        var d = P.Duration;
        var shownPos = _npDragSeek ? _npDragSeekTarget : P.TimePos;
        var time = $"{Fmt.Time(shownPos)} / {Fmt.Time(d)}";
        var timeRun = Gfx.Text(time, 12);
        var chMaxW = MathF.Max(30, MathF.Min(210, tw - timeRun.W - 16));
        var ch = Gfx.Draw(cur.Channel, tx, r.Y + 31, 12, Th.Sub, 400, chMaxW);
        var px = tx + ch.W + 12;
        var pw = tx + tw - timeRun.W - 12 - px;
        if (pw > 40)
        {
            var hit = new R(px - 4, r.Y + 26, pw + 8, 24);
            var hot = d > 0 && (UI.Hover(hit) || _npDragSeek);
            if (d > 0)
            {
                if (UI.Pressed && UI.Hover(hit))
                {
                    _npDragSeek = true;
                    _npDragSeekTarget = d * Math.Clamp((UI.MX - px) / pw, 0, 1);
                    _npLastSeekAt = UI.Now;
                    P.SeekScrub(_npDragSeekTarget);
                }
                else if (_npDragSeek)
                {
                    _npDragSeekTarget = d * Math.Clamp((UI.MX - px) / pw, 0, 1);
                    if (UI.Now - _npLastSeekAt >= 55) { _npLastSeekAt = UI.Now; P.SeekScrub(_npDragSeekTarget); }
                }
                if (hot) UI.Hand();
            }
            float trackH = hot ? 6f : 4f;
            var pr = new R(px, r.Y + 39 - trackH / 2, pw, trackH);
            double frac = d > 0 ? Math.Clamp(shownPos / d, 0, 1) : 0;
            UI.Progress(pr, frac, Th.A(0.22f), Th.Brand);
            if (hot)
            {
                float kx = px + (float)(pw * frac);
                Gfx.Circle(kx, r.Y + 39, 6.5f, Th.Brand);
                Gfx.Circle(kx, r.Y + 39, 2.5f, 0xFFFFFFFF);
                // Floating hover/drag timestamp tooltip cleanly above the mini-player bar
                double hoverT = _npDragSeek ? _npDragSeekTarget : d * Math.Clamp((UI.MX - px) / pw, 0, 1);
                var tipRun = Gfx.Text(Fmt.Time(hoverT), 11.5f, 600);
                float tipW = tipRun.W + 14, tipH = tipRun.H + 6;
                float tipX = Math.Clamp((_npDragSeek ? kx : UI.MX) - tipW / 2, px, px + pw - tipW);
                var tipR = new R(Gfx.Snap(tipX), r.Y - tipH - 6, tipW, tipH);
                Gfx.Fill(tipR, Th.Menu, 5);
                Gfx.Stroke(tipR, Th.Line, 5);
                Gfx.Draw(tipRun, tipR.X + 7, tipR.Y + 3, Th.Text);
            }
        }
        Gfx.Draw(timeRun, tx + tw - timeRun.W, r.Y + 31, Th.Sub);

        float by = r.Y + 13;
        if (showVol)
        {
            bool muted = P.Muted;
            int vol = muted ? 0 : Math.Clamp((int)Math.Round(P.Volume), 0, MpvPlayer.MaxVolume);
            var muteR = new R(volX, by, 30, 36);
            if (UI.IconButton(UI.Id("np:mute"), muteR, muted || vol == 0 ? Th.Mute : Th.Volume, 14, muted ? Th.Warn : Th.Text))
                P.Command("cycle", "mute");
            var vPct = Gfx.Text($"{vol}%", 11, 600);
            Gfx.Draw(vPct, volX + volW - vPct.W, by + (36 - vPct.H) / 2, Th.Sub);
            float vtx = muteR.Right + 4, vtw = MathF.Max(28, volX + volW - vPct.W - 6 - vtx);
            var vHit = new R(vtx - 4, by + 4, vtw + 8, 28);
            var vHot = UI.Hover(vHit) || _npDragVol;
            if (UI.Pressed && UI.Hover(vHit)) _npDragVol = true;
            if (_npDragVol && UI.Now - _npLastVolAt >= 40)
            {
                _npLastVolAt = UI.Now;
                int nv = (int)MathF.Round(Math.Clamp((UI.MX - vtx) / vtw, 0, 1) * MpvPlayer.MaxVolume);
                AppSettings.Current.Volume = nv;
                var ownerTab = _mainTabKey != null ? _tabs.FirstOrDefault(t => t.Key == _mainTabKey) : null;
                if (ownerTab != null) ownerTab.CustomVolume = -1;
                _volSaveDueAt = UI.Now + 450;
                _suppressVolSfxUntil = UI.Now + 260;
                P.SetVolumeSmooth(nv, 0);
                PlayVolumeSfx(nv);
            }
            if (vHot) UI.Hand();
            UI.Progress(new R(vtx, by + 16, vtw, vHot ? 5 : 4), Math.Clamp(vol / (double)MpvPlayer.MaxVolume, 0, 1), Th.A(0.22f), muted ? Th.Dim : Th.Brand);
            Gfx.Circle(vtx + vtw * Math.Clamp(vol / (float)MpvPlayer.MaxVolume, 0, 1), by + 18, vHot ? 5.5f : 4f, muted ? Th.Sub : Th.Text);
        }

        var rEq = new R(bx, by, 36, 36); var tf1 = MusicBounce.Push(rEq, 4, amp: 0.95f);
        if (UI.IconButton(UI.Id("np:eq"), rEq, Th.Headphones, 15, AppSettings.Current.AudioFxEnabled ? Th.Brand : Th.Text)) AudioStudioPanel.Toggle();
        MusicBounce.Pop(tf1);
        var rRew = new R(bx + 40, by, 36, 36); var tf2 = MusicBounce.Push(rRew, 9, amp: 0.95f);
        if (UI.IconButton(UI.Id("np:b"), rRew, Th.Rewind)) { T.OnManualSeek(Math.Max(0, P.TimePos - 10)); P.SeekRelativeExact(-10); }
        MusicBounce.Pop(tf2);
        var rPlay = new R(bx + 80, by, 36, 36); var tf3 = MusicBounce.Push(rPlay, 2, amp: 1.15f);
        if (UI.IconButton(UI.Id("np:p"), rPlay, P.Paused ? Th.Play : Th.Pause)) P.TogglePause();
        MusicBounce.Pop(tf3);
        var rFwd = new R(bx + 120, by, 36, 36); var tf4 = MusicBounce.Push(rFwd, 14, amp: 0.95f);
        if (UI.IconButton(UI.Id("np:f"), rFwd, Th.Forward)) { T.OnManualSeek(P.TimePos + 10); P.SeekRelativeExact(10); }
        MusicBounce.Pop(tf4);
        var rExp = new R(bx + 160, by, 36, 36); var tf5 = MusicBounce.Push(rExp, 19, amp: 0.95f);
        if (UI.IconButton(UI.Id("np:o"), rExp, Th.Expand)) App.Post(OpenCurrentVideo);
        MusicBounce.Pop(tf5);
        var rCls = new R(bx + 200, by, 36, 36); var tf6 = MusicBounce.Push(rCls, 24, amp: 0.95f);
        if (UI.IconButton(UI.Id("np:x"), rCls, Th.Close)) App.Post(() => { if (Pip.Active) Pip.Exit(); T.Stop(); _mainTabKey = null; VideoReady = false; });
        MusicBounce.Pop(tf6);
    }

    private static void DrawToast(float w, float bottom)
    {
        var left = _toastUntil - UI.Now;
        if (left <= 0 || _toast.Length == 0) return;
        var run = Gfx.Text(_toast, 13.5f, 400, MathF.Min(680, w - 200), 3);
        var rise = Math.Clamp((UI.Now - _toastAt) / 170f, 0, 1);
        var a = Math.Clamp(left / 250f, 0, 1) * rise;
        if (rise < 1) UI.Animate();
        var r = new R(Gfx.Snap((w - run.W) / 2 - 18), bottom - run.H - 44 + (1 - rise) * (1 - rise) * 16, run.W + 36, run.H + 20);
        _toastRect = r;
        Gfx.Fill(r, Gfx.Fade(Th.Menu, 0.96f * a), 12);
        Gfx.Stroke(r, Gfx.Fade(Th.Line, a), 12);
        Gfx.Fill(new R(r.X, r.Y + 8, 3, r.H - 16), Gfx.Fade(_toastColor, a), 1.5f);
        Gfx.Draw(run, r.X + 18, r.Y + 10, Gfx.Fade(Th.Text, a));
        if (_toastAction != null && UI.Click(UI.Id("toast:action"), r))
        {
            var action = _toastAction;
            _toastAction = null;
            _toastUntil = 0;
            App.Post(action);
        }
        if (left < 260) UI.Animate();
    }

    public static void Toast(string text, uint? color = null, int ms = 4000, Action? action = null)
    {
        _toast = text; _toastColor = color ?? Th.Sub; _toastAction = action; _toastAt = Environment.TickCount64; _toastUntil = _toastAt + ms;
        App.After(ms - 250, App.Invalidate);
        App.After(ms + 20, App.Invalidate);
        App.Invalidate();
    }

    private static int _rgnHash;

    public static void VideoHostReturned()
    {
        _hostVisible = false;
        _hostPx = default;
        _rgnHash = 0;
        W.SetWindowRgn(App.VideoHwnd, 0, false);
    }

    /// <summary>Switches straight to the existing video tab that owns the video, or re-opens it if the tab navigated away.</summary>
    public static void FocusVideoTab(string? tabKey, string? videoId)
    {
        if (tabKey != null)
        {
            int idx = _tabs.FindIndex(t => t.Key == tabKey && t.Kind == "video" && (videoId == null || t.Arg == videoId));
            if (idx >= 0 && idx != _tab) { GoTab(idx); return; }
        }
        if (videoId != null)
        {
            int idx = _tabs.FindIndex(t => t.Kind == "video" && t.Arg == videoId);
            if (idx >= 0 && idx != _tab) { GoTab(idx); return; }
        }
        OpenCurrentVideo();
    }

    /// <summary>A downloaded piece or a file from another site: its "id" is a path, YouTube has no page for it.</summary>
    private static bool NoPageFor(VideoItem v)
    {
        if (v.VideoId.Length == 11 && v.VideoId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        Toast(L.T("Это отдельный файл, страницы видео у него нет", "This is a separate file, it has no video page"), Th.Sub, 2400);
        return true;
    }

    public static void OpenCurrentVideo()
    {
        if (T.Current is not { } cur || string.IsNullOrEmpty(cur.VideoId)) return;
        if (_cur is WatchPage wp && wp.Video.VideoId == cur.VideoId) return;
        if (NoPageFor(cur)) return;
        // Only switch to another tab if that tab STILL holds this video (never stall when current tab navigated to Settings/Home!)
        int ownerIdx = _mainTabKey != null ? _tabs.FindIndex(t => t.Key == _mainTabKey && t.Kind == "video" && t.Arg == cur.VideoId) : -1;
        if (ownerIdx < 0) ownerIdx = _tabs.FindIndex(t => t.Kind == "video" && t.Arg == cur.VideoId);
        if (ownerIdx >= 0 && ownerIdx != _tab) { GoTab(ownerIdx); return; }
        OpenVideo(cur, T.CurrentSource ?? "home");
    }

    public static void AfterFrame()
    {
        if (!Pip.Active)
        {
            var vis = _videoRect.Intersect(_videoClip);
            bool allowRestore = _pendingVideoRestore && _videoWanted && _videoFor != null && T.Current?.VideoId == _videoFor && vis.W > 1 && vis.H > 1;
            var show = (_videoWanted && _videoFor != null && VideoShown(_videoFor) && vis.W > 1 && vis.H > 1) || allowRestore;
            if (show)
            {
                var s = Gfx.Scale;
                // Lock physical (vw, vh) strictly to _videoRect.W/H so scrolling or beat-shifting _videoRect NEVER causes +/-1px DXGI ResizeBuffers storms!
                int vw = Math.Max(1, (int)MathF.Round(_videoRect.W * s));
                int vh = Math.Max(1, (int)MathF.Round(_videoRect.H * s));
                int pxL = (int)MathF.Round(_videoRect.X * s);
                int pxT = (int)MathF.Round(_videoRect.Y * s);
                var px = new W.RECT { L = pxL, T = pxT, R = pxL + vw, B = pxT + vh };

                bool winVisible = W.IsWindowVisible(App.VideoHwnd);
                bool sizeChanged = !_hostVisible || !winVisible || vw != (_hostPx.R - _hostPx.L) || vh != (_hostPx.B - _hostPx.T);
                bool moved = sizeChanged || px.L != _hostPx.L || px.T != _hostPx.T;
                if (moved)
                {
                    bool wasVis = _hostVisible && winVisible;
                    _hostPx = px; _hostRect = vis; _hostVisible = true;
                    uint swpFlags = W.SWP_NOZORDER | W.SWP_NOACTIVATE | W.SWP_NOCOPYBITS
                        | (!sizeChanged && wasVis ? W.SWP_NOSIZE : 0)
                        | (!wasVis ? W.SWP_SHOWWINDOW : 0);
                    W.SetWindowPos(App.VideoHwnd, 0, px.L, px.T, vw, vh, swpFlags);
                }
                else _hostRect = vis;

                if (_pendingVideoRestore)
                {
                    _pendingVideoRestore = false;
                    P.SetVideoEnabled(true);
                }

                int cl = Math.Clamp((int)MathF.Round((vis.X - _videoRect.X) * s), 0, vw);
                int ct = Math.Clamp((int)MathF.Round((vis.Y - _videoRect.Y) * s), 0, vh);
                int cr = Math.Clamp((int)MathF.Round((vis.Right - _videoRect.X) * s), 0, vw);
                int cb = Math.Clamp((int)MathF.Round((vis.Bottom - _videoRect.Y) * s), 0, vh);
                bool clipped = cl > 0 || ct > 0 || cr < vw || cb < vh;

                _holes.Clear();
                _holeRad.Clear();
                void Hole(R hr, float rad)
                {
                    if (hr.W > 0 && hr.Intersect(_videoRect) is { W: > 0, H: > 0 }) { _holes.Add(hr); _holeRad.Add(rad); }
                }
                Hole(_tabPreviewRect, 0);
                Hole(_toastRect, 0);
                if (SharePanel.Open) Hole(SharePanel.Rect, 16);
                if (ThemeCodeEditor.Open) Hole(ThemeCodeEditor.Rect, 0);
                if (AudioStudioPanel.Open) Hole(AudioStudioPanel.PanelRect, Gfx.Corner(16));
                if (AnalyticsPanel.Open) Hole(AnalyticsPanel.PanelRect, Gfx.Corner(18));
                if (ShazamPanel.Open) Hole(ShazamPanel.Rect, Gfx.Corner(16));
                if (ClipPanel.Open) Hole(ClipPanel.Rect, Gfx.Corner(16));
                if (LoginModal.Open) Hole(LoginModal.Rect, 16);
                if (WhatsNewModal.Open) Hole(WhatsNewModal.Rect, 16);
                if (AccountMenu.Open) Hole(AccountMenu.Rect, 14);
                if (Menus.Open)
                    foreach (var mr in Menus.ActiveRects) Hole(mr, Menus.Radius);

                int radPx = _videoRadius > 0.5f ? Math.Max(1, (int)MathF.Round(_videoRadius * s)) : 0;
                int hash = HashCode.Combine(cl, ct, cr, cb, vw, vh, radPx, _holes.Count);
                foreach (var hr in _holes)
                {
                    int hl = (int)MathF.Floor((hr.X - _videoRect.X) * s);
                    int ht = (int)MathF.Floor((hr.Y - _videoRect.Y) * s);
                    int hrr = (int)MathF.Ceiling((hr.Right - _videoRect.X) * s);
                    int hb = (int)MathF.Ceiling((hr.Bottom - _videoRect.Y) * s);
                    hash = HashCode.Combine(hash, hl, ht, hrr, hb);
                }
                foreach (var hrad in _holeRad) hash = HashCode.Combine(hash, hrad);

                // Never recreate GDI window regions on pure window translation when window-local clip/hole geometry is unchanged!
                if (hash != _rgnHash)
                {
                    _rgnHash = hash;
                    if (!clipped && _holes.Count == 0 && radPx == 0) W.SetWindowRgn(App.VideoHwnd, 0, false);
                    else
                    {
                        nint rgn;
                        if (radPx > 0)
                        {
                            rgn = W.CreateRoundRectRgn(0, 0, vw + 1, vh + 1, radPx * 2, radPx * 2);
                            if (clipped)
                            {
                                var clipRgn = W.CreateRectRgn(cl, ct, cr, cb);
                                W.CombineRgn(rgn, rgn, clipRgn, 1 /*RGN_AND*/);
                                W.DeleteObject(clipRgn);
                            }
                        }
                        else rgn = W.CreateRectRgn(cl, ct, cr, cb);

                        for (int hi = 0; hi < _holes.Count; hi++)
                        {
                            var hr = _holes[hi];
                            int hl = (int)MathF.Floor((hr.X - _videoRect.X) * s), ht = (int)MathF.Floor((hr.Y - _videoRect.Y) * s);
                            int hr2 = (int)MathF.Ceiling((hr.Right - _videoRect.X) * s), hb = (int)MathF.Ceiling((hr.Bottom - _videoRect.Y) * s);
                            // The cut-out follows the overlay's own rounded shape, so the video (not the dark box under it) fills its corners.
                            int hd = (int)MathF.Round(_holeRad[hi] * s * 2f);
                            var cut = hd > 0 ? W.CreateRoundRectRgn(hl, ht, hr2 + 1, hb + 1, hd, hd) : W.CreateRectRgn(hl, ht, hr2, hb);
                            W.CombineRgn(rgn, rgn, cut, 4 /*RGN_DIFF*/);
                            W.DeleteObject(cut);
                        }
                        W.SetWindowRgn(App.VideoHwnd, rgn, false);
                    }
                }
            }
            else
            {
                // Pre-size App.VideoHwnd to the exact target _videoRect while still hidden so mpv's D3D11 gpu-next swapchain
                // initializes at full target resolution instead of 16x9 (prevents first-frame ResizeBuffers stall)!
                if (_videoWanted && vis.W > 1 && vis.H > 1)
                {
                    var s = Gfx.Scale;
                    int vw = Math.Max(1, (int)MathF.Round(_videoRect.W * s));
                    int vh = Math.Max(1, (int)MathF.Round(_videoRect.H * s));
                    int pxL = (int)MathF.Round(_videoRect.X * s);
                    int pxT = (int)MathF.Round(_videoRect.Y * s);
                    if (vw != (_hostPx.R - _hostPx.L) || vh != (_hostPx.B - _hostPx.T) || pxL != _hostPx.L || pxT != _hostPx.T)
                    {
                        _hostPx = new W.RECT { L = pxL, T = pxT, R = pxL + vw, B = pxT + vh };
                        W.SetWindowPos(App.VideoHwnd, 0, pxL, pxT, vw, vh, W.SWP_NOZORDER | W.SWP_NOACTIVATE | W.SWP_NOCOPYBITS | (_hostVisible ? 0u : 0x0080u /*SWP_HIDEWINDOW*/));
                    }
                }
                if (_hostVisible)
                {
                    _hostVisible = false;
                    W.ShowWindow(App.VideoHwnd, W.SW_HIDE);
                }
            }
        }
        PreviewPlayer.AfterFrame(_miniVideoRect, _toastRect);
        Edit.AfterFrame();
        UpdateVideoSuspension();
    }

    // ---------------- hold Space for 2x speed (YouTube-style) ----------------
    private static bool _spaceHeld, _space2x;
    private static long _spaceDownAt;
    private static double _spaceSavedSpeed = 1.0;

    public static bool SpaceDown(bool repeat)
    {
        if (Menus.Open || AccountMenu.Open || SharePanel.Open || ThemeCodeEditor.Open || AudioStudioPanel.Open || LoginModal.Open || WhatsNewModal.Open || AnalyticsPanel.Open || ShazamPanel.Open || ClipPanel.Open) return false;
        if (T.Current == null || !P.HasMedia) return false;
        if (!repeat)
        {
            _spaceHeld = true;
            _space2x = false;
            _spaceDownAt = Environment.TickCount64;
            App.After(240, CheckSpaceHold);
        }
        else if (_spaceHeld && !_space2x && Environment.TickCount64 - _spaceDownAt >= 240)
        {
            ActivateSpace2x();
        }
        return true;
    }

    private static void CheckSpaceHold()
    {
        // The key-up never reaches this window when focus moved to a text box or another control while Space was down.
        // Without this check the hold timer then switched 2x speed on and nothing ever switched it off.
        if (_spaceHeld && !W.KeyDown(W.VK_SPACE)) { CancelSpace2x(); return; }
        if (_spaceHeld && !_space2x && Environment.TickCount64 - _spaceDownAt >= 230)
            ActivateSpace2x();
        if (_spaceHeld) App.After(120, CheckSpaceHold); // keep watching: 2x must end when the key does, wherever the key-up went
    }

    private static void ActivateSpace2x()
    {
        if (_space2x || P.Paused || !P.HasMedia) return;
        _space2x = true;
        var cur = P.Speed;
        _spaceSavedSpeed = cur > 0.1 ? cur : 1.0;
        var boost = _spaceSavedSpeed < 2.0 ? 2.0 : Math.Min(4.0, _spaceSavedSpeed * 2.0);
        P.SetSpeed(boost);
        P.Command("script-message-to", "fluxosc", "flux-2x", boost.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "×");
    }

    public static bool SpaceUp()
    {
        if (!_spaceHeld) return false;
        _spaceHeld = false;
        if (_space2x)
        {
            _space2x = false;
            P.SetSpeed(_spaceSavedSpeed);
            P.Command("script-message-to", "fluxosc", "flux-2x", "off");
        }
        else if (T.Current != null && P.HasMedia)
        {
            P.TogglePause();
        }
        return true;
    }

    public static void CancelSpace2x()
    {
        _spaceHeld = false;
        if (!_space2x) return;
        _space2x = false;
        P.SetSpeed(_spaceSavedSpeed);
        P.Command("script-message-to", "fluxosc", "flux-2x", "off");
    }

    // ---------------- keys ----------------

    /// <summary>Global Ctrl+V outside text boxes: immediately opens the pasted YouTube link/playlist/channel or runs search (no Enter needed).</summary>
    private static bool PasteToSearch()
    {
        var raw = W.GetClipboardText(App.Hwnd, 1024);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var clean = string.Join(' ', raw.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (clean.Length == 0) return false;
        _search.Text = clean;
        Submit(clean);
        App.Invalidate();
        return true;
    }

    public static bool Key(int vk, bool ctrl, bool alt)
    {
        if (Menus.Open && Menus.Key(vk)) return true;
        if (Menus.Open && vk != W.VK_ESCAPE) return true;
        if (vk == W.VK_ESCAPE)
        {
            if (UI.AutoScrollActive) UI.StopAutoScroll();
            else if (WhatsNewModal.Open) WhatsNewModal.Close();
            else if (ClipPanel.Open) ClipPanel.Close();
            else if (ShazamPanel.Open) ShazamPanel.Close();
            else if (LoginModal.Open) LoginModal.Close();
            else if (AnalyticsPanel.Open) AnalyticsPanel.Close();
            else if (AudioStudioPanel.Open) AudioStudioPanel.Close();
            else if (ThemeCodeEditor.Open) ThemeCodeEditor.Close();
            else if (AccountMenu.Open) AccountMenu.Close();
            else if (SharePanel.Open) SharePanel.Close();
            else if (_fullscreen) P.SetFullscreenFlag(false);
            else if (_cur is WatchPage || _cur is ChannelPage || _cur is ShortsPage { Tag: "" } || _cur is FeedPage { Tag: "" }) Back();
            return true;
        }
        if (WhatsNewModal.Open && (vk == W.VK_RETURN || vk == W.VK_SPACE)) { WhatsNewModal.Close(); return true; }
        if (ctrl && !alt && vk == 'E' && !Edit.AnyFocused) { AudioStudioPanel.Toggle(); return true; }
        if (ctrl && !alt && vk == 'S' && !Edit.AnyFocused) { ShazamPanel.Toggle(); return true; }
        // Block navigation/player hotkeys while an overlay panel is open
        if (AccountMenu.Open || SharePanel.Open || ThemeCodeEditor.Open || AudioStudioPanel.Open || LoginModal.Open || WhatsNewModal.Open || AnalyticsPanel.Open || ShazamPanel.Open || ClipPanel.Open) return false;

        // Global Ctrl+V anywhere outside Edit boxes -> immediately paste link or text into search!
        if (ctrl && !alt && vk == 'V' && !Edit.AnyFocused)
            return PasteToSearch();

        if (alt && vk == W.VK_LEFT) { Back(); return true; }
        if (alt && vk == W.VK_RIGHT) { Forward(); return true; }
        if (alt) return false;
        if (ctrl && vk == 'Z') { if (W.KeyDown(0x10)) Forward(); else Back(); return true; }
        if (ctrl && vk == 'Y') { Forward(); return true; }
        if (ctrl && vk == 'F' || vk == 0xBF && !ctrl)
        {
            if (_cur is SettingsPage sp) sp.FocusSearch();
            else _search.Focus();
            return true;
        }
        if (ctrl && vk == 'B') { ToggleSidebar(); return true; }
        if (ctrl && (vk == 0xBB || vk == 0x6B)) { AdjustZoom(0.10f); return true; }
        if (ctrl && (vk == 0xBD || vk == 0x6D)) { AdjustZoom(-0.10f); return true; }
        if (ctrl && (vk == '0' || vk == 0x60)) { SetZoom(1.0f); return true; }
        if (ctrl && (vk == 'C' || vk == 0x2D) && (Sel.CopySelection() || CopyPageLink(W.KeyDown(0x10)))) return true;
        if (ctrl && vk == 'W') { CloseTab(_tab); return true; }
        if (ctrl && vk == 9 && _tabs.Count > 1)
        {
            int dir = W.KeyDown(0x10) ? -1 : 1;
            GoTab((_tab + dir + _tabs.Count) % _tabs.Count);
            return true;
        }
        if (ctrl && W.KeyDown(0x10) && (vk == W.VK_PRIOR || vk == W.VK_NEXT) && _tabs.Count > 1)
        {
            MoveTab(_tab, Math.Clamp(_tab + (vk == W.VK_PRIOR ? -1 : 1), 0, _tabs.Count - 1));
            return true;
        }
        if (ctrl && vk == 'T')
        {
            if (W.KeyDown(0x10)) ReopenClosedTab();
            else { NewTab(); _search.Focus(); }
            return true;
        }
        if (ctrl && vk >= '1' && vk <= '9')
        {
            int idx = vk == '9' ? _tabs.Count - 1 : vk - '1';
            if (idx >= 0 && idx < _tabs.Count) GoTab(idx);
            return true;
        }
        if (vk == W.VK_F5 || ctrl && vk == 'R') { _cur?.Refresh(); return true; }
        if (ctrl) return false;

        if (_cur is ShortsPage shorts)
        {
            if (vk is W.VK_DOWN or W.VK_NEXT or 'S' or 'J') { shorts.Step(1); return true; }
            if (vk is W.VK_UP or W.VK_PRIOR or 'W' or 'K') { shorts.Step(-1); return true; }
            if (vk == 'L') { shorts.ToggleLike(); return true; }
            if (vk == 'C') { shorts.ToggleComments(); return true; }
        }
        var playing = T.Current != null && P.HasMedia;
        var onWatch = _cur is WatchPage or ShortsPage;
        if (playing && onWatch && _cur is WatchPage wpKey)
        {
            if (vk == 'T') { wpKey.ToggleTheater(); return true; }
            if (vk == 'C') { wpKey.TracksMenu(); return true; }
        }
        if (playing && (onWatch || _fullscreen || vk == W.VK_SPACE || vk == 'K' || vk == 'M'))
        {
            // Direct fullscreen toggle (layout-independent VK_F, works in RU & EN without relying on mpv keypress)
            if (vk == 'F')
            {
                P.SetFullscreenFlag(!_fullscreen);
                return true;
            }
            // Exact ±5s arrow-key seek (avoids YouTube 10s keyframe jumps in both fullscreen and windowed modes)
            if (vk is W.VK_LEFT or W.VK_RIGHT)
            {
                double delta = vk == W.VK_LEFT ? -5.0 : 5.0;
                T.OnManualSeek(Math.Max(0, P.TimePos + delta));
                P.SeekRelativeExact(delta);
                P.ShowText(delta < 0 ? L.T("-5 сек", "-5s") : L.T("+5 сек", "+5s"), 700);
                return true;
            }
            // Explicit safe allowlist: NEVER forward 'Q' (Russian 'Й') or unmapped letters to libmpv where 'q' = quit!
            var key = vk switch
            {
                W.VK_SPACE => "SPACE", W.VK_UP => "UP", W.VK_DOWN => "DOWN",
                W.VK_HOME => "HOME", W.VK_BACK => "BS", W.VK_OEM_COMMA => ",", W.VK_OEM_PERIOD => ".", W.VK_OEM_4 => "[", W.VK_OEM_6 => "]",
                'K' => "k", 'M' => "m", 'J' => "j", 'L' => "l", 'S' => "s",
                >= '0' and <= '9' => ((char)vk).ToString(),
                _ => null,
            };
            if (key != null)
            {
                // Seek keys land somewhere on purpose: tell the tracker like the arrows do, or a jump into a sponsor
                // segment was skipped straight out of it again.
                double? target = vk switch
                {
                    'J' => P.TimePos - 10, 'L' => P.TimePos + 10, W.VK_HOME => 0,
                    >= '0' and <= '9' when P.Duration > 0 => P.Duration * (vk - '0') / 10.0,
                    _ => null,
                };
                if (target is { } tgt)
                {
                    // the same jumps as input.conf, through the player so a jump back can reopen a stuck MP4 stream
                    T.OnManualSeek(Math.Max(0, tgt));
                    if (vk is 'J' or 'L') { P.SeekRelativeExact(vk == 'J' ? -10 : 10); P.ShowText(vk == 'J' ? L.T("-10 сек", "-10s") : L.T("+10 сек", "+10s"), 700); }
                    else P.SeekExact(Math.Max(0, tgt));
                    return true;
                }
                P.Command("keypress", key);
                return true;
            }
        }
        if (_cur != null)
        {
            var page = Gfx.H - TopH - 80;
            switch (vk)
            {
                case W.VK_NEXT: UI.ScrollBy(_cur.MainScroll, page); return true;
                case W.VK_PRIOR: UI.ScrollBy(_cur.MainScroll, -page); return true;
                case W.VK_DOWN: UI.ScrollBy(_cur.MainScroll, 120); return true;
                case W.VK_UP: UI.ScrollBy(_cur.MainScroll, -120); return true;
                case W.VK_END: UI.ScrollBy(_cur.MainScroll, 1e9f); return true;
                case W.VK_HOME: UI.ScrollBy(_cur.MainScroll, -1e9f); return true;
                case W.VK_BACK: Back(); return true;
            }
        }
        return false;
    }

    // ---------------- fullscreen ----------------

    private static unsafe void SetFullscreen(bool fs)
    {
        if (fs == _fullscreen) return;
        if (fs && _cur is not ShortsPage && T.Current is { } file && NoPageFor(file)) return;
        if (fs && Pip.Active) Pip.Exit();
        if (fs && AppSettings.Current.AudioOnlyMode)
        {
            AppSettings.Current.AudioOnlyMode = false;
            AppSettings.Current.Save();
            P.SetVideoEnabled(true);
        }
        AccountMenu.Close();
        var cur = T.Current;
        if (fs && cur != null && _cur is not ShortsPage && !(_cur is WatchPage wp && wp.Video.VideoId == cur.VideoId))
            OpenVideo(cur, T.CurrentSource ?? "home");
        var h = App.Hwnd;
        var mi = new W.MONITORINFO { cbSize = (uint)sizeof(W.MONITORINFO) };
        W.GetMonitorInfoW(W.MonitorFromWindow(h, 2), &mi);
        float sc = MathF.Max(0.5f, Gfx.Scale);
        if (fs)
        {
            // Convert current video rect to exact monitor-relative DIPs so fullscreen zooms seamlessly from the EXACT pixel on screen!
            W.RECT wr;
            W.GetWindowRect(h, &wr);
            float offX = (wr.L - mi.rcMonitor.L) / sc;
            float offY = (wr.T - mi.rcMonitor.T) / sc;
            _fsFromRect = new R(offX + _videoRect.X, offY + _videoRect.Y, _videoRect.W, _videoRect.H);
            _fsFromRadius = _videoRadius;
            _fsAnimAt = Environment.TickCount64;
            _fullscreen = true;
            fixed (W.WINDOWPLACEMENT* p = &_savedPlacement) { p->length = (uint)sizeof(W.WINDOWPLACEMENT); W.GetWindowPlacement(h, p); }
            _savedStyle = W.GetWindowLongPtrW(h, W.GWL_STYLE);
            W.SetWindowLongPtrW(h, W.GWL_STYLE, unchecked((nint)(W.WS_POPUP | W.WS_VISIBLE | W.WS_CLIPCHILDREN)));
            W.SetWindowPos(h, 0, mi.rcMonitor.L, mi.rcMonitor.T, mi.rcMonitor.R - mi.rcMonitor.L, mi.rcMonitor.B - mi.rcMonitor.T, W.SWP_NOZORDER | W.SWP_FRAMECHANGED);
            // Ensure keyboard focus lands on main window so Left/Right/F/Space/Esc always work immediately in fullscreen
            Suggest.Hide();
            W.SetFocus(h);
        }
        else
        {
            _fullscreen = false;
            W.SetWindowLongPtrW(h, W.GWL_STYLE, _savedStyle);
            fixed (W.WINDOWPLACEMENT* p = &_savedPlacement) W.SetWindowPlacement(h, p);
            W.SetWindowPos(h, 0, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOZORDER | W.SWP_FRAMECHANGED);
            W.RECT wr;
            W.GetWindowRect(h, &wr);
            _fsFromRect = new R(0, 0, MathF.Max(16, (wr.R - wr.L) / sc), MathF.Max(16, (wr.B - wr.T) / sc));
            _fsFromRadius = 0f;
            _fsAnimAt = Environment.TickCount64;
        }
        App.Invalidate();
    }

    // ---------------- account, default browser & WebView login ----------------

    public static void Login() => LoginNewAccount();

    /// <summary>Opens the clean 1-click frosted-glass Sign-In Modal.</summary>
    public static void LoginNewAccount() => LoginModal.Show(verification: false, autoStart: false);

    /// <summary>Opens the clean isolated verification window pre-seeded with current cookies so bot checks take 2 seconds.</summary>
    public static void VerifyYouTube() => LoginModal.Show(verification: true, verifyVideoId: T.Current?.VideoId, autoStart: true);

    /// <summary>Secondary fallback: opens the built-in WebView2 Login Window with a clean session.</summary>
    public static void LoginWebView()
    {
        AccountMenu.SaveActiveToVault();
        try
        {
            if (_helper is { HasExited: false }) { _helper.Kill(true); _helper.WaitForExit(1200); }
        }
        catch { }

        // Clear WebView2 browser cookies so Google always prompts for a fresh account sign-in
        try
        {
            var netDir = Path.Combine(Paths.WebViewData, "EBWebView", "Default", "Network");
            if (Directory.Exists(netDir))
            {
                foreach (var f in Directory.GetFiles(netDir, "Cookies*"))
                    try { File.Delete(f); } catch { }
            }
            var oldCookies = Path.Combine(Paths.WebViewData, "EBWebView", "Default", "Cookies");
            if (File.Exists(oldCookies)) try { File.Delete(oldCookies); } catch { }
        }
        catch { }

        _awaitingLogin = true;
        _helperExitedAt = 0;
        StartHelper("--login", L.T("Вход в YouTube", "YouTube Sign-In"));
    }

    public static void Logout()
    {
        CookieStore.Clear();
        _cookieStamp = CookieStamp();
        _wasLoggedIn = false;
        _awaitingLogin = false;

        OnAccountChanged();
        Toast(L.T("Вы вышли. Локальная история сохранена.", "Signed out. Local history kept."));
    }

    /// <summary>Browser sign-in window lives in a separate process that exists only while signing in.</summary>
    private static void StartHelper(string args, string what)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "web", "FluxTube.exe");
        if (!File.Exists(exe)) { _awaitingLogin = false; Toast(what + L.T(": не найден модуль web\\FluxTube.exe.", ": web\\FluxTube.exe module not found."), Th.Warn, 7000); return; }
        try
        {
            _helper = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! });
        }
        catch (Exception e) { _awaitingLogin = false; Toast(what + ": " + e.Message, Th.Brand, 7000); }
    }

    public static void OnAccountChanged()
    {
        FeedCache.ClearAll();
        CookieStore.NotifyExternalChange();
        InnerTube.Instance.ResetSession();
        QuickStream.Invalidate();
        Resolver.Instance.Invalidate();
        AccountMenu.Refresh();
        if (P.IsReady) P.ApplySettings();
        _back.Clear();
        _forward.Clear();
        foreach (var p in _roots.Values)
        {
            switch (p)
            {
                case FeedPage fp: fp.Invalidate(); break;
                case HistoryPage hp: hp.Invalidate(); break;
                case ShortsPage sp: sp.Invalidate(); break;
            }
        }
        if (_cur is FeedPage f) f.Shown();
        else if (_cur is HistoryPage h) h.Shown();
        else if (_cur is ShortsPage s) s.Shown();
        App.Invalidate();
    }

    // ---------------- housekeeping ----------------

    /// <summary>Twice a second: things that have no event of their own.</summary>
    public static void Tick()
    {
        var now = Environment.TickCount64;
        if (Themes.IsLiveAdaptiveEnabled) Themes.SyncAdaptiveFromOpenVideo();
        if (_volSaveDueAt > 0 && now >= _volSaveDueAt)
        {
            _volSaveDueAt = 0;
            AppSettings.Current.SaveAsync();
        }
        // Keep WASAPI beat detector warm during VideoBeatShake so silent speech sleeps at 0% GPU and wakes instantly on bass drops!
        if (!App.Test && AppSettings.Current.VideoBeatShake && !AppSettings.Current.AudioOnlyMode
            && P.HasMedia && !P.Paused && !P.Muted && P.Volume > 0 && !W.IsIconic(App.Hwnd) && !_fullscreen && !Pip.Active && _cur is WatchPage)
        {
            AudioAnalyzer.KeepAlive();
        }

        // Gentle zero-stall idle memory reclamation (frees offscreen blur target 3.5s after scrolling, trims stale VRAM)
        Gfx.TrimMemory(minimized: false);
        if (now - UI.LastInput > 5000)
        {
            Gfx.DropIdleText();
            UI.PruneCaches();
        }
        if (now - UI.LastInput > 15_000)
        {
            Images.TrimMemory(minimized: false);
            MusicArt.Trim(P.CurrentVideoId);
            PreviewPlayer.TrimIfIdle(force: false);
        }
        // Never while something plays: the trim empties the whole working set, libmpv's decoder and audio buffers
        // included, and they fault back in one page at a time. Watching without touching the mouse (the normal case)
        // got that every 25 s: dropped frames and gaps in the sound.
        if (now - UI.LastInput > 30_000 && !(P.HasMedia && !P.Paused) && BgPlayers.ActiveCount == 0)
        {
            App.TrimProcessMemory(aggressive: false);
        }

        // Live Discord Rich Presence sync (0 overhead when disabled in Settings; supports main player, Shorts, Audio-Only & background tabs)
        if (!App.Test)
        {
            var curItem = T.Current;
            bool mainPlaying = curItem != null && P.HasMedia && !P.Paused;
            if (!mainPlaying && BgPlayers.TryGetActive(out var bgVid, out var bgPos, out var bgDur))
            {
                TryGetTabMeta(bgVid, out var bgTitle, out var bgChannel);
                DiscordRpc.Update(bgVid, bgTitle, bgChannel, bgPos, bgDur, paused: false, isLive: false, audioOnly: true, isShort: false);
            }
            else if (curItem != null && P.HasMedia)
            {
                DiscordRpc.Update(
                    curItem.VideoId,
                    curItem.Title,
                    curItem.Channel,
                    P.TimePos,
                    P.Duration,
                    P.Paused,
                    P.IsLiveStream || curItem.IsLive,
                    IsAudioOnlyActive,
                    curItem.IsShort);
            }
            else
            {
                DiscordRpc.ClearActivity();
            }
        }

        var stamp = CookieStamp();
        if (stamp != _cookieStamp)
        {
            var was = _wasLoggedIn;
            _cookieStamp = stamp;
            CookieStore.NotifyExternalChange();
            var nowLogged = CookieStore.IsLoggedIn;
            _wasLoggedIn = nowLogged;

            bool loginDone = _awaitingLogin || was != nowLogged || _helper is { HasExited: false };
            if (loginDone)
            {
                bool wasAwaiting = _awaitingLogin;
                _awaitingLogin = false;
                OnAccountChanged();
                if (nowLogged && (wasAwaiting || !was))
                {
                    Toast(was ? L.T("Новый аккаунт добавлен и активирован", "New account added and active") : L.T("Вы вошли в YouTube", "Signed in to YouTube"), Th.Good, 3500);
                    OpenRoot("home");
                }
            }
        }
        else if (_awaitingLogin && _helper is { HasExited: true })
        {
            if (_helperExitedAt == 0) _helperExitedAt = now;
            else if (now - _helperExitedAt > 3000) _awaitingLogin = false;
        }

        Storyboard.Idle();
        BgPlayers.ReapIdle();
        UpdateVideoSuspension();

        // links sent from the helper's "download this video" button
        try
        {
            var inbox = Path.Combine(Paths.Data, "inbox");
            if (Directory.Exists(inbox))
                foreach (var f in Directory.GetFiles(inbox, "*.url"))
                {
                    var url = File.ReadAllText(f).Trim();
                    File.Delete(f);
                    if (url.StartsWith("http")) { Downloader.Instance.Enqueue(url); Toast(L.T("Добавлено в загрузки", "Added to downloads"), Th.Good); }
                }
        }
        catch { }

        if (_testClickAt > 0 && now > _testClickAt && _roots.GetValueOrDefault("home") is FeedPage home && home.Count > _testClickIndex)
        {
            OpenVideo(home.ItemAt(_testClickIndex), "test");
            _testClickIndex += 4;
            _testClickAt = _testClickIndex <= 15 ? now + 14000 : -1;
        }

        if (_testNextAt > 0 && now > _testNextAt)
        {
            _testNextAt = -1;
            if (_cur is WatchPage w && w.NextUp() is { } next) OpenVideo(next, "test");
        }

        if (_benchStep >= 0 && _cur is FeedPage fp && fp.Count > 0)
        {
            if (_benchStep == 0) App.ResetBench();
            _benchStep++;
            if (_benchStep <= 14) UI.ScrollBy(fp.MainScroll, 2600);
            else if (_benchStep <= 20) UI.ScrollBy(fp.MainScroll, -6000);
            else
            {
                _benchStep = -1;
                using var proc = Process.GetCurrentProcess();
                Paths.Log($"bench: {App.BenchReport()} | items={fp.Count} | ws={proc.WorkingSet64 >> 20}MB private={proc.PrivateMemorySize64 >> 20}MB gpuImages={Images.GpuBytes >> 20}MB managed={GC.GetTotalMemory(false) >> 20}MB");
            }
            App.Invalidate();
        }
    }

    public static unsafe void Shutdown()
    {
        try
        {
            if (!_fullscreen && !W.IsZoomed(App.Hwnd) && !W.IsIconic(App.Hwnd))
            {
                W.RECT rc;
                W.GetWindowRect(App.Hwnd, &rc);
                var s = W.GetDpiForWindow(App.Hwnd) / 96f;
                AppSettings.Current.WindowWidth = (rc.R - rc.L) / s;
                AppSettings.Current.WindowHeight = (rc.B - rc.T) / s;
            }
            T.Flush();
            DropTarget.DetachAll();
            Downloader.Instance.Shutdown();
            Loupe.Shutdown();
            PreviewPlayer.Shutdown();
            AudioAnalyzer.Shutdown();
            VinylEngine.Shutdown();
            Sfx.Shutdown();
            DiscordRpc.Shutdown();
            GameMode.Stop();
            BrowserYouTubeInterceptor.Stop();
            DpiBypass.Shutdown();
            ShazamEngine.Shutdown();
            BgPlayers.DisposeAll();
            AppSettings.Current.Save();
            P.Dispose();
            StreamProxy.Instance.Dispose();
            Resolver.Instance.Dispose();
            MediaCache.Shutdown();
            ThumbPack.Close();
            Db.Shutdown();
        }
        catch (Exception e) { Paths.Log("shutdown: " + e.Message); }
    }
}
