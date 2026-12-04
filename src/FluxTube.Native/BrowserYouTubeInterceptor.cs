using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FluxTube.Services;

namespace FluxTube;

/// <summary>
/// Universal zero-extension YouTube browser interceptor (100% Native AOT via raw Windows UI Automation COM vtables):
/// - Monitors active browser windows (~0% CPU, 350ms poll only when a browser is in the foreground)
/// - Works across Chrome, Edge, Yandex, Opera/GX, Brave, Firefox, Vivaldi, Arc, Zen, Waterfox, Floorp, etc.
/// - Reads the browser address bar URL via IUIAutomation -> if it's a YouTube URL, optionally closes the tab (Ctrl+W),
///   brings FluxTube to the foreground, and opens the video/shorts/playlist/channel/search/home directly in FluxTube!
/// </summary>
public static unsafe partial class BrowserYouTubeInterceptor
{
    private static readonly HashSet<string> BrowserProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "opera", "opera_gx", "browser", "yandex",
        "firefox", "vivaldi", "arc", "zen", "waterfox", "floorp", "librewolf",
        "cent", "thorium", "chromium", "dragon", "slimjet", "maxthon", "iridium",
        "tor", "whale", "atom", "sputnik", "palemoon", "seamonkey",
    };

    private static volatile bool _running;
    private static Thread? _thread;
    private static string _lastUrl = "";
    private static long _lastInterceptMs;
    private static nint _lastCheckedHwnd;
    private static string _lastCheckedTitle = "";

    private static readonly Regex RxVideoOrShort = new(
        @"(?:youtube\.com/(?:watch\?[^\s]*v=|shorts/|live/|embed/)|youtu\.be/)[A-Za-z0-9_-]{11}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RxYouTubeHost = new(
        @"^(?:https?://)?(?:www\.|m\.|music\.)?(?:youtube\.com(?:/|$|\?)|youtu\.be/)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Start()
    {
        if (_running || App.Test) return;
        _running = true;
        _thread = new Thread(PollLoop) { IsBackground = true, Name = "BrowserYTInterceptor", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public static void Stop() => _running = false;

    private static void PollLoop()
    {
        // Initialize COM MTA for UI Automation (recommended by MS for UIA clients)
        CoInitializeEx(0, 0x0); // COINIT_MULTITHREADED
        void* uia = null;
        void* condEdit = null;

        try
        {
            var clsid = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"); // CLSID_CUIAutomation
            var iid = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");   // IID_IUIAutomation
            if (CoCreateInstance(ref clsid, 0, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out uia) != 0 || uia == null)
            {
                Paths.Log("BrowserInterceptor: CUIAutomation init failed");
                return;
            }

            // CreatePropertyCondition(UIA_ControlTypePropertyId=30003, VT_I4(UIA_EditControlTypeId=50004))
            var vt = new VariantI4 { vt = 3, lVal = 50004 };
            var fnCreateCond = (delegate* unmanaged[Stdcall]<void*, int, VariantI4, void**, int>)((*(void***)uia)[23]);
            if (fnCreateCond(uia, 30003, vt, &condEdit) != 0 || condEdit == null)
            {
                Paths.Log("BrowserInterceptor: CreatePropertyCondition failed");
                return;
            }

            char* buf = stackalloc char[512];
            while (_running)
            {
                Thread.Sleep(360);
                if (!AppSettings.Current.BrowserInterceptYouTube) continue;

                nint fg = GetForegroundWindow();
                if (fg == 0 || fg == App.Hwnd) continue;

                GetWindowThreadProcessId(fg, out uint pid);
                if (pid == 0 || pid == Environment.ProcessId) continue;

                string? proc = GetProcessBaseName(pid, buf, 512);
                if (proc == null || !BrowserProcs.Contains(proc)) continue;

                int tLen = GetWindowTextW(fg, buf, 512);
                string title = tLen > 0 ? new string(buf, 0, tLen) : "";
                bool titleHasYt = title.Contains("YouTube", StringComparison.OrdinalIgnoreCase);

                // Skip redundant UIA scans when neither window nor title changed (0% CPU while browsing normal sites!)
                if (fg == _lastCheckedHwnd && title == _lastCheckedTitle && !titleHasYt)
                    continue;
                _lastCheckedHwnd = fg;
                _lastCheckedTitle = title;

                string? url = TryReadBrowserYouTubeUrl(uia, condEdit, fg);
                if (string.IsNullOrEmpty(url)) continue;

                // Avoid yanking focus mid-typing: require either a full video/shorts ID or a loaded YouTube page title
                bool hasFullVideo = RxVideoOrShort.IsMatch(url);
                if (!hasFullVideo && !titleHasYt) continue;

                string normalized = NormalizeUrl(url);
                long now = Environment.TickCount64;
                if (string.Equals(normalized, _lastUrl, StringComparison.OrdinalIgnoreCase) && now - _lastInterceptMs < 12000)
                    continue;

                _lastUrl = normalized;
                _lastInterceptMs = now;
                Paths.Log($"BrowserInterceptor ({proc}): captured {normalized}");

                // Optionally close the browser tab so audio doesn't play in both browser and FluxTube
                // The UI Automation scan above takes time. Ctrl+W goes to whatever is in front when it is sent, so it
                // is only sent if the same browser window is still in front and still shows the same address, and
                // no modifier is held (with Shift down it would be Ctrl+Shift+W: the whole browser window).
                if (AppSettings.Current.BrowserInterceptCloseTab)
                {
                    bool modifierHeld = (GetAsyncKeyState(0x10) | GetAsyncKeyState(0x12) | GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) < 0;
                    if (!modifierHeld && GetForegroundWindow() == fg
                        && string.Equals(TryReadBrowserYouTubeUrl(uia, condEdit, fg), url, StringComparison.Ordinal)
                        && GetForegroundWindow() == fg)
                    {
                        SendCtrlW();
                        Thread.Sleep(45);
                    }
                    else Paths.Log("BrowserInterceptor: tab left open (window or address changed, or a modifier key is held)");
                }

                // Bring FluxTube to the foreground and open the captured YouTube link!
                BringFluxTubeToFront();
                string captured = normalized;
                App.Post(() => Shell.HandleBrowserInterceptUrl(captured));
            }
        }
        catch (Exception ex)
        {
            Paths.Log($"BrowserInterceptor error: {ex.Message}");
        }
        finally
        {
            if (condEdit != null) ReleaseCom(condEdit);
            if (uia != null) ReleaseCom(uia);
            CoUninitialize();
        }
    }

    private static string? TryReadBrowserYouTubeUrl(void* uia, void* condEdit, nint hwnd)
    {
        void* rootElem = null;
        void* arr = null;
        try
        {
            var fnFromHwnd = (delegate* unmanaged[Stdcall]<void*, nint, void**, int>)((*(void***)uia)[6]);
            if (fnFromHwnd(uia, hwnd, &rootElem) != 0 || rootElem == null) return null;

            // FindAll(TreeScope_Descendants=4, condEdit, &arr)
            var fnFindAll = (delegate* unmanaged[Stdcall]<void*, int, void*, void**, int>)((*(void***)rootElem)[6]);
            if (fnFindAll(rootElem, 4, condEdit, &arr) != 0 || arr == null) return null;

            int count = 0;
            var fnLen = (delegate* unmanaged[Stdcall]<void*, int*, int>)((*(void***)arr)[3]);
            if (fnLen(arr, &count) != 0 || count <= 0) return null;
            if (count > 16) count = 16; // Address bar is always among the first Edit controls in browser chrome

            var fnGetElem = (delegate* unmanaged[Stdcall]<void*, int, void**, int>)((*(void***)arr)[4]);
            for (int i = 0; i < count; i++)
            {
                void* elem = null;
                void* valPat = null;
                nint bstr = 0;
                try
                {
                    if (fnGetElem(arr, i, &elem) != 0 || elem == null) continue;
                    // GetCurrentPattern(UIA_ValuePatternId=10002, &valPat)
                    var fnGetPat = (delegate* unmanaged[Stdcall]<void*, int, void**, int>)((*(void***)elem)[16]);
                    if (fnGetPat(elem, 10002, &valPat) != 0 || valPat == null) continue;

                    // IUIAutomationValuePattern::get_CurrentValue(&bstr)
                    var fnGetVal = (delegate* unmanaged[Stdcall]<void*, nint*, int>)((*(void***)valPat)[4]);
                    if (fnGetVal(valPat, &bstr) != 0 || bstr == 0) continue;

                    string? val = Marshal.PtrToStringBSTR(bstr)?.Trim();
                    if (string.IsNullOrEmpty(val) || val.Length > 2048 || val.Contains(' ')) continue;

                    if (RxYouTubeHost.IsMatch(val))
                        return val;
                }
                finally
                {
                    if (bstr != 0) SysFreeString(bstr);
                    if (valPat != null) ReleaseCom(valPat);
                    if (elem != null) ReleaseCom(elem);
                }
            }
            return null;
        }
        finally
        {
            if (arr != null) ReleaseCom(arr);
            if (rootElem != null) ReleaseCom(rootElem);
        }
    }

    private static string NormalizeUrl(string raw)
    {
        raw = raw.Trim();
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            raw = "https://" + raw;
        return raw;
    }

    private static void SendCtrlW()
    {
        Span<INPUT> inputs = stackalloc INPUT[4];
        inputs[0] = MakeKey(0x11 /* VK_CONTROL */, false);
        inputs[1] = MakeKey(0x57 /* 'W' */, false);
        inputs[2] = MakeKey(0x57 /* 'W' */, true);
        inputs[3] = MakeKey(0x11 /* VK_CONTROL */, true);
        fixed (INPUT* p = inputs)
            SendInput(4, p, sizeof(INPUT));
    }

    private static INPUT MakeKey(ushort vk, bool keyUp) => new()
    {
        type = 1, // INPUT_KEYBOARD
        ki = new KEYBDINPUT { wVk = vk, dwFlags = keyUp ? 0x0002u /* KEYEVENTF_KEYUP */ : 0u },
    };

    private static void BringFluxTubeToFront()
    {
        nint hwnd = App.Hwnd;
        if (hwnd == 0) return;
        if (W.IsIconic(hwnd)) W.ShowWindow(hwnd, 9 /* SW_RESTORE */);
        else W.ShowWindow(hwnd, 5 /* SW_SHOW */);

        nint fg = GetForegroundWindow();
        uint curTid = GetCurrentThreadId();
        uint fgTid = fg != 0 ? GetWindowThreadProcessId(fg, out _) : 0;
        if (fgTid != 0 && fgTid != curTid) AttachThreadInput(fgTid, curTid, true);
        W.SetForegroundWindow(hwnd);
        BringWindowToTop(hwnd);
        if (fgTid != 0 && fgTid != curTid) AttachThreadInput(fgTid, curTid, false);
    }

    private static string? GetProcessBaseName(uint pid, char* buf, int cap)
    {
        nint h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            uint len = (uint)cap;
            if (!QueryFullProcessImageNameW(h, 0, buf, ref len) || len == 0) return null;
            var span = new ReadOnlySpan<char>(buf, (int)len);
            int slash = span.LastIndexOf('\\');
            if (slash >= 0) span = span[(slash + 1)..];
            int dot = span.LastIndexOf('.');
            if (dot > 0) span = span[..dot];
            return span.ToString();
        }
        finally { CloseHandle(h); }
    }

    private static void ReleaseCom(void* ptr)
    {
        var fnRelease = (delegate* unmanaged[Stdcall]<void*, uint>)((*(void***)ptr)[2]);
        fnRelease(ptr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VariantI4
    {
        public ushort vt, wReserved1, wReserved2, wReserved3;
        public int lVal;
        public int pad1;
        public long pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out void* ppv);

    [LibraryImport("oleaut32.dll")]
    private static partial void SysFreeString(nint bstr);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    private static partial int GetWindowTextW(nint hWnd, char* lpString, int nMaxCount);

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint cInputs, INPUT* pInputs, int cbSize);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint hWnd);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);
}
