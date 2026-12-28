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
            "Скачать фрагмент",
            "Выбери начало и конец, и сохранится только этот кусок видео или звука. Удобно, когда из длинного микса нужен один трек.",
            "Download a piece",
            "Pick a start and an end, and only that part of the video or sound is saved. Handy when you want one track out of a long mix."),
        new(
            "Shazam находит больше",
            "Узнаёт ускоренные и замедленные версии. Сомнительный ответ перепроверяет на другом куске звука. Если YouTube сам называет музыку в описании, эти данные тоже учитываются.",
            "Shazam finds more",
            "It recognizes sped-up and slowed versions. A doubtful answer is checked against another part of the sound. If YouTube names the music in the description, that is used too."),
        new(
            "Вкладки помнят своё место",
            "Вкладка сохраняет место, паузу и скорость. Одно видео не играет дважды, когда вкладка продублирована или отправлена в фон. Быстрое переключение туда и обратно больше не оставляет видео на паузе. Когда вкладок много, активная всегда видна.",
            "Tabs keep their place",
            "A tab keeps its position, pause and speed. One video no longer plays twice when its tab is duplicated or sent to the background. Switching away and quickly back no longer leaves the video paused. With many tabs open, the active one is always visible."),
        new(
            "Меньше зависаний и обрывов",
            "Первый вход в режим «Только звук» больше не подвешивает окно на секунду. Лента, комментарии и история после сбоя сети догружаются сами. Перемотка назад снова работает на видео в MP4. Видео играет, даже когда диск почти полон.",
            "Fewer freezes and dead ends",
            "Opening audio-only mode for the first time no longer freezes the window for a second. The feed, comments and history go on loading after a network failure. Seeking back works again on MP4 videos. Videos play even when the disk is almost full."),
        new(
            "Описание и комментарии на полосе",
            "Ссылки в описании показаны целиком, их можно скопировать, и там же есть список музыки. На полосе перемотки видны только комментарии с таймкодом. Они включаются кнопкой с облачком на панели плеера.",
            "Description and comments on the seek bar",
            "Links in the description are shown in full and can be copied, and there is a music list. The seek bar shows only comments with a timestamp. Turn them on with the speech bubble button on the player bar."),
        new(
            "Меньше памяти",
            "После сворачивания окна или перехода на другую страницу видео возвращается на тот же декодер видеокарты. Раньше плеер мог переключиться на CUDA и занять до гигабайта вместо 400 МБ. Кэш ответов YouTube и страниц видео стал меньше, старые записи уходят первыми.",
            "Less memory",
            "After minimizing the window or going to another page, video comes back on the same GPU decoder. Before, the player could switch to CUDA and take up to a gigabyte instead of 400 MB. The cache of YouTube answers and watch pages is smaller, oldest entries go first."),
        new(
            "Звук не пропадает при сбоях сети",
            "Если поток звука обрывается, а картинка идёт дальше, плеер сам перезапускает звук с того же места. Озвучка (дубляж) теперь получает новую ссылку, когда старая устаревает, а не замолкает до конца видео.",
            "Sound survives network hiccups",
            "When the sound stream breaks while the picture goes on, the player restarts it at the same spot. A dubbed track now gets a fresh link when the old one expires instead of going silent for the rest of the video."),
        new(
            "Надёжнее загрузка и пропуск рекламы",
            "Список рекламных вставок запрашивается до трёх раз, а не один. Видео не стоит минутами, если ссылка на продолжение так и не пришла. Без Python ссылки обновляются через yt-dlp. При включённом обходе блокировок ссылки идут через тот же тип адреса (IPv4 или IPv6), к которому они привязаны.",
            "Sturdier loading and ad skipping",
            "The sponsor segment list is requested up to three times, not once. A video no longer hangs for minutes when the link for the rest never comes. Without Python, links are refreshed through yt-dlp. With the bypass on, links go out over the address family they are bound to."),
        new(
            "Мелочи",
            "Прыжок клавишами J, L, Home или цифрами прямо в рекламу больше не выкидывает из неё. Громкость в Shorts в той же шкале, что и в плеере. После смены языка интерфейса кнопки перевода комментариев правильные. Монопольный режим WASAPI сам уступает, если устройство занято.",
            "Small things",
            "A jump into an ad with J, L, Home or a number key no longer gets skipped out of it. Shorts volume uses the same scale as the player. Comment translate buttons are right after changing the UI language. Exclusive WASAPI steps back when the device is busy."),
        new(
            "Звук с первой секунды",
            "Видео, которое продолжается с места, где ты остановился, больше не начинается с пары секунд без звука. То же после перезагрузки потока при сбое сети.",
            "Sound from the first second",
            "A video that resumes where you stopped no longer starts with a couple of seconds of silence. The same after a stream reload on a network hiccup."),
        new(
            "Mute больше не залипает",
            "Скретч и бэкспин пластинки в Audio Studio оставляли звук выключенным, и следующие видео тоже открывались без звука. Быстрое переключение вкладок тоже могло оставить плеер заглушённым. Исправлено.",
            "Mute no longer sticks",
            "A vinyl scratch or backspin in Audio Studio left the sound off, and the next videos opened muted too. A quick tab switch could also leave the player muted. Fixed."),
        new(
            "Мелкие исправления",
            "Shorts больше не перехватывает плеер, если ты уже ушёл из Shorts. Комментарии не теряются после возврата на видео. Метка сортировки верна после F5. Проверка обновлений не говорит «последняя версия», когда вышла новая. Колесо мыши над музыкой при выключенном звуке не сбрасывает громкость до 5%. Устаревшие ссылки на видео обновляются быстрее.",
            "Small fixes",
            "Shorts no longer takes over the player after you have left Shorts. Comments are not lost when you come back to a video. The sort label is right after F5. The update check no longer says up to date when a new version is out. The wheel over music while muted no longer drops the volume to 5%. Expired video links are refreshed faster."),
        new(
            "Звук после пропуска рекламы",
            "После пропуска рекламной вставки звук больше не пропадает на пару секунд, и хвост рекламы не показывается. То же исправлено для кнопок ±10 секунд, клавиш J, L, Home и цифр, таймкодов в комментариях и полосы в мини-плеере.",
            "Sound after an ad skip",
            "After a sponsor segment is skipped the sound no longer drops out for a couple of seconds, and the end of the ad is not shown. The same fix applies to the ±10 s buttons, the J, L, Home and number keys, comment timestamps and the mini-player bar."),
        new(
            "Превью на полосе перемотки",
            "Если кусок раскадровки один раз пришёл битым, превью на этом участке полосы пропадало до конца видео. Теперь он загружается ещё раз.",
            "Seek bar previews",
            "When one storyboard sheet arrived broken, that part of the seek bar had no previews for the rest of the video. It is now fetched again."),
        new(
            "Перевод комментариев по кнопке",
            "Под комментарием на другом языке есть кнопка «Перевести». После перевода она становится «Показать оригинал». Сами по себе комментарии больше не переводятся; перевести все сразу можно кнопкой над списком.",
            "Translate comments with a button",
            "A comment in another language has a Translate button. After translation it turns into Show original. Comments are no longer translated on their own; the button above the list translates all of them at once."),
        new(
            "Даты по-русски",
            "Если язык контента YouTube английский, даты и просмотры раньше показывались как «4 months ago» и «1.2M». Теперь в комментариях и на карточках они на русском.",
            "Dates in the interface language",
            "With English as the YouTube content language, dates and views used to show as \"4 months ago\" and \"1.2M\" even in the Russian interface. They now follow the interface language."),
        new(
            "Карточки на экране остаются готовыми",
            "Соединения с серверами роликов, которые сейчас на экране, больше не закрываются, пока вы смотрите. Клик по такой карточке запускает видео примерно за десятую долю секунды.",
            "Cards on screen stay ready",
            "Connections to the servers of the videos on screen no longer close while you watch. A click on such a card starts the video in about a tenth of a second."),
        new(
            "Продолжение просмотра открывается сразу",
            "Если ролик продолжается с места, где вы остановились, заранее подгружается именно это место, а не начало. Раньше такие ролики открывались заметно дольше остальных.",
            "Resumed videos open instantly",
            "When a video continues from where you stopped, the app now loads that point in advance instead of the beginning. Such videos used to open noticeably slower than the rest."),
        new(
            "Ролики под видео и на главной готовы до клика",
            "Пока вы смотрите, приложение заранее узнаёт ссылки на соседние ролики и открывает соединения с их серверами. По клику остаётся только скачать первые кадры.",
            "Videos below the player and on Home are ready before you click",
            "While you watch, the app gets the links of nearby videos and opens connections to their servers in advance. A click only has to fetch the first frames."),
        new(
            "Обход блокировок включается только когда нужен",
            "Обход блокировок YouTube больше не дублирует запросы в открытой сети. Он включается сам, если прямые запросы к видео не проходят, или когда вы включили его в настройках.",
            "Censorship bypass only when it is needed",
            "The YouTube bypass no longer duplicates requests on an open network. It turns on by itself when direct video requests fail, or when you turn it on in Settings."),
        new(
            "Запасной путь запуска стал быстрее",
            "Когда YouTube требует подтвердить, что вы не бот (часто бывает с VPN), ролики открываются запасным путём. Раньше он занимал 2-3 секунды на ролик, теперь около половины секунды.",
            "The fallback start path is faster",
            "When YouTube asks to confirm you are not a bot (common with a VPN), videos open through the fallback path. It used to take 2-3 seconds per video, now about half a second."),
        new(
            "Сам подстраивается под скорость интернета",
            "Раньше загрузка была настроена под один тип сети: на быстром интернете летала, на медленном рвалась, и наоборот. Теперь приложение измеряет скорость и само выбирает быструю или бережную загрузку. Включать ничего не нужно.",
            "Adapts to your internet speed by itself",
            "Loading used to be tuned for one kind of network: instant on a fast line, breaking on a slow one, or the other way round. The app now measures the line and picks fast or careful loading by itself. Nothing to switch on."),
        new(
            "Медленный интернет больше не сбрасывает видео",
            "Если ролик тяжелее, чем тянет сеть, приложение ждёт данные и продолжает с того же места. Раньше через 10 секунд оно перезагружало поток и начинало заново.",
            "A slow line no longer restarts the video",
            "When a video is heavier than the line can carry, the app waits for data and continues from the same place. It used to reload the stream after 10 seconds and start over."),
        new(
            "Быстрый старт с VPN и кадры на шкале",
            "С VPN или WARP ролики открывались по 4-14 секунд, теперь как обычно. Качество больше не падает само после медленного старта. На Windows без кодека WebP снова видны кадры при наведении на шкалу перемотки.",
            "Fast starts with a VPN, frames on the seek bar",
            "With a VPN or WARP videos took 4-14 seconds to open, now they start as usual. Quality no longer drops by itself after a slow start. On Windows without the WebP codec the seek bar shows frames on hover again."),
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
        ClipPanel.Close();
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

        // Release notes list. The card is capped at the window height and nothing clips the text: notes that do not fit
        // above the button ran over it and below the card (a click there counted as outside and closed the modal).
        // The newest notes come first, so the older ones are the ones left out.
        float notesBottom = card.Bottom - 56 - 12;
        for (int i = 0; i < measured.Length; i++)
        {
            var (tr, dr) = measured[i];
            if (y + tr.H + 3f + dr.H > notesBottom) break;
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
