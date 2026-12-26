using FluxTube.Player;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// Frosted-glass Shazam Music Recognition &amp; Multi-Track Video Tracklist Scanner Modal:
/// - Mode 0: Instant Moment ("Сейчас играет") — recognizes the track at the current playhead in ~1.5s.
/// - Mode 1: ±2.5 Min Window ("Окно ±2.5 мин") — scans [-2:30 .. +2:30] around current playhead to catch every song in a 5-min window.
/// - Mode 2: Full Video Scanner ("Все треки в видео") — scans the entire video/DJ mix/stream and builds a clickable timestamped tracklist.
/// </summary>
public static class ShazamPanel
{
    public static bool Open { get; private set; }
    public static R Rect { get; private set; }

    private static long _openedAt;
    private static int _mode; // 0 = Moment, 1 = ±2.5m Window, 2 = Full Video
    private static bool _scanning;
    private static int _doneProbes, _totalProbes;
    private static double _currentProbeSec;
    private static string _statusText = "";
    private static string _activeVideoId = "";
    private static readonly List<ShazamEngine.RecognizedTrack> _tracks = [];
    private static CancellationTokenSource? _cts;
    private static readonly int _scrollId = UI.Id("shazam:scroll");
    private static float _contentH = 120f;

    public static void Toggle(int initialMode = 0)
    {
        if (Open) Close();
        else Show(initialMode);
    }

    public static void Show(int initialMode = 0)
    {
        var mpv = MpvPlayer.Instance;
        bool hasBg = !mpv.HasMedia && BgPlayers.TryGetActive(out var bgVid0, out _, out _);
        var curVid = mpv.HasMedia
            ? (PlaybackTracker.Instance.Current?.VideoId ?? mpv.CurrentVideoId ?? "")
            : (hasBg ? BgPlayers.TryGetActive(out var bId, out _, out _) ? bId : "" : "");
        if (string.IsNullOrEmpty(curVid) || (!mpv.HasMedia && !hasBg))
        {
            Shell.Toast(L.T("Сначала откройте видео или трек для распознавания музыки", "Open a video or track first to recognize music"), Th.Warn, 2400);
            return;
        }

        AccountMenu.Close();
        Menus.Close();
        SharePanel.Close();
        ClipPanel.Close();
        ThemeCodeEditor.Close();
        AudioStudioPanel.Close();
        AnalyticsPanel.Close();
        LoginModal.Close();
        WhatsNewModal.Close();
        PreviewPlayer.HideNow();

        if (_activeVideoId != curVid)
        {
            CancelScan();
            _tracks.Clear();
            _activeVideoId = curVid;
            _statusText = "";
            UI.ScrollReset(_scrollId);
        }

        Open = true;
        _openedAt = UI.Now;
        Sfx.Tab();
        App.Invalidate();

        if (!_scanning)
            StartScan(initialMode);
    }

    public static void Close()
    {
        if (!Open) return;
        CancelScan();
        Open = false;
        Rect = default;
        Sfx.Back();
        App.Invalidate();
    }

    public static void CancelScan()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        _scanning = false;
        App.Invalidate();
    }

    public static void StartScan(int mode)
    {
        var mpv = MpvPlayer.Instance;
        bool useMain = mpv.HasMedia;
        string mediaUrl = "";
        string vid = "";
        double centerSec = 0, totalDur = 0;

        if (useMain)
        {
            mediaUrl = (!string.IsNullOrWhiteSpace(mpv.CurrentAudioUrl) ? mpv.CurrentAudioUrl : mpv.CurrentUrl) ?? "";
            vid = PlaybackTracker.Instance.Current?.VideoId ?? mpv.CurrentVideoId ?? "";
            centerSec = Math.Max(0, mpv.TimePos);
            totalDur = Math.Max(0, mpv.Duration);
        }
        else if (BgPlayers.TryGetActive(out var bgVid, out var bgPos, out var bgDur))
        {
            vid = bgVid;
            centerSec = Math.Max(0, bgPos);
            totalDur = Math.Max(0, bgDur);
            if (Downloader.Instance.IsDownloaded(bgVid, out var dl) && !string.IsNullOrEmpty(dl?.File))
                mediaUrl = dl.File;
            else if ((QuickStream.TryGet(bgVid) ?? Resolver.Instance.TryGet(bgVid)) is { } ready)
                mediaUrl = ready.Audio ?? ready.Video;
        }

        if (string.IsNullOrEmpty(vid) || (useMain && string.IsNullOrWhiteSpace(mediaUrl)))
        {
            _statusText = L.T("Аудиопоток ещё загружается, попробуйте через секунду…", "Audio stream is still loading, try again in a moment…");
            return;
        }

        CancelScan();
        _mode = mode;
        _activeVideoId = vid;
        if (mode != 0) _tracks.Clear();

        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        _scanning = true;
        _doneProbes = 0;
        _totalProbes = mode == 0 ? 1 : 0;
        _currentProbeSec = centerSec;

        _statusText = mode switch
        {
            1 => L.T($"Сканируем окно ±2.5 мин вокруг {Fmt.Time(centerSec)}…", $"Scanning ±2.5 min window around {Fmt.Time(centerSec)}…"),
            2 => L.T("Сканируем все треки в видео…", "Scanning all tracks in video…"),
            _ => L.T($"Слушаем фрагмент на {Fmt.Time(centerSec)}…", $"Listening at {Fmt.Time(centerSec)}…"),
        };
        UI.Animate();
        App.Invalidate();

        _ = Task.Run(async () =>
        {
            try
            {
                var resolvedUrl = mediaUrl;
                if (string.IsNullOrWhiteSpace(resolvedUrl))
                {
                    var st = await QuickStream.GetAsync(vid).ConfigureAwait(false) ?? await Resolver.Instance.GetAsync(vid).ConfigureAwait(false);
                    resolvedUrl = st?.Audio ?? st?.Video ?? "";
                }
                if (string.IsNullOrWhiteSpace(resolvedUrl))
                {
                    App.Post(() =>
                    {
                        if (_cts != cts) return;
                        _scanning = false;
                        _statusText = L.T("Не удалось получить аудиопоток для анализа", "Could not resolve audio stream for recognition");
                        App.Invalidate();
                    });
                    return;
                }
                mediaUrl = resolvedUrl;
                // what the video itself says about its music (YouTube's Content ID list, the description): names songs Shazam
                // does not have and confirms the ones it hears; the watch page is usually cached already
                List<KnownMusic.Track>? known = null;
                try
                {
                    var wt = InnerTube.Instance.WatchCachedAsync(vid);
                    if (await Task.WhenAny(wt, Task.Delay(2500, ct)).ConfigureAwait(false) == wt && wt.IsCompletedSuccessfully)
                        known = KnownMusic.FromWatch(wt.Result);
                }
                catch (Exception ex) { Paths.Log("shazam panel: watch info: " + ex.Message); }
                if (known is { Count: > 0 }) Paths.Log($"shazam panel: video names {known.Count} song(s): {string.Join("; ", known.Select(k => k.Display))}");
                if (mode == 0)
                {
                    var hit = await ShazamEngine.RecognizeMomentAsync(mediaUrl, centerSec, totalDur, ct, known).ConfigureAwait(false);
                    App.Post(() =>
                    {
                        if (_cts != cts) return;
                        _scanning = false;
                        if (hit != null)
                        {
                            // Prepend or update existing entry
                            _tracks.RemoveAll(t => t.Key == hit.Key && Math.Abs(t.FirstSeenSec - hit.FirstSeenSec) < 30);
                            _tracks.Insert(0, hit);
                            _statusText = hit.KnownFrom == KnownMusic.From.YouTube
                                ? L.T($"По данным YouTube в видео звучит: {hit.Artist} — {hit.Title}", $"YouTube lists this video's music: {hit.Artist} — {hit.Title}")
                                : hit.KnownFrom == KnownMusic.From.Description
                                ? L.T($"Указан в описании видео: {hit.Title}", $"Named in the description: {hit.Title}")
                                : L.T($"Найден трек: {hit.Artist} — {hit.Title}", $"Recognized: {hit.Artist} — {hit.Title}");
                            Sfx.Like();
                        }
                        else
                        {
                            _statusText = L.T("В этот момент музыка не распознана (попробуйте «Окно ±2.5 мин»)", "No song recognized right here (try '±2.5 min Window')");
                        }
                        App.Invalidate();
                    });
                }
                else
                {
                    void OnProgress(int done, int total, double atSec)
                    {
                        App.Post(() =>
                        {
                            if (_cts != cts) return;
                            _doneProbes = done;
                            _totalProbes = total;
                            _currentProbeSec = atSec;
                            _statusText = mode == 1
                                ? L.T($"Окно ±2.5 мин · проверка {Fmt.Time(atSec)} ({done}/{total}) · найдено: {_tracks.Count}",
                                      $"±2.5m window · probing {Fmt.Time(atSec)} ({done}/{total}) · found: {_tracks.Count}")
                                : L.T($"Полный скан видео · {Fmt.Time(atSec)} ({done}/{total}) · найдено: {_tracks.Count}",
                                      $"Full video scan · {Fmt.Time(atSec)} ({done}/{total}) · found: {_tracks.Count}");
                            App.Invalidate();
                        });
                    }

                    void OnFound(ShazamEngine.RecognizedTrack tr)
                    {
                        App.Post(() =>
                        {
                            if (_cts != cts) return;
                            int existingIdx = _tracks.FindIndex(x =>
                                (x.Key == tr.Key || (string.Equals(x.Title, tr.Title, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Artist, tr.Artist, StringComparison.OrdinalIgnoreCase)))
                                && Math.Max(x.FirstSeenSec - tr.LastSeenSec, tr.FirstSeenSec - x.LastSeenSec) <= 65.0);
                            if (existingIdx >= 0)
                            {
                                _tracks[existingIdx] = tr;
                            }
                            else
                            {
                                _tracks.Add(tr);
                                Sfx.Like();
                            }
                            App.Invalidate();
                        });
                    }

                    var all = mode == 1
                        ? await ShazamEngine.ScanWindowAroundAsync(mediaUrl, centerSec, totalDur, OnProgress, OnFound, ct, known).ConfigureAwait(false)
                        : await ShazamEngine.ScanFullVideoAsync(mediaUrl, totalDur, OnProgress, OnFound, ct, known).ConfigureAwait(false);

                    App.Post(() =>
                    {
                        if (_cts != cts) return;
                        _scanning = false;
                        _tracks.Clear();
                        _tracks.AddRange(all);
                        _statusText = _tracks.Count > 0
                            ? L.T($"Готово! Распознано треков: {_tracks.Count}", $"Done! Recognized {_tracks.Count} track(s)")
                            : L.T("Треки в выбранном диапазоне не распознаны", "No tracks recognized in this range");
                        App.Invalidate();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                App.Post(() =>
                {
                    if (_cts == cts) _scanning = false;
                    App.Invalidate();
                });
            }
            catch (Exception ex)
            {
                Paths.Log("shazam panel: " + ex.Message);
                App.Post(() =>
                {
                    if (_cts != cts) return;
                    _scanning = false;
                    _statusText = L.T("Ошибка распознавания: ", "Recognition error: ") + ex.Message;
                    App.Invalidate();
                });
            }
        });
    }

    public static void Draw()
    {
        if (!Open) { Rect = default; return; }

        float t = Math.Clamp((UI.Now - _openedAt) / 240f, 0f, 1f);
        if (t < 1f || _scanning) UI.Animate();
        float inv = 1f - t;
        float ease = 1f - inv * inv * inv * inv;

        float w = Gfx.W, h = Gfx.H;
        Gfx.Fill(new R(0, 0, w, h), Gfx.Fade(0xFF000000, (Th.Light ? 0.26f : 0.54f) * ease));

        float cardW = MathF.Min(590f, w - 40f);
        float cardH = MathF.Min(540f, h - 48f);
        float dy = (1f - ease) * 14f;
        var card = new R(Gfx.Snap((w - cardW) * 0.5f), Gfx.Snap((h - cardH) * 0.5f + dy), cardW, cardH);
        Rect = card;

        // Close when clicking backdrop outside card (consume click so underlying controls are not triggered)
        if (UI.Pressed && !Menus.Open && !card.Contains(UI.MX, UI.MY))
        {
            UI.Pressed = false;
            Close();
            return;
        }

        var savedModal = UI.Modal;
        UI.Modal = card;

        Gfx.Fill(card.Inset(-4), Gfx.Fade(0xFF000000, 0.36f * ease), Gfx.Corner(20));
        Gfx.FillFrosted(card, Th.Panel, Gfx.Corner(16), opacity: 0.96f, border: true);

        float pad = 20f, x = card.X + pad, innerW = card.W - pad * 2f, y = card.Y + 16f;

        // Header: Shazam pulsing cyan-blue emblem + Title + Close
        const uint shazamBlue = 0xFF0088FF;
        const uint shazamCyan = 0xFF00D4FF;
        var badgeR = new R(x, y, 36, 36);
        if (_scanning)
        {
            float pulse = (UI.Now % 1200) / 1200f;
            Gfx.Stroke(badgeR.Inset(-pulse * 8f), Gfx.Fade(shazamCyan, (1f - pulse) * 0.65f), 18 + pulse * 8f, 1.5f);
        }
        Gfx.Fill(badgeR, Gfx.Fade(shazamBlue, 0.22f), 18);
        Gfx.Stroke(badgeR, Gfx.Fade(shazamCyan, 0.55f), 18, 1.2f);
        Gfx.Icon(Th.Headphones, badgeR, 17, shazamCyan);

        Gfx.Draw("FluxShazam", x + 46, y - 1, 18, Th.Text, 700);
        Gfx.Draw(L.T("Движок Shazam Web (sigx WASM + подавление голоса диктора)", "Shazam Web Engine (sigx WASM + voiceover suppression)"), x + 46, y + 20, 12, Th.Sub);

        if (UI.IconButton(UI.Id("shz:close"), new R(card.Right - 46, y + 2, 32, 32), Th.Close, 12, Th.Sub))
        {
            UI.Modal = savedModal;
            Close();
            return;
        }
        y += 48f;

        // 3 Mode Pills Row
        float gap = 8f;
        float btnW = (innerW - gap * 2f) / 3f;
        DrawModeButton(new R(x, y, btnW, 36), 0, L.T("⚡ Сейчас играет", "⚡ Playing Now"), shazamBlue);
        DrawModeButton(new R(x + btnW + gap, y, btnW, 36), 1, L.T("🎯 Окно ±2.5 мин", "🎯 ±2.5m Window"), shazamBlue);
        DrawModeButton(new R(x + (btnW + gap) * 2f, y, btnW, 36), 2, L.T("💿 Все треки видео", "💿 Full Video"), shazamBlue);
        y += 46f;

        // Status & Progress Bar Strip
        var statusBox = new R(x, y, innerW, _scanning && _totalProbes > 1 ? 48f : 38f);
        Gfx.Fill(statusBox, Th.A(0.06f), 10);
        string st = string.IsNullOrEmpty(_statusText) ? L.T("Выберите режим сканирования выше", "Choose a scan mode above") : _statusText;
        float rightStopW = _scanning ? 86f : 0f;
        var stRun = Gfx.Text(st, 12.5f, 500, innerW - 24f - rightStopW, 1);
        Gfx.Draw(stRun, x + 12f, y + 10f, _scanning ? shazamCyan : Th.Text);

        if (_scanning)
        {
            var stopLbl = L.T("Стоп", "Stop");
            var sw = UI.PillWidth(null, stopLbl);
            if (UI.Pill(UI.Id("shz:stop"), statusBox.Right - sw - 8f, y + 5f, 28f, null, stopLbl, out _, Gfx.Fade(Th.Warn, 0.22f), Th.Warn))
            {
                CancelScan();
                _statusText = L.T($"Остановлено · найдено треков: {_tracks.Count}", $"Stopped · found {_tracks.Count} track(s)");
            }
            if (_totalProbes > 1)
            {
                float pct = Math.Clamp(_doneProbes / (float)_totalProbes, 0.03f, 1f);
                UI.Progress(new R(x + 12f, statusBox.Bottom - 9f, innerW - 24f, 4f), pct, Th.A(0.14f), shazamCyan);
            }
        }
        y += statusBox.H + 10f;

        // Scrollable Results List
        var listRect = new R(x, y, innerW, MathF.Max(80f, card.Bottom - y - 16f));
        float sy = UI.BeginScroll(_scrollId, listRect, _contentH);
        float cy = listRect.Y - sy;

        if (_tracks.Count == 0 && !_scanning)
        {
            var emptyTxt = Gfx.Text(
                L.T("Нажмите «Сейчас играет» для текущего момента,\n«Окно ±2.5 мин» для поиска всех треков в 5-минутном окне,\nили «Все треки видео» для полного треклиста микса/подборки.",
                    "Click 'Playing Now' for the current moment,\n'±2.5m Window' to scan 2.5 min back & ahead,\nor 'Full Video' to extract the complete tracklist."),
                13f, 400, innerW - 32f, 4);
            Gfx.Draw(emptyTxt, x + (innerW - emptyTxt.W) * 0.5f, listRect.Y + (listRect.H - emptyTxt.H) * 0.45f, Th.Dim);
            _contentH = 120f;
        }
        else
        {
            const float rowH = 74f;
            for (int i = 0; i < _tracks.Count; i++)
            {
                var tr = _tracks[i];
                var rr = new R(x, cy, innerW, rowH);
                if (rr.Bottom >= listRect.Y - 10f && rr.Y <= listRect.Bottom + 10f)
                {
                    DrawTrackRow(rr, tr, i, shazamCyan);
                }
                cy += rowH + 8f;
            }
            _contentH = MathF.Max(80f, _tracks.Count * (rowH + 8f));
        }

        UI.EndScroll();
        UI.Modal = savedModal;
    }

    private static void DrawModeButton(R r, int modeIdx, string label, uint accent)
    {
        bool active = _mode == modeIdx && (_scanning || _tracks.Count > 0);
        int id = UI.Id("shz:mode:" + modeIdx);
        bool over = UI.Hover(r);
        Gfx.Fill(r, active ? Gfx.Fade(accent, 0.24f) : (over ? Th.A(0.12f) : Th.A(0.07f)), 10);
        Gfx.Stroke(r, active ? Gfx.Fade(accent, 0.72f) : Th.Line, 10, active ? 1.3f : 1f);
        var txt = Gfx.Text(label, 12.5f, active ? 700 : 600, r.W - 12f, 1);
        Gfx.Draw(txt, r.X + (r.W - txt.W) * 0.5f, r.Y + (r.H - txt.H) * 0.5f, active ? (Th.Light ? accent : 0xFF7CE8FF) : Th.Text);
        if (UI.Click(id, r))
            StartScan(modeIdx);
    }

    private static void DrawTrackRow(R r, ShazamEngine.RecognizedTrack tr, int idx, uint accent)
    {
        Gfx.Fill(r, Th.Card, 12);
        Gfx.Stroke(r, Th.Line, 12, 1f);

        // Cover art (56x56)
        var covR = new R(r.X + 9f, r.Y + 9f, 56f, 56f);
        Gfx.Fill(covR, Th.A(0.10f), 8);
        if (!string.IsNullOrEmpty(tr.CoverUrl))
        {
            var img = Images.Get(tr.CoverUrl, 56, 56);
            if (img?.Bmp != null)
                Gfx.ImageRounded(img.Bmp, covR, 8, Images.Alpha(img));
            else
                Gfx.Icon(Th.Headphones, covR, 20, Th.Dim);
        }
        else
        {
            Gfx.Icon(Th.Headphones, covR, 20, Th.Dim);
        }

        // Right-side action buttons: Copy + Open in FluxTube
        float bx = r.Right - 10f;
        var openLbl = L.T("Открыть", "Open");
        float ow = UI.PillWidth(Th.Search, openLbl);
        bx -= ow;
        if (UI.Pill(UI.Id("shz:open:" + idx), bx, r.Y + 21f, 32f, Th.Search, openLbl, out _, Gfx.Fade(accent, 0.20f), Th.Light ? 0xFF0066CC : accent))
        {
            var q = tr.SearchQuery;
            Close();
            Shell.NewTab("search", q, q, activate: true);
        }

        if (tr.FirstSeenSec >= 0 && _activeVideoId.Length == 11)
        {
            // the track's piece of the video: probes are seconds apart, so a margin on both sides to trim in the panel
            bx -= 36f;
            var cutR = new R(bx, r.Y + 21f, 32f, 32f);
            Gfx.Fill(cutR, UI.Hover(cutR) ? Th.A(0.14f) : Th.A(0.07f), 16);
            if (UI.IconButton(UI.Id("shz:cut:" + idx), cutR, "\uE8C6", 13, Th.Sub))
            {
                double dur = MpvPlayer.Instance.HasMedia ? MpvPlayer.Instance.Duration : 0;
                double cutFrom = Math.Max(0, tr.FirstSeenSec - 10), cutTo = tr.LastSeenSec + 25;
                if (dur > 0) cutTo = Math.Min(cutTo, dur);
                string vid = _activeVideoId;
                App.Post(() => ClipPanel.Show(vid, "", tr.SearchQuery, tr.Artist, dur, null, cutFrom, cutTo));
            }
        }
        bx -= 36f;
        var copyR = new R(bx, r.Y + 21f, 32f, 32f);
        Gfx.Fill(copyR, UI.Hover(copyR) ? Th.A(0.14f) : Th.A(0.07f), 16);
        if (UI.IconButton(UI.Id("shz:copy:" + idx), copyR, Th.Copy, 13, Th.Sub))
        {
            W.SetClipboardText(App.Hwnd, tr.SearchQuery);
            Shell.Toast(L.T("Скопировано: ", "Copied: ") + tr.SearchQuery, Th.Good, 1800);
        }

        // Timecode seek pill
        string timeStr = tr.FirstSeenSec < 0 ? "" : tr.LastSeenSec - tr.FirstSeenSec > 20
            ? $"{Fmt.Time(tr.FirstSeenSec)}–{Fmt.Time(tr.LastSeenSec)}"
            : Fmt.Time(tr.FirstSeenSec);
        float tw = tr.FirstSeenSec >= 0 ? UI.PillWidth(null, timeStr) : -6f; // a known song no probe heard has no time
        bx -= tw + 6f;
        if (tr.FirstSeenSec >= 0 && UI.Pill(UI.Id("shz:seek:" + idx), bx, r.Y + 21f, 32f, null, timeStr, out _, Th.A(0.09f), Th.Text))
        {
            MpvPlayer.Instance.SeekAbsolute(tr.FirstSeenSec);
            Shell.Toast(L.T("Перемотка к ", "Seeked to ") + Fmt.Time(tr.FirstSeenSec), accent, 1400);
        }

        // Track Title + Artist + Meta
        float textX = covR.Right + 12f;
        float maxTextW = MathF.Max(80f, bx - textX - 10f);
        var titleRun = Gfx.Text(tr.Title, 14f, 700, maxTextW, 1);
        Gfx.Draw(titleRun, textX, r.Y + 11f, Th.Text);

        var artRun = Gfx.Text(tr.Artist, 12.5f, 600, maxTextW, 1);
        Gfx.Draw(artRun, textX, r.Y + 31f, Th.Sub);

        string? from = tr.KnownFrom switch
        {
            KnownMusic.From.YouTube => tr.FirstSeenSec < 0 ? L.T("есть в видео по данным YouTube, место не услышано", "in the video per YouTube, not heard") : L.T("по данным YouTube", "per YouTube"),
            KnownMusic.From.Description => tr.FirstSeenSec < 0 ? L.T("указан в описании, место не услышано", "named in the description, not heard") : L.T("из описания видео", "from the description"),
            _ => tr.KnownConfirmed ? L.T("услышан и подтверждён описанием", "heard and confirmed by the video") : null,
        };
        string meta = string.Join(" · ", new[] { from, tr.Genre, tr.Album, tr.Year }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (meta.Length > 0)
        {
            var metaRun = Gfx.Text(meta, 11f, 400, maxTextW, 1);
            Gfx.Draw(metaRun, textX, r.Y + 49f, Th.Dim);
        }
    }
}
