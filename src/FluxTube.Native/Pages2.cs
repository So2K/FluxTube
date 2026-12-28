using System.Diagnostics;
using FluxTube.Models;
using FluxTube.Player;
using FluxTube.Services;

namespace FluxTube.Pages;

/// <summary>
/// Two timelines over local data: what was watched (with position), and every card that was on screen
/// (with where it appeared), so nothing glimpsed before a feed refreshed is lost.
/// </summary>
public sealed class TimelinePage(bool seen, bool embedded = false) : IPage
{
    private sealed record Entry(float Y, float H, string? Header, VideoItem? V, string Time, string Detail, long WatchId, string Source);

    private List<Entry> _entries = [];
    private float _total;
    private Edit? _filter;
    private int _gen;
    private bool _loading;
    private readonly int _scroll = UI.Id(seen ? "tl:seen" : "tl:history");
    private const float RowH = 124, HeadH = 46;

    public string Tag => seen ? "seen" : "history";
    public int MainScroll => _scroll;

    public void Shown()
    {
        if (_filter == null)
        {
            _filter = new Edit(L.T("Искать по названию, каналу, разделу", "Filter by title, channel, or section")) { Bg = () => Th.Card };
            _filter.Changed = () =>
            {
                UI.ScrollReset(_scroll);
                var g = ++_gen;
                App.After(180, () => { if (g == _gen) Reload(); });
            };
        }
        Reload();
    }

    public void Hidden() => _filter?.Hide();
    public void Refresh() => Reload();

    private void Reload()
    {
        var gen = ++_gen;
        var f = _filter?.Text ?? "";
        _loading = true;
        _ = Task.Run(() =>
        {
          try
          {
            var list = new List<Entry>();
            float y = 0;
            string? day = null;
            void Add(DateTime at, VideoItem v, string detail, long watchId, string source)
            {
                var d = Fmt.Day(at);
                if (d != day) { day = d; list.Add(new Entry(y, HeadH, d, null, "", "", 0, "")); y += HeadH; }
                list.Add(new Entry(y, RowH, null, v, at.ToString("HH:mm"), detail, watchId, source));
                y += RowH;
            }
            var terms = string.IsNullOrWhiteSpace(f) ? [] : f.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ulong qMask = 0;
            for (int ti = 0; ti < terms.Length; ti++) qMask |= SimdSearch.ComputeBloom64(terms[ti].AsSpan());
            if (seen)
            {
                // Fetch without SQLite ASCII-only LIKE so SimdSearch handles Russian/Ukrainian/Latin case-folding + ё=е!
                var rows = Db.SeenList(null, terms.Length > 0 ? 2500 : 800);
                var progress = Db.ProgressFor(rows.Select(r => r.Video.VideoId));
                foreach (var s in rows)
                {
                    var srcLabel = Fmt.Source(s.Source);
                    if (terms.Length > 0 && !SimdSearch.MatchesTerms(s.Video.Title, s.Video.Channel, srcLabel, 0, qMask, terms))
                        continue;
                    if (progress.TryGetValue(s.Video.VideoId, out var p)) s.Video.Progress = p;
                    Add(s.At, s.Video, $"{srcLabel} · {s.Video.MetaShown}".TrimEnd(' ', '·'), 0, s.Source);
                }
            }
            else
            {
                foreach (var h in Db.History(null, terms.Length > 0 ? 2000 : 500))
                {
                    var srcLabel = Fmt.Source(h.Source);
                    if (terms.Length > 0 && !SimdSearch.MatchesTerms(h.Title, h.Channel, srcLabel, 0, qMask, terms))
                        continue;
                    Add(h.Last, h.ToVideo(), L.T(
                        $"Остановились на {Fmt.Time(h.Position)}{(h.Duration > 0 ? " из " + Fmt.Time(h.Duration) : "")} · смотрели {Fmt.Time(h.Watched)} · {srcLabel}",
                        $"Stopped at {Fmt.Time(h.Position)}{(h.Duration > 0 ? " / " + Fmt.Time(h.Duration) : "")} · watched {Fmt.Time(h.Watched)} · {srcLabel}"), h.Id, "history");
                }
            }
            App.Post(() => { if (gen == _gen) { _entries = list; _total = y; _loading = false; } });
          }
          catch (Exception e)
          {
            Paths.Log("timeline: " + e.Message);
            App.Post(() => { if (gen == _gen) _loading = false; });
          }
        });
    }

    public void Draw(R r)
    {
        float x0 = r.X + 24;
        var clearLbl = L.T("Очистить", "Clear");
        var cw = UI.PillWidth(Th.Delete, clearLbl);
        float topY = embedded ? r.Y + 4 : r.Y + 10;
        if (!embedded) Gfx.Draw(seen ? L.T("Что я видел", "Seen") : L.T("История просмотров", "Watch history"), x0, topY, 24, Th.Text, 600);
        if (UI.Pill(UI.Id("clear", _scroll), r.Right - cw - 22, topY + 2, 32, Th.Delete, clearLbl, out _, Th.A(0.08f))) App.Post(Clear);
        var fb = new R(r.Right - cw - 22 - 12 - 320, topY + 1, 320, 34);
        Gfx.Fill(fb, Th.Card, 17);
        _filter?.SetPlaceholder(L.T("Искать по названию, каналу, разделу", "Filter by title, channel, or section"));
        _filter?.Place(fb, 16, 16);
        float descY = embedded ? topY + 8 : r.Y + 50;
        float descW = embedded ? MathF.Max(120, fb.X - x0 - 16) : r.W - 48;
        Gfx.Draw(seen
            ? L.T("Каждое видео, которое появлялось на экране: на главной, в поиске, в похожих. С временем и местом.", "Every video shown on screen across Home, search, and related — with time and source.")
            : L.T("Все запуски видео с позицией остановки. Клик продолжает с того же места.", "Every played video with resume position. Click to continue right where you left off."), x0, descY, 12.5f, Th.Sub, 400, descW);

        float viewTop = embedded ? r.Y + 48 : r.Y + 78;
        var view = new R(x0, viewTop, r.Right - x0 - 4, r.Bottom - viewTop);
        if (_entries.Count == 0)
        {
            if (_loading) UI.Spinner(view.X + 20, view.Y + 30, 10, Th.Sub);
            else Gfx.Draw(L.T("Пока пусто.", "Nothing here yet."), view.X, view.Y + 10, 14, Th.Sub);
            return;
        }
        var scroll = UI.BeginScroll(_scroll, view, _total + 30);
        // binary search for the first visible entry
        int lo = 0, hi = _entries.Count - 1;
        while (lo < hi) { var mid = (lo + hi) / 2; if (_entries[mid].Y + _entries[mid].H < scroll) lo = mid + 1; else hi = mid; }
        for (int i = lo; i < _entries.Count; i++)
        {
            var e = _entries[i];
            float y = view.Y + e.Y - scroll;
            if (y > view.Bottom) break;
            if (e.Header != null) { Gfx.Draw(e.Header, view.X, y + 14, 17, Th.Text, 600); continue; }
            var v = e.V!;
            var row = new R(view.X, y, view.W - 16, RowH - 10);
            var id = UI.Id(_scroll, i);
            var glow = UI.Glow(id, row.Inset(-6, -4), 10, UI.Hover(row));
            Gfx.Draw(e.Time, row.X, y + 4, 13, Th.Sub);
            Cards.Thumb(new R(row.X + 52, y + 1, 200, 112), v, false, 9, behind: UI.GlowOn(Th.Bg, glow));
            float tx = row.X + 52 + 214, w = row.W - 52 - 220;
            var t = Gfx.Draw(v.Title, tx, y + 2, 15, Th.Text, 600, w, 2);
            Gfx.Draw(v.Channel, tx, y + t.H + 7, 13, Th.Sub, 400, w);
            Gfx.Draw(e.Detail, tx, y + t.H + 28, 12.5f, Th.Sub, 400, w, 2);
            if (UI.MiddleClick(row)) Shell.OpenVideoInNewTab(v);
            else if (UI.Click(id, row)) App.Post(() => Shell.OpenVideo(v, e.Source));
            else if (UI.RightClick(row))
                Menus.Popup(Cards.MenuFor(v, seen ? null : () => { Db.DeleteWatch(e.WatchId); Reload(); }));
        }
        UI.EndScroll();
    }

    private void Clear()
    {
        if (Dialogs.Ask(L.T("Это только локальные данные FluxTube. Отменить нельзя.", "This only clears local FluxTube data and cannot be undone."),
            seen ? L.T("Очистить «Что я видел»?", "Clear Seen history?") : L.T("Очистить историю просмотров?", "Clear watch history?")) != 1) return;
        if (seen) Db.ClearSeen(); else Db.ClearHistory();
        Reload();
    }
}

public sealed class DownloadsPage : IPage
{
    private Edit? _url;
    private string _quality = AppSettings.Current.DownloadQuality;
    private readonly int _scroll = UI.Id("downloads");
    private DownloadItem? _dragItem;
    private float _dragDownX, _dragDownY;
    private bool _dragDispatched;

    public string Tag => "downloads";
    public int MainScroll => _scroll;

    public void Shown()
    {
        if (_url == null)
        {
            _url = new Edit(L.T("Вставьте ссылку на видео (YouTube, VK, Twitch и др.)", "Paste a video link (YouTube, Twitch, VK, etc.)")) { Bg = () => Th.Card };
            _url.Enter = Add;
        }
        foreach (var d in Downloader.Instance.Items) d.Refresh();
    }

    public void Hidden()
    {
        _url?.Hide();
        _dragItem = null;
        _dragDispatched = false;
    }
    public void Refresh() { }

    private void Add()
    {
        var urls = (_url?.Text ?? "").Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries).Where(u => u.StartsWith("http")).ToList();
        foreach (var u in urls) Downloader.Instance.Enqueue(u, videoId: Shell.ExtractYouTubeId(u), quality: _quality);
        if (urls.Count > 0 && _url != null) _url.Text = "";
        App.Invalidate();
    }

    public void Draw(R r)
    {
        float x0 = r.X + 24, right = r.Right - 22;
        var hdr = Gfx.Draw(L.T("Загрузки", "Downloads"), x0, r.Y + 10, 24, Th.Text, 600);
        var folderLbl = L.T("Папка", "Folder");
        var fw = UI.PillWidth(Th.Folder, folderLbl);
        var items = Downloader.Instance.Items;
        if (items.Any(x => x.IsDone))
        {
            float hintX = x0 + hdr.W + 16;
            float hintMaxW = right - fw - 14 - hintX;
            if (hintMaxW > 180)
                Gfx.Draw(L.T("Зажмите и перетащите готовый файл в любую программу", "Drag any finished file directly into another app"), hintX, r.Y + 20, 12.5f, Th.Dim, 400, hintMaxW, 1);
        }
        if (UI.Pill(UI.Id("dl:folder"), right - fw, r.Y + 12, 32, Th.Folder, folderLbl, out _, Th.A(0.08f)))
        {
            try { Directory.CreateDirectory(AppSettings.Current.DownloadDir); W.Open(AppSettings.Current.DownloadDir); }
            catch (Exception e) { Shell.Toast(L.T("Не удалось открыть папку: ", "Could not open folder: ") + e.Message, Th.Warn); }
        }

        float y = r.Y + 58;
        var dlLbl = L.T("Скачать", "Download");
        var addW = UI.PillWidth(Th.Download, dlLbl);
        var ql = Cards.QualityName(_quality);
        var qW = UI.PillWidth(null, ql);
        if (UI.Pill(UI.Id("dl:add"), right - addW, y, 36, Th.Download, dlLbl, out _, accent: true)) App.Post(Add);
        if (UI.Pill(UI.Id("dl:q"), right - addW - 8 - qW, y, 36, null, ql, out _))
            Menus.Popup(AppSettings.Qualities.Select(q => new MenuItem(Cards.QualityName(q), () => _quality = q, null, q == _quality)).ToList());
        var box = new R(x0, y, right - addW - 8 - qW - 10 - x0, 36);
        Gfx.Fill(box, Th.Card, 18);
        _url?.SetPlaceholder(L.T("Вставьте ссылку на видео (YouTube, VK, Twitch и др.)", "Paste a video link (YouTube, Twitch, VK, etc.)"));
        _url?.Place(box, 18, 18);

        var view = new R(x0, y + 50, r.Right - x0 - 4, r.Bottom - y - 50);
        if (items.Count == 0) { Gfx.Draw(L.T("Скачанные видео появятся здесь и будут играть без интернета.", "Downloaded videos appear here and play offline."), view.X, view.Y + 8, 14, Th.Sub); return; }
        if (!UI.Down) { _dragItem = null; _dragDispatched = false; }
        const float rowH = 116;
        var scroll = UI.BeginScroll(_scroll, view, items.Count * rowH + 20);
        int first = Math.Max(0, (int)(scroll / rowH)), last = Math.Min(items.Count - 1, (int)((scroll + view.H) / rowH));
        for (int i = first; i <= last; i++)
        {
            var d = items[i];
            float ry = view.Y + i * rowH - scroll;
            var row = new R(view.X, ry, view.W - 16, rowH - 10);
            var id = UI.Id(_scroll, (int)d.Id);
            float bx = row.Right - 8;
            var buttons = new R(row.Right - 138, ry, 138, row.H);
            bool overRow = UI.Hover(row);
            bool overBtns = UI.Hover(buttons);
            bool canDrag = d.IsDone && !string.IsNullOrEmpty(d.File);
            bool draggingThis = canDrag && FileDragSource.IsDraggingOut && string.Equals(FileDragSource.DraggingFile, d.File, StringComparison.OrdinalIgnoreCase);

            var rowBg = row.Inset(-6, -4);
            var glow = UI.Glow(id, rowBg, 10, overRow);
            if (draggingThis)
            {
                Gfx.Fill(rowBg, Gfx.Fade(Th.Brand, 0.14f), 10);
                Gfx.Stroke(rowBg, Gfx.Fade(Th.Brand, 0.65f), 10, 1.5f);
            }
            if (canDrag)
            {
                uint gripCol = draggingThis ? Th.Brand : (overRow && !overBtns ? Th.A(0.62f) : Th.A(0.22f));
                float gx = row.X + 4, gy = ry + row.H * 0.5f - 7;
                for (int gyi = 0; gyi < 3; gyi++)
                {
                    Gfx.Circle(gx, gy + gyi * 7, 1.45f, gripCol);
                    Gfx.Circle(gx + 5, gy + gyi * 7, 1.45f, gripCol);
                }
            }
            Cards.ThumbUrl(new R(row.X + 18, ry + 3, 176, 99), d.Thumb, 8, UI.GlowOn(Th.Bg, glow));
            float tx = row.X + 208, w = MathF.Max(80, row.W - 208 - 144);
            var t = Gfx.Draw(d.Title, tx, ry + 6, 15, Th.Text, 600, w, 2);
            Gfx.Draw(d.Channel, tx, ry + t.H + 10, 13, Th.Sub, 400, w);
            Gfx.Draw(d.StatusText, tx, ry + t.H + 30, 12.5f, d.Status == "error" ? Th.Warn : Th.Sub, 400, w);
            if (d.IsActive)
            {
                var barR = new R(tx, ry + t.H + 54, w, 4);
                if (d.IsIndeterminate) UI.ProgressIndeterminate(barR, Th.A(0.2f));
                else UI.Progress(barR, d.Progress / 100, Th.A(0.2f));
            }

            bx -= 36; if (UI.IconButton(UI.Id(id, 1), new R(bx, ry + 34, 36, 36), Th.Delete)) App.Post(() => Delete(d));
            if (!d.IsActive && !d.IsDone) { bx -= 40; if (UI.IconButton(UI.Id(id, 2), new R(bx, ry + 34, 36, 36), Th.Refresh)) Downloader.Instance.Retry(d); }
            if (d.IsActive) { bx -= 40; if (UI.IconButton(UI.Id(id, 3), new R(bx, ry + 34, 36, 36), Th.Stop)) Downloader.Instance.Cancel(d); }
            if (d.IsDone)
            {
                bx -= 40; if (UI.IconButton(UI.Id(id, 4), new R(bx, ry + 34, 36, 36), Th.Folder) && d.File != null && File.Exists(d.File)) W.Open("explorer.exe", $"/select,\"{d.File}\"");
                bx -= 40; if (UI.IconButton(UI.Id(id, 5), new R(bx, ry + 34, 36, 36), Th.Play, 16, Th.Brand)) App.Post(() => Play(d));

                if (canDrag && overRow && !overBtns && UI.Pressed)
                {
                    _dragItem = d;
                    _dragDownX = UI.MX;
                    _dragDownY = UI.MY;
                    _dragDispatched = false;
                }
                if (_dragItem == d && UI.Down && !_dragDispatched)
                {
                    float dx = UI.MX - _dragDownX, dy = UI.MY - _dragDownY;
                    if (dx * dx + dy * dy >= 36f)
                    {
                        _dragDispatched = true;
                        var dragPath = d.File!;
                        App.Post(() => StartFileDrag(dragPath));
                    }
                }
                if (!overBtns && !_dragDispatched && UI.Click(id, row)) App.Post(() => Play(d));
                if (overRow && !overBtns && UI.RightClick(row)) ShowRowMenu(d);
            }
        }
        UI.EndScroll();
    }

    private void StartFileDrag(string filePath)
    {
        _dragItem = null;
        _dragDispatched = false;
        if (!File.Exists(filePath))
        {
            Shell.Toast(L.T("Файл не найден: возможно, его переместили или удалили.", "File not found: it may have been moved or deleted."), Th.Warn);
            return;
        }
        // Only start OLE drag if the mouse button is still physically held down
        if (!W.AsyncKeyDown(0x01 /*VK_LBUTTON*/) && !W.AsyncKeyDown(0x02 /*VK_RBUTTON*/)) return;
        Menus.Close();
        AccountMenu.Close();
        Suggest.Hide();
        W.ReleaseCapture();
        UI.ResetInput();
        FileDragSource.DragFile(App.Hwnd, filePath);
        UI.ResetInput();
        App.SyncCursorFromScreen();
        App.Invalidate();
    }

    private static void ShowRowMenu(DownloadItem d)
    {
        var items = new List<MenuItem>
        {
            new(L.T("Воспроизвести", "Play"), () => Play(d), icon: Th.Play),
            new(L.T("Копировать файл (Ctrl+V)", "Copy file (Ctrl+V)"), () =>
            {
                if (d.File != null && W.SetClipboardFile(App.Hwnd, d.File))
                    Shell.Toast(L.T("Файл скопирован — можно вставить в любую программу", "File copied — paste into any app"), Th.Good, 2200);
                else
                    Shell.Toast(L.T("Файл не найден: возможно, его переместили или удалили.", "File not found: it may have been moved or deleted."), Th.Warn);
            }, icon: Th.Copy),
            new(L.T("Показать в папке", "Show in folder"), () =>
            {
                if (d.File != null && File.Exists(d.File)) W.Open("explorer.exe", $"/select,\"{d.File}\"");
                else Shell.Toast(L.T("Файл не найден: возможно, его переместили или удалили.", "File not found: it may have been moved or deleted."), Th.Warn);
            }, icon: Th.Folder),
            MenuItem.Sep,
            new(L.T("Удалить", "Delete"), () => Delete(d), icon: Th.Delete),
        };
        Menus.Popup(items);
    }

    private static void Play(DownloadItem d)
    {
        if (d.File == null || !File.Exists(d.File)) { Shell.Toast(L.T("Файл не найден: возможно, его переместили или удалили.", "File not found: it may have been moved or deleted."), Th.Warn); return; }
        if (d.VideoId is { Length: 11 } && !d.IsClip) Shell.OpenVideo(new VideoItem { VideoId = d.VideoId, Title = d.Title, Channel = d.Channel }, "downloads");
        else { Shell.PlayFile(d); Shell.Toast(L.T("Играет в мини-плеере: ", "Playing in mini-player: ") + d.Title); }
    }

    private static void Delete(DownloadItem d)
    {
        if (!d.IsDone) { Downloader.Instance.Remove(d, deleteFile: false); return; }
        var a = Dialogs.Ask(d.Title + L.T("\n\nДа: удалить файл с диска.\nНет: убрать только из списка.", "\n\nYes: delete file from disk.\nNo: remove from list only."), L.T("Удалить загрузку?", "Delete download?"), threeWay: true);
        if (a < 0) return;
        Downloader.Instance.Remove(d, deleteFile: a == 1);
    }
}

public sealed class SettingsPage : IPage
{
    private Edit? _searchEdit, _proxy, _hl, _gl, _flacFolder, _subUrl, _subUser, _subPass;
    private string _flacProbeSummary = "";
    private bool _flacProbing;
    private string _query = "";
    private string[] _terms = [];
    private bool _searching;
    private int _matchCount;
    private (string Key, string Icon, string Ru, string En)? _pendingCat;
    private string _version = "";
    private bool _updating;
    private bool _sfxGuideOpen;
    private bool _dragSfxVol;
    private long _lastSfxVolAt;
    private readonly int _scroll = UI.Id("settings");
    private static readonly (string Key, string Ru, string En)[] Cats =
        [("sponsor", "Спонсоры", "Sponsors"), ("selfpromo", "Самореклама", "Self-promo"), ("interaction", "«Подпишись»", "Interaction"), ("intro", "Заставки", "Intro"), ("outro", "Концовки", "Outro")];
    private static readonly float[] ZoomPresets = [0.75f, 0.85f, 0.90f, 1.00f, 1.10f, 1.25f, 1.40f, 1.50f];
    private static readonly (string Code, string Label)[] AppLangs =
        [("ru", "Русский"), ("en", "English")];
    private static readonly (string Key, string Ru, string En)[] MotionBlurStrengths =
        [("soft", "Лёгкий", "Light"), ("medium", "Средний", "Medium"), ("cinema", "Кино", "Cinema")];
    private static readonly (string Key, string Ru, string En)[] ShortsAdModes =
        [("off", "Выкл", "Off"), ("standard", "Стандарт", "Standard"), ("max", "Максимум", "Max")];
    private static readonly (string Key, string Ru, string En)[] SeasonalEffects =
        [("none", "Выкл", "Off"), ("newyear", "❄ Новый год", "❄ New Year"), ("halloween", "🎃 Хэллоуин", "🎃 Halloween"), ("kawaii", "🌸 Кавай", "🌸 Kawaii"), ("neon", "⚡ Неон", "⚡ Neon")];
    private static readonly (string Key, string Ru, string En)[] FrostedModes =
    [
        ("off", "Чистый", "Solid"),
        ("soft", "Лёгкое стекло", "Soft glass"),
        ("matte", "Матовое стекло", "Matte glass"),
        ("mesh", "Градиент", "Mesh aura"),
        ("kawaii", "Кавай-пастель", "Kawaii pastel"),
        ("neon", "Неон-аура", "Neon aura"),
        ("noir", "Нуар / Хоррор", "Noir / Horror"),
        ("orbital", "Орбита (Космос)", "Orbital Space"),
    ];
    private static readonly (string Key, string Ru, string En)[] GlassShaders =
    [
        ("acrylic", "Матовое стекло (Stencil)", "Frosted Glass (Stencil)"),
        ("liquid", "Жидкое стекло", "Liquid Refraction"),
        ("toon", "Тун-шейдер (Аниме)", "Toon Cel + Ink"),
        ("poster", "Постеризация", "Posterize Pop"),
        ("sketch", "Рисованный (Штрих)", "Hand-Drawn Sketch"),
        ("off", "Выкл (Классика)", "Off (Classic)"),
    ];
    private static readonly (string Key, string Ru, string En)[] CornerStyles =
        [("sharp", "Острые (0px)", "Sharp (0px)"), ("normal", "Обычные", "Normal"), ("ios", "iOS Apple", "iOS Apple"), ("round", "Мягкие", "Rounded")];
    private static readonly (string Key, string Ru, string En)[] CardStyles =
        [("clean", "Чистый", "Clean"), ("framed", "Рамка (RE / Alien)", "Framed (RE / Alien)"), ("dashed", "Пунктир (Кавай)", "Dashed (Kawaii)"), ("brutal", "Брутализм (Ч/Б)", "Brutalist"), ("neon", "Неон-контур", "Neon Rim")];
    private static readonly (string Key, string Ru, string En)[] FontPresets =
        [("segoe", "Segoe UI", "Segoe UI"), ("serif", "Georgia (Requiem)", "Georgia (Serif)"), ("tech", "Bahnschrift (Village)", "Bahnschrift (Tech)"), ("mono", "Consolas (Neon)", "Consolas (Mono)"), ("soft", "Trebuchet (Kawaii)", "Trebuchet (Soft)"), ("comic", "Comic Sans", "Comic Sans")];
    private static readonly (string Key, string Ru, string En)[] VideoThemeModes =
    [
        ("adaptive", "Выкл (только тема «Адаптивная»)", "Off (Adaptive theme only)"),
        ("all", "Вкл для всех тем (Live)", "On for all themes (Live)"),
        ("thumb", "Только по превью", "Thumbnail only"),
    ];
    private static readonly (string Key, string Ru, string En)[] PlayerStyles =
    [
        ("flux", "Стиль FluxTube", "FluxTube Style"),
        ("youtube", "Стиль YouTube", "YouTube Style"),
    ];
    private static readonly (string Key, string Ru, string En)[] VideoWheelActions =
    [
        ("scroll", "Скролл страницы", "Scroll page"),
        ("volume", "Громкость", "Volume"),
        ("speed", "Скорость воспроизведения", "Playback speed"),
    ];
    private static readonly (string Code, string Ru, string En)[] AudioLangs =
    [
        ("", "Оригинал (как на YouTube)", "Original (YouTube default)"),
        ("ru", "Русский", "Русский"), ("en", "English", "English"), ("uk", "Українська", "Українська"),
        ("de", "Deutsch", "Deutsch"), ("es", "Español", "Español"), ("fr", "Français", "Français"), ("ja", "日本語", "日本語"),
    ];
    private static readonly int[] CacheLimits = [0, 512, 1024, 2048, 5120, 10240];

    public string Tag => "settings";
    public int MainScroll => _scroll;

    public void Shown()
    {
        var s = AppSettings.Current;
        if (_searchEdit == null)
        {
            _searchEdit = new Edit(L.T("Поиск настроек…", "Search settings…")) { Bg = () => Th.Field };
            _searchEdit.Changed = () => SetSearchQuery(_searchEdit.Text);
            _searchEdit.Escape = () => { if (_query.Length > 0) ClearSearch(); };
        }
        if (_proxy == null)
        {
            _proxy = new Edit(L.T("пусто = системный прокси; пример: socks5://127.0.0.1:1080", "empty = system proxy; e.g. socks5://127.0.0.1:1080"));
            _hl = new Edit("ru");
            _gl = new Edit(L.T("по IP", "by IP"));
            _proxy.Changed = () => { s.Proxy = _proxy.Text.Trim(); DpiBypass.ApplyMode(s.DpiBypassMode, interactiveElevation: false); Saved(); };
            _hl.Changed = () => { s.Hl = string.IsNullOrWhiteSpace(_hl.Text) ? "ru" : _hl.Text.Trim(); Saved(); InnerTube.Instance.ResetSession(); };
            _gl.Changed = () => { s.Gl = _gl.Text.Trim().ToUpperInvariant(); Saved(); InnerTube.Instance.ResetSession(); };
        }
        if (_flacFolder == null)
        {
            _flacFolder = new Edit(L.T("напр. D:\\Music\\FLAC", "e.g. D:\\Music\\FLAC"));
            _subUrl = new Edit("http://192.168.1.100:4533");
            _subUser = new Edit(L.T("логин", "username"));
            _subPass = new Edit(L.T("пароль", "password"));
            _flacFolder.Changed = () => { s.LocalLosslessFolder = _flacFolder.Text.Trim(); LosslessResolver.InvalidateLocalIndex(); Saved(); };
            _subUrl.Changed = () => { s.SubsonicUrl = _subUrl.Text.Trim().TrimEnd('/'); Saved(); };
            _subUser.Changed = () => { s.SubsonicUser = _subUser.Text.Trim(); Saved(); };
            _subPass.Changed = () => { s.SubsonicPassword = _subPass.Text; Saved(); };
        }
        if (_flacFolder.Text != s.LocalLosslessFolder) _flacFolder.Text = s.LocalLosslessFolder;
        if (_subUrl != null && _subUrl.Text != s.SubsonicUrl) _subUrl.Text = s.SubsonicUrl;
        if (_subUser != null && _subUser.Text != s.SubsonicUser) _subUser.Text = s.SubsonicUser;
        if (_subPass != null && _subPass.Text != s.SubsonicPassword) _subPass.Text = s.SubsonicPassword;
        if (_proxy.Text != s.Proxy) _proxy.Text = s.Proxy;
        if (_hl != null && _hl.Text != s.Hl) _hl.Text = s.Hl;
        if (_gl != null && _gl.Text != s.Gl) _gl.Text = s.Gl;
        _ = ShowVersionAsync();
    }

    public void Hidden() { _searchEdit?.Hide(); _proxy?.Hide(); _hl?.Hide(); _gl?.Hide(); _flacFolder?.Hide(); _subUrl?.Hide(); _subUser?.Hide(); _subPass?.Hide(); }
    public void Refresh() { }
    public void FocusSearch() => _searchEdit?.Focus();

    private void SetSearchQuery(string raw)
    {
        var q = raw.Trim();
        if (q == _query) return;
        _query = q;
        _terms = q.Length > 0 ? q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : [];
        UI.ScrollReset(_scroll);
        _contentH = 600;
        App.Invalidate();
    }

    private void ClearSearch()
    {
        if (_searchEdit != null && _searchEdit.Text.Length > 0) _searchEdit.Text = "";
        SetSearchQuery("");
    }

    private static void Saved()
    {
        AppSettings.Current.Save();
        if (MpvPlayer.Instance.IsReady) MpvPlayer.Instance.ApplySettings();
        Shell.PushPlayerState();
    }

    private async Task ShowVersionAsync()
    {
        try
        {
            var psi = new ProcessStartInfo(Paths.YtDlp, "--version") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            var v = (await p.StandardOutput.ReadToEndAsync()).Trim();
            App.Post(() => _version = "yt-dlp " + v);
        }
        catch (Exception e) { App.Post(() => _version = "yt-dlp: " + e.Message); }
    }

    private static readonly (string Key, string Icon, string Ru, string En, string SubRu, string SubEn)[] SettingsCats =
    [
        ("player",     Th.Play,       "Плеер",           "Player",            "Качество, колёсико, ProMotion",   "Quality, wheel, ProMotion"),
        ("appearance", "\uE790",      "Оформление",      "Appearance",        "Темы, стекло, узоры, шрифт",      "Themes, glass, patterns, font"),
        ("audio",      Th.Headphones, "Звук и музыка",   "Audio & Music",     "DSP, озвучка, визуализатор, SFX", "DSP, dubbing, visualizer, SFX"),
        ("feeds",      Th.Block,      "Ленты и фильтры", "Feeds & Filters",   "SponsorBlock, реклама, ссылки",   "SponsorBlock, ads, links"),
        ("downloads",  Th.Download,   "Загрузки и кэш",  "Downloads & Cache", "Папка, кэш, быстрый старт",       "Folder, cache, quick-start"),
        ("account",    Th.Account,    "Аккаунт",         "Account",           "Вход YouTube, cookies",           "YouTube sign-in, cookies"),
        ("system",     Th.Globe,      "Сеть и система",  "Network & System",  "Прокси, регион, обновления",      "Proxy, region, updates"),
        ("dev",        "\uE943",      "Разработчикам",   "Developer",         "Логи загрузки, отладка, тайминги", "Load logs, debug, timings"),
    ];
    private string _cat = "player";
    private int _devLogFilter; // 0=all, 1=errors, 2=video, 3=dpi/net
    private int _devLogSeq = -1;
    private string[] _devLogSnap = [];
    private long _resetConfirmUntil;

    private long _cacheAt, _cacheBytes, _statsAt;
    private string _stats = "";
    private static string CacheName(int mb) => mb switch { 0 => L.T("Выключен", "Off"), < 1024 => mb + L.T(" МБ", " MB"), _ => (mb / 1024) + L.T(" ГБ", " GB") };

    // layout state for one Draw
    private float _x, _y, _w, _contentH = 900;
    private R _view;

    private void SelectCategory(string key)
    {
        bool hadQuery = _query.Length > 0;
        if (hadQuery) ClearSearch();
        if (_cat == key && !hadQuery) return;
        _cat = key;
        if (_cat != "system") { _proxy?.Hide(); _hl?.Hide(); _gl?.Hide(); }
        if (_cat != "audio") { _flacFolder?.Hide(); _subUrl?.Hide(); _subUser?.Hide(); _subPass?.Hide(); }
        UI.ScrollReset(_scroll);
        _contentH = 600;
        App.Invalidate();
    }

    private bool Visible(float y, float h) => y + h >= _view.Y - 24 && y <= _view.Bottom + 24;

    private bool Matches(string? a, string? b = null, string? kw = null)
    {
        if (!_searching) return true;
        return SimdSearch.MatchesTerms(a, b, kw, 0, 0, _terms);
    }

    private bool MatchesPillGrid(string title, string hint, (string Key, string Ru, string En)[] items, string? kw)
    {
        if (!_searching) return true;
        for (int i = 0; i < _terms.Length; i++)
        {
            var t = _terms[i];
            bool hit = SimdSearch.ContainsFolded(title, t)
                    || SimdSearch.ContainsFolded(hint, t)
                    || (kw != null && SimdSearch.ContainsFolded(kw, t));
            if (!hit)
            {
                for (int j = 0; j < items.Length; j++)
                {
                    if (SimdSearch.ContainsFolded(items[j].Ru, t)
                        || SimdSearch.ContainsFolded(items[j].En, t)
                        || SimdSearch.ContainsFolded(items[j].Key, t))
                    {
                        hit = true;
                        break;
                    }
                }
            }
            if (!hit) return false;
        }
        return true;
    }

    private bool MatchesThemes()
    {
        if (!_searching) return true;
        const string baseKw = "тема темы оформление цвет акцент палитра светлая тёмная темная theme themes color accent palette dark light";
        for (int i = 0; i < _terms.Length; i++)
        {
            var t = _terms[i];
            bool hit = SimdSearch.ContainsFolded(baseKw, t);
            if (!hit)
            {
                foreach (var (grp, items) in Themes.Groups)
                {
                    if (SimdSearch.ContainsFolded(grp, t)) { hit = true; break; }
                    for (int j = 0; j < items.Length; j++)
                    {
                        if (SimdSearch.ContainsFolded(items[j].Name, t)) { hit = true; break; }
                    }
                    if (hit) break;
                }
            }
            if (!hit) return false;
        }
        return true;
    }

    private void EnsureCatHeader()
    {
        if (!_searching) return;
        if (_pendingCat is { } c)
        {
            _pendingCat = null;
            if (_matchCount > 0) _y += 14f;
            if (Visible(_y, 32f))
            {
                var ic = new R(_x, _y + 3f, 24f, 24f);
                Gfx.Fill(ic, Gfx.Fade(Th.Brand, 0.16f), Gfx.Corner(6));
                Gfx.Icon(c.Icon, ic, 12f, Th.Brand);
                Gfx.Draw(L.T(c.Ru, c.En), _x + 32f, _y + 4f, 14.5f, Th.Text, 600, _w - 40f, 1);
            }
            _y += 34f;
        }
        _matchCount++;
    }

    private void Section(string title)
    {
        if (_searching) return;
        _y += 18;
        if (Visible(_y, 30)) Gfx.Draw(title, _x, _y, 16, Th.Text, 600);
        _y += 30;
    }

    private R Row(string label, string? hint = null, float h = 50, float reserveRight = 250, int hintLines = 1, string? badge = null, uint badgeCol = 0)
    {
        var r = new R(_x, _y, _w, h);
        if (Visible(_y, h))
        {
            Gfx.FillFrosted(r, Th.Card, 10, opacity: 0.46f, border: true);
            float maxTextW = MathF.Max(120, _w - reserveRight);
            float badgeTotalW = 0;
            TextRun? badgeRun = null;
            if (!string.IsNullOrEmpty(badge))
            {
                badgeRun = Gfx.Text(badge, 11f, 600);
                badgeTotalW = badgeRun.W + 14f + 8f;
            }
            float labelMaxW = MathF.Max(100, maxTextW - badgeTotalW);
            float labelY = _y + (hint == null ? (h - 19) / 2 : 8);
            var t = Gfx.Draw(label, _x + 16, labelY, 14, Th.Text, 400, labelMaxW);
            if (badgeRun != null)
            {
                uint col = badgeCol != 0 ? badgeCol : Th.Warn;
                float bx = _x + 16 + t.W + 8f;
                float bh = 18f;
                float bw = badgeRun.W + 14f;
                if (bx + bw <= _x + _w - reserveRight + 16f)
                {
                    var br = new R(bx, labelY + (t.H - bh) * 0.5f, bw, bh);
                    Gfx.Fill(br, Gfx.Fade(col, 0.16f), 9f);
                    Gfx.Stroke(br, Gfx.Fade(col, 0.36f), 9f, 1f);
                    Gfx.Draw(badgeRun, br.X + 7f, br.Y + (bh - badgeRun.H) * 0.5f, col);
                }
            }
            if (hint != null) Gfx.Draw(hint, _x + 16, _y + 8 + t.H + 1, 12, Th.Sub, 400, maxTextW, hintLines);
        }
        _y += h + 6;
        return r;
    }

    private void ToggleRow(string key, string label, bool value, Action<bool> set, string? hint = null, string? kw = null, string? badge = null, uint badgeCol = 0)
    {
        if (!Matches(label, hint, kw)) return;
        EnsureCatHeader();
        var r = Row(label, hint, hint == null ? 50 : 58, 90, badge: badge, badgeCol: badgeCol);
        if (Visible(r.Y, r.H) && UI.Toggle(UI.Id("set:" + key), new R(r.X, r.Y, r.W - 16, r.H), value)) { set(!value); Saved(); }
    }

    /// <summary>Wrapping pill selector inside a frosted settings card — never crowds or clips at any zoom/language.</summary>
    private void PillGridRow(string key, string title, string hint, (string Key, string Ru, string En)[] items, string activeKey, Action<string> onPick, string? kw = null)
    {
        if (!MatchesPillGrid(title, hint, items, kw)) return;
        EnsureCatHeader();
        float pad = 16, maxW = _w - pad * 2, pillH = 30, gap = 7;
        // Measure total wrapped height first
        float cx = 0; int rows = 1;
        for (int i = 0; i < items.Length; i++)
        {
            float pw = UI.PillWidth(null, L.T(items[i].Ru, items[i].En)) - 4;
            if (cx > 0 && cx + pw > maxW) { cx = 0; rows++; }
            cx += pw + gap;
        }
        float h = 50 + rows * (pillH + gap) + 6;
        var r = new R(_x, _y, _w, h);
        if (Visible(_y, h))
        {
            Gfx.FillFrosted(r, Th.Card, 10, opacity: 0.46f, border: true);
            var t = Gfx.Draw(title, _x + pad, _y + 9, 14, Th.Text, 500, maxW);
            Gfx.Draw(hint, _x + pad, _y + 9 + t.H + 1, 12, Th.Sub, 400, maxW);
            float px = _x + pad, py = _y + 48;
            for (int i = 0; i < items.Length; i++)
            {
                var it = items[i];
                var lbl = L.T(it.Ru, it.En);
                float pw = UI.PillWidth(null, lbl) - 4;
                if (px > _x + pad && px + pw > _x + _w - pad) { px = _x + pad; py += pillH + gap; }
                bool on = activeKey == it.Key;
                var br = new R(px, py, pw, pillH);
                Gfx.Fill(br, on ? Th.Brand : Th.A(0.10f), Gfx.Corner(pillH / 2));
                if (on && AppSettings.Current.UiNeonGlow) Gfx.NeonGlow(br, Gfx.Corner(pillH / 2), Th.Brand, 0.65f);
                if (!on) UI.Glow(UI.Id("set:" + key + ":" + it.Key), br, Gfx.Corner(pillH / 2), UI.Hover(br));
                var tr = Gfx.Text(lbl, 12.5f, on ? 600 : 500);
                Gfx.Draw(tr, br.X + (br.W - tr.W) / 2, Gfx.Snap(br.Y + (br.H - tr.H) / 2), on ? Th.OnBrand : Th.Text);
                if (UI.Click(UI.Id("set:" + key + ":" + it.Key), br))
                {
                    var picked = it.Key;
                    onPick(picked);
                    Saved();
                    App.Invalidate();
                }
                px += pw + gap;
            }
        }
        _y += h + 6;
    }

    private void ChoiceRow(string key, string label, string current, IEnumerable<string> options, Action<string> set, string? kw = null)
    {
        if (!Matches(label, Cards.QualityName(current), kw)) return;
        EnsureCatHeader();
        var r = Row(label, null, 50, 220);
        if (!Visible(r.Y, r.H)) return;
        var text = Cards.QualityName(current);
        var w = UI.PillWidth(null, text);
        if (UI.Pill(UI.Id("set:" + key), r.Right - w - 14, r.Y + 8, 34, null, text, out _))
            Menus.Popup(options.Select(o => new MenuItem(Cards.QualityName(o), () => { set(o); Saved(); }, null, o == current)).ToList());
    }

    private void DrawSearchBox(R box)
    {
        bool hot = (_searchEdit?.Focused ?? false) || _query.Length > 0;
        float rad = Gfx.Corner(10);
        Gfx.Fill(box, Th.Field, rad);
        Gfx.Stroke(box, hot ? Gfx.Fade(Th.Brand, 0.80f) : Th.Line, rad, hot ? 1.3f : 1f);
        Gfx.Icon(Th.Search, new R(box.X + 8f, box.Y, 22f, box.H), 13f, hot ? Th.Brand : Th.Sub);
        _searchEdit?.Place(box, 32, _query.Length > 0 ? 34 : 10);
        if (_query.Length > 0)
        {
            var clrR = new R(box.Right - 28f, box.Y + (box.H - 24f) * 0.5f, 24f, 24f);
            if (UI.IconButton(UI.Id("set:srchclr"), clrR, Th.Close, 10.5f, Th.Sub))
                ClearSearch();
        }
    }

    private void EditInRow(Edit? e, R row, float width)
    {
        if (e == null) return;
        if (!Visible(row.Y, row.H)) { e.Hide(); return; }
        var box = new R(row.Right - width - 14, row.Y + 8, width, row.H - 16);
        Gfx.Fill(box, Th.Field, 8);
        if (e.Focused) Gfx.Stroke(box, Gfx.Fade(Th.Brand, 0.8f), 8, 1.2f);
        e.Place(box, 12, 12);
    }

    public void Draw(R r)
    {
        var s = AppSettings.Current;
        _searchEdit?.SetPlaceholder(L.T("Поиск настроек…", "Search settings…"));
        _proxy?.SetPlaceholder(L.T("пусто = системный прокси; пример: socks5://127.0.0.1:1080", "empty = system proxy; e.g. socks5://127.0.0.1:1080"));
        _gl?.SetPlaceholder(L.T("по IP", "by IP"));

        _searching = _terms.Length > 0;
        if (!_searching && _cat != "system") { _proxy?.Hide(); _hl?.Hide(); _gl?.Hide(); }
        if (!_searching && _cat != "audio") { _flacFolder?.Hide(); _subUrl?.Hide(); _subUser?.Hide(); _subPass?.Hide(); }
        if (!UI.Down && _dragSfxVol)
        {
            _dragSfxVol = false;
            Sfx.RebuildBuffers();
            Sfx.Preview("click");
            Saved();
        }

        bool sideNav = r.W >= 820f;
        float contentX, contentY, contentW, contentHView;

        if (sideNav)
        {
            float navX = r.X + 20f;
            float navW = 246f;
            float navY = r.Y + 12f;
            Gfx.Draw(L.T("Настройки", "Settings"), navX + 6f, navY, 22, Th.Text, 600);
            var searchR = new R(navX, navY + 36f, navW, 34f);
            DrawSearchBox(searchR);
            float cardY = searchR.Bottom + 10f;
            const float itemH = 50f, itemGap = 4f, cardPad = 8f;
            float navCardH = cardPad * 2 + SettingsCats.Length * itemH + (SettingsCats.Length - 1) * itemGap;
            var navBox = new R(navX, cardY, navW, MathF.Min(navCardH, MathF.Max(120f, r.Bottom - cardY - 12f)));
            Gfx.FillFrosted(navBox, Th.Panel, Gfx.Corner(14), opacity: 0.56f, border: true);

            float iy = cardY + cardPad;
            for (int i = 0; i < SettingsCats.Length; i++)
            {
                var c = SettingsCats[i];
                bool active = !_searching && _cat == c.Key;
                var ir = new R(navX + cardPad, iy, navW - cardPad * 2, itemH);
                var cid = UI.Id("setcat:" + c.Key);
                bool over = UI.Hover(ir);
                float sel = UI.Smooth(cid ^ 0x5151, active ? 1f : 0f, 22f);
                if (sel > 0.01f)
                {
                    Gfx.Fill(ir, Gfx.Fade(Th.Brand, 0.14f * sel), Gfx.Corner(10));
                    Gfx.Stroke(ir, Gfx.Fade(Th.Brand, 0.42f * sel), Gfx.Corner(10), 1f);
                    Gfx.Fill(new R(ir.X + 3f, ir.Y + 11f, 3f, ir.H - 22f), Gfx.Fade(Th.Brand, sel), 1.5f);
                }
                if (!active) UI.Glow(cid, ir, Gfx.Corner(10), over);

                var iconBox = new R(ir.X + 12f, ir.Y + (ir.H - 30f) * 0.5f, 30f, 30f);
                Gfx.Fill(iconBox, active ? Gfx.Fade(Th.Brand, 0.22f) : Th.A(0.07f), Gfx.Corner(8));
                Gfx.Icon(c.Icon, iconBox, 14f, active ? Th.Brand : (over ? Th.Text : Th.Icon));

                float tx = iconBox.Right + 10f;
                float tw = ir.Right - tx - 8f;
                Gfx.Draw(L.T(c.Ru, c.En), tx, ir.Y + 7f, 13.5f, active ? Th.Text : (over ? Th.Text : Gfx.Mix(Th.Text, Th.Sub, 0.15f)), active ? 600 : 500, tw, 1);
                Gfx.Draw(L.T(c.SubRu, c.SubEn), tx, ir.Y + 26f, 11f, Th.Dim, 400, tw, 1);

                if (UI.Click(cid, ir)) SelectCategory(c.Key);
                iy += itemH + itemGap;
            }

            contentX = navX + navW + 20f;
            contentY = r.Y;
            contentW = r.Right - contentX - 4f;
            contentHView = r.H;
        }
        else
        {
            float padX = 20f;
            float ty = r.Y + 10f;
            Gfx.Draw(L.T("Настройки", "Settings"), r.X + padX, ty, 22, Th.Text, 600);
            float sw = MathF.Min(320f, MathF.Max(180f, r.W - padX * 2 - 150f));
            DrawSearchBox(new R(r.Right - padX - sw, ty - 1f, sw, 32f));
            ty += 38f;
            float px = r.X + padX, maxRight = r.Right - padX;
            const float ph = 32f, gap = 6f;
            for (int i = 0; i < SettingsCats.Length; i++)
            {
                var c = SettingsCats[i];
                var lbl = L.T(c.Ru, c.En);
                float pw = UI.PillWidth(c.Icon, lbl);
                if (px > r.X + padX && px + pw > maxRight) { px = r.X + padX; ty += ph + gap; }
                bool on = !_searching && _cat == c.Key;
                if (UI.Pill(UI.Id("setcatm:" + c.Key), px, ty, ph, c.Icon, lbl, out _, accent: on))
                    SelectCategory(c.Key);
                px += pw + gap;
            }
            ty += ph + 10f;
            Gfx.Fill(new R(r.X + padX, ty, r.W - padX * 2, 1f), Th.Line);
            contentX = r.X;
            contentY = ty + 4f;
            contentW = r.W - 4f;
            contentHView = MathF.Max(120f, r.Bottom - contentY);
        }

        _view = new R(contentX, contentY, contentW, contentHView);
        var scroll = UI.BeginScroll(_scroll, _view, _contentH);
        _x = sideNav ? contentX + 4f : contentX + 20f;
        _w = MathF.Min(860f, contentW - (sideNav ? 28f : 44f));
        _y = contentY + 12f - scroll;

        if (_searching)
        {
            _matchCount = 0;
            _pendingCat = null;
            if (Visible(_y, 44f))
            {
                var hdrIcon = new R(_x, _y + 2f, 34f, 34f);
                Gfx.Fill(hdrIcon, Gfx.Fade(Th.Brand, 0.16f), Gfx.Corner(10));
                Gfx.Icon(Th.Search, hdrIcon, 15f, Th.Brand);
                Gfx.Draw(L.T($"Поиск: «{_query}»", $"Search: \"{_query}\""), _x + 44f, _y + 1f, 18.5f, Th.Text, 600, _w - 150f, 1);
                Gfx.Draw(L.T("Совпадения по всем разделам настроек", "Matching settings across all categories"), _x + 44f, _y + 23f, 12f, Th.Sub, 400, _w - 150f, 1);
                var clrLbl = L.T("Сбросить", "Clear");
                var cw = UI.PillWidth(Th.Close, clrLbl);
                if (UI.Pill(UI.Id("set:srchclr2"), _x + _w - cw, _y + 3f, 32f, Th.Close, clrLbl, out _))
                    ClearSearch();
            }
            _y += 48f;

            for (int ci = 0; ci < SettingsCats.Length; ci++)
            {
                var cat = SettingsCats[ci];
                _pendingCat = (cat.Key, cat.Icon, cat.Ru, cat.En);
                switch (cat.Key)
                {
                    case "player": DrawCatPlayer(s); break;
                    case "appearance": DrawCatAppearance(s); break;
                    case "audio": DrawCatAudio(s); break;
                    case "feeds": DrawCatFeeds(s); break;
                    case "downloads": DrawCatDownloads(s); break;
                    case "account": DrawCatAccount(s); break;
                    case "system": DrawCatSystem(s); break;
                    case "dev": DrawCatDev(s); break;
                }
            }
            _pendingCat = null;

            if (_matchCount == 0)
            {
                var emptyBox = new R(_x, _y + 8f, _w, 134f);
                if (Visible(emptyBox.Y, emptyBox.H))
                {
                    Gfx.FillFrosted(emptyBox, Th.Card, 12, opacity: 0.48f, border: true);
                    Gfx.Icon(Th.Search, new R(emptyBox.X + emptyBox.W * 0.5f - 18f, emptyBox.Y + 18f, 36f, 36f), 22f, Th.Dim);
                    var t1 = Gfx.Text(L.T("Ничего не найдено", "No matching settings"), 15.5f, 600);
                    Gfx.Draw(t1, emptyBox.X + (emptyBox.W - t1.W) * 0.5f, emptyBox.Y + 60f, Th.Text);
                    var t2 = Gfx.Text(L.T("Попробуйте другое слово (на русском или английском)", "Try another keyword (in Russian or English)"), 12.5f, 400);
                    Gfx.Draw(t2, emptyBox.X + (emptyBox.W - t2.W) * 0.5f, emptyBox.Y + 84f, Th.Sub);
                }
                _y += 150f;
            }
        }
        else
        {
            var activeCat = SettingsCats.FirstOrDefault(c => c.Key == _cat);
            if (activeCat.Key == null) activeCat = SettingsCats[0];
            if (Visible(_y, 50f))
            {
                var hdrIcon = new R(_x, _y + 2f, 36f, 36f);
                Gfx.Fill(hdrIcon, Gfx.Fade(Th.Brand, 0.16f), Gfx.Corner(10));
                Gfx.Icon(activeCat.Icon, hdrIcon, 16f, Th.Brand);
                Gfx.Draw(L.T(activeCat.Ru, activeCat.En), _x + 46f, _y, 20, Th.Text, 600, _w - 50f, 1);
                Gfx.Draw(L.T(activeCat.SubRu, activeCat.SubEn), _x + 46f, _y + 25f, 12.5f, Th.Sub, 400, _w - 50f, 1);
            }
            _y += 52f;

            switch (_cat)
            {
                case "appearance": DrawCatAppearance(s); break;
                case "audio": DrawCatAudio(s); break;
                case "feeds": DrawCatFeeds(s); break;
                case "downloads": DrawCatDownloads(s); break;
                case "account": DrawCatAccount(s); break;
                case "system": DrawCatSystem(s); break;
                case "dev": DrawCatDev(s); break;
                default: DrawCatPlayer(s); break;
            }
        }

        var needH = _y + 44f + scroll - contentY;
        if (MathF.Abs(needH - _contentH) > 1f) { _contentH = needH; UI.Animate(); }
        UI.EndScroll();
    }

    private void DrawCatAccount(AppSettings s)
    {
        var logged = CookieStore.IsLoggedIn;
        var curAcc = AccountMenu.Current;
        var accTitle = logged
            ? (curAcc is { Name.Length: > 0 } ? L.T($"Активный аккаунт: {curAcc.Name}", $"Active account: {curAcc.Name}") : L.T("Вы вошли в YouTube", "Signed in to YouTube"))
            : L.T("Вы не вошли в аккаунт", "Not signed in");
        var accHint = logged ? L.T("Простой вход в 1 клик через изолированное окно браузера, Firefox, буфер обмена или cookies.txt.", "Easy 1-click sign-in via isolated browser window, Firefox, clipboard, or cookies.txt.")
                             : L.T("Войдите в Google в 1 клик — подписки, история и рекомендации подтянутся автоматически.", "Sign in to Google in 1 click — subscriptions, history, and recommendations sync automatically.");
        if (Matches(accTitle, accHint, "аккаунт вход выйти войти youtube google логин account sign in login logout switch"))
        {
            EnsureCatHeader();
            var addLabel = logged ? L.T("Добавить аккаунт", "Add account") : L.T("Войти в YouTube", "Sign in to YouTube");
            var outLabel = L.T("Выйти", "Sign out");
            var accsLabel = L.T($"Аккаунты ({AccountMenu.Saved.Count})", $"Accounts ({AccountMenu.Saved.Count})");
            float accReserve = 36 + UI.PillWidth(logged ? Th.Add : Th.Account, addLabel)
                + (logged ? UI.PillWidth(null, outLabel) + 8 : 0)
                + (AccountMenu.Saved.Count > 0 ? UI.PillWidth(Th.Account, accsLabel) + 8 : 0);
            var acc = Row(accTitle, accHint, 58, accReserve);
            if (Visible(acc.Y, acc.H))
            {
                float bx = acc.Right - 14;
                if (logged)
                {
                    var lw = UI.PillWidth(null, outLabel); bx -= lw;
                    if (UI.Pill(UI.Id("set:logout"), bx, acc.Y + 12, 34, null, outLabel, out _)) App.Post(Shell.Logout);
                    bx -= 8;
                }
                var aw = UI.PillWidth(logged ? Th.Add : Th.Account, addLabel); bx -= aw;
                if (UI.Pill(UI.Id("set:login"), bx, acc.Y + 12, 34, logged ? Th.Add : Th.Account, addLabel, out _, accent: true))
                    App.Post(LoginModal.Show);
                if (AccountMenu.Saved.Count > 0)
                {
                    var swW = UI.PillWidth(Th.Account, accsLabel); bx -= swW + 8;
                    if (UI.Pill(UI.Id("set:accs"), bx, acc.Y + 12, 34, Th.Account, accsLabel, out _))
                    {
                        var list = AccountMenu.Saved.Select(a => new MenuItem(
                            (a.Name.Length > 0 ? a.Name : a.Handle) + (a.Handle.Length > 0 && a.Name.Length > 0 ? $" ({a.Handle})" : ""),
                            () => AccountMenu.SwitchTo(a.Id),
                            check: logged && a.Id == AccountMenu.ActiveId,
                            icon: Th.Account)).ToList();
                        list.Add(MenuItem.Sep);
                        list.Add(new(L.T("Войти / добавить аккаунт…", "Sign in / add account…"), LoginModal.Show, icon: Th.Add));
                        Menus.Popup(list);
                    }
                }
            }
        }
        var impTitle = L.T("Быстрый импорт сессии", "Quick session import");
        var impHint = L.T("Импорт из Firefox (1 клик), вставка cookies из буфера обмена или файл cookies.txt.", "1-click Firefox import, paste cookies from clipboard, or load cookies.txt.");
        if (Matches(impTitle, impHint, "импорт сессия куки cookies firefox буфер import session clipboard"))
        {
            EnsureCatHeader();
            var imp = Row(impTitle, impHint, 54, 410);
            if (Visible(imp.Y, imp.H))
            {
                float bx = imp.Right - 14;
                var ckLbl = "cookies.txt";
                var w2 = UI.PillWidth(Th.Folder, ckLbl); bx -= w2;
                if (UI.Pill(UI.Id("set:ck"), bx, imp.Y + 10, 34, Th.Folder, ckLbl, out _))
                    App.Post(() => Dialogs.PickFileAsync("cookies.txt / JSON\0*.txt;*.json\0\0", BrowserLogin.ImportFromFile));
                bx -= 8;
                var clipLbl = L.T("Из буфера", "Clipboard");
                var wClip = UI.PillWidth(Th.Copy, clipLbl); bx -= wClip;
                if (UI.Pill(UI.Id("set:ckclip"), bx, imp.Y + 10, 34, Th.Copy, clipLbl, out _))
                    App.Post(BrowserLogin.ImportFromClipboard);
                if (BrowserLogin.HasFirefox)
                {
                    bx -= 8;
                    var ffLbl = "Firefox";
                    var wFf = UI.PillWidth(Th.Globe, ffLbl); bx -= wFf;
                    if (UI.Pill(UI.Id("set:ckff"), bx, imp.Y + 10, 34, Th.Globe, ffLbl, out _))
                        App.Post(BrowserLogin.ImportFromFirefox);
                }
            }
        }
    }

    private void DrawCatAppearance(AppSettings s)
    {
        var langTitle = L.T("Язык интерфейса", "App language");
        var langHint = L.T("Меняет язык всех меню, настроек и кнопок FluxTube мгновенно без перезапуска", "Switches all FluxTube menus, settings, and labels instantly without restart");
        if (Matches(langTitle, langHint, "язык русский english language ui interface"))
        {
            EnsureCatHeader();
            var langRow = Row(langTitle, langHint, 58, 240);
            if (Visible(langRow.Y, langRow.H))
            {
                float lx = langRow.Right - 14;
                for (int li = AppLangs.Length - 1; li >= 0; li--)
                {
                    var (lc, ll) = AppLangs[li];
                    var lw = UI.PillWidth(null, ll); lx -= lw;
                    bool on = L.Code == lc;
                    if (UI.Pill(UI.Id("set:uilang:" + lc), lx, langRow.Y + 12, 34, null, ll, out _, accent: on) && !on)
                    {
                        s.UiLanguage = lc;
                        Saved();
                        Shell.OnLanguageChanged();
                    }
                    lx -= 8;
                }
            }
        }

        if (MatchesThemes())
        {
            EnsureCatHeader();
            _y += ThemePicker.Draw(_x, _y, _w);
        }

        PillGridRow("vtheme", L.T("Адаптация тем под видео (Live)", "Live video theme adaptation"),
            L.T("При просмотре видео цвета подстраиваются в реал-тайме под текущий кадр; в режиме «Только звук» — по превьюшке", "Adapts colors in real-time to the current video frame; uses the thumbnail in audio-only mode"),
            VideoThemeModes, s.VideoThemeAdapt, v => { s.VideoThemeAdapt = v; Themes.OnAdaptationModeChanged(); },
            "адаптация тема цвет видео live theme adapt thumbnail");

        var ctTitle = L.T("Конструктор и мутация тем", "Theme studio & mutator");
        var ctHint = L.T("Мутируйте в 1 клик, сохраните текущий вид как тему или правьте код (ПКМ по теме)", "Mutate in 1 click, save your current look as a theme, or edit code (right-click theme)");
        if (Matches(ctTitle, ctHint, "конструктор мутация тема код сохранить theme studio mutate code custom"))
        {
            EnsureCatHeader();
            var customThemeRow = Row(ctTitle, ctHint, 58, 415);
            if (Visible(customThemeRow.Y, customThemeRow.H))
            {
                float tx = customThemeRow.Right - 14;
                var tdLbl = L.T("Папка", "Folder");
                var tdW = UI.PillWidth(Th.Folder, tdLbl); tx -= tdW;
                if (UI.Pill(UI.Id("set:tdir"), tx, customThemeRow.Y + 12, 34, Th.Folder, tdLbl, out _))
                    W.Open(Themes.CustomDir);
                tx -= 8;
                var teLbl = L.T("Код / сохранить вид…", "Code / save look…");
                var teW = UI.PillWidth(Th.Add, teLbl); tx -= teW;
                if (UI.Pill(UI.Id("set:tedit"), tx, customThemeRow.Y + 12, 34, Th.Add, teLbl, out _))
                    App.Post(() => ThemeCodeEditor.Show(Themes.CaptureCurrentLook()));
                tx -= 8;
                var mutLbl = L.T("Мутировать", "Mutate");
                var mutW = UI.PillWidth(Th.Refresh, mutLbl); tx -= mutW;
                if (UI.Pill(UI.Id("set:tmut"), tx, customThemeRow.Y + 12, 34, Th.Refresh, mutLbl, out _, accent: true))
                {
                    Themes.MutateCurrent();
                    Shell.Toast(L.T("Тема мутирована! Нажмите «Код / сохранить вид…», чтобы сохранить её.", "Theme mutated! Click \"Code / save look…\" to save it."), Th.Good, 2800);
                }
            }
        }

        ToggleRow("tautostyle", L.T("Авто-стиль при выборе темы", "Auto-apply theme style preset"), s.ThemeAutoStyle, v => s.ThemeAutoStyle = v,
            L.T("Включено: темы вроде Ультра Кавай, MiSide, RE Requiem и Неон сами включают свой фон, узор, углы и шрифт", "On: themes like Ultra Kawaii, MiSide, RE Requiem & Neon automatically set their backdrop, pattern, corners & font"),
            "автостиль авто стиль тема preset theme auto style");

        Section(L.T("Фон, стекло и обои", "Backdrop, Glass & Wallpaper"));
        PillGridRow("frost", L.T("Стиль фона и стекла", "Backdrop & glass style"),
            L.T("Запекается на GPU один раз (~0.04 мс/кадр). Комбинируется с обоями и узорами.", "Pre-baked once on GPU (~0.04 ms/frame). Stacks freely with wallpapers & patterns."),
            FrostedModes, s.FrostedGlass, v => s.FrostedGlass = v,
            "фон стекло матовое градиент backdrop glass frosted matte mesh");

        PillGridRow("gshader", L.T("Шейдер стекла и графики (GPU)", "Glass & graphics shader (GPU)"),
            L.T("Живой Stencil-блюр под панелями, преломление жидкого стекла, тун-шейдер с контуром, постеризация или штриховка (~0.15 мс GPU)", "Live stencil-masked panel blur, liquid glass refraction, anime toon cel+ink, posterize, or hand-drawn sketch (~0.15 ms GPU)"),
            GlassShaders, s.UiGlassShader, v => s.UiGlassShader = v,
            "шейдер стекло графика gpu blur блюр liquid toon poster sketch");

        PillGridRow("bgpat", L.T("Узор (паттерн) на фон", "Background pattern"),
            L.T("Бесшовный векторный GPU-тайл (~0.02 мс/кадр, 0% CPU). Работает на стекле, обоях и чистом фоне.", "Seamless vector GPU tile (~0.02 ms/frame, 0% CPU). Works on glass, wallpapers, and solid backgrounds."),
            BgEngine.Patterns, s.BgPattern, v => s.BgPattern = v,
            "узор паттерн фон background pattern tile");

        if (!string.IsNullOrEmpty(s.BgPattern) && s.BgPattern != "none")
        {
            var ptTitle = L.T("Настройки узора", "Pattern tuning");
            var ptHint = L.T("Прозрачность, размер тайла и расцветка узора (двойной неон использует 2 акцента темы)", "Opacity, tile size, and pattern coloring (Dual Neon alternates both theme accents)");
            if (Matches(ptTitle, ptHint, "узор паттерн прозрачность размер расцветка pattern opacity scale tint"))
            {
                EnsureCatHeader();
                var patCfgRow = Row(ptTitle, ptHint, 58, 520);
                if (Visible(patCfgRow.Y, patCfgRow.H))
                {
                    float px = patCfgRow.Right - 14;
                    for (int ti = BgEngine.PatternTints.Length - 1; ti >= 0; ti--)
                    {
                        var (tk, tru, ten) = BgEngine.PatternTints[ti];
                        var tl = L.T(tru, ten);
                        var tw = UI.PillWidth(null, tl); px -= tw;
                        bool on = s.BgPatternTint == tk;
                        if (UI.Pill(UI.Id("set:ptint:" + tk), px, patCfgRow.Y + 13, 32, null, tl, out _, accent: on))
                        { s.BgPatternTint = tk; Saved(); App.Invalidate(); }
                        px -= 6;
                    }
                    px -= 6;
                    for (int si = BgEngine.PatternScales.Length - 1; si >= 0; si--)
                    {
                        var (sc, slbl) = BgEngine.PatternScales[si];
                        float swBtn = 32; px -= swBtn;
                        bool on = MathF.Abs(s.BgPatternScale - sc) < 0.12f;
                        var sr = new R(px, patCfgRow.Y + 13, swBtn, 32);
                        Gfx.Fill(sr, on ? Th.Brand : Th.A(0.10f), Gfx.Corner(16));
                        if (!on) UI.Glow(UI.Id("set:psc:" + si), sr, Gfx.Corner(16), UI.Hover(sr));
                        var str = Gfx.Text(slbl, 12, 600);
                        Gfx.Draw(str, sr.X + (sr.W - str.W) / 2, sr.Y + (sr.H - str.H) / 2, on ? Th.OnBrand : Th.Text);
                        if (UI.Click(UI.Id("set:psc:" + si), sr)) { s.BgPatternScale = sc; Saved(); App.Invalidate(); }
                        px -= 5;
                    }
                    px -= 6;
                    var opPlus = new R(px - 30, patCfgRow.Y + 14, 30, 30);
                    Gfx.Fill(opPlus, Th.A(0.10f), 15);
                    if (UI.IconButton(UI.Id("set:pop+"), opPlus, Th.Add, 11)) { s.BgPatternOpacity = Math.Clamp(s.BgPatternOpacity + 0.04f, 0.04f, 0.55f); Saved(); App.Invalidate(); }
                    px -= 36;
                    var opTxt = Gfx.Text($"{(int)MathF.Round(s.BgPatternOpacity * 100)}%", 12.5f, 600);
                    Gfx.Draw(opTxt, px - opTxt.W, patCfgRow.Y + (patCfgRow.H - opTxt.H) / 2, Th.Text);
                    px -= opTxt.W + 8;
                    var opMinus = new R(px - 30, patCfgRow.Y + 14, 30, 30);
                    Gfx.Fill(opMinus, Th.A(0.10f), 15);
                    if (UI.IconButton(UI.Id("set:pop-"), opMinus, "\uE738", 11)) { s.BgPatternOpacity = Math.Clamp(s.BgPatternOpacity - 0.04f, 0.04f, 0.55f); Saved(); App.Invalidate(); }
                }
            }
        }

        var hasWall = !string.IsNullOrWhiteSpace(s.BgImagePath) && File.Exists(s.BgImagePath);
        var wallTitle = L.T("Своя картинка на фон (обои)", "Custom background image (wallpaper)");
        var wallHint = hasWall
            ? L.T($"Файл: {Path.GetFileName(s.BgImagePath)} · Загружается в GPU 1 раз (~0.04 мс/кадр)", $"File: {Path.GetFileName(s.BgImagePath)} · Cached on GPU once (~0.04 ms/frame)")
            : L.T("Поставьте любое фото (PNG/JPG/WEBP) на фон вместо стекла или вместе со стеклом и узорами", "Use any image (PNG/JPG/WEBP) as wallpaper instead of glass or layered with glass & patterns");
        if (Matches(wallTitle, wallHint, "обои картинка фото фон wallpaper background image png jpg"))
        {
            EnsureCatHeader();
            var wallRow = Row(wallTitle, wallHint, 58, 300);
            if (Visible(wallRow.Y, wallRow.H))
            {
                float wx = wallRow.Right - 14;
                if (hasWall)
                {
                    var clrLbl = L.T("Убрать", "Clear");
                    var clrW = UI.PillWidth(Th.Close, clrLbl); wx -= clrW;
                    if (UI.Pill(UI.Id("set:wallclr"), wx, wallRow.Y + 12, 34, Th.Close, clrLbl, out _))
                    { s.BgImagePath = ""; BgEngine.InvalidateWallpaper(); Saved(); }
                    wx -= 8;
                }
                var pickLbl = L.T("Выбрать фото…", "Choose image…");
                var pickW = UI.PillWidth(Th.Folder, pickLbl); wx -= pickW;
                if (UI.Pill(UI.Id("set:wallpick"), wx, wallRow.Y + 12, 34, Th.Folder, pickLbl, out _, accent: !hasWall))
                {
                    string imgFilter = L.T("Картинки (PNG, JPG, WEBP, BMP)\0*.png;*.jpg;*.jpeg;*.webp;*.bmp\0Все файлы\0*.*\0\0",
                        "Images (PNG, JPG, WEBP, BMP)\0*.png;*.jpg;*.jpeg;*.webp;*.bmp\0All files\0*.*\0\0");
                    App.Post(() => Dialogs.PickFileAsync(imgFilter, file =>
                    {
                        s.BgImagePath = file;
                        BgEngine.InvalidateWallpaper();
                        Saved();
                        Shell.Toast(L.T("Обои применены!", "Wallpaper applied!"), Th.Good, 2000);
                    }));
                }
            }
        }
        if (hasWall)
        {
            var wcTitle = L.T("Яркость и размытие обоев", "Wallpaper opacity & blur");
            var wcHint = L.T("Размытие запекается на GPU один раз — 0% нагрузки при прокрутке", "Blur is pre-baked once on GPU — zero cost during scrolling");
            if (Matches(wcTitle, wcHint, "обои яркость размытие блюр wallpaper opacity blur"))
            {
                EnsureCatHeader();
                var wallCfg = Row(wcTitle, wcHint, 56, 460);
                if (Visible(wallCfg.Y, wallCfg.H))
                {
                    float wx = wallCfg.Right - 14;
                    for (int bi = BgEngine.WallpaperBlurs.Length - 1; bi >= 0; bi--)
                    {
                        var (bv, bru, ben) = BgEngine.WallpaperBlurs[bi];
                        var bl = L.T(bru, ben);
                        var bw = UI.PillWidth(null, bl); wx -= bw;
                        bool on = MathF.Abs(s.BgImageBlur - bv) < 2f;
                        if (UI.Pill(UI.Id("set:wblur:" + bi), wx, wallCfg.Y + 12, 32, null, bl, out _, accent: on))
                        { s.BgImageBlur = bv; Saved(); App.Invalidate(); }
                        wx -= 6;
                    }
                    wx -= 8;
                    var wpPlus = new R(wx - 30, wallCfg.Y + 13, 30, 30);
                    Gfx.Fill(wpPlus, Th.A(0.10f), 15);
                    if (UI.IconButton(UI.Id("set:wop+"), wpPlus, Th.Add, 11)) { s.BgImageOpacity = Math.Clamp(s.BgImageOpacity + 0.08f, 0.10f, 0.95f); Saved(); App.Invalidate(); }
                    wx -= 36;
                    var wopTxt = Gfx.Text($"{(int)MathF.Round(s.BgImageOpacity * 100)}%", 12.5f, 600);
                    Gfx.Draw(wopTxt, wx - wopTxt.W, wallCfg.Y + (wallCfg.H - wopTxt.H) / 2, Th.Text);
                    wx -= wopTxt.W + 8;
                    var wpMinus = new R(wx - 30, wallCfg.Y + 13, 30, 30);
                    Gfx.Fill(wpMinus, Th.A(0.10f), 15);
                    if (UI.IconButton(UI.Id("set:wop-"), wpMinus, "\uE738", 11)) { s.BgImageOpacity = Math.Clamp(s.BgImageOpacity - 0.08f, 0.10f, 0.95f); Saved(); App.Invalidate(); }
                }
            }
        }

        Section(L.T("Геометрия, шрифт и эффекты", "Geometry, Font & Effects"));
        PillGridRow("corners", L.T("Форма углов интерфейса", "UI corner geometry"),
            L.T("Острые 0px (RE / Alien / Монохром), стандартные или мягкие скруглённые (Кавай / MiSide)", "Sharp 0px (RE / Alien / Swiss), standard, or bubbly rounded (Kawaii / MiSide)"),
            CornerStyles, s.UiCornerStyle, v => s.UiCornerStyle = v,
            "углы скругление геометрия corners radius sharp round ios");

        PillGridRow("cards", L.T("Стиль рамок и карточек", "Card & panel frame style"),
            L.T("Пунктирные рамки как в Kawaii, строгие рамки RE/Alien, ч/б брутализм или неоновый контур", "Kawaii dashed borders, crisp RE/Alien frames, Swiss brutalist shadows, or neon rim"),
            CardStyles, s.UiCardStyle, v => s.UiCardStyle = v,
            "рамки карточки контур card frame border dashed brutal neon");

        PillGridRow("font", L.T("Шрифт интерфейса", "UI typography font"),
            L.T("Мгновенно меняет шрифт всего приложения без перезапуска", "Switches typography across the entire app instantly without restart"),
            FontPresets, s.UiFont, v => { s.UiFont = v; Gfx.ClearTextCache(); },
            "шрифт текст font typography");

        ToggleRow("neonglow", L.T("Неоновое свечение интерфейса (Neon Glow)", "UI Neon Glow"), s.UiNeonGlow, v => s.UiNeonGlow = v,
            L.T("Дёшевый GPU-ореол вокруг активных кнопок, поиска и индикаторов (~0.01 мс/кадр)", "Ultra-cheap GPU neon halo around active pills, search bar & indicators (~0.01 ms/frame)"),
            "неон свечение ореол neon glow halo");

        ToggleRow("mblur", L.T("Motion Blur интерфейса (GPU)", "UI Motion Blur (GPU)"), s.UiMotionBlur, v => s.UiMotionBlur = v,
            L.T("Аппаратное направленное размытие в движении при скролле, переходах страниц и свайпе Shorts", "Hardware-accelerated directional motion blur on scrolling, page transitions, and Shorts swipes"),
            "размытие движение блюр motion blur scroll");
        if (s.UiMotionBlur)
        {
            var mbTitle = L.T("Сила Motion Blur", "Motion Blur strength");
            var mbHint = L.T("Регулирует интенсивность размытия при быстром движении интерфейса", "Controls blur intensity during fast UI motion");
            if (Matches(mbTitle, mbHint, "сила motion blur блюр размытие strength light medium cinema"))
            {
                EnsureCatHeader();
                var mbRow = Row(mbTitle, mbHint, 54, 340);
                if (Visible(mbRow.Y, mbRow.H))
                {
                    float mx = mbRow.Right - 14;
                    for (int mi = MotionBlurStrengths.Length - 1; mi >= 0; mi--)
                    {
                        var (mk, mru, men) = MotionBlurStrengths[mi];
                        var ml = L.T(mru, men);
                        var mw = UI.PillWidth(null, ml); mx -= mw;
                        bool on = s.UiMotionBlurStrength == mk;
                        if (UI.Pill(UI.Id("set:mbs:" + mk), mx, mbRow.Y + 10, 34, null, ml, out _, accent: on))
                        {
                            s.UiMotionBlurStrength = mk;
                            Saved();
                            App.Invalidate();
                        }
                        mx -= 8;
                    }
                }
            }
        }

        var zTitle = L.T("Масштаб интерфейса", "Interface zoom");
        var zHint = L.T("Как в браузере: Ctrl + колёсико мыши, Ctrl + / − или Ctrl + 0 для сброса", "Like a browser: Ctrl + wheel, Ctrl + / −, or Ctrl + 0 to reset");
        if (Matches(zTitle, zHint, "масштаб зум размер zoom scale dpi ctrl"))
        {
            EnsureCatHeader();
            var zr = Row(zTitle, zHint, 58, 220);
            if (Visible(zr.Y, zr.H))
            {
                float bx = zr.Right - 14;
                var zp = new R(bx - 34, zr.Y + 12, 34, 34);
                Gfx.Fill(zp, Th.A(0.1f), 17);
                if (UI.IconButton(UI.Id("set:zplus"), zp, Th.Add, 12)) Shell.AdjustZoom(0.10f);
                bx -= 40;
                var zLabel = $"{(int)MathF.Round(s.UiScale * 100)}%";
                var zw = UI.PillWidth(null, zLabel);
                bx -= zw;
                if (UI.Pill(UI.Id("set:zval"), bx, zr.Y + 12, 34, null, zLabel, out _))
                    Menus.Popup(ZoomPresets.Select(p => new MenuItem($"{(int)MathF.Round(p * 100)}%", () => Shell.SetZoom(p), check: MathF.Abs(s.UiScale - p) < 0.02f)).ToList());
                bx -= 40;
                var zm = new R(bx, zr.Y + 12, 34, 34);
                Gfx.Fill(zm, Th.A(0.1f), 17);
                if (UI.IconButton(UI.Id("set:zminus"), zm, "\uE738", 12)) Shell.AdjustZoom(-0.10f);
            }
        }
        ToggleRow("side", L.T("Скрыть боковую панель", "Collapse sidebar"), s.SidebarCollapsed, v => s.SidebarCollapsed = v, L.T("Также переключается кнопкой меню сверху слева или Ctrl+B", "Also toggled by top-left menu button or Ctrl+B"), "боковая панель сайдбар скрыть sidebar collapse ctrl+b");
        ToggleRow("ambient", L.T("Подсветка видео (Ambient Mode)", "Video glow (Ambient Mode)"), s.AmbientMode, v => s.AmbientMode = v, L.T("Мягкое GPU-свечение вокруг плеера в цветах текущей сцены (обычные видео и Shorts)", "Soft GPU glow around the player matching the current scene (videos & Shorts)"), "подсветка свечение видео ambient mode glow");
        PillGridRow("eff", L.T("Атмосферные и сезонные эффекты", "Ambient & seasonal effects"),
            L.T("Гирлянда и снег, Хэллоуин, лепестки Кавай или неоновые искры (0% нагрузки когда выключено)", "Snow & string lights, Halloween, Kawaii petals, or Neon laser sparks (0% idle cost when off)"),
            SeasonalEffects, s.SeasonalEffect, v => s.SeasonalEffect = v,
            "эффекты сезонные снег гирлянда новый год хэллоуин кавай неон seasonal snow halloween kawaii neon");
    }

    private void DrawCatPlayer(AppSettings s)
    {
        PillGridRow("pstyle", L.T("Стиль плеера", "Player style"),
            L.T("Плавающая стеклянная панель в стиле приложения или классическая панель YouTube (запоминается)", "Floating glass dock matching app style, or classic YouTube bottom bar (saved)"),
            PlayerStyles, s.PlayerStyle, v => { s.PlayerStyle = v; Shell.PushPlayerState(); },
            "стиль плеер osc панель player style flux youtube");
        ChoiceRow("pq", L.T("Качество по умолчанию", "Default quality"), s.PlayerQuality, AppSettings.Qualities.Where(q => q != "audio"), v => { s.PlayerQuality = v; Resolver.Instance.Invalidate(); QuickStream.Invalidate(); },
            "качество разрешение 4k 8k 1080 1440 2160 quality resolution player");
        PillGridRow("wheelact",
            L.T("Колёсико мыши при наведении на видео", "Mouse wheel over video"),
            L.T("Действие колёсика над обычным видео, Shorts (скролл листает ленту) и сценой «Только звук»", "Wheel action over regular video, Shorts (scroll flips the feed), and Audio-Only stage"),
            VideoWheelActions, s.EffectiveVideoWheelAction, v => { s.VideoWheelAction = v; s.WheelVolumeOnVideo = v == "volume"; },
            "колесо колёсико мыши скролл прокрутка громкость скорость wheel mouse scroll volume speed");
        ToggleRow("shiftframe", L.T("Shift + колёсико: покадровая прокрутка видео", "Shift + wheel: frame-by-frame scrubbing"), s.ShiftWheelFrameStep, v => s.ShiftWheelFrameStep = v,
            L.T("Зажмите Shift и крутите колёсико над плеером, чтобы точно листать видео по одному кадру (счётчик кадров и мс)", "Hold Shift and scroll over the player to step frame by frame with frame counter & exact timestamp"),
            "shift колесо кадр покадровая frame step scrub");
        ToggleRow("rmb", L.T("Правая кнопка мыши ставит паузу", "Right-click pauses video"), s.RightClickPause, v => { s.RightClickPause = v; Shell.PushPlayerState(); }, L.T("Выключено: правая кнопка по видео открывает меню", "Off: right-clicking the video opens the context menu"), "правая кнопка пкм пауза rmb right click pause menu");
        ToggleRow("iosmotion", L.T("Сглаживание видео (iOS Apple ProMotion)", "Video smoothing (iOS Apple ProMotion)"), s.AppleSmoothMotion,
            v => { s.AppleSmoothMotion = v; MpvPlayer.Instance.ApplySettings(); },
            L.T("Плавная GPU-интерполяция кадров и синхронизация с экраном как на iPhone / iPad ProMotion (убирает рывки 24/30 fps)",
                "Smooth GPU frame interpolation & VSync display cadence like iPhone / iPad ProMotion (eliminates 24/30 fps judder)"),
            "сглаживание интерполяция плавность кадры fps motion promotion apple ios vsync лаги",
            badge: L.T("Могут быть лаги в плеере", "May cause player lag"), badgeCol: Th.Warn);
        ToggleRow("suspvid", L.T("Не декодировать видео при сворачивании и в фоне", "Suspend video decode when minimized/hidden"), s.AutoSuspendVideoWhenHidden, v => s.AutoSuspendVideoWhenHidden = v, L.T("Когда окно свёрнуто или открыта другая вкладка, видео не рендерится (0% GPU), звук продолжает играть", "Suspends video decoding (0% GPU) when minimized or on another tab while audio continues"), "декодирование фон сворачивание gpu suspend decode background minimized");
        ToggleRow("shov", L.T("Подпись Shorts поверх видео при наведении", "Shorts title overlay on hover"), s.ShortsInfoOverlay, v => { s.ShortsInfoOverlay = v; Shell.PushPlayerState(); }, L.T("Включено: когда панель Shorts скрыта, канал и название появляются поверх видео при наведении.", "On: when the Shorts side panel is hidden, channel & title appear over the video on hover."), "шортс shorts подпись наведение overlay");
        ToggleRow("ap", L.T("Автовоспроизведение следующего", "Autoplay next video"), s.Autoplay, v => s.Autoplay = v, null, "автовоспроизведение следующее autoplay next");
        ToggleRow("tabplay", L.T("Автостарт видео при открытии вкладки", "Autoplay video when switching tabs"), s.AutoPlayOpenedTabs, v => s.AutoPlayOpenedTabs = v, L.T("Выключено: открытые в фоне и поставленные на паузу вкладки остаются на паузе при переключении", "Off: background or paused tabs stay paused when you switch to them"), "автостарт вкладки пауза tab autoplay background");
        ToggleRow("analytics", L.T("Аналитика видео и каналов (диаграммы и статистика)", "Video & Channel Analytics (charts & stats)"), s.AnalyticsEnabled,
            v => { s.AnalyticsEnabled = v; if (!v) AnalyticsPanel.Close(); },
            L.T("Добавляет кнопку «Аналитика» в верхней панели и на странице канала: графики, рейтинг, ER%, SEO-теги, SponsorBlock",
                "Adds an Analytics button in the top bar & on channels: charts, approval donut, ER%, SEO tags, and SponsorBlock"),
            "аналитика статистика графики диаграммы seo analytics charts stats");
    }

    private void DrawCatAudio(AppSettings s)
    {
        var curAudioTuple = AudioLangs.FirstOrDefault(a => a.Code == s.AudioLanguage);
        var curAudioName = curAudioTuple.Ru != null ? L.T(curAudioTuple.Ru, curAudioTuple.En) : s.AudioLanguage;
        var alTitle = L.T("Язык озвучки по умолчанию", "Default audio language");
        var alHint = L.T("Автоматически включает дубляж на выбранном языке, если он есть (субтитры не меняются)", "Automatically selects dubbed audio in your preferred language when available");
        if (Matches(alTitle, alHint, "язык озвучка дубляж аудио дорожка audio language dubbing track"))
        {
            EnsureCatHeader();
            var alr = Row(alTitle, alHint, 58, 260);
            if (Visible(alr.Y, alr.H))
            {
                var alw = UI.PillWidth(null, curAudioName);
                if (UI.Pill(UI.Id("set:audiolang"), alr.Right - alw - 14, alr.Y + 12, 34, null, curAudioName, out _))
                {
                    Menus.Popup(AudioLangs.Select(a =>
                    {
                        var label = L.T(a.Ru, a.En);
                        return new MenuItem(label, () =>
                        {
                            s.AudioLanguage = a.Code;
                            Saved();
                            QuickStream.Invalidate();
                            Resolver.Instance.Invalidate();
                            Shell.Toast(L.T("Озвучка по умолчанию: ", "Default audio: ") + label, Th.Good, 2400);
                        }, check: a.Code == s.AudioLanguage, icon: Th.Volume);
                    }).ToList());
                }
            }
        }
        var dspTitle = L.T("DSP Студия: Эквалайзер, Nightcore, Реверб, Бас", "DSP Studio: EQ, Nightcore, Reverb, Bass");
        var dspHint = L.T($"10 полос EQ, Nightcore / Slowed+Reverb, многоступенчатый реверб, Exciter и лимитер (Ctrl+E). Сейчас: {AudioDsp.DisplayPresetName(s)}",
            $"10-band EQ, Nightcore / Slowed+Reverb, studio reverb, Exciter & limiter (Ctrl+E). Active: {AudioDsp.DisplayPresetName(s)}");
        if (Matches(dspTitle, dspHint, "dsp студия эквалайзер eq nightcore slowed reverb бас bass limiter ctrl+e звук audio"))
        {
            EnsureCatHeader();
            var dspRow = Row(dspTitle, dspHint, 58, 220);
            if (Visible(dspRow.Y, dspRow.H))
            {
                var dLbl = L.T("Открыть студию…", "Open studio…");
                var dw = UI.PillWidth(Th.Headphones, dLbl);
                if (UI.Pill(UI.Id("set:dsp"), dspRow.Right - dw - 14, dspRow.Y + 12, 34, Th.Headphones, dLbl, out _, accent: s.AudioFxEnabled))
                    AudioStudioPanel.Show();
            }
        }
        ToggleRow("stablevol", L.T("Стабильная громкость (как на YouTube)", "Stable Volume (YouTube-style normalizer)"), s.StableVolume,
            v => { s.StableVolume = v; MpvPlayer.Instance.ApplyAudioDsp(); BgPlayers.ApplyAudioDsp(); },
            L.T("Мягко подтягивает тихую речь/шёпот и приглушает резкие крики и взрывы без клиппинга", "Smoothly lifts quiet voices and tames sudden loud peaks without clipping"),
            "стабильная громкость нормализация компрессор выравнивание звук тихий громкий stable volume normalizer compressor");
        ToggleRow("audio8d", L.T("8D Аудио и реверберация в плеере", "8D Audio & Reverb in player"), s.PlayerAudio8D, v => { s.PlayerAudio8D = v; MpvPlayer.Instance.ApplyAudioDsp(); BgPlayers.ApplyAudioDsp(); }, L.T("Плавный 8D-эффект вращения звука и глубокая реверберация на видео и музыку (включается на лету)", "Smooth 8D spatial orbit and rich hall reverb on video & music (toggles live)"), "8d аудио звук реверберация reverb spatial audio");
        ToggleRow("audioonly", L.T("Режим «Только звук» (волны вместо видео, 0% GPU)", "Audio-only mode (visualizer, 0% GPU)"), s.AudioOnlyMode, _ => Shell.ToggleAudioOnlyMode(), L.T("Полностью отключает декодирование видео и показывает живые аудиоволны поверх обложки", "Disables video decoding completely and renders a live audio visualizer over cover art"), "только звук музыка волны аудио audio only music mode visualizer");
        ToggleRow("scwave", L.T("Кругляшки комментариев на плеере (и волна в музыке)", "SoundCloud comment avatars on player bar (wave in Music Mode)"), s.SoundCloudWave, v => { s.SoundCloudWave = v; Shell.PushPlayerState(); },
            L.T("В видео — аватарки комментариев над полоской плеера; в режиме «Только звук» — волна с отметкой самого громкого момента", "Comment avatars above the video seekbar; in Audio-Only mode, a waveform with the loudest-moment marker"),
            "soundcloud кругляшки аватарки комментарии волна wave comments");
        ToggleRow("videobeat", L.T("Тряска видео под бит", "Video shake on the beat"), s.VideoBeatShake,
            v => { if (s.VideoBeatShake != v) Shell.ToggleVideoBeatShake(); },
            L.T("Лёгкий толчок изображения на ударах баса. Отключается и кнопкой «Видео в бит» под плеером.",
                "Bass hits move the video image. Also toggle with Video beat below the player."),
            "тряска бит бас видео video beat shake bass");
        ToggleRow("bassshake", L.T("Тряска под бас в режиме «Только звук»", "Bass-reactive shake in Audio-Only mode"), s.MusicBassShake, v => s.MusicBassShake = v,
            L.T("Обложка, буквы заголовка, лайки, кругляшки на волне и кнопки независимо прыгают в такт музыке.", "Cover art, title letters, likes, waveform avatars and buttons bounce independently to the beat."),
            "тряска бас музыка только звук bass shake bounce music");
        ToggleRow("visuncap", L.T("Снять ограничение высоты визуализатора частот", "Remove frequency visualizer height limiter"), s.VisualizerUncapped, v => s.VisualizerUncapped = v,
            L.T("Отключает авто-лимитер частот — столбики и волны пробивают потолок на максимум в такт громкости", "Disables the auto-limiter ceiling so frequency bars & waves shoot freely to full height"),
            "визуализатор частоты высота лимитер visualizer uncapped limiter bars");
        var vbTitle = L.T("Сила (высота) визуализатора частот", "Frequency visualizer height / boost");
        var vbHint = L.T("Чем выше значение, тем сильнее и выше вылетают частоты вверх (60% – 300%)", "Higher values push frequency bars & waves dramatically higher (60% – 300%)");
        if (Matches(vbTitle, vbHint, "визуализатор сила высота буст частоты visualizer boost height"))
        {
            EnsureCatHeader();
            var vbRow = Row(vbTitle, vbHint, 56, 220);
            if (Visible(vbRow.Y, vbRow.H))
            {
                float vx = vbRow.Right - 14;
                var vpPlus = new R(vx - 30, vbRow.Y + 13, 30, 30);
                Gfx.Fill(vpPlus, Th.A(0.10f), 15);
                if (UI.IconButton(UI.Id("set:vb+"), vpPlus, Th.Add, 11)) { s.VisualizerBoost = Math.Clamp(MathF.Round((s.VisualizerBoost + 0.2f) * 10f) / 10f, 0.6f, 3.0f); Saved(); App.Invalidate(); }
                vx -= 38;
                var vbTxt = Gfx.Text($"{(int)MathF.Round(s.VisualizerBoost * 100)}%", 13, 600);
                Gfx.Draw(vbTxt, vx - vbTxt.W, vbRow.Y + (vbRow.H - vbTxt.H) / 2, Th.Text);
                vx -= vbTxt.W + 10;
                var vpMinus = new R(vx - 30, vbRow.Y + 13, 30, 30);
                Gfx.Fill(vpMinus, Th.A(0.10f), 15);
                if (UI.IconButton(UI.Id("set:vb-"), vpMinus, "\uE738", 11)) { s.VisualizerBoost = Math.Clamp(MathF.Round((s.VisualizerBoost - 0.2f) * 10f) / 10f, 0.6f, 3.0f); Saved(); App.Invalidate(); }
            }
        }

        Section(L.T("Личный ULTRA FLAC (локальная папка и Navidrome)", "Personal ULTRA FLAC (Local Folder & Navidrome)"));
        ToggleRow("losslessauto", L.T("Авто-поиск ULTRA FLAC для музыки", "Auto-upgrade music to ULTRA FLAC"), s.LosslessAutoUpgrade, v => s.LosslessAutoUpgrade = v,
            L.T("Сначала ищет в вашей локальной папке и личном Navidrome (0 мс), затем в публичных источниках", "Checks your local folder and personal Navidrome first (0 ms), then public sources"),
            "flac lossless ultra navidrome subsonic музыка качество");
        var lfTitle = L.T("Папка хранения FLAC-треков (постоянный кэш)", "FLAC storage folder (permanent cache)");
        var lfHint = L.T("Сюда автоматически сохраняются скачанные FLAC и отсюда мгновенно включаются без серверов (можно несколько через ;)", "Downloaded FLACs are saved here permanently and loaded in 0ms even when servers are offline (semicolon-separated)");
        if (Matches(lfTitle, lfHint, "flac папка музыка локальная nas local folder lossless"))
        {
            EnsureCatHeader();
            EditInRow(_flacFolder, Row(lfTitle, lfHint, 58, 390), 360);
        }
        else _flacFolder?.Hide();

        var suTitle = L.T("Сервер Navidrome / Subsonic (URL)", "Navidrome / OpenSubsonic server URL");
        var suHint = L.T("Ваш личный FLAC-сервер в локальной сети (напр. http://192.168.1.100:4533)", "Your personal LAN/NAS FLAC server (e.g. http://192.168.1.100:4533)");
        if (Matches(suTitle, suHint, "navidrome subsonic сервер url nas flac lossless"))
        {
            EnsureCatHeader();
            EditInRow(_subUrl, Row(suTitle, suHint, 58, 390), 360);
        }
        else _subUrl?.Hide();

        var snTitle = L.T("Navidrome — логин", "Navidrome — username");
        var snHint = L.T("Имя пользователя в Navidrome / Subsonic", "Username for your Navidrome / Subsonic account");
        if (Matches(snTitle, snHint, "navidrome subsonic логин user username"))
        {
            EnsureCatHeader();
            EditInRow(_subUser, Row(snTitle, snHint, 54, 240), 210);
        }
        else _subUser?.Hide();

        var spTitle = L.T("Navidrome — пароль", "Navidrome — password");
        var spHint = L.T("Пароль от аккаунта Navidrome (передаётся как salted MD5 токен)", "Navidrome password (sent as salted MD5 Subsonic token)");
        if (Matches(spTitle, spHint, "navidrome subsonic пароль password"))
        {
            EnsureCatHeader();
            EditInRow(_subPass, Row(spTitle, spHint, 54, 240), 210);
        }
        else _subPass?.Hide();

        var stTitle = L.T("Статус FLAC-серверов и хранилища", "FLAC servers & storage status");
        var snap = LosslessResolver.GetStatusSnapshot();
        string autoHint = !string.IsNullOrEmpty(_flacProbeSummary)
            ? _flacProbeSummary
            : string.Join("  ·  ", [
                snap.LocalConfigured
                    ? L.T($"Папка: {snap.LocalTrackCount} FLAC (0 мс, без лимитов)", $"Folder: {snap.LocalTrackCount} FLAC (0 ms, unlimited)")
                    : L.T("Папка: не задана", "Folder: not set"),
                snap.SubsonicConfigured
                    ? (snap.SubsonicHasAuth ? L.T("Navidrome: готов (LAN, без лимитов)", "Navidrome: ready (LAN, unlimited)") : L.T("Navidrome: нужен логин/пароль", "Navidrome: needs login"))
                    : L.T("Navidrome: выкл", "Navidrome: off"),
                snap.PublicPlayableCount > 0
                    ? L.T($"Публичные: {snap.PublicPlayableCount} (лимиты)", $"Public: {snap.PublicPlayableCount} (rate-limited)")
                    : L.T("Публичные: 0 (офлайн)", "Public: 0 (offline)")
            ]);
        if (Matches(stTitle, autoHint, "flac серверы статус ограничения лимиты папка сеть navidrome public servers status"))
        {
            EnsureCatHeader();
            var stRow = Row(stTitle, autoHint, 60, 180);
            if (Visible(stRow.Y, stRow.H))
            {
                var pLbl = _flacProbing ? L.T("Проверка…", "Probing…") : L.T("Проверить", "Probe");
                var pw = UI.PillWidth(Th.Refresh, pLbl);
                if (UI.Pill(UI.Id("set:flacprobe"), stRow.Right - pw - 14, stRow.Y + 13, 34, Th.Refresh, pLbl, out _) && !_flacProbing)
                {
                    _flacProbing = true;
                    App.Invalidate();
                    _ = Task.Run(async () =>
                    {
                        var res = await LosslessResolver.ProbeAllSourcesAsync();
                        App.Post(() =>
                        {
                            _flacProbeSummary = res;
                            _flacProbing = false;
                            Shell.Toast(res, 0xFF20F0BEu, 4200);
                            App.Invalidate();
                        });
                    });
                }
            }
        }

        Section(L.T("Звуки интерфейса (SFX)", "UI Sound Effects (SFX)"));
        ToggleRow("sfx", L.T("Звуки интерфейса (Silent Hill / MGS)", "UI Sound Effects (Silent Hill / MGS)"), s.UiSounds, v => { s.UiSounds = v; if (v) Sfx.Tab(); }, L.T("Отдельные тактильные звуки на клик, открытие видео, лайк, канал, громкость, вкладки и тумблеры", "Tactile sound effects for clicks, opening videos, likes, channels, volume, tabs, and toggles"), "звуки интерфейса sfx клик silent hill mgs ui sounds click");
        var svTitle = L.T("Громкость звуков интерфейса", "UI sounds volume");
        var svHint = L.T("Увеличьте (до 300%) или убавьте громкость стандартных и своих звуков", "Boost (up to 300%) or lower built-in and custom UI sound volume");
        if (Matches(svTitle, svHint, "громкость звуки интерфейса sfx volume ui sounds"))
        {
            EnsureCatHeader();
            var sfxVolRow = Row(svTitle, svHint, 58, 300);
            if (Visible(sfxVolRow.Y, sfxVolRow.H))
            {
                int sv = Math.Clamp(s.UiSoundsVolume, 10, 300);
                float bx = sfxVolRow.Right - 14;
                var plusR = new R(bx - 30, sfxVolRow.Y + 14, 30, 30);
                Gfx.Fill(plusR, Th.A(0.1f), 15);
                if (UI.IconButton(UI.Id("set:svplus"), plusR, Th.Add, 11))
                {
                    s.UiSoundsVolume = Math.Clamp(sv + 15, 10, 300);
                    Sfx.RebuildBuffers(); Sfx.Preview("click"); Saved();
                }
                bx -= 36;
                var svTxt = Gfx.Text($"{sv}%", 12.5f, 600);
                Gfx.Draw(svTxt, bx - svTxt.W, sfxVolRow.Y + (sfxVolRow.H - svTxt.H) / 2, Th.Text);
                bx -= 48;
                float slW = 136, slX = bx - slW;
                var slHit = new R(slX - 4, sfxVolRow.Y + 12, slW + 8, 34);
                var slHot = UI.Hover(slHit) || _dragSfxVol;
                if (UI.Pressed && UI.Hover(slHit)) _dragSfxVol = true;
                if (_dragSfxVol)
                {
                    int nv = (int)MathF.Round((10 + Math.Clamp((UI.MX - slX) / slW, 0, 1) * 290) / 5f) * 5;
                    if (nv != s.UiSoundsVolume)
                    {
                        s.UiSoundsVolume = Math.Clamp(nv, 10, 300);
                        if (UI.Now - _lastSfxVolAt > 90) { _lastSfxVolAt = UI.Now; Sfx.RebuildBuffers(); Sfx.Preview("volume"); }
                    }
                }
                if (slHot) UI.Hand();
                float frac = (s.UiSoundsVolume - 10) / 290f;
                UI.Progress(new R(slX, sfxVolRow.Y + 27, slW, slHot ? 6 : 4), frac, Th.A(0.22f), Th.Brand);
                Gfx.Circle(slX + slW * frac, sfxVolRow.Y + 29, slHot ? 6.5f : 5f, Th.Text);
                var minusR = new R(slX - 36, sfxVolRow.Y + 14, 30, 30);
                Gfx.Fill(minusR, Th.A(0.1f), 15);
                if (UI.IconButton(UI.Id("set:svminus"), minusR, "\uE738", 11))
                {
                    s.UiSoundsVolume = Math.Clamp(sv - 15, 10, 300);
                    Sfx.RebuildBuffers(); Sfx.Preview("click"); Saved();
                }
            }
        }
        ToggleRow("sfx8d", L.T("Реверберация звуков интерфейса", "UI sound reverb"), s.UiSoundsReverb8D, v => { s.UiSoundsReverb8D = v; Sfx.RebuildBuffers(); Sfx.Preview("video_open"); }, L.T("Короткое мягкое эхо по центру для стандартных и своих звуков", "Subtle centered hall tail for built-in and custom UI sounds"), "реверберация эхо sfx звуки reverb ui sound");

        var scTitle = L.T("Свои звуки интерфейса (WAV / MP3 / OGG / FLAC / ZIP)", "Custom UI sounds (WAV / MP3 / OGG / FLAC / ZIP)");
        var scHint = s.CustomSfx.Count > 0 ? L.T($"Заменено звуков: {s.CustomSfx.Count} из {Sfx.Slots.Length}. Можно закинуть сразу .zip архив со звуками.", $"Custom sounds: {s.CustomSfx.Count} of {Sfx.Slots.Length}. You can also import a .zip soundpack.")
                                           : L.T("Замените отдельные события или загрузите готовый .zip звуковой пак целиком", "Replace individual UI events or import a complete .zip soundpack");
        if (Matches(scTitle, scHint, "свои звуки пак zip wav mp3 ogg flac sfx custom soundpack"))
        {
            EnsureCatHeader();
            var sfxCustomRow = Row(scTitle, scHint, 58, 430);
            if (Visible(sfxCustomRow.Y, sfxCustomRow.H))
            {
                float sfxX = sfxCustomRow.Right - 14;
                if (s.CustomSfx.Count > 0)
                {
                    var rsl = L.T("Сбросить", "Reset");
                    var rsw = UI.PillWidth(Th.Restart, rsl);
                    sfxX -= rsw;
                    if (UI.Pill(UI.Id("set:sfxreset"), sfxX, sfxCustomRow.Y + 12, 34, Th.Restart, rsl, out _)) App.Post(Sfx.ResetAll);
                    sfxX -= 8;
                }
                var glbl = _sfxGuideOpen ? L.T("Скрыть гайд", "Hide guide") : L.T("Гайд имён", "Naming guide");
                var gw = UI.PillWidth(Th.Info, glbl);
                sfxX -= gw;
                if (UI.Pill(UI.Id("set:sfxguide"), sfxX, sfxCustomRow.Y + 12, 34, Th.Info, glbl, out _))
                    _sfxGuideOpen = !_sfxGuideOpen;
                sfxX -= 8;

                var csl = L.T("По одному…", "Per event…");
                var csw = UI.PillWidth(Th.Volume, csl);
                sfxX -= csw;
                if (UI.Pill(UI.Id("set:sfxpick"), sfxX, sfxCustomRow.Y + 12, 34, Th.Volume, csl, out _))
                {
                    string audioFilter = L.T("Аудиофайлы (WAV, MP3, OGG, FLAC, M4A)\0*.wav;*.mp3;*.ogg;*.flac;*.m4a;*.opus;*.aac\0Все файлы\0*.*\0\0",
                        "Audio files (WAV, MP3, OGG, FLAC, M4A)\0*.wav;*.mp3;*.ogg;*.flac;*.m4a;*.opus;*.aac\0All files\0*.*\0\0");
                    var menu = new List<MenuItem>();
                    foreach (var (slotKey, slotLabel) in Sfx.Slots)
                    {
                        var k = slotKey;
                        var hasCustom = s.CustomSfx.TryGetValue(k, out var cname) && !string.IsNullOrEmpty(cname);
                        var sub = new List<MenuItem>
                        {
                            new(L.T("Выбрать свой файл…", "Choose audio file…"), () => App.Post(() => Dialogs.PickFileAsync(audioFilter, f => Sfx.SetCustom(k, f))), icon: Th.Folder),
                            new(L.T("Прослушать", "Preview"), () => Sfx.Preview(k), icon: Th.Play),
                        };
                        if (hasCustom) sub.Add(new(L.T("Сбросить на стандартный", "Reset to default"), () => Sfx.ResetSlot(k), icon: Th.Restart, danger: true));
                        menu.Add(new(hasCustom ? $"{slotLabel}  ·  {cname}" : slotLabel, null, sub, check: hasCustom, icon: Th.Volume));
                    }
                    if (s.CustomSfx.Count > 0)
                    {
                        menu.Add(MenuItem.Sep);
                        menu.Add(new(L.T("Сбросить все на стандартные", "Reset all to defaults"), Sfx.ResetAll, icon: Th.Restart, danger: true));
                    }
                    Menus.Popup(menu);
                }
                sfxX -= 8;

                var zlbl = L.T("Архив .zip…", "Import .zip…");
                var zw2 = UI.PillWidth(Th.Download, zlbl);
                sfxX -= zw2;
                if (UI.Pill(UI.Id("set:sfxzip"), sfxX, sfxCustomRow.Y + 12, 34, Th.Download, zlbl, out _, accent: true))
                    App.Post(() => Dialogs.PickFileAsync("ZIP (*.zip)\0*.zip\0\0", Sfx.ImportZip));
            }

            if (_sfxGuideOpen)
            {
                var guideRun = Gfx.Text(Sfx.NamingGuide, 12.5f, 400, _w - 36);
                float gh = guideRun.H + 54;
                var gBox = new R(_x, _y, _w, gh);
                if (Visible(_y, gh))
                {
                    Gfx.Fill(gBox, Th.Card, 10);
                    Gfx.Stroke(gBox, Gfx.Fade(Th.Brand, 0.35f), 10);
                    Gfx.Draw(L.T("Мини-гайд: как назвать файлы внутри ZIP-архива", "Quick guide: file names inside your ZIP pack"), _x + 16, _y + 12, 13.5f, Th.Text, 600);
                    var cpLbl = L.T("Копировать список", "Copy list");
                    var cpW = UI.PillWidth(Th.Copy, cpLbl);
                    if (UI.Pill(UI.Id("set:sfxcopy"), gBox.Right - cpW - 12, _y + 7, 28, Th.Copy, cpLbl, out _))
                        Cards.CopyText(Sfx.NamingGuide, L.T("Список имён звуков скопирован", "Sound names copied"));
                    Gfx.Draw(guideRun, _x + 16, _y + 40, Th.Sub);
                }
                _y += gh + 8;
            }
        }
    }

    private void DrawCatFeeds(AppSettings s)
    {
        var sabTitle = L.T("Блокировка рекламы в Shorts", "Shorts Ad Blocker");
        var sbAdsHint = ShortsAdBlocker.BlockedSessionCount > 0
            ? L.T($"Рекламные слоты, платные промо, erid/«Реклама», SponsorBlock и казино/промокоды · Скрыто за сессию: {ShortsAdBlocker.BlockedSessionCount}",
                  $"Ad slots, paid promos, SponsorBlock full-sponsor & affiliate spam · Blocked this session: {ShortsAdBlocker.BlockedSessionCount}")
            : L.T("Скрывает и автопропускает рекламные Shorts, платные интеграции, erid-рекламу, SponsorBlock и промокоды",
                  "Filters and auto-skips ad Shorts, paid promotions, SponsorBlock full sponsors, and promo spam");
        if (Matches(sabTitle, sbAdsHint, "реклама блок блокировка шортс shorts adblock erid promo"))
        {
            EnsureCatHeader();
            var sabRow = Row(sabTitle, sbAdsHint, 58, 320);
            if (Visible(sabRow.Y, sabRow.H))
            {
                float sx = sabRow.Right - 14;
                for (int si = ShortsAdModes.Length - 1; si >= 0; si--)
                {
                    var (sk, sru, sen) = ShortsAdModes[si];
                    var sl = L.T(sru, sen);
                    var sw = UI.PillWidth(null, sl); sx -= sw;
                    bool on = s.ShortsAdBlock == sk;
                    if (UI.Pill(UI.Id("set:sab:" + sk), sx, sabRow.Y + 12, 34, null, sl, out _, accent: on))
                    {
                        s.ShortsAdBlock = sk;
                        Saved();
                        App.Invalidate();
                    }
                    sx -= 8;
                }
            }
        }

        ToggleRow("sb", "SponsorBlock", s.SponsorBlock, v => s.SponsorBlock = v, L.T("Пропускать рекламные вставки авторов (выделяются жирной зелёной полосой на таймлайне)", "Auto-skip creator sponsor segments (highlighted in green on the timeline)"), "спонсорблок спонсор реклама пропуск sponsorblock sponsor ad skip");
        var catTitle = L.T("Что пропускать", "Categories to skip");
        if (Matches(catTitle, null, "спонсор спонсорблок самореклама подпишись заставки концовки sponsorblock sponsor selfpromo interaction intro outro skip"))
        {
            EnsureCatHeader();
            var cr = Row(catTitle, null, 50, 560);
            if (Visible(cr.Y, cr.H))
            {
                float cx = cr.Right - 14;
                for (int ci = Cats.Length - 1; ci >= 0; ci--)
                {
                    var (key, ru, en) = Cats[ci];
                    var name = L.T(ru, en);
                    var on = s.SponsorCategories.Contains(key);
                    cx -= UI.PillWidth(null, name);
                    if (UI.Pill(UI.Id("set:cat:" + key), cx, cr.Y + 9, 32, null, name, out _, on ? Gfx.Fade(Th.Brand, 0.85f) : Th.A(0.08f), on ? Th.OnBrand : Th.Sub))
                    {
                        s.SponsorCategories = on ? s.SponsorCategories.Where(c => c != key).ToArray() : [.. s.SponsorCategories, key];
                        Saved();
                    }
                    cx -= 6;
                }
            }
        }

        ToggleRow("rd", L.T("Показывать дизлайки", "Show dislikes"), s.ReturnDislikes, v => s.ReturnDislikes = v, L.T("Return YouTube Dislike (в обычных видео и Shorts)", "Return YouTube Dislike (in videos & Shorts)"), "дизлайки лайки dislikes return youtube dislike");
        ToggleRow("hs", L.T("Скрывать Shorts в лентах", "Hide Shorts in feeds"), s.HideShorts, v => s.HideShorts = v, null, "шортс скрыть лента hide shorts feeds");
        ToggleRow("mw", L.T("Отмечать просмотренное в истории YouTube", "Mark watched in YouTube history"), s.MarkWatched, v => s.MarkWatched = v, L.T("Рекомендации учитывают ваши просмотры", "Keeps YouTube recommendations synced with your watches"), "история просмотрено рекомендации history watched");

        Section(L.T("Поиск и скрытые каналы", "Search & Hidden Channels"));
        ToggleRow("strict", L.T("Только по теме", "On-topic only"), s.SearchStrict, v => s.SearchStrict = v, L.T("В выдаче остаются видео, где слова запроса есть в названии или у канала", "Keeps only videos matching your query words in the title or channel name"), "поиск строгий тема search strict on-topic");
        var brTitle = L.T("Скрытые каналы", "Hidden channels");
        var brHint = s.BlockedChannels.Length == 0 ? L.T("Скрыть канал можно из меню любого видео (правый клик)", "Hide any channel via right-click menu on a video")
                                                   : L.T($"Скрыто каналов: {s.BlockedChannels.Length}. Они не появляются в поиске и рекомендациях.", $"Hidden channels: {s.BlockedChannels.Length}. Excluded from search, feeds, and Shorts.");
        if (Matches(brTitle, brHint, "скрытые каналы бан блок вернуть hidden blocked channels restore"))
        {
            EnsureCatHeader();
            var br = Row(brTitle, brHint, 58, 170);
            if (Visible(br.Y, br.H) && s.BlockedChannels.Length > 0)
            {
                var ubLbl = L.T("Вернуть все", "Restore all");
                var bw = UI.PillWidth(null, ubLbl);
                if (UI.Pill(UI.Id("set:unblock"), br.Right - bw - 14, br.Y + 12, 34, null, ubLbl, out _)) { s.BlockedChannels = []; Saved(); }
            }
        }

        Section(L.T("Перехват ссылок YouTube", "YouTube Link Routing"));
        bool routerOn = LinkRouter.IsSystemRouterActive();
        var fbName = LinkRouter.FriendlyBrowserName(s.FallbackBrowserCmd);
        var linkTitle = L.T("Открывать ссылки YouTube из Telegram и Windows", "Open YouTube links from Telegram & Windows");
        var linkHint = routerOn
            ? L.T($"Активно · ссылки YouTube из Telegram/Discord летят в FluxTube, остальные сайты → {fbName}", $"Active · YouTube links open in FluxTube, other sites → {fbName}")
            : L.T($"Выберите FluxTube в браузерах по умолчанию — YouTube из Telegram/Discord откроется сразу здесь, а остальные сайты → {fbName}", $"Set FluxTube as default browser — YouTube links from Telegram/Discord open here, all other sites → {fbName}");
        if (Matches(linkTitle, linkHint, "перехват ссылки браузер telegram discord windows link router default browser"))
        {
            EnsureCatHeader();
            var linkRow = Row(linkTitle, linkHint, 62, 240);
            if (Visible(linkRow.Y, linkRow.H))
            {
                var lLbl = routerOn ? L.T("Настройки Windows…", "Windows settings…") : L.T("Включить перехват…", "Enable router…");
                var lw = UI.PillWidth(Th.Link, lLbl);
                if (UI.Pill(UI.Id("set:linkrouter"), linkRow.Right - lw - 14, linkRow.Y + 14, 34, Th.Link, lLbl, out _, accent: !routerOn))
                    LinkRouter.OpenDefaultAppsForFluxTube();
            }
        }
        ToggleRow("clipyt", L.T("Автооткрытие скопированных ссылок YouTube", "Auto-open copied YouTube links"), s.AutoOpenCopiedYouTubeLinks, v => s.AutoOpenCopiedYouTubeLinks = v,
            L.T("Работает без смены браузера: скопируйте ссылку YouTube в Telegram/Discord (ПКМ → Копировать ссылку) — FluxTube откроет её сразу", "Works without changing default browser: copy any YouTube link in Telegram/Discord and FluxTube opens it immediately"),
            "буфер скопированные ссылки перехват автооткрытие clipboard copied links telegram discord");
    }

    private void DrawCatDownloads(AppSettings s)
    {
        var drTitle = L.T("Папка", "Folder");
        if (Matches(drTitle, s.DownloadDir, "папка загрузки скачать путь folder download directory path"))
        {
            EnsureCatHeader();
            var dr = Row(drTitle, s.DownloadDir, 58, 240);
            if (Visible(dr.Y, dr.H))
            {
                float bx = dr.Right - 14;
                var openLbl = L.T("Открыть", "Open");
                var ow = UI.PillWidth(null, openLbl); bx -= ow;
                if (UI.Pill(UI.Id("set:odir"), bx, dr.Y + 12, 34, null, openLbl, out _))
                {
                    try { Directory.CreateDirectory(s.DownloadDir); W.Open(s.DownloadDir); }
                    catch (Exception e) { Shell.Toast(L.T("Не удалось открыть папку: ", "Could not open folder: ") + e.Message, Th.Warn); }
                }
                var pickLbl = L.T("Выбрать…", "Browse…");
                var pw = UI.PillWidth(null, pickLbl); bx -= pw + 8;
                if (UI.Pill(UI.Id("set:pdir"), bx, dr.Y + 12, 34, null, pickLbl, out _))
                    App.Post(() => Dialogs.PickFolderAsync(L.T("Папка для загрузок", "Downloads folder"), d => { s.DownloadDir = d; Saved(); }));
            }
        }
        ChoiceRow("dq", L.T("Качество по умолчанию", "Default quality"), s.DownloadQuality, AppSettings.Qualities, v => s.DownloadQuality = v, "качество загрузки скачать download quality");
        ToggleRow("sbd", L.T("Вырезать спонсорские вставки из скачанных файлов", "Remove SponsorBlock segments from downloads"), s.SponsorBlockOnDownload, v => s.SponsorBlockOnDownload = v, null, "спонсор загрузки скачать sponsorblock download");

        Section(L.T("Кэш просмотренного", "Media Cache"));
        if (UI.Now - _cacheAt > 2000) { _cacheAt = UI.Now; ThreadPool.QueueUserWorkItem(_ => { try { _cacheBytes = MediaCache.TotalBytes(); } catch (Exception e) { Paths.Log("bg cache size: " + e.Message); } App.WakeUi(); }); }
        var lrTitle = L.T("Лимит на диске", "Disk limit");
        var lrHint = L.T("Часто включаемое (музыка) хранится долго; просмотренное один раз удаляется через неделю, а при переполнении уходит первым.", "Frequently replayed media (music) stays cached; one-off watches expire after a week or when full.");
        if (Matches(lrTitle, lrHint, "кэш кеш лимит диск память cache limit disk storage"))
        {
            EnsureCatHeader();
            var lr = Row(lrTitle, lrHint, 58, 170);
            if (Visible(lr.Y, lr.H))
            {
                var lim = CacheName(s.CacheLimitMb);
                var lw2 = UI.PillWidth(null, lim);
                if (UI.Pill(UI.Id("set:climit"), lr.Right - lw2 - 14, lr.Y + 12, 34, null, lim, out _))
                    Menus.Popup(CacheLimits.Select(mb => new MenuItem(CacheName(mb), () =>
                    {
                        s.CacheLimitMb = mb; Saved();
                        ThreadPool.QueueUserWorkItem(_ => { try { if (mb == 0) MediaCache.Clear(); else MediaCache.Enforce(); } catch (Exception e) { Paths.Log("bg cache limit: " + e.Message); } });
                    }, null, mb == s.CacheLimitMb)).ToList());
            }
        }
        var ur2Title = L.T("Сейчас занято", "Used space");
        var ur2Hint = L.T($"{Fmt.Size(_cacheBytes)} из {CacheName(s.CacheLimitMb)}. Потоки хранятся как их отдаёт YouTube (AV1/VP9 и Opus).",
            $"{Fmt.Size(_cacheBytes)} of {CacheName(s.CacheLimitMb)}. Streams are stored directly as served by YouTube (AV1/VP9 & Opus).");
        if (Matches(ur2Title, ur2Hint, "кэш кеш очистить занято место cache clear used space"))
        {
            EnsureCatHeader();
            var ur2 = Row(ur2Title, ur2Hint, 58, 150);
            if (Visible(ur2.Y, ur2.H))
            {
                var clrLbl = L.T("Очистить", "Clear");
                var cw2 = UI.PillWidth(null, clrLbl);
                if (UI.Pill(UI.Id("set:cclear"), ur2.Right - cw2 - 14, ur2.Y + 12, 34, null, clrLbl, out _))
                    ThreadPool.QueueUserWorkItem(_ => { try { MediaCache.Clear(); } catch (Exception e) { Paths.Log("bg cache clear: " + e.Message); } _cacheAt = 0; App.WakeUi(); });
            }
        }
        ToggleRow("qs", L.T("Быстрый старт нового видео", "Instant video quick-start"), s.QuickStart, v => s.QuickStart = v, L.T("Прямой запрос потока без ожидания yt-dlp", "Direct stream lookup without waiting for yt-dlp"), "быстрый старт quick start yt-dlp speed");
    }

    private void DrawCatSystem(AppSettings s)
    {
        Section(L.T("Интеграции и статус", "Integrations & Presence"));
        ToggleRow("discordrpc", L.T("Статус активности в Discord (Играет / Слушает FluxTube)", "Discord Rich Presence (Playing / Listening to FluxTube)"),
            s.DiscordRichPresence,
            v =>
            {
                s.DiscordRichPresence = v;
                if (!v) DiscordRpc.Shutdown();
            },
            L.T("Показывает в профиле Discord название видео или трека, канал, обложку и таймер воспроизведения",
                "Shows current video/song title, channel, cover art, and live progress in your Discord profile"),
            "discord дискорд статус играет слушает активность rich presence rpc");

        Section(L.T("Обход блокировок YouTube (DPI)", "YouTube Censorship & DPI Bypass"));
        (string Key, string Ru, string En)[] dpiModes =
        [
            ("off", "Выкл", "Off"),
            ("zapret2", "🥇 Zapret 2 (winws2)", "🥇 Zapret 2 (winws2)"),
            ("zapret1", "🥈 Zapret 1 (winws)", "🥈 Zapret 1 (winws)"),
            ("byedpi", "🥉 ByeDPI (без админа)", "🥉 ByeDPI (no admin)"),
            ("goodbyedpi", "GoodbyeDPI", "GoodbyeDPI"),
        ];
        var dpiTitle = L.T("Движок обхода блокировок", "DPI circumvention engine");
        var dpiHint = string.IsNullOrEmpty(DpiBypass.LastTestMsg)
            ? DpiBypass.StatusSummary
            : $"{DpiBypass.StatusSummary} · {DpiBypass.LastTestMsg}";
        if (MatchesPillGrid(dpiTitle, dpiHint, dpiModes, "обход блокировок dpi zapret winws winws2 byedpi goodbyedpi ютуб не открывается"))
        {
            EnsureCatHeader();
            var curMode = s.DpiBypassMode ?? "off";
            bool hasActive = curMode is "zapret2" or "zapret1" or "goodbyedpi" or "byedpi";
            var dpiRow = Row(dpiTitle, dpiHint, hasActive ? 138 : 94, 16);
            if (Visible(dpiRow.Y, dpiRow.H))
            {
                // Row 2: Engine selector pills (cleanly below title + full-width status line — zero overlap!)
                float px = dpiRow.X + 14f;
                float py = dpiRow.Y + 54f;
                for (int i = 0; i < dpiModes.Length; i++)
                {
                    var m = dpiModes[i];
                    var lbl = L.En ? m.En : m.Ru;
                    bool on = curMode == m.Key;
                    float pw = UI.PillWidth(null, lbl);
                    if (UI.Pill(UI.Id("set:dpi:" + m.Key), px, py, 30f, null, lbl, out _,
                        on ? Gfx.Fade(Th.Brand, 0.88f) : Th.A(0.08f), on ? Th.OnBrand : Th.Sub))
                    {
                        DpiBypass.ApplyMode(m.Key, interactiveElevation: m.Key is "zapret2" or "zapret1" or "goodbyedpi");
                        Saved();
                        App.Invalidate();
                    }
                    px += pw + 6f;
                }

                // Row 3: Clean dedicated action bar (Auto-pick, Strategy #N, Test on left; Start/Stop on right)
                if (hasActive)
                {
                    float sepY = dpiRow.Y + 92f;
                    Gfx.Fill(new R(dpiRow.X + 14f, sepY, dpiRow.W - 28f, 1f), Th.A(0.08f));

                    float ay = sepY + 9f;
                    float lx = dpiRow.X + 14f;

                    string autoLbl = DpiBypass.IsAutoPicking ? L.T("Подбираю…", "Picking…") : L.T("Автоподбор", "Auto-pick");
                    float auw = UI.PillWidth(null, autoLbl);
                    if (UI.Pill(UI.Id("set:dpi:auto"), lx, ay, 28f, null, autoLbl, out _,
                        Gfx.Fade(Th.Brand, 0.18f), Th.Text) && !DpiBypass.IsInstalling && !DpiBypass.IsAutoPicking)
                    {
                        _ = Task.Run(async () => { await DpiBypass.AutoSelectBestPresetAsync(); App.Post(App.Invalidate); });
                    }
                    lx += auw + 6f;

                    string preLbl = L.T($"Стратегия #{DpiBypass.PresetIndex + 1}", $"Preset #{DpiBypass.PresetIndex + 1}");
                    float prw = UI.PillWidth(null, preLbl);
                    if (UI.Pill(UI.Id("set:dpi:preset"), lx, ay, 28f, null, preLbl, out _,
                        Th.A(0.09f), Th.Sub) && !DpiBypass.IsInstalling && !DpiBypass.IsAutoPicking)
                    {
                        _ = Task.Run(async () => { await DpiBypass.CyclePresetAsync(); App.Post(App.Invalidate); });
                    }
                    lx += prw + 6f;

                    string testLbl = DpiBypass.IsTesting ? L.T("Проверка…", "Testing…") : L.T("Проверить", "Test");
                    uint testBg = DpiBypass.LastTestOk == true ? Gfx.Fade(Th.Good, 0.22f)
                        : DpiBypass.LastTestOk == false ? Gfx.Fade(Th.Warn, 0.22f)
                        : Th.A(0.09f);
                    if (UI.Pill(UI.Id("set:dpi:test"), lx, ay, 28f, null, testLbl, out _,
                        testBg, Th.Text) && !DpiBypass.IsTesting)
                    {
                        _ = Task.Run(async () => { await DpiBypass.TestConnectivityAsync(); App.Post(App.Invalidate); });
                    }

                    bool extRun = DpiBypass.IsExternalRunning();
                    bool hasBin = File.Exists(DpiBypass.GetExternalExePath(curMode));
                    bool isBye = curMode == "byedpi";
                    string actLbl = DpiBypass.IsInstalling ? L.T("Скачиваю…", "Downloading…")
                        : extRun ? (isBye ? L.T("Остановить ciadpi", "Stop ciadpi") : L.T("Остановить драйвер", "Stop driver"))
                        : hasBin ? (isBye ? L.T("Запустить ciadpi", "Start ciadpi") : L.T("Запустить драйвер (UAC)", "Start driver (UAC)"))
                        : (isBye ? L.T("Скачать ciadpi (опц.)", "Get ciadpi (opt.)") : L.T("Скачать и запустить", "Download & Start"));
                    float aw = UI.PillWidth(null, actLbl);
                    if (UI.Pill(UI.Id("set:dpi:act"), dpiRow.Right - aw - 14f, ay, 28f, null, actLbl, out _,
                        extRun ? Gfx.Fade(Th.Warn, 0.22f) : Th.A(0.11f), extRun ? Th.Warn : Th.Text) && !DpiBypass.IsInstalling)
                    {
                        if (extRun) { DpiBypass.StopExternalEngine(); App.Invalidate(); }
                        else _ = Task.Run(async () => { await DpiBypass.LaunchOrInstallExternalAsync(curMode); App.Post(App.Invalidate); });
                    }
                }
            }
        }

        ToggleRow("dpih", L.T("Автовосстановление обхода (Self-Heal)", "Auto-heal DPI bypass"), s.DpiAutoHeal, v => s.DpiAutoHeal = v, L.T("Автоматически сбрасывать DoH-кэш и перезапускать ciadpi при обрывах", "Automatically refresh DoH cache and restart ciadpi on stalls"), "автовосстановление self heal dpi обход byedpi");
        ToggleRow("dpq", L.T("Отключать QUIC (HTTP/3) при обходе", "Disable QUIC (HTTP/3) during DPI bypass"), s.DpiBlockQuic, v => s.DpiBlockQuic = v, L.T("Направлять трафик строго по TCP-туннелю обхода без обрывов UDP", "Keep traffic on TCP circumvention tunnel instead of blocked UDP QUIC"), "quic http3 udp dpi обход");
        ToggleRow("netauto", L.T("Подстраиваться под скорость интернета", "Adapt to internet speed"), s.NetAuto, v => s.NetAuto = v, L.T("Сам измеряет скорость и выбирает быструю или бережную загрузку. Ничего включать не нужно", "Measures the line and picks fast or careful loading by itself"), "авто скорость интернет сеть медленный быстрый auto network speed adaptive");
        ToggleRow("slownet", L.T("Всегда бережная загрузка (слабый интернет)", "Always careful loading (slow internet)"), s.SlowNetMode, v => s.SlowNetMode = v, L.T("Лёгкие превью, меньше фоновых запросов, быстрый старт видео маленькими чанками", "Lighter thumbnails, pauses background prefetch, smaller initial video chunks"), "медленный слабый интернет экономия трафика скорость загрузка slow network");
        ToggleRow("abr", L.T("Быстрый старт ABR (бесшовный апгрейд качества)", "ABR fast start (seamless quality upgrade)"), s.AbrFastStart, v => s.AbrFastStart = v, L.T("Первые кадры грузятся на 2 ступени ниже (≤720p), затем видео бесшовно переключается на полное качество без прерывания звука", "Starts first frames 2 tiers lower (<=720p) for instant start, then seamlessly upgrades video track without audio interruption"), "abr быстрый старт качество бесшовный апгрейд 720p 480p fast start");
        ToggleRow("gamemode", L.T("Автоматический игровой режим (0% GPU в играх)", "Auto Game Mode (0% GPU while gaming)"), s.AutoGameMode, v => s.AutoGameMode = v,
            GameMode.Active
                ? L.T($"Активен для игры: {GameMode.ActiveGameName} (видео приостановлено, звук играет)", $"Active for game: {GameMode.ActiveGameName} (video suspended, audio playing)")
                : L.T("Сам определяет любые игры (Steam, Epic, Riot, Roblox, Minecraft, полноэкранные/без рамок) и снижает нагрузку на GPU до ~0%, оставляя звук", "Auto-detects any game (Steam, Epic, Riot, Roblox, Minecraft, fullscreen/borderless) and drops GPU usage to ~0% while keeping audio playing"),
            "игровой режим игра игры fps gpu фпс game mode auto steam");
        ToggleRow("ytintercept", L.T("Перехватывать YouTube из любого браузера", "Intercept YouTube from any browser"), s.BrowserInterceptYouTube, v => s.BrowserInterceptYouTube = v,
            L.T("Когда в Chrome, Edge, Яндекс, Opera, Brave, Firefox и др. открывается youtube.com / youtu.be — сразу открывает FluxTube без расширений", "When Chrome, Edge, Yandex, Opera, Brave, Firefox, etc. open youtube.com / youtu.be — immediately opens FluxTube with zero extensions"),
            "браузер перехват ссылки youtube chrome edge yandex opera firefox intercept browser");
        if (s.BrowserInterceptYouTube)
            ToggleRow("ytintclose", L.T("Закрывать перехваченную вкладку в браузере (Ctrl+W)", "Close intercepted browser tab (Ctrl+W)"), s.BrowserInterceptCloseTab, v => s.BrowserInterceptCloseTab = v,
                L.T("Автоматически закрывает вкладку YouTube в браузере, чтобы звук не играл в два голоса", "Automatically closes the YouTube tab in the browser so audio does not double-play"),
                "браузер вкладка закрывать перехват ctrl+w tab close");

        Section(L.T("Сеть и прокси", "Network & Proxy"));
        ToggleRow("imp", L.T("Отпечаток Chrome при загрузке с других сайтов", "Chrome fingerprint for external sites"), s.Impersonate, v => s.Impersonate = v, L.T("TLS и HTTP/2 как у настоящего браузера (curl_cffi)", "Browser-like TLS and HTTP/2 via curl_cffi"), "chrome отпечаток curl tls http impersonate");

        var prTitle = L.T("Прокси", "Proxy");
        var prHint = L.T("Пусто — использовать прокси Windows, если он включён", "Leave blank to use Windows system proxy when enabled");
        if (Matches(prTitle, prHint, "прокси socks5 http vpn сеть proxy network"))
        {
            EnsureCatHeader();
            EditInRow(_proxy, Row(prTitle, prHint, 58, 410), 380);
        }
        else _proxy?.Hide();

        var route = !string.IsNullOrWhiteSpace(s.Proxy)
            ? L.T("Прокси FluxTube", "FluxTube proxy")
            : (!string.IsNullOrEmpty(s.DpiBypassMode) && s.DpiBypassMode != "off")
                ? $"{DpiBypass.ModeLabel(s.DpiBypassMode)} · {DpiBypass.StatusSummary}"
                : (YtDlp.EffectiveProxy is null ? L.T("Напрямую", "Direct") : L.T("Системный прокси Windows", "Windows system proxy"));
        var rtTitle = L.T("Маршрут YouTube", "YouTube route");
        if (Matches(rtTitle, route, "маршрут прокси сеть route proxy direct"))
        {
            EnsureCatHeader();
            Row(rtTitle, route, 50, 410);
        }

        var hlTitle = L.T("Язык YouTube", "YouTube language");
        if (Matches(hlTitle, s.Hl, "язык youtube hl language"))
        {
            EnsureCatHeader();
            EditInRow(_hl, Row(hlTitle, null, 50, 160), 120);
        }
        else _hl?.Hide();

        var glTitle = L.T("Регион", "Region");
        if (Matches(glTitle, s.Gl, "регион страна ip gl region country"))
        {
            EnsureCatHeader();
            EditInRow(_gl, Row(glTitle, null, 50, 160), 120);
        }
        else _gl?.Hide();

        var engTitle = L.T("Движок загрузки", "Download engine");
        if (Matches(engTitle, _version, "движок загрузка yt-dlp обновить engine update ytdlp"))
        {
            EnsureCatHeader();
            var ur = Row(engTitle, _version, 58, 210);
            if (Visible(ur.Y, ur.H))
            {
                var updLbl = _updating ? L.T("Обновляю…", "Updating…") : L.T("Обновить сейчас", "Update now");
                var uw = UI.PillWidth(null, updLbl);
                if (UI.Pill(UI.Id("set:upd"), ur.Right - uw - 14, ur.Y + 12, 34, null, updLbl, out _) && !_updating)
                {
                    _updating = true;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            s.LastYtDlpUpdate = default; s.LastPyUpdate = default;
                            await YtDlp.UpdateIfStaleAsync();
                            await Resolver.ProvisionAsync();
                            await ShowVersionAsync();
                            App.Post(() => Shell.Toast(L.T("yt-dlp обновлён", "yt-dlp updated"), Th.Good));
                        }
                        catch (Exception ex)
                        {
                            App.Post(() => Shell.Toast(L.T("Ошибка обновления yt-dlp: ", "yt-dlp update error: ") + ex.Message, Th.Warn));
                        }
                        finally
                        {
                            App.Post(() => { _updating = false; App.Invalidate(); });
                        }
                    });
                }
            }
        }

        Section(L.T("Статистика и диагностика", "Statistics & Diagnostics"));
        var stResTitle = L.T("Потребление FluxTube", "FluxTube resource usage");
        var stResVal = AppStats.ResourcesSummary();
        if (Matches(stResTitle, stResVal, "статистика потребление цп озу память cpu ram threads uptime аптайм"))
        {
            EnsureCatHeader();
            var sr = Row(stResTitle, stResVal, 54, 140);
            if (Visible(sr.Y, sr.H))
            {
                var rfLbl = AppStats.IsRefreshing ? L.T("Обновляю…", "Refreshing…") : L.T("Обновить", "Refresh");
                var rw = UI.PillWidth(Th.Refresh, rfLbl);
                if (UI.Pill(UI.Id("set:stats:ref"), sr.Right - rw - 14, sr.Y + 10, 34, Th.Refresh, rfLbl, out _) && !AppStats.IsRefreshing)
                    AppStats.RefreshAll();
            }
        }
        var stNetTitle = L.T("Сеть, видеопоток и GPU", "Network, stream & GPU");
        var stNetVal = AppStats.NetworkSummary();
        if (Matches(stNetTitle, stNetVal, "статистика сеть скорость трафик gpu видеопамять поток network speed mbps"))
        {
            EnsureCatHeader();
            Row(stNetTitle, stNetVal, 50, 16);
        }
        var stDiskTitle = L.T("Место на диске", "Disk usage");
        var stDiskVal = AppStats.DiskSummary();
        if (Matches(stDiskTitle, stDiskVal, "статистика диск кэш место размер очистить cache disk data clear"))
        {
            EnsureCatHeader();
            var dr = Row(stDiskTitle, stDiskVal, 82, 160, hintLines: 3);
            if (Visible(dr.Y, dr.H))
            {
                var clrLbl = AppStats.IsClearing ? L.T("Очищаю…", "Clearing…") : L.T("Очистить кэш", "Clear cache");
                var clw = UI.PillWidth(null, clrLbl);
                if (UI.Pill(UI.Id("set:stats:clear"), dr.Right - clw - 14, dr.Y + 10, 34, null, clrLbl, out _,
                    Gfx.Fade(Th.Warn, 0.16f), Th.Warn) && !AppStats.IsClearing)
                    AppStats.ClearCache();
            }
        }
        var stComTitle = L.T("Пользователи FluxTube (GitHub)", "FluxTube community (GitHub)");
        var stComVal = AppStats.CommunitySummary();
        if (Matches(stComTitle, stComVal, "статистика пользователи люди скачивания github stars community downloads"))
        {
            EnsureCatHeader();
            Row(stComTitle, stComVal, 50, 16);
        }

        Section(L.T("Горячие клавиши (бинды)", "Keyboard shortcuts"));
        (string Keys, string Ru, string En, string Tags)[] keybinds =
        [
            ("Space / K", "Пауза / воспроизведение", "Play / Pause", "пауза старт пробел play pause"),
            ("← / →", "Перемотка ±5 секунд (точно)", "Seek ±5 seconds (exact)", "перемотка стрелки назад вперед seek"),
            ("J / L", "Перемотка ±10 секунд", "Seek ±10 seconds", "перемотка 10 сек seek"),
            ("↑ / ↓", "Громкость (или прокрутка вне плеера)", "Volume (or scroll outside player)", "громкость звук вверх вниз volume"),
            ("M", "Выключить / включить звук", "Mute / Unmute", "звук без звука mute"),
            ("F / Esc", "Полный экран / выход", "Fullscreen / Exit", "экран фулскрин fullscreen"),
            ("T", "Режим театра", "Theater mode", "театр широкий theater"),
            ("C", "Субтитры и аудиодорожки (в Shorts — комментарии)", "Subtitles & tracks (comments in Shorts)", "субтитры дорожки комментарии captions"),
            ("0 – 9", "Переход на 0% – 90% видео", "Jump to 0% – 90% of video", "проценты переход цифры seek"),
            ("[ / ] / Backspace", "Скорость воспроизведения (− / + / сброс 1×)", "Playback speed (− / + / reset 1×)", "скорость быстрее медленнее speed"),
            (", / .", "Покадровая перемотка (назад / вперёд)", "Frame step (previous / next)", "кадр покадрово frame"),
            ("S", "Скриншот текущего кадра", "Screenshot current frame", "скриншот кадр screenshot"),
            ("Ctrl + R / F5", "Полная перезагрузка текущего видео / страницы", "Full reload current video / page", "обновить перезагрузить reload refresh"),
            ("Ctrl + E", "Эквалайзер и DJ-эффекты (EQ / FX)", "Equalizer & DJ effects (EQ / FX)", "эквалайзер эффекты eq dj audio"),
            ("Ctrl + S", "Распознать трек (Shazam)", "Identify track (Shazam)", "шазам трек музыка shazam"),
            ("Ctrl + F / /", "Фокус на строку поиска", "Focus search bar", "поиск найти search"),
            ("Ctrl + V", "Открыть YouTube-ссылку из буфера обмена", "Open YouTube link from clipboard", "вставить ссылка буфер paste link"),
            ("Ctrl + C", "Скопировать выделенный текст или ссылку на видео", "Copy selected text or video link", "копировать ссылка copy"),
            ("Ctrl + T / Ctrl + W", "Новая вкладка / закрыть текущую вкладку", "New tab / Close current tab", "вкладка новая закрыть tab"),
            ("Ctrl + Tab / 1–9", "Переключение между вкладками", "Switch between tabs", "вкладки переключить tab"),
            ("Ctrl + B", "Свернуть / развернуть боковую панель", "Toggle sidebar", "панель сайдбар меню sidebar"),
            ("Ctrl + + / − / 0", "Масштаб интерфейса (увеличить / уменьшить / 100%)", "UI zoom (in / out / reset 100%)", "масштаб зум размер zoom"),
            ("Alt + ← / →", "Назад / вперёд по истории навигации", "Navigate back / forward", "назад вперед история back forward"),
        ];
        foreach (var kb in keybinds)
        {
            var kbDesc = L.T(kb.Ru, kb.En);
            if (Matches(kbDesc, kb.Keys, "бинды клавиши горячие хоткеи управление клавиатура shortcuts hotkeys keybinds " + kb.Tags))
            {
                EnsureCatHeader();
                var kr = Row(kbDesc, null, 40, 175);
                if (Visible(kr.Y, kr.H))
                {
                    var kt = Gfx.Text(kb.Keys, 11.5f, 600, 165);
                    float kw = MathF.Max(46f, kt.W + 18f);
                    var kbox = new R(kr.Right - kw - 14f, kr.Y + 8f, kw, 24f);
                    Gfx.Fill(kbox, Th.A(0.08f), 7f);
                    Gfx.Stroke(kbox, Th.A(0.16f), 7f, 1f);
                    Gfx.Draw(kt, kbox.X + (kbox.W - kt.W) * 0.5f, kbox.Y + (kbox.H - kt.H) * 0.5f, Th.Text);
                }
            }
        }

        Section(L.T("Обновления", "Updates"));
        var upTitle = $"FluxTube {Updater.CurrentVersion}";
        if (Matches(upTitle, Updater.StatusText, "обновление версия проверить установить fluxtube update version check"))
        {
            EnsureCatHeader();
            var upr = Row(upTitle, Updater.StatusText, Updater.Downloading ? 66 : 58, 320);
            if (Visible(upr.Y, upr.H))
            {
                if (Updater.Downloading)
                    UI.Progress(new R(upr.X + 16, upr.Bottom - 10, upr.W - 32, 4), Updater.Progress, Th.A(0.2f), Th.Brand);
                else
                {
                    float bx = upr.Right - 14;
                    if (Updater.HasUpdate)
                    {
                        var instLabel = L.T($"Установить {Updater.AvailableVersion}", $"Install {Updater.AvailableVersion}");
                        var iw = UI.PillWidth(Th.Download, instLabel); bx -= iw;
                        if (UI.Pill(UI.Id("set:appupd:go"), bx, upr.Y + 12, 34, Th.Download, instLabel, out _, accent: true))
                            App.Post(Updater.DownloadAndInstall);
                        bx -= 8;
                    }
                    var chkLabel = Updater.Checking ? L.T("Проверяю…", "Checking…") : L.T("Проверить", "Check");
                    var cw3 = UI.PillWidth(Th.Refresh, chkLabel); bx -= cw3;
                    if (UI.Pill(UI.Id("set:appupd:chk"), bx, upr.Y + 12, 34, Th.Refresh, chkLabel, out _) && !Updater.Checking)
                        App.Post(() => Updater.Check(manual: true));
                }
            }
        }

        Section(L.T("Данные", "Data"));
        var daTitle = L.T("Папка данных и журнал", "Data folder & log");
        if (Matches(daTitle, Paths.Data, "данные папка журнал лог data folder log app.log"))
        {
            EnsureCatHeader();
            var da = Row(daTitle, Paths.Data, 58, 280);
            if (Visible(da.Y, da.H))
            {
                float bx = da.Right - 14;
                var logLbl = L.T("Журнал", "Log");
                var l1 = UI.PillWidth(null, logLbl); bx -= l1;
                if (UI.Pill(UI.Id("set:log"), bx, da.Y + 12, 34, null, logLbl, out _)) W.Open(Path.Combine(Paths.Logs, "app.log"));
                var dirLbl = L.T("Открыть папку", "Open folder");
                var l2 = UI.PillWidth(null, dirLbl); bx -= l2 + 8;
                if (UI.Pill(UI.Id("set:data"), bx, da.Y + 12, 34, null, dirLbl, out _)) W.Open(Paths.Data);
            }
        }

        var rstTitle = L.T("Сбросить все настройки", "Reset all settings");
        var rstHint = L.T("Вернуть быстрые стандартные настройки и тему «Адаптивная (видео)» (вход в аккаунт и история сохранятся)",
                          "Restore fast defaults and Adaptive (Video) theme (keeps your sign-in and watch history)");
        if (Matches(rstTitle, rstHint, "сброс сбросить настройки дефолт стандартные reset default factory"))
        {
            EnsureCatHeader();
            var rr = Row(rstTitle, rstHint, 58, 220);
            if (Visible(rr.Y, rr.H))
            {
                bool armed = UI.Now < _resetConfirmUntil;
                var rLbl = armed ? L.T("Точно сбросить?", "Confirm reset?") : L.T("Сбросить всё", "Reset all");
                var rw = UI.PillWidth(null, rLbl);
                if (UI.Pill(UI.Id("set:resetall"), rr.Right - rw - 14, rr.Y + 12, 34, null, rLbl, out _,
                    armed ? Gfx.Fade(Th.Warn, 0.85f) : Gfx.Fade(Th.Warn, 0.16f), armed ? Th.OnBrand : Th.Warn))
                {
                    if (!armed)
                    {
                        _resetConfirmUntil = UI.Now + 4500;
                        UI.Animate();
                    }
                    else
                    {
                        _resetConfirmUntil = 0;
                        var fresh = AppSettings.ResetToDefaults();
                        DpiBypass.ApplyMode(fresh.DpiBypassMode, interactiveElevation: false);
                        Themes.Apply(fresh.Theme, fresh.Accent);
                        MpvPlayer.Instance.ApplySettings();
                        Resolver.Instance.Invalidate();
                        QuickStream.Invalidate();
                        if (_proxy != null) _proxy.Text = fresh.Proxy;
                        if (_hl != null) _hl.Text = fresh.Hl;
                        if (_gl != null) _gl.Text = fresh.Gl;
                        Shell.Toast(L.T("Все настройки сброшены на быстрые стандартные", "All settings reset to fast defaults"), Th.Good, 2600);
                        App.Invalidate();
                    }
                }
            }
        }

        if (!_searching)
        {
            if (UI.Now - _statsAt > 1000)
            {
                _statsAt = UI.Now;
                using var proc = Process.GetCurrentProcess();
                _stats = L.T(
                    $"Кадр {App.LastFrameMs:0.00} мс · память {proc.WorkingSet64 >> 20} МБ · превью на GPU {Images.GpuBytes >> 20} МБ · поиск {SimdSearch.ActiveBackend}",
                    $"Frame {App.LastFrameMs:0.00} ms · RAM {proc.WorkingSet64 >> 20} MB · GPU thumbs {Images.GpuBytes >> 20} MB · search {SimdSearch.ActiveBackend}");
            }
            if (Visible(_y + 10, 20)) Gfx.Draw(_stats, _x, _y + 10, 12, Th.Dim);
        }
    }

    private void DrawCatDev(AppSettings s)
    {
        Section(L.T("Логирование и отладка", "Logging & Debugging"));
        ToggleRow("devlog", L.T("Подробное логирование (видео, сеть, DPI, ошибки)", "Verbose logging (video load, network, DPI, errors)"),
            s.DevVerboseLog, v => s.DevVerboseLog = v,
            L.T("Писать расширенную отладку в app.log и живую консоль ниже", "Write extended debug traces into app.log and live console below"),
            "разработчикам отладка логирование лог debug verbose log error");
        ToggleRow("devttff", L.T("Показывать время старта видео (TTFF)", "Show video start timing toast (TTFF)"),
            s.DevPerfOverlay, v => s.DevPerfOverlay = v,
            L.T("После открытия каждого видео показывает точное время в мс и источник (QuickStream / Resolver / Cache)", "Shows exact ms to first frame and source (QuickStream / Resolver / Cache) on each video open"),
            "разработчикам тайминг скорость старт видео ttff ms perf overlay");

        var toolsTitle = L.T("Инструменты кэша и резолвера", "Cache & Resolver tools");
        var toolsHint = L.T("Быстрый сброс ссылок, прогрев воркеров yt-dlp и очистка дискового кэша", "Flush resolved links, warm yt-dlp workers, or clear disk cache");
        if (Matches(toolsTitle, toolsHint, "разработчикам сброс кэш резолвер прогреть cache resolver flush"))
        {
            EnsureCatHeader();
            var tr = Row(toolsTitle, toolsHint, 90, 16);
            if (Visible(tr.Y, tr.H))
            {
                float px = tr.X + 14f;
                float py = tr.Bottom - 40f;
                string b1 = L.T("Сбросить ссылки", "Flush links");
                float w1 = UI.PillWidth(null, b1);
                if (UI.Pill(UI.Id("dev:flush"), px, py, 30f, null, b1, out _, Th.A(0.09f), Th.Text))
                {
                    Resolver.Instance.Invalidate();
                    QuickStream.Invalidate();
                    Paths.Log("dev: flushed Resolver + QuickStream link caches");
                    Shell.Toast(L.T("Кэш ссылок сброшен", "Link cache flushed"), Th.Good, 1800);
                }
                px += w1 + 8f;

                string b2 = L.T("Прогреть Resolver", "Warm Resolver");
                float w2 = UI.PillWidth(null, b2);
                if (UI.Pill(UI.Id("dev:warm"), px, py, 30f, null, b2, out _, Th.A(0.09f), Th.Text))
                {
                    Resolver.Instance.Warm();
                    Paths.Log("dev: warmed 4x Resolver workers");
                    Shell.Toast(L.T("Воркеры Resolver прогреты", "Resolver workers warmed"), Th.Good, 1800);
                }
                px += w2 + 8f;

                string b3 = AppStats.IsClearing ? L.T("Очищаю…", "Clearing…") : L.T("Очистить кэш диска", "Clear disk cache");
                if (UI.Pill(UI.Id("dev:clearcache"), px, py, 30f, null, b3, out _, Gfx.Fade(Th.Warn, 0.16f), Th.Warn) && !AppStats.IsClearing)
                    AppStats.ClearCache();
            }
        }

        Section(L.T("Живой журнал (app.log)", "Live Log Viewer (app.log)"));
        var logTitle = L.T("Фильтр и действия", "Filter & actions");
        if (Matches(logTitle, "app.log", "журнал лог ошибки видео dpi сеть log console errors"))
        {
            EnsureCatHeader();
            var lr = Row(logTitle, L.T("Последние события в реальном времени", "Real-time recent events"), 90, 16);
            if (Visible(lr.Y, lr.H))
            {
                (string Ru, string En)[] filters =
                [
                    ("Всё", "All"),
                    ("Ошибки", "Errors"),
                    ("Загрузка видео", "Video load"),
                    ("DPI / Сеть", "DPI / Net"),
                ];
                float px = lr.X + 14f;
                float py = lr.Bottom - 40f;
                for (int i = 0; i < filters.Length; i++)
                {
                    var lbl = L.En ? filters[i].En : filters[i].Ru;
                    bool on = _devLogFilter == i;
                    float pw = UI.PillWidth(null, lbl);
                    if (UI.Pill(UI.Id("dev:lf:" + i), px, py, 28f, null, lbl, out _,
                        on ? Gfx.Fade(Th.Brand, 0.85f) : Th.A(0.08f), on ? Th.OnBrand : Th.Sub))
                        _devLogFilter = i;
                    px += pw + 6f;
                }

                float bx = lr.Right - 14f;
                string cLbl = L.T("Очистить", "Clear");
                float cw = UI.PillWidth(null, cLbl); bx -= cw;
                if (UI.Pill(UI.Id("dev:lclr"), bx, lr.Y + 10f, 28f, null, cLbl, out _, Gfx.Fade(Th.Warn, 0.16f), Th.Warn))
                {
                    Paths.ClearLogs();
                    _devLogSeq = -1;
                }
                string cpLbl = L.T("Копировать", "Copy");
                float cpw = UI.PillWidth(null, cpLbl); bx -= cpw + 6f;
                if (UI.Pill(UI.Id("dev:lcopy"), bx, lr.Y + 10f, 28f, null, cpLbl, out _, Th.A(0.09f), Th.Text))
                {
                    W.SetClipboardText(App.Hwnd, string.Join(Environment.NewLine, Paths.SnapshotRecentLogs()));
                    Shell.Toast(L.T("Лог скопирован в буфер", "Log copied to clipboard"), Th.Good, 1600);
                }
                string opLbl = L.T("Открыть файл", "Open file");
                float opw = UI.PillWidth(null, opLbl); bx -= opw + 6f;
                if (UI.Pill(UI.Id("dev:lopen"), bx, lr.Y + 10f, 28f, null, opLbl, out _, Th.A(0.09f), Th.Text))
                    W.Open(Path.Combine(Paths.Logs, "app.log"));
            }

            int curSeq = Paths.LogSequence;
            if (curSeq != _devLogSeq)
            {
                _devLogSeq = curSeq;
                _devLogSnap = Paths.SnapshotRecentLogs();
            }

            var filtered = new List<string>(24);
            for (int i = _devLogSnap.Length - 1; i >= 0 && filtered.Count < 24; i--)
            {
                var line = _devLogSnap[i];
                bool keep = _devLogFilter switch
                {
                    1 => line.Contains("[ERR]", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("[WARN]", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("[CONFLICT]", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("[FATAL]", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("error", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("fail", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("empty", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("died", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase),
                    2 => line.Contains("resolve ", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("play ", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("ttff ", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("frame ", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("abr ", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("quick ", StringComparison.OrdinalIgnoreCase),
                    3 => line.Contains("dpi", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("proxy", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("captions", StringComparison.OrdinalIgnoreCase)
                         || line.Contains("innertube", StringComparison.OrdinalIgnoreCase),
                    _ => true,
                };
                if (keep) filtered.Add(line);
            }

            float lineH = 18f;
            float boxH = Math.Max(80f, filtered.Count * lineH + 20f);
            var box = new R(_x, _y, _w, boxH);
            if (Visible(box.Y, box.H))
            {
                Gfx.FillFrosted(box, Th.Card, 12, opacity: 0.56f, border: true);
                if (filtered.Count == 0)
                {
                    Gfx.Draw(L.T("Нет записей по выбранному фильтру", "No log entries for this filter"), box.X + 14f, box.Y + 28f, 12f, Th.Dim);
                }
                else
                {
                    float ly = box.Y + 10f;
                    foreach (var line in filtered)
                    {
                        uint col = (line.Contains("[ERR]", StringComparison.OrdinalIgnoreCase) || line.Contains("[FATAL]", StringComparison.OrdinalIgnoreCase) || line.Contains("[CONFLICT]", StringComparison.OrdinalIgnoreCase) || line.Contains("[WARN]", StringComparison.OrdinalIgnoreCase) || line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("fail", StringComparison.OrdinalIgnoreCase) || line.Contains("LOGIN_REQUIRED", StringComparison.OrdinalIgnoreCase))
                            ? Th.Warn
                            : (line.Contains("frame ", StringComparison.OrdinalIgnoreCase) || line.Contains("ttff ", StringComparison.OrdinalIgnoreCase) || line.Contains("abr ", StringComparison.OrdinalIgnoreCase) || line.Contains("[DIAG]", StringComparison.OrdinalIgnoreCase))
                                ? Th.Good
                                : Th.Sub;
                        Gfx.Draw(line, box.X + 12f, ly, 11.5f, col, 400, box.W - 24f, 1);
                        ly += lineH;
                    }
                }
            }
            _y += boxH + 10f;
        }
    }
}
