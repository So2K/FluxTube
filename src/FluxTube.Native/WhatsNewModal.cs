using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// One-time frosted-glass "What's New" modal shown on the first launch after an update.
/// </summary>
public static class WhatsNewModal
{
    public static bool Open { get; private set; }
    public static R Rect { get; private set; }

    private static long _openedAt;

    private readonly record struct NoteItem(string TitleRu, string DescRu, string TitleEn, string DescEn);

    private static readonly NoteItem[] Notes =
    [
        new(
            "Мгновенный запуск окна и сверхбыстрое открытие видео",
            "Окно и превью главной ленты открываются с первого кадра без задержек, плеер прогревается в фоне заранее, а потоковый cut-through старт и кэш ссылок запускают ролики за доли секунды сразу при клике.",
            "Instant App Launch & Sub-Frame Video Start",
            "Window and cached Home thumbnails render on Frame #1, the player pre-warms in the background, and cut-through streaming + persistent link caching start videos almost instantaneously on click."),
        new(
            "Игровой режим (0% GPU в играх) и быстрые настройки",
            "FluxTube сам замечает, когда вы зашли в игру (Steam, Epic, Riot, Roblox, Minecraft и любые полноэкранные игры), снижает нагрузку на видеокарту до ~0% и оставляет чистый звук. Тема «Адаптивная (видео)» с глубоким чёрным и iOS-сглаживание теперь включены по умолчанию.",
            "Auto Game Mode (0% GPU) & Fast Defaults",
            "FluxTube automatically detects running games (Steam, Epic, Riot, Roblox, Minecraft, fullscreen/borderless), drops GPU usage to ~0% while keeping audio playing. Deep-black Adaptive (Video) theme and iOS Smooth Motion are now on by default."),
        new(
            "Моментальная перемотка, Shorts и перезагрузка (Ctrl+R)",
            "Перемотка по таймлайну и свайпы в Shorts стали в разы быстрее, починено зависание картинки перед скипом рекламы SponsorBlock, а по Ctrl+R (или кнопке ↻ под видео) можно полностью переоткрыть ролик с текущей секунды.",
            "Instant Seeking, Faster Shorts & Ctrl+R Reload",
            "Timeline seeks and Shorts swipes are much faster, SponsorBlock startup video freezes are fixed, and Ctrl+R (or the ↻ button) reloads the current video cleanly from its timestamp."),
        new(
            "Починенные субтитры и стабильный обход YouTube",
            "Субтитры снова загружаются на всех видео (с автопереводом и резервным движком). Обход блокировок получил аккуратный интерфейс, улучшенные стратегии для видео-серверов (GGC), кнопку «Автоподбор» и проверку связи.",
            "Fixed Subtitles & Stable YouTube Bypass",
            "Subtitles now load reliably on all videos with auto-translation fallback. The DPI bypass card has a clean layout, upgraded video-server (GGC) strategies, 1-click Auto-Pick, and live connection testing."),
        new(
            "Вкладка «Разработчикам» и сброс настроек",
            "В Настройках появились вкладка «Разработчикам» (живой журнал app.log с фильтрами, тайминг старта видео и инструменты кэша), статистика с очисткой кэша и кнопка «Сбросить все настройки».",
            "Developer Tab & Reset to Defaults",
            "Added a Developer tab in Settings (live app.log viewer with filters, video start timing toast, cache tools), live resource stats with Clear Cache, and a 2-click Reset All Settings button."),
    ];

    /// <summary>Shows the modal once if the user hasn't seen the current version yet.</summary>
    public static void ShowIfUpdated()
    {
        var s = AppSettings.Current;
        if (string.Equals(s.LastSeenVersion, Updater.CurrentVersion, StringComparison.OrdinalIgnoreCase))
            return;
        s.LastSeenVersion = Updater.CurrentVersion;
        s.SaveAsync(100);
        Show();
    }

    public static void Show()
    {
        AccountMenu.Close();
        Menus.Close();
        SharePanel.Close();
        ThemeCodeEditor.Close();
        AudioStudioPanel.Close();
        AnalyticsPanel.Close();
        ShazamPanel.Close();
        LoginModal.Close();
        PreviewPlayer.HideNow();

        Open = true;
        _openedAt = UI.Now;
        Sfx.Tab();
        App.Invalidate();
    }

    public static void Close()
    {
        if (!Open) return;
        Open = false;
        Rect = default;
        var s = AppSettings.Current;
        if (!string.Equals(s.LastSeenVersion, Updater.CurrentVersion, StringComparison.OrdinalIgnoreCase))
        {
            s.LastSeenVersion = Updater.CurrentVersion;
            s.SaveAsync(100);
        }
        Sfx.Back();
        App.Invalidate();
    }

    public static void Draw()
    {
        if (!Open) { Rect = default; return; }

        float t = Math.Clamp((UI.Now - _openedAt) / 260f, 0f, 1f);
        if (t < 1f) UI.Animate();
        float inv = 1f - t;
        float ease = 1f - inv * inv * inv * inv;

        float w = Gfx.W, h = Gfx.H;
        Gfx.Fill(new R(0, 0, w, h), Gfx.Fade(0xFF000000, (Th.Light ? 0.28f : 0.56f) * ease));

        float cardW = MathF.Min(520, w - 40);
        float pad = 24;
        float innerW = cardW - pad * 2;
        float textW = innerW - 22;

        // Measure dynamic content height so all Russian/English notes fit cleanly without clipping
        var measured = new (TextRun Title, TextRun Desc)[Notes.Length];
        float bodyH = 0;
        for (int i = 0; i < Notes.Length; i++)
        {
            var n = Notes[i];
            var tr = Gfx.Text(L.T(n.TitleRu, n.TitleEn), 14f, 600, textW, 2);
            var dr = Gfx.Text(L.T(n.DescRu, n.DescEn), 12.2f, 400, textW, 4);
            measured[i] = (tr, dr);
            bodyH += tr.H + 3f + dr.H + (i + 1 < Notes.Length ? 14f : 0f);
        }

        float cardH = MathF.Min(h - 48, 18f + 52f + 16f + bodyH + 22f + 38f + 20f);
        float dy = (1f - ease) * 14f;
        var card = new R(Gfx.Snap((w - cardW) / 2), Gfx.Snap((h - cardH) / 2 + dy), cardW, cardH);
        Rect = card;

        float mbVelY = t < 1 ? -2f * (1f - t) * 14f / 0.15f * 8f : 0f;
        bool mb = Gfx.PushMotionBlur(card.Inset(-14), 0f, mbVelY);

        var savedModal = UI.Modal;
        UI.Modal = card;

        Gfx.Fill(card.Inset(-4), Gfx.Fade(0xFF000000, 0.36f * ease), 20);
        Gfx.FillFrosted(card, Th.Panel, 16, opacity: 0.96f, border: true);

        float x = card.X + pad, y = card.Y + 18;

        if (UI.IconButton(UI.Id("wn:close"), new R(card.Right - 46, y - 4, 32, 32), Th.Close, 12, Th.Sub))
        {
            UI.Modal = savedModal;
            Gfx.PopMotionBlur(mb);
            Close();
            return;
        }

        // Header badge + Title
        var badge = new R(x, y, 36, 36);
        Gfx.Fill(badge, Gfx.Fade(Th.Brand, 0.18f), 10);
        Gfx.Icon(Th.Info, badge, 17, Th.Brand);

        Gfx.Draw(L.T($"Что нового в FluxTube {Updater.CurrentVersion}", $"What's new in FluxTube {Updater.CurrentVersion}"),
            x + 46, y, 17f, Th.Text, 600, innerW - 76);
        Gfx.Draw(L.T("Обновление установлено — главные изменения:", "Update installed — highlights:"),
            x + 46, y + 22, 12f, Th.Sub, 400, innerW - 76);
        y += 52;
        Gfx.Fill(new R(x, y, innerW, 1), Th.Line);
        y += 16;

        // Release notes list
        for (int i = 0; i < measured.Length; i++)
        {
            var (tr, dr) = measured[i];
            Gfx.Circle(x + 5, y + 8, 3.5f, Th.Brand);
            Gfx.Draw(tr, x + 18, y, Th.Text);
            y += tr.H + 3f;
            Gfx.Draw(dr, x + 18, y, Th.Sub);
            y += dr.H + 14f;
        }

        // Footer primary button
        string okLbl = L.T("Отлично", "Got it");
        float okW = UI.PillWidth(Th.Check, okLbl);
        float by = card.Bottom - 56;
        if (UI.Pill(UI.Id("wn:ok"), card.Right - pad - okW, by, 38, Th.Check, okLbl, out _, accent: true))
        {
            UI.Modal = savedModal;
            Gfx.PopMotionBlur(mb);
            Close();
            return;
        }

        // Dismiss on outside click
        if (UI.Pressed && !card.Contains(UI.MX, UI.MY))
        {
            UI.Modal = savedModal;
            Gfx.PopMotionBlur(mb);
            Close();
            return;
        }

        UI.Modal = savedModal;
        Gfx.PopMotionBlur(mb);
    }
}
