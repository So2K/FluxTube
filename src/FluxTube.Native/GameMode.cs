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
        // Screenshot tools: their capture overlay is a borderless fullscreen window for a second or two
        "zipshot", "ShareX", "SnippingTool", "ScreenClippingHost", "Lightshot", "Flameshot", "Greenshot", "PicPick",
        // Editors, launchers and work tools that live in game-library folders or run maximized
        "UnrealEditor", "UnrealEditor-Cmd", "Unity", "Unity Hub", "Godot", "EpicGamesLauncher",
        "steam", "steamwebhelper", "launcher", "RiotClientUx", "RiotClientServices",
        "Battle.net", "EADesktop", "upc", "GalaxyClient", "XboxPcApp",
        "claude", "Antigravity", "Cursor", "Codex", "FluxCordP2P", "FluxChat",
        "reaper", "houdini", "houdinifx", "houdinicore", "Figma", "qrenderdoc", "Resolve", "mstsc",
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
            bool detected = DetectForegroundGame(out string name, out nint game) && HidesFluxTube(game);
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

        // The process priority is left alone on purpose. BelowNormal put mpv's decode and audio-feed threads under
        // every thread of the game: with all cores busy the WASAPI buffer ran dry and the sound cut out, in the one
        // mode whose point is music while playing. The UI is already paced down to ~1 fps in the background.

        Paths.Log(on ? $"gamemode: ON ({gameName}) -> 0% GPU suspend" : "gamemode: OFF -> restored");
        App.Post(() =>
        {
            try { Changed?.Invoke(on, gameName); } catch { }
            App.Invalidate();
        });
    }

    /// <summary>
    /// The picture is only switched off when nobody can be looking at it: FluxTube is minimized or sits on the
    /// monitor the game occupies. A video left playing on the other monitor stays on.
    /// </summary>
    private static bool HidesFluxTube(nint game)
    {
        nint own = App.Hwnd;
        if (own == 0 || W.IsIconic(own)) return true;
        nint a = MonitorFromWindow(game, 2 /*MONITOR_DEFAULTTONEAREST*/);
        nint b = MonitorFromWindow(own, 2);
        return a == 0 || b == 0 || a == b;
    }

    private static bool DetectForegroundGame(out string gameName, out nint fg)
    {
        gameName = "";
        fg = GetForegroundWindow();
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
        // A maximized window overhangs its monitor by the frame width, so a size test alone called every
        // maximized app a game. Borderless fullscreen means: not maximized, no caption, edges on the monitor edges.
        if (IsZoomed(hwnd)) return false;
        long style = GetWindowLongPtrW(hwnd, -16 /*GWL_STYLE*/);
        long ex = GetWindowLongPtrW(hwnd, -20 /*GWL_EXSTYLE*/);
        if ((style & 0x00C00000 /*WS_CAPTION*/) == 0x00C00000) return false;
        // Capture overlays, on-screen tools and click-through layers are not games either
        if ((ex & (0x00000080 /*WS_EX_TOOLWINDOW*/ | 0x00080000 /*WS_EX_LAYERED*/ | 0x08000000 /*WS_EX_NOACTIVATE*/)) != 0) return false;
        if (!GetWindowRect(hwnd, out var wr)) return false;
        nint mon = MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
        if (mon == 0) return false;
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(mon, ref mi)) return false;
        var m = mi.rcMonitor;
        if (m.Right - m.Left <= 0 || m.Bottom - m.Top <= 0) return false;
        return Math.Abs(wr.Left - m.Left) <= 4 && Math.Abs(wr.Top - m.Top) <= 4
            && Math.Abs(wr.Right - m.Right) <= 4 && Math.Abs(wr.Bottom - m.Bottom) <= 4;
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
    private static extern bool IsZoomed(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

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
