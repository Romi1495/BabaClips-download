using System.ComponentModel;
using System.Runtime.InteropServices;
using static BabaClips.Native;

namespace BabaClips;

/// <summary>What's on the dot at the cat's corner: a tick or a clapperboard on green, a cross on red, or a bookmark on purple.</summary>
internal enum Mark { Done, Clip, Failed, Recording }

/// <summary>
/// The small card that says a clip was saved, or wasn't, and that capture has started. It's an ordinary window on
/// top of the game: nothing goes into the game, it can't take focus, and clicks go through it. It exists only
/// while you can see it.
/// Lives on the tray's thread.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class Popup
{
    private const string WindowClass = "BabaClipsPopup";
    private const nint Timer = 1;
    private const int SlideMs = 200, FrameMs = 15;

    // Nord, as in src/ui/app.css: --room, --edge, --ink, --soft, --on, --live and the bookmarks' purple.
    private const uint Card = 0x2E3440, Edge = 0x4C566A, Ink = 0xECEFF4, Soft = 0xD8DEE9, Good = 0xA3BE8C, Bad = 0xBF616A, Purple = 0xB48EAD;

    private readonly WndProc _wndProc; // held in a field so the GC doesn't collect what Windows calls
    private bool _registered;
    private nint _hwnd, _dc, _bitmap, _oldBitmap;
    private SIZE _size;
    private POINT _at;  // where it rests
    private int _slide, _margin; // how far to the left of that it comes from, and how far that is from the monitor's edge
    private long _shownAt;
    private int _holdMs;
    private bool _still; // Windows' animations are off, so it appears and goes without a slide

    public Popup() => _wndProc = OnMessage;

    /// <summary>
    /// Shows the card at the top left of the monitor that <paramref name="over"/> is on, in place of an earlier one.
    /// Without <paramref name="text"/> it has one line.
    /// False if Windows wouldn't, or if it can't be kept out of a recording of the whole screen.
    /// </summary>
    public bool Show(Mark mark, string title, string text, nint over, bool hideFromCapture, int holdMs)
    {
        Close();
        try
        {
            var instance = GetModuleHandleW(null);
            if (!_registered)
            {
                var cls = new WNDCLASSEX { cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = _wndProc, hInstance = instance, lpszClassName = WindowClass };
                if (RegisterClassExW(ref cls) == 0) throw new Win32Exception();
                _registered = true;
            }

            var monitor = MonitorFromWindow(over, MONITOR_DEFAULTTOPRIMARY);
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(monitor, ref info)) throw new Win32Exception();
            var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96f : 1f;

            const uint topmost = 0x8, clickThrough = 0x20, noTaskbar = 0x80, layered = 0x80000, noActivate = 0x8000000, popup = 0x80000000;
            _hwnd = CreateWindowExW(topmost | clickThrough | noTaskbar | layered | noActivate, WindowClass, "", popup, 0, 0, 0, 0, 0, 0, instance, 0);
            if (_hwnd == 0) throw new Win32Exception();

            // Only when recording the screen. A recording of the game's window doesn't have other windows in it, and
            // windows that hide from capture are something cheats do too, so don't do it over a game.
            if (hideFromCapture && !SetWindowDisplayAffinity(_hwnd, 0x11 /* exclude from capture */)) throw new Win32Exception();

            Draw(mark, title, text, scale);
            _margin = (int)(12 * scale);
            _at = new POINT { X = info.rcMonitor.Left + _margin, Y = info.rcMonitor.Top + _margin };
            _slide = (int)(48 * scale);
            _still = SystemParametersInfoW(0x1042 /* client area animation */, 0, out var animate, 0) && !animate;
            _holdMs = holdMs;
            _shownAt = Environment.TickCount64;
            if (!Paint(_still ? 1 : 0)) throw new Win32Exception();

            const uint noSize = 1, noMove = 2, noActivating = 0x10, show = 0x40;
            SetWindowPos(_hwnd, -1 /* topmost */, 0, 0, 0, 0, noSize | noMove | noActivating | show);
            SetTimer(_hwnd, Timer, _still ? (uint)_holdMs : FrameMs, 0);
            return true;
        }
        catch (Win32Exception)
        {
            Close();
            return false;
        }
    }

    public void Close()
    {
        if (_hwnd != 0) DestroyWindow(_hwnd); // its timer goes with it
        if (_dc != 0)
        {
            SelectObject(_dc, _oldBitmap);
            DeleteObject(_bitmap);
            DeleteDC(_dc);
        }
        _hwnd = _dc = _bitmap = 0;
    }

    private nint OnMessage(nint hwnd, uint msg, nint w, nint l)
    {
        if (msg != WM_TIMER || hwnd != _hwnd) return DefWindowProcW(hwnd, msg, w, l);

        var age = Environment.TickCount64 - _shownAt;
        var left = SlideMs + _holdMs + SlideMs - age;
        if (_still || left <= 0) Close();
        else if (age < SlideMs) Paint(age / (float)SlideMs);
        else if (left > SlideMs)
        {
            Paint(1);
            SetTimer(_hwnd, Timer, (uint)(left - SlideMs), 0); // sleep until it's time to go
        }
        else
        {
            Paint(left / (float)SlideMs);
            SetTimer(_hwnd, Timer, FrameMs, 0);
        }
        return 0;
    }

    /// <summary>
    /// Hands Windows the finished picture, which is only drawn once. It stays in graphics memory, so nothing happens while it's still.
    /// </summary>
    /// <param name="shown">From 0, still to the left and invisible, to 1, in its place.</param>
    private unsafe bool Paint(float shown)
    {
        var away = (1 - shown) * (1 - shown) * (1 - shown); // fast at the edge, and gentle where it stops
        // What would stick out past the monitor is cut off, or it would show on one to the left.
        var offset = (int)MathF.Round(_slide * away);
        var hidden = Math.Max(offset - _margin, 0);
        var (position, from) = (new POINT { X = _at.X - offset + hidden, Y = _at.Y }, new POINT { X = hidden });
        var size = _size with { Width = _size.Width - hidden };
        var blend = new BLENDFUNCTION { Opacity = (byte)(255 * (1 - away)), Format = 1 /* the pixels have their own transparency */ };
        return UpdateLayeredWindow(_hwnd, 0, &position, &size, _dc, &from, 0, &blend, 2 /* use blend */);
    }

    // ---- the picture -----------------------------------------------------

    /// <summary>GDI draws the cat and the text on a solid card. The round shapes and the shadow are ours, as GDI has no smooth edges.</summary>
    private unsafe void Draw(Mark mark, string title, string text, float scale)
    {
        int Px(float size) => (int)MathF.Round(size * scale);
        var icon = new[] { 40, 48, 64, 128 }.MinBy(size => MathF.Abs(size - 40 * scale)); // sizes in app.ico, as GDI scales photos badly
        var (shadow, pad, gap) = (Px(14), Px(12), Px(14));

        _dc = CreateCompatibleDC(0);
        var bold = CreateFontW(-Px(16), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4 /* smooth, without colour fringes */, 0, "Segoe UI");
        var regular = CreateFontW(-Px(13), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
        var before = SelectObject(_dc, bold);
        try
        {
            const uint oneLine = 0x20, plain = 0x800 /* & is just & */, dots = 0x8000, measure = 0x400;
            RECT first = default, second = default;
            DrawTextW(_dc, title, -1, ref first, oneLine | plain | measure);
            SelectObject(_dc, regular);
            if (text.Length > 0) DrawTextW(_dc, text, -1, ref second, oneLine | plain | measure);

            var words = Math.Clamp(Math.Max(first.Right, second.Right), Px(130), Px(340));
            var (width, height) = (pad + icon + gap + words + Px(18), pad + icon + pad);
            _size = new SIZE { Width = width + 2 * shadow, Height = height + 2 * shadow };

            var header = new BITMAPINFOHEADER { Size = 40, Width = _size.Width, Height = -_size.Height /* top row first */, Planes = 1, BitCount = 32 };
            _bitmap = CreateDIBSection(_dc, ref header, 0, out var bits, 0, 0);
            if (_bitmap == 0) throw new Win32Exception();
            _oldBitmap = SelectObject(_dc, _bitmap);
            var pixels = new Span<uint>((void*)bits, _size.Width * _size.Height);
            pixels.Fill(Card);

            var (iconX, iconY) = (shadow + pad, shadow + pad);
            var cat = LoadIcon("app", icon);
            DrawIconEx(_dc, iconX, iconY, cat, icon, icon, 0, 0, 3);
            DestroyIcon(cat);

            var textX = iconX + icon + gap;
            var top = shadow + (height - first.Bottom - second.Bottom) / 2;
            SetBkMode(_dc, 1 /* transparent */);
            var area = new RECT { Left = textX, Top = top, Right = textX + words, Bottom = top + first.Bottom };
            SelectObject(_dc, bold);
            SetTextColor(_dc, Swap(Ink));
            DrawTextW(_dc, title, -1, ref area, oneLine | plain | dots);
            (area.Top, area.Bottom) = (area.Bottom, area.Bottom + second.Bottom);
            SelectObject(_dc, regular);
            SetTextColor(_dc, Swap(Soft));
            if (text.Length > 0) DrawTextW(_dc, text, -1, ref area, oneLine | plain | dots);
            GdiFlush();

            // Each shape is a distance to its edge, which gives smooth edges at any scale: the mark on
            // a dot at the cat's corner, then the card's outline, its round corners and the shadow.
            var badge = (mark is Mark.Clip or Mark.Recording ? 11 : 9.5f) * scale; // these two have more detail
            var (disc, sign) = mark switch { Mark.Failed => (Bad, Ink), Mark.Recording => (Purple, Card), _ => (Good, Card) };
            var (dotX, dotY) = (iconX + icon - 3 * scale, iconY + icon - 3 * scale);
            var (halfWidth, halfHeight, corner) = (width / 2f, height / 2f, 10 * scale);
            for (var y = 0; y < _size.Height; y++)
                for (var x = 0; x < _size.Width; x++)
                {
                    ref var pixel = ref pixels[y * _size.Width + x];
                    var colour = pixel & 0xFFFFFF;

                    float dx = x + .5f - dotX, dy = y + .5f - dotY;
                    var fromDot = MathF.Sqrt(dx * dx + dy * dy) - badge;
                    if (fromDot < 3 * scale)
                    {
                        colour = Mix(colour, Card, Cover(fromDot - 2 * scale)); // a gap, so it stands out from the fur
                        colour = Mix(colour, disc, Cover(fromDot));
                        var (u, v) = (dx / scale, dy / scale);
                        var shape = mark switch
                        {
                            Mark.Done => Math.Min(Line(u, v, -4f, .3f, -1.2f, 3.1f), Line(u, v, -1.2f, 3.1f, 4.2f, -2.9f)) - 1,
                            Mark.Clip => Clapperboard(u, v),
                            Mark.Failed => Math.Min(Line(u, v, -3f, -3f, 3f, 3f), Line(u, v, 3f, -3f, -3f, 3f)) - 1,
                            // A ribbon, with a notch cut out of its lower end.
                            _ => Math.Max(Rounded(u, v - 1.1f, 3.8f, 7.1f, 1.2f), .765f * (v - 3 - .842f * MathF.Abs(u))),
                        };
                        colour = Mix(colour, sign, Cover(shape * scale));
                    }

                    var edge = Rounded(x + .5f - shadow - halfWidth, y + .5f - shadow - halfHeight, halfWidth, halfHeight, corner);
                    colour = Mix(colour, Edge, Cover(MathF.Abs(edge + .5f * scale) - .5f * scale));

                    var inside = Cover(edge);
                    var far = Math.Clamp(Rounded(x + .5f - shadow - halfWidth, y + .5f - shadow - halfHeight - 3 * scale, halfWidth, halfHeight, corner) / (shadow - 3 * scale), 0, 1);
                    var dark = .4f * (1 - far) * (1 - far);
                    var alpha = inside + (1 - inside) * dark;
                    // Windows wants colours already multiplied by their opacity. The shadow is black, so it adds none.
                    pixel = (uint)MathF.Round(alpha * 255) << 24 | Mix(0, colour, inside);
                }
        }
        finally
        {
            SelectObject(_dc, before);
            DeleteObject(bold);
            DeleteObject(regular);
        }
    }

    /// <summary>How much of a pixel is inside a shape whose edge is this far away. Negative is inside.</summary>
    private static float Cover(float distance) => Math.Clamp(.5f - distance, 0, 1);

    private static float Rounded(float x, float y, float halfWidth, float halfHeight, float corner)
    {
        var (dx, dy) = (MathF.Abs(x) - halfWidth + corner, MathF.Abs(y) - halfHeight + corner);
        var outside = MathF.Sqrt(MathF.Max(dx, 0) * MathF.Max(dx, 0) + MathF.Max(dy, 0) * MathF.Max(dy, 0));
        return outside + MathF.Min(MathF.Max(dx, dy), 0) - corner;
    }

    private static float Line(float x, float y, float fromX, float fromY, float toX, float toY)
    {
        var (dx, dy) = (toX - fromX, toY - fromY);
        var along = Math.Clamp(((x - fromX) * dx + (y - fromY) * dy) / (dx * dx + dy * dy), 0, 1);
        var (offX, offY) = (x - fromX - along * dx, y - fromY - along * dy);
        return MathF.Sqrt(offX * offX + offY * offY);
    }

    /// <summary>The slate, and above it the striped arm, which is hinged at the left and a little open.</summary>
    private static float Clapperboard(float x, float y)
    {
        var slate = Rounded(x, y - 2.4f, 6, 3.6f, 1.1f);
        var (sin, cos) = MathF.SinCos(-14 * MathF.PI / 180);
        var (along, up) = ((x + 6) * cos + (y + 1.9f) * sin, (y + 1.9f) * cos - (x + 6) * sin);
        var arm = Math.Max(MathF.Abs(along - 6) - 6, MathF.Abs(up + 1.5f) - 1.5f);
        var stripe = MathF.Abs((along + .43f * (up + 3) + 4) % 4 - 2.85f) - .85f;
        return Math.Min(slate, Math.Max(arm, -stripe));
    }

    private static uint Mix(uint from, uint to, float amount)
    {
        if (amount <= 0) return from;
        uint Channel(int shift) => (uint)MathF.Round((from >> shift & 255) * (1 - amount) + (to >> shift & 255) * amount) << shift;
        return Channel(16) | Channel(8) | Channel(0);
    }

    /// <summary>GDI's text colours have red and blue the other way around.</summary>
    private static uint Swap(uint c) => (c & 0xFF) << 16 | c & 0xFF00 | c >> 16;

    // ---- Windows ---------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte Op, Flags, Opacity, Format; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage; public int XPerMeter, YPerMeter; public uint Used, Important; }

    [DllImport("user32", SetLastError = true)] private static extern unsafe bool UpdateLayeredWindow(nint hwnd, nint screen, POINT* at, SIZE* size, nint source, POINT* from, uint key, BLENDFUNCTION* blend, uint flags);
    [DllImport("user32", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool SystemParametersInfoW(uint action, uint param, [MarshalAs(UnmanagedType.Bool)] out bool value, uint save);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int DrawTextW(nint dc, string text, int length, ref RECT area, uint format);
    [DllImport("user32")] private static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint frame, nint brush, uint flags);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint thing);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint thing);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32")] private static extern uint SetTextColor(nint dc, uint colour);
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint output, uint clip, uint quality, uint pitch, string face);
}

/// <summary>
/// The two sounds from sounds/. They play in the tray's process. Recordings take sound from the game's process
/// and the voice chat's only, so these aren't in them. The tray doesn't play them while every sound is recorded.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class Sounds
{
    private static readonly Dictionary<string, nint> Loaded = [];

    public static void Play(bool saved)
    {
        const uint async = 1, noDefault = 2, memory = 4;
        PlaySoundW(Load(saved ? "saved" : "failed"), 0, async | noDefault | memory);
    }

    /// <summary>Windows reads the sound while it plays, so it has to stay in one place.</summary>
    private static nint Load(string name)
    {
        if (Loaded.TryGetValue(name, out var sound)) return sound;
        using var resource = typeof(Sounds).Assembly.GetManifestResourceStream($"sounds.{name}.wav")!;
        var file = new byte[resource.Length];
        resource.ReadExactly(file);
        sound = Marshal.AllocHGlobal(file.Length);
        Marshal.Copy(file, 0, sound, file.Length);
        return Loaded[name] = sound;
    }

    [DllImport("winmm")] private static extern bool PlaySoundW(nint sound, nint module, uint flags);
}
