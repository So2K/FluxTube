using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FluxTube.Player;
using FluxTube.Services;

namespace FluxTube;

public static unsafe class App
{
    public static nint Hwnd { get; private set; }
    public static nint VideoHwnd { get; private set; }
    public static bool Mute, NoActivate, Bench, Test;

    private static readonly ConcurrentQueue<Action> _posts = new();
    private static readonly List<(long Due, Action Act)> _timers = new();
    private static bool _inFrame, _tracking, _wakePending, _occludedTimer, _animating;
    private static long _lastFrameTs, _lastPresentedAt;
    private static nint _arrow, _hand, _ibeam;
    private const uint WM_POST = W.WM_APP + 1, WM_WAKE = W.WM_APP + 2;

    // frame time statistics (CPU time to build and submit a frame, without waiting for vsync)
    private static readonly List<double> _frameMs = new(4096);
    public static double LastFrameMs { get; private set; }

    /// <summary>Runs a on the UI thread after the current message; safe from any thread.</summary>
    public static void Post(Action a)
    {
        if (Hwnd == 0) return;
        _posts.Enqueue(a);
        W.PostMessageW(Hwnd, WM_POST, 0, 0);
    }

    /// <summary>Cheap "something changed" from worker threads; many calls collapse into one frame.</summary>
    public static void WakeUi()
    {
        if (Hwnd == 0) return;
        if (Interlocked.Exchange(ref _wakePending, true)) return;
        W.PostMessageW(Hwnd, WM_WAKE, 0, 0);
    }

    public static void Invalidate() { if (Hwnd != 0) W.InvalidateRect(Hwnd, null, 0); }

    public static void After(int ms, Action a)
    {
        if (Hwnd == 0) return;
        _timers.Add((Environment.TickCount64 + Math.Max(1, ms), a));
        RescheduleAfterTimer();
    }

    private static void RescheduleAfterTimer()
    {
        if (_timers.Count == 0) { W.KillTimer(Hwnd, 2); return; }
        long now = Environment.TickCount64, earliest = long.MaxValue;
        for (int i = 0; i < _timers.Count; i++) if (_timers[i].Due < earliest) earliest = _timers[i].Due;
        uint delay = (uint)Math.Clamp(earliest - now, 15, 60_000);
        W.SetTimer(Hwnd, 2, delay, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SetPriorityClass(nint hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SetProcessInformation(nint hProcess, int processInformationClass, ref ProcessPowerThrottlingState info, int infoSize);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    public static bool IsForeground
    {
        get
        {
            if (Hwnd == 0) return false;
            var fg = W.GetForegroundWindow();
            return fg == Hwnd || (Pip.Active && Pip.Hwnd != 0 && fg == Pip.Hwnd);
        }
    }

    /// <summary>
    /// Opt out of Windows 11 EcoQoS background throttling, keep 1ms timer resolution, and raise process priority to
    /// AboveNormal so secondary-monitor video playback and WASAPI audio never starve when a game or browser is focused.
    /// </summary>
    private static void ConfigurePlaybackPriority()
    {
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                // PROCESS_POWER_THROTTLING_EXECUTION_SPEED (0x1) | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION (0x4)
                ControlMask = 0x1u | 0x4u,
                StateMask = 0u,
            };
            SetProcessInformation(GetCurrentProcess(), 4 /*ProcessPowerThrottling*/, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch { }
        try
        {
            // ABOVE_NORMAL_PRIORITY_CLASS (0x00008000): protects mpv decode/VO/WASAPI from foreground priority starvation
            SetPriorityClass(GetCurrentProcess(), 0x00008000u);
        }
        catch { }
    }

    public static readonly long LaunchTimestamp = Stopwatch.GetTimestamp();
    public static double StartupFirstFrameMs { get; private set; }
    private static bool _firstFrameLogged;
    private static long _sessionStartMs;
    private static System.Threading.Timer? _memTimer;

    internal static void LogMemory(string why = "")
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            var gc = GC.GetGCMemoryInfo();
            Paths.Log($"[DIAG][Mem]{why} private={me.PrivateMemorySize64 >> 20} MB ws={me.WorkingSet64 >> 20} MB " +
                      $"gcHeap={gc.HeapSizeBytes >> 20} MB gcCommitted={gc.TotalCommittedBytes >> 20} MB threads={me.Threads.Count} " +
                      $"uptime={(Environment.TickCount64 - _sessionStartMs) / 60000} min");
        }
        catch { }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 4 && args[0] == "--dpi-watchdog")
            return DpiBypass.RunElevatedWatchdog(args);
        Paths.MarkUiThread();
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            if (ev.ExceptionObject is Exception ex) Paths.LogFatal($"AppDomain(terminating={ev.IsTerminating})", ex);
            else Paths.Log($"[FATAL][AppDomain] terminating={ev.IsTerminating} obj={ev.ExceptionObject}");
        };
        _sessionStartMs = Environment.TickCount64;
        // An exit with no "process exit" line in the log was a native crash or an outside kill, not a normal close
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            Paths.Log($"[DIAG][Session] process exit code={Environment.ExitCode} after {Environment.TickCount64 - _sessionStartMs} ms");
        // Memory over a session: managed heap vs everything else (mpv, GPU driver, caches). Every 10 min, or every 3 s
        // with FLUX_MEMLOG set (for measurements).
        int memEveryMs = Environment.GetEnvironmentVariable("FLUX_MEMLOG") is { Length: > 0 } ? 3000 : 600_000;
        _memTimer = new System.Threading.Timer(_ => LogMemory(), null, memEveryMs, memEveryMs);
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            Paths.LogError("UnobservedTask", "background task faulted", ev.Exception);
            ev.SetObserved();
        };
        Paths.MigrateOldData();
        // Fast ~12ms URL router: forwards non-YouTube URLs straight to user's browser & routes YouTube URLs to open FluxTube!
        if (LinkRouter.TryHandleCliRoute(args)) return 0;
        Paths.LogSessionHeader();
        // SustainedLowLatency prevents stop-the-world Gen2 GC pauses during 144Hz scrolling & Music Mode
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        ConfigurePlaybackPriority();
        bool highResTimer = false;
        try { highResTimer = timeBeginPeriod(1) == 0; } catch { }
        try
        {
            return Run(args);
        }
        catch (Exception e)
        {
            Paths.LogFatal("Main", e);
            return 1;
        }
        finally
        {
            try { ShazamEngine.Shutdown(); } catch { }
            if (highResTimer) try { timeEndPeriod(1); } catch { }
        }
    }

    private static void DispatchAppMessage(ref W.MSG msg)
    {
        // Route keyboard messages from any child window (VideoHwnd, mpv's internal VO window, or hidden Edit in fullscreen)
        // straight to App.Hwnd so fullscreen hotkeys (F, Left/Right, Space, Esc, etc.) NEVER stop working.
        if (msg.message is W.WM_KEYDOWN or W.WM_SYSKEYDOWN or W.WM_KEYUP or W.WM_SYSKEYUP
            && msg.hwnd != Hwnd && Hwnd != 0
            && (Shell.IsFullscreen || !Edit.AnyFocused)
            && (msg.hwnd == VideoHwnd || W.IsChild(Hwnd, msg.hwnd) != 0))
        {
            msg.hwnd = Hwnd;
        }
        fixed (W.MSG* p = &msg)
        {
            W.TranslateMessage(p);
            long t0 = Stopwatch.GetTimestamp();
            W.DispatchMessageW(p);
            var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (ms > SlowMs && msg.message != W.WM_PAINT && msg.message != WM_POST) Paths.Log($"slow message 0x{msg.message:X} took {ms:0} ms on {Shell.Current?.GetType().Name}");
        }
    }

    /// <summary>
    /// Headless check of the piece panel: real chapters and length of the video, three frames written next to prefix
    /// (as opened, a chapter picked, video chosen), then the Download button's own path enqueues the piece into
    /// prefix's folder; the result goes to the log and the entry is taken off the downloads list again.
    /// </summary>
    private static void TestSeek(string videoId, double start, string keys)
    {
        var P = MpvPlayer.Instance;
        var sw = Stopwatch.StartNew();
        var log = new System.Text.StringBuilder();
        Stopwatch? sw2 = null;
        FluxTube.Models.DownloadItem? dl = null;
        void Line(string s) { var l = $"{sw.ElapsedMilliseconds,6} {s}"; log.AppendLine(l); }
        string State() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{(dl != null ? $"dl {dl.Progress:0.0}% " : "")}pos {P.GetDouble("time-pos"):0.00} seeking {P.GetString("seeking")} cache {P.GetString("paused-for-cache")} frame {P.GetDouble("estimated-frame-number"):0} backcache {P.GetDouble("demuxer-cache-time"):0.0} seekable {P.GetString("seekable")}/{P.GetString("partially-seekable")} ranges {Ranges()}");
        string Ranges()
        {
            var j = P.GetString("demuxer-cache-state") ?? "";
            var m = System.Text.RegularExpressions.Regex.Matches(j, @"""start"":([\d.]+),""end"":([\d.]+)");
            return string.Join(" ", m.Select(x => $"[{double.Parse(x.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture):0.0}-{double.Parse(x.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture):0.0}]"));
        }
        // keys starting with "B": the video first plays in a background tab (from its saved place) while another plays in
        // front, then its tab is brought forward, the way a person switches to it; start < 0 keeps the place it reached
        bool viaBg = keys.StartsWith('B'); if (viaBg) keys = keys[1..];
        // "D": the same video is being downloaded whole meanwhile (into FLUX_TEST_DL_DIR), as when a person presses Download
        bool withDl = keys.StartsWith('D'); if (withDl) keys = keys[1..];
        if (viaBg)
        {
            Post(() => Shell.OpenVideo(new FluxTube.Models.VideoItem { VideoId = "dQw4w9WgXcQ", Title = "front" }, "test"));
            After(4000, () => { Shell.OpenVideoInBgTab(new FluxTube.Models.VideoItem { VideoId = videoId, Title = videoId }); Line("background tab opened"); });
            After(16000, () => { Line($"switch to tab {Shell.TabIndexOf(videoId)}"); Shell.GoTab(Shell.TabIndexOf(videoId)); sw2 = Stopwatch.StartNew(); });
        }
        else Post(() => Shell.OpenVideo(new FluxTube.Models.VideoItem { VideoId = videoId, Title = videoId }, "test"));
        void WaitPlay()
        {
            if (!(P.HasMedia && P.GetDouble("time-pos") > 0.2) || viaBg && (sw2 == null || P.CurrentVideoId != videoId || sw2.ElapsedMilliseconds < 1500))
            {
                if (sw.Elapsed.TotalSeconds > 60) { Line("never started"); Finish(2); return; }
                After(200, WaitPlay); return;
            }
            Line("playing " + State());
            if (start >= 0) P.SeekAbsolute(start);
            if (withDl)
            {
                AppSettings.Current.DownloadDir = Environment.GetEnvironmentVariable("FLUX_TEST_DL_DIR") ?? Path.GetTempPath();
                dl = Downloader.Instance.Enqueue("https://www.youtube.com/watch?v=" + videoId, videoId, "", videoId, "1080");
                Line($"download started: {dl?.Status}");
            }
            for (int i = 1; i <= 20; i++) { int ms = i * 500; After(ms, () => Line($"  play +{ms}ms " + State())); }
            After(12000, Press); // plays on for a while so the back cache holds what a person would have watched
        }
        int k = 0;
        void Press()
        {
            if (k >= keys.Length) { After(3000, () => { Line("end " + State()); Finish(0); }); return; }
            char c = char.ToUpperInvariant(keys[k++]);
            Line($"press {c} at " + State());
            if (c is 'H' or 'G') // a held arrow: the keyboard repeats it about 30 times a second for 1.5 s (H left, G right)
            {
                for (int i = 0; i < 45; i++) After(i * 33, () => Shell.Key(c == 'H' ? W.VK_LEFT : W.VK_RIGHT, false, false));
                for (int i = 1; i <= 30; i++) { int ms = i * 100; After(ms, () => Line($"  +{ms}ms " + State())); }
                After(3100, Press);
                return;
            }
            if (c == 'O') // the on-video bar's click 30 s back, as fluxosc.lua sends it
                P.Command("script-message", "flux", "seek", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Max(0, P.TimePos - 30):0.000} exact"));
            else
            Shell.Key(c == 'L' ? W.VK_LEFT : W.VK_RIGHT, false, false);
            for (int i = 1; i <= 6; i++) { int ms = i * 100; After(ms, () => Line($"  +{ms}ms " + State())); }
            After(650, Press);
        }
        void Finish(int code)
        {
            if (dl != null) { Line($"download {dl.Status} {dl.Progress:0.0}% {dl.Speed}"); Downloader.Instance.Cancel(dl); Thread.Sleep(1500); Downloader.Instance.Remove(dl, deleteFile: true); }
            File.WriteAllText(Path.Combine(Paths.Logs, "test-seek.log"), log.ToString());
            Environment.Exit(code);
        }
        After(500, WaitPlay);
    }

    private static void TestUiClip(string videoId, string prefix)
    {
        void Shot(string name, Action next)
        {
            void Done(string p) { Gfx.CaptureDone -= Done; Paths.Log($"test-ui-clip frame {p} {(File.Exists(p) ? new FileInfo(p).Length : 0)} bytes"); After(300, next); }
            Gfx.CaptureDone += Done;
            Gfx.RequestCapture(prefix + name + ".bmp");
            UI.Animate();
            Invalidate();
        }
        _ = Task.Run(() =>
        {
            FluxTube.Models.WatchInfo? info = null;
            double dur = 0;
            try { info = InnerTube.Instance.WatchAsync(videoId).GetAwaiter().GetResult(); } catch (Exception e) { Paths.Log("test-ui-clip watch: " + e.Message); }
            try { dur = QuickStream.GetAsync(videoId).GetAwaiter().GetResult()?.Duration ?? 0; } catch { }
            Paths.Log($"test-ui-clip {videoId}: dur {dur:0}s, {info?.Chapters.Count ?? 0} chapters");
            Post(() =>
            {
                ClipPanel.Show(videoId, "", info?.Title ?? videoId, info?.Channel ?? "", dur, info?.Chapters);
                After(900, () => Shot("1-open", () =>
                {
                    ClipPanel.TestPick(chapter: 3, audio: true);
                    After(300, () => Shot("2-chapter", () =>
                    {
                        ClipPanel.TestPick(chapter: 3, audio: false);
                        After(300, () => Shot("3-video", () => { ClipPanel.TestQualityMenu(); After(400, () => Shot("4-quality", () =>
                        {
                            Menus.Close();
                            ClipPanel.TestPick(chapter: 3, audio: true);
                            AppSettings.Current.DownloadDir = Path.GetDirectoryName(Path.GetFullPath(prefix + "x"))!;
                            var item = ClipPanel.TestDownload();
                            Paths.Log($"test-ui-clip enqueued: {(item == null ? "nothing" : $"{item.ClipText} {item.Quality}")}");
                            if (item == null) { Environment.Exit(3); return; }
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            void Poll()
                            {
                                if (item.IsActive && sw.Elapsed.TotalMinutes < 10) { After(250, Poll); return; }
                                Paths.Log($"test-ui-clip download {item.Status} in {sw.ElapsedMilliseconds} ms: {item.File ?? "-"} {item.Error}");
                                Downloader.Instance.Remove(item, deleteFile: false);
                                Environment.Exit(item.IsDone ? 0 : 2);
                            }
                            Poll();
                        })); }));
                    }));
                }));
            });
        });
    }

    private static int RunLiveVerificationSuite(string[] args)
    {
        var report = new System.Text.StringBuilder();
        int failures = 0;
        void Check(string name, bool ok, string detail)
        {
            string line = $"[VERIFY-v941] {(ok ? "PASS" : "FAIL")} | {name} | {detail}";
            report.AppendLine(line);
            Paths.Log(line);
            if (!ok) failures++;
        }

        try
        {
            // 1. Default settings check ("off" by default!)
            var def = new AppSettings();
            Check("DefaultDpiOff", def.DpiBypassMode == "off" && DpiBypass.LocalProxyPort == 0,
                $"defaultMode='{def.DpiBypassMode}', initialPort={DpiBypass.LocalProxyPort}");

            // 2. Register-resident AVX2/SSE2/Scalar + 64-bit Bloom parity
            SimdSearch.VerifySelfTest();
            Check("SimdSearch", true, $"backend='{SimdSearch.ActiveBackend}', Cyrillic/Ukrainian/Latin/CJK/Emoji parity OK");

            // 2b. A googlevideo link is fetched over the address family it is bound to (the other one gets a 302 to a slow node)
            int famQ6 = Player.StreamProxy.UrlIpFamily("https://rr2---sn-x.googlevideo.com/videoplayback?expire=1&ei=a&ip=2a00%3A1450%3A4001%3A%3A2&id=o-A&itag=251");
            int famQ6Raw = Player.StreamProxy.UrlIpFamily("https://rr2---sn-x.googlevideo.com/videoplayback?ip=2a00:1450::2&itag=251");
            int famQ4 = Player.StreamProxy.UrlIpFamily("https://rr2---sn-x.googlevideo.com/videoplayback?expire=1&ip=203.0.113.7&itag=251");
            int famP6 = Player.StreamProxy.UrlIpFamily("https://manifest.googlevideo.com/api/manifest/hls_variant/expire/1/ip/2a00%3A1450%3A%3A2/id/x/file/index.m3u8");
            int famP4 = Player.StreamProxy.UrlIpFamily("https://manifest.googlevideo.com/api/manifest/hls_variant/expire/1/ip/203.0.113.7/id/x/file/index.m3u8");
            int famNone = Player.StreamProxy.UrlIpFamily("https://example.com/a.flac?clip=1&zip=2");
            Check("LinkAddressFamily", famQ6 == 6 && famQ6Raw == 6 && famQ4 == 4 && famP6 == 6 && famP4 == 4 && famNone == 0,
                $"query v6={famQ6}/{famQ6Raw} v4={famQ4}, path v6={famP6} v4={famP4}, none={famNone}");

            // 2c. The network profile: a slow line switches to careful loading, a fast one back, and the two do not flip in between
            bool npToSlowBySpeed = Player.NetProfile.Decide(false, 3.2, 5, 300, 8);
            bool npToSlowByLatency = Player.NetProfile.Decide(false, 40, 5, 1400, 8);
            bool npStaysFast = !Player.NetProfile.Decide(false, 22, 5, 320, 8);
            bool npFewSamples = !Player.NetProfile.Decide(false, 1.0, 2, 3000, 3);
            bool npMiddleStaysSlow = Player.NetProfile.Decide(true, 7.5, 5, 400, 8);
            bool npMiddleStaysFast = !Player.NetProfile.Decide(false, 7.5, 5, 400, 8);
            bool npBackToFast = !Player.NetProfile.Decide(true, 18, 5, 380, 8);
            // and through the real entry points: a run of slow chunks flips the live profile and announces it once
            int npEvents = 0; bool npEventSlow = false;
            void NpChanged(bool slow, double mbps, double lat) { npEvents++; npEventSlow = slow; }
            bool npWasSlow = Player.NetProfile.AutoSlow;
            Player.NetProfile.Changed += NpChanged;
            for (int i = 0; i < 16; i++) Player.NetProfile.ObserveThroughput(2.0);
            Player.NetProfile.Changed -= NpChanged;
            bool npLive = Player.NetProfile.AutoSlow && (npWasSlow || !AppSettings.Current.NetAuto ? npEvents == 0 : npEvents == 1 && npEventSlow) && Player.NetProfile.HedgeDelayMs(600) >= 600;
            Check("NetProfileAuto", npLive && npToSlowBySpeed && npToSlowByLatency && npStaysFast && npFewSamples && npMiddleStaysSlow && npMiddleStaysFast && npBackToFast,
                $"live switch={npLive} (events={npEvents}), slow<5Mbps={npToSlowBySpeed}, slow>900ms={npToSlowByLatency}, fast stays={npStaysFast}, needs samples={npFewSamples}, 7.5Mbps keeps slow={npMiddleStaysSlow}/keeps fast={npMiddleStaysFast}, back at 18Mbps={npBackToFast}");

            // 2d. The bypass route stays off on an open network and turns on by itself after direct failures
            bool byBefore = Player.StreamProxy.DirectLooksBlocked;
            Player.StreamProxy.NoteDirectFailure();
            bool byOne = Player.StreamProxy.DirectLooksBlocked;
            Player.StreamProxy.NoteDirectFailure();
            bool byTwo = Player.StreamProxy.DirectLooksBlocked;
            Check("BypassOnlyWhenBlocked", !byBefore && !byOne && byTwo, $"before={byBefore}, after 1 failure={byOne}, after 2={byTwo}");

            // Comment translation: English dates read in Russian, and a Spanish comment comes back in Russian over the real endpoint
            {
                var uiWas = AppSettings.Current.UiLanguage;
                AppSettings.Current.UiLanguage = "ru";
                var d1 = L.When("4 months ago (edited)"); var d2 = L.When("1 year ago"); var d3 = L.When("22 hours ago"); var d4 = L.When("3 дня назад");
                var m1 = L.Meta("1.2M · 3y ago"); var m2 = L.Meta("428 views · 2 days ago"); var m3 = L.Meta("85K · 1mo ago"); var m4 = L.Meta("Mimecraft · 16h ago");
                AppSettings.Current.UiLanguage = uiWas;
                Check("CardMetaRu", m1 == "1,2 млн · 3 г. назад" && m2 == "428 просмотров · 2 дн. назад" && m3 == "85 тыс. · 1 мес. назад" && m4 == "Mimecraft · 16 ч назад", $"{m1} | {m2} | {m3} | {m4}");
                Check("CommentDatesRu", d1 == "4 месяца назад (изменено)" && d2 == "1 год назад" && d3 == "22 часа назад" && d4 == "3 дня назад", $"{d1} | {d2} | {d3} | {d4}");
                var swTr = System.Diagnostics.Stopwatch.StartNew();
                var tr = Translator.TranslateAsync("Espero ver a nuestro tío mugroso en ese juego", "ru").GetAwaiter().GetResult();
                bool skip = Translator.LooksLike("Привет, как дела? lol", "ru") && !Translator.LooksLike("Los Grannys están reviviendo jajaja", "ru");
                Check("CommentTranslate", tr is { Same: false, From: "es" } && Translator.LooksLike(tr.Text, "ru") && skip,
                    $"{swTr.ElapsedMilliseconds} ms from={tr?.From} '{tr?.Text}' skipRu={skip}");
            }

            // 3. RFC 8484 Wireformat DoH + Local ByeDPI PQ TLS-Slicer HTTPS tunnel
            var dohIps = DpiBypass.ResolveDohAsync("www.youtube.com", CancellationToken.None).GetAwaiter().GetResult();
            Check("DohWireformat", dohIps.Length > 0, $"resolved {dohIps.Length} IP(s): {string.Join(", ", dohIps.Take(3).Select(x => x.ToString()))}");

            int port = DpiBypass.EnsureLocalProxyStartedForTest();
            try
            {
                using var h = new System.Net.Http.SocketsHttpHandler
                {
                    Proxy = new System.Net.WebProxy($"http://127.0.0.1:{port}"),
                    UseProxy = true,
                    ConnectTimeout = TimeSpan.FromSeconds(6),
                };
                using var hc = new System.Net.Http.HttpClient(h) { Timeout = TimeSpan.FromSeconds(10) };
                hc.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", InnerTube.UserAgent);
                using var resp = hc.GetAsync("https://www.youtube.com/robots.txt").GetAwaiter().GetResult();
                var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                Check("TlsSlicerTunnel", resp.IsSuccessStatusCode && body.Contains("User-agent", StringComparison.OrdinalIgnoreCase),
                    $"via 127.0.0.1:{port} -> HTTP {(int)resp.StatusCode} ({body.Length} bytes)");
            }
            finally
            {
                DpiBypass.Shutdown();
            }

            // 4. Subtitles: live YouTube fetch + json3/srv1 parse + >ru translation + monotonic SRT check
            const string testVid = "dQw4w9WgXcQ";
            QuickStream.EnsureExtrasAsync(testVid).GetAwaiter().GetResult();
            var extras = QuickStream.ExtrasOf(testVid);
            bool subsOk = false;
            string subsDetail = "no captions returned";
            if (extras is { Captions.Count: > 0 })
            {
                var srcTrack = extras.Captions.FirstOrDefault(c => c.Lang.StartsWith("en", StringComparison.OrdinalIgnoreCase)) ?? extras.Captions[0];
                var subsDir = Path.Combine(Paths.Data, "subs");
                if (Directory.Exists(subsDir))
                {
                    foreach (var oldSrt in Directory.GetFiles(subsDir, $"{testVid}.*.srt"))
                        try { File.Delete(oldSrt); } catch { }
                }
                var srtPath = QuickStream.CaptionFileAsync(testVid, extras, srcTrack, "ru").GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(srtPath) && File.Exists(srtPath))
                {
                    var srtText = File.ReadAllText(srtPath);
                    int arrowCount = srtText.Split(" --> ").Length - 1;
                    bool hasCyrillic = srtText.Any(ch => ch is >= 'а' and <= 'я' or >= 'А' and <= 'Я');
                    subsOk = arrowCount >= 10 && hasCyrillic;
                    subsDetail = $"tracks={extras.Captions.Count}, cues={arrowCount}, hasCyrillic={hasCyrillic}, bytes={srtText.Length}";
                }
            }
            Check("SubtitlesTranslateRu", subsOk, subsDetail);

            // 5. YouTube-Style StableVolume DSP + 24kHz Nyquist guard inside real libmpv-2.dll
            var dspSettings = new AppSettings { StableVolume = true };
            AudioDsp.ApplyPreset(dspSettings, "BassBoost");
            string afChain = AudioDsp.BuildEffectiveFilterGraph(dspSettings, 100);
            var tmpWav = Path.Combine(Path.GetTempPath(), $"flux-dsp-in-{Guid.NewGuid():N}.wav");
            var tmpPcm = Path.Combine(Path.GetTempPath(), $"flux-dsp-verify-{Guid.NewGuid():N}.pcm");
            IntPtr mctx = MpvNative.mpv_create();
            bool dspOk = false;
            string dspDetail = "mpv_create failed";
            try
            {
                // Generate a real 3.0s 24kHz stereo WAV: 0..1.5s quiet (0.04 = -28 dBFS) -> 1.5..3.0s loud (0.95 = -0.4 dBFS, 23.75x jump!)
                const int srIn = 24000, chIn = 2, totalFramesIn = srIn * 3;
                using (var bw = new BinaryWriter(File.Create(tmpWav)))
                {
                    int dataBytes = totalFramesIn * chIn * 2;
                    bw.Write("RIFF"u8); bw.Write(36 + dataBytes); bw.Write("WAVEfmt "u8);
                    bw.Write(16); bw.Write((short)1); bw.Write((short)chIn); bw.Write(srIn);
                    bw.Write(srIn * chIn * 2); bw.Write((short)(chIn * 2)); bw.Write((short)16);
                    bw.Write("data"u8); bw.Write(dataBytes);
                    for (int f = 0; f < totalFramesIn; f++)
                    {
                        double t = f / (double)srIn;
                        double amp = f < totalFramesIn / 2 ? 0.04 : 0.95;
                        short sVal = (short)Math.Clamp(amp * Math.Sin(2.0 * Math.PI * 440.0 * t) * 32767.0, -32767.0, 32767.0);
                        bw.Write(sVal);
                        bw.Write(sVal);
                    }
                }

                if (mctx != IntPtr.Zero)
                {
                    MpvNative.mpv_set_option_string(mctx, "vid", "no");
                    MpvNative.mpv_set_option_string(mctx, "ao", "pcm");
                    MpvNative.mpv_set_option_string(mctx, "ao-pcm-waveheader", "no");
                    MpvNative.mpv_set_option_string(mctx, "ao-pcm-file", tmpPcm);
                    MpvNative.mpv_set_option_string(mctx, "audio-channels", "stereo");
                    MpvNative.mpv_set_option_string(mctx, "audio-format", "s16");
                    MpvNative.mpv_set_option_string(mctx, "af", afChain);
                    if (MpvNative.mpv_initialize(mctx) >= 0)
                    {
                        var c0 = Marshal.StringToCoTaskMemUTF8("loadfile");
                        var c1 = Marshal.StringToCoTaskMemUTF8(tmpWav);
                        try { MpvNative.mpv_command(mctx, [c0, c1, IntPtr.Zero]); }
                        finally { Marshal.FreeCoTaskMem(c0); Marshal.FreeCoTaskMem(c1); }

                        var sw = Stopwatch.StartNew();
                        int endReason = -1;
                        while (sw.ElapsedMilliseconds < 8000)
                        {
                            var evp = MpvNative.mpv_wait_event(mctx, 0.1);
                            if (evp == IntPtr.Zero) continue;
                            var ev = Marshal.PtrToStructure<MpvNative.MpvEvent>(evp);
                            if (ev.event_id == MpvNative.EventId.EndFile)
                            {
                                endReason = Marshal.PtrToStructure<MpvNative.MpvEventEndFile>(ev.data).reason;
                                break;
                            }
                        }
                        MpvNative.mpv_terminate_destroy(mctx);
                        mctx = IntPtr.Zero;

                        if (File.Exists(tmpPcm))
                        {
                            var raw = File.ReadAllBytes(tmpPcm);
                            int totalSamples = raw.Length / 2;
                            var samples = new short[totalSamples];
                            Buffer.BlockCopy(raw, 0, samples, 0, totalSamples * 2);
                            int peakAbs = 0;
                            long sqQuiet = 0, sqLoud = 0;
                            int qStart = totalSamples / 6, qEnd = totalSamples * 2 / 6;
                            int lStart = totalSamples * 4 / 6, lEnd = totalSamples * 5 / 6;
                            for (int i = 0; i < totalSamples; i++)
                            {
                                int a = Math.Abs((int)samples[i]);
                                if (a > peakAbs) peakAbs = a;
                                if (i >= qStart && i < qEnd) sqQuiet += (long)samples[i] * samples[i];
                                else if (i >= lStart && i < lEnd) sqLoud += (long)samples[i] * samples[i];
                            }
                            double rmsQuiet = qEnd > qStart ? Math.Sqrt(sqQuiet / (double)(qEnd - qStart)) : 0;
                            double rmsLoud = lEnd > lStart ? Math.Sqrt(sqLoud / (double)(lEnd - lStart)) : 0;
                            double ratio = rmsLoud / Math.Max(1.0, rmsQuiet);
                            // Raw 24kHz input had a 23.75x (27.5 dB) jump; non-pumping StableVolume (r=0.32, no c=1) lifts whispers >1400 while keeping healthy loud output (>8000), peak <=32600, ratio <6.5x!
                            dspOk = endReason == 0 && totalSamples > 100000 && rmsQuiet > 1400 && rmsLoud > 8000 && peakAbs <= 32600 && ratio < 6.5;
                            dspDetail = $"endReason={endReason}, samples={totalSamples}, rmsQuiet={rmsQuiet:F0}, rmsLoud={rmsLoud:F0}, ratio={ratio:F2}x (raw 23.75x), peak={peakAbs}/32767";
                        }
                    }
                }
            }
            finally
            {
                if (mctx != IntPtr.Zero) MpvNative.mpv_terminate_destroy(mctx);
                try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
                try { if (File.Exists(tmpPcm)) File.Delete(tmpPcm); } catch { }
            }
            Check("StableVolumeAndNyquistDsp", dspOk, dspDetail);

            // 5b. Audio Purity + Real MpvPlayer WASAPI & 1:1 YouTube Reference Loudness Null-Test
            var fakeDrc = System.Text.Json.Nodes.JsonNode.Parse("""{"itag":251,"url":"https://rr1---sn.googlevideo.com/videoplayback?itag=251&xtags=drc%3D1"}""");
            var fakeClean = System.Text.Json.Nodes.JsonNode.Parse("""{"itag":251,"url":"https://rr1---sn.googlevideo.com/videoplayback?itag=251"}""");
            var fakeAiDub = System.Text.Json.Nodes.JsonNode.Parse("""{"itag":251,"audioTrack":{"id":"ru.10","isAutoDubbed":true},"url":"https://rr1---sn.googlevideo.com/videoplayback?itag=251&xtags=acont%3Ddubbed-auto%3Alang%3Dru"}""");
            var fakeVisionRoot = System.Text.Json.Nodes.JsonNode.Parse("""{"playerConfig":{"audioConfig":{"perceptualLoudnessDb":-7.34,"loudnessTargetLkfs":-14}}}""");
            double? extractedLdb = QuickStream.ExtractLoudnessDb(null, fakeVisionRoot);
            double ytGainDb = MpvPlayer.ComputeEffectiveVolumeGainDb(100, extractedLdb, isLossless: false, wasapiExclusive: false);
            var musicBypassGraph = AudioDsp.BuildEffectiveFilterGraph(new AppSettings { StableVolume = true, AudioFxEnabled = false }, 100, bypassStableVol: true);
            bool purityOk = QuickStream.IsDrcFormat(fakeDrc) && !QuickStream.IsDrcFormat(fakeClean)
                && QuickStream.IsAutoDubbedFormat(fakeAiDub) && musicBypassGraph == ""
                && extractedLdb.HasValue && Math.Abs(extractedLdb.Value - 6.66) < 0.01 && Math.Abs(ytGainDb - (-6.66)) < 0.01;
            Check("AudioPurityGuard", purityOk, $"drcXtags={QuickStream.IsDrcFormat(fakeDrc)}, aiDub={QuickStream.IsAutoDubbedFormat(fakeAiDub)}, musicAf='{musicBypassGraph}', ytGain={ytGainDb:0.00}dB");

            var (wasapiOk, wasapiDetail) = MpvPlayer.SelfTestAudioPipeline();
            Check("MpvWasapiAndYouTube1To1", wasapiOk, wasapiDetail);

            var (bgOk, bgDetail) = BgPlayers.SelfTestSeamlessHandoff();
            Check("BgTabHandoffAndGainParity", bgOk, bgDetail);

            // 5c. Video Reference Quality: spline36/mitchell/dither-depth=auto + 1080p Premium & VMAF bitrate guard
            var starvedAv1 = System.Text.Json.Nodes.JsonNode.Parse("""{"itag":399,"width":1080,"height":1080,"fps":25,"qualityLabel":"1080p","bitrate":453000,"mimeType":"video/mp4; codecs=\"av01.0.08M.08\""}""");
            var crispVp9 = System.Text.Json.Nodes.JsonNode.Parse("""{"itag":248,"width":1080,"height":1080,"fps":25,"qualityLabel":"1080p","bitrate":843000,"mimeType":"video/webm; codecs=\"vp9\""}""");
            var prem1080 = System.Text.Json.Nodes.JsonNode.Parse("""{"itag":356,"width":1920,"height":1080,"fps":60,"qualityLabel":"1080p60 Premium","bitrate":5200000,"mimeType":"video/webm; codecs=\"vp9\""}""");
            var (vidOk, vidDetail) = MpvPlayer.SelfTestLiveFrameSampler();
            bool vmafOk = QuickStream.IsPremiumVideoFormat(prem1080) && !QuickStream.IsPremiumVideoFormat(starvedAv1)
                && QuickStream.EffectiveVideoBitrate(crispVp9) > QuickStream.EffectiveVideoBitrate(starvedAv1);
            Check("VideoReferenceQuality", vidOk && vmafOk, $"{vidDetail}; spline36+mitchell+dither=auto; VMAF(vp9={QuickStream.EffectiveVideoBitrate(crispVp9)} > starvedAv1={QuickStream.EffectiveVideoBitrate(starvedAv1)})");

            // 6. Shazam acoustic fingerprint + live recognition
            ShazamEngine.VerifySelfTest();
            if (!ClipPanel.VerifySelfTest()) return 4;
            int vi = Array.IndexOf(args, "--verify-v941");
            string sampleMedia = vi + 1 < args.Length ? args[vi + 1] : "";
            if (!string.IsNullOrEmpty(sampleMedia) && File.Exists(sampleMedia))
            {
                var hit = ShazamEngine.RecognizeMomentAsync(sampleMedia, 35.0, 180.0).GetAwaiter().GetResult();
                Check("ShazamLiveRecognize", hit != null, hit != null ? $"{hit.Artist} — {hit.Title} ({hit.Album ?? "-"})" : "no match");
            }
            else
            {
                Check("ShazamSelfTest", true, "FFT + .sig CRC32 verified");
            }
        }
        catch (Exception ex)
        {
            Check("UnhandledException", false, ex.ToString());
        }

        try
        {
            File.WriteAllText(Path.Combine(Paths.Logs, "verify-v941.log"), report.ToString());
        }
        catch { }
        return failures == 0 ? 0 : 1;
    }

    /// <summary>--test-resume-prefill id seconds: resolve one video, cache its keyframe block at that time, check it is one.</summary>
    private static int TestResumePrefill(string id, double at)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var s = QuickStream.GetAsync(id).GetAwaiter().GetResult();
            if (s == null) { sb.AppendLine("resolve failed"); File.WriteAllText(Path.Combine(Paths.Logs, "test-resume.log"), sb.ToString()); return 2; }
            sb.AppendLine($"itags {s.Vitag}+{s.Aitag}");
            bool ok = true;
            foreach (var url in new[] { s.Video, s.Audio })
            {
                if (url == null) continue;
                var sw = Stopwatch.StartNew();
                long got = Player.StreamProxy.Instance.PrefillAtTimeAsync(url, at, 2 * 1024 * 1024).GetAwaiter().GetResult();
                var key = url[(url.LastIndexOf('/') + 1)..];
                var dot = key.IndexOf('.');
                var cs = MediaCache.Open(key[..dot], int.Parse(key[(dot + 1)..].Split('.')[0]), 1, "");
                long off = 0, nextOff = 0; int headN = 0;
                if (cs != null)
                {
                    var head = new byte[(int)Math.Min(cs.Covered(0), 512 * 1024)];
                    int n = cs.Read(0, head);
                    off = Player.StreamProxy.SeekOffset(head.AsSpan(0, n), at, out nextOff); headN = n;
                }
                var probe = new byte[8];
                int pn = cs != null && off > 0 ? cs.Read(off, probe) : 0;
                bool cluster = pn >= 4 && probe[0] == 0x1F && probe[1] == 0x43 && probe[2] == 0xB6 && probe[3] == 0x75;
                bool moof = pn >= 8 && probe[4] == (byte)'m' && probe[5] == (byte)'o' && probe[6] == (byte)'o' && probe[7] == (byte)'f';
                sb.AppendLine($"{key}: head {headN} B, offset {off}, next {nextOff}, cached {got / 1024} KB in {sw.ElapsedMilliseconds} ms, starts with {(cluster ? "Cluster" : moof ? "moof" : "UNKNOWN")}");
                ok &= got > 0 && (cluster || moof);
            }
            sb.AppendLine(ok ? "RESULT PASS" : "RESULT FAIL");
            File.WriteAllText(Path.Combine(Paths.Logs, "test-resume.log"), sb.ToString());
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            sb.AppendLine(ex.ToString());
            File.WriteAllText(Path.Combine(Paths.Logs, "test-resume.log"), sb.ToString());
            return 3;
        }
    }

    /// <summary>
    /// --test-click-latency id1,id2,...: the click path without a window. Half the videos are warmed first (API answer +
    /// open connection) and half are not; for each it measures the time from "click" until the first bytes of audio and
    /// video are ready, and how many new connections that took.
    /// </summary>
    private static int TestClickLatency(string[] ids)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var warm = ids.Where((_, i) => i % 2 == 0).ToArray();
            foreach (var id in warm) QuickStream.WarmApi(id);
            int idle = int.TryParse(Environment.GetEnvironmentVariable("FLUX_TEST_IDLE_S"), out var ids_) ? ids_ : 4;
            Thread.Sleep(idle * 1000); // long idle: checks that warmed cards keep open connections
            foreach (var id in ids)
            {
                long c0 = Player.StreamProxy.NewConnections;
                var sw = Stopwatch.StartNew();
                var s = QuickStream.GetAsync(id).GetAwaiter().GetResult();
                sb.AppendLine($"{id} {(warm.Contains(id) ? "warmed" : "cold  ")}: {(s == null ? "FAILED" : $"ready in {sw.ElapsedMilliseconds} ms")}, new connections {Player.StreamProxy.NewConnections - c0}");
                QuickStream.ClearForegroundStarting();
                Thread.Sleep(1500);
            }
        }
        catch (Exception ex) { sb.AppendLine(ex.ToString()); }
        File.WriteAllText(Path.Combine(Paths.Logs, "test-click.log"), sb.ToString());
        return 0;
    }

    private static int Run(string[] args)
    {
        int tcl = Array.IndexOf(args, "--test-click-latency");
        if (tcl >= 0 && args.Length > tcl + 1) return TestClickLatency(args[tcl + 1].Split(','));
        if (args.Contains("--test-loopback")) return AudioAnalyzer.SelfTestProcessLoopback();
        int tri = Array.IndexOf(args, "--test-resume-prefill");
        if (tri >= 0 && args.Length > tri + 2)
            return TestResumePrefill(args[tri + 1], double.Parse(args[tri + 2], System.Globalization.CultureInfo.InvariantCulture));
        // --test-desc <videoId>: the watch page's description, music list and timeline pins as the app builds them, into logs/test-desc.log
        int tdi = Array.IndexOf(args, "--test-desc");
        if (tdi >= 0 && args.Length > tdi + 1)
        {
            var sb = new System.Text.StringBuilder();
            try
            {
                var info = InnerTube.Instance.WatchAsync(args[tdi + 1]).GetAwaiter().GetResult();
                sb.AppendLine("== description").AppendLine(info.Description).AppendLine("== music");
                foreach (var m in info.Music) sb.AppendLine($"{m.Artist} - {m.Title} [{m.SongVideoId}]");
                var page = InnerTube.Instance.CommentsAsync(info.CommentsToken!).GetAwaiter().GetResult();
                var dur = QuickStream.GetAsync(args[tdi + 1]).GetAwaiter().GetResult()?.Duration ?? 0;
                sb.AppendLine($"== pins from {page.Items.Count} comments, duration {dur:0}s");
                foreach (var mk in SoundCloudBar.ExtractMarkers(page.Items, info.Chapters, dur)) sb.AppendLine($"{Fmt.Clock(mk.Seconds)}  {mk.Author}: {mk.Text}");
            }
            catch (Exception e) { sb.AppendLine(e.ToString()); }
            File.WriteAllText(Path.Combine(Paths.Logs, "test-desc.log"), sb.ToString());
            return 0;
        }
        // --test-pin: the same decode without the pin, to show that the self-test below can see the fault (log only)
        if (args.Contains("--test-pin"))
        {
            var (w, m) = Wic.DecodeWhileCompacting(20, pin: false);
            Console.WriteLine($"unpinned: moved {m}, wrong {w} of 20");
            return 0;
        }
        if (args.Contains("--self-test"))
        {
            var (wrong, moved) = Wic.DecodeWhileCompacting(20, pin: true);
            Console.WriteLine($"pictures decoded while the GC compacts: moved {moved}, wrong {wrong} of 20");
            if (wrong != 0 || moved != 0) return 5;
            SimdSearch.VerifySelfTest();
            ShazamEngine.VerifySelfTest();
            if (!ClipPanel.VerifySelfTest()) return 4;
            return Gfx.RunGpuSelfTest();
        }
        if (args.Contains("--verify-v941"))
        {
            return RunLiveVerificationSuite(args);
        }
        if (args.Contains("--test-clip"))
        {
            // --test-clip <id|url> <from s> <to s> [quality] --dir <folder>: downloads one piece headless into <folder>,
            // then takes the entry off the downloads list again (the file stays)
            int ci = Array.IndexOf(args, "--test-clip");
            string src = ci + 1 < args.Length ? args[ci + 1] : "";
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            double from = ci + 2 < args.Length ? double.Parse(args[ci + 2], inv) : 0, to = ci + 3 < args.Length ? double.Parse(args[ci + 3], inv) : 30;
            string q = ci + 4 < args.Length && !args[ci + 4].StartsWith("--") ? args[ci + 4] : "audio";
            int di = Array.IndexOf(args, "--dir");
            if (di >= 0 && di + 1 < args.Length) AppSettings.Current.DownloadDir = args[di + 1];
            string url = src.Length == 11 && !src.Contains('/') ? "https://www.youtube.com/watch?v=" + src : src;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var d = Downloader.Instance.Enqueue(url, null, null, src.Length == 11 ? src : null, q, from, to);
            while (d.IsActive && sw.Elapsed.TotalMinutes < 15) Thread.Sleep(200);
            Paths.Log($"test-clip {d.Status} in {sw.ElapsedMilliseconds} ms: {d.File ?? "-"} {(d.File != null && File.Exists(d.File) ? new FileInfo(d.File).Length : 0)} bytes {d.Error}");
            Downloader.Instance.Remove(d, deleteFile: false);
            return d.IsDone ? 0 : 2;
        }
        if (args.Contains("--test-shazam"))
        {
            int si = Array.IndexOf(args, "--test-shazam");
            string path = si + 1 < args.Length ? args[si + 1] : "";
            double sec = si + 2 < args.Length && double.TryParse(args[si + 2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsedSec) ? parsedSec : 35.0;
            bool windowMode = args.Contains("--window");
            bool fullMode = args.Contains("--full");
            string mediaUrl = path;
            double dur = 1800.0;
            if (path.Length == 11 && !File.Exists(path))
            {
                var st = QuickStream.GetAsync(path).GetAwaiter().GetResult() ?? Resolver.Instance.GetAsync(path).GetAwaiter().GetResult();
                mediaUrl = st?.Audio ?? st?.Video ?? "";
                if (st is { Duration: > 1 }) dur = st.Duration;
                Paths.Log($"shazam-test resolved {path} -> {mediaUrl} (dur={dur:F1}s)");
            }
            // --known yt (default): YouTube's own music list only, so a measurement against the description stays honest;
            // --known all adds description lines like the panel does; --known none is the fingerprint alone
            int ki = Array.IndexOf(args, "--known");
            string knownMode = ki >= 0 && ki + 1 < args.Length ? args[ki + 1] : "yt";
            List<KnownMusic.Track>? known = null;
            if (knownMode != "none" && path.Length == 11 && !File.Exists(path))
            {
                try { known = KnownMusic.FromWatch(InnerTube.Instance.WatchAsync(path).GetAwaiter().GetResult(), withDescription: knownMode == "all"); }
                catch (Exception ex) { Paths.Log("shazam-test watch info: " + ex.Message); }
                Paths.Log($"shazam-test known ({knownMode}): {(known is { Count: > 0 } ? string.Join("; ", known.Select(k => k.Display)) : "none")}");
            }
            if (fullMode)
            {
                // the "All tracks in video" button, for measuring against videos whose music is named
                var all = ShazamEngine.ScanFullVideoAsync(mediaUrl, dur, null, tr =>
                    Paths.Log($"shazam-full HIT [{tr.FirstSeenSec:F0}s..{tr.LastSeenSec:F0}s]: {tr.Artist} — {tr.Title}"), default, known).GetAwaiter().GetResult();
                foreach (var tr in all) Paths.Log($"shazam-full FINAL [{tr.FirstSeenSec:F0}s..{tr.LastSeenSec:F0}s]: {tr.Artist} — {tr.Title}");
                Paths.Log($"shazam-full DONE: count={all.Count}");
                return all.Count > 0 ? 0 : 2;
            }
            if (windowMode)
            {
                var tracks = ShazamEngine.ScanWindowAroundAsync(mediaUrl, sec, dur, null, tr =>
                {
                    Paths.Log($"shazam-window HIT [{tr.FirstSeenSec:F0}s..{tr.LastSeenSec:F0}s]: {tr.Artist} — {tr.Title} ({tr.Album ?? "-"} · {tr.Year ?? "-"} · {tr.Genre ?? "-"})");
                }, default, known).GetAwaiter().GetResult();
                Paths.Log($"shazam-window DONE: count={tracks.Count}");
                return tracks.Count > 0 ? 0 : 2;
            }
            var hit = ShazamEngine.RecognizeMomentAsync(mediaUrl, sec, dur, default, known).GetAwaiter().GetResult();
            Paths.Log(hit != null ? $"shazam-test OK @{sec:F1}s: {hit.Artist} — {hit.Title} ({hit.Album ?? "-"} · {hit.Year ?? "-"} · {hit.Genre ?? "-"})" : $"shazam-test NONE @{sec:F1}s");
            return hit != null ? 0 : 2;
        }
        if (args.Contains("--test-drag-source"))
        {
            int idx = Array.IndexOf(args, "--test-drag-source");
            string? path = idx + 1 < args.Length ? args[idx + 1] : null;
            return FileDragSource.SelfTest(path);
        }
        Mute = args.Contains("--mute");
        NoActivate = args.Contains("--noactivate");
        Bench = args.Contains("--bench");
        // --test: for scripted checks while the user works. Silent, never takes focus or input, stays behind other windows.
        Test = args.Contains("--test");
        // --test-ui-clip <videoId> <out prefix>: the piece panel drawn off screen (no taskbar button, no focus, no sound),
        // frames written as BMP, one piece downloaded through the panel, then the process exits
        int uiClip = Array.IndexOf(args, "--test-ui-clip");
        // --test-seek <videoId> <start s> [keys]: plays off screen and muted, then presses the arrows like a person and logs
        // where the position and the picture really go (keys: L/R letters, one every 600 ms; default "LRRLLL")
        int seekTest = Array.IndexOf(args, "--test-seek");
        if (seekTest >= 0) { uiClip = uiClip >= 0 ? uiClip : -2; }
        // --test-tabs-stress <id,id,id> [rounds]: tabs with a player, see TabStress
        int tabStress = Array.IndexOf(args, "--test-tabs-stress");
        bool offScreen = uiClip >= 0 || seekTest >= 0 || tabStress >= 0;
        if (offScreen) Test = true;
        if (tabStress >= 0 && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FLUX_DATA_DIR")))
        {
            Console.Error.WriteLine("--test-tabs-stress needs FLUX_DATA_DIR: it writes history and settings, not to be mixed with the user's");
            Environment.Exit(251);
        }
        if (Test) Mute = NoActivate = true;
        if (tabStress >= 0) { Mute = false; MpvPlayer.NullAudio = true; } // the real mute logic, without a sound device

        W.SetPreferredAppMode(2); // dark menus
        var inst = W.GetModuleHandleW(0);
        _arrow = W.LoadCursorW(0, 32512);
        _hand = W.LoadCursorW(0, 32649);
        _ibeam = W.LoadCursorW(0, 32513);
        fixed (char* cls = "FluxTubeMain")
        fixed (char* vcls = "FluxVideoHost")
        {
            var wc = new W.WNDCLASSEXW
            {
                cbSize = (uint)sizeof(W.WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = inst, hCursor = _arrow, lpszClassName = cls,
                // 32512 is where the build puts the application icon
                hIcon = W.LoadIconW(inst, 32512), hIconSm = W.LoadImageById(inst, 32512, 1, 0, 0, 0x0040 | 0x8000),
            };
            W.RegisterClassExW(&wc);
            var vc = new W.WNDCLASSEXW { cbSize = (uint)sizeof(W.WNDCLASSEXW), lpfnWndProc = &VideoHost.Proc, hInstance = inst, hCursor = _arrow, lpszClassName = vcls,
                hbrBackground = W.CreateSolidBrush(0) };
            W.RegisterClassExW(&vc);
        }
        Suggest.Register();
        Themes.Load();

        var s = AppSettings.Current;
        var sys = W.GetDpiForSystem() / 96f;
        Hwnd = W.CreateWindowExW(offScreen ? 0x00000080u | 0x08000000u /*TOOLWINDOW|NOACTIVATE*/ : 0, "FluxTubeMain", "FluxTube", W.WS_OVERLAPPEDWINDOW | W.WS_CLIPCHILDREN,
            offScreen ? -32000 : unchecked((int)0x80000000), offScreen ? -32000 : unchecked((int)0x80000000),
            offScreen ? 1280 : (int)(s.WindowWidth * sys), offScreen ? 820 : (int)(s.WindowHeight * sys), 0, 0, inst, 0);
        FrameColors();
        Themes.Changed += () => { FrameColors(); Edit.RepaintAll(); Shell.PushPlayerState(); };
        Themes.LiveChromeChanged += () => { FrameColors(); Shell.PushPlayerAccent(); };

        // the system caption is replaced by our own top bar: apply the new frame now
        W.SetWindowPos(Hwnd, 0, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOZORDER | W.SWP_NOACTIVATE | W.SWP_FRAMECHANGED);
        VideoHwnd = W.CreateWindowExW(0, "FluxVideoHost", null, W.WS_CHILD | W.WS_CLIPCHILDREN | W.WS_CLIPSIBLINGS, 0, 0, 16, 9, Hwnd, 0, inst, 0);
        PreviewPlayer.RegisterAndCreate(Hwnd);

        Gfx.Init(Hwnd);
        DropTarget.InitOle();
        DropTarget.Attach(Hwnd);
        DropTarget.Attach(VideoHwnd);
        W.AddClipboardFormatListener(Hwnd);
        UiThread.Post = a => Post(a);
        Shell.Init(args);
        if (!Test) After(2400, () => ThreadPool.QueueUserWorkItem(_ => LinkRouter.RegisterProtocolAndRouter()));

        if (Test)
        {
            W.EnableWindow(Hwnd, 0);
            W.SetWindowPos(Hwnd, 1 /*HWND_BOTTOM*/, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOACTIVATE);
        }
        W.ShowWindow(Hwnd, NoActivate ? W.SW_SHOWNOACTIVATE : W.SW_SHOW);
        if (Test) W.SetWindowPos(Hwnd, 1, 0, 0, 0, 0, W.SWP_NOMOVE | W.SWP_NOSIZE | W.SWP_NOACTIVATE);
        W.SetTimer(Hwnd, 1, 500, 0);
        if (uiClip >= 0 && uiClip + 2 < args.Length) TestUiClip(args[uiClip + 1], args[uiClip + 2]);
        if (tabStress >= 0 && tabStress + 1 < args.Length)
            TabStress.Run(args[tabStress + 1], tabStress + 2 < args.Length && int.TryParse(args[tabStress + 2], out var rounds) ? rounds : 2,
                tabStress + 3 < args.Length ? args[tabStress + 3] : "all");
        if (seekTest >= 0 && seekTest + 2 < args.Length) TestSeek(args[seekTest + 1], double.Parse(args[seekTest + 2], System.Globalization.CultureInfo.InvariantCulture), seekTest + 3 < args.Length && !args[seekTest + 3].StartsWith("--") ? args[seekTest + 3] : "LRRLLL");

        try
        {
            W.MSG msg;
            while (true)
            {
                if (_animating && !Gfx.Occluded && !W.IsIconic(Hwnd) && !Shell.IsFullscreenIdle)
                {
                    // Drain all queued high-polling-rate mouse/wheel messages first so scrolling never starves rendering
                    bool quit = false;
                    while (W.PeekMessageW(&msg, 0, 0, 0, 1 /*PM_REMOVE*/))
                    {
                        if (msg.message == 0x0012 /*WM_QUIT*/) { quit = true; break; }
                        DispatchAppMessage(ref msg);
                    }
                    if (quit) break;
                    if (_animating && !Gfx.Occluded && !W.IsIconic(Hwnd))
                    {
                        // Adaptive pacing. Ambient animation (snow, garlands, glows) never stops, so without a cap the whole UI was
                        // redrawn at the monitor's full 144/240 Hz forever, even with nobody touching it.
                        //   - touching it (mouse, wheel, keys within the last 2 s, or a button held): full native refresh rate
                        //   - focused but idle: 60 fps
                        //   - in the background with active video: 1 fps (0% D2D/shader contention with 99%-GPU games & mpv on Monitor 2)
                        //   - in the background otherwise: 30 fps, or 60 fps while the audio stage (music visualiser) is playing
                        long nowMs = Environment.TickCount64;
                        bool interacting = Bench || UI.Down || (nowMs - UI.LastInput <= 2000);
                        bool foreground = IsForeground;
                        if (!interacting)
                        {
                            var mp = MpvPlayer.Instance;
                            bool stageLive = AppSettings.Current.AudioOnlyMode && mp.HasMedia && !mp.Paused;
                            bool bgVideoLive = !foreground && mp.HasActiveVideo && !mp.Paused && !stageLive;
                            // Focused, nobody touching it, a video playing: the eye is on the video (its own window, own
                            // swapchain), and the only thing left to animate is decoration (snow, garland, glow). At 60 fps
                            // that cost 40% of a core on the UI thread for the whole length of every video (measured).
                            bool fgVideoIdle = foreground && !stageLive && mp.HasActiveVideo && !mp.Paused;
                            int minGap = fgVideoIdle ? 33 : (foreground || stageLive ? 15 : (bgVideoLive ? 1000 : 32));
                            long sinceLast = nowMs - _lastPresentedAt;
                            if (sinceLast < minGap)
                            {
                                Thread.Sleep(Math.Clamp((int)(minGap - sinceLast), 1, 12));
                                continue; // re-check PeekMessageW so any mouse/wheel event wakes immediately at 0ms latency!
                            }
                        }
                        Gfx.BackgroundPresent = !foreground && !interacting;
                        _animating = false;
                        _lastPresentedAt = Environment.TickCount64;
                        Frame();
                        W.ValidateRect(Hwnd, null);
                        if (UI.TakeAnimate())
                        {
                            if (Gfx.Occluded)
                            {
                                if (!_occludedTimer) { _occludedTimer = true; W.SetTimer(Hwnd, 3, 250, 0); }
                            }
                            else _animating = true;
                        }
                    }
                    continue;
                }
                int r = W.GetMessageW(&msg, 0, 0, 0);
                if (r <= 0) break;
                DispatchAppMessage(ref msg);
            }
            return 0;
        }
        finally
        {
            W.RemoveClipboardFormatListener(Hwnd);
            DropTarget.ShutdownOle();
        }
    }

    /// <summary>The window frame (resize border, snap preview) in the theme's colours.</summary>
    private static void FrameColors()
    {
        if (Hwnd == 0) return;
        int dark = Th.Light ? 0 : 1;
        W.DwmSetWindowAttribute(Hwnd, 20, &dark, 4);
        int corner = 2; // DWMWCP_ROUND (native Windows 11 rounded corners & smooth Aero Snap)
        W.DwmSetWindowAttribute(Hwnd, 33, &corner, 4);
        var bg = Th.Bg;
        uint caption = W.Rgb((byte)(bg >> 16), (byte)(bg >> 8), (byte)bg);
        W.DwmSetWindowAttribute(Hwnd, 35, &caption, 4);
        var borderCol = Gfx.Mix(Th.Bg, Th.Ink, Th.Light ? 0.14f : 0.12f);
        uint border = W.Rgb((byte)(borderCol >> 16), (byte)(borderCol >> 8), (byte)borderCol);
        W.DwmSetWindowAttribute(Hwnd, 34, &border, 4);
        var margins = new W.MARGINS { L = 0, R = 0, T = 0, B = 1 };
        W.DwmExtendFrameIntoClientArea(Hwnd, &margins);
    }

    private static long _lastTrimTick;
    public static void TrimProcessMemory(bool aggressive)
    {
        long now = Environment.TickCount64;
        if (!aggressive && now - Interlocked.Read(ref _lastTrimTick) < 25_000) return;
        Interlocked.Exchange(ref _lastTrimTick, now);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, aggressive ? GCCollectionMode.Aggressive : GCCollectionMode.Optimized, blocking: aggressive, compacting: aggressive);
                if (aggressive)
                {
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
                var proc = W.GetCurrentProcess();
                W.SetProcessWorkingSetSize(proc, -1, -1);
                if (aggressive) W.K32EmptyWorkingSet(proc);
            }
            catch { }
        });
    }

    /// <summary>A list did not load further: try again in 4 s, then 8, 16, 32 and every 64 s, and make sure a frame comes to do it.</summary>
    public static long RetrySoon(ref int fails)
    {
        int ms = 4000 << Math.Min(fails++, 4);
        After(ms + 100, Invalidate);
        return UI.Now + ms;
    }

    /// <summary>Work on the UI thread longer than this is written to the log: "it stutters" must be answerable from it.</summary>
    private static double SlowMs => Test ? 40 : 150;

    private static void Frame()
    {
        if (_inFrame || W.IsIconic(Hwnd) || Shell.IsFullscreenIdle) return;
        _inFrame = true;
        try
        {
            var t0 = Stopwatch.GetTimestamp();
            var gc0 = GC.GetTotalPauseDuration();
            var now = Environment.TickCount64;
            UI.Dt = _lastFrameTs == 0 ? 1.0 / 120.0 : Math.Clamp(Stopwatch.GetElapsedTime(_lastFrameTs, t0).TotalSeconds, 0.0005, 0.05);
            UI.Now = now;
            _lastFrameTs = t0;

            int up0 = Images.Uploaded, tx0 = Gfx.TextCreated;
            Gfx.ProbeStart();
            Images.Upload();
            Gfx.Probe("images");
            var upMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Themes.Tick();
            Gfx.Probe("theme");
            Gfx.Begin(Th.Bg);
            Gfx.Probe("begin");
            UI.BeginFrame();
            Shell.Draw();
            Gfx.Probe("chrome");
            Sel.EndFrame();
            UI.EndFrame();
            var drawMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds - upMs;
            if (!Gfx.End()) UI.Animate();
            Gfx.Probe("present");
            if (!_firstFrameLogged)
            {
                _firstFrameLogged = true;
                StartupFirstFrameMs = Stopwatch.GetElapsedTime(LaunchTimestamp).TotalMilliseconds;
                var startupMs = StartupFirstFrameMs;
                ThreadPool.QueueUserWorkItem(_ => Paths.Log($"startup: frame #1 on screen in {startupMs:0.0} ms"));
                // Immediately warm main MpvPlayer on a background worker right after Frame #1 paints (0 ms UI stall, 0 ms first-click wait!)
                _ = Shell.WarmPlayer();
            }
            // build + flush: everything the CPU does for a frame; waiting for vsync is not included
            LastFrameMs = upMs + drawMs + Gfx.FlushMs;
            if (Bench)
            {
                _frameMs.Add(LastFrameMs);
                _sumDraw += drawMs; _sumFlush += Gfx.FlushMs; _sumUp += upMs;
                if (LastFrameMs > 8) Paths.Log($"slow frame {LastFrameMs:0.0} ms: upload {upMs:0.0} ({Images.Uploaded - up0} img) draw {drawMs:0.0} ({Gfx.TextCreated - tx0} new text) flush {Gfx.FlushMs:0.0}");
            }
            Shell.AfterFrame();
            Gfx.Probe("video window");
            var allMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!Bench && allMs > SlowMs) Paths.Log($"slow frame {allMs:0} ms on {Shell.Current?.GetType().Name}: {Gfx.SlowestPart}; upload {upMs:0} ({Images.Uploaded - up0} img) draw {drawMs:0} ({Gfx.TextCreated - tx0} new text) flush {Gfx.FlushMs:0}, gc {(GC.GetTotalPauseDuration() - gc0).TotalMilliseconds:0} ms");
        }
        catch (Exception e)
        {
            Paths.Log("frame: " + e);
            // the click that led here is spent: left armed it would fire again on every following frame
            UI.EndFrame();
            UI.Modal = null;
            try { Gfx.End(); } catch { }
        }
        finally { _inFrame = false; }
    }

    public static string BenchReport()
    {
        if (_frameMs.Count == 0) return "no frames";
        var a = _frameMs.ToArray();
        Array.Sort(a);
        return $"frames={a.Length} cpu ms p50={a[a.Length / 2]:0.00} p95={a[(int)(a.Length * 0.95)]:0.00} p99={a[(int)(a.Length * 0.99)]:0.00} max={a[^1]:0.00} | avg upload={_sumUp / a.Length:0.00} draw={_sumDraw / a.Length:0.00} (text {Gfx.TextDrawMs / a.Length:0.00} in {Gfx.TextDraws / a.Length} calls) flush={_sumFlush / a.Length:0.00}";
    }

    private static double _sumDraw, _sumFlush, _sumUp;
    private static int _lastMouseRawX = int.MinValue, _lastMouseRawY = int.MinValue;
    public static void ResetBench() { _frameMs.Clear(); _sumDraw = _sumFlush = _sumUp = 0; Gfx.TextDrawMs = 0; Gfx.TextDraws = 0; }

    public static void SyncCursorFromScreen()
    {
        if (Hwnd == 0) return;
        W.POINT pt;
        if (W.GetCursorPos(&pt) && W.ScreenToClient(Hwnd, &pt))
        {
            _lastMouseRawX = pt.X;
            _lastMouseRawY = pt.Y;
            float sc = MathF.Max(0.5f, Gfx.Scale);
            UI.MX = pt.X / sc;
            UI.MY = pt.Y / sc;
        }
    }

    private static bool UpdateMouse(nint l)
    {
        int rx = W.LoWord(l), ry = W.HiWord(l);
        UI.LastInput = Environment.TickCount64;
        if (rx == _lastMouseRawX && ry == _lastMouseRawY) return false;
        _lastMouseRawX = rx; _lastMouseRawY = ry;
        UI.MX = rx / Gfx.Scale;
        UI.MY = ry / Gfx.Scale;
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint h, uint m, nuint w, nint l)
    {
        try
        {
            switch (m)
            {
                case W.WM_PAINT:
                    _animating = false;
                    Gfx.BackgroundPresent = !IsForeground && (Environment.TickCount64 - UI.LastInput > 2000);
                    Frame();
                    W.ValidateRect(h, null);
                    if (UI.TakeAnimate())
                    {
                        if (Gfx.Occluded)
                        {
                            // Window is occluded (covered/locked): Present(1,0) does not wait for VSync, so pause spin!
                            if (!_occludedTimer) { _occludedTimer = true; W.SetTimer(h, 3, 250, 0); }
                        }
                        else _animating = true;
                    }
                    return 0;
                case W.WM_ERASEBKGND:
                    return 1;
                case W.WM_NCCALCSIZE:
                    if (w != 0)
                    {
                        // no system caption or borders: the whole window is ours. Maximized windows hang over the screen
                        // edge by the frame thickness, so that much is cut off again.
                        if (W.IsZoomed(h) && !Shell.IsFullscreen)
                        {
                            var rc = (W.RECT*)l;
                            var dpi = W.GetDpiForWindow(h);
                            int fx = W.GetSystemMetricsForDpi(32, dpi) + W.GetSystemMetricsForDpi(92, dpi), fy = W.GetSystemMetricsForDpi(33, dpi) + W.GetSystemMetricsForDpi(92, dpi);
                            rc->L += fx; rc->R -= fx; rc->T += fy; rc->B -= fy;
                        }
                        return 0;
                    }
                    break;
                case W.WM_NCHITTEST:
                {
                    if (Shell.IsFullscreen) return 1;
                    var p = new W.POINT { X = W.LoWord(l), Y = W.HiWord(l) };
                    W.ScreenToClient(h, &p);
                    W.RECT rc;
                    W.GetClientRect(h, &rc);
                    var sc = W.GetDpiForWindow(h) / 96f;
                    float lx = p.X / Gfx.Scale, ly = p.Y / Gfx.Scale;
                    if (!W.IsZoomed(h))
                    {
                        int b = (int)(6 * sc);
                        bool left = p.X < b, right = p.X >= rc.R - b, top = p.Y < b, bottom = p.Y >= rc.B - b;
                        // Never let the 6px top-right resize edge steal clicks from the close/max/min buttons!
                        bool onTopControl = ly < Shell.TopH && Shell.TopBarControlAt(lx, ly);
                        if (!onTopControl)
                        {
                            if (top && left) return 13;
                            if (top && right) return 14;
                            if (top) return 12;
                        }
                        if (bottom && left) return 16;
                        if (bottom && right) return 17;
                        if (left) return 10;
                        if (right) return 11;
                        if (bottom) return 15;
                    }
                    // the top bar drags the window wherever it has no control of its own
                    if (ly < Shell.TopH && !Shell.TopBarControlAt(lx, ly)) return 2;
                    return 1;
                }
                case W.WM_SIZE:
                    Suggest.Hide();
                    if ((int)w == 1 /*SIZE_MINIMIZED*/)
                    {
                        PreviewPlayer.HideNow();
                        PreviewPlayer.TrimIfIdle(force: true);
                        if (Gfx.DC != null)
                        {
                            Gfx.TrimMemory(minimized: true);
                            Images.TrimMemory(minimized: true);
                            MusicArt.Trim(MpvPlayer.Instance.CurrentVideoId);
                        }
                        var mpv = MpvPlayer.Instance;
                        bool busy = (mpv.HasMedia && (!mpv.Paused || mpv.LosslessSearching || mpv.LosslessDownloadPercent is >= 0 and < 100))
                                 || Pip.Active
                                 || BgPlayers.ActiveCount > 0
                                 || Downloader.Instance.Items.Any(i => i.IsActive);
                        if (!busy) W.SetEcoQoS(true);
                        TrimProcessMemory(aggressive: !busy);
                    }
                    else if (Gfx.DC != null)
                    {
                        W.SetEcoQoS(false);
                        Gfx.Resize();
                        // Synchronous present inside WM_SIZE eliminates black resize gutters completely!
                        Frame();
                        W.ValidateRect(h, null);
                        // This frame usually asks for another one (text past the shaping budget, deferred thumbnail
                        // uploads). Dropping that request left blank text and grey thumbnails after maximize or snap
                        // until the mouse moved.
                        if (UI.TakeAnimate() && !Gfx.Occluded) _animating = true;
                    }
                    return 0;
                case W.WM_DPICHANGED:
                {
                    var rc = (W.RECT*)l;
                    W.SetWindowPos(h, 0, rc->L, rc->T, rc->R - rc->L, rc->B - rc->T, W.SWP_NOZORDER | W.SWP_NOACTIVATE);
                    if (Gfx.DC != null) { Gfx.Resize(); Edit.RepaintAll(); Invalidate(); }
                    return 0;
                }
                case W.WM_GETMINMAXINFO:
                {
                    var mm = (W.MINMAXINFO*)l;
                    var sc = W.GetDpiForWindow(h) / 96f;
                    mm->minTrackSize = new W.POINT { X = (int)(860 * sc), Y = (int)(540 * sc) };
                    return 0;
                }
                case W.WM_MOUSEMOVE:
                    if (!UpdateMouse(l) && _tracking) return 0;
                    if (!_tracking)
                    {
                        var tme = new W.TRACKMOUSEEVENT { cbSize = (uint)sizeof(W.TRACKMOUSEEVENT), dwFlags = 2, hwndTrack = h };
                        W.TrackMouseEvent(&tme);
                        _tracking = true;
                    }
                    if (!_animating) Invalidate();
                    return 0;
                case W.WM_MOUSELEAVE:
                    _tracking = false;
                    _lastMouseRawX = _lastMouseRawY = int.MinValue;
                    if (!UI.Down) { UI.MX = UI.MY = -1; }
                    Invalidate();
                    return 0;
                case W.WM_LBUTTONDOWN:
                case W.WM_LBUTTONDBLCLK:
                    UpdateMouse(l);
                    if (UI.AutoScrollActive) { UI.StopAutoScroll(); Invalidate(); return 0; }
                    W.SetCapture(h);
                    bool inFocusedEdit = Edit.IsPointInFocusedSingleLine(UI.MX, UI.MY);
                    if (!inFocusedEdit && W.GetFocus() != h) W.SetFocus(h);
                    if (!inFocusedEdit) Suggest.Hide();
                    UI.Down = UI.Pressed = true;
                    Invalidate();
                    return 0;
                case W.WM_LBUTTONUP:
                    UpdateMouse(l);
                    UI.Down = false;
                    if (!UI.MiddleDown) W.ReleaseCapture();
                    UI.Released = true;
                    Invalidate();
                    return 0;
                case W.WM_RBUTTONUP:
                    UpdateMouse(l);
                    if (UI.AutoScrollActive) { UI.StopAutoScroll(); Invalidate(); return 0; }
                    UI.RightClicked = true;
                    Invalidate();
                    return 0;
                case W.WM_MBUTTONDOWN:
                    UpdateMouse(l);
                    if (UI.AutoScrollActive) { UI.StopAutoScroll(); Invalidate(); return 0; }
                    W.SetCapture(h);
                    UI.MiddleDown = true;
                    UI.MiddleDownX = UI.MX;
                    UI.MiddleDownY = UI.MY;
                    UI.MiddleDownAt = Environment.TickCount64;
                    After(225, Invalidate);
                    Invalidate();
                    return 0;
                case W.WM_MBUTTONUP:
                    UpdateMouse(l);
                    UI.MiddleDown = false;
                    if (!UI.Down) W.ReleaseCapture();
                    if (UI.AutoScrollActive && UI.AutoScrollHold)
                    {
                        UI.StopAutoScroll();
                    }
                    else if (!UI.AutoScrollActive)
                    {
                        UI.MiddleClicked = true;
                    }
                    UI.LastInput = Environment.TickCount64;
                    Invalidate();
                    return 0;
                case 0x0112 /*WM_SYSCOMMAND*/:
                    // A lone Alt tap (typical after a cancelled Alt+Tab) put the window into menu mode: the next key was
                    // swallowed or opened the system menu. Alt+Space (l = ' ') still works.
                    if (((int)w & 0xFFF0) == 0xF100 && l == 0) return 0;
                    break;
                case W.WM_CAPTURECHANGED:
                case W.WM_CANCELMODE:
                    if (UI.Down || UI.MiddleDown || UI.AutoScrollActive)
                    {
                        UI.Down = UI.MiddleDown = false;
                        UI.CancelActive(); // a press cancelled by Alt+Tab must not fire as a click on the button under the cursor
                        UI.Released = true;
                        UI.StopAutoScroll();
                        Invalidate();
                    }
                    return 0;
                case W.WM_XBUTTONUP:
                {
                    var xb = (int)w >> 16;
                    if (xb == 1) Shell.Back();
                    else if (xb == 2) Shell.Forward();
                    return 1;
                }
                case W.WM_COPYDATA:
                    if (LinkRouter.HandleCopyData(l)) return 1;
                    break;
                case W.WM_CLIPBOARDUPDATE:
                    LinkRouter.OnClipboardUpdated();
                    return 0;
                case W.WM_MOUSEWHEEL:
                {
                    var p = new W.POINT { X = W.LoWord(l), Y = W.HiWord(l) };
                    if (l == 0) W.GetCursorPos(&p);
                    W.ScreenToClient(h, &p);
                    UI.MX = p.X / Gfx.Scale; UI.MY = p.Y / Gfx.Scale;
                    UI.LastInput = Environment.TickCount64;
                    var delta = (short)((w >> 16) & 0xFFFF) / 120f;
                    if (W.KeyDown(W.VK_CONTROL))
                    {
                        if (Shell.OverVideo(UI.MX, UI.MY)) Loupe.AdjustZoom(delta > 0 ? 0.4f : -0.4f);
                        else Shell.AdjustZoom(delta > 0 ? 0.05f : -0.05f);
                        return 0;
                    }
                    if (W.KeyDown(W.VK_SHIFT) && AppSettings.Current.ShiftWheelFrameStep && Shell.OverVideo(UI.MX, UI.MY))
                    {
                        Shell.StepVideoFrame(delta);
                        return 0;
                    }
                    var wheelAct = AppSettings.Current.EffectiveVideoWheelAction;
                    if (Shell.OverMusicStage(UI.MX, UI.MY) && !Shell.AnyModalOpen && wheelAct != "scroll")
                    {
                        if (wheelAct == "volume")
                        {
                            // muted counts from the real level: scrolling up to unmute used to set 5% and save it
                            int curVol = (int)Math.Round(MpvPlayer.Instance.Volume);
                            if (MpvPlayer.Instance.Muted && delta > 0) Shell.SetMusicVolume(curVol);
                            else Shell.SetMusicVolume(curVol + (delta > 0 ? 5 : -5));
                        }
                        else if (wheelAct == "speed")
                            Shell.AdjustMainSpeed(delta);
                        Invalidate();
                    }
                    else if (Shell.OverVideo(UI.MX, UI.MY) && !Shell.AnyModalOpen)
                    {
                        if (wheelAct == "volume")
                        {
                            if (!Pip.Active && Shell.Current is FluxTube.Pages.ShortsPage spVol) spVol.AdjustVolume(delta > 0 ? 5 : -5);
                            else Shell.AdjustMainVolume(delta > 0 ? 5 : -5);
                        }
                        else if (wheelAct == "speed")
                            Shell.AdjustMainSpeed(delta);
                        else if (!Pip.Active && Shell.Current is FluxTube.Pages.ShortsPage sp)
                            sp.Step(delta > 0 ? -1 : 1);
                        else if (!Pip.Active && !Shell.IsFullscreen && Shell.Current is FluxTube.Pages.WatchPage wp)
                        {
                            UI.ScrollBy(wp.MainScroll, -delta * 110f);
                            Invalidate();
                        }
                        else { UI.Wheel += delta; Invalidate(); }
                    }
                    else { UI.Wheel += delta; Invalidate(); }
                    return 0;
                }
                case W.WM_KEYDOWN:
                case W.WM_SYSKEYDOWN:
                    UI.LastInput = Environment.TickCount64;
                    if ((int)w == W.VK_CONTROL) Loupe.Poll();
                    if ((int)w == W.VK_SPACE && !W.KeyDown(W.VK_CONTROL) && !W.KeyDown(W.VK_MENU))
                    {
                        bool repeat = (l.ToInt64() & (1L << 30)) != 0;
                        if (Shell.SpaceDown(repeat)) return 0;
                    }
                    // A held key repeats: F flipped fullscreen back and forth, Esc left fullscreen and then closed the page,
                    // M and K toggled many times. These act once per press.
                    if ((l.ToInt64() & (1L << 30)) != 0 && (int)w is W.VK_ESCAPE or 'F' or 'M' or 'K' or 'T' or 'C' or W.VK_RETURN) return 0;
                    if (Shell.Key((int)w, W.KeyDown(W.VK_CONTROL), W.KeyDown(W.VK_MENU))) return 0;
                    break;
                case W.WM_KEYUP:
                case W.WM_SYSKEYUP:
                    if ((int)w == W.VK_CONTROL) Loupe.Poll();
                    if ((int)w == W.VK_SPACE && Shell.SpaceUp()) return 0;
                    break;
                case W.WM_COMMAND:
                    if (((int)w >> 16) == 0x0300) Edit.OnCommand(l);
                    return 0;
                case W.WM_CTLCOLOREDIT:
                {
                    var b = Edit.CtlColor((nint)w, l);
                    if (b != 0) return b;
                    break;
                }
                case W.WM_SETCURSOR:
                    if (!Test && !W.IsWindowEnabled(h)) W.EnableWindow(h, 1);
                    if (W.LoWord(l) == 1 && (nint)w == h)
                    {
                        W.SetCursor(UI.WantHand ? _hand : Sel.WantIBeam ? _ibeam : _arrow);
                        return 1;
                    }
                    break;
                case WM_POST:
                    while (_posts.TryDequeue(out var a))
                    {
                        long p0 = Stopwatch.GetTimestamp();
                        try { a(); }
                        catch (Exception e) { Paths.LogError("UI.Post", "callback threw", e); }
                        var pms = Stopwatch.GetElapsedTime(p0).TotalMilliseconds;
                        if (pms > SlowMs) Paths.Log($"slow callback {a.Method.DeclaringType?.Name}.{a.Method.Name} took {pms:0} ms");
                    }
                    Invalidate();
                    return 0;
                case WM_WAKE:
                    _wakePending = false;
                    Invalidate();
                    return 0;
                case W.WM_TIMER:
                    if (w == 1) Shell.Tick();
                    else if (w == 2)
                    {
                        var now = Environment.TickCount64;
                        bool fired = false;
                        for (int i = _timers.Count - 1; i >= 0; i--)
                        {
                            if (_timers[i].Due > now) continue;
                            var act = _timers[i].Act;
                            _timers.RemoveAt(i);
                            fired = true;
                            try { act(); } catch (Exception e) { Paths.LogError("UI.Timer", "callback threw", e); }
                        }
                        RescheduleAfterTimer();
                        if (fired) Invalidate();
                    }
                    else if (w == 3)
                    {
                        if (!Gfx.TestOccluded())
                        {
                            _occludedTimer = false;
                            W.KillTimer(h, 3);
                            Invalidate();
                        }
                    }
                    else if (w == 4)
                    {
                        // Keep live animations smooth during Win32 modal move/resize loop
                        if (_animating && !Gfx.Occluded && !W.IsIconic(h))
                        {
                            Frame();
                            W.ValidateRect(h, null);
                            if (UI.TakeAnimate()) _animating = true;
                        }
                    }
                    return 0;
                case W.WM_ACTIVATE:
                    if (((int)w & 0xFFFF) == 0) { Suggest.Hide(); Shell.CancelSpace2x(); Loupe.Hide(); PreviewPlayer.HideNow(); }
                    else if (!Test)
                    {
                        if (!W.IsWindowEnabled(h)) W.EnableWindow(h, 1);
                        UI.Down = UI.Pressed = UI.Released = UI.RightClicked = UI.MiddleDown = UI.MiddleClicked = false;
                        UI.BlockInput = false;
                        UI.StopAutoScroll();
                        Invalidate();
                    }
                    break;
                case W.WM_MOVE:
                    Suggest.Hide();
                    break;
                case W.WM_SIZING:
                    Gfx.IsLiveResizing = true;
                    break;
                case W.WM_ENTERSIZEMOVE:
                    // Keep animations running smoothly during modal drag/resize without flashing glass on plain window moves
                    W.SetTimer(h, 4, 16, 0);
                    break;
                case W.WM_EXITSIZEMOVE:
                    W.KillTimer(h, 4);
                    Gfx.IsLiveResizing = false;
                    Edit.RepaintAll();
                    Invalidate();
                    break;
                case W.WM_CLOSE:
                    // who closed the window: a 2-second-old instance vanished twice with no crash report (2026-12-20)
                    Paths.Log($"[DIAG][Session] WM_CLOSE received after {Environment.TickCount64 - _sessionStartMs} ms, foreground={W.GetForegroundWindow() == h}");
                    W.ShowWindow(h, W.SW_HIDE); // gone at once; saving and closing the players takes up to a second or two
                    if (MpvPlayer.Instance.IsReady) MpvPlayer.Instance.Command("set", "mute", "yes");
                    Shell.Shutdown();
                    break;
                case W.WM_DESTROY:
                    W.PostQuitMessage(0);
                    return 0;
            }
        }
        catch (Exception e)
        {
            Paths.Log("wndproc: " + e);
        }
        return W.DefWindowProcW(h, m, w, l);
    }
}

/// <summary>
/// The child window mpv renders into. mpv's own window inside it does not take input,
/// so mouse events land here and are forwarded as mpv commands; keys stay with the main window.
/// </summary>
internal static unsafe class VideoHost
{
    private static bool _tracking;
    private static long _lastMove = Environment.TickCount64, _lastMpvMouseAt;
    private static bool _cursorHidden, _mousePending;
    private static int _lastX = -1, _lastY = -1;

    private static void Cmd(params string[] a) => MpvPlayer.Instance.Command(a);

    private static void FlushPendingMouse()
    {
        if (!_mousePending || _lastX < 0) return;
        _mousePending = false;
        _lastMpvMouseAt = Environment.TickCount64;
        Cmd("mouse", _lastX.ToString(), _lastY.ToString());
    }

    // in the separate window a press on the picture may become a drag of the whole window
    private static int _pipDownX = -1, _pipDownY;
    private static bool _lmbSent;

    private static void StopTimers(nint h)
    {
        if (_tracking)
        {
            _tracking = false;
            W.KillTimer(h, 1);
            W.KillTimer(h, 2);
        }
        _lastX = _lastY = -1;
        _cursorHidden = false;
    }

    // A managed exception that leaves an unmanaged callback ends the process at once. The main WndProc has this guard;
    // this one ran page code (search submit, navigation, player commands) without it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    public static nint Proc(nint h, uint m, nuint w, nint l)
    {
        try { return ProcCore(h, m, w, l); }
        catch (Exception ex) { Paths.LogError("VideoHost.Proc", "wndproc", ex); return W.DefWindowProcW(h, m, w, l); }
    }

    private static nint ProcCore(nint h, uint m, nuint w, nint l)
    {
        switch (m)
        {
            case W.WM_SHOWWINDOW:
                if (w == 0) { StopTimers(h); Loupe.Hide(); }
                return 0;
            case W.WM_MOUSEMOVE:
            {
                int x = W.LoWord(l), y = W.HiWord(l);
                if (x == _lastX && y == _lastY) return 0;
                _lastX = x; _lastY = y;
                var now = Environment.TickCount64;
                _lastMove = now;
                if (W.AsyncKeyDown(W.VK_CONTROL)) Loupe.Poll();
                if (_cursorHidden) { _cursorHidden = false; W.SetCursor(W.LoadCursorW(0, 32512)); }
                if (_pipDownX >= 0 && Math.Abs(x - _pipDownX) + Math.Abs(y - _pipDownY) > 6)
                {
                    _pipDownX = -1;
                    W.ReleaseCapture();
                    W.SendMessageW(Pip.Hwnd, 0x00A1 /*WM_NCLBUTTONDOWN*/, 2 /*HTCAPTION*/, 0);
                    return 0;
                }
                // Zero-lag mouse forwarding (~500Hz coalesce, 6ms trailing flush -> instant cursor tracking)
                if (now - _lastMpvMouseAt >= 2)
                {
                    _mousePending = false;
                    _lastMpvMouseAt = now;
                    Cmd("mouse", x.ToString(), y.ToString());
                }
                else _mousePending = true;
                if (!_tracking)
                {
                    var tme = new W.TRACKMOUSEEVENT { cbSize = (uint)sizeof(W.TRACKMOUSEEVENT), dwFlags = 2, hwndTrack = h };
                    W.TrackMouseEvent(&tme);
                    _tracking = true;
                    W.SetTimer(h, 1, 400, 0);
                    W.SetTimer(h, 2, 6, 0);
                }
                return 0;
            }
            case W.WM_MOUSELEAVE:
            {
                _mousePending = false;
                StopTimers(h);
                Loupe.Poll();
                // (scripted checks post mouse messages without a real pointer, which would read as an instant leave)
                if (!App.Test) Cmd("script-message-to", "fluxosc", "flux-leave"); // the controls hide like on YouTube when the pointer leaves
                return 0;
            }
            case W.WM_TIMER:
                if (!W.IsWindowVisible(h)) { StopTimers(h); return 0; }
                if (w == 2)
                {
                    FlushPendingMouse();
                    Loupe.Poll();
                    return 0;
                }
                if (!_cursorHidden && Environment.TickCount64 - _lastMove > 1600 && !MpvPlayer.Instance.Paused)
                {
                    W.POINT cp; W.RECT vr;
                    if (W.GetCursorPos(&cp) && W.GetWindowRect(h, &vr) && cp.X >= vr.L && cp.X < vr.R && cp.Y >= vr.T && cp.Y < vr.B)
                    {
                        _cursorHidden = true;
                        W.SetCursor(0);
                    }
                    else StopTimers(h);
                }
                return 0;
            case W.WM_SETCURSOR:
                W.SetCursor(_cursorHidden ? 0 : W.LoadCursorW(0, 32512));
                return 1;
            case W.WM_LBUTTONDOWN:
            case W.WM_LBUTTONDBLCLK:
                W.SetCapture(h);
                if (Pip.Active)
                {
                    // the picture itself (not the controls at the bottom or the buttons at the top): wait and see if it is a drag
                    W.RECT rc;
                    W.GetClientRect(h, &rc);
                    int px = W.LoWord(l), py = W.HiWord(l);
                    var s = W.GetDpiForWindow(h) / 96f;
                    if (py > 52 * s && py < rc.B - 72 * s) { _pipDownX = px; _pipDownY = py; return 0; }
                    _lmbSent = true;
                    Cmd("keydown", "MBTN_LEFT");
                    return 0;
                }
                if (W.GetFocus() != App.Hwnd) W.SetFocus(App.Hwnd);
                Suggest.Hide();
                if (Shell.CloseModalOnOutsideClick()) return 0;
                FlushPendingMouse();
                _lmbSent = true;
                Cmd("keydown", "MBTN_LEFT");
                return 0;
            case W.WM_LBUTTONUP:
                W.ReleaseCapture();
                FlushPendingMouse();
                if (_pipDownX >= 0) { _pipDownX = -1; _lmbSent = true; Cmd("keydown", "MBTN_LEFT"); }
                if (_lmbSent) { _lmbSent = false; Cmd("keyup", "MBTN_LEFT"); }
                return 0;
            case W.WM_CAPTURECHANGED:
            case W.WM_CANCELMODE:
                _pipDownX = -1;
                if (_lmbSent) { _lmbSent = false; Cmd("keyup", "MBTN_LEFT"); }
                return 0;
            case W.WM_RBUTTONDOWN:
                if (Shell.CloseModalOnOutsideClick()) return 0;
                Cmd("keydown", "MBTN_RIGHT");
                return 0;
            case W.WM_RBUTTONUP:
                if (Shell.AnyModalOpen) return 0;
                Cmd("keyup", "MBTN_RIGHT");
                return 0;
            case W.WM_MBUTTONUP:
                if (Shell.AnyModalOpen) return 0;
                Cmd("keypress", "MBTN_MID");
                return 0;
            case W.WM_XBUTTONUP:
            {
                var xb = (int)w >> 16;
                if (xb == 1) Shell.Back();
                else if (xb == 2) Shell.Forward();
                return 1;
            }
            case W.WM_MOUSEWHEEL:
            {
                if (Shell.AnyModalOpen) return 0;
                var delta = (short)((w >> 16) & 0xFFFF) / 120f;
                if (W.AsyncKeyDown(W.VK_CONTROL))
                {
                    Loupe.AdjustZoom(delta > 0 ? 0.4f : -0.4f);
                    return 0;
                }
                // Shift + wheel over ANY video (Watch, Fullscreen, PiP, Shorts) -> precision frame-by-frame scrub!
                if (W.AsyncKeyDown(W.VK_SHIFT) && AppSettings.Current.ShiftWheelFrameStep)
                {
                    Shell.StepVideoFrame(delta);
                    return 0;
                }
                // Respect EffectiveVideoWheelAction ("scroll" / "volume" / "speed") across BOTH horizontal videos AND vertical Shorts!
                // Scrolling outside the vertical Shorts video (left/right stage margins) still flips Shorts.
                var wheelAct = AppSettings.Current.EffectiveVideoWheelAction;
                if (wheelAct == "volume")
                {
                    if (!Pip.Active && Shell.Current is FluxTube.Pages.ShortsPage spVol) spVol.AdjustVolume(delta > 0 ? 5 : -5);
                    else Shell.AdjustMainVolume(delta > 0 ? 5 : -5);
                    return 0;
                }
                if (wheelAct == "speed")
                {
                    Shell.AdjustMainSpeed(delta);
                    return 0;
                }
                if (!Pip.Active && Shell.Current is FluxTube.Pages.ShortsPage sp)
                {
                    sp.Step(delta > 0 ? -1 : 1);
                    return 0;
                }
                if (!Pip.Active && !Shell.IsFullscreen)
                {
                    var p = new W.POINT { X = W.LoWord(l), Y = W.HiWord(l) };
                    if (l == 0) W.GetCursorPos(&p);
                    W.ScreenToClient(App.Hwnd, &p);
                    UI.MX = p.X / Gfx.Scale;
                    UI.MY = p.Y / Gfx.Scale;
                    UI.LastInput = Environment.TickCount64;
                    // Scroll WatchPage directly so scrolling over the video child HWND never fails on WM_MOUSELEAVE, clip, or hover drift.
                    if (Shell.Current is FluxTube.Pages.WatchPage wp)
                        UI.ScrollBy(wp.MainScroll, -delta * 110f);
                    else
                        UI.Wheel += delta;
                    App.Invalidate();
                }
                return 0;
            }
            case W.WM_KEYDOWN:
            case W.WM_SYSKEYDOWN:
            case W.WM_KEYUP:
            case W.WM_SYSKEYUP:
                return W.SendMessageW(App.Hwnd, m, w, l);
            case W.WM_ERASEBKGND:
                return 1;
        }
        return W.DefWindowProcW(h, m, w, l);
    }
}
