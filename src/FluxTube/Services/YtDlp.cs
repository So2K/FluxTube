using System.Diagnostics;
using System.Net;

namespace FluxTube.Services;

public static class YtDlp
{
    private static readonly Uri YouTube = new("https://www.youtube.com/");

    /// <summary>Explicit app proxy wins; otherwise use the current Windows proxy for YouTube.</summary>
    public static string? EffectiveProxy
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AppSettings.Current.Proxy)) return AppSettings.Current.Proxy.Trim();
            try
            {
                var proxy = WebRequest.GetSystemWebProxy().GetProxy(YouTube);
                return proxy != null && proxy != YouTube ? proxy.AbsoluteUri : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Options shared by the player (mpv ytdl_hook) and the downloader, as key=value pairs.</summary>
    public static IEnumerable<string> CommonRawOptions(bool forPlayer)
    {
        var s = AppSettings.Current;
        if (File.Exists(Paths.Cookies) && CookieStore.IsLoggedIn) yield return "cookies=" + Paths.Cookies;
        // Chrome TLS impersonation costs ~3 s per YouTube extraction and YouTube does not need it; other sites (TikTok) do benefit
        if (s.Impersonate && !forPlayer) yield return "impersonate=chrome";
        if (EffectiveProxy is { } proxy) yield return "proxy=" + proxy;
        if (forPlayer && s.MarkWatched && CookieStore.IsLoggedIn) yield return "mark-watched=";
        if (Paths.FfmpegDir is { } ffDir) yield return "ffmpeg-location=" + ffDir;
        // yt-dlp's automatic Deno discovery can fail on blocked Windows mount points in PATH.
        if (Paths.Deno is { } deno) yield return "js-runtimes=deno:" + deno;
    }

    private static string? _sanitizedPath;

    /// <summary>
    /// Filters out broken or untrusted Windows mount points from PATH (e.g. WinError 448)
    /// that crash Python's shutil.which inside yt-dlp, and prepends the bundled ffmpeg dir.
    /// </summary>
    public static string SanitizePathEnv()
    {
        if (_sanitizedPath != null) return _sanitizedPath;
        var kept = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var dir = raw.Trim().Trim('"');
            if (dir.Length == 0 || !seen.Add(dir)) return;
            try
            {
                if (!Directory.Exists(dir)) return;
                // Reading the first entry immediately catches WinError 448 (untrusted mount point)
                // without scanning the full directory.
                using var e = Directory.EnumerateFileSystemEntries(dir).GetEnumerator();
                e.MoveNext();
                kept.Add(dir);
            }
            catch { }
        }
        TryAdd(Paths.FfmpegDir);
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            TryAdd(entry);
        return _sanitizedPath = string.Join(';', kept);
    }

    /// <summary>Same options as command-line arguments.</summary>
    public static IEnumerable<string> CommonArgs(bool forPlayer)
    {
        foreach (var kv in CommonRawOptions(forPlayer))
        {
            var i = kv.IndexOf('=');
            yield return "--" + kv[..i];
            var v = kv[(i + 1)..];
            if (v.Length > 0) yield return v;
        }
    }

    /// <summary>Daily self-update in the background. The bundled copy lives in a writable folder for that.</summary>
    public static async Task UpdateIfStaleAsync()
    {
        var s = AppSettings.Current;
        if ((DateTime.UtcNow - s.LastYtDlpUpdate).TotalHours < 20) return;
        try
        {
            var psi = new ProcessStartInfo(Paths.YtDlp, "-U")
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            Paths.Log("yt-dlp -U: " + output.Trim().Replace('\n', ' '));
            s.LastYtDlpUpdate = DateTime.UtcNow;
            s.Save();
        }
        catch (Exception e) { Paths.Log("yt-dlp update failed: " + e.Message); }
    }
}
