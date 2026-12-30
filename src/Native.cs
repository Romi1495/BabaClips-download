using System.Runtime.InteropServices;
using System.Text;

namespace BabaClips;

/// <summary>The handful of Win32 calls the tray needs. Using them directly avoids loading WinForms or WPF.</summary>
internal static class Native
{
    public const uint WM_DESTROY = 0x0002, WM_CLOSE = 0x0010, WM_COMMAND = 0x0111, WM_TIMER = 0x0113, WM_HOTKEY = 0x0312,
        WM_INPUT = 0x00FF, WM_RBUTTONUP = 0x0205, WM_LBUTTONUP = 0x0202, WM_ENDSESSION = 0x0016, WM_NULL = 0, WM_APP = 0x8000;
    public const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    public const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    public const uint NIIF_INFO = 1, NIIF_WARNING = 2, NIIF_NOSOUND = 0x10;
    public const uint MF_STRING = 0, MF_GRAYED = 1, MF_CHECKED = 8, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;
    public const uint TPM_RIGHTBUTTON = 2, TPM_RETURNCMD = 0x100;
    public const uint EVENT_SYSTEM_FOREGROUND = 3, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, STILL_ACTIVE = 259;
    public const uint MONITOR_DEFAULTTOPRIMARY = 1, MONITOR_DEFAULTTONEAREST = 2;

    public delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);
    public delegate void WinEventProc(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEX
    {
        public uint cbSize, style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATA
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassExW(ref WNDCLASSEX c);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32")] public static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] public static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] public static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] public static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32")] public static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] private static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint msg, uint action, nint result);
    public static void AllowFromAnyone(nint hwnd, uint msg) => ChangeWindowMessageFilterEx(hwnd, msg, 1 /* allow */, 0);
    [DllImport("user32")] public static extern void PostQuitMessage(int code);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint mods, uint vk);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32")] private static extern uint MapVirtualKeyExW(uint code, uint type, nint layout);

    /// <summary>Registers a hotkey by the code its key has in the layout of the window in front.</summary>
    public static bool RegisterHotKey(nint hwnd, int id, Hotkey hotkey, uint extraModifiers = 0)
    {
        const uint scanCodeToKey = 3;
        var key = hotkey.Key;
        if (hotkey.ScanCode != 0)
        {
            var layout = GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), out _));
            if (MapVirtualKeyExW(hotkey.ScanCode, scanCodeToKey, layout) is not 0 and var local) key = local;
        }
        return RegisterHotKey(hwnd, id, hotkey.Modifiers | extraModifiers, key);
    }

    [DllImport("user32")] public static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32")] public static extern nint SetTimer(nint hwnd, nint id, uint ms, nint proc);
    [DllImport("user32")] public static extern bool KillTimer(nint hwnd, nint id);
    [DllImport("user32")] public static extern nint SetWinEventHook(uint min, uint max, nint mod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32")] public static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] public static extern nint GetForegroundWindow();
    [DllImport("user32")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] public static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32")] public static extern bool SetMenuDefaultItem(nint menu, uint item, uint byPosition);
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] public static extern bool AllowSetForegroundWindow(int pid);

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public uint Size; public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, MoreSize; public nint More, Input, Output, Error;
    }

    [DllImport("kernel32")] private static extern void GetStartupInfoW(out STARTUPINFO info);

    /// <summary>The .lnk file that started this program, or null if it wasn't started by one.</summary>
    public static string? StartedByShortcut()
    {
        GetStartupInfoW(out var info);
        return (info.Flags & 0x800 /* the title is a shortcut's path */) != 0 ? Marshal.PtrToStringUni(info.Title) : null;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern nint FindWindowW(string cls, string? title);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(nint hwnd, StringBuilder s, int max);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(nint hwnd, StringBuilder s, int max);
    [DllImport("user32")] public static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32")] public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);
    [DllImport("user32")] public static extern nint CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32")] public static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32")] public static extern bool DestroyMenu(nint menu);
    [DllImport("user32")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32")] public static extern int GetSystemMetrics(int index);
    [DllImport("user32", SetLastError = true)] private static extern nint CreateIconFromResourceEx(byte[] picture, uint size, bool icon, uint version, int width, int height, uint flags);
    [DllImport("shell32", CharSet = CharSet.Unicode)] public static extern bool Shell_NotifyIconW(uint msg, ref NOTIFYICONDATA data);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? name);
    [DllImport("kernel32", SetLastError = true)] public static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32")] public static extern bool GetExitCodeProcess(nint process, out uint code);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32")] public static extern bool CloseHandle(nint handle);

    // ---- raw keyboard input ----

    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public nint Target; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARDINPUT
    {
        public uint Type, Size; public nint Device, WParam;                  // RAWINPUTHEADER
        public ushort MakeCode, Flags, Reserved, VKey; public uint Message, Extra; // RAWKEYBOARD
        private readonly ulong _room0, _room1;                              // the union's mouse member is larger
    }

    [DllImport("user32", SetLastError = true)] private static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE device, uint count, uint size);
    [DllImport("user32")] private static extern uint GetRawInputData(nint input, uint command, out RAWKEYBOARDINPUT data, ref uint size, uint headerSize);
    [DllImport("user32")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] public static extern short GetKeyState(int key);

    /// <summary>
    /// Has Windows send this window a WM_INPUT for every key press, even while a game is in front.
    /// It's a notification, not a hook: nothing is loaded into the game and no key is held up.
    /// </summary>
    public static bool ListenToKeyboard(nint hwnd, bool listen)
    {
        const uint inputSink = 0x100, remove = 0x1;
        var device = new RAWINPUTDEVICE { UsagePage = 1, Usage = 6 /* keyboard */, Flags = listen ? inputSink : remove, Target = listen ? hwnd : 0 };
        return RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    /// <summary>The scan code is 0 for keys that share theirs with another, such as the number pad's slash.</summary>
    public static (uint Key, uint ScanCode, bool Down)? ReadKey(nint input)
    {
        const uint ridInput = 0x10000003, keyboard = 1;
        const ushort up = 1, extended = 2;
        var size = (uint)Marshal.SizeOf<RAWKEYBOARDINPUT>();
        var header = (uint)(8 + 2 * nint.Size);
        if (GetRawInputData(input, ridInput, out var data, ref size, header) == uint.MaxValue || data.Type != keyboard || data.VKey is 0 or 0xFF) return null;

        // Raw input names the number pad by its other half (Home, Up...). Undo that when Num Lock is on.
        uint key = data.VKey;
        if ((data.Flags & extended) == 0 && (GetKeyState(0x90) & 1) != 0)
            key = key switch
            {
                0x2D => 0x60, 0x23 => 0x61, 0x28 => 0x62, 0x22 => 0x63, 0x25 => 0x64, 0x0C => 0x65,
                0x27 => 0x66, 0x24 => 0x67, 0x26 => 0x68, 0x21 => 0x69, 0x2E => 0x6E, _ => key,
            };
        return (key, (data.Flags & extended) == 0 ? data.MakeCode : 0u, (data.Flags & up) == 0);
    }

    public delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("user32")] public static extern bool EnumWindows(EnumProc proc, nint param);
    [DllImport("user32")] public static extern bool IsWindowVisible(nint hwnd);

    /// <summary>Programs with a window you can see, for picking a game that's open.</summary>
    public static SortedSet<string> OpenPrograms()
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd) && WindowText(hwnd).Length > 0)
            {
                GetWindowThreadProcessId(hwnd, out var pid);
                if (ProcessExe(pid) is { } exe) found.Add(exe);
            }
            return true;
        }, 0);
        return found;
    }

    /// <summary>
    /// The clip window, or 0. It's ours, or Edge's on a PC without WebView2. Other programs built on Chromium
    /// share Edge's window class.
    /// </summary>
    public static nint FindClipWindow()
    {
        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || WindowText(hwnd) != "BabaClips") return true;
            if (ClassName(hwnd) != ClipWindow.Class)
            {
                if (ClassName(hwnd) != "Chrome_WidgetWin_1") return true;
                GetWindowThreadProcessId(hwnd, out var pid);
                if (!"msedge.exe".Equals(ProcessExe(pid), StringComparison.OrdinalIgnoreCase)) return true;
            }
            found = hwnd;
            return false;
        }, 0);
        return found;
    }

    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(nint token, int kind, out uint value, uint size, out uint needed);

    /// <summary>
    /// Whether a program runs as administrator while we don't, so Windows keeps its key presses from us. We may not look
    /// into such a program, and that refusal is the usual sign.
    /// </summary>
    public static bool RunsAboveUs(uint pid)
    {
        const uint query = 0x8;
        const int elevation = 20, accessDenied = 5;
        if (Environment.IsPrivilegedProcess) return false;
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == 0) return false;
        try
        {
            if (!OpenProcessToken(process, query, out var token)) return Marshal.GetLastWin32Error() == accessDenied;
            try { return GetTokenInformation(token, elevation, out var elevated, 4, out _) && elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    public static string? ProcessExe(uint pid) => Path.GetFileName(ProcessPath(pid));

    public static string? ProcessPath(uint pid)
    {
        // The limited right is granted even for games protected by kernel anti-cheat.
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == 0) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    public static bool ProcessAlive(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == 0) return false;
        try { return GetExitCodeProcess(h, out var code) && code == STILL_ACTIVE; }
        finally { CloseHandle(h); }
    }

    public static string WindowText(nint hwnd)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassName(nint hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static (int Width, int Height) MonitorSize(nint hwnd, uint fallback)
    {
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(MonitorFromWindow(hwnd, fallback), ref info)) return (1920, 1080);
        return (info.rcMonitor.Right - info.rcMonitor.Left, info.rcMonitor.Bottom - info.rcMonitor.Top);
    }

    /// <summary>
    /// Loads a file from icons/ at the size it's shown, so Windows doesn't have to scale it. The tray's files
    /// hold every size up to 300% display scale.
    /// </summary>
    public static nint LoadIcon(string name, int wanted)
    {
        using var resource = typeof(Native).Assembly.GetManifestResourceStream($"icons.{name}.ico")!;
        var file = new byte[resource.Length];
        resource.ReadExactly(file);

        // An .ico is a 6-byte header, a 16-byte entry per picture (width first, length at 8, offset at 12), then the pictures.
        var entry = 6;
        for (var i = 1; i < BitConverter.ToUInt16(file, 4) && file[entry] is > 0 and var width && width < wanted; i++) entry += 16; // smallest first
        var picture = file.AsSpan(BitConverter.ToInt32(file, entry + 12), BitConverter.ToInt32(file, entry + 8)).ToArray();

        var icon = CreateIconFromResourceEx(picture, (uint)picture.Length, true, 0x30000 /* the only version there is */, wanted, wanted, 0);
        return icon != 0 ? icon : throw new InvalidOperationException($"The {name} icon didn't load ({Marshal.GetLastWin32Error()})");
    }
}
