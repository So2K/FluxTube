using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// Universal zero-overhead Windows Game Mode detector:
/// detects exclusive D3D/Vulkan/OpenGL fullscreen games (SHQueryUserNotificationState),
/// borderless-fullscreen games (non-browser/non-shell fullscreen foreground windows),
/// and windowed games launched from Steam/Epic/Riot/Battle.net/EA/Ubisoft/GOG/HoYoPlay/XboxGames/Roblox/Minecraft.
/// When active, suspends mpv video decoding &amp; heavy GPU UI effects (~0% GPU) while audio keeps playing cleanly!
/// </summary>
internal static class GameMode
{
    private static Timer? _timer;
    private static volatile bool _active;
    private static string _gameName = "";
    private static int _missStreak;

    public static bool Active => _active && AppSettings.Current.AutoGameMode;
    public static string ActiveGameName => _active ? _gameName : "";
    public static event Action<bool, string>? Changed;

    private static readonly HashSet<string> NonGameExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "FluxTube", "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
        "ApplicationFrameHost", "LockApp", "dwm", "Taskmgr", "SystemSettings",
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "yandex", "browser", "arc", "zen",
        "Discord", "Telegram", "WhatsApp", "Slack", "Teams", "Skype", "Viber",
        "Code", "devenv", "rider64", "idea64", "WindowsTerminal", "cmd", "powershell", "pwsh", "conhost",
        "obs64", "obs32", "vlc", "mpv", "mpc-hc64", "PotPlayerMini64", "Spotify", "notepad", "notepad++",
        "WINWORD", "EXCEL", "POWERPNT", "Acrobat", "Photoshop", "AfterFX", "Premiere Pro", "blender",
    };

    private static readonly string[] GamePathMarkers =
    [
        @"\steamapps\common\",
        @"\epic games\",
        @"\riot games\",
        @"\xboxgames\",
        @"\battle.net\",
        @"\ea games\",
        @"\origin games\",
        @"\ubisoft\",
        @"\gog galaxy\games\",
        @"\hoyoplay\",
        @"\genshin impact\",
        @"\wargaming.net\",
        @"\games\",
    ];

    private static readonly HashSet<string> KnownGameExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "RobloxPlayerBeta", "cs2", "csgo", "dota2", "VALORANT-Win64-Shipping", "VALORANT",
        "GTA5", "FiveM_GTAProcess", "RDR2", "r5apex", "FortniteClient-Win64-Shipping",
        "Overwatch", "League of Legends", "EscapeFromTarkov", "RustClient", "DayZ_x64",
        "GenshinImpact", "StarRail", "ZenlessZoneZero", "Cyberpunk2077", "witcher3",
        "eldenring", "bg3", "bg3_dx11", "helldivers2", "DeadByDaylight-Win64-Shipping",
        "WorldOfTanks", "aces", "osu!", "Terraria", "GeometryDash", "Minecraft.Windows",
        "TslGame", "RainbowSix", "cod", "ModernWarfare", "PathOfExileSteam", "Warframe.x64",
    };

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new Timer(_ => Poll(), null, 3000, 2000);
    }

    public static void Stop()
    {
        try { _timer?.Dispose(); } catch { }
        _timer = null;
        if (_active) SetState(false, "");
    }

    private static void Poll()
    {
        if (!AppSettings.Current.AutoGameMode)
        {
            if (_active) SetState(false, "");
            return;
        }

        try
        {
            bool detected = DetectForegroundGame(out string name);
            if (detected)
            {
                _missStreak = 0;
                if (!_active || _gameName != name) SetState(true, name);
            }
            else if (_active)
            {
                // Require 2 consecutive non-game polls (~4s) or immediate return to FluxTube foreground before exiting Game Mode
                if (App.IsForeground || ++_missStreak >= 2)
                {
                    _missStreak = 0;
                    SetState(false, "");
                }
            }
        }
        catch { }
    }

    private static void SetState(bool on, string gameName)
    {
        bool changed = _active != on;
        _active = on;
        _gameName = on ? gameName : "";
        if (!changed) return;

        try
        {
            using var p = Process.GetCurrentProcess();
            p.PriorityClass = on ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
        }
        catch { }

        Paths.Log(on ? $"gamemode: ON ({gameName}) -> 0% GPU suspend" : "gamemode: OFF -> restored");
        App.Post(() =>
        {
            try { Changed?.Invoke(on, gameName); } catch { }
            App.Invalidate();
        });
    }

    private static bool DetectForegroundGame(out string gameName)
    {
        gameName = "";
        nint fg = GetForegroundWindow();
        if (fg == 0 || fg == App.Hwnd) return false;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        string? exePath = TryGetProcessPath(pid);
        string exeName = !string.IsNullOrEmpty(exePath) ? Path.GetFileNameWithoutExtension(exePath) : "";
        if (string.IsNullOrEmpty(exeName)) return false;

        // Never trigger on browsers, desktop shell, messengers, or IDEs
        if (NonGameExes.Contains(exeName)) return false;

        // 1. Exclusive D3D / Vulkan / OpenGL fullscreen game (Win32 shell notification state == 3)
        if (SHQueryUserNotificationState(out int qstate) == 0 && qstate == 3)
        {
            gameName = exeName;
            return true;
        }

        // 2. Known game process name (works even in windowed mode!)
        if (KnownGameExes.Contains(exeName))
        {
            gameName = exeName;
            return true;
        }

        // 3. Minecraft (javaw.exe with Minecraft window title)
        if (exeName.Equals("javaw", StringComparison.OrdinalIgnoreCase))
        {
            var title = GetWindowTitle(fg);
            if (title.Contains("Minecraft", StringComparison.OrdinalIgnoreCase))
            {
                gameName = "Minecraft";
                return true;
            }
        }

        // 4. Process launched from any standard PC game library folder (Steam, Epic, Riot, EA, Battle.net, Ubisoft, GOG, XboxGames, HoYoPlay...)
        if (!string.IsNullOrEmpty(exePath))
        {
            foreach (var marker in GamePathMarkers)
            {
                if (exePath.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    gameName = exeName;
                    return true;
                }
            }
        }

        // 5. Borderless fullscreen non-browser / non-system app covering >= 98% of its monitor
        if (IsWindowFullscreenOnMonitor(fg))
        {
            gameName = exeName;
            return true;
        }

        return false;
    }

    private static bool IsWindowFullscreenOnMonitor(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out var wr)) return false;
        nint mon = MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
        if (mon == 0) return false;
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(mon, ref mi)) return false;
        int mw = mi.rcMonitor.Right - mi.rcMonitor.Left;
        int mh = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
        int ww = wr.Right - wr.Left;
        int wh = wr.Bottom - wr.Top;
        return mw > 0 && mh > 0 && ww >= mw - 4 && wh >= mh - 4;
    }

    private static string? TryGetProcessPath(uint pid)
    {
        nint h = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
        if (h == 0) return null;
        try
        {
            var sb = new StringBuilder(512);
            uint len = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString(0, (int)len) : null;
        }
        finally { CloseHandle(h); }
    }

    private static string GetWindowTitle(nint hwnd)
    {
        var sb = new StringBuilder(128);
        int n = GetWindowTextW(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString(0, n) : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint flags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint hObject);
}
