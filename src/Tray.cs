using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static BabaClips.Native;

namespace BabaClips;

/// <summary>
/// Tray icon, hotkeys and game detection. Everything is event driven: Windows tells us when the
/// foreground window changes, so nothing polls while you aren't in a game.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class Tray
{
    private const uint WM_TRAY = WM_APP + 1, WM_RUN = WM_APP + 2, WM_OPEN = WM_APP + 3;
    private const string WindowClass = "BabaClipsTray"; // install.ps1 looks for it too
    private const int HotkeyClip = 1, HotkeyRecord = 2, HotkeyClipShift = 3, HotkeyClipCtrl = 4;
    private const uint ModCtrl = 2, ModShift = 4;
    private const nint GameExitTimer = 1, KillEngineTimer = 2, SettingsTimer = 3, StorageTimer = 4;

    private enum Menu : uint { Clip = 1, Record, Desktop, AddGame, OpenFolder, OpenSettings, OpenLog, Quit, ConnectAws, OpenLibrary, TestGraphics, FirstClip = 100 }

    // Held in fields so the GC doesn't collect delegates Windows still calls.
    private readonly WndProc _wndProc;
    private readonly WinEventProc _onForeground;
    private readonly ConcurrentQueue<Action> _queue = new();

    private nint _hwnd, _iconIdle, _iconLive, _iconRecording;
    private uint _taskbarCreated;
    private EngineHost? _engine;
    private Process? _library, _test;
    private CaptureTarget? _restart; // set while the engine stops only to pick up new settings
    private string _engineFingerprint = ""; // the capture settings the running engine started with
    private bool _hearsEverything;   // it records every sound of the PC, ours too
    private bool _bookmarks;         // it records everything, so the clip key adds bookmarks
    private bool _hotkeysPaused;     // while a new key is being chosen in the clip window
    private uint _gamePid, _skipPid;
    private string? _gameProgram; // where the game is on the drive
    private bool _ready, _recording, _quitting, _stoppedByUser;
    private string _lastExe = "", _lastStatus = "";
    private string? _problem; // why capture ended by itself, shown in the clip window until the game closes or capture works again
    private DateTime _recordingSince;
    private int _uploadPercent = -1; // -1 when idle
    private Settings _settings = new();
    private readonly Popup _popup = new();
    private bool _announced; // the popup said that this game is being captured, so a restart doesn't say it again
    private bool _clipAsked; // the engine is saving a clip or bookmark and hasn't said how it went

    public Tray()
    {
        _wndProc = OnMessage;
        _onForeground = (_, _, hwnd, _, _, _, _) => OnForeground(hwnd);
    }

    /// <summary>Asks the tray that's already running to show the clip window.</summary>
    /// <returns>False if none is running.</returns>
    public static bool OpenRunning()
    {
        var tray = FindWindowW(WindowClass, "BabaClips");
        if (tray == 0) return false; // still starting, or just quitting
        // Only the program you just opened may bring a window to the front, so pass that on.
        AllowSetForegroundWindow(-1 /* any process, because the clip window has its own */);
        return PostMessageW(tray, WM_OPEN, 0, 0); // refused for a moment while a tray with more rights starts
    }

    /// <summary>The same, for a tray that's just starting.</summary>
    public static void OpenWhenReady()
    {
        for (var attempt = 0; attempt < 100 && !OpenRunning(); attempt++) Thread.Sleep(100);
    }

    /// <param name="updated">Whether the update that started us worked, or null if there wasn't one.</param>
    /// <param name="open">Show the clip window right away.</param>
    public int Run(bool? updated, bool open)
    {
        // Windows can't rename a folder that a process is working in, and an update renames the program's own.
        // The programs we start take this over from us.
        Directory.CreateDirectory(Settings.DataFolder);
        Environment.CurrentDirectory = Settings.DataFolder;

        var cls = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = _wndProc,
            hInstance = GetModuleHandleW(null),
            lpszClassName = WindowClass,
        };
        if (RegisterClassExW(ref cls) == 0)
            throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()})");

        // A hidden top-level window rather than a message-only one, which would miss TaskbarCreated.
        _hwnd = CreateWindowExW(0, cls.lpszClassName, "BabaClips", 0, 0, 0, 0, 0, 0, 0, cls.hInstance, 0);
        if (_hwnd == 0)
            throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()})");

        var iconSize = GetSystemMetrics(49 /* small icon width */);
        _iconIdle = LoadIcon("tray-idle", iconSize);
        _iconLive = LoadIcon("tray-live", iconSize);
        _iconRecording = LoadIcon("tray-recording", iconSize);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        // As administrator, Windows would block these from the installer, a second start and the taskbar.
        foreach (var message in new[] { WM_ENDSESSION, WM_OPEN, WM_TRAY, _taskbarCreated }) AllowFromAnyone(_hwnd, message);
        UpdateIcon(NIM_ADD);
        if (TryLoadSettings()) CleanUp();
        if (updated is not null) AfterUpdate(updated.Value);
        if (open) OpenLibrary();

        var hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _onForeground, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        OnForeground(GetForegroundWindow());

        // Settings changed in the clip window or by hand take effect right away.
        using var settingsFile = new FileSystemWatcher(Settings.DataFolder, "settings.json") { EnableRaisingEvents = true };
        void SettingsChanged(object _, FileSystemEventArgs __) => Post(() => SetTimer(_hwnd, SettingsTimer, 700, 0)); // restarts the wait, so quick changes apply once
        settingsFile.Changed += SettingsChanged;
        settingsFile.Created += SettingsChanged;
        settingsFile.Renamed += SettingsChanged;

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
            DispatchMessageW(ref msg);

        UnhookWinEvent(hook);
        GC.KeepAlive(this); // Windows holds our delegates until here
        return 0;
    }

    private nint OnMessage(nint hwnd, uint msg, nint w, nint l)
    {
        try
        {
            switch (msg)
            {
                case WM_RUN:
                    while (_queue.TryDequeue(out var action)) action();
                    return 0;

                case WM_HOTKEY:
                    KeyPressed(record: w == HotkeyRecord, "hotkey");
                    return 0;

                case WM_INPUT:
                    OnRawKey(l);
                    break; // Windows asks for DefWindowProc to see it too

                case WM_TIMER when w == GameExitTimer:
                    if (!ProcessAlive(_gamePid)) StopCapture();
                    else
                    {
                        FollowGame(ProcessInFront()); // in case Windows' notice came before the game was really in front
                        Announce(GetForegroundWindow());
                    }
                    return 0;

                case WM_TIMER when w == SettingsTimer:
                    KillTimer(_hwnd, SettingsTimer);
                    ApplySettings();
                    return 0;

                case WM_TIMER when w == StorageTimer:
                    CleanUp();
                    return 0;

                case WM_TIMER when w == KillEngineTimer:
                    KillTimer(_hwnd, KillEngineTimer);
                    _engine?.Kill(); // hung, and until it exits no other game can be captured
                    return 0;

                case WM_TRAY when (uint)l == WM_LBUTTONUP:
                    OpenLibrary();
                    return 0;

                case WM_OPEN:
                    OpenLibrary();
                    return 0;

                case WM_TRAY when (uint)l == WM_RBUTTONUP:
                    ShowMenu();
                    return 0;

                case WM_ENDSESSION when w != 0:
                    Quit();
                    return 0;

                case WM_DESTROY:
                    PostQuitMessage(0);
                    return 0;
            }

            if (msg == _taskbarCreated && msg != 0) // Explorer restarted
                UpdateIcon(NIM_ADD);
        }
        catch (Exception ex)
        {
            // An exception must not unwind into Windows.
            Notify("BabaClips error", ex.Message, warning: true);
        }

        return DefWindowProcW(hwnd, msg, w, l);
    }

    private void Post(Action action)
    {
        _queue.Enqueue(action);
        PostMessageW(_hwnd, WM_RUN, 0, 0);
    }

    // ---- game detection --------------------------------------------------

    private void OnForeground(nint hwnd)
    {
        try
        {
            if (hwnd == 0 || _quitting) return;
            GetWindowThreadProcessId(hwnd, out var pid);
            FollowGame(pid);
            Announce(hwnd);
            if (pid == 0 || pid == Environment.ProcessId || ProcessExe(pid) is not { } exe) return;

            if (exe.ToLowerInvariant() is not ("explorer.exe" or "babaclips.exe")) // nor the clip window
                _lastExe = exe;

            if (_problem is not null && _skipPid != 0 && !ProcessAlive(_skipPid))
            {
                _problem = null;
                SendStatus();
            }
            if (_engine is not null || pid == _skipPid) return;
            if (!_settings.Games.Contains(exe, StringComparer.OrdinalIgnoreCase)) return;

            var (width, height) = MonitorSize(hwnd, MONITOR_DEFAULTTONEAREST);
            StartCapture(new CaptureTarget
            {
                Kind = "window",
                Exe = exe,
                Title = WindowText(hwnd),
                WindowClass = ClassName(hwnd),
                Width = width,
                Height = height,
            }, pid, front: pid);
        }
        catch (Exception ex)
        {
            Notify("Couldn't start capture", ex.Message, warning: true);
        }
    }

    /// <param name="front">The process in front, if Windows just told us. Asking it can still give the one before, or none.</param>
    /// <param name="again">The same capture goes on with a new engine.</param>
    private void StartCapture(CaptureTarget target, uint pid, uint front = 0, bool again = false)
    {
        if (_engine is not null || !TryLoadSettings()) return;

        CloseInput(_test); // a game matters more than a test
        _ready = _recording = false;
        if (!again) _announced = false;
        _problem = null;
        _gamePid = pid;
        _gameProgram = pid == 0 ? null : ProcessPath(pid);
        _engineFingerprint = _settings.CaptureFingerprint();
        _bookmarks = _settings.RecordFullSessions;
        _hearsEverything = target.Kind != "window" || _settings.DesktopSound;
        _engine = new EngineHost(target,
            (host, evt, data) => Post(() => OnEngineEvent(host, evt, data)),
            (host, code) => Post(() => OnEngineExit(host, code)));

        // Only runs while capturing. Waiting on the process would need more access than anti-cheat may allow.
        if (pid != 0) SetTimer(_hwnd, GameExitTimer, 3000, 0);

        foreach (var text in new[] { _settings.ClipHotkey, _settings.RecordHotkey })
            if (text.Length > 0 && !Hotkey.TryParse(text, out _))
                Notify("Key not understood", $"\"{text}\" in settings.json isn't a key BabaClips knows. Choose one in Settings.", warning: true);
        BindHotkeys(front);
        if (pid != 0 && RunsAboveUs(pid))
        {
            _engine.Log("The game seems to run as administrator, so Windows may keep its key presses from BabaClips");
            if (_warnedAbout != target.Exe)
                Notify("Your keys may not work here", $"{GameName(target)} seems to run as administrator, and Windows then hides your key presses from BabaClips. You can let BabaClips run as administrator too, in Settings under App.", warning: true);
            _warnedAbout = target.Exe;
        }
        UpdateIcon(NIM_MODIFY);
    }

    private void ApplySettings()
    {
        var before = _settings;
        if (!TryLoadSettings()) return;
        if ((before.FolderLimitGb, before.KeepSessionsDays, before.OutputFolder) != (_settings.FolderLimitGb, _settings.KeepSessionsDays, _settings.OutputFolder))
        {
            _storageWarned = false;
            CleanUp();
        }
        SendStatus(); // it says what the next game will do
        if (_engine is null || _engine.StopRequested) return;

        if ((before.ClipHotkey, before.RecordHotkey) != (_settings.ClipHotkey, _settings.RecordHotkey)) BindHotkeys();

        if (_settings.CaptureFingerprint() != _engineFingerprint)
        {
            if (!_recording)
                // If you had stopped a full recording yourself, it stays stopped. Choosing full recordings starts one.
                RestartCapture(_engine.Target with { SkipSessionRecording = _bookmarks && (_ready || _engine.Target.SkipSessionRecording) });
            else if (before.CaptureFingerprint() != _settings.CaptureFingerprint())
                Notify("Settings saved", "They apply after this recording ends, so it isn't cut in two.");
        }
    }

    private void RestartCapture(CaptureTarget target)
    {
        _restart = target;
        StopCapture();
    }

    private void StopCapture()
    {
        ReleaseInputs();
        if (_engine is null || _engine.StopRequested) return;
        _engine.RequestStop();
        _ready = false;
        SetTimer(_hwnd, KillEngineTimer, (uint)Engine.MaxShutdown.TotalMilliseconds, 0);
        UpdateIcon(NIM_MODIFY);
    }

    private void ReleaseInputs()
    {
        KillTimer(_hwnd, GameExitTimer);
        ReleaseHotkeys();
    }

    // ---- keys ------------------------------------------------------------
    //
    // Two ways of hearing a key press, because neither works everywhere:
    //   Raw input reaches us even in games that switch hotkeys off, as League of Legends does, but
    //   Windows withholds it while a program running as administrator is in front.
    //   A registered hotkey is the reverse.
    // Both are on only while the captured game is in front, so the keys are yours everywhere else.

    private bool _keysActive;
    private uint _heldKey;
    private long _lastPress;
    private string _warnedAbout = ""; // the last game that ran as administrator

    private static uint ProcessInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return pid;
    }

    /// <summary>Whether it's the captured game. OBS finds that by its program, so a second process of the same one counts too.</summary>
    private bool IsGame(uint pid) =>
        pid == _gamePid || (_engine is not null && _engine.Target.Exe.Equals(ProcessExe(pid), StringComparison.OrdinalIgnoreCase));

    /// <summary>Switches the keys on or off when the game comes to the front or leaves it.</summary>
    private void FollowGame(uint front)
    {
        if (front == 0) return; // between two windows
        if (_engine is { StopRequested: false } && _gamePid != 0 && IsGame(front) != _keysActive) BindHotkeys(front);
    }

    private void BindHotkeys(uint front = 0)
    {
        ReleaseHotkeys();
        if (_hotkeysPaused) return;

        var desktop = _gamePid == 0;
        if (!desktop)
        {
            if (front == 0) front = ProcessInFront();
            if (!IsGame(front))
            {
                _engine?.Log($"Not listening for keys: {(front == 0 ? "nothing" : ProcessExe(front) ?? "an unknown program")} is in front");
                return;
            }
        }

        _keysActive = true;
        var raw = ListenToKeyboard(_hwnd, true);
        // On the desktop a registered hotkey would stop the key from typing, so only use it in games.
        var registered = !desktop && RegisterKeys();
        _engine?.Log($"Listening for {_settings.ClipHotkey} and {_settings.RecordHotkey}: raw input {raw}, hotkey {registered}");
        if (!raw && !registered)
            Notify("Clip key unavailable", $"Another program is using {_settings.ClipHotkey}. Choose a different key in Settings.", warning: true);
    }

    private void ReleaseHotkeys()
    {
        if (!_keysActive) return;
        _keysActive = false;
        _heldKey = 0;
        ListenToKeyboard(_hwnd, false);
        foreach (var id in new[] { HotkeyClip, HotkeyClipShift, HotkeyClipCtrl, HotkeyRecord }) UnregisterHotKey(_hwnd, id);
    }

    private void PauseHotkeys(bool pause)
    {
        _hotkeysPaused = pause;
        if (_engine is { StopRequested: false }) BindHotkeys();
    }

    private bool RegisterKeys()
    {
        if (Hotkey.TryParse(_settings.RecordHotkey, out var record)) RegisterHotKey(_hwnd, HotkeyRecord, record);
        if (!Hotkey.TryParse(_settings.ClipHotkey, out var clip) || !RegisterHotKey(_hwnd, HotkeyClip, clip)) return false;
        if (!clip.HasModifiers)
        {
            // Registered hotkeys need an exact match, and Shift or Ctrl may be held to sprint or crouch.
            RegisterHotKey(_hwnd, HotkeyClipShift, clip, ModShift);
            RegisterHotKey(_hwnd, HotkeyClipCtrl, clip, ModCtrl);
        }
        return true;
    }

    private void OnRawKey(nint input)
    {
        if (!_keysActive || ReadKey(input) is not var (key, scanCode, down)) return;
        if (!down)
        {
            if (key == _heldKey) _heldKey = 0;
            return;
        }
        if (key == _heldKey) return; // auto-repeat

        static bool Held(int k) => (GetAsyncKeyState(k) & 0x8000) != 0;
        var held = (Held(0x12) ? 1u : 0) | (Held(0x11) ? 2u : 0) | (Held(0x10) ? 4u : 0) | (Held(0x5B) || Held(0x5C) ? 8u : 0);

        // The record key is checked first and strictly, so Ctrl+F9 can sit next to a clip key of F9.
        var record = Hotkey.TryParse(_settings.RecordHotkey, out var r) && r.Matches(key, scanCode, held, loose: false);
        if (!record && !(Hotkey.TryParse(_settings.ClipHotkey, out var c) && c.Matches(key, scanCode, held, loose: true))) return;
        _heldKey = key;
        KeyPressed(record, "raw input");
    }

    private void KeyPressed(bool record, string source)
    {
        // Where both ways work, one press arrives twice.
        var now = Environment.TickCount64;
        if (now - _lastPress < 300) return;
        _lastPress = now;

        _engine?.Log($"{(record ? "Record" : "Clip")} key pressed ({source})");
        if (record) _engine?.Send("record");
        else SaveMoment();
    }

    // ---- engine events ---------------------------------------------------

    private void OnEngineEvent(EngineHost host, string evt, string data)
    {
        if (host != _engine) return;
        switch (evt)
        {
            case "ready":
                _ready = !host.StopRequested;
                break;
            case "clip-saved":
                TellLibrary("clips");
                CleanUp();
                ClipDone(true, GameName(host.Target), host.Target);
                break;
            case "bookmark-added":
                ClipDone(true, $"{GameName(host.Target)}, {Clock(double.Parse(data, System.Globalization.CultureInfo.InvariantCulture))}", host.Target);
                break;
            case "bookmark-failed":
            case "clip-failed":
                ClipDone(false, data, host.Target);
                break;
            case "recording-started":
                _recording = true;
                _recordingSince = DateTime.UtcNow;
                SetTimer(_hwnd, StorageTimer, 5 * 60_000, 0); // it grows by a gigabyte or two in that time
                break;
            case "recording-saved":
                _recording = false;
                KillTimer(_hwnd, StorageTimer);
                TellLibrary("clips");
                CleanUp();
                // Settings changed during the recording were waiting for this. The recording was stopped
                // on purpose, so RecordFullSessions mustn't start another one.
                if (!host.StopRequested && _settings.CaptureFingerprint() != _engineFingerprint)
                    RestartCapture(host.Target with { SkipSessionRecording = true });
                break;
            case "encoder-failed" when data.Split(' ') is [var encoder, var was]:
                // A new engine goes on without it. In a full recording, that makes a second file.
                if (_stoppedByUser || _quitting) break;
                RestartCapture((_restart ?? host.Target) with
                {
                    BrokenEncoders = $"{host.Target.BrokenEncoders},{encoder}".TrimStart(','),
                    SkipSessionRecording = was != "recording",
                });
                Notify("BabaClips", "The video encoder stopped working, so capture restarts with another one.", warning: true);
                break;
            case "warning":
                Notify("BabaClips", data, warning: true);
                break;
            case "error":
                _problem = data;
                Notify("Capture stopped", data, warning: true);
                break;
        }
        UpdateIcon(NIM_MODIFY);
        Announce(GetForegroundWindow());
    }

    private void OnEngineExit(EngineHost host, int code)
    {
        if (host != _engine) return;
        var crashed = !host.StopRequested;
        ReleaseInputs();
        KillTimer(_hwnd, KillEngineTimer);
        KillTimer(_hwnd, StorageTimer);
        if (_clipAsked && !_quitting) ClipDone(false, "Capture stopped before it was saved", host.Target);
        host.Dispose();
        _engine = null;
        _ready = _recording = false;

        // Leave this game alone if the user stopped it, or if the engine failed (avoids a restart loop).
        _skipPid = crashed || _stoppedByUser ? _gamePid : 0;
        _stoppedByUser = false;
        if (!crashed) _problem = null;
        else if (_problem is null) // otherwise it said why, and this would cover that up
        {
            _problem = "It stopped by itself. Restart the game to try again.";
            Notify("Capture stopped", $"The capture engine exited (code {code}). Use Open log for details.", warning: true);
        }

        UpdateIcon(NIM_MODIFY);
        if (_quitting) return;

        var restart = crashed ? null : _restart;
        _restart = null;
        if (restart is not null && _skipPid == 0) StartCapture(restart, _gamePid, again: true);
        else
        {
            if (_gameProgram is { } program) _ = Task.Run(() => GameIcons.KeepFromProgram(Uploader.ProgramName(Path.GetFileName(program)), program));
            CleanUp();
            OnForeground(GetForegroundWindow()); // a new game may have opened meanwhile
        }
    }

    // ---- storage ---------------------------------------------------------

    private HashSet<string> _inUse = []; // what the clip window is showing or uploading
    private string? _sharing;            // what we're uploading from the menu
    private bool _settingsLoaded, _storageWarned;
    private bool _moving; // clips are on their way to a new folder

    /// <summary>Makes room if the folder is past its limit. See <see cref="Storage"/> for what may go.</summary>
    private void CleanUp()
    {
        if (!_settingsLoaded) return; // the defaults may not be what you chose
        if (_moving) return; // what's oldest isn't known until they're all there
        var (settings, inUse) = (_settings, new HashSet<string>(_inUse, StringComparer.OrdinalIgnoreCase));
        if (_sharing is not null) inUse.Add(_sharing);
        RunInBackground("Couldn't check the clips folder", () =>
        {
            var result = Storage.CleanUp(settings, inUse);
            var warning = result.Problem ?? (result.StillOver
                ? $"The clips folder is past its {settings.FolderLimitGb} GB limit. What's left is your trims, shared clips and newest files, so delete some yourself or raise the limit."
                : null);
            Post(() =>
            {
                if (result.Bytes > 0) TellLibrary("clips");
                if (warning is not null && !_storageWarned) Notify("Storage", warning, warning: true);
                _storageWarned = warning is not null; // once, until it's sorted out
            });
            return Task.CompletedTask;
        });
    }

    // ---- actions ---------------------------------------------------------

    /// <summary>The clip key: a clip, or a bookmark in the recording.</summary>
    private void SaveMoment()
    {
        if (_engine is not { StopRequested: false }) return;
        if (!_ready)
        {
            ClipDone(false, "BabaClips is still starting", _engine.Target);
            return;
        }
        if (_bookmarks && !_recording)
        {
            ClipDone(false, _settings.RecordHotkey.Length > 0 ? $"Nothing is being recorded. {_settings.RecordHotkey} starts it." : "Nothing is being recorded", _engine.Target);
            return;
        }
        _clipAsked = true;
        _engine.Send(_bookmarks ? "bookmark" : "clip");
    }

    /// <summary>As the clip window shows it, 14:41 or 1:07:49.</summary>
    private static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Round(seconds));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time:mm\\:ss}" : $"{time.Minutes}:{time:ss}";
    }

    /// <summary>
    /// Says how the clip or bookmark went, once that's certain. It stays quiet while every sound the PC makes is
    /// recorded. The popup is hidden from the recording while the desktop is captured.
    /// </summary>
    private void ClipDone(bool saved, string text, CaptureTarget target)
    {
        _clipAsked = false;
        var desktop = target.Kind != "window";
        if (_settings.ClipSound && !_hearsEverything) Sounds.Play(saved);
        var title = (_bookmarks ? "Bookmark" : "Clip", saved) switch
        {
            ("Clip", true) => "Clip saved", ("Clip", false) => "Clip not saved",
            (_, true) => "Bookmark added", _ => "No bookmark added",
        };
        var shown = _settings.ClipPopup && _popup.Show(!saved ? Mark.Failed : _bookmarks ? Mark.Done : Mark.Clip, title, text, GetForegroundWindow(), desktop,
            holdMs: saved ? 2000 : 5000); // a failure has more to read
        if (!saved && !shown) Notify(title, text, warning: true); // never let a lost clip pass unnoticed
    }

    /// <summary>
    /// Says once per game that capture works: only when the engine confirmed it, and with the game in front, so it's
    /// neither wrong nor missed. No sound, because nothing was pressed.
    /// </summary>
    private void Announce(nint front)
    {
        if (_announced || !_keysActive || !_ready || (_bookmarks && !_recording) || _engine is not { StopRequested: false } engine) return;
        _announced = true;
        if (!_settings.ClipPopup) return;
        _popup.Show(_bookmarks ? Mark.Recording : Mark.Clip, _bookmarks ? "BabaClips is recording your session" : "BabaClips is ready to clip", "",
            front, engine.Target.Kind != "window", holdMs: 3000); // you didn't press anything, so it takes a moment to notice
    }

    private void ShowMenu()
    {
        // The menu pumps messages while it's open, so a game can start or end under it. Act on what
        // was true when it was drawn.
        var engine = _engine;
        var lastExe = _lastExe;

        var menu = CreatePopupMenu();
        void Add(Menu id, string text, bool enabled = true) =>
            AppendMenuW(menu, MF_STRING | (enabled ? 0 : MF_GRAYED), (nuint)(uint)id, text);
        void Separator() => AppendMenuW(menu, MF_SEPARATOR, 0, null);

        AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, StatusText());
        Separator();
        Add(Menu.OpenLibrary, "Open BabaClips");
        SetMenuDefaultItem(menu, (uint)Menu.OpenLibrary, 0); // what a left click does
        var bookmarks = engine is null ? _settings.RecordFullSessions : _bookmarks;
        Add(Menu.Clip, $"{(bookmarks ? "Add a bookmark" : $"Save last {_settings.ClipSeconds} seconds")}\t{_settings.ClipHotkey}", _ready && (_recording || !bookmarks));
        Add(Menu.Record, $"{(_recording ? "Stop" : "Start")} recording\t{_settings.RecordHotkey}", _ready);
        Add(Menu.Desktop, engine is null ? "Capture desktop" : "Stop capturing");
        Separator();
        var clips = AwsAccount.Exists ? RecentClips() : [];
        if (AwsAccount.Exists) AddUploadMenu(menu, clips);
        else Add(Menu.ConnectAws, "Connect to share clips...");
        if (lastExe.Length > 0 && !_settings.Games.Contains(lastExe, StringComparer.OrdinalIgnoreCase))
            Add(Menu.AddGame, $"Always capture {lastExe}");
        Add(Menu.OpenFolder, "Open clips folder");
        Add(Menu.OpenSettings, "Settings");
        Add(Menu.OpenLog, "Open log");
        var testing = _test is { HasExited: false };
        Add(Menu.TestGraphics, testing ? "Testing graphics cards..." : "Test graphics cards", engine is null && !testing);
        Separator();
        Add(Menu.Quit, "Quit");

        GetCursorPos(out var p);
        SetForegroundWindow(_hwnd); // without this the menu won't close when you click away
        var choice = (Menu)TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, p.X, p.Y, 0, _hwnd, 0);
        PostMessageW(_hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu);

        switch (choice)
        {
            case Menu.Clip when engine == _engine:
                SaveMoment();
                break;
            case Menu.Record when engine == _engine:
                engine?.Send("record");
                break;
            case Menu.Desktop when engine is null:
                var (width, height) = MonitorSize(0, MONITOR_DEFAULTTOPRIMARY);
                StartCapture(new CaptureTarget { Kind = "monitor", Width = width, Height = height }, pid: 0);
                break;
            case Menu.Desktop when engine == _engine:
                _stoppedByUser = true;
                _restart = null;
                StopCapture();
                break;
            case Menu.AddGame:
                if (!TryLoadSettings()) break;
                _settings.Games.Add(lastExe);
                _settings.Save();
                Notify("Game added", $"{lastExe} will be captured the next time you switch to it.");
                break;
            case Menu.OpenLibrary:
                OpenLibrary();
                break;
            case Menu.OpenFolder:
                var folder = _settings.ResolveOutputFolder();
                Directory.CreateDirectory(folder);
                Open(folder);
                break;
            case Menu.OpenSettings:
                OpenLibrary(settings: true);
                break;
            case Menu.OpenLog:
                Open("notepad.exe", Path.Combine(Settings.DataFolder, "engine.log"));
                break;
            case Menu.TestGraphics when _engine is null && _test is null or { HasExited: true }:
                TestGraphics();
                break;
            case Menu.ConnectAws:
                ConnectAws();
                break;
            case >= Menu.FirstClip when choice - Menu.FirstClip < clips.Count:
                Share(clips[(int)(choice - Menu.FirstClip)]);
                break;
            case Menu.Quit:
                Quit();
                break;
        }
    }

    // ---- sharing ---------------------------------------------------------

    private sealed record ClipFile(string Path, DateTime Saved, long Bytes, string? Url);

    private List<ClipFile> RecentClips()
    {
        var folder = new DirectoryInfo(_settings.ResolveOutputFolder());
        if (!folder.Exists) return [];
        var links = UploadHistory.Load();
        return folder.EnumerateFiles("Clip *.mp4", SearchOption.AllDirectories)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(10)
            .Select(f => new ClipFile(f.FullName, f.LastWriteTime, f.Length, links.GetValueOrDefault(f.FullName)?.Url))
            .ToList();
    }

    private void AddUploadMenu(nint menu, List<ClipFile> clips)
    {
        if (_uploadPercent >= 0)
        {
            AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, $"Uploading, {_uploadPercent}%");
            return;
        }

        var list = CreatePopupMenu(); // destroyed along with its parent
        for (var i = 0; i < clips.Count; i++)
        {
            var c = clips[i];
            var when = c.Saved.Date == DateTime.Today ? $"{c.Saved:h:mm tt}" : $"{c.Saved:MMM d, h:mm tt}";
            var game = Uploader.GameName(c.Path).Replace("&", "&&");
            AppendMenuW(list, MF_STRING, (nuint)((uint)Menu.FirstClip + i),
                $"{game}, {when}\t{(c.Url is null ? $"Upload {c.Bytes / 1e6:0} MB" : "Copy link")}");
        }
        if (clips.Count == 0) AppendMenuW(list, MF_STRING | MF_GRAYED, 0, "No clips yet");
        AppendMenuW(menu, MF_STRING | MF_POPUP, (nuint)list, "Share a clip");
    }

    private void Share(ClipFile clip)
    {
        if (clip.Url is not null)
        {
            CopyLink(clip.Url, "Link copied");
            return;
        }
        if (_uploadPercent >= 0 || !TryLoadSettings()) return;

        _uploadPercent = 0;
        _sharing = clip.Path;
        UpdateIcon(NIM_MODIFY);
        var settings = _settings;

        RunInBackground("Upload failed", async () =>
        {
            var thumbnail = Shell.VideoThumbnail(clip.Path);
            var (uploaded, warning) = await new Uploader(AwsAccount.Load(), settings).UploadAsync(clip.Path, thumbnail, title: null,
                percent => Post(() => { _uploadPercent = percent; UpdateIcon(NIM_MODIFY); }), CancellationToken.None);
            UploadHistory.Set(clip.Path, uploaded);
            Post(() =>
            {
                CopyLink(uploaded.Url, "Clip uploaded");
                if (warning is not null) Notify("Storage is filling up", warning, warning: true);
            });
        }, always: () => { _uploadPercent = -1; _sharing = null; UpdateIcon(NIM_MODIFY); });
    }

    private void CopyLink(string url, string title)
    {
        var copied = Shell.CopyText(_hwnd, url);
        Notify(title, copied ? $"{url} is on your clipboard." : url);
    }

    private void ConnectAws()
    {
        if (Shell.PickCsv("Choose the key file for sharing clips (.csv)") is not { } path) return;
        RunInBackground("Couldn't connect", async () =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            (await AwsAccount.FromCsvAsync(path, timeout.Token)).Save();
            Post(() => Notify("Sharing is connected", $"You can share clips now. Delete {Path.GetFileName(path)}, since BabaClips keeps its own encrypted copy."));
        });
    }

    private void RunInBackground(string failure, Func<Task> work, Action? always = null) => Task.Run(async () =>
    {
        try { await work(); }
        catch (Exception ex)
        {
            var text = Uploader.Explain(ex);
            Post(() => Notify(failure, text, warning: true));
        }
        finally
        {
            if (always is not null) Post(always);
        }
    });

    private void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        try
        {
            StopCapture();
            var library = _library;
            _library = null; // nothing more to tell it
            CloseInput(library);
            CloseInput(_test);
            _engine?.StopAndWait(Engine.MaxShutdown); // lets an active recording finalize
            WaitFor(library);
            WaitFor(_test);
        }
        finally
        {
            // Last, so once the icon is gone nothing of BabaClips is running and it can be rebuilt.
            UpdateIcon(NIM_DELETE);
            DestroyWindow(_hwnd);
        }
    }

    /// <summary>The clip window and the graphics test close themselves when their input ends. They get on with that while a recording is saved.</summary>
    private static void CloseInput(Process? process)
    {
        try { process?.StandardInput.Close(); }
        catch (IOException) { } // it was just closing
    }

    private static void WaitFor(Process? process)
    {
        if (process is null || process.WaitForExit(TimeSpan.FromSeconds(15))) return;
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } // already gone
    }

    private void OpenLibrary(bool settings = false)
    {
        if (_library is { HasExited: false })
        {
            var window = FindClipWindow();
            if (window != 0)
            {
                if (IsIconic(window)) ShowWindow(window, 9 /* restore */);
                SetForegroundWindow(window);
                if (!settings) return;
            }
            // Either switch the open window to settings, or, if it was closed and its process is only
            // finishing an upload, ask for a new one.
            try
            {
                AllowSetForegroundWindow(_library.Id);
                _library.StandardInput.WriteLine(settings ? "settings" : "open");
                _library.StandardInput.Flush();
                return;
            }
            catch (IOException) { } // it was just leaving
        }
        _library?.Dispose();
        var info = EngineHost.SelfStartInfo(settings ? ["library", "settings"] : ["library"]);
        info.RedirectStandardOutput = true;
        _library = Process.Start(info)!;
        AllowSetForegroundWindow(_library.Id); // you clicked us, so Windows would put its window at the back
        _library.OutputDataReceived += (_, e) =>
        {
            // The end of the output means the window has gone, so never leave the hotkeys paused.
            if (e.Data is null) Post(() => { _inUse = []; _moving = false; });
            if (e.Data is null or "hotkeys-on") Post(() => PauseHotkeys(false));
            else if (e.Data == "hotkeys-off") Post(() => PauseHotkeys(true));
            else if (e.Data.StartsWith("using ")) Post(() => _inUse = System.Text.Json.JsonSerializer.Deserialize<HashSet<string>>(e.Data["using ".Length..])!);
            else if (e.Data == "show-popup") Post(() => _popup.Show(_settings.RecordFullSessions ? Mark.Done : Mark.Clip, _settings.RecordFullSessions ? "Bookmark added" : "Clip saved", "This is how it looks in a game", GetForegroundWindow(), _engine is { Target.Kind: not "window" }, holdMs: 2000));
            else if (e.Data == "play-sound") Post(() => { if (_engine is null || !_hearsEverything) Sounds.Play(true); });
            else if (e.Data == "moving-on") Post(() => _moving = true);
            else if (e.Data == "moving-off") Post(() => { _moving = false; CleanUp(); });
            else if (e.Data.StartsWith("update ")) Post(() => Update(e.Data["update ".Length..]));
            else if (e.Data == "record") Post(() => { if (_ready) _engine?.Send("record"); });
        };
        _library.BeginOutputReadLine();
        _lastStatus = "";
        SendStatus();
    }

    // ---- updates ---------------------------------------------------------

    /// <summary>The clip window asks every 2 seconds from when an update is ready, so if it's a bad moment, the next one will do.</summary>
    private void Update(string from)
    {
        if (_updating || Busy()) return;
        _updating = true;
        Task.Run(async () =>
        {
            try
            {
                var swap = await Updates.StartSwapAsync(from);
                Post(() =>
                {
                    _updating = false;
                    if (!Busy()) Quit();
                    else swap.Kill(); // a game started just now
                    swap.Dispose();
                });
            }
            catch (Exception ex)
            {
                Post(() => { _updating = false; TellLibrary($"update-failed The update wasn't installed, so nothing changed. {ex.Message.ReplaceLineEndings(" ")}"); });
            }
        });
    }

    private bool _updating; // the new version is being started

    private bool Busy() => _quitting || _engine is not null || _uploadPercent >= 0 || _test is { HasExited: false };

    private void AfterUpdate(bool worked)
    {
        if (worked) Notify("BabaClips is up to date", $"You have version {Updates.Text(Updates.Current)} now.");
        else Notify("The update didn't work", "You still have the version from before, and nothing was lost. You can try again in the clip window.", warning: true);
        // It was open when you pressed Update. After a failure it waits, or trying again could meet the cleaning up.
        if (worked) OpenLibrary();
        RunInBackground("Couldn't clean up after the update", () => { Updates.CleanUp(); return Task.CompletedTask; }, always: worked ? null : () => OpenLibrary());
    }

    private void TestGraphics()
    {
        var (width, height) = MonitorSize(0, MONITOR_DEFAULTTOPRIMARY);
        _test?.Dispose();
        _test = Process.Start(EngineHost.SelfStartInfo("test", "monitor", width.ToString(), height.ToString(), "tray"));
        Notify("Testing your graphics cards", "This takes about a minute. A report opens when it's done. Starting a game stops the test.");
    }

    private static void Open(string target, string? argument = null)
    {
        var psi = new ProcessStartInfo(target) { UseShellExecute = true };
        if (argument is not null) psi.ArgumentList.Add(argument);
        Process.Start(psi)?.Dispose();
    }

    private bool TryLoadSettings()
    {
        try
        {
            _settings = Settings.Load();
            _settingsLoaded = true;
            return true;
        }
        catch (Exception ex)
        {
            Notify("Settings weren't loaded", Uploader.Explain(ex), warning: true);
            return false;
        }
    }

    // ---- icon ------------------------------------------------------------

    private string StatusText() => _engine switch
    {
        null => "Waiting for a game",
        { StopRequested: true } => $"Finishing: {GameName(_engine.Target)}",
        _ when !_ready => $"Starting: {GameName(_engine.Target)}",
        _ when _recording => $"Recording: {GameName(_engine.Target)}",
        _ when _bookmarks => $"Not recording: {GameName(_engine.Target)}",
        _ => $"Ready to clip: {GameName(_engine.Target)}",
    } + (_uploadPercent >= 0 ? $" (uploading {_uploadPercent}%)" : "");

    private NOTIFYICONDATA IconData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_TRAY,
        hIcon = _recording ? _iconRecording : _ready && !_bookmarks ? _iconLive : _iconIdle,
        szTip = $"BabaClips - {StatusText()}" is { Length: > 127 } tip ? tip[..127] : $"BabaClips - {StatusText()}",
        szInfo = "",
        szInfoTitle = "",
    };

    /// <summary>Everything that changes the icon also changes what the clip window says at the top.</summary>
    private void SendStatus()
    {
        var state = _engine switch
        {
            null => "idle",
            { StopRequested: true } => _recording ? "finishing" : "stopping",
            _ when !_ready => "starting",
            _ => _recording ? "recording" : "ready",
        };
        var status = System.Text.Json.JsonSerializer.Serialize(new
        {
            state,
            game = _engine is null ? "" : GameName(_engine.Target),
            since = _recording ? _recordingSince : (DateTime?)null,
            bookmarks = _engine is null ? _settings.RecordFullSessions : _bookmarks,
            problem = _engine is null ? _problem : null,
            reinstall = _engine is null && _problem == Engine.FilesMissing && Updates.IsRelease, // a copy from .\install has no download
        });
        if (status == _lastStatus) return;
        _lastStatus = status;
        TellLibrary($"status {status}");
    }

    private void TellLibrary(string message)
    {
        if (_library is not { HasExited: false }) return;
        try
        {
            _library.StandardInput.WriteLine(message);
            _library.StandardInput.Flush();
        }
        catch (IOException) { } // it was just closing
    }

    private static string GameName(CaptureTarget target) => target.Kind == "window" ? Uploader.ProgramName(target.Exe) : "Desktop";

    private void UpdateIcon(uint action)
    {
        SendStatus();
        var data = IconData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        Shell_NotifyIconW(action, ref data);
    }

    private void Notify(string title, string text, bool warning = false)
    {
        var data = IconData(NIF_INFO);
        data.szInfoTitle = title.Length > 63 ? title[..63] : title;
        data.szInfo = text.Length > 255 ? text[..255] : text;
        data.dwInfoFlags = (warning ? NIIF_WARNING : NIIF_INFO) | NIIF_NOSOUND;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }
}
