using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FluxTube.Services;

/// <summary>
/// Instant, zero-overhead RU/EN localization for the entire FluxTube UI (Native-AOT safe, live switch without restart).
/// </summary>
public static class L
{
    public static bool En => AppSettings.Current.UiLanguage.Equals("en", StringComparison.OrdinalIgnoreCase);
    public static string Code => En ? "en" : "ru";

    /// <summary>Returns the localized string for the current UI language.</summary>
    public static string T(string ru, string en) => En ? en : ru;

    private static readonly Regex RelEn = new(@"^\s*(\d+)\s+(second|minute|hour|day|week|month|year)s?\s+ago\b(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// YouTube writes dates in the content language (setting Hl), so with Hl=en and a Russian UI the comments said "4 months ago".
    /// Turns an English relative date into Russian when the UI is Russian; anything it does not recognise is returned as it is.
    /// </summary>
    public static string When(string? when)
    {
        if (string.IsNullOrEmpty(when) || En) return when ?? "";
        var m = RelEn.Match(when);
        if (!m.Success) return when.Replace("(edited)", "(изменено)", StringComparison.OrdinalIgnoreCase);
        int n = int.TryParse(m.Groups[1].Value, out var v) ? v : 1;
        var word = m.Groups[2].Value.ToLowerInvariant() switch
        {
            "second" => Plural(n, "секунду", "секунды", "секунд"),
            "minute" => Plural(n, "минуту", "минуты", "минут"),
            "hour" => Plural(n, "час", "часа", "часов"),
            "day" => Plural(n, "день", "дня", "дней"),
            "week" => Plural(n, "неделю", "недели", "недель"),
            "month" => Plural(n, "месяц", "месяца", "месяцев"),
            _ => Plural(n, "год", "года", "лет"),
        };
        var tail = m.Groups[3].Value.Replace("(edited)", "(изменено)", StringComparison.OrdinalIgnoreCase);
        return $"{n} {word} назад{tail}";
    }

    private static readonly Regex MetaRx = new(
        @"(?<n>\d+)\s*(?<u>seconds?|minutes?|hours?|days?|weeks?|months?|years?|mo|yr|y|w|d|h|min|m|s)\s+ago\b" +
        @"|(?<c>\d+(?:[.,]\d+)?)(?<k>[KMB])(?![A-Za-z])" +
        @"|\b(?<v>views?)\b|\b(?<watch>watching)\b|\bNo views\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Card meta line from YouTube in English ("1.2M · 3y ago", "428 views · 2 days ago") read in Russian when the UI is Russian:
    /// "1,2 млн · 3 г. назад". Same reason as <see cref="When"/>: YouTube follows the content language, the UI may differ.
    /// </summary>
    public static string Meta(string? meta)
    {
        if (string.IsNullOrEmpty(meta) || En) return meta ?? "";
        return MetaRx.Replace(meta, m =>
        {
            if (m.Value.Equals("No views", StringComparison.OrdinalIgnoreCase)) return "Нет просмотров";
            if (m.Groups["watch"].Success) return "смотрят";
            if (m.Groups["v"].Success) return "просмотров";
            if (m.Groups["c"].Success)
                return m.Groups["c"].Value.Replace('.', ',') + (m.Groups["k"].Value.ToUpperInvariant() switch { "K" => " тыс.", "M" => " млн", _ => " млрд" });
            var n = m.Groups["n"].Value;
            var u = m.Groups["u"].Value.ToLowerInvariant();
            var unit = u switch
            {
                "y" or "yr" or "year" or "years" => "г.",
                "mo" or "month" or "months" => "мес.",
                "w" or "week" or "weeks" => "нед.",
                "d" or "day" or "days" => "дн.",
                "h" or "hour" or "hours" => "ч",
                "m" or "min" or "minute" or "minutes" => "мин",
                _ => "сек.",
            };
            return $"{n} {unit} назад";
        });
    }

    private static readonly Regex CountRx = new(@"^\s*([\d.,\s]+?)\s*([KM])?\s+Comments?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>"71 Comments" (YouTube in English) as "Комментарии: 71" under a Russian UI.</summary>
    public static string CommentCount(string count)
    {
        if (En) return count;
        var m = CountRx.Match(count);
        if (!m.Success) return count;
        var n = m.Groups[1].Value.Trim().Replace(",", " ");
        if (m.Groups[2].Success) n = n.Replace('.', ',') + (m.Groups[2].Value.ToUpperInvariant() == "K" ? " тыс." : " млн");
        return "Комментарии: " + n;
    }

    /// <summary>Comment order names from YouTube in English ("Top", "Newest") in Russian.</summary>
    public static string SortName(string title) => En ? title : title.Trim().ToLowerInvariant() switch
    {
        "top" or "top comments" => "Популярные",
        "newest" or "newest first" => "Новые",
        "oldest" => "Старые",
        _ => title,
    };

    public static string Plural(int n, string one, string few, string many)
    {
        int a = Math.Abs(n) % 100, b = a % 10;
        if (a is >= 11 and <= 14) return many;
        return b == 1 ? one : b is >= 2 and <= 4 ? few : many;
    }

    /// <summary>Name of a language code in the UI language, for "translated from Spanish".</summary>
    public static string LangName(string? code) => (code ?? "").ToLowerInvariant() switch
    {
        "en" => T("английского", "English"),
        "es" => T("испанского", "Spanish"),
        "pt" => T("португальского", "Portuguese"),
        "de" => T("немецкого", "German"),
        "fr" => T("французского", "French"),
        "it" => T("итальянского", "Italian"),
        "pl" => T("польского", "Polish"),
        "uk" => T("украинского", "Ukrainian"),
        "tr" => T("турецкого", "Turkish"),
        "ar" => T("арабского", "Arabic"),
        "hi" => T("хинди", "Hindi"),
        "id" => T("индонезийского", "Indonesian"),
        "vi" => T("вьетнамского", "Vietnamese"),
        "ja" => T("японского", "Japanese"),
        "ko" => T("корейского", "Korean"),
        "zh" or "zh-cn" or "zh-tw" => T("китайского", "Chinese"),
        "ru" => T("русского", "Russian"),
        "kk" => T("казахского", "Kazakh"),
        "be" => T("белорусского", "Belarusian"),
        "nl" => T("нидерландского", "Dutch"),
        "th" => T("тайского", "Thai"),
        "tl" or "fil" => T("филиппинского", "Filipino"),
        _ => code ?? "",
    };
}

/// <summary>
/// Comment translation through Google's public translate endpoint (the one browser extensions use, no key).
/// Results are kept in memory for the session; at most 4 requests run at once and nothing is asked for until a comment is on screen.
/// </summary>
public static class Translator
{
    public sealed record Result(string Text, string From, bool Same);

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    }) { Timeout = TimeSpan.FromSeconds(12) };

    private static readonly ConcurrentDictionary<string, Task<Result?>> Cache = new();
    private static readonly SemaphoreSlim Gate = new(4);

    /// <summary>True when the text is already in the target language as far as letters can tell (Cyrillic for ru), so no request is needed.</summary>
    public static bool LooksLike(string text, string target)
    {
        int letters = 0, cyr = 0;
        foreach (var ch in text)
        {
            if (!char.IsLetter(ch)) continue;
            letters++;
            if (ch is >= '\u0400' and <= '\u04FF') cyr++;
        }
        if (letters == 0) return true; // emoji, numbers, links only
        return target == "ru" && cyr * 2 >= letters;
    }

    public static Task<Result?> TranslateAsync(string text, string target)
        => Cache.GetOrAdd(target + "\u0001" + text, _ => RunAsync(text, target));

    /// <summary>A finished translation if there is one, without starting a request.</summary>
    public static Result? Peek(string text, string target)
        => Cache.TryGetValue(target + "\u0001" + text, out var t) && t.IsCompletedSuccessfully ? t.Result : null;

    private static async Task<Result?> RunAsync(string text, string target)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=" + target + "&dt=t&dj=0&ie=UTF-8&oe=UTF-8")
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("q", text)]),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            using var resp = await Http.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) { Paths.Log($"translate: HTTP {(int)resp.StatusCode}"); return null; }
            await using var st = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(st).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.Array) return null;
            var sb = new System.Text.StringBuilder();
            foreach (var seg in root[0].EnumerateArray())
                if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                    sb.Append(seg[0].GetString());
            string from = root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String ? root[2].GetString() ?? "" : "";
            var outText = sb.ToString();
            bool same = from.Equals(target, StringComparison.OrdinalIgnoreCase) || outText.Trim() == text.Trim();
            return new Result(outText, from, same);
        }
        catch (Exception e)
        {
            Paths.Log("translate: " + e.Message);
            return null;
        }
        finally { Gate.Release(); }
    }

    /// <summary>A failed request is not remembered, so the next look at the comment tries again.</summary>
    public static void Forget(string text, string target) => Cache.TryRemove(target + "\u0001" + text, out _);
}
