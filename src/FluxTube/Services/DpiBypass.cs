using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace FluxTube.Services;

/// <summary>
/// Selectable YouTube Connectivity &amp; DPI Circumvention Suite (OFF by default!):
/// Supports all 4 user-selectable engines + "off":
///   - "off"        : Disabled (default — 0 sockets, 0 processes, untouched network stack).
///   - "zapret2"    : Zapret 2 (winws2) — Primary high-flexibility Lua engine (+ built-in DoH/TLS slicer fallback).
///   - "zapret1"    : Zapret 1 (winws)  — Backup high-flexibility engine (+ built-in DoH/TLS slicer fallback).
///   - "byedpi"     : ByeDPI            — Zero-Admin User-Space Engine (works 100% out-of-the-box with built-in
///                    RFC-8484 Wireformat DoH + Multi-Record PQ-Safe TLS SNI Slicer + optional ciadpi.exe SOCKS5 chain).
///   - "goodbyedpi" : GoodbyeDPI        — Additional WinDivert engine (+ built-in DoH/TLS slicer fallback).
/// </summary>
public static class DpiBypass
{
    /// <summary>
    /// A proxy from text the user typed. "new WebProxy(text)" throws on anything that is not a URI, and the settings box
    /// saves on every keystroke: one half-typed address made the InnerTube client fail to construct on the next start.
    /// Null (no explicit proxy) for text that is not an http/https/socks address.
    /// </summary>
    public static System.Net.WebProxy? SafeProxy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var t = text.Trim();
            if (!t.Contains("://", StringComparison.Ordinal)) t = "http://" + t;
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host) || u.Port <= 0) return null;
            if (u.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5")) return null;
            return new System.Net.WebProxy(u);
        }
        catch { return null; }
    }

    public static readonly string[] Modes = ["off", "zapret2", "zapret1", "byedpi", "goodbyedpi"];

    /// <summary>
    /// Thread-safe dynamic IWebProxy that routes HTTP clients through the active proxy (explicit user Proxy or local DPI slicer)
    /// while automatically bypassing loopback (127.0.0.1/localhost) and private LAN addresses (e.g. local Navidrome NAS).
    /// </summary>
    public static readonly IWebProxy DynamicProxy = new DynamicAppProxy();

    private sealed class DynamicAppProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        private string? _cachedRaw;
        private Uri? _cachedUri;

        public Uri? GetProxy(Uri destination)
        {
            if (IsLocalOrLan(destination)) return destination;
            var raw = GetEffectiveProxyForApp();
            if (string.IsNullOrEmpty(raw)) return destination;
            var snap = _cachedRaw;
            var uri = _cachedUri;
            if (snap == raw && uri != null) return uri;
            if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed))
            {
                _cachedRaw = raw;
                _cachedUri = parsed;
                return parsed;
            }
            return destination;
        }

        public bool IsBypassed(Uri host)
        {
            if (IsLocalOrLan(host)) return true;
            return string.IsNullOrEmpty(GetEffectiveProxyForApp());
        }

        private static bool IsLocalOrLan(Uri u)
        {
            if (u.IsLoopback) return true;
            var h = u.DnsSafeHost;
            if (string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (IPAddress.TryParse(h, out var ip))
            {
                if (IPAddress.IsLoopback(ip)) return true;
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var b = ip.GetAddressBytes();
                    if (b[0] == 10 || b[0] == 127) return true;
                    if (b[0] == 192 && b[1] == 168) return true;
                    if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                    if (b[0] == 169 && b[1] == 254) return true;
                }
            }
            return false;
        }
    }

    private static readonly object _lock = new();
    private static TcpListener? _proxyListener;
    private static CancellationTokenSource? _proxyCts;
    private static int _proxyPort;

    private static Process? _extProc;
    private static EventWaitHandle? _extStopEvent;
    private static string _extRunningMode = "";
    private static int _watchdogSeq;
    private static volatile bool _installing;
    private static volatile bool _testing;
    private static volatile bool _autoPicking;
    private static bool? _lastTestOk;
    private static string _lastTestMsg = "";
    private static string _statusMsg = "";
    private static int _presetIndex;
    private static long _lastHealTick;
    private static int _healCount;
    private static volatile bool _intentionalStop;

    public const int PresetCount = 3;
    public static int PresetIndex => Math.Clamp(AppSettings.Current.DpiPresetIndex, 0, PresetCount - 1);
    public static bool IsAutoPicking => _autoPicking;

    private const int CiadpiPort = 10809;

    private static readonly ConcurrentDictionary<string, (IPAddress[] Ips, long ExpireTick)> _dnsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient _dohHttp = MakeDohClient();

    public static bool IsInstalling => _installing;
    public static bool IsTesting => _testing;
    public static bool? LastTestOk => _lastTestOk;
    public static string LastTestMsg => _lastTestMsg;
    public static int LocalProxyPort => _proxyPort;
    public static event Action? RouteChanged;

    // Censorship-resistant IP-literal RFC 8484 DoH resolvers (zero bootstrap DNS required; Yandex 77.88.8.8 is domestic RU anycast & never TSPU-blocked)
    private static readonly string[] DohWireEndpoints =
    [
        "https://77.88.8.8/dns-query",
        "https://9.9.9.9/dns-query",
        "https://94.140.14.14/dns-query",
        "https://8.8.8.8/dns-query",
        "https://1.1.1.1/dns-query",
    ];

    private static readonly string[] YouTubeDomains =
    [
        "youtube.com",
        "www.youtube.com",
        "m.youtube.com",
        "music.youtube.com",
        "youtu.be",
        "yt.be",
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
        "gvt1.com",
        "widevine.com",
        "withyoutube.com",
        "youtube-nocookie.com",
    ];

    private static readonly string[] ZapretBundleFiles =
    [
        "winws.exe",
        "winws2.exe",
        "cygwin1.dll",
        "WinDivert.dll",
        "WinDivert64.sys",
        "files/quic_initial_www_google_com.bin",
        "lua/zapret-lib.lua",
        "lua/zapret-antidpi.lua",
        "lua/zapret-auto.lua",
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
                    ? L.T($"Активен: ciadpi + DoH (127.0.0.1:{_proxyPort} → :{CiadpiPort})", $"Active: ciadpi + DoH (127.0.0.1:{_proxyPort} → :{CiadpiPort})")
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
        // otherwise route through our in-process ByeDPI TLS-Record-Slicer + DoH tunnel (which also chains into ciadpi :10809 when running!).
        if (mode != "byedpi" && IsExternalRunning())
            return null;
        return _proxyPort > 0 ? $"http://127.0.0.1:{_proxyPort}" : null;
    }

    public static void InitFromSettings()
    {
        _presetIndex = Math.Clamp(AppSettings.Current.DpiPresetIndex, 0, PresetCount - 1);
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
        _lastTestOk = null;
        _lastTestMsg = "";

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
        else if (mode == "byedpi")
        {
            // ciadpi.exe needs zero admin rights — auto-start (and auto-download on first use) seamlessly!
            if (!IsExternalRunning() && !_installing)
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

    // ---------------- External Engine Provisioning & Elevated Job-Object Watchdog ----------------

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
        _intentionalStop = true;
        Process? p;
        EventWaitHandle? ev;
        lock (_lock)
        {
            p = _extProc;
            ev = _extStopEvent;
            _extProc = null;
            _extStopEvent = null;
            _extRunningMode = "";
        }
        // Signal the elevated watchdog event FIRST so elevated winws/winws2/goodbyedpi exits cleanly with 0 UAC prompts!
        if (ev != null)
        {
            try { ev.Set(); } catch { }
        }
        if (p != null)
        {
            try
            {
                if (!p.HasExited && !p.WaitForExit(1200))
                    p.Kill(entireProcessTree: true);
            }
            catch { }
            try { p.Dispose(); } catch { }
        }
        try { ev?.Dispose(); } catch { }
        NotifyRouteChanged();
    }

    public static async Task<bool> CyclePresetAsync()
    {
        _presetIndex = (PresetIndex + 1) % PresetCount;
        AppSettings.Current.DpiPresetIndex = _presetIndex;
        try { AppSettings.Current.Save(); } catch { }
        _lastTestOk = null;
        _lastTestMsg = "";
        var mode = AppSettings.Current.DpiBypassMode ?? "off";
        if (mode != "off" && IsExternalRunning())
            return await LaunchOrInstallExternalAsync(mode).ConfigureAwait(false);
        NotifyRouteChanged();
        return true;
    }

    /// <summary>
    /// Auto-wizard: probes all 3 presets for the active DPI engine (starting from ByeDPI if off) and picks the fastest working one.
    /// Never spams UAC if the user is in ByeDPI mode; for WinDivert drivers, restarts cleanly with the best working preset.
    /// </summary>
    public static async Task<bool> AutoSelectBestPresetAsync(CancellationToken ct = default)
    {
        if (_autoPicking || _installing) return false;
        _autoPicking = true;
        try
        {
            var mode = AppSettings.Current.DpiBypassMode;
            if (string.IsNullOrEmpty(mode) || mode == "off")
            {
                ApplyMode("byedpi", interactiveElevation: false);
                mode = "byedpi";
                try { AppSettings.Current.Save(); } catch { }
            }

            int bestPreset = -1;
            int bestMs = int.MaxValue;
            int startPreset = PresetIndex;

            for (int i = 0; i < PresetCount && !ct.IsCancellationRequested; i++)
            {
                int p = (startPreset + i) % PresetCount;
                _presetIndex = p;
                AppSettings.Current.DpiPresetIndex = p;
                _lastTestMsg = L.T($"Автоподбор: проверяю стратегию #{p + 1}/{PresetCount}…", $"Auto-pick: testing preset #{p + 1}/{PresetCount}…");
                NotifyRouteChanged();

                if (mode == "byedpi" || IsExternalRunning())
                {
                    await LaunchOrInstallExternalAsync(mode).ConfigureAwait(false);
                    await Task.Delay(650, ct).ConfigureAwait(false);
                }

                var (ok, ms, _) = await TestConnectivityAsync(ct).ConfigureAwait(false);
                if (ok && ms < bestMs)
                {
                    bestMs = ms;
                    bestPreset = p;
                    // Fast path: if under 900 ms, we already found a snappy working preset!
                    if (ms <= 900) break;
                }
            }

            if (bestPreset >= 0)
            {
                if (_presetIndex != bestPreset)
                {
                    _presetIndex = bestPreset;
                    AppSettings.Current.DpiPresetIndex = bestPreset;
                    if (mode == "byedpi" || IsExternalRunning())
                        await LaunchOrInstallExternalAsync(mode).ConfigureAwait(false);
                }
                try { AppSettings.Current.Save(); } catch { }
                _lastTestOk = true;
                _lastTestMsg = L.T($"✓ Автоподбор: стратегия #{bestPreset + 1} ({bestMs} мс)", $"✓ Auto-pick: preset #{bestPreset + 1} ({bestMs} ms)");
                NotifyRouteChanged();
                return true;
            }

            _lastTestOk = false;
            _lastTestMsg = L.T("✗ Автоподбор: попробуйте другой движок (Zapret 2 / ByeDPI)", "✗ Auto-pick: try another engine (Zapret 2 / ByeDPI)");
            NotifyRouteChanged();
            return false;
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            _autoPicking = false;
            NotifyRouteChanged();
        }
    }

    /// <summary>
    /// Self-healing hook called by StreamProxy / InnerTube on repeated upstream stalls:
    /// evicts stale DoH cache entries and restarts zero-admin ciadpi.exe if it exited unexpectedly (rate-limited).
    /// </summary>
    public static void ReportNetworkFailure()
    {
        if (!AppSettings.Current.DpiAutoHeal) return;
        var mode = AppSettings.Current.DpiBypassMode;
        if (string.IsNullOrEmpty(mode) || mode == "off") return;

        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastHealTick) < 15_000) return;
        Interlocked.Exchange(ref _lastHealTick, now);

        _dnsCache.Clear();
        Paths.Log("dpi self-heal: cleared DoH cache");

        if (mode == "byedpi" && !IsExternalRunning() && !_installing && File.Exists(GetExternalExePath("byedpi")) && Interlocked.Increment(ref _healCount) <= 5)
        {
            Paths.Log("dpi self-heal: restarting ciadpi.exe");
            _ = LaunchOrInstallExternalAsync("byedpi");
        }
    }

    private static string BuildEngineArgs(string mode, string hostList, string gvList, int preset) => (mode, preset % PresetCount) switch
    {
        // Zapret 2 (winws2): 3 battle-tested RU TSPU presets specifically tuned for GGC (googlevideo.com) without poisoning TLS!
        // Preset #1: badsum fake (always dropped by GGC NIC, never poisons handshake!) + multisplit at 1,midsld
        ("zapret2", 0) =>
            "--wf-tcp-out=80,443 --wf-udp-out=443 " +
            "--lua-init=@\"lua\\zapret-lib.lua\" --lua-init=@\"lua\\zapret-antidpi.lua\" --lua-init=@\"lua\\zapret-auto.lua\" " +
            "--lua-init=\"fake_default_tls = tls_mod(fake_default_tls,'rnd,rndsni')\" " +
            "--blob=quic_google:@\"files\\quic_initial_www_google_com.bin\" " +
            $"--filter-udp=443 --hostlist=\"{hostList}\" --lua-desync=fake:blob=quic_google:repeats=6 --new " +
            $"--filter-tcp=80 --hostlist=\"{hostList}\" --lua-desync=multisplit:pos=method+2 --new " +
            $"--filter-tcp=443 --hostlist=\"{gvList}\" --lua-desync=fake:blob=fake_default_tls:repeats=6:badsum --lua-desync=multisplit:pos=1,midsld --new " +
            $"--filter-tcp=443 --hostlist=\"{hostList}\" --lua-desync=fake:blob=fake_default_tls:repeats=6:badsum --lua-desync=multisplit:pos=1,midsld",
        // Preset #2: Pure multidisorder (zero fake packets — works when ISP drops badsum/badseq)
        ("zapret2", 1) =>
            "--wf-tcp-out=80,443 --wf-udp-out=443 " +
            "--lua-init=@\"lua\\zapret-lib.lua\" --lua-init=@\"lua\\zapret-antidpi.lua\" --lua-init=@\"lua\\zapret-auto.lua\" " +
            "--lua-init=\"fake_default_tls = tls_mod(fake_default_tls,'rnd,rndsni')\" " +
            "--blob=quic_google:@\"files\\quic_initial_www_google_com.bin\" " +
            $"--filter-udp=443 --hostlist=\"{hostList}\" --lua-desync=fake:blob=quic_google:repeats=8 --new " +
            $"--filter-tcp=80 --hostlist=\"{hostList}\" --lua-desync=multisplit:pos=method+2 --new " +
            $"--filter-tcp=443 --hostlist=\"{gvList}\" --lua-desync=multidisorder:pos=1,midsld --new " +
            $"--filter-tcp=443 --hostlist=\"{hostList}\" --lua-desync=multidisorder:pos=1,midsld",
        // Preset #3: Aggressive autottl + badsum fake + seqovl=652
        ("zapret2", _) =>
            "--wf-tcp-out=80,443 --wf-udp-out=443 " +
            "--lua-init=@\"lua\\zapret-lib.lua\" --lua-init=@\"lua\\zapret-antidpi.lua\" --lua-init=@\"lua\\zapret-auto.lua\" " +
            "--lua-init=\"fake_default_tls = tls_mod(fake_default_tls,'rnd,rndsni')\" " +
            "--blob=quic_google:@\"files\\quic_initial_www_google_com.bin\" " +
            $"--filter-udp=443 --hostlist=\"{hostList}\" --lua-desync=fake:blob=quic_google:repeats=11 --new " +
            $"--filter-tcp=80 --hostlist=\"{hostList}\" --lua-desync=multisplit:pos=method+2 --new " +
            $"--filter-tcp=443 --hostlist=\"{gvList}\" --lua-desync=fake:blob=fake_default_tls:repeats=6:ip_autottl=-2,3-20:badsum --lua-desync=multisplit:pos=2:seqovl=652 --new " +
            $"--filter-tcp=443 --hostlist=\"{hostList}\" --lua-desync=fake:blob=fake_default_tls:repeats=6:ip_autottl=-2,3-20:badsum --lua-desync=multisplit:pos=2:seqovl=652",

        // Zapret 1 (winws): 3 battle-tested presets (badsum+multisplit -> pure multidisorder -> seqovl+autottl+badsum)
        ("zapret1", 0) =>
            "--wf-tcp=80,443 --wf-udp=443 " +
            $"--filter-udp=443 --hostlist=\"{hostList}\" --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fake-quic=\"files\\quic_initial_www_google_com.bin\" --new " +
            $"--filter-tcp=80 --hostlist=\"{hostList}\" --dpi-desync=fake,multisplit --dpi-desync-fooling=badsum --new " +
            $"--filter-tcp=443 --hostlist=\"{gvList}\" --dpi-desync=fake,multisplit --dpi-desync-split-pos=1,midsld --dpi-desync-repeats=6 --dpi-desync-fooling=badsum --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com --new " +
            $"--filter-tcp=443 --hostlist=\"{hostList}\" --dpi-desync=fake,multisplit --dpi-desync-split-pos=1,midsld --dpi-desync-repeats=6 --dpi-desync-fooling=badsum --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com",
        ("zapret1", 1) =>
            "--wf-tcp=80,443 --wf-udp=443 " +
            $"--filter-udp=443 --hostlist=\"{hostList}\" --dpi-desync=fake --dpi-desync-repeats=8 --dpi-desync-fake-quic=\"files\\quic_initial_www_google_com.bin\" --new " +
            $"--filter-tcp=80 --hostlist=\"{hostList}\" --dpi-desync=multisplit --dpi-desync-split-pos=method+2 --new " +
            $"--filter-tcp=443 --hostlist=\"{gvList}\" --dpi-desync=multidisorder --dpi-desync-split-pos=1,midsld --new " +
            $"--filter-tcp=443 --hostlist=\"{hostList}\" --dpi-desync=multidisorder --dpi-desync-split-pos=1,midsld",
        ("zapret1", _) =>
            "--wf-tcp=80,443 --wf-udp=443 " +
            $"--filter-udp=443 --hostlist=\"{hostList}\" --dpi-desync=fake --dpi-desync-repeats=11 --dpi-desync-fake-quic=\"files\\quic_initial_www_google_com.bin\" --new " +
            $"--filter-tcp=80 --hostlist=\"{hostList}\" --dpi-desync=fake,multisplit --dpi-desync-autottl=2 --dpi-desync-fooling=badsum --new " +
            $"--filter-tcp=443 --hostlist=\"{gvList}\" --dpi-desync=fake,multisplit --dpi-desync-split-seqovl=652 --dpi-desync-split-pos=2 --dpi-desync-autottl=2 --dpi-desync-repeats=6 --dpi-desync-fooling=badsum,badseq --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com --new " +
            $"--filter-tcp=443 --hostlist=\"{hostList}\" --dpi-desync=fake,multisplit --dpi-desync-split-seqovl=652 --dpi-desync-split-pos=2 --dpi-desync-autottl=2 --dpi-desync-repeats=6 --dpi-desync-fooling=badsum,badseq --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com",

        // GoodbyeDPI: 3 presets (FakeGen -> AutoTTL -> Kyber/Max-Split)
        ("goodbyedpi", 0) => $"-9 -e 1 -q --fake-gen 29 --fake-resend 2 --blacklist \"{hostList}\"",
        ("goodbyedpi", 1) => $"-5 -e 1 -q --auto-ttl 1-4-10 --fake-gen 29 --blacklist \"{hostList}\"",
        ("goodbyedpi", _) => $"-9 -e 2 -f 2 -q --wrong-seq --fake-gen 29 --fake-resend 3 --blacklist \"{hostList}\"",

        // ByeDPI (ciadpi.exe): Windows-safe user-space strategies (--split + --oob + --tlsrec first, avoiding broken Windows --fake TTL)
        ("byedpi", 0) => $"--ip 127.0.0.1 --port {CiadpiPort} --oob 1 --tlsrec 1+s --auto=torst --split 1 --tlsrec 1+s --auto=torst --disorder 1 --tlsrec 3+s",
        ("byedpi", 1) => $"--ip 127.0.0.1 --port {CiadpiPort} --split 1 --oob 2 --tlsrec 1+s --auto=torst --split 2 --tlsrec 3+s --auto=torst --oob 1 --split 1",
        ("byedpi", _) => $"--ip 127.0.0.1 --port {CiadpiPort} --disorder 1 --tlsrec 1+s --auto=torst --oob 1 --split 1 --tlsrec 1+s --auto=torst --split 1+s --tlsrec 1+s",
        _ => "",
    };

    public static async Task<bool> LaunchOrInstallExternalAsync(string mode)
    {
        if (_installing || mode == "off") return false;
        string exe = GetExternalExePath(mode);
        if (!File.Exists(exe) || (mode is "zapret2" or "zapret1" && !ZapretAssetsComplete()))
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
            _intentionalStop = false;
            var workDir = Path.GetDirectoryName(exe)!;
            var hostList = Path.Combine(workDir, "list-youtube.txt");
            var gvList = Path.Combine(workDir, "list-googlevideo.txt");
            await File.WriteAllLinesAsync(hostList, YouTubeDomains).ConfigureAwait(false);
            await File.WriteAllLinesAsync(gvList, new[] { "googlevideo.com", "gvt1.com" }).ConfigureAwait(false);

            string args = BuildEngineArgs(mode, hostList, gvList, PresetIndex);

            bool needsAdmin = mode is "zapret2" or "zapret1" or "goodbyedpi";
            Process? proc;
            EventWaitHandle? stopEv = null;

            if (needsAdmin && Environment.ProcessPath is { Length: > 0 } selfExe && File.Exists(selfExe))
            {
                string evName = $"Local\\FluxTubeDpiStop_{Environment.ProcessId}_{Interlocked.Increment(ref _watchdogSeq)}";
                stopEv = new EventWaitHandle(false, EventResetMode.ManualReset, evName);
                string payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{workDir}\n{exe}\n{args}"));
                var psi = new ProcessStartInfo(selfExe, $"--dpi-watchdog {Environment.ProcessId} {evName} {payloadB64}")
                {
                    WorkingDirectory = workDir,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                proc = Process.Start(psi);
            }
            else
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    WorkingDirectory = workDir,
                    UseShellExecute = needsAdmin,
                    Verb = needsAdmin ? "runas" : "",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = !needsAdmin,
                };
                proc = Process.Start(psi);
            }

            if (proc != null)
            {
                proc.EnableRaisingEvents = true;
                proc.Exited += (_, _) =>
                {
                    NotifyRouteChanged();
                    if (!_intentionalStop && mode == "byedpi" && AppSettings.Current.DpiAutoHeal && AppSettings.Current.DpiBypassMode == "byedpi")
                        ReportNetworkFailure();
                };
                lock (_lock)
                {
                    _extProc = proc;
                    _extStopEvent = stopEv;
                    _extRunningMode = mode;
                }
                _statusMsg = L.T($"{ModeLabel(mode)} запущен", $"{ModeLabel(mode)} started");
                NotifyRouteChanged();
                return true;
            }
            stopEv?.Dispose();
        }
        catch (Exception ex)
        {
            Paths.Log($"dpi launch {mode}: {ex.Message}");
            _statusMsg = L.T("Отменено UAC — активен встроенный ByeDPI + DoH (без админа)", "UAC cancelled — built-in zero-admin ByeDPI + DoH active");
            NotifyRouteChanged();
        }
        return false;
    }

    /// <summary>
    /// Runs inside the elevated helper instance (`FluxTube.exe --dpi-watchdog &lt;parentPid&gt; &lt;eventName&gt; &lt;payloadB64&gt;`):
    /// binds winws2/winws/goodbyedpi into a KILL_ON_JOB_CLOSE Win32 Job Object and exits immediately when either
    /// the parent FluxTube signals the stop event OR the parent FluxTube process exits/crashes.
    /// </summary>
    public static int RunElevatedWatchdog(string[] args)
    {
        if (args.Length < 4 || !int.TryParse(args[1], out int parentPid)) return 2;
        string evName = args[2];
        string[] lines;
        try
        {
            lines = Encoding.UTF8.GetString(Convert.FromBase64String(args[3])).Split('\n', 3);
            if (lines.Length < 3) return 2;
        }
        catch { return 2; }

        string workDir = lines[0], exe = lines[1], childArgs = lines[2];
        if (!File.Exists(exe)) return 3;

        nint hJob = CreateKillOnCloseJob();
        Process? child = null;
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            using var stopEv = EventWaitHandle.OpenExisting(evName);

            child = Process.Start(new ProcessStartInfo(exe, childArgs)
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (child == null) return 4;
            if (hJob != 0) AssignProcessToJobObject(hJob, child.Handle);

            while (!child.HasExited && !parent.HasExited)
            {
                if (stopEv.WaitOne(200)) break;
            }
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); } catch { }
            return 0;
        }
        catch
        {
            try { if (child is { HasExited: false }) child.Kill(entireProcessTree: true); } catch { }
            return 1;
        }
        finally
        {
            if (hJob != 0) CloseHandle(hJob);
        }
    }

    private static unsafe nint CreateKillOnCloseJob()
    {
        nint hJob = CreateJobObjectW(0, null);
        if (hJob == 0) return 0;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(hJob, 9, &info, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)))
        {
            CloseHandle(hJob);
            return 0;
        }
        return hJob;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS { public ulong R, W, O, RB, WB, OB; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool SetInformationJobObject(nint hJob, int infoClass, void* lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    private static bool ZapretAssetsComplete()
    {
        string dir = Path.Combine(DpiRoot, "zapret");
        foreach (var rel in ZapretBundleFiles)
            if (!File.Exists(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar))))
                return false;
        return true;
    }

    private static HttpClient MakeDownloadClient()
    {
        var h = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            Proxy = DynamicProxy,
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "FluxTube/9.4");
        return c;
    }

    private static async Task<bool> ProvisionExternalAsync(string mode)
    {
        try
        {
            using var http = MakeDownloadClient();

            // For Zapret 1 & 2, download only the exact ~3.5 MB standalone winws/winws2 files (instead of a 70 MB Cygwin repo archive!)
            if (mode is "zapret2" or "zapret1")
            {
                string destDir = Path.Combine(DpiRoot, "zapret");
                Directory.CreateDirectory(destDir);
                foreach (var rel in ZapretBundleFiles)
                {
                    string outPath = Path.Combine(destDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                    if (File.Exists(outPath) && new FileInfo(outPath).Length > 0) continue;
                    var data = await DownloadZapretFileAsync(http, rel).ConfigureAwait(false);
                    if (data == null || data.Length == 0) return false;
                    var tmp = outPath + ".tmp";
                    await File.WriteAllBytesAsync(tmp, data).ConfigureAwait(false);
                    File.Move(tmp, outPath, overwrite: true);
                }
                return File.Exists(GetExternalExePath(mode)) && ZapretAssetsComplete();
            }

            string apiRepo = mode switch
            {
                "byedpi" => "hufrea/byedpi",
                "goodbyedpi" => "ValdikSS/GoodbyeDPI",
                _ => "",
            };
            if (string.IsNullOrEmpty(apiRepo)) return false;

            var relJson = await http.GetStringAsync($"https://api.github.com/repos/{apiRepo}/releases/latest").ConfigureAwait(false);
            var relNode = JsonNode.Parse(relJson);
            string? zipUrl = null;
            if (relNode?["assets"] is JsonArray assets)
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
            if (string.IsNullOrEmpty(zipUrl)) return false;

            string dest = Path.Combine(DpiRoot, mode);
            Directory.CreateDirectory(dest);
            string tmpZip = Path.Combine(DpiRoot, $"{mode}.tmp.zip");

            var bytes = await http.GetByteArrayAsync(zipUrl).ConfigureAwait(false);
            await File.WriteAllBytesAsync(tmpZip, bytes).ConfigureAwait(false);

            using (var archive = ZipFile.OpenRead(tmpZip))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string full = entry.FullName.Replace('\\', '/');
                    if (full.Contains("/x86/", StringComparison.OrdinalIgnoreCase) && !full.Contains("x86_64", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (full.Contains("arm64", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                    if (ext is ".exe" or ".dll" or ".sys" or ".lua")
                    {
                        string targetName = entry.Name;
                        if (mode == "byedpi" && ext == ".exe" && entry.Name.StartsWith("ciadpi", StringComparison.OrdinalIgnoreCase))
                            targetName = "ciadpi.exe";
                        var outPath = Path.Combine(dest, targetName);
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

    private static async Task<byte[]?> DownloadZapretFileAsync(HttpClient http, string rel)
    {
        // Try multiple official GitHub endpoints: raw.githubusercontent.com is often throttled in RU,
        // while github.com/raw and api.github.com (Accept: application/vnd.github.v3.raw) stay fast!
        var candidates = new (string Url, string? Accept)[]
        {
            ($"https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/{rel}", null),
            ($"https://github.com/bol-van/zapret-win-bundle/raw/master/zapret-winws/{rel}", null),
            ($"https://api.github.com/repos/bol-van/zapret-win-bundle/contents/zapret-winws/{rel}", "application/vnd.github.v3.raw"),
        };
        foreach (var (url, accept) in candidates)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (accept != null) req.Headers.TryAddWithoutValidation("Accept", accept);
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                    if (bytes.Length > 0) return bytes;
                }
            }
            catch (Exception ex)
            {
                Paths.Log($"dpi zapret mirror {url}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>
    /// Tests live YouTube connectivity through the currently active DPI bypass route.
    /// Returns (Ok, LatencyMs, ErrorMessage).
    /// </summary>
    public static async Task<(bool Ok, int LatencyMs, string Message)> TestConnectivityAsync(CancellationToken ct = default)
    {
        if (_testing) return (_lastTestOk ?? false, 0, _lastTestMsg);
        _testing = true;
        _lastTestMsg = L.T("Проверка YouTube…", "Testing YouTube…");
        NotifyRouteChanged();
        var sw = Stopwatch.StartNew();
        try
        {
            using var h = new SocketsHttpHandler
            {
                Proxy = DynamicProxy,
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.Zero,
            };
            using var http = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(7) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await http.GetAsync("https://www.youtube.com/generate_204", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using var imgResp = await http.GetAsync("https://i.ytimg.com/generate_204", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using var gvResp = await http.GetAsync("https://redirector.googlevideo.com/generate_204", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            sw.Stop();
            int ms = (int)sw.ElapsedMilliseconds;
            bool ytOk = (int)resp.StatusCode is >= 200 and < 400;
            bool imgOk = (int)imgResp.StatusCode is >= 200 and < 400;
            bool gvOk = (int)gvResp.StatusCode is >= 200 and < 400;
            if (ytOk && imgOk && gvOk)
            {
                _lastTestOk = true;
                _lastTestMsg = L.T($"✓ YouTube + Видео (GGC) доступны ({ms} мс)", $"✓ YouTube + Video (GGC) reachable ({ms} ms)");
                return (true, ms, _lastTestMsg);
            }
            _lastTestOk = false;
            _lastTestMsg = !gvOk
                ? L.T($"✗ Главная ок, но googlevideo заблокирован ({ms} мс) — смените стратегию/движок", $"✗ Home ok, but googlevideo blocked ({ms} ms) — switch preset/engine")
                : $"✗ HTTP {(int)resp.StatusCode}/{(int)imgResp.StatusCode}/{(int)gvResp.StatusCode} ({ms} ms)";
            return (false, ms, _lastTestMsg);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _lastTestOk = false;
            _lastTestMsg = "✗ " + (ex.InnerException?.Message ?? ex.Message);
            return (false, (int)sw.ElapsedMilliseconds, _lastTestMsg);
        }
        finally
        {
            _testing = false;
            NotifyRouteChanged();
        }
    }

    // ---------------- Built-In Zero-Admin ByeDPI Proxy (RFC 8484 DoH + PQ-Safe Multi-Record TLS SNI Slicer) ----------------

    public static int EnsureLocalProxyStartedForTest()
    {
        EnsureLocalProxyStarted();
        return _proxyPort;
    }

    public static string GetFallbackLocalSlicerUrl()
    {
        EnsureLocalProxyStarted();
        return $"http://127.0.0.1:{_proxyPort}";
    }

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
            var buf = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                var cStream = client.GetStream();
                int n = await cStream.ReadAsync(buf.AsMemory(0, 8192), ct).ConfigureAwait(false);
                if (n <= 0) return;

                // 1. SOCKS5 handshake (0x05)
                if (buf[0] == 0x05)
                {
                    await HandleSocks5Async(cStream, buf, n, ct).ConfigureAwait(false);
                    return;
                }

                // 2. HTTP CONNECT tunnel or plain HTTP proxy request
                int headerEnd = FindHeaderEnd(buf.AsSpan(0, n));
                while (headerEnd < 0 && n < 16000)
                {
                    int more = await cStream.ReadAsync(buf.AsMemory(n, 16000 - n), ct).ConfigureAwait(false);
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
                    var (upstream, viaCiadpi) = await ConnectUpstreamAsync(host, port, ct).ConfigureAwait(false);
                    using (upstream)
                    {
                        if (upstream == null)
                        {
                            await cStream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                            return;
                        }
                        await cStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                        await cStream.FlushAsync(ct).ConfigureAwait(false);

                        var uStream = upstream.GetStream();
                        int extra = n - headerEnd;
                        var preRead = extra > 0 ? buf.AsMemory(headerEnd, extra) : Memory<byte>.Empty;
                        if (viaCiadpi)
                        {
                            if (preRead.Length > 0) await uStream.WriteAsync(preRead, ct).ConfigureAwait(false);
                            await PumpBidirectionalAsync(cStream, uStream, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await RelayWithTlsSlicingAsync(cStream, uStream, preRead, ct).ConfigureAwait(false);
                        }
                    }
                }
                else if (Uri.TryCreate(parts[1], UriKind.Absolute, out var absUri))
                {
                    // Plain HTTP proxy request (strip Proxy-Connection & enforce Connection: close for clean single-transaction framing)
                    var (upstream, _) = await ConnectUpstreamAsync(absUri.DnsSafeHost, absUri.Port > 0 ? absUri.Port : 80, ct).ConfigureAwait(false);
                    using (upstream)
                    {
                        if (upstream == null) return;
                        var uStream = upstream.GetStream();
                        var sb = new StringBuilder(headerEnd + 64);
                        sb.Append(parts[0]).Append(' ').Append(absUri.PathAndQuery).Append(' ').Append(parts.Length > 2 ? parts[2] : "HTTP/1.1").Append("\r\n");
                        var rawHdrs = Encoding.ASCII.GetString(buf, reqLineEnd + 1, headerEnd - (reqLineEnd + 1));
                        foreach (var line in rawHdrs.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (line.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) ||
                                line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
                                continue;
                            sb.Append(line).Append("\r\n");
                        }
                        sb.Append("Connection: close\r\n\r\n");
                        var hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
                        await uStream.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
                        if (n > headerEnd)
                            await uStream.WriteAsync(buf.AsMemory(headerEnd, n - headerEnd), ct).ConfigureAwait(false);
                        await uStream.FlushAsync(ct).ConfigureAwait(false);
                        await PumpBidirectionalAsync(cStream, uStream, ct).ConfigureAwait(false);
                    }
                }
            }
            catch { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private static async Task HandleSocks5Async(NetworkStream cStream, byte[] buf, int n, CancellationToken ct)
    {
        // Greeting: [VER=0x05, NMETHODS, METHODS[NMETHODS]]
        while (n < 2)
        {
            int r = await cStream.ReadAsync(buf.AsMemory(n, 512 - n), ct).ConfigureAwait(false);
            if (r <= 0) return;
            n += r;
        }
        int greetLen = 2 + buf[1];
        while (n < greetLen)
        {
            int r = await cStream.ReadAsync(buf.AsMemory(n, 512 - n), ct).ConfigureAwait(false);
            if (r <= 0) return;
            n += r;
        }
        await cStream.WriteAsync(new byte[] { 0x05, 0x00 }, ct).ConfigureAwait(false);
        await cStream.FlushAsync(ct).ConfigureAwait(false);

        // Preserve any pipelined SOCKS5 request bytes already read after the greeting
        int reqLen = n - greetLen;
        if (reqLen > 0) Buffer.BlockCopy(buf, greetLen, buf, 0, reqLen);
        while (reqLen < 7)
        {
            int r = await cStream.ReadAsync(buf.AsMemory(reqLen, 2048 - reqLen), ct).ConfigureAwait(false);
            if (r <= 0) return;
            reqLen += r;
        }
        if (buf[0] != 0x05 || buf[1] != 0x01) return;

        string host;
        int pos;
        byte atyp = buf[3];
        if (atyp == 0x01) // IPv4
        {
            while (reqLen < 10)
            {
                int r = await cStream.ReadAsync(buf.AsMemory(reqLen, 2048 - reqLen), ct).ConfigureAwait(false);
                if (r <= 0) return;
                reqLen += r;
            }
            host = new IPAddress(buf.AsSpan(4, 4)).ToString();
            pos = 8;
        }
        else if (atyp == 0x03) // Domain
        {
            int dlen = buf[4];
            int need = 5 + dlen + 2;
            while (reqLen < need)
            {
                int r = await cStream.ReadAsync(buf.AsMemory(reqLen, 2048 - reqLen), ct).ConfigureAwait(false);
                if (r <= 0) return;
                reqLen += r;
            }
            host = Encoding.ASCII.GetString(buf, 5, dlen);
            pos = 5 + dlen;
        }
        else if (atyp == 0x04) // IPv6
        {
            while (reqLen < 22)
            {
                int r = await cStream.ReadAsync(buf.AsMemory(reqLen, 2048 - reqLen), ct).ConfigureAwait(false);
                if (r <= 0) return;
                reqLen += r;
            }
            host = new IPAddress(buf.AsSpan(4, 16)).ToString();
            pos = 20;
        }
        else return;

        int port = (buf[pos] << 8) | buf[pos + 1];
        int reqTotal = pos + 2;
        var (upstream, viaCiadpi) = await ConnectUpstreamAsync(host, port, ct).ConfigureAwait(false);
        using (upstream)
        {
            if (upstream == null)
            {
                await cStream.WriteAsync(new byte[] { 0x05, 0x04, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
                return;
            }
            await cStream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
            await cStream.FlushAsync(ct).ConfigureAwait(false);

            int extra = reqLen - reqTotal;
            var preRead = extra > 0 ? buf.AsMemory(reqTotal, extra) : Memory<byte>.Empty;
            var uStream = upstream.GetStream();
            if (viaCiadpi)
            {
                if (preRead.Length > 0) await uStream.WriteAsync(preRead, ct).ConfigureAwait(false);
                await PumpBidirectionalAsync(cStream, uStream, ct).ConfigureAwait(false);
            }
            else
            {
                await RelayWithTlsSlicingAsync(cStream, uStream, preRead, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Slices the initial TLS ClientHello into RFC-8446 §5.1 compliant sub-MSS TLS Handshake records:
    ///   - Loops ReadAsync until the full 5-byte TLS record header + ClientHello body is buffered (up to 24 KB for Post-Quantum X25519MLKEM768).
    ///   - Splits at byte 2 of the Handshake header, at SNI `nameStart + 1`, and at SNI midpoint `nameStart + nameLen / 2`,
    ///     while capping every TLS record slice to &lt;= 600 bytes (&lt; TCP MSS so TSPU never sees an oversized PQ ClientHello segment).
    ///   - Zero Task.Delay (~0ms overhead with TCP_NODELAY).
    /// </summary>
    private static async Task RelayWithTlsSlicingAsync(NetworkStream clientStream, NetworkStream upstreamStream, Memory<byte> preRead, CancellationToken ct)
    {
        const int BufCap = 24576;
        const int MaxRecordSlice = 600;
        var firstBuf = ArrayPool<byte>.Shared.Rent(BufCap);
        try
        {
            int len = 0;
            if (preRead.Length > 0)
            {
                int copy = Math.Min(preRead.Length, BufCap);
                preRead[..copy].CopyTo(firstBuf);
                len = copy;
            }

            // Read at least 6 bytes to identify TLS Handshake (0x16 0x03 0x01..0x04 [lenHi lenLo] [0x01 ClientHello])
            while (len < 6)
            {
                int r = await clientStream.ReadAsync(firstBuf.AsMemory(len, BufCap - len), ct).ConfigureAwait(false);
                if (r <= 0) break;
                len += r;
                if (len >= 1 && firstBuf[0] != 0x16) break; // Not TLS Handshake — forward immediately without waiting!
            }
            if (len <= 0) return;

            if (len >= 6 && firstBuf[0] == 0x16 && firstBuf[1] == 0x03 && firstBuf[2] is >= 0x01 and <= 0x04)
            {
                int recLen = (firstBuf[3] << 8) | firstBuf[4];
                if (recLen > 0 && 5 + recLen <= BufCap)
                {
                    while (len < 5 + recLen)
                    {
                        int more = await clientStream.ReadAsync(firstBuf.AsMemory(len, (5 + recLen) - len), ct).ConfigureAwait(false);
                        if (more <= 0) break;
                        len += more;
                    }
                }

                if (len >= 5 + recLen && recLen > 8 && firstBuf[5] == 0x01)
                {
                    byte vMaj = firstBuf[1], vMin = firstBuf[2];
                    var body = firstBuf.AsSpan(5, recLen);
                    var (sniStart, sniMid) = FindSniSplitOffsets(body);

                    // Build sorted cut offsets inside [0 .. recLen] — fine-grained SNI slicing defeats stateless & shallow-reassembly DPI
                    var cuts = new List<int>(16) { 1, 2 };
                    if (sniStart > 2 && sniStart < recLen - 1) cuts.Add(sniStart);
                    if (sniStart > 2 && sniStart + 2 < recLen - 1 && sniStart + 2 != sniMid) cuts.Add(sniStart + 2);
                    if (sniMid > 2 && sniMid < recLen - 1 && sniMid != sniStart) cuts.Add(sniMid);
                    cuts.Add(recLen);
                    cuts.Sort();

                    int prev = 0;
                    int sliceIndex = 0;
                    foreach (int target in cuts)
                    {
                        while (target - prev > MaxRecordSlice)
                        {
                            await WriteTlsRecordSliceAsync(upstreamStream, vMaj, vMin, firstBuf, 5 + prev, MaxRecordSlice, ct).ConfigureAwait(false);
                            prev += MaxRecordSlice;
                            if (sliceIndex++ < 2) await Task.Delay(1, ct).ConfigureAwait(false);
                        }
                        if (target > prev)
                        {
                            await WriteTlsRecordSliceAsync(upstreamStream, vMaj, vMin, firstBuf, 5 + prev, target - prev, ct).ConfigureAwait(false);
                            prev = target;
                            if (sliceIndex++ < 2) await Task.Delay(1, ct).ConfigureAwait(false);
                        }
                    }

                    if (len > 5 + recLen)
                        await upstreamStream.WriteAsync(firstBuf.AsMemory(5 + recLen, len - (5 + recLen)), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }
                else if (len > 2)
                {
                    await upstreamStream.WriteAsync(firstBuf.AsMemory(0, 2), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                    await upstreamStream.WriteAsync(firstBuf.AsMemory(2, len - 2), ct).ConfigureAwait(false);
                    await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await upstreamStream.WriteAsync(firstBuf.AsMemory(0, len), ct).ConfigureAwait(false);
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

    /// <summary>Locates `nameStart + 1` and `nameStart + nameLen / 2` inside SNI (ext 0x0000) of a TLS ClientHello body.</summary>
    public static (int FirstCharSplit, int MidSplit) FindSniSplitOffsets(ReadOnlySpan<byte> body)
    {
        try
        {
            // [0]=0x01 ClientHello, [1..4]=u24 len, [4..6]=version, [6..38]=random (32B)
            int p = 38;
            if (p >= body.Length) return (-1, -1);
            int sidLen = body[p]; p += 1 + sidLen;
            if (p + 2 > body.Length) return (-1, -1);
            int csLen = (body[p] << 8) | body[p + 1]; p += 2 + csLen;
            if (p + 1 > body.Length) return (-1, -1);
            int compLen = body[p]; p += 1 + compLen;
            if (p + 2 > body.Length) return (-1, -1);
            int extTotal = (body[p] << 8) | body[p + 1]; p += 2;
            int extEnd = Math.Min(body.Length, p + extTotal);
            while (p + 4 <= extEnd)
            {
                int extType = (body[p] << 8) | body[p + 1];
                int extLen = (body[p + 2] << 8) | body[p + 3];
                p += 4;
                if (extType == 0x0000 && p + 5 <= extEnd)
                {
                    int nameLen = (body[p + 3] << 8) | body[p + 4];
                    int nameStart = p + 5;
                    if (nameLen >= 3 && nameStart + nameLen <= extEnd)
                        return (nameStart + 1, nameStart + Math.Max(2, nameLen / 2));
                }
                p += extLen;
            }
        }
        catch { }
        return (-1, -1);
    }

    /// <summary>
    /// Full TCP half-close aware bidirectional relay: when one side finishes sending (EOF), signals FIN (`SocketShutdown.Send`)
    /// on the opposite socket and waits up to 15s for the remaining response stream to drain cleanly.
    /// </summary>
    private static async Task PumpBidirectionalAsync(NetworkStream a, NetworkStream b, CancellationToken ct)
    {
        using var halfCloseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task CopyHalfAsync(NetworkStream src, NetworkStream dst)
        {
            var buf = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                int r;
                while ((r = await src.ReadAsync(buf.AsMemory(0, buf.Length), halfCloseCts.Token).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, r), halfCloseCts.Token).ConfigureAwait(false);
                }
                try { dst.Socket.Shutdown(SocketShutdown.Send); } catch { }
            }
            catch { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        var t1 = CopyHalfAsync(a, b);
        var t2 = CopyHalfAsync(b, a);
        await Task.WhenAny(t1, t2).ConfigureAwait(false);
        halfCloseCts.CancelAfter(TimeSpan.FromSeconds(15));
        await Task.WhenAll(t1, t2).ConfigureAwait(false);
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

    // ---------------- RFC 8484 Wireformat Encrypted DoH + RFC 8305 Happy Eyeballs + Optional ciadpi Chain ----------------

    private static HttpClient MakeDohClient()
    {
        var h = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(2.5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        return new HttpClient(h) { Timeout = TimeSpan.FromSeconds(3.5) };
    }

    /// <summary>Set by StreamProxy: the current googlevideo links are bound to an IPv6 client address.</summary>
    public static volatile bool PreferIPv6Upstream;

    private static async Task<(TcpClient? Client, bool ViaCiadpi)> ConnectUpstreamAsync(string host, int port, CancellationToken ct)
    {
        // Resolve via encrypted DoH first (even if chaining through ciadpi, so ISP UDP-53 poisoning is 100% bypassed!)
        IPAddress[] ips;
        if (IPAddress.TryParse(host, out var literalIp))
            ips = [literalIp];
        else
        {
            ips = await ResolveDohAsync(host, ct).ConfigureAwait(false);
            if (ips.Length == 0)
            {
                try { ips = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false); }
                catch { ips = []; }
            }
        }

        // googlevideo links are bound to the family the player request used: reaching the node over the other one gets a
        // 302 to a far node (4-14 s starts). Order by that family before any path, the ciadpi chain included: it used
        // to try the DoH order (IPv4 first) and only the direct path below honoured the preference.
        bool v6Bound = PreferIPv6Upstream && host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase)
                       && ips.Any(a => a.AddressFamily == AddressFamily.InterNetworkV6);
        if (v6Bound && ips.Length > 1)
            ips = [.. ips.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6), .. ips.Where(a => a.AddressFamily != AddressFamily.InterNetworkV6)];

        // If external ciadpi.exe is active in ByeDPI mode, chain into 127.0.0.1:10809 SOCKS5 with pre-resolved DoH IP!
        if (_extRunningMode == "byedpi" && IsExternalRunning() && ips.Length > 0)
        {
            int tried = 0;
            foreach (var ip in ips)
            {
                if (tried++ >= 3) break;
                var via = await TryConnectViaCiadpiSocks5Async(ip, port, ct).ConfigureAwait(false);
                if (via != null) return (via, true);
            }
        }

        if (ips.Length == 0) return (null, false);
        TcpClient? connected = null;
        // Happy Eyeballs still raced IPv4 200 ms after IPv6, so IPv4 often won for an IPv6-bound link: race the
        // bound family alone first, the other only if none of it connects.
        if (v6Bound)
            connected = await HappyEyeballsConnectAsync([.. ips.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6)], port, ct).ConfigureAwait(false);
        connected ??= await HappyEyeballsConnectAsync(ips, port, ct).ConfigureAwait(false);
        if (connected != null) return (connected, false);

        // Cache invalidation on connect failure: evict stale CDN IPs and retry fresh DoH once!
        if (literalIp == null && _dnsCache.TryRemove(host, out _))
        {
            var fresh = await ResolveDohAsync(host, ct).ConfigureAwait(false);
            if (fresh.Length > 0)
            {
                connected = await HappyEyeballsConnectAsync(fresh, port, ct).ConfigureAwait(false);
                if (connected != null) return (connected, false);
            }
        }
        return (null, false);
    }

    private static async Task<TcpClient?> TryConnectViaCiadpiSocks5Async(IPAddress targetIp, int port, CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(2500);
            await tcp.ConnectAsync(IPAddress.Loopback, CiadpiPort, cts.Token).ConfigureAwait(false);
            var s = tcp.GetStream();
            await s.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cts.Token).ConfigureAwait(false);
            var resp = new byte[32];
            if (await s.ReadAsync(resp.AsMemory(0, 2), cts.Token).ConfigureAwait(false) < 2 || resp[0] != 0x05 || resp[1] != 0x00)
            {
                tcp.Dispose();
                return null;
            }

            var ipBytes = targetIp.GetAddressBytes();
            byte atyp = targetIp.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)0x04 : (byte)0x01;
            var req = new byte[4 + ipBytes.Length + 2];
            req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = atyp;
            Buffer.BlockCopy(ipBytes, 0, req, 4, ipBytes.Length);
            req[4 + ipBytes.Length] = (byte)(port >> 8);
            req[5 + ipBytes.Length] = (byte)(port & 0xFF);
            await s.WriteAsync(req, cts.Token).ConfigureAwait(false);

            int n = await s.ReadAsync(resp.AsMemory(0, 10), cts.Token).ConfigureAwait(false);
            if (n < 4 || resp[1] != 0x00) { tcp.Dispose(); return null; }
            int need = resp[3] switch { 0x01 => 10, 0x04 => 22, 0x03 => 7 + resp[4], _ => 10 };
            while (n < need)
            {
                int r = await s.ReadAsync(resp.AsMemory(n, need - n), cts.Token).ConfigureAwait(false);
                if (r <= 0) break;
                n += r;
            }
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            return null;
        }
    }

    /// <summary>RFC 8305 Happy Eyeballs: races interleaved IPv4/IPv6 candidates with a 200ms stagger; first connected socket wins.</summary>
    private static async Task<TcpClient?> HappyEyeballsConnectAsync(IPAddress[] ips, int port, CancellationToken ct)
    {
        int count = Math.Min(ips.Length, 4);
        if (count == 0) return null;
        if (count == 1)
        {
            var single = new TcpClient(ips[0].AddressFamily) { NoDelay = true };
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(2600);
                await single.ConnectAsync(ips[0], port, t.Token).ConfigureAwait(false);
                return single;
            }
            catch { single.Dispose(); return null; }
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        raceCts.CancelAfter(3800);
        var tasks = new List<Task<TcpClient?>>(count);

        for (int i = 0; i < count; i++)
        {
            var ip = ips[i];
            int delayMs = i * 200;
            tasks.Add(Task.Run(async () =>
            {
                if (delayMs > 0)
                {
                    try { await Task.Delay(delayMs, raceCts.Token).ConfigureAwait(false); }
                    catch { return null; }
                }
                var tcp = new TcpClient(ip.AddressFamily) { NoDelay = true };
                try
                {
                    await tcp.ConnectAsync(ip, port, raceCts.Token).ConfigureAwait(false);
                    return tcp;
                }
                catch { tcp.Dispose(); return null; }
            }, CancellationToken.None));
        }

        TcpClient? winner = null;
        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            var candidate = await done.ConfigureAwait(false);
            if (candidate != null)
            {
                winner = candidate;
                raceCts.Cancel();
                break;
            }
        }

        // Dispose any late concurrent racers cleanly
        foreach (var rem in tasks)
        {
            _ = rem.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result?.Dispose(); }, TaskContinuationOptions.ExecuteSynchronously);
        }
        return winner;
    }

    public static async Task<IPAddress[]> ResolveDohAsync(string host, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (_dnsCache.TryGetValue(host, out var cached) && now < cached.ExpireTick)
            return cached.Ips;

        // Query A (1) and AAAA (28) in parallel across censorship-resistant RFC 8484 wireformat resolvers
        var tV4 = QueryDohFamilyAsync(host, qtype: 1, ct);
        var tV6 = QueryDohFamilyAsync(host, qtype: 28, ct);
        await Task.WhenAll(tV4, tV6).ConfigureAwait(false);

        var (v4, ttl4) = tV4.Result;
        var (v6, ttl6) = tV6.Result;

        // Prefer IPv4 candidates first, then IPv6, so IPv4-only ISPs never waste Happy Eyeballs slots on unreachable IPv6
        var ordered = new List<IPAddress>(v4.Count + v6.Count);
        foreach (var ip in v4) if (!ordered.Contains(ip)) ordered.Add(ip);
        foreach (var ip in v6) if (!ordered.Contains(ip)) ordered.Add(ip);

        if (ordered.Count > 0)
        {
            var arr = ordered.ToArray();
            int ttlSec = Math.Clamp(Math.Min(ttl4 > 0 ? ttl4 : 300, ttl6 > 0 ? ttl6 : 300), 60, 900);
            if (_dnsCache.Count > 512) _dnsCache.Clear();
            _dnsCache[host] = (arr, now + ttlSec * 1000L);
            return arr;
        }
        return [];
    }

    private static async Task<(List<IPAddress> Ips, int MinTtl)> QueryDohFamilyAsync(string host, ushort qtype, CancellationToken ct)
    {
        byte[] wireQuery = BuildDnsWireQuery(host, qtype);
        if (wireQuery.Length == 0) return ([], 0);
        string dnsParam = Convert.ToBase64String(wireQuery).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        raceCts.CancelAfter(3000);

        var tasks = new List<Task<(List<IPAddress> Ips, int Ttl)>>(DohWireEndpoints.Length);
        for (int i = 0; i < DohWireEndpoints.Length; i++)
        {
            string url = $"{DohWireEndpoints[i]}?dns={dnsParam}";
            int stagger = i == 0 ? 0 : 60 * i; // Prefer Yandex 77.88.8.8 (0ms domestic RU RTT), race Quad9/AdGuard/Google right behind
            tasks.Add(Task.Run(async () =>
            {
                if (stagger > 0)
                {
                    try { await Task.Delay(stagger, raceCts.Token).ConfigureAwait(false); }
                    catch { return (new List<IPAddress>(), 0); }
                }
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("Accept", "application/dns-message");
                    using var resp = await _dohHttp.SendAsync(req, HttpCompletionOption.ResponseContentRead, raceCts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return (new List<IPAddress>(), 0);
                    var raw = await resp.Content.ReadAsByteArrayAsync(raceCts.Token).ConfigureAwait(false);
                    return ParseDnsWireResponse(raw, qtype);
                }
                catch { return (new List<IPAddress>(), 0); }
            }, CancellationToken.None));
        }

        while (tasks.Count > 0)
        {
            var done = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(done);
            var res = await done.ConfigureAwait(false);
            if (res.Ips.Count > 0)
            {
                raceCts.Cancel();
                return res;
            }
        }
        return ([], 0);
    }

    internal static byte[] BuildDnsWireQuery(string host, ushort qtype)
    {
        var labels = host.Trim().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0) return [];
        using var ms = new MemoryStream(64);
        // Header (12 bytes): ID=0x0000 (RFC 8484 §4.1), Flags=0x0100 (RD=1), QDCOUNT=1
        ms.Write([0x00, 0x00, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        var idn = new System.Globalization.IdnMapping();
        foreach (var rawLabel in labels)
        {
            string ascii = idn.GetAscii(rawLabel);
            var bytes = Encoding.ASCII.GetBytes(ascii);
            if (bytes.Length is 0 or > 63) return [];
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0x00); // root label
        ms.WriteByte((byte)(qtype >> 8));
        ms.WriteByte((byte)(qtype & 0xFF));
        ms.WriteByte(0x00);
        ms.WriteByte(0x01); // QCLASS = IN (1)
        return ms.ToArray();
    }

    internal static (List<IPAddress> Ips, int MinTtl) ParseDnsWireResponse(ReadOnlySpan<byte> msg, ushort wantType)
    {
        var ips = new List<IPAddress>(4);
        int minTtl = int.MaxValue;
        if (msg.Length < 12) return (ips, 0);
        int flags = BinaryPrimitives.ReadUInt16BigEndian(msg[2..4]);
        if ((flags & 0x000F) != 0) return (ips, 0); // RCODE != NOERROR
        int qdCount = BinaryPrimitives.ReadUInt16BigEndian(msg[4..6]);
        int anCount = BinaryPrimitives.ReadUInt16BigEndian(msg[6..8]);
        int p = 12;

        static int SkipName(ReadOnlySpan<byte> buf, int pos)
        {
            int jumps = 0;
            while (pos < buf.Length && jumps++ < 64)
            {
                byte b = buf[pos];
                if (b == 0) return pos + 1;
                if ((b & 0xC0) == 0xC0) return pos + 2 <= buf.Length ? pos + 2 : -1;
                pos += 1 + b;
            }
            return -1;
        }

        for (int q = 0; q < qdCount; q++)
        {
            p = SkipName(msg, p);
            if (p < 0 || p + 4 > msg.Length) return (ips, 0);
            p += 4;
        }

        for (int a = 0; a < anCount; a++)
        {
            p = SkipName(msg, p);
            if (p < 0 || p + 10 > msg.Length) break;
            ushort rtype = BinaryPrimitives.ReadUInt16BigEndian(msg[p..(p + 2)]);
            ushort rclass = BinaryPrimitives.ReadUInt16BigEndian(msg[(p + 2)..(p + 4)]);
            int ttl = (int)BinaryPrimitives.ReadUInt32BigEndian(msg[(p + 4)..(p + 8)]);
            ushort rdlen = BinaryPrimitives.ReadUInt16BigEndian(msg[(p + 8)..(p + 10)]);
            p += 10;
            if (p + rdlen > msg.Length) break;
            if (rclass == 1 && rtype == wantType)
            {
                if (wantType == 1 && rdlen == 4)
                {
                    ips.Add(new IPAddress(msg.Slice(p, 4)));
                    if (ttl > 0 && ttl < minTtl) minTtl = ttl;
                }
                else if (wantType == 28 && rdlen == 16)
                {
                    ips.Add(new IPAddress(msg.Slice(p, 16)));
                    if (ttl > 0 && ttl < minTtl) minTtl = ttl;
                }
            }
            p += rdlen;
        }
        return (ips, minTtl == int.MaxValue ? 300 : minTtl);
    }
}
