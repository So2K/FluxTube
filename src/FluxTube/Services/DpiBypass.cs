using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace FluxTube.Services;

/// <summary>
/// Selectable YouTube Connectivity &amp; DPI Circumvention Suite (OFF by default!):
/// Supports all 4 user-selectable engines + "off":
///   - "off"        : Disabled (default — 0 sockets, 0 processes, untouched network stack).
///   - "zapret2"    : Zapret 2 (winws2) — 🥇 Primary high-flexibility engine (+ built-in DoH/TLS slicer fallback).
///   - "zapret1"    : Zapret 1 (winws)  — 🥈 Backup high-flexibility engine (+ built-in DoH/TLS slicer fallback).
///   - "byedpi"     : ByeDPI            — 🥉 Zero-Admin User-Space Engine (works 100% out-of-the-box with built-in
///                    Encrypted DoH + RFC-8446 Multi-Record TLS SNI Slicer + optional ciadpi.exe).
///   - "goodbyedpi" : GoodbyeDPI        — Additional WinDivert engine (+ built-in DoH/TLS slicer fallback).
/// </summary>
public static class DpiBypass
{
    public static readonly string[] Modes = ["off", "zapret2", "zapret1", "byedpi", "goodbyedpi"];

    private static readonly object _lock = new();
    private static TcpListener? _proxyListener;
    private static CancellationTokenSource? _proxyCts;
    private static int _proxyPort;

    private static Process? _extProc;
    private static string _extRunningMode = "";
    private static volatile bool _installing;
    private static string _statusMsg = "";

    private static readonly ConcurrentDictionary<string, (IPAddress[] Ips, long ExpireTick)> _dnsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient _dohHttp = MakeDohClient();

    public static bool IsInstalling => _installing;
    public static int LocalProxyPort => _proxyPort;
    public static event Action? RouteChanged;

    private static readonly string[] YouTubeDomains =
    [
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "music.youtube.com",
        "youtu.be",
        "googlevideo.com",
        "ytimg.com",
        "i.ytimg.com",
        "i9.ytimg.com",
        "ggpht.com",
        "yt3.ggpht.com",
        "youtubei.googleapis.com",
        "yt3.googleusercontent.com",
        "jnn-pa.googleapis.com",
        "gstatic.com",
    ];

    public static string ModeLabel(string mode) => mode switch
    {
        "zapret2" => "Zapret 2 (winws2)",
        "zapret1" => "Zapret 1 (winws)",
        "byedpi" => L.T("ByeDPI (без админа)", "ByeDPI (no admin)"),
        "goodbyedpi" => "GoodbyeDPI",
        _ => L.T("Выкл", "Off"),
    };

    public static string StatusSummary
    {
        get
        {
            var mode = AppSettings.Current.DpiBypassMode;
            if (string.IsNullOrEmpty(mode) || mode == "off")
                return L.T("Выключен (по умолчанию)", "Disabled (default)");
            if (_installing)
                return _statusMsg.Length > 0 ? _statusMsg : L.T("Установка компонентов…", "Installing engine…");
            bool extAlive = IsExternalRunning();
            if (mode == "byedpi")
            {
                return extAlive
                    ? L.T($"Активен: ciadpi + DoH (порт {_proxyPort})", $"Active: ciadpi + DoH (port {_proxyPort})")
                    : (_proxyPort > 0
                        ? L.T($"Активен: встроенный ByeDPI TLS-Slicer + DoH (127.0.0.1:{_proxyPort}, без прав админа)",
                              $"Active: built-in ByeDPI TLS-Slicer + DoH (127.0.0.1:{_proxyPort}, zero admin)")
                        : L.T("Запуск локального туннеля…", "Starting local tunnel…"));
            }
            if (extAlive)
                return L.T($"Активен системный драйвер {ModeLabel(mode)}", $"Active system engine: {ModeLabel(mode)}");
            string bin = GetExternalExePath(mode);
            bool installed = File.Exists(bin);
            if (!string.IsNullOrEmpty(_statusMsg)) return _statusMsg;
            return installed
                ? L.T($"Встроенный TLS-Slicer + DoH активен · нажмите «Запустить {ModeLabel(mode)}» для драйвера",
                      $"Built-in TLS-Slicer + DoH active · click 'Start {ModeLabel(mode)}' for driver")
                : L.T($"Встроенный TLS-Slicer + DoH активен · можно скачать {ModeLabel(mode)} одной кнопкой",
                      $"Built-in TLS-Slicer + DoH active · 1-click download available for {ModeLabel(mode)}");
        }
    }

    /// <summary>
    /// Returns the effective proxy URL for FluxTube's HTTP clients, StreamProxy, mpv, and yt-dlp.
    /// Explicit user Proxy always wins; otherwise returns our local zero-admin ByeDPI+DoH proxy when active.
    /// </summary>
    public static string? GetEffectiveProxyForApp()
    {
        if (!string.IsNullOrWhiteSpace(AppSettings.Current.Proxy))
            return AppSettings.Current.Proxy.Trim();
        var mode = AppSettings.Current.DpiBypassMode;
        if (string.IsNullOrEmpty(mode) || mode == "off")
            return null;
        // If an external WinDivert driver (winws2/winws/goodbyedpi) is actively filtering raw packets on NIC, let traffic go direct through it;
        // otherwise route through our in-process ByeDPI TLS-Record-Slicer + DoH tunnel so YouTube works immediately with zero admin!
        if (mode != "byedpi" && IsExternalRunning())
            return null;
        return _proxyPort > 0 ? $"http://127.0.0.1:{_proxyPort}" : null;
    }

    public static void InitFromSettings()
    {
        var mode = AppSettings.Current.DpiBypassMode;
        if (string.IsNullOrEmpty(mode) || mode == "off") return;
        ApplyMode(mode, interactiveElevation: false);
    }

    public static void ApplyMode(string mode, bool interactiveElevation = false)
    {
        mode = (mode ?? "off").Trim().ToLowerInvariant();
        if (!Modes.Contains(mode)) mode = "off";
        AppSettings.Current.DpiBypassMode = mode;
        _statusMsg = "";

        if (mode == "off")
        {
            StopExternalEngine();
            StopLocalProxy();
            NotifyRouteChanged();
            return;
        }

        // Always start our lightweight zero-admin in-process ByeDPI TLS-Slicer + DoH proxy first (instant 0ms readiness!)
        EnsureLocalProxyStarted();

        if (_extRunningMode != mode)
            StopExternalEngine();

        if (interactiveElevation && mode is "zapret2" or "zapret1" or "goodbyedpi")
        {
            _ = LaunchOrInstallExternalAsync(mode);
        }
        else if (mode == "byedpi" && File.Exists(GetExternalExePath("byedpi")) && interactiveElevation)
        {
            _ = LaunchOrInstallExternalAsync("byedpi");
        }

        NotifyRouteChanged();
    }

    public static void Shutdown()
    {
        StopExternalEngine();
        StopLocalProxy();
    }

    private static void NotifyRouteChanged()
    {
        try { RouteChanged?.Invoke(); } catch { }
    }

    // ---------------- External Engine Provisioning & Launcher (winws2 / winws / ciadpi / goodbyedpi) ----------------

    public static string DpiRoot => Path.Combine(Paths.Data, "dpi");

    public static string GetExternalExePath(string mode) => mode switch
    {
        "zapret2" => Path.Combine(DpiRoot, "zapret", "winws2.exe"),
        "zapret1" => Path.Combine(DpiRoot, "zapret", "winws.exe"),
        "byedpi" => Path.Combine(DpiRoot, "byedpi", "ciadpi.exe"),
        "goodbyedpi" => Path.Combine(DpiRoot, "goodbyedpi", "goodbyedpi.exe"),
        _ => "",
    };

    public static bool IsExternalRunning()
    {
        lock (_lock)
        {
            try { return _extProc is { HasExited: false }; }
            catch { return false; }
        }
    }

    public static void StopExternalEngine()
    {
        Process? p;
        lock (_lock)
        {
            p = _extProc;
            _extProc = null;
            _extRunningMode = "";
        }
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }

    public static async Task<bool> LaunchOrInstallExternalAsync(string mode)
    {
        if (_installing || mode == "off") return false;
        string exe = GetExternalExePath(mode);
        if (!File.Exists(exe))
        {
            _installing = true;
            _statusMsg = L.T($"Скачиваем {ModeLabel(mode)} с GitHub…", $"Downloading {ModeLabel(mode)} from GitHub…");
            NotifyRouteChanged();
            try
            {
                bool ok = await ProvisionExternalAsync(mode).ConfigureAwait(false);
                if (!ok || !File.Exists(exe))
                {
                    _statusMsg = L.T($"Не удалось скачать {ModeLabel(mode)} — работает встроенный ByeDPI + DoH",
                                     $"Could not download {ModeLabel(mode)} — built-in ByeDPI + DoH remains active");
                    return false;
                }
            }
            finally
            {
                _installing = false;
                NotifyRouteChanged();
            }
        }

        try
        {
            StopExternalEngine();
            var workDir = Path.GetDirectoryName(exe)!;
            var hostList = Path.Combine(workDir, "list-youtube.txt");
            await File.WriteAllLinesAsync(hostList, YouTubeDomains).ConfigureAwait(false);

            string args = mode switch
            {
                "zapret2" => $"--wf-tcp=80,443 --wf-udp=443 --filter-udp=443 --hostlist=\"{hostList}\" --lua-desync=fake:repeats=6 --new --filter-tcp=443 --hostlist=\"{hostList}\" --lua-desync=multisplit:pos=1,midsld",
                "zapret1" => $"--wf-tcp=80,443 --wf-udp=443 --filter-udp=443 --hostlist=\"{hostList}\" --dpi-desync=fake --dpi-desync-repeats=6 --new --filter-tcp=443 --hostlist=\"{hostList}\" --dpi-desync= fake,multidisorder --dpi-desync-split-pos=1,midsld --dpi-desync-fooling=badseq,md5sig".Replace("= fake", "=fake"),
                "goodbyedpi" => $"-9 --blacklist \"{hostList}\"",
                "byedpi" => "--ip 127.0.0.1 --port 10809 --disorder 1 --tlsrec 1+s",
                _ => "",
            };

            bool needsAdmin = mode is "zapret2" or "zapret1" or "goodbyedpi";
            var psi = new ProcessStartInfo(exe, args)
            {
                WorkingDirectory = workDir,
                UseShellExecute = needsAdmin,
                Verb = needsAdmin ? "runas" : "",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = !needsAdmin,
            };

            var proc = Process.Start(psi);
            if (proc != null)
            {
                lock (_lock)
                {
                    _extProc = proc;
                    _extRunningMode = mode;
                }
                _statusMsg = L.T($"{ModeLabel(mode)} запущен", $"{ModeLabel(mode)} started");
                NotifyRouteChanged();
                return true;
            }
        }
        catch (Exception ex)
        {
            Paths.Log($"dpi launch {mode}: {ex.Message}");
            _statusMsg = L.T("Отменено UAC — активен встроенный ByeDPI + DoH (без админа)", "UAC cancelled — built-in zero-admin ByeDPI + DoH active");
            NotifyRouteChanged();
        }
        return false;
    }

    private static async Task<bool> ProvisionExternalAsync(string mode)
    {
        try
        {
            string apiRepo = mode switch
            {
                "zapret2" or "zapret1" => "bol-van/zapret-win-bundle",
                "byedpi" => "hufrea/byedpi",
                "goodbyedpi" => "ValdikSS/GoodbyeDPI",
                _ => "",
            };
            if (string.IsNullOrEmpty(apiRepo)) return false;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FluxTube/9.4");

            string? zipUrl = null;
            if (apiRepo == "bol-van/zapret-win-bundle")
            {
                zipUrl = "https://github.com/bol-van/zapret-win-bundle/archive/refs/heads/master.zip";
            }
            else
            {
                var relJson = await http.GetStringAsync($"https://api.github.com/repos/{apiRepo}/releases/latest").ConfigureAwait(false);
                var rel = JsonNode.Parse(relJson);
                if (rel?["assets"] is JsonArray assets)
                {
                    foreach (var a in assets)
                    {
                        var name = a.S("name") ?? "";
                        var dl = a.S("browser_download_url");
                        if (dl == null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                        if (mode == "byedpi" && !name.Contains("x86_64", StringComparison.OrdinalIgnoreCase) && !name.Contains("x64", StringComparison.OrdinalIgnoreCase)) continue;
                        zipUrl = dl;
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(zipUrl)) return false;

            string subDir = mode is "zapret2" or "zapret1" ? "zapret" : mode;
            string destDir = Path.Combine(DpiRoot, subDir);
            Directory.CreateDirectory(destDir);
            string tmpZip = Path.Combine(DpiRoot, $"{subDir}.tmp.zip");

            var bytes = await http.GetByteArrayAsync(zipUrl).ConfigureAwait(false);
            await File.WriteAllBytesAsync(tmpZip, bytes).ConfigureAwait(false);

            using (var archive = ZipFile.OpenRead(tmpZip))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string full = entry.FullName.Replace('\\', '/');
                    // Skip x86 32-bit subfolders when x86_64/win64 exists
                    if (full.Contains("/x86/", StringComparison.OrdinalIgnoreCase) && !full.Contains("x86_64", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (full.Contains("arm64", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                    if (ext is ".exe" or ".dll" or ".sys" or ".lua")
                    {
                        var outPath = Path.Combine(destDir, entry.Name);
                        entry.ExtractToFile(outPath, overwrite: true);
                    }
                }
            }
            try { File.Delete(tmpZip); } catch { }
            return File.Exists(GetExternalExePath(mode));
        }
        catch (Exception ex)
        {
            Paths.Log($"dpi provision {mode}: {ex.Message}");
            return false;
        }
    }

    // ---------------- Built-In Zero-Admin ByeDPI Proxy (Encrypted DoH + Multi-Record TLS SNI Slicer) ----------------

    private static void EnsureLocalProxyStarted()
    {
        lock (_lock)
        {
            if (_proxyListener != null && _proxyPort > 0) return;
            StopLocalProxyLocked();
            var cts = new CancellationTokenSource();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(128);
            _proxyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _proxyListener = listener;
            _proxyCts = cts;
            _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            Paths.Log($"dpi local slicer proxy listening on 127.0.0.1:{_proxyPort}");
        }
    }

    private static void StopLocalProxy()
    {
        lock (_lock) StopLocalProxyLocked();
    }

    private static void StopLocalProxyLocked()
    {
        try { _proxyCts?.Cancel(); } catch { }
        try { _proxyListener?.Stop(); } catch { }
        _proxyCts = null;
        _proxyListener = null;
        _proxyPort = 0;
    }

    private static async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }

    private static async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var buf = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                var cStream = client.GetStream();
                int n = await cStream.ReadAsync(buf.AsMemory(0, 4096), ct).ConfigureAwait(false);
                if (n <= 0) return;

                // 1. SOCKS5 handshake (0x05)
                if (buf[0] == 0x05)
                {
                    await HandleSocks5Async(cStream, buf, n, ct).ConfigureAwait(false);
                    return;
                }

                // 2. HTTP CONNECT tunnel ("CONNECT host:port HTTP/1.1\r\n...\r\n\r\n")
                int headerEnd = FindHeaderEnd(buf.AsSpan(0, n));
                while (headerEnd < 0 && n < 8000)
                {
                    int more = await cStream.ReadAsync(buf.AsMemory(n, 8000 - n), ct).ConfigureAwait(false);
                    if (more <= 0) return;
                    n += more;
                    headerEnd = FindHeaderEnd(buf.AsSpan(0, n));
                }
                if (headerEnd < 0) return;

                var reqLineEnd = Array.IndexOf(buf, (byte)'\n', 0, headerEnd);
                if (reqLineEnd <= 0) return;
                var reqLine = Encoding.ASCII.GetString(buf, 0, reqLineEnd).Trim();
                var parts = reqLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) return;

                if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryParseHostPort(parts[1], 443, out string host, out int port)) return;
                    using var upstream = await ConnectViaDohHappyEyeballsAsync(host, port, ct).ConfigureAwait(false);
                    if (upstream == null)
                    {
                        await cStream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                        return;
                    }
                    await cStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                    await cStream.FlushAsync(ct).ConfigureAwait(false);

                    var uStream = upstream.GetStream();
                    int extra = n - headerEnd;
                    await RelayWithTlsSlicingAsync(cStream, uStream, extra > 0 ? buf.AsMemory(headerEnd, extra) : Memory<byte>.Empty, ct).ConfigureAwait(false);
                }
                else if (Uri.TryCreate(parts[1], UriKind.Absolute, out var absUri))
                {
                    // Plain HTTP proxy request
                    using var upstream = await ConnectViaDohHappyEyeballsAsync(absUri.Host, absUri.Port > 0 ? absUri.Port : 80, ct).ConfigureAwait(false);
                    if (upstream == null) return;
                    var uStream = upstream.GetStream();
                    var rewritten = $"{parts[0]} {absUri.PathAndQuery} {(parts.Length > 2 ? parts[2] : "HTTP/1.1")}\r\n";
                    var restHeaders = Encoding.ASCII.GetBytes(rewritten);
                    await uStream.WriteAsync(restHeaders, ct).ConfigureAwait(false);
                    await uStream.WriteAsync(buf.AsMemory(reqLineEnd + 1, n - (reqLineEnd + 1)), ct).ConfigureAwait(false);
                    await PumpBidirectionalAsync(cStream, uStream, ct).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private static async Task HandleSocks5Async(NetworkStream cStream, byte[] buf, int initialLen, CancellationToken ct)
    {
        _ = initialLen;
        await cStream.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
        int n = await cStream.ReadAsync(buf.AsMemory(0, 512), ct).ConfigureAwait(false);
        if (n < 7 || buf[0] != 0x05 || buf[1] != 0x01) return;

        string host;
        int pos = 4;
        byte atyp = buf[3];
        if (atyp == 0x01) // IPv4
        {
            if (n < 10) return;
            host = new IPAddress(buf.AsSpan(4, 4)).ToString();
            pos = 8;
        }
        else if (atyp == 0x03) // Domain
        {
            int dlen = buf[4];
            if (n < 5 + dlen + 2) return;
            host = Encoding.ASCII.GetString(buf, 5, dlen);
            pos = 5 + dlen;
        }
        else if (atyp == 0x04) // IPv6
        {
            if (n < 22) return;
            host = new IPAddress(buf.AsSpan(4, 16)).ToString();
            pos = 20;
        }
        else return;

        int port = (buf[pos] << 8) | buf[pos + 1];
        using var upstream = await ConnectViaDohHappyEyeballsAsync(host, port, ct).ConfigureAwait(false);
        if (upstream == null)
        {
            await cStream.WriteAsync(new byte[] { 0x05, 0x04, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
            return;
        }
        await cStream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        await RelayWithTlsSlicingAsync(cStream, upstream.GetStream(), Memory<byte>.Empty, ct).ConfigureAwait(false);
    }

    private static async Task RelayWithTlsSlicingAsync(NetworkStream clientStream, NetworkStream upstreamStream, Memory<byte> preRead, CancellationToken ct)
    {
        var firstBuf = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            int len;
            if (preRead.Length > 0)
            {
                preRead.CopyTo(firstBuf);
                len = preRead.Length;
            }
            else
            {
                len = await clientStream.ReadAsync(firstBuf.AsMemory(0, 16384), ct).ConfigureAwait(false);
            }
            if (len <= 0) return;

            // Inspect for TLS Handshake ClientHello: 0x16 (Handshake), 0x03 0x01..0x04, [u16 recordLen], 0x01 (ClientHello)
            if (len >= 12 && firstBuf[0] == 0x16 && firstBuf[1] == 0x03 && firstBuf[5] == 0x01)
            {
                int recLen = (firstBuf[3] << 8) | firstBuf[4];
                while (len < 5 + recLen && 5 + recLen <= firstBuf.Length)
                {
                    int more = await clientStream.ReadAsync(firstBuf.AsMemory(len, (5 + recLen) - len), ct).ConfigureAwait(false);
                    if (more <= 0) break;
                    len += more;
                }

                if (len >= 5 + recLen && recLen > 8)
                {
                    // Find exact SNI hostname midpoint inside ClientHello payload (bytes [5 .. 5+recLen])
                    var body = firstBuf.AsSpan(5, recLen);
                    int split1 = 2; // Split right inside handshake header
                    int split2 = FindSniMidpointOffset(body);
                    if (split2 <= split1 + 1 || split2 >= recLen - 2)
                        split2 = Math.Min(recLen - 2, Math.Max(split1 + 2, recLen / 2));

                    byte vMaj = firstBuf[1], vMin = firstBuf[2];

                    // Emit 3 separate RFC-8446 §5.1 TLS Handshake records over TCP_NODELAY segments!
                    await WriteTlsRecordSliceAsync(upstreamStream, vMaj, vMin, firstBuf, 5, split1, ct).ConfigureAwait(false);
                    await Task.Delay(1, ct).ConfigureAwait(false);
                    await WriteTlsRecordSliceAsync(upstreamStream, vMaj, vMin, firstBuf, 5 + split1, split2 - split1, ct).ConfigureAwait(false);
                    await Task.Delay(1, ct).ConfigureAwait(false);
                    await WriteTlsRecordSliceAsync(upstreamStream, vMaj, vMin, firstBuf, 5 + split2, recLen - split2, ct).ConfigureAwait(false);

                    // Any trailing bytes after the first TLS record
                    if (len > 5 + recLen)
                        await upstreamStream.WriteAsync(firstBuf.AsMemory(5 + recLen, len - (5 + recLen)), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    // Fallback TCP split at byte 2
                    await upstreamStream.WriteAsync(firstBuf.AsMemory(0, 2), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                    await upstreamStream.WriteAsync(firstBuf.AsMemory(2, len - 2), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            else
            {
                await upstreamStream.WriteAsync(firstBuf.AsMemory(0, len), ct).ConfigureAwait(false);
                await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(firstBuf);
        }

        await PumpBidirectionalAsync(clientStream, upstreamStream, ct).ConfigureAwait(false);
    }

    private static async Task WriteTlsRecordSliceAsync(NetworkStream s, byte vMaj, byte vMin, byte[] src, int offset, int sliceLen, CancellationToken ct)
    {
        if (sliceLen <= 0) return;
        var pkt = ArrayPool<byte>.Shared.Rent(5 + sliceLen);
        try
        {
            pkt[0] = 0x16;
            pkt[1] = vMaj;
            pkt[2] = vMin;
            pkt[3] = (byte)(sliceLen >> 8);
            pkt[4] = (byte)(sliceLen & 0xFF);
            Buffer.BlockCopy(src, offset, pkt, 5, sliceLen);
            await s.WriteAsync(pkt.AsMemory(0, 5 + sliceLen), ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pkt);
        }
    }

    /// <summary>Locates the exact midpoint of the SNI (ext 0x0000) server_name inside a TLS ClientHello body.</summary>
    private static int FindSniMidpointOffset(ReadOnlySpan<byte> body)
    {
        try
        {
            // [0]=0x01 ClientHello, [1..4]=u24 len, [4..6]=version, [6..38]=random (32B)
            int p = 38;
            if (p >= body.Length) return -1;
            int sidLen = body[p]; p += 1 + sidLen;
            if (p + 2 > body.Length) return -1;
            int csLen = (body[p] << 8) | body[p + 1]; p += 2 + csLen;
            if (p + 1 > body.Length) return -1;
            int compLen = body[p]; p += 1 + compLen;
            if (p + 2 > body.Length) return -1;
            int extTotal = (body[p] << 8) | body[p + 1]; p += 2;
            int extEnd = Math.Min(body.Length, p + extTotal);
            while (p + 4 <= extEnd)
            {
                int extType = (body[p] << 8) | body[p + 1];
                int extLen = (body[p + 2] << 8) | body[p + 3];
                p += 4;
                if (extType == 0x0000 && p + 5 <= extEnd) // server_name extension
                {
                    // [0..2]=listLen, [2]=nameType(0), [3..5]=nameLen, [5..5+nameLen]=ASCII hostname
                    int nameLen = (body[p + 3] << 8) | body[p + 4];
                    int nameStart = p + 5;
                    if (nameLen >= 4 && nameStart + nameLen <= extEnd)
                        return nameStart + (nameLen / 2);
                }
                p += extLen;
            }
        }
        catch { }
        return -1;
    }

    private static async Task PumpBidirectionalAsync(Stream a, Stream b, CancellationToken ct)
    {
        var t1 = a.CopyToAsync(b, 32768, ct);
        var t2 = b.CopyToAsync(a, 32768, ct);
        await Task.WhenAny(t1, t2).ConfigureAwait(false);
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
                return i + 4;
        }
        return -1;
    }

    private static bool TryParseHostPort(string raw, int defaultPort, out string host, out int port)
    {
        host = ""; port = defaultPort;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (raw.StartsWith('['))
        {
            int close = raw.IndexOf(']');
            if (close <= 1) return false;
            host = raw[1..close];
            if (close + 2 < raw.Length && raw[close + 1] == ':')
                int.TryParse(raw[(close + 2)..], out port);
            return true;
        }
        int colon = raw.LastIndexOf(':');
        if (colon > 0 && int.TryParse(raw[(colon + 1)..], out int p))
        {
            host = raw[..colon];
            port = p;
            return true;
        }
        host = raw;
        return true;
    }

    // ---------------- Encrypted DNS-over-HTTPS (1.1.1.1 / 8.8.8.8) + Happy Eyeballs ----------------

    private static HttpClient MakeDohClient()
    {
        var h = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(4) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/dns-json");
        return c;
    }

    private static async Task<TcpClient?> ConnectViaDohHappyEyeballsAsync(string host, int port, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literalIp))
        {
            var direct = new TcpClient(literalIp.AddressFamily) { NoDelay = true };
            try
            {
                await direct.ConnectAsync(literalIp, port, ct).ConfigureAwait(false);
                return direct;
            }
            catch { direct.Dispose(); return null; }
        }

        var ips = await ResolveDohAsync(host, ct).ConfigureAwait(false);
        if (ips.Length == 0)
        {
            try { ips = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false); }
            catch { return null; }
        }

        // Prefer IPv4 + IPv6 interleaved for fast fallback if ISP blackholes one family
        foreach (var ip in ips.Take(4))
        {
            var tcp = new TcpClient(ip.AddressFamily) { NoDelay = true };
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(2600);
                await tcp.ConnectAsync(ip, port, timeoutCts.Token).ConfigureAwait(false);
                return tcp;
            }
            catch
            {
                tcp.Dispose();
            }
        }
        return null;
    }

    private static async Task<IPAddress[]> ResolveDohAsync(string host, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (_dnsCache.TryGetValue(host, out var cached) && now < cached.ExpireTick)
            return cached.Ips;

        var result = new List<IPAddress>(6);
        string[] endpoints =
        [
            $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A",
            $"https://8.8.8.8/resolve?name={Uri.EscapeDataString(host)}&type=A",
        ];

        foreach (var ep in endpoints)
        {
            try
            {
                using var resp = await _dohHttp.GetAsync(ep, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var root = JsonNode.Parse(json);
                if (root?["Answer"] is JsonArray ans)
                {
                    foreach (var rec in ans)
                    {
                        var data = rec.S("data");
                        if (data != null && IPAddress.TryParse(data, out var ip))
                            result.Add(ip);
                    }
                }
                if (result.Count > 0) break;
            }
            catch { }
        }

        if (result.Count > 0)
        {
            var arr = result.Distinct().ToArray();
            if (_dnsCache.Count > 512) _dnsCache.Clear();
            _dnsCache[host] = (arr, now + 15 * 60_000L);
            return arr;
        }
        return [];
    }
}
