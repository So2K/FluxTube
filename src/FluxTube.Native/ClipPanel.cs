using System.Globalization;
using FluxTube.Pages;
using FluxTube.Player;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// "Download a piece": pick a start and an end on the video's timeline (two handles, typed times, "now" buttons or a
/// chapter of a mix) and download only that piece, as audio or video. The piece itself is cut by Downloader.
/// </summary>
public static class ClipPanel
{
    public static bool Open { get; private set; }
    public static R Rect { get; private set; }

    private static string _videoId = "", _url = "", _title = "", _channel = "";
    private static double _dur, _from, _to;
    private static bool _mine; // the main player plays this video: "now" and "listen" work
    private static readonly List<(double Start, double End, string Title)> _chapters = [];
    private static bool _audio = true;
    private static string _quality = "1080";
    private static long _openedAt;
    private static Edit? _fromBox, _toBox;
    private static bool _syncBoxes;
    private static string _error = "";
    private static readonly int _scrollId = UI.Id("clip:scroll");
    private static R _videoPill;

    public const double MinLen = 1.0;

    /// <summary>
    /// Opens the panel for a video. from/to preselect a piece (a chapter, a track Shazam found); otherwise the piece
    /// starts at the playhead (or 0) and lasts up to 3 minutes.
    /// </summary>
    public static void Show(string videoId, string url, string title, string channel, double durationSec,
        IEnumerable<(double Start, string Title)>? chapters, double? from = null, double? to = null)
    {
        AccountMenu.Close();
        Menus.Close();
        SharePanel.Close();
        ShazamPanel.Close();
        AudioStudioPanel.Close();
        AnalyticsPanel.Close();
        WhatsNewModal.Close();
        PreviewPlayer.HideNow();

        _videoId = videoId;
        _url = url.Length > 0 ? url : "https://www.youtube.com/watch?v=" + videoId;
        _title = title;
        _channel = channel;
        _mine = MpvPlayer.Instance.HasMedia && (PlaybackTracker.Instance.Current?.VideoId ?? MpvPlayer.Instance.CurrentVideoId) == videoId;
        _dur = durationSec > 0 ? durationSec : (_mine ? MpvPlayer.Instance.Duration : 0);
        if (!double.IsFinite(_dur) || _dur < MinLen * 2) _dur = 0; // unknown (or too short to pick a piece of)

        _chapters.Clear();
        if (chapters != null)
        {
            var list = chapters.Where(c => c.Start >= 0).OrderBy(c => c.Start).ToList();
            for (int i = 0; i < list.Count; i++)
            {
                double end = i + 1 < list.Count ? list[i + 1].Start : _dur;
                if (end - list[i].Start >= MinLen) _chapters.Add((list[i].Start, end, list[i].Title));
            }
        }

        double now = _mine ? Math.Max(0, MpvPlayer.Instance.TimePos) : 0;
        if (from is { } f && to is { } t && t - f >= MinLen)
        {
            _from = f;
            _to = t;
        }
        else if (_chapters.Count > 0 && _chapters.LastOrDefault(c => c.Start <= now + 0.5) is { Title: not null } cur)
        {
            // in a mix the piece you want is usually the track playing now
            _from = cur.Start;
            _to = cur.End;
        }
        else
        {
            _from = now;
            _to = now + 180;
        }
        Clamp();
        var dq = AppSettings.Current.DownloadQuality;
        _audio = true;
        _quality = dq is "audio" ? "1080" : dq;
        _error = "";
        _syncBoxes = true;
        _openedAt = UI.Now;
        Open = true;
        UI.ScrollReset(_scrollId);
        Sfx.Tab();
        App.Invalidate();
    }

    public static void Close()
    {
        if (!Open) return;
        Open = false;
        Rect = default;
        _fromBox?.Hide();
        _toBox?.Hide();
        Sfx.Back();
        App.Invalidate();
    }

    private static void Clamp()
    {
        if (_dur > 0)
        {
            _from = Math.Clamp(_from, 0, Math.Max(0, _dur - MinLen));
            _to = Math.Clamp(_to, _from + MinLen, _dur);
        }
        else
        {
            _from = Math.Max(0, _from);
            _to = Math.Max(_to, _from + MinLen);
        }
    }

    /// <summary>"1:02:03", "62:03", "3723", "1h2m3s", "2m", "90.5" → seconds; null if it is not a time.</summary>
    public static double? ParseTime(string? s)
    {
        s = (s ?? "").Trim().Replace(',', '.').ToLowerInvariant().Replace("сек", "s").Replace("мин", "m").Replace("ч", "h").Replace("м", "m").Replace("с", "s").Replace("min", "m").Replace("sec", "s");
        if (s.Length == 0) return null;
        if (s.Contains('h') || s.Contains('m') || s.EndsWith('s'))
        {
            double total = 0, num = 0, frac = 0;
            bool any = false, inFrac = false;
            foreach (var c in s)
            {
                if (char.IsAsciiDigit(c)) { if (inFrac) { frac /= 10; num += (c - '0') * frac; } else num = num * 10 + (c - '0'); any = true; }
                else if (c == '.') { inFrac = true; frac = 1; }
                else if (c is 'h' or 'm' or 's') { total += num * (c == 'h' ? 3600 : c == 'm' ? 60 : 1); num = 0; inFrac = false; }
                else if (c != ' ') return null;
            }
            return any ? total + num : null;
        }
        var parts = s.Split(':');
        if (parts.Length > 3) return null;
        double r = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || !double.IsFinite(v)) return null;
            r = r * 60 + v;
        }
        return r;
    }

    /// <summary>--self-test: typed times and the zero-safe clock the panel shows.</summary>
    public static bool VerifySelfTest()
    {
        (string In, double? Want)[] cases =
        [
            ("1:02:03", 3723), ("62:03", 3723), ("3723", 3723), ("1h2m3s", 3723), ("2m", 120), ("90.5", 90.5), ("1:01.5", 61.5),
            ("0:00", 0), ("1ч 2м", 3720), ("2мин30сек", 150), ("2min", 120), ("nan", null), ("infinity", null), ("", null), ("abc", null), ("1:2:3:4", null), ("-5", null),
        ];
        foreach (var (inp, want) in cases)
        {
            var got = ParseTime(inp);
            if (got.HasValue != want.HasValue || (got is { } g && Math.Abs(g - want!.Value) > 1e-9))
            { Paths.Log($"clip self-test: ParseTime(\"{inp}\") = {got?.ToString(CultureInfo.InvariantCulture) ?? "null"}, want {want?.ToString(CultureInfo.InvariantCulture) ?? "null"}"); return false; }
        }
        foreach (var s in new[] { 0, 0.5, 59.9, 61.5, 3599, 3723.25, 7269 })
            if (ParseTime(Fmt.Clock(s)) is not { } back || Math.Abs(back - Math.Round(s, 1)) > 0.051)
            { Paths.Log($"clip self-test: Clock({s}) = \"{Fmt.Clock(s)}\" does not read back"); return false; }
        return true;
    }
    private static string Show2(double sec) => Fmt.Clock(sec);

    private static void SyncBoxes()
    {
        if (!_syncBoxes || _fromBox == null || _toBox == null) return;
        _syncBoxes = false;
        // set by a drag, a chapter or "Now": the boxes show it even while one has the caret (typing sets the value itself)
        _fromBox.Text = Show2(_from);
        _toBox.Text = Show2(_to);
    }

    private static void EnsureBoxes()
    {
        if (_fromBox != null) return;
        _fromBox = new Edit("0:00") { Bg = () => Th.Field };
        _toBox = new Edit("3:00") { Bg = () => Th.Field };
        _fromBox.Changed = () => TypedTime(_fromBox, start: true);
        _toBox.Changed = () => TypedTime(_toBox, start: false);
        _fromBox.Enter = _toBox.Enter = () => App.Post(StartDownload);
        _fromBox.Escape = _toBox.Escape = Close;
    }

    private static void TypedTime(Edit box, bool start)
    {
        var v = ParseTime(box.Text);
        if (v == null) { _error = L.T("Время пишется так: 1:02:30 или 62:30", "Type a time like 1:02:30 or 62:30"); App.Invalidate(); return; }
        _error = "";
        if (start) _from = v.Value; else _to = v.Value;
        if (_dur > 0) { if (start) _from = Math.Min(_from, _dur); else _to = Math.Min(_to, _dur); }
        App.Invalidate();
    }

    private static string? Invalid()
    {
        if (_to - _from < MinLen) return L.T("Конец должен быть позже начала", "The end must be after the start");
        if (_dur > 0 && _from >= _dur) return L.T("Начало после конца видео", "The start is past the end of the video");
        return null;
    }

    private static void StartDownload() => Download();

    private static Models.DownloadItem? Download()
    {
        if (!Open) return null;
        // a time still being typed counts (a box that only shows the current value, rounded to tenths, does not)
        if (_fromBox != null && _fromBox.Text != Show2(_from) && ParseTime(_fromBox.Text) is { } f) _from = f;
        if (_toBox != null && _toBox.Text != Show2(_to) && ParseTime(_toBox.Text) is { } t) _to = t;
        if (_dur > 0) _to = Math.Min(_to, _dur);
        if (Invalid() is { } why) { _error = why; Sfx.Back(); App.Invalidate(); return null; }
        string q = _audio ? "audio" : _quality;
        var chapter = _chapters.FirstOrDefault(c => Math.Abs(c.Start - _from) < 0.6 && Math.Abs(c.End - _to) < 0.6).Title;
        var item = Downloader.Instance.Enqueue(_url, _title, _channel, _videoId, q, _from, _to);
        Shell.Toast(L.T("Скачивается фрагмент ", "Downloading a piece ") + $"{Fmt.Clock(_from)}–{Fmt.Clock(_to)}"
            + (string.IsNullOrEmpty(chapter) ? "" : " · " + chapter), Th.Good);
        Close();
        return item;
    }

    // ---- headless check (--test-ui-clip) ----
    public static void TestPick(int chapter, bool audio)
    {
        if (chapter >= 0 && chapter < _chapters.Count) { _from = _chapters[chapter].Start; _to = _chapters[chapter].End; _syncBoxes = true; }
        _audio = audio;
        App.Invalidate();
    }

    public static Models.DownloadItem? TestDownload() => Download();

    public static void TestQualityMenu() { _audio = false; QualityMenu(_videoPill); }

    public static void Draw()
    {
        if (!Open) { Rect = default; return; }
        EnsureBoxes();
        float t = Math.Clamp((UI.Now - _openedAt) / 240f, 0f, 1f);
        if (t < 1f) UI.Animate();
        float inv = 1f - t;
        float ease = 1f - inv * inv * inv * inv;

        float w = Gfx.W, h = Gfx.H;
        Gfx.Fill(new R(0, 0, w, h), Gfx.Fade(0xFF000000, (Th.Light ? 0.26f : 0.54f) * ease));
        float cardW = MathF.Min(620f, w - 40f);
        float listH = _chapters.Count == 0 ? 0 : 40f + MathF.Min(_chapters.Count * 44f, 226f);
        float cardH = MathF.Min(296f + listH, h - 48f);
        var card = new R(Gfx.Snap((w - cardW) * 0.5f), Gfx.Snap((h - cardH) * 0.5f + (1f - ease) * 14f), cardW, cardH);
        Rect = card;

        if (UI.Pressed && !Menus.Open && !card.Contains(UI.MX, UI.MY))
        {
            UI.Pressed = false;
            Close();
            return;
        }
        var savedModal = UI.Modal;
        UI.Modal = card;
        try { DrawCard(card, ease); }
        finally { UI.Modal = savedModal; }
    }

    private static void DrawCard(R card, float ease)
    {
        Gfx.Fill(card.Inset(-4), Gfx.Fade(0xFF000000, 0.36f * ease), Gfx.Corner(20));
        Gfx.FillFrosted(card, Th.Panel, Gfx.Corner(16), opacity: 0.96f, border: true);
        float pad = 20f, x = card.X + pad, innerW = card.W - pad * 2f, y = card.Y + 16f;
        uint accent = Th.Brand;

        var badge = new R(x, y, 36, 36);
        Gfx.Fill(badge, Gfx.Fade(accent, 0.20f), 18);
        Gfx.Icon("\uE8C6", badge, 16, accent); // Segoe MDL2 "Cut"
        Gfx.Draw(L.T("Скачать фрагмент", "Download a piece"), x + 46, y - 1, 18, Th.Text, 700);
        Gfx.Draw(_title, x + 46, y + 20, 12, Th.Sub, 400, innerW - 46 - 40, 1);
        if (UI.IconButton(UI.Id("clip:close"), new R(card.Right - 46, y + 2, 32, 32), Th.Close, 12, Th.Sub)) { Close(); return; }
        y += 52f;

        // timeline: the whole video, chapter ticks, the piece, two handles
        var bar = new R(x + 8, y + 14, innerW - 16, 8);
        DrawTimeline(bar, accent);
        y += 44f;

        // start / end boxes with "now" buttons
        SyncBoxes();
        float boxW = 104f;
        var nowLbl = L.T("Сейчас", "Now");
        float nowW = UI.PillWidth(Th.Play, nowLbl);
        float colW = 14 + 58 + boxW + 6 + nowW;
        DrawTimeField(x, y, L.T("Начало", "Start"), _fromBox!, boxW, nowLbl, start: true);
        DrawTimeField(x + colW + 14, y, L.T("Конец", "End"), _toBox!, boxW, nowLbl, start: false);
        y += 46f;

        // what to save
        var audioLbl = L.T("Аудио (m4a)", "Audio (m4a)");
        var videoLbl = L.T("Видео ", "Video ") + Cards.QualityName(_quality);
        float px = x;
        if (UI.Pill(UI.Id("clip:a"), px, y, 32, Th.Headphones, audioLbl, out var aw, _audio ? Gfx.Fade(accent, 0.24f) : Th.A(0.07f), _audio ? Th.Text : Th.Sub)) _audio = true;
        px += aw + 8;
        _videoPill = new R(px, y, UI.PillWidth(Th.Quality, videoLbl), 32);
        if (UI.Pill(UI.Id("clip:v"), px, y, 32, Th.Quality, videoLbl, out var vw, !_audio ? Gfx.Fade(accent, 0.24f) : Th.A(0.07f), !_audio ? Th.Text : Th.Sub))
        {
            if (!_audio) QualityMenu(new R(px, y, vw, 32));
            _audio = false;
        }
        string len = L.T("Длина ", "Length ") + Fmt.Clock(Math.Max(0, _to - _from));
        var lenRun = Gfx.Text(len, 13f, 600);
        Gfx.Draw(lenRun, x + innerW - lenRun.W, y + 8, Th.Sub);
        y += 44f;

        if (_error.Length > 0 || Invalid() is not null)
            Gfx.Draw(_error.Length > 0 ? _error : Invalid()!, x, y - 6, 12, Th.Warn, 500, innerW, 1);

        // chapters: one click picks a whole track of a mix
        if (_chapters.Count > 0)
        {
            Gfx.Draw(L.T("Главы видео: щёлкните, чтобы взять трек целиком", "Chapters: click to take a whole track"), x, y + 10, 12, Th.Dim, 500);
            y += 30f;
            float listH = MathF.Min(_chapters.Count * 44f, 226f);
            var view = new R(x, y, innerW, listH);
            float sy = UI.BeginScroll(_scrollId, view, _chapters.Count * 44f);
            for (int i = 0; i < _chapters.Count; i++)
            {
                var c = _chapters[i];
                var row = new R(x, view.Y + i * 44f - sy, innerW - 12, 40);
                if (row.Bottom < view.Y || row.Y > view.Bottom) continue;
                bool sel = Math.Abs(c.Start - _from) < 0.6 && Math.Abs(c.End - _to) < 0.6;
                bool over = UI.Hover(row);
                Gfx.Fill(row, sel ? Gfx.Fade(accent, 0.20f) : over ? Th.A(0.10f) : Th.A(0.05f), 10);
                Gfx.Draw(Fmt.Clock(c.Start), row.X + 12, row.Y + 11, 13, sel ? Th.Text : Th.Sub, 600);
                var lenTxt = Fmt.Clock(c.End - c.Start);
                var lr = Gfx.Text(lenTxt, 12, 500);
                Gfx.Draw(lr, row.Right - lr.W - 12, row.Y + 12, Th.Dim);
                Gfx.Draw(c.Title, row.X + 84, row.Y + 11, 13, Th.Text, sel ? 700 : 500, row.W - 84 - lr.W - 30, 1);
                if (UI.Click(UI.Id("clip:ch", i), row))
                {
                    _from = c.Start; _to = c.End; _error = ""; _syncBoxes = true;
                    if (_mine) MpvPlayer.Instance.SeekAbsolute(_from);
                }
            }
            UI.EndScroll();
            y += listH + 10f;
        }

        // bottom row
        float by = card.Bottom - 52f;
        var goLbl = L.T("Скачать фрагмент", "Download piece");
        float goW = UI.PillWidth(Th.Download, goLbl);
        if (UI.Pill(UI.Id("clip:go"), card.Right - pad - goW, by, 36, Th.Download, goLbl, out _, accent: true)) App.Post(StartDownload);
        if (_mine)
        {
            var lis = L.T("Прослушать с начала", "Play from the start");
            if (UI.Pill(UI.Id("clip:listen"), x, by, 36, Th.Play, lis, out _, Th.A(0.08f)))
            {
                MpvPlayer.Instance.SeekAbsolute(_from);
                MpvPlayer.Instance.SetPause(false);
            }
        }
        else
            Gfx.Draw(L.T("Файл появится в «Загрузках»", "The file goes to Downloads"), x, by + 10, 12, Th.Dim);
    }

    private static void DrawTimeField(float x, float y, string label, Edit box, float boxW, string nowLbl, bool start)
    {
        Gfx.Draw(label, x, y + 9, 13, Th.Sub, 600);
        var r = new R(x + 58, y, boxW, 34);
        Gfx.Fill(r, Th.Field, 10);
        Gfx.Stroke(r, box.Focused ? Gfx.Fade(Th.Brand, 0.7f) : Th.A(0.1f), 10);
        box.Place(r, 12, 12, allowInModal: true);
        if (_mine && UI.Pill(UI.Id(start ? "clip:nowA" : "clip:nowB"), r.Right + 6, y + 1, 32, Th.Play, nowLbl, out _, Th.A(0.08f)))
        {
            double now = Math.Max(0, MpvPlayer.Instance.TimePos);
            if (start) { _from = now; if (_to - _from < MinLen) _to = _from + 180; }
            else _to = now;
            Clamp();
            _error = "";
            _syncBoxes = true;
        }
    }

    private static void DrawTimeline(R bar, uint accent)
    {
        if (_dur <= 0)
        {
            Gfx.Draw(L.T("Длина видео пока неизвестна: введите время вручную", "Video length not known yet: type the times"), bar.X, bar.Y - 4, 12, Th.Dim);
            return;
        }
        float X(double s) => bar.X + (float)(Math.Clamp(s / _dur, 0, 1) * bar.W);
        double At(float px) => Math.Clamp((px - bar.X) / bar.W, 0, 1) * _dur;

        Gfx.Fill(bar, Th.Track, 4);
        foreach (var c in _chapters) Gfx.Fill(new R(X(c.Start) - 0.5f, bar.Y - 3, 1, bar.H + 6), Th.A(0.35f));
        var sel = new R(X(_from), bar.Y, Math.Max(2, X(_to) - X(_from)), bar.H);
        Gfx.Fill(sel, accent, 4);
        if (_mine)
        {
            float px = X(MpvPlayer.Instance.TimePos);
            Gfx.Fill(new R(px - 1, bar.Y - 6, 2, bar.H + 12), Th.Text);
            UI.Animate();
        }

        // a click on the bar moves the nearer handle there; the handles drag
        int idA = UI.Id("clip:hA"), idB = UI.Id("clip:hB"), idBar = UI.Id("clip:bar");
        var hitBar = new R(bar.X - 8, bar.Y - 12, bar.W + 16, bar.H + 24);
        var ha = new R(X(_from) - 10, bar.Y - 8, 20, bar.H + 16);
        var hb = new R(X(_to) - 10, bar.Y - 8, 20, bar.H + 16);
        // the handle on top wins where they overlap: the end one when the piece is short and at the very start
        UI.Click(idB, hb, playSfx: false);
        if (!UI.IsActive(idB)) UI.Click(idA, ha, playSfx: false);
        if (!UI.IsActive(idA) && !UI.IsActive(idB) && UI.Click(idBar, hitBar, playSfx: false))
        {
            double at = At(UI.MX);
            if (Math.Abs(at - _from) <= Math.Abs(at - _to)) _from = at; else _to = at;
            Clamp(); _syncBoxes = true; _error = "";
        }
        if (UI.IsActive(idA)) { _from = Math.Min(At(UI.MX), _to - MinLen); Clamp(); _syncBoxes = true; _error = ""; UI.Animate(); }
        if (UI.IsActive(idB)) { _to = Math.Max(At(UI.MX), _from + MinLen); Clamp(); _syncBoxes = true; _error = ""; UI.Animate(); }

        foreach (var (r, active) in new[] { (ha, UI.IsActive(idA) || UI.Hover(ha)), (hb, UI.IsActive(idB) || UI.Hover(hb)) })
        {
            float cx = r.X + r.W / 2, cy = bar.Y + bar.H / 2;
            Gfx.Circle(cx, cy, active ? 9 : 8, Th.Text);
            Gfx.Circle(cx, cy, active ? 5 : 4, accent);
        }
        var a = Gfx.Text(Fmt.Clock(_from), 11.5f, 600);
        var b = Gfx.Text(Fmt.Clock(_to), 11.5f, 600);
        float ax = Math.Clamp(X(_from) - a.W / 2, bar.X - 8, bar.Right - a.W);
        float bx = Math.Clamp(X(_to) - b.W / 2, ax + a.W + 6, bar.Right + 8 - b.W);
        Gfx.Draw(a, ax, bar.Bottom + 8, Th.Sub);
        Gfx.Draw(b, bx, bar.Bottom + 8, Th.Sub);
        var total = Gfx.Text(Fmt.Clock(_dur), 11f, 500);
        if (bx + b.W + 10 < bar.Right - total.W) Gfx.Draw(total, bar.Right - total.W, bar.Bottom + 8, Th.Dim);
    }

    private static void QualityMenu(R anchor)
    {
        var avail = QuickStream.QualitiesOf(_videoId);
        var items = new List<MenuItem>();
        if (avail is { Count: > 0 })
        {
            items.Add(new(L.T($"Максимальное ({avail[0].ShortLabel})", $"Best ({avail[0].ShortLabel})"), () => _quality = "best", null, _quality == "best", icon: Th.Quality));
            foreach (var o in avail) { var k = o.Key; items.Add(new(o.MenuLabel, () => _quality = k, null, _quality == k, icon: Th.Quality)); }
        }
        else
            items.AddRange(AppSettings.Qualities.Where(q => q != "audio").Select(q => new MenuItem(Cards.QualityName(q), () => _quality = q, null, _quality == q, icon: Th.Quality)));
        Menus.PopupAt(anchor, items);
    }
}
