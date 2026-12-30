using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BabaClips;

/// <summary>
/// The clip window. A third process, started from the tray and gone as soon as the window closes, so
/// it costs nothing while you play. The interface is a page shown by <see cref="ClipWindow"/> through Edge's
/// WebView2: it ships with Windows, already plays our clips with smooth scrubbing, and adds nothing to the
/// download. A PC without it gets an Edge app window, which has Edge's own title bar.
///
/// The page talks to this process over localhost. Every request except the page's own static files
/// needs a random token that only the window was given, so other sites and programs can't reach
/// your clips.
/// </summary>
internal sealed class Library
{
    private const int PreferredPort = 47811;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly ConcurrentDictionary<string, string> _paths = new(); // id -> file
    private readonly ConcurrentDictionary<string, (DateTime Modified, Mp4Info? Info)> _info = new();
    private readonly ConcurrentDictionary<Guid, BlockingCollection<string>> _listeners = new();
    private readonly SemaphoreSlim _thumbnails = new(2);
    private readonly SemaphoreSlim _uploads = new(1);
    private HttpListener _http = new();
    private readonly CancellationTokenSource _quit = new(); // the tray has quit, so we should too
    private int _port, _unfinished, _lookupFailed; // _unfinished counts uploads and trims
    private long _nextLookup;
    private long _lastSeen;
    private readonly ConcurrentDictionary<string, int> _sending = new(StringComparer.OrdinalIgnoreCase); // path -> uploads waiting or running
    private readonly Lock _watching = new();
    private readonly Timer _changed;
    private FileSystemWatcher? _watcher; // on the clips folder
    private readonly ClipMover _mover;
    private readonly Lock _changingSettings = new();
    private CancellationTokenSource _stopMove = new();
    private MoveProgress? _move; // null if nothing is moving
    private int _moving;         // 1 while the mover runs
    private readonly Medal _medal;
    private CancellationTokenSource _stopImport = new();
    private ImportProgress? _import; // null if nothing is being imported
    private int _importing;          // 1 while it runs
    private volatile MedalPost[] _missed = []; // posts the last import couldn't download
    private int _choosing; // 1 while a window to choose a folder or file is open
    private int _lookingUp; // 1 while characters are being looked up
    private readonly ConcurrentDictionary<string, bool> _matchSought = new(); // League clips whose log was looked for
    private string? _showing; // the clip in the player
    private NewVersion? _newVersion;
    private string? _lockedFolder; // the program's folder, if an update can't replace it
    private object? _update; // what the page shows about it, or null
    private DateTime? _lookedForUpdate; // the last time GitHub answered
    private readonly Lock _updateLock = new(); // so a check that comes back late can't hide a download that has started
    private int _updating;   // 1 from when you press Update
    private string? _updateFailed;
    private CancellationTokenSource _stopPreparing = new(); // for the clip in the player
    private int _preparing; // copies being made for the player. They don't keep us open like _unfinished, but an update waits for them.
    private JsonElement? _status; // from the tray: what is being captured
    private SharingProgress? _sharing; // null if no selection is being shared
    private CancellationTokenSource _stopSharing = new();
    private int _sharingAll; // 1 while it runs
    private readonly SemaphoreSlim _pages = new(1); // for changing or removing a shared clip's page
    private int _addingMatches; // 1 while shared clips get their match
    private DateTime? _askedOpGg;
    private int _combining; // 1 while clips are being combined
    private CancellationTokenSource _stopCombining = new();

    private sealed record ClipView(string Id, string Name, string Game, string Kind, DateTime Saved, long Bytes,
        double? Duration, int Width, int Height, string? Url, Played[] Played, string? Called, bool Hevc, string? Title, double[] Bookmarks, double? Frame,
        string[] Sounds, bool HasEvents);

    /// <param name="Left">The clips that still have to go, with the one that's uploading first.</param>
    private sealed record SharingProgress(int Done, int Total, int Percent, bool Preparing, bool Waiting, string[] Left);

    private bool Capturing() => (_status?.GetProperty("state").GetString() ?? "idle") != "idle";

    private Library()
    {
        _changed = new Timer(_ => Broadcast(new { type = "clips" }));
        string Capture() => _status?.GetProperty("state").GetString() ?? "idle";
        _mover = new ClipMover(Capture, ShowMove);
        _medal = new Medal(Capture, import => Broadcast(new { type = "import", import = _import = import }));
    }

    // ---- lifetime --------------------------------------------------------

    public static int Run(bool showSettings)
    {
        using var mutex = new Mutex(true, "BabaClips.Library", out var first);
        if (!first) return 0; // the tray brings the open window to the front
        try { return new Library().Serve(showSettings); }
        catch (Exception ex)
        {
            Directory.CreateDirectory(Settings.DataFolder);
            File.WriteAllText(Path.Combine(Settings.DataFolder, "library-error.log"), ex.ToString());
            return 1;
        }
    }

    private int Serve(bool showSettings)
    {
        Listen();
        var url = $"http://localhost:{_port}/#{_token}";
        var windows = new ConcurrentBag<Process?>(); // only when Edge shows the page
        void Open(bool settings)
        {
            var address = settings ? url + "/settings" : url;
            _lastSeen = Environment.TickCount64 + 50_000; // allow a slow start
            if (Environment.GetEnvironmentVariable("BABACLIPS_NO_WINDOW") is not null) Console.WriteLine(address);
            else if (OperatingSystem.IsWindows()) ClipWindow.Open(address, failed: () => windows.Add(OpenInEdge(address)));
            else windows.Add(OpenInEdge(address));
        }
        Open(showSettings);
        _ = Task.Run(() => // commands from the tray
        {
            while (Console.In.ReadLine() is { } line)
            {
                if (line == "open") Open(settings: false);
                if (line == "clips") { Broadcast(new { type = "clips" }); _mover.Wake(); _medal.Wake(); }
                if (line.StartsWith("status "))
                {
                    _status = JsonDocument.Parse(line["status ".Length..]).RootElement;
                    Broadcast(new { type = "status", status = _status });
                    _mover.Wake();
                    _medal.Wake();
                    AddMatchLinks(); // a game may have just ended
                }
                if (line.StartsWith("update-failed ")) _updateFailed = line["update-failed ".Length..];
                if (line == "settings" && _listeners.IsEmpty) Open(settings: true);
                else if (line == "settings") Broadcast(new { type = "settings" });
            }
            // The end of stdin means the tray has quit. In tests there may be no tray to begin with.
            if (Environment.GetEnvironmentVariable("BABACLIPS_NO_WINDOW") is null) _quit.Cancel();
        });

        _ = AcceptAsync();
        _ = LookForUpdateAsync();
        StartMoving(); // if an earlier move didn't finish
        _ = Task.Run(() =>
        {
            try { if (_medal.FillTitles()) Broadcast(new { type = "clips" }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { } // the next start tries again
        });

        // The page holds one connection open for as long as it exists. Leave shortly after it goes
        // away, unless an upload or trim still has to finish.
        while (!_quit.Token.WaitHandle.WaitOne(1000))
        {
            if (!_listeners.IsEmpty || Volatile.Read(ref _unfinished) > 0) _lastSeen = Environment.TickCount64;
            else if (Environment.TickCount64 - _lastSeen > 6_000) break;
        }
        if (_quit.IsCancellationRequested)
        {
            if (OperatingSystem.IsWindows()) CloseWindow();
            // Trims finish, a move carries on next time, and uploads stop, unless the video is already up and only its page is missing.
            var waited = Stopwatch.StartNew();
            while (Volatile.Read(ref _unfinished) > 0 && waited.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(50);
        }
        _http.Close();
        foreach (var window in windows)
            try { if (window is { HasExited: false }) window.Kill(entireProcessTree: true); } // Edge sometimes lingers. It's our own profile.
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return 0;
    }

    /// <summary>Refreshes the list when files come or go. The folder can change while the window is open.</summary>
    private void Watch(string folder)
    {
        lock (_watching)
        {
            if (folder == _watcher?.Path && Directory.Exists(folder)) return;
            _watcher?.Dispose();
            _watcher = null;
            try
            {
                Directory.CreateDirectory(folder);
                var watcher = new FileSystemWatcher(folder, "*.mp4") { IncludeSubdirectories = true };
                void Changed(object _, FileSystemEventArgs __) => _changed.Change(400, Timeout.Infinite); // settle, then refresh once
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Changed;
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { } // an unplugged drive. The next refresh tries again.
        }
    }

    private void Listen()
    {
        // A steady port lets the window remember its size. "localhost" needs no administrator rights.
        for (var attempt = 0; ; attempt++)
        {
            _port = attempt == 0 ? PreferredPort : Random.Shared.Next(49152, 65535);
            _http = new HttpListener();
            _http.Prefixes.Add($"http://localhost:{_port}/");
            try { _http.Start(); return; }
            catch (HttpListenerException) when (attempt < 10) { }
        }
    }

    private static Process? OpenInEdge(string url)
    {
        var edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(f => Path.Combine(Environment.GetFolderPath(f), "Microsoft", "Edge", "Application", "msedge.exe"))
            .FirstOrDefault(File.Exists);
        if (edge is null) // no Edge: an ordinary browser tab works too
            return Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        var psi = new ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (var arg in new[]
        {
            $"--app={url}",
            $"--user-data-dir={Path.Combine(Settings.DataFolder, "window")}", // separate from your own browsing
            "--window-size=1240,820", "--no-first-run", "--no-default-browser-check",
            "--disable-extensions", "--disable-sync", "--disable-background-mode",
        }) psi.ArgumentList.Add(arg);
        return Process.Start(psi);
    }

    /// <summary>
    /// Closes the window the way its X does, so Edge remembers its size. Killing the process we started
    /// isn't enough by itself, because Edge may have passed the window to one that was already running.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CloseWindow()
    {
        var waited = Stopwatch.StartNew();
        while (Native.FindClipWindow() is var window and not 0 && waited.Elapsed < TimeSpan.FromSeconds(2))
        {
            Native.PostMessageW(window, Native.WM_CLOSE, 0, 0);
            Thread.Sleep(100);
        }
    }

    private static Settings Load()
    {
        try { return Settings.Load(); }
        catch (JsonException) { return new Settings(); } // the tray reports the mistake
    }

    // ---- moving clips to a new folder --------------------------------------

    /// <summary>Carries on after the window closes. While it's stuck it leaves the process free to exit, and the next window tries again.</summary>
    private void StartMoving()
    {
        if (_quit.IsCancellationRequested || Load().MoveClipsFrom.Count == 0) return;
        if (Interlocked.Exchange(ref _moving, 1) == 1) { _mover.Wake(); return; }
        Interlocked.Increment(ref _unfinished);
        _ = Task.Run(async () =>
        {
            var again = true;
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token, _stopMove.Token);
                await _mover.RunAsync(from => SaveSettings(s => s.MoveClipsFrom.RemoveAll(f => SamePath(f, from))), stop.Token);
                again = _move is null;
            }
            catch (OperationCanceledException) { ShowMove(null); }
            catch (Exception ex)
            {
                again = false;
                ShowMove((_move ?? new("", "", 0, 0, 0, 0)) with { State = "stuck", Problem = Uploader.Explain(ex) });
            }
            finally
            {
                Volatile.Write(ref _moving, 0);
                Interlocked.Decrement(ref _unfinished);
            }
            if (again) StartMoving(); // you may have chosen another folder just as it finished
        });
    }

    private void ShowMove(MoveProgress? move)
    {
        var (before, now) = (_move?.State == "moving", move?.State == "moving");
        _move = move;
        if (before != now) TellTray(now ? "moving-on" : "moving-off");
        Broadcast(new { type = "move", move });
    }

    private void StopMoving()
    {
        SaveSettings(s => s.MoveClipsFrom.Clear());
        Interlocked.Exchange(ref _stopMove, new()).Cancel();
        ShowMove(null);
    }

    /// <summary>What moving everything from the current folder would take.</summary>
    private static object MovePreview(string to)
    {
        var from = Settings.Load().ResolveOutputFolder();
        var files = ClipMover.Files(from, to);
        var bytes = files.Sum(f => f.Length);
        return new { count = files.Count, bytes, fits = ClipMover.Fits(from, to, bytes) };
    }

    // ---- clips from Medal --------------------------------------------------

    /// <summary>Where Medal's clips are and what importing them would take. The folder is null if it wasn't found, and then the page asks for it.</summary>
    private static object MedalPreview(string? folder)
    {
        folder ??= Medal.Locate();
        return folder is null ? new { folder }
            : !Medal.HasVideos(folder) ? new { folder, count = 0, already = 0, mkv = 0, unreadable = 0 }
            : Medal.Preview(folder, Path.GetFullPath(Load().ResolveOutputFolder()));
    }

    /// <summary>Carries on after the window closes. If BabaClips quits, importing again does the rest.</summary>
    private void StartImport(string folder, ImportChoice choice)
    {
        if (Load().MoveClipsFrom.Count > 0) throw new InvalidOperationException("Your clips are still moving to another folder. Import when that's done.");
        if (Interlocked.Exchange(ref _importing, 1) == 1) return;
        Interlocked.Increment(ref _unfinished);
        _import = new("importing", 0, 0, 0, 0, false);
        _ = Task.Run(async () =>
        {
            var (count, problem) = (0, (string?)null);
            var takenOut = 0;
            var missed = new List<MedalPost>();
            _missed = [];
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token, _stopImport.Token);
                (count, problem) = await _medal.RunAsync(folder, choice, _sending.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), n => takenOut = n, missed.Add, stop.Token);
            }
            catch (OperationCanceledException) { (count, problem) = (_import?.Done ?? 0, "You stopped it."); }
            catch (Exception ex) { (count, problem) = (_import?.Done ?? 0, Uploader.Explain(ex)); }
            finally
            {
                _import = null;
                _missed = [.. missed];
                Volatile.Write(ref _importing, 0);
                Broadcast(new { type = "import", count, takenOut, problem, missed = MissedView() });
                Broadcast(new { type = "clips" });
                Interlocked.Decrement(ref _unfinished);
            }
        });
    }

    private object MissedView() => _missed.Select(p => new { p.Id, p.Title, p.Game }).ToArray();

    /// <summary>Opens a post in the browser. Only ones on the list, so the page can't open anything else.</summary>
    private void OpenPost(string id)
    {
        if (_missed.FirstOrDefault(p => p.Id == id) is { Page: { } page } && MedalSite.IsPage(page) && OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
    }

    private void SaveSettings(Action<Settings> change)
    {
        lock (_changingSettings)
        {
            var s = Settings.Load();
            change(s);
            s.Save();
        }
    }

    private static bool SamePath(string a, string b) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    // ---- updates ---------------------------------------------------------

    private object UpdateView(string? problem = null) => new { type = "update", update = _update, looked = _lookedForUpdate, problem };

    /// <summary>Once each time the window opens and when you ask in Settings, so nothing goes online by itself while you play.</summary>
    /// <returns>What went wrong, or null. When the window opens, nobody hears about it: the next one tries again.</returns>
    private async Task<string?> LookForUpdateAsync()
    {
        if (!Updates.IsRelease) return null;
        try
        {
            var found = await Updates.FindAsync(_quit.Token);
            lock (_updateLock)
            {
                _lookedForUpdate = DateTime.Now;
                if (Volatile.Read(ref _updating) == 1) return null;
                if (found is not null)
                {
                    _newVersion = found;
                    _lockedFolder = Updates.LockedFolder();
                    ShowUpdate(_lockedFolder is null ? "available" : "locked");
                }
                else Broadcast(UpdateView());
            }
            return null;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is not null) { return "GitHub has the updates, but it can't answer right now. Try again later."; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return "Couldn't look for updates. Check your connection and try again."; }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException) { return "GitHub's answer about updates made no sense. Try again later."; }
    }

    private void ShowUpdate(string state, int percent = 0, string? problem = null)
    {
        _update = new { version = Updates.Text(_newVersion!.Version), state, percent, folder = _lockedFolder };
        Broadcast(UpdateView(problem));
    }

    /// <summary>Carries on after the window closes. Nothing you have running is touched until the tray quits.</summary>
    private void StartUpdate()
    {
        NewVersion update;
        lock (_updateLock)
        {
            if (_newVersion is null || _lockedFolder is not null || Interlocked.Exchange(ref _updating, 1) == 1) return;
            update = _newVersion;
            Interlocked.Increment(ref _unfinished);
            _updateFailed = null;
            ShowUpdate("downloading");
        }
        _ = Task.Run(async () =>
        {
            string? problem = null;
            try
            {
                var from = await Updates.PrepareAsync(update, percent => ShowUpdate("downloading", percent), _quit.Token);
                ShowUpdate("waiting");
                // Not while a game is captured, or while a trim, upload, move, import or conversion runs. The tray checks its own work.
                for (; _updateFailed is null; await Task.Delay(2000, _quit.Token))
                    if (Volatile.Read(ref _unfinished) == 1 && Volatile.Read(ref _preparing) == 0 && !Capturing())
                        TellTray("update " + from);
                problem = _updateFailed;
            }
            catch (OperationCanceledException) { } // the tray has quit, maybe to update
            catch (Exception ex) { problem = ex is HttpRequestException ? "Couldn't download the update. Check your connection and try again." : ex.Message; }
            finally
            {
                if (problem is not null) Updates.CleanUp();
                Volatile.Write(ref _updating, 0);
                if (problem is not null) ShowUpdate("available", problem: problem);
                Interlocked.Decrement(ref _unfinished);
            }
        });
    }

    // ---- requests --------------------------------------------------------

    private async Task AcceptAsync()
    {
        while (_http.IsListening)
        {
            HttpListenerContext context;
            try { context = await _http.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext c)
    {
        try
        {
            c.Response.Headers["Cache-Control"] = "no-store";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            var path = c.Request.Url!.AbsolutePath;

            // Another site could point its own name at this machine, so only answer to ours.
            if (c.Request.UserHostName != $"localhost:{_port}") { await Reply(c, 403, "Forbidden"); return; }

            if (path is "/" or "/app.js" or "/app.css" or "/app.ico" or "/opgg.png" or "/statlocker.png")
            {
                await Static(c, path == "/" ? "index.html" : path[1..]);
                return;
            }

            var given = c.Request.Headers["X-Token"] ?? c.Request.QueryString["k"] ?? "";
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(_token)))
            {
                await Reply(c, 403, "Forbidden");
                return;
            }

            var parts = path.Trim('/').Split('/');
            switch ((c.Request.HttpMethod, parts))
            {
                case ("GET", ["clips"]): await ReplyJson(c, new { clips = Clips(out var icons), icons, connected = AwsAccount.Exists, Load().ClipSeconds, Load().ClipHotkey, Load().ShowGameEvents, bookmarking = Load().RecordFullSessions,
                    games = Load().Games.Select(Uploader.ProgramName).Distinct() }); break;
                case ("GET", ["update"]): await ReplyJson(c, UpdateView()); break;
                case ("POST", ["update", "page"]):
                    Process.Start(new ProcessStartInfo(Updates.DownloadPage) { UseShellExecute = true })?.Dispose();
                    await ReplyJson(c, new { });
                    break;
                case ("POST", ["update", "look"]): await ReplyJson(c, UpdateView(await LookForUpdateAsync())); break;
                case ("POST", ["update"]): StartUpdate(); await ReplyJson(c, new { }); break;
                case ("POST", ["request"]):
                    await (await JsonSerializer.DeserializeAsync<FeatureRequest>(c.Request.InputStream, Json))!.SendAsync(_quit.Token);
                    await ReplyJson(c, new { });
                    break;
                case ("GET", ["status"]): await ReplyJson(c, new { status = _status, sharing = _sharing }); break;
                case ("POST", ["record"]): TellTray("record"); await ReplyJson(c, new { }); break;
                case ("GET", ["cleanup"]): await ReplyJson(c, CleanUpPreview(c.Request.QueryString)); break;
                case ("GET", ["settings"]): await ReplyJson(c, SettingsView(Settings.Load())); break;
                case ("POST", ["settings"]): await ChangeSettingsAsync(c); break;
                case ("POST", ["administrator"]): await ChangeAdministratorAsync(c); break;
                case ("GET", ["programs"]): await ReplyJson(c, Programs()); break;
                case ("POST", ["hotkeys", "listen"]): TellTray("hotkeys-off"); await ReplyJson(c, new { }); break;
                case ("POST", ["hotkeys", "resume"]): TellTray("hotkeys-on"); await ReplyJson(c, new { }); break;
                case ("GET", ["sharing"]): await ReplyJson(c, await SharingViewAsync()); break;
                case ("POST", ["connect"]): await ReplyJson(c, new { connected = await ConnectAsync() }); break;
                case ("POST", ["choose-folder"]): await ReplyJson(c, new { folder = await ChooseFolderAsync() }); break;
                case ("GET", ["move"]): await ReplyJson(c, MovePreview(c.Request.QueryString["to"]!)); break;
                case ("POST", ["move", "retry"]): StartMoving(); await ReplyJson(c, new { }); break;
                case ("POST", ["move", "stop"]): StopMoving(); await ReplyJson(c, new { }); break;
                case ("GET", ["medal"]): await ReplyJson(c, MedalPreview(c.Request.QueryString["folder"])); break;
                case ("POST", ["medal", "choose"]):
                    await ReplyJson(c, new { folder = await PickFolderAsync("Choose the folder with your Medal clips", Medal.Locate() ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)) });
                    break;
                case ("POST", ["medal", "import"]):
                    var wanted = (await JsonSerializer.DeserializeAsync<ImportRequest>(c.Request.InputStream, Json))!;
                    StartImport(wanted.Folder, new(wanted.Longest, wanted.Kinds, wanted.TakeOut));
                    await ReplyJson(c, new { });
                    break;
                case ("POST", ["medal", "open", var post]): OpenPost(post); await ReplyJson(c, new { }); break;
                case ("POST", ["medal", "stop"]):
                    Interlocked.Exchange(ref _stopImport, new()).Cancel();
                    await ReplyJson(c, new { });
                    break;
                case ("POST", ["settings-file"]):
                    if (OperatingSystem.IsWindows()) Process.Start("notepad.exe", $"\"{Settings.FilePath}\"")?.Dispose();
                    await ReplyJson(c, new { });
                    break;
                case ("GET", ["events"]): await EventsAsync(c); break;
                case ("GET", ["video", var id]):
                    var shown = PathOf(id);
                    Show(shown);
                    await VideoAsync(c, shown);
                    break;
                case ("GET", ["playable", var id]): await VideoAsync(c, Playable.Find(PathOf(id)) ?? throw new FileNotFoundException("That copy isn't there anymore.")); break;
                case ("POST", ["playable", var id]): await ReplyJson(c, new { ready = Prepare(id, PathOf(id)) }); break;
                case ("GET", ["sound", var id, var name]): await SoundAsync(c, PathOf(id), Uri.UnescapeDataString(name)); break;
                case ("GET", ["happened", var id]): await ReplyJson(c, new { events = GameEvents.Load(PathOf(id)) }); break;
                case ("GET", ["icon", var game]): await IconAsync(c, Uri.UnescapeDataString(game)); break;
                case ("GET", ["thumbnail", var id]): await ThumbnailAsync(c, PathOf(id)); break;
                case ("POST", ["trim", var id]): await TrimAsync(c, PathOf(id)); break;
                case ("POST", ["title", var id]):
                    Titles.Set(PathOf(id), (await JsonSerializer.DeserializeAsync<UploadRequest>(c.Request.InputStream, Json))?.Title ?? "");
                    await ReplyJson(c, new { });
                    break;
                case ("POST", ["combine"]): await CombineAsync(c); break;
                case ("POST", ["combine", "check"]): await CheckCombineAsync(c); break;
                case ("POST", ["combine", "stop"]): _stopCombining.Cancel(); await ReplyJson(c, new { }); break;
                case ("POST", ["upload", var id]): await StartUploadAsync(c, id, PathOf(id)); break;
                case ("POST", ["share"]): await ShareAllAsync(c); break;
                case ("POST", ["share", "stop"]): _stopSharing.Cancel(); await ReplyJson(c, new { }); break;
                case ("POST", ["unshare", var id]): await UnshareAsync(c, PathOf(id)); break;
                case ("POST", ["delete", var id]): await DeleteAsync(c, PathOf(id)); break;
                case ("POST", ["match", var id]):
                    await ReplyJson(c, new { notice = await OpenMatchAsync(PathOf(id), (await JsonSerializer.DeserializeAsync<MatchRequest>(c.Request.InputStream, Json))?.Time ?? 0) });
                    AddMatchLinks(); // it may have found matches for shared clips
                    break;
                case ("POST", ["reveal", var id]):
                    if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", $"/select,\"{PathOf(id)}\"")?.Dispose();
                    await ReplyJson(c, new { });
                    break;
                default: await Reply(c, 404, "Not found"); break;
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { } // the window went away
        catch (Exception ex)
        {
            var status = ex is FileNotFoundException ? 404 : 400;
            try { await ReplyJson(c, new { error = Uploader.Explain(ex) }, status); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private readonly ConcurrentDictionary<string, bool> _games = new(); // those the window shows
    private int _gettingIcons;

    /// <summary>The games whose icon is here. It gets the others when no game is on, and tells the page.</summary>
    private List<string> Icons(IEnumerable<string> games, Settings settings)
    {
        foreach (var game in games.Concat(settings.Games.Select(Uploader.ProgramName))) _games.TryAdd(game, true);
        List<string> Here() => _games.Keys.Where(g => GameIcons.Find(g) is not null).ToList();
        if (!Capturing() && Interlocked.Exchange(ref _gettingIcons, 1) == 0)
            _ = Task.Run(async () =>
            {
                try { if (await GameIcons.DownloadAsync(_games.Keys, Capturing, _quit.Token)) Broadcast(new { type = "icons", icons = Here() }); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException) { } // the next refresh tries again
                finally { Volatile.Write(ref _gettingIcons, 0); }
            });
        return Here();
    }

    private static async Task IconAsync(HttpListenerContext c, string game)
    {
        if (GameIcons.Find(game) is not { } file || await File.ReadAllBytesAsync(file) is var data && GameIcons.TypeOf(data) is not { } type) { await Reply(c, 404, ""); return; }
        c.Response.Headers["Cache-Control"] = "max-age=86400";
        c.Response.ContentType = type;
        await Send(c, data);
    }

    private string PathOf(string id) =>
        _paths.TryGetValue(id, out var path) && File.Exists(path) ? path : throw new FileNotFoundException("That clip isn't there anymore.");

    /// <param name="icons">The games whose own icon is here.</param>
    private List<ClipView> Clips(out List<string> icons)
    {
        var settings = Load();
        icons = [];
        var folder = new DirectoryInfo(settings.ResolveOutputFolder());
        Watch(folder.FullName);
        if (!folder.Exists) return [];
        var links = UploadHistory.Load();
        var characters = Characters.Load();
        var titles = Titles.Load();
        var bookmarks = Bookmarks.Load();
        var events = GameEvents.Names();
        var unknown = new List<(string Game, ClipFile File)>();
        var clips = new List<ClipView>();
        foreach (var f in folder.EnumerateFiles("*.mp4", SearchOption.AllDirectories))
        {
            var info = _info.TryGetValue(f.FullName, out var known) && known.Modified == f.LastWriteTimeUtc
                ? known.Info
                : (_info[f.FullName] = (f.LastWriteTimeUtc, Mp4.Read(f.FullName))).Info;
            if (info is null && BeingWritten(f.FullName))
            {
                _info.TryRemove(f.FullName, out _); // look again next time: Windows may not update the date
                continue;
            }

            var clip = View(f, info, links.GetValueOrDefault(f.FullName)?.Url, characters, titles, bookmarks, events);
            clips.Add(clip);
            if (info is null || Characters.IsCombined(f.FullName) || Characters.Made(f.FullName) is not { } made) continue;
            var file = new ClipFile(f.FullName, info.Seconds, made);
            if (!characters.TryGetValue(f.Name, out var played) || LacksMatch(clip.Game, file, played, characters) || (clip.Game == DeadlockMatches.Game && DeadlockMatches.Wanted(file, characters))) unknown.Add((clip.Game, file));
        }
        LookUpCharacters(unknown, settings.DeadlockNames);
        AddMatchLinks();
        icons = Icons(clips.Select(c => c.Game), settings);
        return clips.OrderByDescending(c => c.Saved).ToList();
    }

    /// <summary>
    /// A League clip that says who you played, but not in which match, or not when it started. Its log can be gone, so each file is
    /// only looked for once, unless its match may still be on. Clips from Medal can have the time of the post.
    /// A Deadlock trim gets the match from its original, once that has it.
    /// </summary>
    private bool LacksMatch(string game, ClipFile file, Played[] played, IReadOnlyDictionary<string, Played[]> known) =>
        (game == LeagueLogs.Game && played is [{ League: null or { Start: null } }] && !file.Path.Contains("(Medal)", StringComparison.Ordinal)
            && (_matchSought.TryAdd(file.Path, true) || DateTime.UtcNow - file.To < TimeSpan.FromHours(1)))
        || (game == DeadlockMatches.Game && MatchFromOriginal(file, known) is not null);

    private static Played[]? MatchFromOriginal(ClipFile file, IReadOnlyDictionary<string, Played[]> known) =>
        file.IsTrim && known.GetValueOrDefault(Characters.NameOf(file.Path)) is [{ Deadlock: null } now]
        && Characters.OfOriginal(file.Path, known) is [{ Deadlock: not null } original] && original.Character == now.Character ? [original] : null;

    /// <summary>
    /// Finds who you played in files that don't say yet. It only runs when the window refreshes, so never
    /// while you play with the window closed.
    /// </summary>
    private void LookUpCharacters(List<(string Game, ClipFile File)> files, bool askDeadlock)
    {
        if (files.Count == 0 || Interlocked.Exchange(ref _lookingUp, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            var changed = false;
            try
            {
                List<ClipFile> Of(string game) => files.Where(f => f.Game == game).Select(f => f.File).ToList();
                foreach (var find in new[] { () => FindLeague(Of(LeagueLogs.Game)), () => SiegeReplays.Find(Of(SiegeReplays.Game)) })
                    try
                    {
                        var found = find();
                        Characters.Set(found);
                        changed |= found.Count > 0;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // these clips keep their time for now

                if (askDeadlock) changed |= await LookUpDeadlockAsync(Of(DeadlockMatches.Game).Where(f => !f.IsTrim).ToList());

                var known = Characters.Load();
                var trims = files.Where(f => f.File.IsTrim)
                    .Select(f => (f.File.Path, Played: known.ContainsKey(Characters.NameOf(f.File.Path)) ? MatchFromOriginal(f.File, known) : Characters.OfOriginal(f.File.Path, known))).Where(t => t.Played is not null).ToDictionary(t => t.Path, t => t.Played!);
                Characters.Set(trims);
                changed |= trims.Count > 0;
            }
            catch (IOException) { } // the list couldn't be saved. The next refresh tries again.
            finally
            {
                Volatile.Write(ref _lookingUp, 0);
                if (changed) Broadcast(new { type = "clips" });
            }
        });
    }

    /// <summary>What a clip already says stays, because the logs have no score.</summary>
    private static Dictionary<string, Played[]> FindLeague(List<ClipFile> files)
    {
        var found = LeagueLogs.Find(files);
        if (found.Count == 0) return found;
        var known = Characters.Load();
        foreach (var (path, match) in found.ToArray())
            if (known.TryGetValue(Characters.NameOf(path), out var now))
            {
                if (now is [{ League: null or { Start: null } } only] && match[0].League is { } league) found[path] = [only with { League = league }];
                else found.Remove(path);
            }
        return found;
    }

    /// <summary>
    /// Opens the match on OP.GG or Statlocker, in the browser.
    /// </summary>
    /// <param name="time">Where you are in the recording, in seconds. It can hold several Deadlock matches.</param>
    /// <returns>What to tell you if it isn't the match itself that opens.</returns>
    private static async Task<string?> OpenMatchAsync(string path, double time)
    {
        var played = Characters.Load().GetValueOrDefault(Characters.NameOf(path)) ?? [];
        var (page, notice) = played is [{ League: { } league }] ? await LeaguePageAsync(path, league)
            : DeadlockMatches.At(played, (Characters.Made(path) ?? default).AddSeconds(time)) is { } number ? (DeadlockMatches.PageOf(number), null)
            : throw new InvalidOperationException("BabaClips doesn't know which match this is.");
        if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
        else Console.WriteLine(page);
        return notice;
    }

    private static async Task<(string Page, string? Notice)> LeaguePageAsync(string path, LeagueMatch match)
    {
        var name = MatchLinks.NameNow(Characters.Load(), match);
        var profile = (match with { OpGg = null }).PageOnOpGg(name) ?? throw new InvalidOperationException("OP.GG doesn't cover this League server.");
        if (match.OpGg is not null) return (match.PageOnOpGg(name)!, null);
        if (await MatchLinks.AskOpGgAsync(match) is not { } games) return (profile, "OP.GG couldn't say which match this is, so your profile is open there.");
        if (MatchLinks.Known(path) is { Link: { } found }) return (found.Page, null);
        return (profile, match.Start > games[0].Start ? "OP.GG doesn't have this match yet. Press Update on its page, then try again."
            : "OP.GG only tells BabaClips about your last 20 games, so your profile is open there instead.");
    }

    /// <summary>
    /// Adds the match to shared clips that went online without it. It runs when the window refreshes and never during a game.
    /// OP.GG is asked at most every ten minutes, because a match only appears there once someone updates a profile.
    /// </summary>
    private void AddMatchLinks()
    {
        if (Capturing() || Interlocked.Exchange(ref _addingMatches, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var ask = _askedOpGg is null || DateTime.UtcNow - _askedOpGg > TimeSpan.FromMinutes(10);
                if (ask) _askedOpGg = DateTime.UtcNow;
                await MatchLinks.AddMissingAsync(Load(), ask, _pages, _quit.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { } // the next refresh tries again
            finally { Volatile.Write(ref _addingMatches, 0); }
        });
    }

    /// <summary>Asks at most every two minutes.</summary>
    private async Task<bool> LookUpDeadlockAsync(List<ClipFile> files)
    {
        var now = Environment.TickCount64;
        if (files.Count == 0 || now < _nextLookup) return false;
        _nextLookup = now + 120_000;
        try { return await DeadlockMatches.LookUpAsync(files, CancellationToken.None); }
        catch (Exception)
        {
            // The site is down, or changed how it answers. Say so once, not on every refresh.
            if (Interlocked.Exchange(ref _lookupFailed, 1) == 0)
                Broadcast(new { type = "notice", message = "Couldn't look up your Deadlock matches, so those clips show their time for now." });
            return false;
        }
    }

    /// <summary>True while the recorder still has the file open.</summary>
    private static bool BeingWritten(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); // refused if anyone is writing
            return false;
        }
        catch (FileNotFoundException) { return true; }
        catch (IOException) { return true; }
    }

    private ClipView View(FileInfo f, Mp4Info? info, string? url, Dictionary<string, Played[]> characters, Dictionary<string, string> titles,
        Dictionary<string, double[]> bookmarks, HashSet<string> events)
    {
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(f.FullName)))[..16];
        _paths[id] = f.FullName;
        var name = Path.GetFileNameWithoutExtension(f.Name);
        var played = characters.GetValueOrDefault(f.Name) ?? [];
        return new ClipView(id, name, Uploader.GameName(f.FullName),
            name.StartsWith("Session ") ? "session" : name.Contains("(trim") ? "trim" : Characters.IsCombined(name) ? "combined" : "clip",
            f.LastWriteTimeUtc, f.Length, info?.Seconds, info?.Width ?? 1920, info?.Height ?? 1080, url,
            played, Characters.Describe(played), info?.Hevc ?? false, titles.GetValueOrDefault(f.Name),
            bookmarks.GetValueOrDefault(f.Name)?.Order().ToArray() ?? [], info?.Frame, info?.Sounds ?? [], events.Contains(f.Name));
    }

    /// <summary>Remembers which clip is in the player, and stops preparing the one before it.</summary>
    private void Show(string path)
    {
        if (Interlocked.Exchange(ref _showing, path) == path) return;
        Interlocked.Exchange(ref _stopPreparing, new()).Cancel();
        Sound.Forget();
        TellInUse();
    }

    /// <summary>Makes a copy the page can play. It hears how that goes.</summary>
    /// <returns>True if there is one already.</returns>
    private bool Prepare(string id, string path)
    {
        Show(path);
        if (Playable.Find(path) is not null) return true;
        var stop = _stopPreparing;
        Interlocked.Increment(ref _preparing);
        _ = Task.Run(async () =>
        {
            try
            {
                await Playable.MakeAsync(path, p => Broadcast(new { type = "preparing", id, percent = p }), stop.Token);
                Broadcast(new { type = "preparing", id, ready = true });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Broadcast(new { type = "preparing", id, problem = ex.Message }); }
            finally { Interlocked.Decrement(ref _preparing); }
        });
        return false;
    }

    // ---- actions ---------------------------------------------------------

    /// <param name="Levels">For a new mix: each sound by its name, and how loud, with 1 for as it was.</param>
    private sealed record TrimRequest(double Start, double End, Dictionary<string, double>? Levels = null, string? Title = null, string? TitleBefore = null);
    private sealed record ImportRequest(string Folder, double? Longest, MedalKind[] Kinds, bool TakeOut);
    private sealed record UploadRequest(string? Title);
    private sealed record MatchRequest(double Time);
    private sealed record ShareRequest(string[] Ids);

    private async Task TrimAsync(HttpListenerContext c, string path)
    {
        var request = (await JsonSerializer.DeserializeAsync<TrimRequest>(c.Request.InputStream, Json))!;
        var stem = Path.GetFileNameWithoutExtension(path);
        if (stem.StartsWith("Session ")) stem = "Clip " + stem["Session ".Length..]; // a piece of a session is a clip
        var cut = stem.IndexOf(" (trim", StringComparison.Ordinal);
        if (cut > 0) stem = stem[..cut];

        string target;
        for (var n = 1; ; n++)
        {
            target = Path.Combine(Path.GetDirectoryName(path)!, $"{stem} (trim{(n == 1 ? "" : $" {n}")}).mp4");
            if (!File.Exists(target)) break;
        }
        Interlocked.Increment(ref _unfinished);
        try
        {
            Mp4Cutter.MakeSound? mix = null;
            if (request.Levels is { } wanted)
            {
                var levels = Sound.LevelsFor(path, wanted);
                mix = (start, end) => Playable.MixAsync(path, Sound.Describe(start, end, levels), percent => Broadcast(new { type = "mixing", percent }), CancellationToken.None);
            }
            await Mp4Cutter.CutAsync(path, target, request.Start, request.End, CancellationToken.None, mix);
            Characters.CopyToTrim(path, target, request.Start, request.End);
            if (string.IsNullOrWhiteSpace(request.Title)) Titles.CopyToTrim(path, target);
            else Titles.MoveToTrim(path, target, request.Title, request.TitleBefore);
            Bookmarks.CopyToTrim(path, target, request.Start, request.End);
            GameEvents.CopyToTrim(path, target, request.Start, request.End);
        }
        finally { Interlocked.Decrement(ref _unfinished); }
        await ReplyJson(c, View(new FileInfo(target), Mp4.Read(target), null, Characters.Load(), Titles.Load(), Bookmarks.Load(), GameEvents.Names()));
    }

    // ---- several clips in one ----------------------------------------------

    /// <summary>Which of these fit together, before you press Combine.</summary>
    private async Task CheckCombineAsync(HttpListenerContext c)
    {
        var ids = (await JsonSerializer.DeserializeAsync<ShareRequest>(c.Request.InputStream, Json))!.Ids;
        var formats = await Mp4Joiner.CompareAsync([.. ids.Select(PathOf)], _quit.Token);
        await ReplyJson(c, new { clips = ids.Zip(formats, (id, f) => new { id, f.Problem }) });
    }

    /// <summary>Makes one clip of several, in the order given. It goes on if the window closes, like a trim.</summary>
    private async Task CombineAsync(HttpListenerContext c)
    {
        var clips = (await JsonSerializer.DeserializeAsync<ShareRequest>(c.Request.InputStream, Json))!.Ids.Select(PathOf).ToList();
        if (clips.Count < 2) throw new InvalidDataException("Choose at least two clips.");
        if (Interlocked.Exchange(ref _combining, 1) == 1) throw new InvalidOperationException("Other clips are still being combined. Try again when that's done.");
        Interlocked.Increment(ref _unfinished);
        var stop = _stopCombining = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        foreach (var clip in clips) Hold(clip);
        TellInUse();
        try
        {
            var folder = Path.GetDirectoryName(clips[0])!;
            if (SafeCopy.Free(folder) is { } free && free - SafeCopy.KeepFree < clips.Sum(clip => new FileInfo(clip).Length))
                throw new IOException("There isn't enough room on the drive for the combined clip.");
            string target;
            for (var n = 1; ; n++)
            {
                target = Path.Combine(folder, $"Clip {DateTime.Now:yyyy-MM-dd HH-mm-ss} (combined{(n == 1 ? "" : $" {n}")}).mp4");
                if (!File.Exists(target)) break;
            }
            var begins = await Mp4Joiner.JoinAsync(clips, target, Playable.StartOfAsync, percent => Broadcast(new { type = "combining", percent }), stop.Token);
            Characters.CopyToCombined(clips, target);
            Bookmarks.CopyToCombined(clips, target, begins);
            GameEvents.CopyToCombined(clips, target, begins);
            await ReplyJson(c, View(new FileInfo(target), Mp4.Read(target), null, Characters.Load(), Titles.Load(), Bookmarks.Load(), GameEvents.Names()));
        }
        catch (OperationCanceledException) { await ReplyJson(c, new { stopped = true }); }
        finally
        {
            foreach (var clip in clips) LetGo(clip);
            TellInUse();
            Volatile.Write(ref _combining, 0);
            Interlocked.Decrement(ref _unfinished);
        }
    }

    private async Task StartUploadAsync(HttpListenerContext c, string id, string path)
    {
        var title = (await JsonSerializer.DeserializeAsync<UploadRequest>(c.Request.InputStream, Json))?.Title?.Trim();
        if (!AwsAccount.Exists)
            throw new InvalidOperationException("Connect first, in Settings under Sharing.");
        if (!string.IsNullOrEmpty(title)) Titles.Set(path, title);
        Interlocked.Increment(ref _unfinished);
        Hold(path);
        TellInUse();
        await ReplyJson(c, new { });

        _ = Task.Run(async () =>
        {
            await _uploads.WaitAsync(); // one at a time
            try
            {
                var (url, warning) = await UploadAsync(path, title, _quit.Token, (percent, preparing) => Broadcast(new { type = "progress", id, percent, preparing }));
                Broadcast(new { type = "uploaded", id, url, warning });
            }
            catch (Exception ex) { Broadcast(new { type = "failed", id, message = Uploader.Explain(ex) }); }
            finally
            {
                _uploads.Release();
                LetGo(path);
                TellInUse();
                Interlocked.Decrement(ref _unfinished);
            }
        });
    }

    private async Task<(string Url, string? Warning)> UploadAsync(string path, string? title, CancellationToken cancel, Action<int, bool> progress)
    {
        var settings = Load();
        var thumbnail = await ThumbnailOf(path);
        if (string.IsNullOrWhiteSpace(title)) title = Characters.Describe(Characters.Load().GetValueOrDefault(Characters.NameOf(path)) ?? []);
        var (clip, warning) = await new Uploader(AwsAccount.Load(), settings)
            .UploadAsync(path, thumbnail, title, p => progress(p, false), cancel, p => progress(p, true));
        UploadHistory.Set(path, clip);
        return (clip.Url, warning);
    }

    private void Hold(string path) => _sending.AddOrUpdate(path, 1, (_, n) => n + 1);
    private void LetGo(string path)
    {
        if (_sending.AddOrUpdate(path, 0, (_, n) => n - 1) <= 0) _sending.TryRemove(path, out _);
    }

    /// <summary>Shares several clips, one after another, also after the window closes. Between two clips it waits while a game is captured.</summary>
    private async Task ShareAllAsync(HttpListenerContext c)
    {
        var ids = (await JsonSerializer.DeserializeAsync<ShareRequest>(c.Request.InputStream, Json))!.Ids;
        if (!AwsAccount.Exists) throw new InvalidOperationException("Connect first, in Settings under Sharing.");
        var clips = ids.Distinct().Select(id => (Id: id, Path: PathOf(id))).ToList();
        if (Interlocked.Exchange(ref _sharingAll, 1) == 1) throw new InvalidOperationException("Other clips are still being shared. Try again when that's done.");
        Interlocked.Increment(ref _unfinished);
        var stop = _stopSharing = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        foreach (var clip in clips) Hold(clip.Path);
        TellInUse();
        ShowSharing(new(0, clips.Count, 0, false, false, [.. clips.Select(clip => clip.Id)]));
        await ReplyJson(c, new { });

        _ = Task.Run(async () =>
        {
            var urls = new List<string>();
            var titles = Titles.Load();
            string? problem = null, warning = null;
            var held = new Queue<(string Id, string Path)>(clips);
            try
            {
                while (held.TryPeek(out var clip))
                {
                    var now = new SharingProgress(clips.Count - held.Count, clips.Count, 0, false, false, [.. held.Select(h => h.Id)]);
                    ShowSharing(now);
                    for (; Capturing(); await Task.Delay(2000, stop.Token))
                        if (!_sharing!.Waiting) ShowSharing(now with { Waiting = true });
                    await _uploads.WaitAsync(stop.Token); // for one you shared by itself
                    try
                    {
                        // It may have got a link since you chose it.
                        if (UploadHistory.Load().TryGetValue(clip.Path, out var known)) urls.Add(known.Url);
                        else
                        {
                            var (url, full) = await UploadAsync(clip.Path, titles.GetValueOrDefault(Characters.NameOf(clip.Path)), stop.Token,
                                (percent, preparing) => ShowSharing(now with { Percent = percent, Preparing = preparing }));
                            urls.Add(url);
                            warning = full ?? warning;
                            Broadcast(new { type = "clips" });
                        }
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested) { problem ??= Uploader.Explain(ex); } // the others may still work
                    finally { _uploads.Release(); }
                    held.Dequeue();
                    LetGo(clip.Path);
                    TellInUse();
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { problem = Uploader.Explain(ex); }
            finally
            {
                var stopped = stop.IsCancellationRequested;
                foreach (var clip in held) LetGo(clip.Path);
                TellInUse();
                _sharing = null;
                Volatile.Write(ref _sharingAll, 0);
                Broadcast(new { type = "sharing", urls, total = clips.Count, problem, warning, stopped });
                Interlocked.Decrement(ref _unfinished);
            }
        });
    }

    private void ShowSharing(SharingProgress sharing) => Broadcast(new { type = "sharing", sharing = _sharing = sharing });

    private async Task UnshareAsync(HttpListenerContext c, string path)
    {
        if (UploadHistory.Load().TryGetValue(path, out var clip))
        {
            if (!AwsAccount.Exists) throw new InvalidOperationException("Connect first, in Settings under Sharing. Only your key can unshare a clip.");
            await _pages.WaitAsync();
            try
            {
                await new Uploader(AwsAccount.Load(), Load()).RemoveAsync(clip.Url, CancellationToken.None);
                UploadHistory.Set(path, null);
            }
            finally { _pages.Release(); }
        }
        await ReplyJson(c, new { });
    }

    private async Task DeleteAsync(HttpListenerContext c, string path)
    {
        if (Mp4.Read(path) is { Hevc: true }) Playable.Forget(path);
        if (OperatingSystem.IsWindows()) Shell.Recycle(path);
        else File.Delete(path);
        await ReplyJson(c, new { });
    }

    /// <summary>So the tray doesn't delete a file you're watching, trimming or sharing to make room.</summary>
    private void TellInUse() => TellTray("using " + JsonSerializer.Serialize(InUse()));

    private HashSet<string> InUse()
    {
        var paths = new HashSet<string>(_sending.Keys, StringComparer.OrdinalIgnoreCase);
        if (_showing is { } path) paths.Add(path);
        return paths;
    }

    /// <summary>Asks for the key file and keeps the key if it works.</summary>
    /// <returns>False if you didn't choose a file.</returns>
    private async Task<bool> ConnectAsync()
    {
        var file = await PickAsync(() => OperatingSystem.IsWindows()
            ? Shell.PickCsvAsync(Native.FindClipWindow(), "Choose the key file for sharing clips (.csv)")
            : Task.FromResult(Environment.GetEnvironmentVariable("BABACLIPS_TEST_KEY")));
        if (file is null) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (await AwsAccount.FromCsvAsync(file, timeout.Token)).Save();
        return true;
    }

    /// <summary>How full the space for shared clips is. Only asked when Settings opens, because AWS has to be asked.</summary>
    private static async Task<object> SharingViewAsync()
    {
        if (!AwsAccount.Exists) return new { connected = false };
        var account = AwsAccount.Load();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var used = await new Aws(account.AccessKeyId, account.SecretAccessKey, account.Bucket).TotalBytesAsync(account.CountedPrefix, timeout.Token);
        return new { connected = true, used, limitGb = account.LimitGb(Load()) };
    }

    /// <summary>What would be deleted right away if you chose these limits.</summary>
    private object CleanUpPreview(System.Collections.Specialized.NameValueCollection query)
    {
        var s = Settings.Load();
        if (int.TryParse(query["folderLimitGb"], out var gb)) s.FolderLimitGb = CheckLimit(gb);
        if (int.TryParse(query["keepSessionsDays"], out var days)) s.KeepSessionsDays = Math.Clamp(days, 0, 365);
        var from = query["moveClips"] == "true" ? s.ResolveOutputFolder() : null;
        if (query["outputFolder"] is { Length: > 0 } folder) s.OutputFolder = folder;
        var result = Storage.Preview(s, InUse(), from);
        return new { result.Recordings, result.Clips, result.Bytes, result.StillOver };
    }

    private static int CheckLimit(int gb) =>
        gb is 0 or (>= Storage.SmallestLimitGb and <= 100_000) ? gb : throw new InvalidDataException($"The limit has to be at least {Storage.SmallestLimitGb} GB.");

    private static object? StorageView(Settings s)
    {
        var folder = s.ResolveOutputFolder();
        long? free = null;
        try { free = new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { } // a network folder
        try
        {
            var u = Storage.Measure(folder);
            return new { u.Recordings, u.Clips, u.Kept, u.Imported, u.Total, free };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new { problem = ex.Message, free }; }
    }

    // ---- settings --------------------------------------------------------

    // The tray started us and reads our stdout. It owns the hotkeys, so it has to let go of them
    // while you press a new one, or it would act on the key and the window would never see it.
    private static void TellTray(string message)
    {
        if (Environment.GetEnvironmentVariable("BABACLIPS_NO_WINDOW") is null) Console.WriteLine(message);
    }

    private object SettingsView(Settings s)
    {
        var (width, height) = OperatingSystem.IsWindows() ? Native.MonitorSize(0, Native.MONITOR_DEFAULTTOPRIMARY) : (2560, 1440);
        var (outWidth, outHeight) = Engine.FitHeight(width, height, s.MaxHeight);
        return new
        {
            s.ClipHotkey, s.RecordHotkey, s.ClipSeconds, s.RecordFullSessions, s.KeepSessionsDays, s.FolderLimitGb,
            storage = StorageView(s), move = _move, import = _import, missed = MissedView(),
            s.MaxHeight, s.Fps, s.Quality, s.BitrateMbps, s.Microphone, s.VoiceApp, s.DeadlockNames, s.MatchLinks,
            s.DesktopSound, s.MicrophoneDevice, microphones = MicrophonesView(s),
            games = s.Games.Select(g => new { exe = g, name = Uploader.ProgramName(g) }),
            screen = new { width, height },
            output = new { width = outWidth, height = outHeight, kbps = s.BitrateKbps(outWidth, outHeight) },
            bitrates = new[] { "small", "standard", "high", "custom" }.ToDictionary(q => q, q => s.BitrateKbps(q, outWidth, outHeight)),
            folder = s.ResolveOutputFolder(),
            s.ClipPopup, s.ClipSound,
            administrator = new { on = Administrator.IsOn(s), now = Environment.IsPrivilegedProcess },
            version = Updates.IsRelease ? Updates.Text(Updates.Current) : null,
            s.GpuIndex, cards = GraphicsCards.All.Select(c => new { index = c.Index, name = c.Name }),
        };
    }

    private static object MicrophonesView(Settings s)
    {
        var (_, name, reason) = Microphones.Choose(s.VoiceChat);
        return new { all = Microphones.All().Select(m => new { id = m.Id, name = m.Name }), name, reason = reason.ToString() };
    }

    private static IEnumerable<object> Programs()
    {
        if (!OperatingSystem.IsWindows()) return [new { exe = "Overwatch.exe", name = "Overwatch" }];
        string[] never = ["explorer.exe", "msedge.exe", "BabaClips.exe", "dotnet.exe", "ApplicationFrameHost.exe", "TextInputHost.exe", "SystemSettings.exe"];
        return Native.OpenPrograms().Except(never, StringComparer.OrdinalIgnoreCase)
            .Select(e => new { exe = e, name = Uploader.ProgramName(e) });
    }

    /// <summary>Takes any subset of the settings the page may change, checks them, and saves.</summary>
    private async Task ChangeSettingsAsync(HttpListenerContext c)
    {
        using var change = await JsonDocument.ParseAsync(c.Request.InputStream);
        var root = change.RootElement;
        SaveSettings(s =>
        {
            var before = s.ResolveOutputFolder();
            Apply(s, root);
            if (SamePath(before, s.ResolveOutputFolder())) return;
            if (root.TryGetProperty("moveClips", out var move) && move.GetBoolean() && !s.MoveClipsFrom.Exists(f => SamePath(f, before)))
                s.MoveClipsFrom.Add(Path.GetFullPath(before));
            s.MoveClipsFrom.RemoveAll(f => SamePath(f, s.ResolveOutputFolder()));
        });
        StartMoving();
        if (root.TryGetProperty("clipPopup", out var popup) && popup.GetBoolean()) TellTray("show-popup");
        if (root.TryGetProperty("clipSound", out var sound) && sound.GetBoolean()) TellTray("play-sound");
        Icons([], Settings.Load()); // for a game you just added
        await ReplyJson(c, SettingsView(Settings.Load()));
    }

    private async Task ChangeAdministratorAsync(HttpListenerContext c)
    {
        using var change = await JsonDocument.ParseAsync(c.Request.InputStream);
        if (OperatingSystem.IsWindows()) await Administrator.ChangeAsync(change.RootElement.GetProperty("on").GetBoolean());
        await ReplyJson(c, SettingsView(Settings.Load()));
    }

    private static void Apply(Settings s, JsonElement change)
    {
        foreach (var p in change.EnumerateObject())
            switch (p.Name)
            {
                case "clipHotkey": s.ClipHotkey = CheckHotkey(p.Value.GetString()!, s.RecordHotkey, required: true); break;
                case "recordHotkey": s.RecordHotkey = CheckHotkey(p.Value.GetString()!, s.ClipHotkey, required: false); break;
                case "clipPopup": s.ClipPopup = p.Value.GetBoolean(); break;
                case "showGameEvents": s.ShowGameEvents = p.Value.GetBoolean(); break;
                case "clipSound": s.ClipSound = p.Value.GetBoolean(); break;
                case "clipSeconds": s.ClipSeconds = Math.Clamp(p.Value.GetInt32(), 5, 600); break;
                case "recordFullSessions": s.RecordFullSessions = p.Value.GetBoolean(); break;
                case "folderLimitGb": s.FolderLimitGb = CheckLimit(p.Value.GetInt32()); break;
                case "outputFolder": s.OutputFolder = CheckFolder(p.Value.GetString()!); break;
                case "moveClips": break; // goes with outputFolder
                case "keepSessionsDays": s.KeepSessionsDays = Math.Clamp(p.Value.GetInt32(), 0, 365); break;
                case "maxHeight": s.MaxHeight = Math.Clamp(p.Value.GetInt32(), 0, 4320); break;
                case "fps": s.Fps = Math.Clamp(p.Value.GetInt32(), 15, 240); break;
                case "gpuIndex": s.GpuIndex = Math.Clamp(p.Value.GetInt32(), 0, 15); break;
                case "quality" when p.Value.GetString() is "small" or "standard" or "high" or "custom": s.Quality = p.Value.GetString()!; break;
                case "microphone": s.Microphone = p.Value.GetBoolean(); break;
                case "microphoneDevice" when p.Value.GetString() is { Length: > 0 and < 500 } id: s.MicrophoneDevice = id; break;
                case "desktopSound": s.DesktopSound = p.Value.GetBoolean(); break;
                case "matchLinks": s.MatchLinks = p.Value.GetBoolean(); break;
                case "deadlockNames": s.DeadlockNames = p.Value.GetBoolean(); break;
                case "voiceApp": s.VoiceApp = p.Value.GetString()!.Trim(); break;
                case "addGame" when p.Value.GetString() is { Length: > 4 } exe && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase):
                    if (!s.Games.Contains(exe, StringComparer.OrdinalIgnoreCase)) s.Games.Add(exe);
                    break;
                case "removeGame": s.Games.RemoveAll(g => g.Equals(p.Value.GetString(), StringComparison.OrdinalIgnoreCase)); break;
                default: throw new InvalidDataException($"BabaClips can't change \"{p.Name}\" to that.");
            }
    }

    /// <summary>Asks for a folder. Null if you cancel or pick the current one. Nothing changes until the page saves it.</summary>
    private async Task<string?> ChooseFolderAsync()
    {
        var current = Settings.Load().ResolveOutputFolder();
        if (await PickFolderAsync("Choose where BabaClips saves clips", current) is not { } picked) return null;
        var folder = Storage.FolderFor(picked);
        return folder.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(current)), StringComparison.OrdinalIgnoreCase) ? null : folder;
    }

    private Task<string?> PickFolderAsync(string title, string startIn) =>
        PickAsync(() => OperatingSystem.IsWindows()
        ? Shell.PickFolderAsync(Native.FindClipWindow(), title, startIn)
        : Task.FromResult(Environment.GetEnvironmentVariable("BABACLIPS_TEST_FOLDER")));

    private async Task<string?> PickAsync(Func<Task<string?>> pick)
    {
        if (Interlocked.Exchange(ref _choosing, 1) == 1) return null; // it's open already
        try { return await pick(); }
        finally { Volatile.Write(ref _choosing, 0); }
    }

    /// <summary>Makes the folder and tries writing to it, so you hear about a problem now and not after a match.</summary>
    private static string CheckFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new InvalidDataException("Choose a folder on a drive.");
        if (Storage.IsProgramFolder(folder) || SafeCopy.IsInside(folder, AppContext.BaseDirectory)) throw new InvalidDataException("BabaClips itself is in that folder. Choose another one for your clips.");
        try
        {
            Directory.CreateDirectory(folder);
            using (new FileStream(Path.Combine(folder, $".{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"BabaClips can't save files in {folder}. Choose another folder.");
        }
        return folder;
    }

    private static string CheckHotkey(string text, string other, bool required)
    {
        if (text == "" && !required) return "";
        if (!Hotkey.TryParse(text, out var key)) throw new InvalidDataException("That key can't be used. Try another one.");
        if (key.Key == 0x7B && !key.HasModifiers) throw new InvalidDataException("Windows keeps F12 for itself. Try another key.");
        if (Hotkey.TryParse(other, out var taken) && taken == key) throw new InvalidDataException("BabaClips already uses that key for something else.");

        // Claim it for an instant to find out whether another program has it.
        if (OperatingSystem.IsWindows())
        {
            if (!Native.RegisterHotKey(0, 1, key)) throw new InvalidDataException("Another program already uses that key. Try a different one.");
            Native.UnregisterHotKey(0, 1);
        }
        return text;
    }

    // ---- media -----------------------------------------------------------

    /// <summary>A few seconds of one of the clip's sounds. The page mixes them.</summary>
    private static async Task SoundAsync(HttpListenerContext c, string path, string name)
    {
        var from = double.Parse(c.Request.QueryString["from"] ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        if (await Sound.PieceAsync(path, name, from, CancellationToken.None) is not { } piece) { c.Response.StatusCode = 204; c.Response.Close(); return; }
        c.Response.ContentType = "audio/aac";
        c.Response.Headers["X-Start"] = piece.Start.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        c.Response.ContentLength64 = piece.Data.Length;
        await c.Response.OutputStream.WriteAsync(piece.Data);
        c.Response.Close();
    }

    internal static async Task VideoAsync(HttpListenerContext c, string path)
    {
        // Sharing "delete" lets a clip go to the Recycle Bin while its preview is open.
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        long start = 0, end = file.Length - 1;
        if (c.Request.Headers["Range"] is { } header && header.StartsWith("bytes=") && header["bytes=".Length..].Split('-') is [var from, var to])
        {
            if (from == "") start = Math.Max(0, file.Length - long.Parse(to));
            else
            {
                start = long.Parse(from);
                if (to != "") end = Math.Min(end, long.Parse(to));
            }
            if (start > end)
            {
                c.Response.Headers["Content-Range"] = $"bytes */{file.Length}";
                await Reply(c, 416, "");
                return;
            }
            c.Response.StatusCode = 206;
            c.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{file.Length}";
        }
        c.Response.ContentType = "video/mp4";
        c.Response.Headers["Accept-Ranges"] = "bytes";
        c.Response.ContentLength64 = end - start + 1;
        file.Position = start;
        await Mp4.CopyBytes(file, c.Response.OutputStream, end - start + 1, CancellationToken.None);
        c.Response.Close();
    }

    private async Task ThumbnailAsync(HttpListenerContext c, string path)
    {
        if (await ThumbnailOf(path) is not { } jpeg) { await Reply(c, 404, ""); return; }
        c.Response.Headers["Cache-Control"] = "max-age=86400";
        c.Response.ContentType = "image/jpeg";
        await Send(c, jpeg);
    }

    private async Task<byte[]?> ThumbnailOf(string path)
    {
        await _thumbnails.WaitAsync();
        try
        {
            return (OperatingSystem.IsWindows() ? Shell.VideoThumbnail(path) : null)
                ?? (Mp4.Read(path) is { Hevc: true } ? await Playable.PictureAsync(path) : null);
        }
        finally { _thumbnails.Release(); }
    }

    // ---- events ----------------------------------------------------------

    private async Task EventsAsync(HttpListenerContext c)
    {
        var id = Guid.NewGuid();
        using var queue = new BlockingCollection<string>();
        c.Response.ContentType = "text/event-stream";
        c.Response.SendChunked = true;
        _listeners[id] = queue;
        try
        {
            while (_http.IsListening)
            {
                var message = queue.TryTake(out var m, 2000) ? $"data: {m}\n\n" : ": still here\n\n";
                await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(message)); // fails once the window has closed
                await c.Response.OutputStream.FlushAsync();
            }
        }
        finally { _listeners.TryRemove(id, out _); }
    }

    private void Broadcast(object message)
    {
        var text = JsonSerializer.Serialize(message, Json);
        foreach (var queue in _listeners.Values)
            try { queue.Add(text); }
            catch (ObjectDisposedException) { }
    }

    // ---- replies ---------------------------------------------------------

    private static async Task Static(HttpListenerContext c, string name)
    {
        await using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name == "app.ico" ? "icons.app.ico" : $"ui.{name}")!;
        var data = new byte[resource.Length];
        await resource.ReadExactlyAsync(data);
        c.Response.ContentType = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".png" => "image/png",
            _ => "image/x-icon",
        };
        c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'";
        await Send(c, data);
    }

    private static Task ReplyJson(HttpListenerContext c, object value, int status = 200)
    {
        c.Response.StatusCode = status;
        c.Response.ContentType = "application/json";
        return Send(c, JsonSerializer.SerializeToUtf8Bytes(value, Json));
    }

    private static Task Reply(HttpListenerContext c, int status, string text)
    {
        c.Response.StatusCode = status;
        return Send(c, Encoding.UTF8.GetBytes(text));
    }

    private static async Task Send(HttpListenerContext c, byte[] data)
    {
        c.Response.ContentLength64 = data.Length;
        await c.Response.OutputStream.WriteAsync(data);
        c.Response.Close();
    }
}
