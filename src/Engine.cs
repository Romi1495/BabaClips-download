using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ObsKit.NET;
using ObsKit.NET.Core;
using ObsKit.NET.Encoders;
using ObsKit.NET.Native.Types;
using ObsKit.NET.Outputs;
using ObsKit.NET.Platform;
using ObsKit.NET.Sources;

namespace BabaClips;

/// <summary>
/// The capture process. Reads commands on stdin ("clip", "bookmark", "record", "stop") and writes events
/// on stdout prefixed with '@'. Anything else on stdout/stderr is OBS log output.
/// </summary>
internal static class Engine
{
    internal const int AudioKbps = 160;
    private const string DesktopTrack = "Desktop";
    private const int RecordingStopTimeoutMs = 30_000;
    private const int ReplayStopTimeoutMs = 5_000;

    /// <summary>Longest a clean shutdown can take. The tray kills the engine after this.</summary>
    public static readonly TimeSpan MaxShutdown = TimeSpan.FromSeconds(45);

    private static string? _adapterName; // the graphics card OBS runs on
    private static int _adapterIndex;
    private static readonly object OutLock = new();

    public static int Run(CaptureTarget target)
    {
        // The default pipe encoding on Windows is the OEM code page, which mangles non-ASCII paths.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.SetOut(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true }));
        Console.SetError(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true }));

        try
        {
            RunCore(target, target.IsTest ? GraphicsTest.EngineSettings(target) : Settings.Load());
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Send("error", ex.Message);
            return 1;
        }
    }

    private static void Send(string evt, string data = "")
    {
        lock (OutLock)
            Console.Out.WriteLine($"@{evt} {data.ReplaceLineEndings(" ")}");
    }

    private static void RunCore(CaptureTarget target, Settings settings)
    {
        Obs.AutoDispose = false; // we start and stop the recording output repeatedly

        var (outWidth, outHeight) = FitHeight(target.Width, target.Height, settings.MaxHeight);
        using var obs = InitializeObs(target, settings, outWidth, outHeight);

        // ---- video ----
        using var scene = Obs.Scenes.Create("capture");
        using var video = CreateVideoSource(target);
        scene.AddSource(video).SetBounds(ObsBoundsType.ScaleInner, target.Width, target.Height);
        Obs.SetOutputSource(scene);

        // ---- audio: track 1 is the full mix (what players and browsers use), then one per source ----
        var audio = CreateAudioSources(target, settings);
        // The desktop's sound has the game and the voice chat in it already. In the mix as well, they'd be heard twice.
        var desktop = audio.Find(a => a.Name == DesktopTrack);
        for (var i = 0; i < audio.Count; i++)
        {
            if (desktop is null || audio[i] == desktop) audio[i].SetAudioTracks(1, i + 2);
            else audio[i].SetAudioTracks(i + 2);
            Obs.SetOutputSource((uint)(i + 1), audio[i]);
        }
        var tracks = audio.Select((a, i) => a.Name ?? $"Track {i + 2}").ToList();
        MicrophoneTrack? microphone = null;
        if (settings.Microphone && !target.IsTest && OperatingSystem.IsWindows())
        {
            tracks.Add("Microphone"); // also while it isn't open, because a recording can't get a track later
            microphone = new MicrophoneTrack(settings.MicrophoneDevice, settings.VoiceChat, (uint)tracks.Count, tracks.Count + 1);
        }

        // ---- encoders: shared, so a full recording plus the replay buffer still encodes only once ----
        var kbps = settings.BitrateKbps(outWidth, outHeight);
        var available = Environment.GetEnvironmentVariable("BABACLIPS_TEST_ENCODERS")?.Split(',') ?? [.. Obs.EnumerateEncoderTypes()];
        _adapterName ??= Environment.GetEnvironmentVariable("BABACLIPS_TEST_CARD"); // OBS only names it on Windows
        var candidates = new Queue<string>(target.TestEncoder.Length > 0 ? [target.TestEncoder] : VideoEncoders.Order(available.Except(target.BrokenEncoders.Split(',')), _adapterName));
        var encoderId = candidates.Dequeue();
        var videoEncoder = VideoEncoders.Create(encoderId, kbps, _adapterName, _adapterIndex);
        var audioEncoders = Enumerable.Range(0, tracks.Count + 1)
            .Select(i => AudioEncoder.CreateAac(i == 0 ? "Mix" : tracks[i - 1], AudioKbps, mixerIdx: i))
            .ToList();

        var folder = Path.Combine(settings.ResolveOutputFolder(), SafeName(target.DisplayName));
        Directory.CreateDirectory(folder);

        // ---- outputs ----
        var peakKbps = kbps * 3 / 2 + AudioKbps * audioEncoders.Count;
        var bufferMb = (int)Math.Ceiling(peakKbps / 8.0 / 1024 * settings.ClipSeconds * 1.2) + 16;

        // Full recordings have bookmarks instead of clips, so they don't need the buffer or its memory.
        // OBS trims the buffer back to a keyframe, so ask for one extra second.
        using var replay = settings.RecordFullSessions ? null : new ReplayBuffer("replay", settings.ClipSeconds + 1, bufferMb);
        replay?.SetDirectory(folder).SetFilenameFormat("Clip %CCYY-%MM-%DD %hh-%mm-%ss");
        replay?.WithVideoEncoder(videoEncoder);

        // Hybrid MP4 stays playable if the PC loses power mid-recording. It needs OBS 30.2+.
        var hybrid = Obs.EnumerateOutputTypes().Contains(RecordingOutput.HybridMp4TypeId);
        using var recording = new RecordingOutput("recording")
            .SetFormat(hybrid ? RecordingFormat.HybridMp4 : RecordingFormat.Mkv);
        recording.WithVideoEncoder(videoEncoder);

        for (var i = 0; i < audioEncoders.Count; i++)
        {
            replay?.WithAudioEncoder(audioEncoders[i], track: i);
            recording.WithAudioEncoder(audioEncoders[i], track: i);
        }

        // Everything below runs on this thread. The stdin reader, OBS callbacks and the clip task only
        // post messages, because OBS deadlocks if you stop or dispose an output from its own callback.
        using var inbox = new BlockingCollection<string>();
        void Post(string message)
        {
            try { inbox.Add(message); }
            catch (ObjectDisposedException) { /* a late callback during shutdown */ }
        }

        if (replay is not null) replay.Stopped += (_, e) => Post($"replay-stopped {Describe(e)}");
        recording.Stopped += (_, e) => Post($"recording-stopped {Describe(e)}");

        var cancelSave = new CancellationTokenSource();
        var saving = Task.CompletedTask;
        var recordingOn = false;
        string? failure = null;

        using var league = LeagueGame.Is(target.Exe) ? new LeagueGame(() => Volatile.Read(ref recordingOn),
            () => Volatile.Read(ref recordingOn) && recording.Path is { } path ? (path, Recorded()) : null) : null;

        // Goes on to the next encoder, when this one never started. Both outputs share it.
        bool NextEncoder()
        {
            if (!candidates.TryDequeue(out var next)) return false;
            Console.WriteLine($"{VideoEncoders.Name(encoderId)} didn't work, so trying {VideoEncoders.Name(next)}");
            var failed = videoEncoder;
            encoderId = next;
            videoEncoder = VideoEncoders.Create(next, kbps, _adapterName, _adapterIndex);
            replay?.WithVideoEncoder(videoEncoder);
            recording.WithVideoEncoder(videoEncoder);
            failed.Dispose();
            return true;
        }

        // An output that won't start doesn't say why. If one that writes nothing starts, the encoders are fine.
        bool EncodersWork()
        {
            using var probe = new Output("null_output", "probe");
            probe.SetVideoEncoder(videoEncoder);
            probe.SetAudioEncoder(audioEncoders[0]);
            if (!probe.Start()) return false;
            probe.Stop(waitForCompletion: true, ReplayStopTimeoutMs);
            return true;
        }

        string? reported = null;
        bool Start(Output output)
        {
            while (!output.Start())
                if (EncodersWork() || !NextEncoder()) return false;

            if (reported == encoderId) return true;
            reported = encoderId;
            Console.WriteLine($"Encoding with {VideoEncoders.Name(encoderId)}, OBS runs on {_adapterName ?? "an unknown card"}");
            if (target.TestEncoder.Length > 0) return true; // the test asked for this one
            if (encoderId == VideoEncoders.Cpu)
                Send("warning", "No graphics card encoder works here, so the CPU does the encoding. Games may run slower.");
            else if (VideoEncoders.OwnEncoder(_adapterName) is { } own && own != encoderId)
                Send("warning", $"The video encoder of {_adapterName} isn't working, so {VideoEncoders.Name(encoderId)} is used. Every frame is copied between the cards, which costs some speed.");
            return true;
        }

        if (target.IsTest)
            GraphicsTest.Describe(Send, available);

        if (replay is not null && !Start(replay))
            throw new InvalidOperationException($"Couldn't start the replay buffer: {replay.LastError ?? "see engine.log"}");

        Send("ready", $"{outWidth}x{outHeight} {settings.Fps} fps, {kbps / 1000.0:0.#} Mbps, {VideoEncoders.Name(encoderId)}");

        void StartRecording()
        {
            recording.SetPath(Path.Combine(folder,
                $"Session {DateTime.Now:yyyy-MM-dd HH-mm-ss}{(hybrid ? ".mp4" : ".mkv")}").Replace('\\', '/'));
            recordingOn = Start(recording);
            if (recordingOn)
                Send("recording-started");
            else
                Send("warning", $"Couldn't start recording: {recording.LastError ?? "see engine.log"}");
        }

        void StopRecording()
        {
            if (!recordingOn) return;
            recordingOn = false; // the Stopped event this causes is expected, so ignore it
            recording.Stop(waitForCompletion: true, RecordingStopTimeoutMs);
            RecordingSaved();
        }

        // The encoder broke while running, for example because the driver restarted. OBS can lose count of its encoders
        // then and never deliver another frame, so the tray starts a new engine that leaves this encoder out.
        void EncoderFailed(string detail)
        {
            var wasRecording = recordingOn && WentInactive(recording);
            if (wasRecording)
            {
                recordingOn = false;
                RecordingSaved();
            }
            if (encoderId == VideoEncoders.Cpu) failure = $"The video encoder stopped working: {detail}"; // nothing left to try
            else
            {
                Send("encoder-failed", $"{encoderId} {(wasRecording ? "recording" : "idle")}");
                // The files are safe by now, and closing OBS can hang in this state, so don't wait for it for long.
                new Thread(() => { Thread.Sleep(5000); Process.GetCurrentProcess().Kill(); }) { IsBackground = true }.Start();
                Post("stop");
            }
        }

        void RecordingSaved()
        {
            Remember(recording.Path, league?.Played);
            if (league?.Summary is { } summary) Console.WriteLine(summary);
            Send("recording-saved", Native(recording.Path ?? ""));
        }

        // How much video there is so far, in seconds. Unlike the time on the clock, that's right however long OBS took to start.
        double Recorded() => recording.TotalFrames / (double)settings.Fps;

        // It's on disk right away, so a crash can't take it.
        void AddBookmark()
        {
            if (!recordingOn)
            {
                Send("bookmark-failed", "Nothing is being recorded");
                return;
            }
            var at = Recorded();
            try
            {
                Bookmarks.Add(recording.Path!, at);
                Send("bookmark-added", at.ToString("0.00", CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Bookmark not saved: {ex.Message}");
                Send("bookmark-failed", "It couldn't be written to the disk");
            }
        }

        async Task SaveClipAsync(ReplayBuffer replay, CancellationToken cancel)
        {
            try
            {
                var path = await replay.SaveAsync(TimeSpan.FromSeconds(20), cancel);
                // OBS hands the clip to a helper program and doesn't check how that ended, so look at the file.
                if (path is null || Mp4.Read(path) is null)
                {
                    Send("clip-failed", $"The file is incomplete. Is {Drive(folder)} full?");
                    return;
                }
                Remember(path, league?.Played is { } played ? new Played(played.Character, League: played.League) : null);
                Send("clip-saved", Native(path));
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
            {
                // OBS only reports success, so other failures show up here as a timeout.
                Console.WriteLine($"Clip not saved: {ex.Message}");
                Send("clip-failed", "Saving it took too long");
            }
            catch (OperationCanceledException) { }
        }

        if (settings.RecordFullSessions && !target.SkipSessionRecording)
            StartRecording();

        // End of stdin means the tray process is gone, so shut down cleanly.
        new Thread(() =>
        {
            while (Console.In.ReadLine() is { } line) Post(line);
            Post("stop");
        }) { IsBackground = true, Name = "stdin" }.Start();

        while (failure is null)
        {
            var parts = inbox.Take().Split(' ', 2);
            if (parts[0] == "stop") break;
            var detail = parts.Length > 1 ? parts[1] : "";

            switch (parts[0])
            {
                case "clip" when replay is not null && saving.IsCompleted:
                    cancelSave = new CancellationTokenSource();
                    saving = SaveClipAsync(replay, cancelSave.Token);
                    break;

                case "bookmark":
                    AddBookmark();
                    break;

                case "record":
                    if (recordingOn) StopRecording(); else StartRecording();
                    break;

                // With a replay buffer, its message about the same thing deals with it.
                case "recording-stopped" when recordingOn && EncoderBroke(detail) && WentInactive(recording):
                    if (replay is null) EncoderFailed(detail);
                    break;

                case "recording-stopped" when recordingOn && WentInactive(recording):
                    recordingOn = false;
                    RecordingSaved();
                    Send("warning", $"Recording stopped early: {detail}");
                    break;

                case "replay-stopped" when EncoderBroke(detail) && WentInactive(replay!):
                    if (!saving.IsCompleted)
                    {
                        cancelSave.Cancel();
                        saving.Wait();
                        Send("clip-failed", "The video encoder stopped working");
                    }
                    EncoderFailed(detail);
                    break;

                case "replay-stopped" when !saving.IsCompleted && WentInactive(replay!):
                    // OBS stops the whole buffer when it can't write a clip. Losing one clip shouldn't
                    // end capture for the rest of the game, so start buffering again.
                    cancelSave.Cancel();
                    saving.Wait();
                    Send("clip-failed", $"The file couldn't be written. Is {Drive(folder)} full?");
                    if (!Start(replay!))
                        failure = $"The replay buffer couldn't restart: {replay!.LastError ?? detail}";
                    break;

                case "replay-stopped" when WentInactive(replay!):
                    failure = $"The replay buffer stopped: {detail}";
                    break;
            }
        }

        // A clip requested just before stopping gets a moment to finish, but can't hold up a recording.
        StopRecording();
        saving.Wait(TimeSpan.FromSeconds(2));
        cancelSave.Cancel();
        saving.Wait();

        var stats = Obs.GetPerformanceStats();
        Console.WriteLine($"Session stats: {stats}");
        if (target.IsTest) Send("test-stats", $"{stats.TotalOutputFrames} {stats.SkippedFrames} {stats.TotalComposedFrames} {stats.LaggedFrames}");

        replay?.Stop(waitForCompletion: true, ReplayStopTimeoutMs);
        microphone?.Dispose();
        for (var i = 0; i <= audio.Count; i++)
            Obs.ClearOutputSource((uint)i);
        // Outputs hold encoder references, so release them before the encoders and sources.
        recording.Dispose();
        replay?.Dispose();
        videoEncoder.Dispose();
        audioEncoders.ForEach(e => e.Dispose());
        audio.ForEach(a => a.Dispose());
        if (failure is not null)
            throw new InvalidOperationException(failure);
        Send("stopped");
    }

    /// <summary>Notes who you played, before the clip window hears about the file. A clip without a name is still a clip.</summary>
    private static void Remember(string? path, Played? played)
    {
        if (path is null || played is null) return;
        try { Characters.Set(path, played); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Couldn't save the character: {ex.Message}"); }
    }

    private static string Describe(OutputStoppedEventArgs e) =>
        string.IsNullOrWhiteSpace(e.LastError) ? e.Code.ToString() : $"{e.Code}, {e.LastError}";

    private static bool EncoderBroke(string detail) => detail.StartsWith(nameof(ObsOutputStopCode.EncodeError), StringComparison.Ordinal);

    /// <summary>
    /// OBS signals "stop" slightly before the output goes inactive. If it is still active after a
    /// moment, the message is left over from an earlier, requested stop.
    /// </summary>
    private static bool WentInactive(Output output)
    {
        for (var i = 0; i < 20 && output.IsActive; i++)
            Thread.Sleep(50);
        return !output.IsActive;
    }

    /// <summary>What OBS can't start without on Windows, or can't capture a game without.</summary>
    private static readonly string[] NeededFiles =
    [
        "obs.dll", "libobs-d3d11.dll", "libobs-winrt.dll", "core/win-capture/win-capture.dll", "core/win-wasapi/win-wasapi.dll", "core/obs-ffmpeg/obs-ffmpeg.dll",
        .. new[] { "default", "opaque", "solid", "repeat", "format_conversion", "bicubic_scale", "lanczos_scale", "area", "bilinear_lowres_scale", "premultiplied_alpha" }
            .Select(f => $"data/libobs/{f}.effect"),
    ];

    /// <summary>The tray knows this one, because the clip window has a button for it.</summary>
    public const string FilesMissing = "Some of BabaClips' own files are missing, so it can't record. Install it again. Your clips and settings stay.";

    private static ObsContext InitializeObs(CaptureTarget target, Settings settings, int outWidth, int outHeight)
    {
        var root = AppContext.BaseDirectory;
        string bin, data, libobs;

        if (OperatingSystem.IsWindows())
        {
            // Without its .effect files OBS only says "Video reset failed", which helps nobody.
            Console.WriteLine($"BabaClips {Updates.Text(Updates.Current)} in {root}");
            if (NeededFiles.Where(f => !File.Exists(Path.Combine(root, f))).ToList() is { Count: > 0 } missing)
            {
                Console.WriteLine($"Missing: {string.Join(", ", missing)}");
                throw new FileNotFoundException(FilesMissing);
            }
            bin = Path.Combine(root, "core", "%module%");
            data = Path.Combine(root, "core", "%module%", "data");
            libobs = Path.Combine(root, "data", "libobs");
        }
        else // distro packages, for running the engine on Linux in tests
        {
            bin = "/usr/lib/x86_64-linux-gnu/obs-plugins";
            data = "/usr/share/obs/obs-plugins/%module%";
            libobs = "/usr/share/obs/libobs";
        }

        // win-capture checks obsproject.com for a game-hook compatibility list on every start, and has no
        // switch for it. A file where it expects its cache folder makes it skip that.
        var moduleConfig = Path.Combine(Settings.DataFolder, "obs");
        Directory.CreateDirectory(moduleConfig);
        var blocker = Path.Combine(moduleConfig, "win-capture");
        if (!Directory.Exists(blocker) && !File.Exists(blocker))
            File.WriteAllText(blocker, "");

        // The chosen card can be gone, for example when a laptop leaves its dock.
        _adapterIndex = GraphicsCards.All is { Count: > 0 } cards && !cards.Any(c => c.Index == settings.GpuIndex) ? 0 : settings.GpuIndex;

        return Obs.Initialize(c => c
            .WithDataPath(libobs)
            .WithModulePath(bin, data)
            .WithModuleConfigPath(moduleConfig)
            .ForHeadlessOperation()
            .WithLogging((level, message) =>
            {
                if (message.StartsWith("Loading up D3D11 on adapter ", StringComparison.Ordinal))
                    _adapterName = message["Loading up D3D11 on adapter ".Length..].Trim();
                if (level <= ObsLogLevel.Info)
                    Console.Error.WriteLine($"[{level}] {message}");
            })
            .WithVideo(v => v
                .BaseResolution((uint)target.Width, (uint)target.Height)
                .OutputResolution((uint)outWidth, (uint)outHeight)
                .Fps((uint)settings.Fps)
                .WithAdapter((uint)_adapterIndex))
            .WithAudio(a => a.WithSampleRate(48000)));
    }

    private static Source CreateVideoSource(CaptureTarget target)
    {
        switch (target.Kind)
        {
            case "window":
                var window = new WindowCapture("game", WindowSpec.Build(target.Title, target.WindowClass, target.Exe));
                window.SetClientArea(true);
                window.Update(s => s
                    // "Auto" picks BitBlt for anything that isn't a browser or UWP app, and BitBlt
                    // returns black for most games. 2 = Windows Graphics Capture.
                    .Set("method", 2L)
                    // Match on executable, so a changing window title doesn't lose the game.
                    .Set("priority", 2L));
                return window;

            case "monitor":
                return MonitorCapture.FromPrimary()
                    .SetCaptureMethod(MonitorCaptureMethod.WindowsGraphicsCapture);

            case "pattern":
                return new ColorSource("pattern", 0xFF3C78D8, target.Width, target.Height);

            default:
                throw new ArgumentException($"Unknown capture kind '{target.Kind}'");
        }
    }

    private static List<Source> CreateAudioSources(CaptureTarget target, Settings settings)
    {
        var sources = new List<Source>();
        if (target.IsTest) return sources; // it only looks at the picture

        if (!OperatingSystem.IsWindows())
        {
            if (Environment.GetEnvironmentVariable("BABACLIPS_TEST_AUDIO") is { Length: > 0 } files)
                foreach (var file in files.Split(';'))
                    sources.Add(new MediaSource(Path.GetFileNameWithoutExtension(file), file, loop: true));
            return sources;
        }

        if (target.Kind == "window")
        {
            // Per-process loopback: only that program's sound, not browsers or notifications.
            sources.Add(ApplicationAudioCapture.FromExecutable(target.Exe, "Game"));
            if (settings.VoiceApp.Length > 0)
                sources.Add(ApplicationAudioCapture.FromExecutable(settings.VoiceApp, "Voice chat"));
        }
        if (target.Kind != "window" || settings.DesktopSound)
            sources.Add(AudioOutputCapture.FromDefault(DesktopTrack));

        return sources;
    }

    internal static (int Width, int Height) FitHeight(int width, int height, int maxHeight)
    {
        if (maxHeight > 0 && height > maxHeight)
        {
            width = (int)Math.Round((double)width * maxHeight / height);
            height = maxHeight;
        }
        return (width & ~3, height & ~1); // encoders want even sizes, libobs wants width in multiples of 4
    }

    private static string SafeName(string name)
    {
        var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? c : '_'));
        return safe.Trim(' ', '.') is { Length: > 0 } s ? s : "Unknown";
    }

    private static string Drive(string folder) => Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 1 } root ? root.TrimEnd('\\') : folder;

    private static string Native(string path) => path.Replace('/', Path.DirectorySeparatorChar);
}
