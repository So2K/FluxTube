using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluxTube.Models;

namespace FluxTube.Services;

/// <summary>yt-dlp download queue. Works for YouTube and the ~1800 other sites yt-dlp supports (TikTok, etc).</summary>
public sealed class Downloader
{
    public static Downloader Instance { get; } = new();

    public ObservableCollection<DownloadItem> Items { get; } = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DownloadItem> _doneById = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _doneFiles = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, DownloadItem> _doneItems = new();
    private readonly Dictionary<long, Process> _running = new();
    private const int MaxParallel = 3;

    private int _initStarted;

    public void Init()
    {
        if (Interlocked.Exchange(ref _initStarted, 1) != 0) return;
        foreach (var d in Db.Downloads())
        {
            if (d.Status is "queued" or "downloading") { d.Status = "error"; d.Error = "прервано при закрытии"; }
            Items.Add(d);
            if (d.IsDone && d.File != null)
            {
                _doneFiles[d.Id] = d.File;
                MarkDone(d);
            }
        }
    }

    public void InitAsync()
    {
        if (Interlocked.Exchange(ref _initStarted, 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var list = Db.Downloads();
                foreach (var d in list)
                {
                    if (d.Status is "queued" or "downloading") { d.Status = "error"; d.Error = "прервано при закрытии"; }
                    if (d.IsDone && d.File != null)
                    {
                        _doneFiles[d.Id] = d.File;
                        MarkDone(d);
                    }
                }
                if (list.Count > 0)
                {
                    UiThread.Post(() =>
                    {
                        foreach (var d in list) Items.Add(d);
                    });
                }
            }
            catch (Exception e) { Paths.Log("downloader init: " + e.Message); }
        });
    }

    public void Shutdown()
    {
        lock (_running)
        {
            foreach (var p in _running.Values) try { p.Kill(true); } catch { }
            _running.Clear();
        }
    }

    public DownloadItem Enqueue(string url, string? title = null, string? channel = null, string? videoId = null, string? quality = null,
        double clipFrom = -1, double clipTo = -1)
    {
        var d = new DownloadItem
        {
            Url = url, Title = title ?? url, Channel = channel ?? "", VideoId = videoId,
            Quality = quality ?? AppSettings.Current.DownloadQuality, Status = "queued",
            ClipFrom = clipTo > clipFrom && clipFrom >= 0 ? clipFrom : -1, ClipTo = clipTo > clipFrom && clipFrom >= 0 ? clipTo : -1,
        };
        d.Id = Db.AddDownload(d);
        Items.Insert(0, d);
        Pump();
        return d;
    }

    public void Retry(DownloadItem d)
    {
        if (d.IsActive) return;
        _doneFiles.TryRemove(d.Id, out _);
        _doneItems.TryRemove(d.Id, out _);
        d.Status = "queued";
        d.Error = null;
        d.Progress = 0;
        d.Speed = "";
        d.IsPostProcessing = false;
        d.PostProcessText = "";
        d.File = null;
        Db.UpdateDownload(d);
        Pump();
    }

    /// <summary>
    /// Asked of a running attempt: is it still wanted? "queued" while an attempt runs means canceled and then asked for
    /// again: the new attempt starts when this one is over, and this one must not report its end as the new one's.
    /// </summary>
    private static bool Stopped(DownloadItem d) => d.Status is "canceled" or "queued";

    /// <summary>Attempts that have not wound up yet: item id and its video.</summary>
    private readonly Dictionary<long, string?> _busy = new();

    private bool VideoBusy(string? videoId, long exceptId)
    {
        lock (_running) return _busy.Any(b => b.Key != exceptId && b.Value != null && b.Value == videoId);
    }

    public void Cancel(DownloadItem d)
    {
        lock (_running)
        {
            if (_running.TryGetValue(d.Id, out var p)) try { p.Kill(true); } catch { }
        }
        d.Status = "canceled";
        d.IsPostProcessing = false;
        d.PostProcessText = "";
        d.Speed = "";
        Db.UpdateDownload(d);
        var videoId = d.VideoId;
        var quality = d.Quality;
        var dir = AppSettings.Current.DownloadDir;
        if (!string.IsNullOrEmpty(videoId))
            _ = Task.Run(() =>
            {
                Thread.Sleep(350);
                // started again meanwhile, or the same video is being fetched in another quality: those files are in use
                if (d.IsActive || !d.IsClip && VideoBusy(videoId, d.Id)) return;
                if (d.IsClip) CleanupClipTemp(dir, d); else CleanupStaleFiles(dir, videoId, quality, includeTarget: true);
            });
    }

    public void Remove(DownloadItem d, bool deleteFile)
    {
        if (d.IsActive) Cancel(d);
        if (deleteFile)
        {
            try { if (d.File != null && File.Exists(d.File)) File.Delete(d.File); } catch { }
            try { if (d.ThumbFile != null && File.Exists(d.ThumbFile)) File.Delete(d.ThumbFile); } catch { }
        }
        Db.DeleteDownload(d.Id);
        _doneFiles.TryRemove(d.Id, out _);
        _doneItems.TryRemove(d.Id, out _);
        // (only if this item is what marks the video downloaded: removing a piece leaves the whole file marked)
        if (!string.IsNullOrEmpty(d.VideoId) && _doneById.TryGetValue(d.VideoId, out var marked) && marked == d) _doneById.TryRemove(d.VideoId, out _);
        Items.Remove(d);
        // the same video may also be there as sound or in another quality
        if (!string.IsNullOrEmpty(d.VideoId))
            foreach (var o in Items.Where(o => o.VideoId == d.VideoId && o.IsDone).ToList()) MarkDone(o);
    }

    /// <summary>Test hook: a finished download that is in the list only.</summary>
    internal void TestAdd(DownloadItem d) { Items.Insert(0, d); MarkDone(d); }

    /// <summary>The finished download that stands for a video. A sound-only one never hides a downloaded picture.</summary>
    private void MarkDone(DownloadItem d)
    {
        if (string.IsNullOrEmpty(d.VideoId) || d.IsClip) return;
        _doneItems[d.Id] = d;
        _doneById.AddOrUpdate(d.VideoId, d, (_, have) =>
        {
            if (have == d || !have.IsDone || have.File == null || !File.Exists(have.File)) return d;
            if (have.IsAudioOnly != d.IsAudioOnly) return d.IsAudioOnly ? have : d;
            return have.AddedAt > d.AddedAt ? have : d; // the newer of two alike, in whatever order they are read
        });
    }

    public bool IsDownloaded(string videoId, out DownloadItem? item)
    {
        // (a downloaded piece is not the video: offline playback and recognition need the whole file)
        if (_doneById.TryGetValue(videoId, out var d) && d.IsDone && !d.IsClip && d.File != null && File.Exists(d.File))
        {
            item = d;
            return true;
        }
        // its file was moved or deleted by hand: the same video may be there in another form
        if (d != null)
            foreach (var o in _doneItems.Values.Where(o => o.VideoId == videoId && o.IsDone).OrderBy(o => o.IsAudioOnly))
                if (o.File != null && File.Exists(o.File)) { item = o; return true; }
        item = null;
        return false;
    }

    private void Pump()
    {
        // by status, not by the running list: a download joins that list only once its task has started
        int active = Items.Count(i => i.Status == "downloading");
        foreach (var d in Items.Reverse().Where(i => i.Status == "queued").ToList())
        {
            // the same video twice (sound and picture) goes one after the other: each start clears the other's half-made files
            lock (_running)
                if (_busy.ContainsKey(d.Id)) continue; // its canceled attempt is still winding up and calls Pump when done
            if (!d.IsClip && !string.IsNullOrEmpty(d.VideoId) && VideoBusy(d.VideoId, d.Id)) continue;
            if (active++ >= MaxParallel) break;
            lock (_running) _busy[d.Id] = d.IsClip ? null : d.VideoId;
            d.Status = "downloading";
            _ = Task.Run(() => RunAsync(d));
        }
    }

    private static void Ui(Action a) => UiThread.Post(a);

    private static string DownloadFormatFor(string quality) => quality == "audio"
        // Prefer native AAC M4A so YouTube audio skips 30-60s of CPU Opus->AAC transcoding;
        // falls back to Opus/bestaudio for sites without native M4A (FFmpegExtractAudio handles those).
        ? "ba[format_id!*=drc][ext=m4a][acodec^=mp4a]/ba[format_id!*=drc][ext=m4a]/ba[format_id!*=drc][acodec^=opus]/ba[format_id!*=drc]/ba/b"
        : AppSettings.FormatFor(quality);

    private static List<string> BuildArgs(DownloadItem d, string dir, bool safeFallback)
    {
        var s = AppSettings.Current;
        var args = new List<string>
        {
            d.Url, "--no-playlist", "--no-colors", "--encoding", "utf-8", "--newline", "--progress",
            "--force-overwrites", "--no-continue",
            "--retries", "5", "--fragment-retries", "5", "--socket-timeout", "15",
            "-f", DownloadFormatFor(d.Quality),
            "-P", dir,
            "-o", d.IsClip
                ? $"%(uploader|Unknown).80B/%(title).140B [%(id)s] ({ClipTag(d)}).%(ext)s"
                : "%(uploader|Unknown).80B/%(title).150B [%(id)s].%(ext)s",
            "-o", "thumbnail:.thumbs/%(id)s.%(ext)s",
            "--no-mtime", "-N", "4",
            "--progress-template", "download:FTP %(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s|%(progress.total_bytes,progress.total_bytes_estimate)s",
            "--progress-template", "postprocess:FTPP %(progress.status)s|%(progress.postprocessor)s",
            "--print", "before_dl:FTI %(id)s\t%(duration)s\t%(uploader)s\t%(title)s",
            "--print", "after_move:FTF %(filepath)s",
        };
        if (d.IsClip)
            // only this piece is fetched (ffmpeg reads from the start time on); chapters and sponsor cuts would not line up
            args.AddRange(["--download-sections", FormattableString.Invariant($"*{d.ClipFrom:0.###}-{d.ClipTo:0.###}")]);
        if (!safeFallback)
            args.AddRange(d.IsClip
                ? ["--write-thumbnail", "--convert-thumbnails", "jpg", "--embed-metadata"]
                : ["--write-thumbnail", "--convert-thumbnails", "jpg", "--embed-metadata", "--embed-chapters"]);
        if (d.Quality == "audio")
        {
            if (!safeFallback)
                args.AddRange(["-x", "--audio-format", "m4a"]);
        }
        else
        {
            args.AddRange(["--merge-output-format", "mp4"]);
        }
        if (s.SponsorBlockOnDownload && !safeFallback && !d.IsClip)
            args.AddRange(["--sponsorblock-remove", string.Join(',', s.SponsorCategories)]);
        args.AddRange(YtDlp.CommonArgs(forPlayer: false));
        return args;
    }

    private bool IsProtectedFile(string path) =>
        _doneFiles.Values.Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));

    private void CleanupStaleFiles(string dir, string? videoId, string quality, bool includeTarget)
    {
        if (string.IsNullOrEmpty(videoId) || !Directory.Exists(dir)) return;
        var tag = $"[{videoId}]";
        var targetExt = quality == "audio" ? ".m4a" : ".mp4";
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var file in Directory.EnumerateFiles(dir, $"*{tag}*", opts))
            {
                if (IsProtectedFile(file)) continue;
                var name = Path.GetFileName(file);
                var idx = name.LastIndexOf(tag, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;
                var tail = name[(idx + tag.Length)..];
                if (tail.StartsWith(" (", StringComparison.Ordinal)) continue; // a piece's files ("[id] (1m02s-1m32s)") belong to that download
                bool isTemp =
                    tail.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    tail.Contains(".part-Frag", StringComparison.OrdinalIgnoreCase) ||
                    tail.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) ||
                    tail.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
                    tail.Contains(".temp.", StringComparison.OrdinalIgnoreCase) ||
                    IsSplitStreamTail(tail);
                bool isTarget = includeTarget && tail.Equals(targetExt, StringComparison.OrdinalIgnoreCase);
                if (isTemp || isTarget)
                    try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static bool IsSplitStreamTail(string tail)
    {
        // Matches yt-dlp intermediate split-format suffixes like ".f140.m4a", ".f251.webm", ".f399.mp4"
        if (!tail.StartsWith(".f", StringComparison.OrdinalIgnoreCase) || tail.Length < 5) return false;
        int i = 2;
        while (i < tail.Length && char.IsAsciiDigit(tail[i])) i++;
        return i > 2 && i < tail.Length && tail[i] == '.';
    }

    private static bool IsOutOfSpaceError(string err) =>
        err.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) ||
        err.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
        err.Contains("disk full", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldFallbackRetry(string err) =>
        !IsOutOfSpaceError(err) && (
            err.Contains("Postprocessing", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("ffprobe", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("moov atom", StringComparison.OrdinalIgnoreCase) ||
            err.Contains("Invalid data found", StringComparison.OrdinalIgnoreCase));

    private static long GetAvailableDiskSpace(string dir, out string driveRoot)
    {
        driveRoot = "";
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return -1;
            driveRoot = root;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    private async Task<(int ExitCode, string Error)> RunAttemptAsync(DownloadItem d, string dir, bool safeFallback)
    {
        var args = BuildArgs(d, dir, safeFallback);
        var psi = new ProcessStartInfo(Paths.YtDlp)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PATH"] = YtDlp.SanitizePathEnv();

        var errors = new StringBuilder();
        var warnings = new StringBuilder();
        var errLock = new object();
        if (Stopped(d)) return (-1, "");
        using var p = Process.Start(psi)!;
        lock (_running)
        {
            if (Stopped(d)) { try { p.Kill(true); } catch { } return (-1, ""); }
            _running[d.Id] = p;
        }
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.StartsWith("FTPP "))
            {
                Handle(d, e.Data);
                return;
            }
            if (d.IsClip && ClipProgress(d, e.Data)) return;
            if (e.Data.Contains("ERROR")) lock (errLock) errors.AppendLine(e.Data);
            else if (e.Data.Contains("WARNING")) lock (errLock) warnings.AppendLine(e.Data);
        };
        p.BeginErrorReadLine();
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            Handle(d, line);
        await p.WaitForExitAsync();
        p.WaitForExit(); // wait for async ErrorDataReceived flush
        string errCopy;
        lock (errLock)
            errCopy = errors.Length > 0 ? errors.ToString().Trim() : warnings.ToString().Trim();
        return (p.ExitCode, errCopy);
    }

    private async Task RunAsync(DownloadItem d)
    {
        var dir = AppSettings.Current.DownloadDir;
        Ui(() =>
        {
            if (d.Status != "downloading") return;
            d.Progress = 0;
            d.Speed = "";
            d.IsPostProcessing = false;
            d.PostProcessText = "";
            d.File = null;
        });

        try
        {
            Directory.CreateDirectory(dir); // an unplugged drive ends as an error on the card, not as an endless "downloading"
            var freeBytes = GetAvailableDiskSpace(dir, out var driveRoot);
            if (freeBytes >= 0 && freeBytes < 64L * 1024 * 1024)
            {
                var msg = L.T(
                    $"Недостаточно места на диске {driveRoot} (свободно {Fmt.Size(freeBytes)})",
                    $"Not enough disk space on {driveRoot} ({Fmt.Size(freeBytes)} free)");
                Paths.Log($"download {d.VideoId ?? d.Url}: {msg}");
                Ui(() =>
                {
                    if (Stopped(d)) return;
                    d.IsPostProcessing = false; d.PostProcessText = ""; d.Speed = "";
                    d.Status = "error"; d.Error = msg;
                    d.Refresh(); Db.UpdateDownload(d);
                });
                return;
            }

            int exitCode; string errCopy;
            bool viaProxy = false;
            if (d.IsClip)
            {
                // YouTube: the piece is read through the local proxy in short ranges, at full speed (yt-dlp's own way reads
                // it from the start time on at about playback speed); anything else, or a failure here, goes the yt-dlp way
                (viaProxy, errCopy) = await ClipViaProxyAsync(d, dir);
                exitCode = viaProxy ? 0 : 1;
                if (!viaProxy && !Stopped(d))
                {
                    Paths.Log($"download clip {d.VideoId ?? d.Url}: {(errCopy.Length > 0 ? errCopy : "not YouTube")}, trying yt-dlp sections");
                    d.File = null;
                    (exitCode, errCopy) = await RunAttemptAsync(d, dir, safeFallback: false);
                }
            }
            else
            {
                CleanupStaleFiles(dir, d.VideoId, d.Quality, includeTarget: true);
                (exitCode, errCopy) = await RunAttemptAsync(d, dir, safeFallback: false);
            }
            var ok = exitCode == 0 && !string.IsNullOrEmpty(d.File) && File.Exists(d.File) && new FileInfo(d.File).Length > 0;

            if (!ok && !Stopped(d) && !viaProxy && ShouldFallbackRetry(errCopy))
            {
                Paths.Log($"download {d.VideoId ?? d.Url}: postprocessing error ({LastErrorLine(errCopy)}), retrying in safe mode");
                if (!d.IsClip) CleanupStaleFiles(dir, d.VideoId, d.Quality, includeTarget: true);
                d.File = null;
                Ui(() =>
                {
                    if (d.Status != "downloading") return;
                    d.Progress = 0;
                    d.Speed = "";
                    d.IsPostProcessing = true;
                    d.PostProcessText = L.T("Повторная обработка…", "Retrying processing…");
                });
                (exitCode, errCopy) = await RunAttemptAsync(d, dir, safeFallback: true);
                ok = exitCode == 0 && !string.IsNullOrEmpty(d.File) && File.Exists(d.File) && new FileInfo(d.File).Length > 0;
            }

            if (!ok && !Stopped(d))
            {
                if (!d.IsClip) CleanupStaleFiles(dir, d.VideoId, d.Quality, includeTarget: true);
                else CleanupClipTemp(dir, d);
                Paths.Log($"download failed {d.VideoId ?? d.Url}: exit={exitCode} {LastErrorLine(errCopy)}");
            }

            string postRoot = "";
            var postFree = ok ? -1 : GetAvailableDiskSpace(dir, out postRoot);

            Ui(() =>
            {
                if (Stopped(d)) return;
                d.IsPostProcessing = false;
                d.PostProcessText = "";
                d.Speed = "";
                if (ok)
                {
                    d.Status = "done";
                    d.Progress = 100;
                    try { d.SizeBytes = new FileInfo(d.File!).Length; } catch { }
                    _doneFiles[d.Id] = d.File!;
                    if (d.VideoId != null)
                    {
                        var thumb = Path.Combine(dir, ".thumbs", d.VideoId + ".jpg");
                        if (File.Exists(thumb)) d.ThumbFile = thumb;
                        MarkDone(d);
                    }
                }
                else
                {
                    d.Status = "error";
                    if (IsOutOfSpaceError(errCopy) || (postFree >= 0 && postFree < 32L * 1024 * 1024))
                        d.Error = L.T($"На диске {postRoot} закончилось место", $"Disk {postRoot} is out of space");
                    else
                        d.Error = LastErrorLine(errCopy) is { Length: > 0 } lastErr
                            ? lastErr
                            : exitCode == 0
                                ? L.T("Файл не создан или пустой", "Output file is missing or empty")
                                : $"код {exitCode}";
                }
                d.Refresh();
                Db.UpdateDownload(d);
            });
        }
        catch (Exception e)
        {
            Paths.Log($"download exception {d.VideoId ?? d.Url}: {e.GetType().Name}: {e.Message} at {e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
            Ui(() =>
            {
                if (Stopped(d)) return;
                d.IsPostProcessing = false;
                d.PostProcessText = "";
                d.Speed = "";
                d.Status = "error";
                d.Error = e.Message;
                d.Refresh();
                Db.UpdateDownload(d);
            });
        }
        finally
        {
            lock (_running) _running.Remove(d.Id);
            // after the end posted above has been dealt with: a retry in between must not be taken for this attempt
            Ui(() => { lock (_running) _busy.Remove(d.Id); Pump(); });
        }
    }

    // ---------------- a piece of a video ----------------

    /// <summary>"1h02m03s-1h05m00s": the piece in a file name (no colons on Windows).</summary>
    private static string ClipTag(DownloadItem d) => $"{Hms(d.ClipFrom)}-{Hms(d.ClipTo)}";

    private static string Hms(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Round(sec)));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m{t.Seconds:00}s" : $"{t.Minutes}m{t.Seconds:00}s";
    }

    /// <summary>ffmpeg's "time=00:01:23.45" (yt-dlp sections) or "out_time_us=83450000" (proxy way) as the piece's progress.</summary>
    private bool ClipProgress(DownloadItem d, string line)
    {
        double at;
        int i = line.IndexOf("out_time_us=", StringComparison.Ordinal);
        if (i >= 0)
        {
            if (!long.TryParse(line.AsSpan(i + 12).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)) return true;
            at = us / 1e6;
        }
        else
        {
            i = line.IndexOf(" time=", StringComparison.Ordinal);
            if (i < 0 || !line.Contains("size=", StringComparison.Ordinal)) return false;
            var s = line.AsSpan(i + 6);
            int sp = s.IndexOf(' ');
            if (sp > 0) s = s[..sp];
            if (!TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) return true;
            at = ts.TotalSeconds;
        }
        double len = d.ClipTo - d.ClipFrom;
        if (len <= 0) return true;
        double pct = Math.Clamp(at / len * 100.0, 0, 99.5);
        Ui(() =>
        {
            if (d.Status != "downloading") return;
            d.IsPostProcessing = false;
            d.PostProcessText = "";
            d.Progress = pct;
            d.Speed = L.T($"{Fmt.Clock(at)} из {Fmt.Clock(len)}", $"{Fmt.Clock(at)} of {Fmt.Clock(len)}");
        });
        return true;
    }

    private static string SafeName(string s, int max)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(Array.IndexOf(bad, c) >= 0 || c < ' ' ? '_' : c);
        var r = sb.ToString().Trim().TrimEnd('.');
        if (r.Length > max) r = r[..max].TrimEnd();
        return r.Length == 0 ? "_" : r;
    }

    /// <summary>
    /// Runs a helper process as part of this download (Cancel kills it); lines go to the callbacks. It is killed (code -2)
    /// when it runs past total or prints nothing for stall: a dead link must not hang the queue.
    /// </summary>
    private async Task<int> RunToolAsync(DownloadItem d, string exe, IEnumerable<string> args, Action<string>? onOut, Action<string>? onErr,
        TimeSpan? total = null, TimeSpan? stall = null, Func<string, bool>? alive = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PATH"] = YtDlp.SanitizePathEnv();
        if (Stopped(d)) return -1;
        using var p = Process.Start(psi)!;
        lock (_running)
        {
            if (Stopped(d)) { try { p.Kill(true); } catch { } return -1; }
            _running[d.Id] = p;
        }
        long started = Environment.TickCount64, lastLine = started;
        int killed = 0;
        using var watch = new Timer(_ =>
        {
            long now = Environment.TickCount64;
            if ((total is { } tt && now - started > tt.TotalMilliseconds) || (stall is { } st && now - Interlocked.Read(ref lastLine) > st.TotalMilliseconds))
            {
                if (p.HasExited) return;
                Interlocked.Exchange(ref killed, 1);
                try { p.Kill(true); } catch { }
            }
        }, null, 1000, 1000);
        try
        {
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) { if (alive == null) Interlocked.Exchange(ref lastLine, Environment.TickCount64); onErr?.Invoke(e.Data); } };
            p.BeginErrorReadLine();
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                // ffmpeg's -progress block comes every half second even with no data: only real progress counts as alive
                if (alive == null || alive(line)) Interlocked.Exchange(ref lastLine, Environment.TickCount64);
                onOut?.Invoke(line);
            }
            await p.WaitForExitAsync();
            p.WaitForExit();
            if (Volatile.Read(ref killed) == 1) Paths.Log($"download {d.VideoId ?? d.Url}: {Path.GetFileNameWithoutExtension(exe)} stopped after {(Environment.TickCount64 - started) / 1000} s (no answer)");
            return Volatile.Read(ref killed) == 1 ? -2 : p.ExitCode;
        }
        finally { lock (_running) if (_running.TryGetValue(d.Id, out var cur) && cur == p) _running.Remove(d.Id); }
    }

    /// <summary>
    /// A piece of a YouTube video: yt-dlp picks the formats for the chosen quality and gives their links, the local proxy
    /// serves them in short ranges and ffmpeg copies just the piece (no re-encoding). Returns false with a reason when the
    /// links are not YouTube's or something fails, so the caller can try yt-dlp's own sections.
    /// </summary>
    private async Task<(bool Ok, string Error)> ClipViaProxyAsync(DownloadItem d, string dir)
    {
        if (Paths.Ffmpeg is not { } ffmpeg) return (false, "no ffmpeg");
        var json = new StringBuilder();
        var err = new StringBuilder();
        var args = new List<string> { d.Url, "--no-playlist", "--no-colors", "--encoding", "utf-8", "--no-warnings", "-j", "--skip-download", "--socket-timeout", "15",
            "-f", DownloadFormatFor(d.Quality) };
        args.AddRange(YtDlp.CommonArgs(forPlayer: false));
        Ui(() => { if (d.Status == "downloading") { d.IsPostProcessing = true; d.PostProcessText = L.T("Ищем фрагмент…", "Finding the piece…"); } });
        int code = await RunToolAsync(d, Paths.YtDlp, args, l => json.AppendLine(l), l => { if (l.Contains("ERROR")) err.AppendLine(l); },
            total: TimeSpan.FromSeconds(120));
        if (Stopped(d)) return (false, "");
        if (code != 0 || json.Length == 0) return (false, err.Length > 0 ? LastErrorLine(err.ToString()) : $"yt-dlp {code}");

        System.Text.Json.Nodes.JsonNode? info;
        try { info = System.Text.Json.Nodes.JsonNode.Parse(json.ToString()); }
        catch (Exception e) { return (false, "info: " + e.Message); }
        if (info == null) return (false, "no info");
        string Str(System.Text.Json.Nodes.JsonNode? n, string k) => n?[k] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

        var parts = new List<System.Text.Json.Nodes.JsonNode>();
        if (info["requested_formats"] is System.Text.Json.Nodes.JsonArray rf) parts.AddRange(rf.Where(x => x != null).Select(x => x!));
        else parts.Add(info);
        if (parts.Count == 0 || parts.Any(f => !Str(f, "url").Contains(".googlevideo.com/", StringComparison.Ordinal)))
            return (false, "");

        string id = Str(info, "id"), title = Str(info, "title"), uploader = Str(info, "uploader");
        double total = info["duration"] is System.Text.Json.Nodes.JsonValue dv && dv.TryGetValue<double>(out var dd) ? dd : 0;
        if (total > 0 && d.ClipFrom >= total)
            return (false, L.T("начало фрагмента после конца видео", "the piece starts after the end of the video"));
        // what a complete piece measures: a link that dies mid-way ends ffmpeg's input early and ffmpeg calls that success
        double expect = (total > 0 ? Math.Min(d.ClipTo, total) : d.ClipTo) - d.ClipFrom;
        Ui(() =>
        {
            if (id.Length > 0) d.VideoId = id;
            if (title.Length > 0) d.Title = title;
            d.Channel = uploader;
            d.DurationS = d.ClipTo - d.ClipFrom;
            d.Refresh();
            Db.UpdateDownload(d);
        });

        bool audioOnly = d.Quality == "audio" || parts.All(f => Str(f, "vcodec") is "none" or "");
        string acodec = parts.Select(f => Str(f, "acodec")).FirstOrDefault(c => c is not ("none" or "")) ?? "";
        string ext = audioOnly ? (acodec.StartsWith("mp4a", StringComparison.Ordinal) ? "m4a" : acodec.StartsWith("opus", StringComparison.Ordinal) ? "opus" : "mka") : "mp4";
        string sub = Path.Combine(dir, SafeName(uploader.Length > 0 ? uploader : "Unknown", 80));
        Directory.CreateDirectory(sub);
        string target = ReserveTarget(Path.Combine(sub, $"{SafeName(title.Length > 0 ? title : id, 140)} [{id}] ({ClipTag(d)})"), ext);
        try { return await CutAsync(); }
        finally { lock (_reserved) _reserved.Remove(target); }

        async Task<(bool, string)> CutAsync()
        {
        string part = target + ".part";

        var ff = new List<string> { "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-progress", "pipe:1", "-nostats" };
        string from = d.ClipFrom.ToString("0.###", CultureInfo.InvariantCulture), len = (d.ClipTo - d.ClipFrom).ToString("0.###", CultureInfo.InvariantCulture);
        int n = 0;
        var maps = new List<string>();
        foreach (var f in parts)
        {
            var headers = new Dictionary<string, string>();
            if (f["http_headers"] is System.Text.Json.Nodes.JsonObject h)
                foreach (var kv in h) if (kv.Value is System.Text.Json.Nodes.JsonValue hv && hv.TryGetValue<string>(out var s)) headers[kv.Key] = s;
            var local = Player.StreamProxy.Instance.Register(Str(f, "url"), 0, headers, 0, null);
            bool hasV = Str(f, "vcodec") is not ("none" or ""), hasA = Str(f, "acodec") is not ("none" or "");
            if (audioOnly && !hasA) continue;
            // reconnect to the proxy if a read fails: it fetches the rest with a fresh upstream request
            ff.AddRange(["-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "4", "-ss", from, "-t", len, "-i", local]);
            if (hasV && !audioOnly) maps.AddRange(["-map", $"{n}:v:0"]);
            if (hasA) maps.AddRange(["-map", $"{n}:a:0"]);
            n++;
        }
        if (n == 0 || maps.Count == 0) return (false, "no streams");
        ff.AddRange(maps);
        ff.AddRange(["-c", "copy", "-map_metadata", "-1", "-metadata", "title=" + title, "-metadata", "artist=" + uploader,
            "-metadata", "comment=" + d.Url + $" ({d.ClipText})"]);
        if (ext is "mp4" or "m4a") ff.AddRange(["-movflags", "+faststart"]);
        ff.AddRange(["-f", ext switch { "m4a" => "ipod", "opus" => "ogg", "mka" => "matroska", _ => "mp4" }, part]);

        var sw = Stopwatch.StartNew();
        long size = 0;
        for (int attempt = 1; ; attempt++)
        {
            Ui(() => { if (d.Status == "downloading") { d.IsPostProcessing = false; d.PostProcessText = ""; d.Progress = 0; } });
            var ffErr = new StringBuilder();
            double got = 0, aliveAt = -1;
            code = await RunToolAsync(d, ffmpeg, ff, l =>
            {
                if (l.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(l.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                    got = Math.Max(got, us / 1e6);
                ClipProgress(d, l);
            }, l => ffErr.AppendLine(l), stall: TimeSpan.FromSeconds(60), total: TimeSpan.FromSeconds(Math.Max(600, expect * 2)),
                alive: l =>
                {
                    if (!l.StartsWith("out_time_us=", StringComparison.Ordinal) || !long.TryParse(l.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)) return false;
                    if (us / 1e6 <= aliveAt) return false;
                    aliveAt = us / 1e6;
                    return true;
                });
            if (Stopped(d)) { try { File.Delete(part); } catch { } return (false, ""); }
            size = File.Exists(part) ? new FileInfo(part).Length : 0;
            string why = code != 0 || size == 0
                ? "ffmpeg: " + (ffErr.Length > 0 ? ffErr.ToString().Trim().Split('\n')[^1].Trim() : $"code {code}")
                : got < expect - 1.5 || (attempt == 1 && Environment.GetEnvironmentVariable("FLUX_TEST_CLIP_SHORT") is { Length: > 0 }) // the retry path, for tests
                    ? FormattableString.Invariant($"cut short at {got:0.0} of {expect:0.0} s")
                    : "";
            if (why.Length == 0) break;
            try { File.Delete(part); } catch { }
            Paths.Log($"download clip {id} {d.ClipText}: {why} (attempt {attempt})");
            if (attempt >= 2) return (false, why);
        }
        try { File.Move(part, target, overwrite: false); }
        catch (Exception e) { try { File.Delete(part); } catch { } return (false, "save: " + e.Message); }
        if (Stopped(d)) { try { File.Delete(target); } catch { } return (false, ""); }
        d.File = target;
        Paths.Log($"download clip {id} {d.ClipText} via proxy: {Fmt.Size(size)} in {sw.ElapsedMilliseconds} ms -> {Path.GetFileName(target)}");
        return (true, "");
        }
    }

    private static readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"name.ext", or "name #2.ext"... when that file, its .part or another running piece already has it.</summary>
    private static string ReserveTarget(string stem, string ext)
    {
        lock (_reserved)
        {
            for (int n = 1; ; n++)
            {
                var p = n == 1 ? $"{stem}.{ext}" : $"{stem} #{n}.{ext}";
                if (File.Exists(p) || File.Exists(p + ".part") || _reserved.Contains(p)) continue;
                _reserved.Add(p);
                return p;
            }
        }
    }

    /// <summary>A failed or canceled piece's own leftovers ("... [id] (tag).part", ".f251.webm", ".ytdl"), never a finished file.</summary>
    private void CleanupClipTemp(string dir, DownloadItem d)
    {
        if (string.IsNullOrEmpty(d.VideoId) || !Directory.Exists(dir)) return;
        try
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var file in Directory.EnumerateFiles(dir, $"*[{d.VideoId}] ({ClipTag(d)})*", opts))
            {
                if (IsProtectedFile(file)) continue;
                var name = Path.GetFileName(file);
                bool temp = name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) || name.Contains(".part-Frag", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase) || name.Contains(".temp.", StringComparison.OrdinalIgnoreCase)
                    || System.Text.RegularExpressions.Regex.IsMatch(name, @"\)\.f\d+\.\w+$");
                if (temp) try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static string LastErrorLine(string err)
    {
        // only blank lines (yt-dlp killed by a cancel) left an empty array here: [^1] threw, the item never left "downloading"
        var lines = err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "" : lines[^1].Replace("ERROR: ", "");
    }

    private static bool IsMissingMetric(string s) =>
        string.IsNullOrEmpty(s) ||
        s.Equals("NA", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("N/A", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
        s.Equals("Unknown B/s", StringComparison.OrdinalIgnoreCase);

    private static string PostProcessLabel(string pp) => pp switch
    {
        "Merger" or "FFmpegMerger" => L.T("Склейка видео и аудио…", "Merging video and audio…"),
        "ExtractAudio" or "FFmpegExtractAudio" => L.T("Конвертация аудио…", "Converting audio…"),
        "FixupM4a" or "FFmpegFixupM4a" or "FixupStretched" or "FixupM3u8" or "FixupTimestamp" => L.T("Оптимизация контейнера…", "Optimizing container…"),
        "Metadata" or "FFmpegMetadata" or "ModifyChapters" => L.T("Запись метаданных…", "Writing metadata…"),
        "ThumbnailsConvertor" or "EmbedThumbnail" or "FFmpegThumbnailsConvertor" => L.T("Обработка обложки…", "Processing thumbnail…"),
        "SponsorBlock" => L.T("Вырезание рекламы…", "Removing sponsor segments…"),
        "MoveFiles" => L.T("Сохранение файла…", "Saving file…"),
        _ => L.T("Финализация файла…", "Finalizing file…"),
    };

    private void Handle(DownloadItem d, string line)
    {
        if (line.StartsWith("FTP "))
        {
            var f = line[4..].Split('|');
            if (f.Length < 4) return;
            var pctRaw = f[0].Trim().TrimStart('~').Trim().TrimEnd('%');
            var parsedPct = double.TryParse(pctRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct);
            var speed = f[1].Trim();
            var eta = f[2].Trim();
            var hasSpeed = !IsMissingMetric(speed);
            var hasEta = !IsMissingMetric(eta) && eta != "00:00";
            var speedText = hasSpeed && hasEta
                ? $"{speed} · {L.T("осталось", "ETA")} {eta}"
                : hasSpeed ? speed : "";
            Ui(() =>
            {
                if (d.Status != "downloading") return;
                if (parsedPct) d.Progress = Math.Clamp(pct, 0, 100);
                if (parsedPct && pct >= 99.9)
                {
                    d.IsPostProcessing = true;
                    if (string.IsNullOrEmpty(d.PostProcessText))
                        d.PostProcessText = L.T("Завершение загрузки…", "Finishing download…");
                    d.Speed = "";
                }
                else
                {
                    d.IsPostProcessing = false;
                    d.PostProcessText = "";
                    d.Speed = speedText;
                }
            });
        }
        else if (line.StartsWith("FTPP "))
        {
            var f = line[5..].Split('|', 2);
            var status = f.Length > 0 ? f[0].Trim() : "";
            var pp = f.Length > 1 ? f[1].Trim() : "";
            var label = PostProcessLabel(pp);
            Ui(() =>
            {
                if (d.Status != "downloading") return;
                d.Progress = 100;
                d.IsPostProcessing = true;
                if (!status.Equals("finished", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(d.PostProcessText))
                    d.PostProcessText = label;
                d.Speed = "";
            });
        }
        else if (line.StartsWith("FTI "))
        {
            var f = line[4..].Split('\t', 4);
            if (f.Length < 4) return;
            double.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var dur);
            var id = f[0].Trim();
            var channel = f[2].Trim();
            var title = f[3].Trim();
            Ui(() =>
            {
                if (!string.IsNullOrEmpty(id) && id != "NA") d.VideoId = id;
                if (!string.IsNullOrEmpty(title) && title != "NA") d.Title = title;
                d.Channel = channel == "NA" ? "" : channel;
                d.DurationS = d.IsClip ? d.ClipTo - d.ClipFrom : dur;
                d.Refresh();
                Db.UpdateDownload(d);
            });
        }
        else if (line.StartsWith("FTF "))
        {
            var path = line[4..].Trim();
            if (!string.IsNullOrEmpty(path)) d.File = path;
        }
    }
}
