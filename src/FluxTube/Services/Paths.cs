namespace FluxTube.Services;

public static class Paths
{
    /// <summary>
    /// %USERPROFILE%\.fluxtube, not AppData: packaged launchers virtualize AppData, which would split
    /// the login and history between "started from a terminal" and "started from the shortcut".
    /// </summary>
    public static string Data { get; } = Dir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fluxtube"));
    public static string YtCache => Dir(Path.Combine(Data, "ytcache"));
    public static string PyEnv => Path.Combine(Data, "py");
    public static string PyExe => Path.Combine(PyEnv, "Scripts", "python.exe");
    public static string Cookies => Path.Combine(Data, "cookies.txt");
    public static string Database => Path.Combine(Data, "fluxtube.db");
    public static string SettingsFile => Path.Combine(Data, "settings.json");
    public static string WebViewData => Dir(Path.Combine(Data, "WebView2"));
    public static string Logs => Dir(Path.Combine(Data, "logs"));

    private static readonly object _ytdlpLock = new();
    private static bool _ytdlpChecked;

    /// <summary>Writable yt-dlp copy so it can self-update (YouTube changes often).</summary>
    public static string YtDlp
    {
        get
        {
            var local = Path.Combine(Data, "yt-dlp.exe");
            if (_ytdlpChecked) return local;
            lock (_ytdlpLock)
            {
                if (!_ytdlpChecked)
                {
                    if (!File.Exists(local))
                    {
                        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", "yt-dlp.exe");
                        if (File.Exists(bundled)) File.Copy(bundled, local, overwrite: true);
                    }
                    _ytdlpChecked = true;
                }
            }
            return local;
        }
    }

    private static string? _ffmpeg;
    private static bool _ffmpegSearched;
    public static string? Ffmpeg
    {
        get
        {
            if (!_ffmpegSearched) { _ffmpeg = FindFfmpeg(); _ffmpegSearched = true; }
            return _ffmpeg;
        }
    }
    /// <summary>Directory containing ffmpeg.exe (and ideally ffprobe.exe) for yt-dlp --ffmpeg-location.</summary>
    public static string? FfmpegDir => Ffmpeg is { } f ? Path.GetDirectoryName(f) ?? f : null;
    private static string? _deno;
    private static bool _denoSearched;
    public static string? Deno
    {
        get
        {
            if (!_denoSearched) { _deno = FindOnPath("deno.exe"); _denoSearched = true; }
            return _deno;
        }
    }
    private static string? _node;
    private static bool _nodeSearched;
    public static string? Node
    {
        get
        {
            if (!_nodeSearched) { _node = FindOnPath("node.exe"); _nodeSearched = true; }
            return _node;
        }
    }

    private static IEnumerable<string> ToolSearchDirs()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "tools");
        // The packaged WinUI helper lives in web/ and shares the native app's tools.
        var baseDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (Path.GetFileName(baseDirectory).Equals("web", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(baseDirectory) is { } installDirectory &&
            File.Exists(Path.Combine(installDirectory, "FluxTube.exe")))
        {
            yield return Path.Combine(installDirectory, "tools");
        }
        // Fallback for dev/local builds when the installed app ships bundled tools.
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(localApp, "Programs", "FluxTube", "tools");
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            var dir = raw.Trim().Trim('"');
            if (dir.Length > 0) yield return dir;
        }
        // Explicit WinGet & Node.js locations in case Explorer launched a shortcut with a stale PATH.
        yield return Path.Combine(localApp, "Microsoft", "WinGet", "Links");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs");
    }

    private static string? FindFfmpeg()
    {
        string? firstOnlyFfmpeg = null;
        foreach (var dir in ToolSearchDirs())
        {
            try
            {
                var ff = Path.Combine(dir, "ffmpeg.exe");
                if (!File.Exists(ff)) continue;
                if (File.Exists(Path.Combine(dir, "ffprobe.exe"))) return ff;
                firstOnlyFfmpeg ??= ff;
            }
            catch { }
        }
        return firstOnlyFfmpeg;
    }

    public static string? FindOnPath(string exe)
    {
        foreach (var dir in ToolSearchDirs())
        {
            try
            {
                var p = Path.Combine(dir, exe);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    private static string Dir(string p) { Directory.CreateDirectory(p); return p; }

    /// <summary>One-time move from the first builds' %LOCALAPPDATA%\FluxTube (login, history, settings, web profile).</summary>
    public static void MigrateOldData()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FluxTube");
            if (!Directory.Exists(old) || File.Exists(Database)) return;
            foreach (var name in new[] { "cookies.txt", "settings.json", "fluxtube.db", "fluxtube.db-wal", "fluxtube.db-shm" })
            {
                var src = Path.Combine(old, name);
                if (File.Exists(src)) File.Copy(src, Path.Combine(Data, name), overwrite: false);
            }
            var web = Path.Combine(old, "WebView2");
            if (Directory.Exists(web)) CopyDir(web, WebViewData);
        }
        catch (Exception e) { Log("migrate: " + e.Message); }
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from))
            try { File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: false); } catch { }
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    private static readonly object _logLock = new();
    private static readonly Queue<string> _recentLogs = new(120);
    private static int _logWrites;
    private static int _logSeq;

    public static int LogSequence => Volatile.Read(ref _logSeq);

    public static string[] SnapshotRecentLogs()
    {
        lock (_logLock) return _recentLogs.ToArray();
    }

    public static void ClearLogs()
    {
        try
        {
            var path = Path.Combine(Logs, "app.log");
            lock (_logLock)
            {
                _recentLogs.Clear();
                Interlocked.Increment(ref _logSeq);
                if (File.Exists(path)) File.WriteAllText(path, "");
            }
        }
        catch { }
    }

    public static void LogVerbose(string msg)
    {
        if (AppSettings.Current.DevVerboseLog) Log("[DBG] " + msg);
    }

    public static void Log(string msg)
    {
        try
        {
            var path = Path.Combine(Logs, "app.log");
            var line = $"{DateTime.Now:HH:mm:ss} {msg}";
            lock (_logLock)
            {
                if (_recentLogs.Count >= 120) _recentLogs.Dequeue();
                _recentLogs.Enqueue(line);
                Interlocked.Increment(ref _logSeq);
                if ((++_logWrites & 0xFF) == 1 && File.Exists(path) && new FileInfo(path).Length > 5L * 1024 * 1024)
                {
                    var old = Path.Combine(Logs, "app.old.log");
                    try { File.Move(path, old, overwrite: true); } catch { }
                }
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
