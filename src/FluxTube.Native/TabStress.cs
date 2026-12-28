using System.Diagnostics;
using System.Globalization;
using FluxTube.Models;
using FluxTube.Player;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// --test-tabs-stress &lt;id,id,id[,id]&gt; [rounds] [all|switch|place|sound|freed|close]: hidden check of tabs with a player. The window is off screen, the sound goes to mpv's null
/// output, so the real mute and hand-off logic runs in silence. Every switch must leave one sound per tab, the right video in the main
/// player, the position where the tab had got to, and the pause state it had. A second thread measures how long the UI thread is busy.
/// Result: logs/test-tabs.log, exit code = number of failures (0 = all good). Run it with FLUX_DATA_DIR set, away from the user's data.
/// </summary>
internal static class TabStress
{
    private static readonly object LogLock = new();
    private static readonly Stopwatch Sw = Stopwatch.StartNew();
    private static int _fails, _checks;
    private static long _maxStall, _over50, _over100, _ticks;
    private static readonly List<int> _soundMs = [], _pictureMs = [], _goMs = [];
    private static volatile string _phase = "start";
    private static MpvPlayer P => MpvPlayer.Instance;

    private static void Line(string s)
    {
        var l = string.Create(CultureInfo.InvariantCulture, $"{Sw.ElapsedMilliseconds,7} {s}\n");
        lock (LogLock) File.AppendAllText(Path.Combine(Paths.Logs, "test-tabs.log"), l);
    }

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok) _fails++;
        Line((ok ? "  ok    " : "  FAIL  ") + what);
    }

    private static Task Ui(Action a)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        App.Post(() => { try { a(); tcs.SetResult(); } catch (Exception e) { tcs.SetException(e); } });
        return tcs.Task;
    }

    private static async Task<T> Ui<T>(Func<T> f) { T r = default!; await Ui(() => { r = f(); }); return r; }

    private readonly record struct Snap(string? Main, double Pos, bool Paused, bool Muted, bool Video, int W, bool Ready, int Bg, int BgAudible, string Audible);

    /// <summary>What is heard and seen right now. UI thread.</summary>
    private static Snap Take()
    {
        var heard = new List<string>();
        if (P.HasMedia && !P.Paused && !P.Muted) heard.Add("main:" + P.CurrentVideoId);
        int bg = 0, bgA = 0;
        foreach (var t in Shell.Tabs)
        {
            if (t.Kind != "video" || !BgPlayers.Has(t.PlayKey)) continue;
            bg++;
            if (!BgPlayers.IsPaused(t.PlayKey) && !BgPlayers.IsMuted(t.PlayKey) && !BgPlayers.IsLoading(t.PlayKey)) { bgA++; heard.Add("bg:" + t.Arg); }
        }
        return new(P.CurrentVideoId, P.TimePos, P.Paused, P.Muted, P.VideoEnabled, P.VideoWidth, Shell.VideoReady, bg, bgA, string.Join(' ', heard));
    }

    private static bool NobodyTwice(Snap s) => s.Audible.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x[(x.IndexOf(':') + 1)..]).GroupBy(x => x).All(g => g.Count() == 1);

    /// <summary>Switches to a tab and watches until its sound and picture come from the main player.</summary>
    private static async Task Switch(string id, bool expectPaused = false, bool audioOnly = false, int settleMs = 2500)
    {
        var (bgPos, wasBg) = await Ui(() =>
        {
            var t = Shell.Tabs.First(x => x.Kind == "video" && x.Arg == id);
            var bg = BgPlayers.Has(t.PlayKey);
            return (bg ? BgPlayers.GetTimePos(t.PlayKey) : t.Position, bg && !BgPlayers.IsPaused(t.PlayKey));
        });
        var sw = Stopwatch.StartNew();
        int go = 0;
        await Ui(() => { var s = Stopwatch.StartNew(); Shell.GoTab(Shell.TabIndexOf(id)); go = (int)s.ElapsedMilliseconds; });
        _goMs.Add(go);
        int sound = -1, pic = -1, doubled = 0, silentFor = 0;
        double lastPos = -1;
        long prev = 0;
        Snap s = default;
        while (sw.ElapsedMilliseconds < settleMs || (sound < 0 && !expectPaused && sw.ElapsedMilliseconds < 15000))
        {
            s = await Ui(Take);
            long now = sw.ElapsedMilliseconds;
            bool mainMine = s.Main == id;
            if (mainMine && s.Audible.Contains("main:" + id) && s.Audible.Contains("bg:" + id)) doubled += (int)(now - prev);
            if (!s.Audible.Contains(id) && !expectPaused) silentFor += (int)(now - prev);
            if (sound < 0 && mainMine && !s.Paused && !s.Muted && lastPos >= 0 && s.Pos > lastPos + 0.01) sound = (int)now;
            if (pic < 0 && mainMine && s.Ready && s.W > 0) pic = (int)now;
            lastPos = mainMine ? s.Pos : -1;
            prev = now;
            await Task.Delay(30);
        }
        double want = bgPos + (wasBg ? sw.Elapsed.TotalSeconds : 0);
        Line(string.Create(CultureInfo.InvariantCulture, $"-> {id} [{_phase}] go {go} ms, sound {sound} ms, picture {pic} ms, silent {silentFor} ms, doubled {doubled} ms, pos {s.Pos:0.00} (want {want:0.00}), bg {s.Bg}, heard [{s.Audible}]"));
        if (sound >= 0) _soundMs.Add(sound);
        if (pic >= 0) _pictureMs.Add(pic);
        Check(s.Main == id, "main player has this tab's video");
        Check(s.Paused == expectPaused, expectPaused ? "still paused" : "plays");
        if (!expectPaused) Check(sound >= 0, "sound moves in the main player");
        Check(doubled < 250, $"no double sound of one video ({doubled} ms)");
        Check(!s.Audible.Contains("bg:" + id), "its background player is gone");
        if (wasBg) Check(Math.Abs(s.Pos - want) < 1.5, string.Create(CultureInfo.InvariantCulture, $"position carried over (off by {s.Pos - want:0.00} s)"));
        else if (expectPaused) Check(Math.Abs(s.Pos - bgPos) < 1.0, string.Create(CultureInfo.InvariantCulture, $"paused position kept (off by {s.Pos - bgPos:0.00} s)"));
        if (audioOnly) Check(!s.Video, "audio-only tab decodes no video");
        else Check(s.W > 0 && s.Ready, "picture is there");
    }

    private static string _part = "all"; // the parts do not depend on each other and may run side by side (own FLUX_DATA_DIR each)
    private static bool Part(string p) => _part == "all" || _part == p;

    public static void Run(string ids, int rounds, string part)
    {
        _part = part;
        File.WriteAllText(Path.Combine(Paths.Logs, "test-tabs.log"), "");
        var v = ids.Split(','); // the fourth, if given, must not have been opened before
        new Thread(() =>
        {
            while (true)
            {
                var t = Stopwatch.StartNew();
                using var done = new ManualResetEventSlim();
                App.Post(done.Set);
                done.Wait();
                long ms = t.ElapsedMilliseconds;
                _ticks++;
                if (ms > _maxStall) _maxStall = ms;
                if (ms > 50) { _over50++; Line($"  UI thread busy {ms} ms during: {_phase}"); }
                if (ms > 100) _over100++;
                Thread.Sleep(10);
            }
        }) { IsBackground = true }.Start();
        _ = Task.Run(async () =>
        {
            int code;
            try { await Script(v, rounds); code = Math.Min(_fails, 200); }
            catch (Exception e) { Line("test broke: " + e); code = 250; }
            static string Q(List<int> l) { l.Sort(); return l.Count == 0 ? "none" : $"n={l.Count} p50={l[l.Count / 2]} p90={l[(int)(l.Count * .9)]} max={l[^1]}"; }
            Line($"sound ms: {Q(_soundMs)}");
            Line($"picture ms: {Q(_pictureMs)}");
            Line($"GoTab call ms: {Q(_goMs)}");
            Line($"UI thread: {_ticks} probes, max {_maxStall} ms, over 50 ms {_over50}, over 100 ms {_over100}");
            Line($"checks {_checks}, failures {_fails}");
            Environment.Exit(code);
        });
    }

    private static string Res()
    {
        using var p = Process.GetCurrentProcess();
        return $"threads {p.Threads.Count} handles {p.HandleCount} private {p.PrivateMemorySize64 >> 20} MB";
    }

    private static Task Key(char c) => Ui(() => Shell.Key(c, false, false));

    private static async Task Script(string[] v, int rounds)
    {
        _phase = "open first";
        await Ui(() => Shell.OpenVideo(new VideoItem { VideoId = v[0], Title = v[0] }, "test"));
        await WaitMain(v[0]);
        _phase = "open background tabs";
        var all = v; v = v.Take(3).ToArray();
        foreach (var id in v.Skip(1))
        {
            await Ui(() => Shell.OpenVideoInBgTab(new VideoItem { VideoId = id, Title = id }));
            await Task.Delay(300);
        }
        await Task.Delay(6000);
        var s0 = await Ui(Take);
        Line($"opened: bg {s0.Bg}, heard [{s0.Audible}]");
        Check(s0.BgAudible == v.Length - 1, $"background tabs play ({s0.BgAudible} of {v.Length - 1})");
        Line("resources before: " + Res());

        string pid = v[0], other = v[1];
        if (Part("switch")) await Switching(v, rounds);
        if (Part("place")) await PlaceBugs(pid, other);
        if (Part("sound")) await SoundBugs(all, pid, other);
        if (Part("freed")) await FreedBugs(all, pid, other);
        if (Part("close")) await Closing(pid, other);
        await Finish();
    }

    private static async Task Switching(string[] v, int rounds)
    {
        for (int r = 0; r < rounds; r++)
            for (int i = 1; i <= v.Length; i++) { _phase = $"calm switch, round {r + 1}"; await Switch(v[i % v.Length]); }
        Line("resources after calm rounds: " + Res());

        _phase = "burst";
        Line("burst: 15 switches, 110 ms apart");
        string last = v[0];
        for (int k = 1; k <= 15; k++) { last = v[k % v.Length]; var id = last; await Ui(() => Shell.GoTab(Shell.TabIndexOf(id))); await Task.Delay(110); }
        await Task.Delay(4000);
        await Settled("after the burst", last, v.Length);

        _phase = "home and back";
        await Ui(() => Shell.NewTab("root", "home"));
        await Task.Delay(1500);
        var h = await Ui(Take);
        Line($"on Home: main {h.Main}, heard [{h.Audible}]");
        Check(h.Audible.Contains("main:" + last), "sound goes on while Home is open");
        await Switch(last == v[0] ? v[1] : v[0]);

        _phase = "paused tab";
        var pid = (await Ui(Take)).Main!;
        var other = v.First(x => x != pid);
        await Ui(() => P.SetPause(true));
        await Task.Delay(400);
        await Switch(other);
        Check(!(await Ui(Take)).Audible.Contains(pid), "the paused tab stays silent in the background");
        await Switch(pid, expectPaused: true);
        await Ui(() => P.SetPause(false));
        await Task.Delay(500);

        _phase = "muted by the user";
        await Key('M');
        await Task.Delay(500);
        await Ui(() => Shell.GoTab(Shell.TabIndexOf(other)));
        await Task.Delay(3000);
        var mu = await Ui(Take);
        Line($"muted switch: main {mu.Main} muted {mu.Muted}, heard [{mu.Audible}]");
        Check(mu.Muted && !mu.Audible.Contains("main:"), "mute stays on after a switch");
        await Key('M');
        await Task.Delay(500);
        Check(!(await Ui(Take)).Muted, "M brings the sound back");

        _phase = "audio-only tab";
        await Ui(Shell.ToggleAudioOnlyMode);
        await Task.Delay(1500);
        Check(!(await Ui(Take)).Video, "audio-only turns the picture off");
        await Switch(pid);
        await Switch(other, audioOnly: true);
        await Ui(Shell.ToggleAudioOnlyMode);
        await Task.Delay(2500);
        var vb = await Ui(Take);
        Check(vb.Video && vb.W > 0, "picture returns after audio-only");

    }

    private static async Task Closing(string pid, string other)
    {
        await Ui(() => Shell.GoTab(Shell.TabIndexOf(other)));
        await Task.Delay(1500);
        _phase = "end of a video";
        await Ui(() => P.SeekExact(Math.Max(0, P.Duration - 1.5)));
        await Task.Delay(4500);
        await Switch(pid);

        _phase = "duplicate and close";
        int n0 = await Ui(() => Shell.Tabs.Count);
        await Ui(() => Shell.DuplicateTab(Shell.TabIndexOf(pid)));
        await Task.Delay(120);
        await Ui(() =>
        {
            for (int i = 0; i < Shell.Tabs.Count; i++)
                if (Shell.Tabs[i].Key == Shell.ActiveTabKey) { Shell.CloseTab(i); break; }
        });
        await Task.Delay(3500);
        int n1 = await Ui(() => Shell.Tabs.Count);
        Check(n1 == n0, $"duplicate closed ({n1} tabs, had {n0})");
        var dc = await Ui(Take);
        Line($"after duplicate and close: main {dc.Main}, heard [{dc.Audible}]");
        Check(NobodyTwice(dc), "no video heard twice");

        _phase = "close while loading, reopen";
        for (int k = 0; k < 4; k++)
        {
            await Ui(() => Shell.GoTab(Shell.TabIndexOf(other)));
            await Task.Delay(60);
            await Ui(() => Shell.CloseTab(Shell.TabIndexOf(other)));
            await Task.Delay(60);
            await Ui(Shell.ReopenClosedTab);
            await Task.Delay(k == 3 ? 4500 : 200);
        }
        var cr = await Ui(Take);
        Line($"after close and reopen: main {cr.Main} pos {cr.Pos.ToString("0.0", CultureInfo.InvariantCulture)} paused {cr.Paused} muted {cr.Muted} w {cr.W} ready {cr.Ready} bg {cr.Bg}, heard [{cr.Audible}]");
        Check(cr.Main == other, "the reopened tab owns the main player");
        Check(cr.W > 0 && cr.Ready, "the reopened tab has a picture");
        Check(NobodyTwice(cr), "no video heard twice after reopening");

    }

    private static async Task Finish()
    {
        _phase = "close all";
        await Ui(() => { for (int i = Shell.Tabs.Count - 1; i >= 0; i--) if (i < Shell.Tabs.Count && Shell.Tabs[i].Kind == "video") Shell.CloseTab(i); });
        await Task.Delay(3000);
        var end = await Ui(Take);
        int act = BgPlayers.ActiveCount;
        Line($"closed all: main {end.Main ?? "-"}, heard [{end.Audible}]");
        Check(end.Audible.Length == 0 && end.Bg == 0 && act == 0, $"silence, no background players left (active {act})");
        await Task.Delay(6000);
        Line("resources at the end: " + Res());
    }

    /// <summary>One scenario per bug found in the review of 2026-12-28, so none of them comes back.</summary>
    private static async Task PlaceBugs(string pid, string other)
    {
        _phase = "quality change keeps the place";
        await Go(pid); await Task.Delay(2000);
        await Ui(() => P.SeekExact(600)); await Task.Delay(1500);
        await Go(other); await Task.Delay(1500);
        await Go(pid); await Task.Delay(2000);
        await Ui(() => P.SeekExact(900)); await Task.Delay(1500);
        await Ui(() => Shell.Play(new VideoItem { VideoId = pid, Title = pid }, "tab")); await Task.Delay(3000);
        var q = await Ui(Take);
        Check(q.Pos is > 895 and < 915, $"the same video loaded again stays at its place (at {N(q.Pos)}, was at 900)");

        _phase = "to a background tab, Home and back before it loaded";
        await Ui(() => Shell.NewTab("root", "home")); await Task.Delay(400);
        var homeKey = await Ui(() => Shell.ActiveTabKey);
        int Home() { for (int i = 0; i < Shell.Tabs.Count; i++) if (Shell.Tabs[i].Key == homeKey) return i; return -1; }
        await Go(other); await Task.Delay(2500);
        await Go(pid); await Task.Delay(20);
        await Ui(() => Shell.GoTab(Home())); await Task.Delay(20);
        await Go(pid); await Task.Delay(3500);
        var hb = await Ui(Take);
        Check(hb.Main == pid && !hb.Paused && hb.W > 0 && NobodyTwice(hb) && hb.Audible.Contains("main:" + pid), $"it plays, once, with a picture (main {hb.Main}, paused {hb.Paused}, heard [{hb.Audible}])");
        await Ui(() => Shell.GoTab(Home())); await Task.Delay(800);
        await Ui(() => Shell.OpenVideoInBgTab(new VideoItem { VideoId = pid, Title = pid })); await Task.Delay(2500);
        hb = await Ui(Take);
        Check(NobodyTwice(hb) && hb.Audible.Contains(pid), $"'play in background' for what is playing does not double it (heard [{hb.Audible}])");
        var third = await Ui(() => Shell.Tabs.First(t => t.Kind == "video" && t.Arg != pid && t.Arg != other).Arg);
        await Ui(() => Shell.CloseTab(Shell.TabIndexOf(third)));
        await Ui(() => Shell.GoTab(Home())); await Task.Delay(300);
        await Ui(() => Shell.OpenVideo(new VideoItem { VideoId = third, Title = third }, "test")); await Task.Delay(3000);
        await Ui(() => Shell.OpenRoot("home")); await Task.Delay(700);
        await Ui(() => Shell.OpenVideoInBgTab(new VideoItem { VideoId = third, Title = third })); await Task.Delay(700);
        await Go(other); await Task.Delay(2500);
        hb = await Ui(Take);
        Check(NobodyTwice(hb) && hb.Main == other && hb.Audible.Contains(third), $"started in this tab, sent to the background from Home: it plays on beside the next video (main {hb.Main}, heard [{hb.Audible}])");
        await Ui(() => Shell.CloseTab(Home())); await Task.Delay(500);
        await Go(pid); await Task.Delay(1500);

        _phase = "speed in the background";
        await Ui(() => P.SetSpeed(1.5));
        await Go(other); await Task.Delay(1500);
        var sp = await Ui(() => BgPlayers.SpeedOf(Shell.Tabs[Shell.TabIndexOf(pid)].PlayKey));
        Check(Math.Abs(sp - 1.5) < 0.01, $"a tab sent to the background keeps its speed ({N(sp)}, was 1.5)");
        await Ui(() => P.SetSpeed(1));
        await Go(pid); await Task.Delay(2000);

        foreach (int gap in new[] { 15, 40, 90, 160 })
        {
            _phase = $"there and back within {gap} ms";
            await Go(other); await Task.Delay(gap);
            await Go(pid); await Task.Delay(2500);
            var a = await Ui(Take);
            Line($"back after {gap} ms: main {a.Main} pos {N(a.Pos)} paused {a.Paused}, heard [{a.Audible}]");
            Check(a.Main == pid && !a.Paused && !a.Muted && NobodyTwice(a), $"there and back in {gap} ms: plays, once, from the main player");
            await Ui(() => P.SetPause(false)); await Task.Delay(300);
        }

        _phase = "two tabs with one video";
        await Ui(() => Shell.DuplicateTab(Shell.TabIndexOf(pid))); await Task.Delay(3000);
        var d = await Ui(Take);
        Line($"duplicated: main {d.Main}, heard [{d.Audible}]");
        Check(NobodyTwice(d), "a duplicated tab does not play the video twice");
        await Ui(() => { for (int i = Shell.Tabs.Count - 1; i >= 0; i--) if (Shell.Tabs[i].Key == Shell.ActiveTabKey) { Shell.CloseTab(i); break; } });
        await Task.Delay(1500);

        _phase = "duplicate the tab left of the active one";
        await Go(other); await Task.Delay(1500);
        await Ui(() =>
        {
            int a = Shell.TabIndexOf(other), b = Shell.TabIndexOf(pid);
            if (b != a - 1) Shell.MoveTab(b, b < a ? a - 1 : a);
            Shell.DuplicateTab(Shell.TabIndexOf(pid));
        });
        await Task.Delay(2500);
        var dl = await Ui(Take);
        var shown = await Ui(() => (Shell.Current as Pages.WatchPage)?.Video.VideoId);
        Check(shown == pid && dl.Main == pid && NobodyTwice(dl), $"the copy is opened and plays (page {shown}, main {dl.Main}, heard [{dl.Audible}])");
        await Ui(() => { for (int i = Shell.Tabs.Count - 1; i >= 0; i--) if (Shell.Tabs[i].Key == Shell.ActiveTabKey) { Shell.CloseTab(i); break; } });
        await Task.Delay(1500);

    }

    private static async Task SoundBugs(string[] v, string pid, string other)
    {
        _phase = "the sound of the video is downloaded";
        await Go(pid); await Task.Delay(2500);
        var wav = Path.Combine(Paths.Data, "test-silence.wav");
        WriteSilence(wav, 900);
        var item = new DownloadItem { Id = -77, VideoId = pid, Url = pid, Title = pid, Quality = "audio", Status = "done", File = wav };
        await Ui(() => Downloader.Instance.TestAdd(item));
        await Ui(() => P.SeekExact(300)); await Task.Delay(1500);
        await Ui(() => Shell.Play(new VideoItem { VideoId = pid, Title = pid }, "tab")); await Task.Delay(3000);
        var s1 = await Ui(Take);
        Check(s1.W > 0 && !await Ui(() => PlaybackTracker.Instance.IsLocal), "watching still plays the video, not the downloaded sound");
        await Ui(Shell.ToggleAudioOnlyMode); await Task.Delay(1000);
        await Ui(() => Shell.Play(new VideoItem { VideoId = pid, Title = pid }, "tab")); await Task.Delay(2500);
        Check(await Ui(() => PlaybackTracker.Instance.IsLocal), "audio-only plays the downloaded sound");
        var s2 = await Ui(Take);
        await Ui(Shell.ToggleAudioOnlyMode); await Task.Delay(4000);
        var s3 = await Ui(Take);
        Check(s3.W > 0 && s3.Ready && !s3.Paused && s3.Pos > s2.Pos && s3.Pos < s2.Pos + 8, $"audio-only off brings the picture back at the same place (w {s3.W}, {N(s2.Pos)} -> {N(s3.Pos)})");
        await Ui(() => PlaybackTracker.Instance.TestGiveUp("test")); await Task.Delay(1500);
        var s4 = await Ui(Take);
        Check(await Ui(() => PlaybackTracker.Instance.IsLocal) && !s4.Paused && Math.Abs(s4.Pos - s3.Pos) < 5, $"no stream at all: the downloaded sound goes on from the same place ({N(s3.Pos)} -> {N(s4.Pos)})");
        await Ui(() => Downloader.Instance.Remove(item, deleteFile: false));

        _phase = "a link with a time";
        await Ui(() => Shell.OpenVideo(new VideoItem { VideoId = pid, Title = pid }, "link", startAt: 420)); await Task.Delay(3500);
        var lt = await Ui(Take);
        Check(lt.Main == pid && lt.Pos is > 418 and < 430, $"a link with a time opens there (at {N(lt.Pos)}, asked for 420)");
        await Ui(() => Shell.OpenVideo(new VideoItem { VideoId = pid, Title = pid }, "link", startAt: 90)); await Task.Delay(2500);
        lt = await Ui(Take);
        Check(lt.Pos is > 88 and < 100, $"also when that video is already playing (at {N(lt.Pos)}, asked for 90)");
        await Ui(() => PlaybackTracker.Instance.Stop()); await Task.Delay(300);
        try { File.Delete(wav); } catch { }
        await Go(other); await Task.Delay(2000);

    }

    private static async Task FreedBugs(string[] v, string pid, string other)
    {
        _phase = "paused in the background, freed, opened";
        await Go(pid); await Task.Delay(2500);
        await Ui(() => P.SetPause(false)); await Task.Delay(300);
        await Go(other); await Task.Delay(7000);
        var key = await Ui(() => Shell.Tabs[Shell.TabIndexOf(pid)].PlayKey);
        await Ui(() => BgPlayers.TogglePause(key)); await Task.Delay(300);
        var at = await Ui(() => BgPlayers.GetTimePos(key));
        await Task.Delay(17500);
        bool freed = await Ui(() => !BgPlayers.Has(key));
        await Go(pid); await Task.Delay(3000);
        var f = await Ui(Take);
        Check(freed && Math.Abs(f.Pos - at) < 4, $"a tab paused in the background opens where it was paused (at {N(f.Pos)}, paused at {N(at)}, freed {freed})");
        await Ui(() => P.SetPause(false)); await Task.Delay(500);

        if (v.Length < 4) return;
        _phase = "left before it loaded";
        var cold = v[3];
        await Go(pid); await Task.Delay(1500);
        await Ui(() => P.SeekExact(1500)); await Task.Delay(1500);
        await Ui(() => { QuickStream.Forget(cold); Shell.OpenInNewTab("video", cold, cold); });
        await Go(cold); await Task.Delay(70);
        await Go(other); await Task.Delay(2500);
        var cp = await Ui(() => Shell.Tabs[Shell.TabIndexOf(cold)].Position);
        Check(cp < 60, $"a tab left before it loaded has no place of another video ({N(cp)} s)");
        await Go(cold); await Task.Delay(5000);
        var c = await Ui(Take);
        Line($"cold tab opened: main {c.Main} pos {N(c.Pos)} paused {c.Paused} w {c.W}");
        Check(c.Main == cold && c.Pos < 60 && c.W > 0, "that tab then opens at its beginning, with a picture");
        await Ui(() => Shell.CloseTab(Shell.TabIndexOf(cold))); await Task.Delay(1000);
        await Go(other); await Task.Delay(2500);
    }

    private static void WriteSilence(string path, int seconds)
    {
        const int rate = 8000;
        using var w = new BinaryWriter(File.Create(path));
        int n = rate * seconds;
        w.Write("RIFF"u8); w.Write(36 + n); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate); w.Write((short)1); w.Write((short)8); w.Write("data"u8); w.Write(n);
        var b = new byte[rate];
        Array.Fill(b, (byte)128);
        for (int i = 0; i < seconds; i++) w.Write(b);
    }

    private static string N(double d) => d.ToString("0.0", CultureInfo.InvariantCulture);
    private static Task Go(string id) => Ui(() => Shell.GoTab(Shell.TabIndexOf(id)));

    private static async Task WaitMain(string id)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 30000)
        {
            var s = await Ui(Take);
            if (s.Main == id && s.Pos > 0.3 && s.W > 0) { Line($"{id} plays after {sw.ElapsedMilliseconds} ms"); return; }
            await Task.Delay(50);
        }
        Check(false, id + " never started");
    }

    private static async Task Settled(string when, string id, int tabs)
    {
        var a = await Ui(Take);
        await Task.Delay(700);
        var b = await Ui(Take);
        Line($"{when}: main {b.Main} pos {b.Pos.ToString("0.0", CultureInfo.InvariantCulture)} paused {b.Paused} muted {b.Muted} w {b.W} ready {b.Ready} bg {b.Bg}, heard [{b.Audible}]");
        Check(b.Main == id, $"{when}: the tab on screen owns the main player");
        Check(!b.Paused && !b.Muted && b.Pos > a.Pos + 0.3, $"{when}: it plays with sound");
        Check(b.W > 0 && b.Ready, $"{when}: picture is there");
        Check(NobodyTwice(b), $"{when}: no video heard twice");
        Check(b.Bg <= tabs - 1, $"{when}: background players {b.Bg}");
    }
}
