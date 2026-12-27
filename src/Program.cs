namespace BabaClips;

internal static class Program
{
    // Three processes share this exe:
    //   BabaClips.exe          tray icon, hotkeys, game detection. Tiny, always running.
    //   BabaClips.exe tray     the same, without the clip window that a start by hand opens. For starting with Windows.
    //   BabaClips.exe engine   libobs. Exists only while something is being captured.
    //   BabaClips.exe library  the clip window. Exists only while it is open.
    //   BabaClips.exe update   the new version, putting itself in the old one's place. See Updates.
    //   BabaClips.exe test     tries the graphics cards, from the tray menu, and exits.
    //   BabaClips.exe convert  makes an H.264 copy of an H.265 clip for the clip window, the start of one in a
    //                          combined clip, or a new mix of its sounds, and exits.
    //   BabaClips.exe administrator  turns running as administrator on or off, and exits. See Administrator.
    // When the game closes the engine exits, so idle cost is just the tray process and
    // every byte of GPU/driver memory is handed back to Windows.
    private static int Main(string[] args)
    {
        if (args is ["engine", ..])
            return Engine.Run(CaptureTarget.FromArgs(args));

        if (args is ["site", var action, var folder])
            return Site.RunAsync(action, folder).GetAwaiter().GetResult();

        if (args is ["test", var kind, var width, var height, ..])
            return GraphicsTest.Run(new CaptureTarget { Kind = kind, Width = int.Parse(width), Height = int.Parse(height) }, fromTray: args is [.., "tray"]);

        if (args is ["convert", var make, var source, var made, var how])
            return Converter.Run(make, source, made, how);

        if (args is ["library", ..])
            return Library.Run(showSettings: args is [_, "settings"]);

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("BabaClips runs on Windows.");
            return 1;
        }

        if (args is ["update", var target, var after])
            return Updates.Swap(target, after);

        if (args is ["administrator", "on" or "off", var user])
            return Administrator.Set(args[1] == "on", user);

        if (args is ["administrator", "on" or "off"])
            return Administrator.AskAsync(args[1] == "on").GetAwaiter().GetResult();

        if (args is ["key", var file])
            return AwsAccount.ConnectAsync(file).GetAwaiter().GetResult();

        // You opened it yourself, so you want to see something. Windows only wants it running.
        var quiet = args is ["tray" or Administrator.FromTask] || (args is [] && StartedWithWindows());

        // Asked before the mutex, which may belong to a tray with more rights and then can't be opened.
        if (!quiet && Tray.OpenRunning()) return 0;
        if (args is [] or ["tray"] && Administrator.HandOver())
        {
            // The task can't be told whether to open the window, so ask the tray it starts.
            if (!quiet) Tray.OpenWhenReady();
            return 0;
        }

        Mutex mutex;
        bool first;
        try { mutex = new Mutex(initiallyOwned: true, "BabaClips.Tray", out first); }
        catch (UnauthorizedAccessException) { return 0; } // it's just starting or quitting
        using var _ = mutex;
        if (first) return new Tray().Run(updated: args is ["updated"] ? true : args is ["not-updated"] ? false : null, open: args is [] && !quiet);

        // Opened twice in a row, and the first one was still starting.
        if (!quiet) Tray.OpenWhenReady();
        return 0;
    }

    /// <summary>
    /// Whether a shortcut in the Startup folder started us. Ours pass "tray" now, but the ones made before that don't,
    /// and an update doesn't touch them. Windows says which shortcut it was.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool StartedWithWindows()
    {
        var folder = Path.GetDirectoryName(Native.StartedByShortcut());
        return !string.IsNullOrEmpty(folder) && new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup }
            .Any(startup => folder.Equals(Environment.GetFolderPath(startup), StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>What the tray asks the engine to capture.</summary>
public sealed record CaptureTarget
{
    /// <summary>"window", "monitor", or "pattern" (synthetic source used for testing).</summary>
    public string Kind { get; init; } = "window";
    public string Exe { get; init; } = "";
    public string Title { get; init; } = "";
    public string WindowClass { get; init; } = "";
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;

    /// <summary>Don't start a full recording by itself, because you already stopped one in this game.</summary>
    public bool SkipSessionRecording { get; init; }

    /// <summary>Encoders that stopped working earlier in this game, with commas between them.</summary>
    public string BrokenEncoders { get; init; } = "";

    /// <summary>Set by <see cref="GraphicsTest"/>: where its videos go, and which card and encoder to try. No encoder means the usual choice.</summary>
    public string TestFolder { get; init; } = "";
    public string TestEncoder { get; init; } = "";
    public int TestCard { get; init; }
    public bool IsTest => TestFolder.Length > 0;

    public string DisplayName => Kind == "window" ? Path.GetFileNameWithoutExtension(Exe) : "Desktop";

    public IEnumerable<string> ToArgs() =>
    [
        "engine", "--kind", Kind, "--exe", Exe, "--title", Title, "--class", WindowClass,
        "--width", Width.ToString(), "--height", Height.ToString(),
        "--skip-session-recording", SkipSessionRecording.ToString(), "--broken-encoders", BrokenEncoders,
        .. IsTest ? new[] { "--test-folder", TestFolder, "--test-encoder", TestEncoder, "--test-card", TestCard.ToString() } : [],
    ];

    public static CaptureTarget FromArgs(string[] args)
    {
        string Get(string name, string fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        return new CaptureTarget
        {
            Kind = Get("--kind", "window"),
            Exe = Get("--exe", ""),
            Title = Get("--title", ""),
            WindowClass = Get("--class", ""),
            Width = int.Parse(Get("--width", "1920")),
            Height = int.Parse(Get("--height", "1080")),
            SkipSessionRecording = bool.Parse(Get("--skip-session-recording", "false")),
            BrokenEncoders = Get("--broken-encoders", ""),
            TestFolder = Get("--test-folder", ""),
            TestEncoder = Get("--test-encoder", ""),
            TestCard = int.Parse(Get("--test-card", "0")),
        };
    }
}
