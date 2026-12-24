using System.Text.RegularExpressions;
using FluxTube.Models;

namespace FluxTube.Services;

/// <summary>
/// Music a video is already known to contain, before any listening: the description's "Music" section (YouTube's
/// Content ID match, exact) and lines of the description that name a song ("Music: Artist - Title", "🎵 Title by Artist").
/// A fingerprint can only find what its database holds; these name tracks Shazam does not have (phonk edits,
/// production music) and confirm the ones it does. Measured 2026-12-24 on 40 real edits, montages and vlogs: the
/// section named the song for 27 of them.
/// </summary>
public static partial class KnownMusic
{
    public enum From { YouTube, Description }

    public sealed record Track(string Title, string Artist, string? SongVideoId, From Source)
    {
        public string Display => string.IsNullOrWhiteSpace(Artist) ? Title : $"{Artist} - {Title}";
    }

    public static List<Track> FromWatch(WatchInfo? w, bool withDescription = true)
    {
        var list = new List<Track>();
        if (w == null) return list;
        foreach (var (title, artist, id) in w.Music)
            list.Add(new Track(title, artist, id, From.YouTube));
        if (withDescription)
            foreach (var line in DescriptionLines(w.Description))
            {
                var t = SplitLine(line);
                if (!list.Any(k => Same(k.Title, t.Title)))
                    list.Add(t);
            }
        return list;
    }

    [GeneratedRegex(@"^\s*(?:🎵|🎶|♪|♫|♬)?\s*(?:music|song|songs|track|soundtrack|bgm|music used|song used|музыка|трек|песня|саундтрек)[ \t]*(?:used|in this video)?[ \t]*[:\-–—|][ \t]*(\S.*?)[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex LabelledLine();
    [GeneratedRegex(@"^[ \t]*(?:🎵|🎶|♪|♫|♬)[ \t]*(\S.*?)[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex NoteLine();
    [GeneratedRegex(@"(?i)^(music|songs?|tracks?|music playlist|epidemic sound|soundcloud|spotify|apple music)\b|royalty|copyright|принадлежит|free download|subscri|подпис|instagram|tiktok|twitter|discord|telegram|patreon|boosty|follow|channel|канал|youtube|merch|http|www\.|@|^\d{1,2}:\d{2}|^(unknown|n/?a|none|tba|idk|in the comments?|link below|below|в комментариях|в описании|ниже)\b")]
    private static partial Regex Junk();

    public static IEnumerable<string> DescriptionLines(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rx in new[] { LabelledLine(), NoteLine() })
            foreach (Match m in rx.Matches(description))
            {
                var s = m.Groups[1].Value.Trim(' ', '-', '–', '—', '|', ':', '"', '“', '”', '*');
                if (s.Length < 4 || s.Length > 90 || Junk().IsMatch(s)) continue;
                if (seen.Add(s)) yield return s;
            }
    }

    /// <summary>"Artist - Title", "Title by Artist", or a bare title.</summary>
    private static Track SplitLine(string s)
    {
        foreach (var sep in new[] { " - ", " – ", " — " })
        {
            int i = s.IndexOf(sep, StringComparison.Ordinal);
            if (i > 0) return new Track(s[(i + sep.Length)..].Trim(), s[..i].Trim(), null, From.Description);
        }
        int by = s.LastIndexOf(" by ", StringComparison.OrdinalIgnoreCase);
        if (by > 0) return new Track(s[..by].Trim(), s[(by + 4)..].Trim(), null, From.Description);
        return new Track(s, "", null, From.Description);
    }

    [GeneratedRegex(@"\(.*?\)|\[.*?\]|\bfeat\..*|\bft\..*|\bprod\..*", RegexOptions.IgnoreCase)]
    private static partial Regex Brackets();
    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();

    public static string Bare(string? s) => NonWord().Replace(Brackets().Replace((s ?? "").ToLowerInvariant(), " "), " ").Trim();

    private static bool Same(string a, string b)
    {
        var x = Bare(a); var y = Bare(b);
        return x.Length >= 3 && x == y;
    }

    /// <summary>The recognized track is one the video is known to contain (title equal, or contained in a long one).</summary>
    public static Track? Match(IReadOnlyList<Track>? known, string title, string artist)
    {
        if (known == null || known.Count == 0) return null;
        var ft = Bare(title);
        if (ft.Length < 3) return null;
        var fa = Bare(artist);
        foreach (var k in known)
        {
            var kt = Bare(k.Title);
            if (kt.Length < 3) continue;
            var ka = Bare(k.Artist);
            // "Alone" by Alan Walker is not "Alone" by Marshmello: with both artists known they must share a word
            bool artistOk = ka.Length == 0 || fa.Length == 0 || SharesWord(ka, fa);
            if (kt == ft && artistOk) return k;
            // "Shape of You" vs "Shape of You Lo-fi": whole words only ("Dreams" is not "Daydreams")
            if (artistOk && Math.Min(kt.Length, ft.Length) >= 6 && (HasWords($" {kt} ", ft) || HasWords($" {ft} ", kt))) return k;
            // a description line holding "Artist Title" in one piece
            if (k.Source == From.Description && ka.Length == 0 && fa.Length >= 3 && HasWords($" {kt} ", fa) && HasWords($" {kt} ", ft)) return k;
        }
        return null;
    }

    private static bool HasWords(string padded, string phrase) => padded.Contains($" {phrase} ", StringComparison.Ordinal);

    private static bool SharesWord(string a, string b)
    {
        var bw = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return a.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => w.Length >= 2 && bw.Contains(w));
    }
}
