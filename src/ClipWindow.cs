using System.ComponentModel;
using System.Runtime.InteropServices;
using static BabaClips.Native;

namespace BabaClips;

/// <summary>
/// The window the clips are shown in: a plain Win32 window filled by WebView2, the part of Edge that
/// Windows has for other programs. Windows draws no title bar, so the page draws its own and sends
/// "minimize", "maximize", "close", "resize ...", "fill screen" and "leave screen" here.
///
/// It's still an ordinary resizable window to Windows, so snapping, the taskbar and Alt+F4 work by
/// themselves. Dragging and double-clicking the bar are handled by WebView2, for whatever the page marks with
/// "app-region: drag".
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ClipWindow
{
    public const string Class = "BabaClipsWindow";
    private const uint Background = 0x242933; // --shelf in app.css, so there's no flash before the page shows
    private const uint Border = 0x3b4252;     // --panel

    private static readonly string PlaceFile = Path.Combine(Settings.DataFolder, "window.txt");
    private static readonly WndProc Procedure = (hwnd, msg, w, l) => _current!.OnMessage(hwnd, msg, w, l);
    [ThreadStatic] private static ClipWindow? _current; // each window has its own thread

    private readonly string _url;
    private nint _hwnd;
    private WebView2.IController? _controller;
    private WebView2.IView? _view;
    private bool _maximized, _closed, _full;
    private WINDOWPLACEMENT _before; // where it was before it filled the screen
    private Exception? _problem;

    private ClipWindow(string url) => _url = url;

    /// <summary>Opens a window on a thread of its own. <paramref name="failed"/> runs if this PC can't show it.</summary>
    public static void Open(string url, Action failed)
    {
        var thread = new Thread(() =>
        {
            var window = _current = new ClipWindow(url);
            try { window.Run(); }
            catch (Exception ex) { window._problem = ex; }
            if (window._problem is null) return;
            try { File.WriteAllText(Path.Combine(Settings.DataFolder, "window-error.log"), window._problem.ToString()); }
            catch (IOException) { }
            failed();
        });
        thread.SetApartmentState(ApartmentState.STA); // WebView2 requires it
        thread.IsBackground = true;
        thread.Start();
    }

    private void Run()
    {
        var cls = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Procedure,
            hInstance = GetModuleHandleW(null),
            hCursor = LoadCursorW(0, 32512 /* arrow */),
            hbrBackground = CreateSolidBrush(Bgr(Background)),
            hIcon = LoadIcon("app", GetSystemMetrics(11)),
            hIconSm = LoadIcon("app", GetSystemMetrics(49)),
            lpszClassName = Class,
        };
        const int alreadyExists = 1410; // from an earlier window
        if (RegisterClassExW(ref cls) == 0 && Marshal.GetLastWin32Error() is var error and not alreadyExists) throw new Win32Exception(error);

        const uint overlappedWindow = 0x00CF0000, clipChildren = 0x02000000;
        _hwnd = CreateWindowExW(0, Class, "BabaClips", overlappedWindow | clipChildren, 0, 0, 0, 0, 0, 0, cls.hInstance, 0);
        if (_hwnd == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

        // Both only exist on Windows 11. Elsewhere they do nothing.
        int border = (int)Bgr(Border), dark = 1;
        DwmSetWindowAttribute(_hwnd, 34 /* border colour */, ref border, 4);
        DwmSetWindowAttribute(_hwnd, 20 /* dark system menu */, ref dark, 4);

        // Windows works out the frame while the window is made. Ask again, now that we answer.
        SetWindowPos(_hwnd, 0, 0, 0, 0, 0, 0x37 /* same place, size and order, frame changed */);

        try
        {
            WebView2.CreateCoreWebView2EnvironmentWithOptions(null, Path.Combine(Settings.DataFolder, "webview"), 0,
                new WebView2.OnEnvironment((result, environment) => Try(() =>
                {
                    Marshal.ThrowExceptionForHR(result);
                    if (!_closed) environment!.CreateCoreWebView2Controller(_hwnd, new WebView2.OnController((r, controller) => Try(() => Fill(r, controller))));
                })));
        }
        catch (Exception ex) // most likely this PC has no WebView2
        {
            _problem = ex;
            DestroyWindow(_hwnd);
            return;
        }
        ShowAtLastPlace();
        SetForegroundWindow(_hwnd);

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private void Fill(int result, WebView2.IController? controller)
    {
        if (_closed) { controller?.Close(); return; }
        Marshal.ThrowExceptionForHR(result);
        _controller = controller!;
        _controller.PutDefaultBackgroundColor(new WebView2.Color { A = 255, R = (byte)(Background >> 16 & 0xFF), G = (byte)(Background >> 8 & 0xFF), B = (byte)(Background & 0xFF) });
        _view = _controller.GetCoreWebView2();
        var settings = _view.GetSettings();
        settings.PutIsStatusBarEnabled(false);
        settings.PutIsNonClientRegionSupportEnabled(true); // "app-region: drag"
        _view.AddWebMessageReceived(new WebView2.OnMessage(Command));
        _view.AddProcessFailed(new WebView2.OnFailure(kind =>
        {
            // Without its page the window has no buttons, so don't leave an empty one behind.
            if (kind == 0 /* browser */) PostMessageW(_hwnd, WM_CLOSE, 0, 0);
            if (kind == 1 /* page */) _view.Reload();
        }));
        FitPage();
        _view.Navigate(_url);
        _controller.MoveFocus(0);
    }

    /// <summary>For WebView2's callbacks: closes the window on a problem, which then opens Edge instead.</summary>
    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            _problem = ex;
            if (!_closed) DestroyWindow(_hwnd);
        }
    }

    // ---- the page's own bar ----------------------------------------------

    private void Command(string command)
    {
        const uint sysCommand = 0x0112, leftDownOnFrame = 0x00A1;
        const int minimize = 0xF020, maximize = 0xF030, restore = 0xF120, top = 12, topLeft = 13, topRight = 14;
        switch (command)
        {
            case "ready": TellPage(); break;
            case "minimize": PostMessageW(_hwnd, sysCommand, minimize, 0); break;
            case "maximize": PostMessageW(_hwnd, sysCommand, _maximized ? restore : maximize, 0); break;
            case "fill screen": FillScreen(true); break;
            case "leave screen": FillScreen(false); break;
            case "close": PostMessageW(_hwnd, WM_CLOSE, 0, 0); break;
            case "resize top" or "resize left" or "resize right":
                // Hand the drag over to Windows, unless the button is up again by now.
                if (GetAsyncKeyState(1) >= 0 && GetAsyncKeyState(2) >= 0) break; // which one depends on the mouse settings
                GetCursorPos(out var at);
                ReleaseCapture();
                PostMessageW(_hwnd, leftDownOnFrame, command switch { "resize left" => topLeft, "resize right" => topRight, _ => top }, (nint)(at.Y << 16 | at.X & 0xFFFF));
                break;
        }
    }

    /// <summary>For the player's fullscreen: the window loses its frame and covers the taskbar too.</summary>
    private void FillScreen(bool fill)
    {
        const int style = -16;
        const nint frame = 0x00CF0000, maximized = 0x01000000; // off as well, or Windows wouldn't maximize it again after
        if (fill == _full) return;
        if (fill)
        {
            _before = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(_hwnd, ref _before)) return;
            _full = true;
            SetWindowLongPtrW(_hwnd, style, GetWindowLongPtrW(_hwnd, style) & ~(frame | maximized));
            CoverScreen();
        }
        else
        {
            _full = false;
            SetWindowLongPtrW(_hwnd, style, GetWindowLongPtrW(_hwnd, style) | frame);
            SetWindowPlacement(_hwnd, ref _before);
            SetWindowPos(_hwnd, 0, 0, 0, 0, 0, 0x37 /* same place, size and order, frame changed */);
        }
    }

    private void CoverScreen()
    {
        var screen = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(MonitorFromWindow(_hwnd, MONITOR_DEFAULTTONEAREST), ref screen);
        var r = screen.rcMonitor;
        SetWindowPos(_hwnd, 0, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, 0x20 /* on top, frame changed */);
    }

    private void TellPage() => _view?.PostWebMessageAsString(_maximized ? "maximized" : "restored");

    // ---- the window ------------------------------------------------------

    private nint OnMessage(nint hwnd, uint msg, nint w, nint l)
    {
        const uint move = 0x0003, size = 0x0005, setFocus = 0x0007, minMaxInfo = 0x0024, frameSize = 0x0083, dpiChanged = 0x02E0;
        switch (msg)
        {
            case frameSize when _full: return 0; // the page gets all of it

            case frameSize:
                // Windows takes the frame off all four sides. Give the top back, which removes the title bar but
                // leaves the invisible edges you resize by. A maximized window hangs over the screen by its frame.
                var before = Marshal.PtrToStructure<RECT>(l);
                DefWindowProcW(hwnd, msg, w, l);
                var inside = Marshal.PtrToStructure<RECT>(l);
                inside.Top = before.Top;
                if (IsZoomed(hwnd))
                {
                    var dpi = GetDpiForWindow(hwnd);
                    inside.Top += GetSystemMetricsForDpi(33 /* frame */, dpi) + GetSystemMetricsForDpi(92 /* padding */, dpi);
                    if (TaskbarHides()) inside.Bottom -= 1; // or it wouldn't notice the mouse at the edge
                }
                Marshal.StructureToPtr(inside, l, false);
                return 0;

            case minMaxInfo: // the smallest size is the fourth of its five points
                var scale = GetDpiForWindow(hwnd) / 96.0;
                Marshal.StructureToPtr(new POINT { X = (int)(560 * scale), Y = (int)(420 * scale) }, l + 3 * Marshal.SizeOf<POINT>(), false);
                return 0;

            case size:
                const int minimized = 1, maximized = 2;
                _controller?.PutIsVisible(w != minimized); // costs nothing while you can't see it
                if (w == minimized) return 0;
                FitPage();
                if (_full) return 0;
                _maximized = w == maximized;
                TellPage();
                return 0;

            case move:
                _controller?.NotifyParentWindowPositionChanged();
                return 0;

            case setFocus:
                _controller?.MoveFocus(0);
                return 0;

            case dpiChanged when _full:
                CoverScreen();
                return 0;

            case dpiChanged: // on another screen
                var place = Marshal.PtrToStructure<RECT>(l);
                SetWindowPos(hwnd, 0, place.Left, place.Top, place.Right - place.Left, place.Bottom - place.Top, 0x14 /* same order, don't activate */);
                return 0;

            case WM_DESTROY:
                _closed = true;
                if (_problem is null) SavePlace();
                _controller?.Close();
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    private void FitPage()
    {
        GetClientRect(_hwnd, out var inside);
        _controller?.PutBounds(inside);
    }

    private static bool TaskbarHides()
    {
        var data = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
        return (SHAppBarMessage(4 /* get state */, ref data) & 1) != 0;
    }

    private void ShowAtLastPlace()
    {
        var place = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>(), showCmd = 1 };
        try
        {
            var saved = File.ReadAllText(PlaceFile).Split(' ').Select(int.Parse).ToArray();
            place.rcNormalPosition = new RECT { Left = saved[0], Top = saved[1], Right = saved[2], Bottom = saved[3] };
            if (saved[4] == 1) place.showCmd = 3; // maximized
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException or IndexOutOfRangeException)
        {
            // The first time: in the middle of the main screen.
            var screen = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfoW(MonitorFromWindow(0, MONITOR_DEFAULTTOPRIMARY), ref screen);
            var (room, scale) = (screen.rcWork, GetDpiForSystem() / 96.0);
            int width = Math.Min((int)(1240 * scale), room.Right - room.Left), height = Math.Min((int)(820 * scale), room.Bottom - room.Top);
            int left = (room.Right - room.Left - width) / 2, top = (room.Bottom - room.Top - height) / 2; // counted from the corner of the work area
            place.rcNormalPosition = new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
        }
        SetWindowPlacement(_hwnd, ref place); // moves it back if that screen is gone
    }

    private void SavePlace()
    {
        var place = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (_full) place = _before;
        else if (!GetWindowPlacement(_hwnd, ref place)) return;
        var r = place.rcNormalPosition;
        try { File.WriteAllText(PlaceFile, $"{r.Left} {r.Top} {r.Right} {r.Bottom} {(_maximized ? 1 : 0)}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // it opens in its old place next time
    }

    private static uint Bgr(uint rgb) => (rgb & 0xFF) << 16 | rgb & 0xFF00 | rgb >> 16; // the order Windows uses

    // ---- Windows calls only this window needs ----------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT { public uint length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }
    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA { public uint cbSize; public nint hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public nint lParam; }

    [DllImport("user32")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32")] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool SetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT place);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT place);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out RECT inside);
    [DllImport("user32")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
    [DllImport("user32")] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] private static extern uint GetDpiForSystem();
    [DllImport("user32")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("gdi32")] private static extern nint CreateSolidBrush(uint colour);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("shell32")] private static extern nuint SHAppBarMessage(uint message, ref APPBARDATA data);
}
