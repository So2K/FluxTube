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
                if (!string.IsNullOrEmpty(d.VideoId)) _doneById[d.VideoId] = d;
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
                        if (!string.IsNullOrEmpty(d.VideoId)) _doneById[d.VideoId] = d;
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

    public DownloadItem Enqueue(string url, string? title = null, string? channel = null, string? videoId = null, string? quality = null)
    {
        var d = new DownloadItem
        {
            Url = url, Title = title ?? url, Channel = channel ?? "", VideoId = videoId,
            Quality = quality ?? AppSettings.Current.DownloadQuality, Status = "queued",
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
            _ = Task.Run(() => { Thread.Sleep(350); CleanupStaleFiles(dir, videoId, quality, includeTarget: true); });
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
        if (!string.IsNullOrEmpty(d.VideoId)) _doneById.TryRemove(d.VideoId, out _);
        Items.Remove(d);
    }

    public bool IsDownloaded(string videoId, out DownloadItem? item)
    {
        if (_doneById.TryGetValue(videoId, out var d) && d.IsDone && d.File != null && File.Exists(d.File))
        {
            item = d;
            return true;
        }
        item = null;
        return false;
    }

    private void Pump()
    {
        // by status, not by the running list: a download joins that list only once its task has started
        int active = Items.Count(i => i.Status == "downloading");
        foreach (var d in Items.Reverse().Where(i => i.Status == "queued").ToList())
        {
            if (active++ >= MaxParallel) break;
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
            "-o", "%(uploader|Unknown).80B/%(title).150B [%(id)s].%(ext)s",
            "-o", "thumbnail:.thumbs/%(id)s.%(ext)s",
            "--no-mtime", "-N", "4",
            "--progress-template", "download:FTP %(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s|%(progress.total_bytes,progress.total_bytes_estimate)s",
            "--progress-template", "postprocess:FTPP %(progress.status)s|%(progress.postprocessor)s",
            "--print", "before_dl:FTI %(id)s\t%(duration)s\t%(uploader)s\t%(title)s",
            "--print", "after_move:FTF %(filepath)s",
        };
        if (!safeFallback)
            args.AddRange(["--write-thumbnail", "--convert-thumbnails", "jpg", "--embed-metadata", "--embed-chapters"]);
        if (d.Quality == "audio")
        {
            if (!safeFallback)
                args.AddRange(["-x", "--audio-format", "m4a"]);
        }
        else
        {
            args.AddRange(["--merge-output-format", "mp4"]);
        }
        if (s.SponsorBlockOnDownload && !safeFallback)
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
        if (d.Status == "canceled") return (-1, "");
        using var p = Process.Start(psi)!;
        lock (_running)
        {
            if (d.Status == "canceled") { try { p.Kill(true); } catch { } return (-1, ""); }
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
        Directory.CreateDirectory(dir);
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
            var freeBytes = GetAvailableDiskSpace(dir, out var driveRoot);
            if (freeBytes >= 0 && freeBytes < 64L * 1024 * 1024)
            {
                var msg = L.T(
                    $"Недостаточно места на диске {driveRoot} (свободно {Fmt.Size(freeBytes)})",
                    $"Not enough disk space on {driveRoot} ({Fmt.Size(freeBytes)} free)");
                Paths.Log($"download {d.VideoId ?? d.Url}: {msg}");
                Ui(() =>
                {
                    if (d.Status == "canceled") return;
                    d.IsPostProcessing = false; d.PostProcessText = ""; d.Speed = "";
                    d.Status = "error"; d.Error = msg;
                    d.Refresh(); Db.UpdateDownload(d);
                });
                return;
            }

            CleanupStaleFiles(dir, d.VideoId, d.Quality, includeTarget: true);
            var (exitCode, errCopy) = await RunAttemptAsync(d, dir, safeFallback: false);
            var ok = exitCode == 0 && !string.IsNullOrEmpty(d.File) && File.Exists(d.File) && new FileInfo(d.File).Length > 0;

            if (!ok && d.Status != "canceled" && ShouldFallbackRetry(errCopy))
            {
                Paths.Log($"download {d.VideoId ?? d.Url}: postprocessing error ({LastErrorLine(errCopy)}), retrying in safe mode");
                CleanupStaleFiles(dir, d.VideoId, d.Quality, includeTarget: true);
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

            if (!ok && d.Status != "canceled")
            {
                CleanupStaleFiles(dir, d.VideoId, d.Quality, includeTarget: true);
                Paths.Log($"download failed {d.VideoId ?? d.Url}: exit={exitCode} {LastErrorLine(errCopy)}");
            }

            string postRoot = "";
            var postFree = ok ? -1 : GetAvailableDiskSpace(dir, out postRoot);

            Ui(() =>
            {
                if (d.Status == "canceled") return;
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
                        _doneById[d.VideoId] = d;
                    }
                }
                else
                {
                    d.Status = "error";
                    if (IsOutOfSpaceError(errCopy) || (postFree >= 0 && postFree < 32L * 1024 * 1024))
                        d.Error = L.T($"На диске {postRoot} закончилось место", $"Disk {postRoot} is out of space");
                    else
                        d.Error = errCopy.Length > 0
                            ? LastErrorLine(errCopy)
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
            Paths.Log($"download exception {d.VideoId ?? d.Url}: {e.Message}");
            Ui(() =>
            {
                if (d.Status == "canceled") return;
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
            Ui(Pump);
        }
    }

    private static string LastErrorLine(string err) =>
        err.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].Trim().Replace("ERROR: ", "");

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
                d.DurationS = dur;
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
