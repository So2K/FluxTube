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
            "Мгновенная загрузка видео без зависаний и очередей",
            "Клик по любому ролику обходит фоновые очереди предзагрузки и отменяет лишние качки, параллельная гонка зеркал YouTube (GGC) мгновенно обходит повисшие узлы вместо ожидания 5–7 секунд, а окно и плеер прогреваются с первого кадра.",
            "Instant Zero-Queue Video Start & GGC Failover",
            "Video clicks bypass background prefetch queues and cancel competing downloads immediately, Happy-Eyeballs GGC hedging routes around stalled servers in milliseconds instead of 5–7s timeouts, and the player pre-warms at launch."),
        new(
            "Перехват YouTube из любого браузера (без расширений)",
            "Когда в Chrome, Edge, Яндекс, Opera, Brave, Firefox и др. открывается youtube.com или youtu.be — FluxTube сам выходит на передний план, открывает ссылку у себя и закрывает дублирующую вкладку. Включено по умолчанию, можно выключить в Настройках.",
            "Universal Browser YouTube Interceptor (Zero Extensions)",
            "Opening youtube.com or youtu.be in Chrome, Edge, Yandex, Opera, Brave, Firefox, etc. automatically opens it in FluxTube and closes the duplicate browser tab. Enabled by default, toggleable in Settings."),
        new(
            "+7 новых бит-эффектов и дрифт-машинка без врезаний",
            "Добавлены «Ударная волна», «Киберсетка», «Импульс», «Синтвейв», «Калейдоскоп», «Плазма» и «Нейросеть» с мягким, комфортным для глаз свечением и сильной реакцией на бит. Машинка в «Дрифте» больше никогда не врезается в стены. Сверху вернулась удобная кнопка эффектов (ЛКМ — следующий, ПКМ — список).",
            "+7 New Beat Effects & Zero-Crash Drift Car",
            "Added Beat Shockwave, Cyber Grid, Pulse Rings, Synthwave, Kaleidoscope, Plasma, and Neural Web with eye-friendly glow and strong beat response. The Drift Car never hits walls, and the dedicated FX button is back on top."),
        new(
            "Тряска текста только на 300% и список всех биндов",
            "Текст и кнопки больше не трясутся при обычной громкости — режим овердрайва включается только на 300%. В Настройках появился полный список всех горячих клавиш (биндов), а уведомление про FLAC-серверы больше не спамит.",
            "300% Volume Text Overdrive & Keybinds List",
            "Text stays rock-steady below 300% volume and only shakes in 300% overdrive. Added a complete Keyboard Shortcuts reference in Settings and silenced repeated offline FLAC notices."),
        new(
            "Игровой режим (0% GPU) и быстрые настройки по умолчанию",
            "FluxTube сам определяет игры, снижает нагрузку на GPU до ~0% и оставляет звук. Компактная верхняя панель музыкальной сцены, «Адаптивная (видео)» тема и iOS-сглаживание включены сразу.",
            "Auto Game Mode (0% GPU) & Fast Defaults",
            "FluxTube auto-detects games to drop GPU usage to ~0% while keeping audio playing, with a sleek compact Music Stage header, Adaptive (Video) theme, and iOS Smooth Motion on by default."),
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
