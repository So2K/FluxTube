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
            "Звук без скачков громкости и провалов",
            "Часть роликов играла громче остальных и с перегрузом. Теперь громкость у них выравнивается так же, как у всех. При возврате на вкладку звук больше не отскакивает назад, а при разворачивании окна не прерывается.",
            "Sound without level jumps and gaps",
            "Some videos played louder than the rest and distorted. They are now levelled like all others. Sound no longer jumps back when you return to a tab and no longer breaks when you restore the window."),
        new(
            "Пробел и клавиши",
            "В поиске курсор сразу сдвигается после пробела. Ускорение по удержанию пробела больше не залипает. Ctrl+T, Ctrl+W и Ctrl+Tab работают, когда курсор стоит в текстовом поле. В меню поля работают «Вырезать» и «Копировать».",
            "Space and keys",
            "In search the caret moves right after a space. Hold-Space speed-up no longer sticks. Ctrl+T, Ctrl+W and Ctrl+Tab work while a text box has focus. Cut and Copy work in the text box menu."),
        new(
            "Меньше обрывов и вылетов",
            "Приложение больше не закрывается из-за ошибки диска или базы. Офлайн-копия ролика не удаляется, когда пропал интернет. Если поток не удалось восстановить, появляется сообщение, а не застывший кадр.",
            "Fewer breaks and crashes",
            "The app no longer closes on a disk or database error. The offline copy of a video is kept when the network drops. If a stream cannot be recovered, you get a message, not a frozen frame."),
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
