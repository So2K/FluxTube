using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using FluxTube.Player;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// Live zero-overhead resource, network, disk-cache, and public GitHub community statistics (no dedicated server required).
/// </summary>
internal static class AppStats
{
    private static long _lastSampleTick;
    private static TimeSpan _prevCpuTime;
    private static long _prevWallTick;

    public static double CpuPercent { get; private set; }
    public static double RamMb { get; private set; }
    public static double GcHeapMb { get; private set; }
    public static int ThreadCount { get; private set; }
    public static TimeSpan Uptime { get; private set; }

    private static volatile bool _diskScanning;
    private static long _lastDiskTick;
    public static long CacheBytes { get; private set; }
    public static long DataBytes { get; private set; }
    public static long DataLogicalBytes { get; private set; }
    public static int DiskSkipped { get; private set; }
    public static bool DiskReady { get; private set; }

    private static volatile bool _ghLoading;
    private static long _lastGhTick;
    public static long TotalDownloads { get; private set; }
    public static int Stars { get; private set; }
    public static int Forks { get; private set; }
    public static int ReleaseCount { get; private set; }
    public static bool GhLoaded { get; private set; }
    public static string GhError { get; private set; } = "";
    private static volatile bool _clearing;
    public static bool IsClearing => _clearing;
    public static bool IsRefreshing => _diskScanning || _ghLoading;

    public static void ClearCache()
    {
        if (_clearing) return;
        _clearing = true;
        App.Post(App.Invalidate);
        _ = Task.Run(() =>
        {
            long freed = 0;
            try
            {
                string[] dirs =
                [
                    Path.Combine(Paths.Data, "media"),
                    Paths.YtCache,
                    Path.Combine(Paths.Data, "feeds"),
                ];
                foreach (var dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            long sz = RealDiskSize(f);
                            File.Delete(f);
                            freed += sz;
                        }
                        catch { /* active file in use by player — skip safely */ }
                    }
                }
                CacheBytes = DirSize(Path.Combine(Paths.Data, "media")) + DirSize(Paths.YtCache);
                var disk = MeasureDirectory(Paths.Data);
                DataBytes = disk.Allocated; DataLogicalBytes = disk.Logical; DiskSkipped = disk.Skipped;
                DiskReady = true;
                string freedStr = FmtSize(freed);
                App.Post(() =>
                {
                    Shell.Toast(L.T($"Кэш очищен (освобождено {freedStr})", $"Cache cleared ({freedStr} freed)"), Th.Good, 2800);
                    App.Invalidate();
                });
            }
            catch { }
            finally
            {
                _clearing = false;
                App.Post(App.Invalidate);
            }
        });
    }

    public static void SampleLive()
    {
        long now = Environment.TickCount64;
        if (now - _lastSampleTick < 1000) return;
        _lastSampleTick = now;
        try
        {
            using var p = Process.GetCurrentProcess();
            RamMb = p.WorkingSet64 / (1024.0 * 1024.0);
            GcHeapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            ThreadCount = p.Threads.Count;
            Uptime = DateTime.Now - p.StartTime;

            var cpuNow = p.TotalProcessorTime;
            if (_prevWallTick > 0)
            {
                double wallMs = Math.Max(1.0, now - _prevWallTick);
                double cpuMs = (cpuNow - _prevCpuTime).TotalMilliseconds;
                CpuPercent = Math.Clamp(cpuMs / (wallMs * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0, 100);
            }
            _prevCpuTime = cpuNow;
            _prevWallTick = now;
        }
        catch { }

        // Disk use changes while the app is running; keep counting off the UI thread.
        if (!_diskScanning && now - _lastDiskTick > 30_000)
            RefreshDiskAsync();
        if (!GhLoaded && !_ghLoading && now - _lastGhTick > 60_000)
            _ = RefreshGitHubAsync();
    }

    public static void RefreshAll()
    {
        RefreshDiskAsync();
        _ = RefreshGitHubAsync(force: true);
    }

    private static void RefreshDiskAsync()
    {
        if (_diskScanning) return;
        _diskScanning = true;
        _lastDiskTick = Environment.TickCount64;
        _ = Task.Run(() =>
        {
            try
            {
                CacheBytes = DirSize(Path.Combine(Paths.Data, "media")) + DirSize(Paths.YtCache);
                var disk = MeasureDirectory(Paths.Data);
                DataBytes = disk.Allocated; DataLogicalBytes = disk.Logical; DiskSkipped = disk.Skipped;
                DiskReady = true;
            }
            catch { }
            finally
            {
                _diskScanning = false;
                _lastDiskTick = Environment.TickCount64;
                App.Post(App.Invalidate);
            }
        });
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    private static long RealDiskSize(string filePath)
    {
        uint low = GetCompressedFileSizeW(filePath, out uint high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0)
            return new FileInfo(filePath).Length;
        return ((long)high << 32) | low;
    }

    private static long DirSize(string? path)
        => MeasureDirectory(path).Allocated;

    internal static (long Logical, long Allocated, int Skipped) MeasureDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return (0, 0, 0);
        long logical = 0, allocated = 0; int skipped = 0;
        var pending = new Stack<string>(); pending.Push(path);
        while (pending.TryPop(out var directory))
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                        else { logical += new FileInfo(entry).Length; allocated += RealDiskSize(entry); }
                    }
                    catch { skipped++; }
                }
            }
            catch { skipped++; }
        }
        return (logical, allocated, skipped);
    }

    private static string FmtSize(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        if (mb >= 1024.0)
            return string.Create(CultureInfo.InvariantCulture, $"{mb / 1024.0:0.00} ") + L.T("ГБ", "GB");
        return string.Create(CultureInfo.InvariantCulture, $"{mb:0.0} ") + L.T("МБ", "MB");
    }

    private static async Task RefreshGitHubAsync(bool force = false)
    {
        long now = Environment.TickCount64;
        if (_ghLoading || (!force && GhLoaded && now - _lastGhTick < 900_000)) return;
        _ghLoading = true;
        _lastGhTick = now;
        GhError = "";
        try
        {
            using var h = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                Proxy = DpiBypass.DynamicProxy,
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(8),
            };
            using var http = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FluxTube-Stats");

            var repoJson = await http.GetStringAsync("https://api.github.com/repos/So2K/FluxTube").ConfigureAwait(false);
            if (JsonNode.Parse(repoJson) is JsonObject repo)
            {
                Stars = repo["stargazers_count"]?.GetValue<int>() ?? Stars;
                Forks = repo["forks_count"]?.GetValue<int>() ?? Forks;
            }

            var relJson = await http.GetStringAsync("https://api.github.com/repos/So2K/FluxTube/releases?per_page=100").ConfigureAwait(false);
            if (JsonNode.Parse(relJson) is JsonArray rels)
            {
                long dl = 0;
                foreach (var r in rels)
                {
                    if (r?["assets"] is not JsonArray assets) continue;
                    foreach (var a in assets)
                        dl += a?["download_count"]?.GetValue<long>() ?? 0;
                }
                TotalDownloads = dl;
                ReleaseCount = rels.Count;
            }
            GhLoaded = true;
        }
        catch (Exception ex)
        {
            GhError = ex.Message;
        }
        finally
        {
            _ghLoading = false;
            App.Post(App.Invalidate);
        }
    }

    public static string ResourcesSummary()
    {
        SampleLive();
        string up = Uptime.TotalHours >= 1
            ? $"{(int)Uptime.TotalHours}:{Uptime.Minutes:D2}:{Uptime.Seconds:D2}"
            : $"{Uptime.Minutes:D2}:{Uptime.Seconds:D2}";
        return L.T(
            $"ЦП: {CpuPercent:0.0}% · ОЗУ: {RamMb:0} МБ (GC: {GcHeapMb:0} МБ) · Потоков: {ThreadCount} · Аптайм: {up}",
            $"CPU: {CpuPercent:0.0}% · RAM: {RamMb:0} MB (GC: {GcHeapMb:0} MB) · Threads: {ThreadCount} · Uptime: {up}");
    }

    public static string NetworkSummary()
    {
        double mbps = StreamProxy.LastMbps;
        string spd = mbps > 0.01 ? mbps.ToString("0.0", CultureInfo.InvariantCulture) : "—";
        string sess = FmtSize(StreamProxy.SessionBytes);
        string gpu = FmtSize(Images.GpuBytes);
        return L.T(
            $"Поток: {spd} Мбит/с · Трафик за сессию: {sess} · GPU превью: {gpu} ({Images.Count} шт.)",
            $"Stream: {spd} Mbps · Session traffic: {sess} · GPU thumbs: {gpu} ({Images.Count})");
    }

    public static string DiskSummary()
    {
        if (!DiskReady) return L.T("Подсчёт размера кэша…", "Calculating cache size…");
        string cacheStr = FmtSize(CacheBytes);
        string totalStr = FmtSize(DataBytes);
        string logicalStr = FmtSize(DataLogicalBytes);
        string partial = DiskSkipped > 0 ? L.T(" · неполный подсчёт", " · incomplete count") : "";
        return L.T($"Размер файлов (.fluxtube): {logicalStr}\nЗанято на диске: {totalStr}\nМедиа-кэш на диске: {cacheStr}",
                   $"File size (.fluxtube): {logicalStr}\nAllocated on disk: {totalStr}\nMedia cache on disk: {cacheStr}") + partial;
    }

    public static string CommunitySummary()
    {
        if (_ghLoading && !GhLoaded) return L.T("Загрузка статистики GitHub…", "Loading GitHub stats…");
        if (!GhLoaded) return string.IsNullOrEmpty(GhError)
            ? L.T("Нажмите «Обновить» для загрузки данных GitHub", "Click Refresh to load GitHub stats")
            : L.T($"GitHub недоступен ({GhError})", $"GitHub unavailable ({GhError})");
        return L.T(
            $"Скачиваний всего: {TotalDownloads:N0} · ★ {Stars:N0} · Форков: {Forks:N0} · Релизов: {ReleaseCount} (без телеметрии)",
            $"Total downloads: {TotalDownloads:N0} · ★ {Stars:N0} · Forks: {Forks:N0} · Releases: {ReleaseCount} (no telemetry)");
    }
}
