using System.Text.Json;
using System.Text.Json.Serialization;

namespace BabaClips;

/// <summary>Loaded from %LOCALAPPDATA%\BabaClips\settings.json each time a capture starts.</summary>
public sealed class Settings
{
    /// <summary>Executables that arm the replay buffer when they come to the foreground.</summary>
    public List<string> Games { get; set; } =
    [
        "League of Legends.exe",
        "RainbowSix.exe",
        "deadlock.exe", "project8.exe",
        "PathOfExile.exe", "PathOfExileSteam.exe", "PathOfExile_x64.exe", "PathOfExile_x64Steam.exe",
        "javaw.exe",
    ];

    public int ClipSeconds { get; set; } = 30;
    public int Fps { get; set; } = 60;

    /// <summary>Captures taller than this are downscaled on the GPU. 0 keeps native resolution.</summary>
    public int MaxHeight { get; set; } = 1080;

    /// <summary>"small", "standard" or "high" follow the resolution and frame rate. "custom" uses BitrateMbps.</summary>
    public string Quality { get; set; } = "standard";
    public int BitrateMbps { get; set; } = 20;

    /// <summary>The graphics card OBS runs on, by its place in <see cref="GraphicsCards"/>. 0 has the main screen, which is right unless clips are black.</summary>
    public int GpuIndex { get; set; } = 0;

    public bool Microphone { get; set; } = true;

    /// <summary>"default" for the one Discord or Windows uses, or the ID of another. See <see cref="MicrophoneTrack"/>.</summary>
    public string MicrophoneDevice { get; set; } = "default";

    /// <summary>Voice chat app to record on its own track. Empty to disable.</summary>
    public string VoiceApp { get; set; } = "Discord.exe";

    /// <summary>The voice chat app, also when it isn't recorded.</summary>
    [JsonIgnore] public string VoiceChat => VoiceApp.Length > 0 ? VoiceApp : "Discord.exe";

    /// <summary>Put every sound the PC plays in the recording of a game, instead of only the game's and the voice chat's.</summary>
    public bool DesktopSound { get; set; } = false;

    /// <summary>
    /// What a game leaves you with, one or the other. True records it from start to finish, and the clip key adds a
    /// bookmark. False keeps the last <see cref="ClipSeconds"/> in memory, and the clip key saves them.
    /// </summary>
    public bool RecordFullSessions { get; set; } = false;

    /// <summary>
    /// When the clips folder grows past this, the oldest full recordings are deleted, then the oldest
    /// clips that were never shared. Trims and shared clips always stay. 0 removes the limit.
    /// </summary>
    public int FolderLimitGb { get; set; } = 500;

    /// <summary>Also delete full recordings this many days after they were made. 0 doesn't. Never touches clips or shared recordings.</summary>
    public int KeepSessionsDays { get; set; } = 0;

    /// <summary>Show what happened in the match above the filmstrip. It's saved either way.</summary>
    public bool ShowGameEvents { get; set; } = true;

    public string ClipHotkey { get; set; } = "Tilde";
    public string RecordHotkey { get; set; } = "Ctrl+F9";

    /// <summary>How you hear back after the clip key: a small card over the game, and a sound. Both also say when a clip failed. The card also says when capture starts.</summary>
    public bool ClipPopup { get; set; } = true;
    public bool ClipSound { get; set; } = true;

    /// <summary>The BabaClips.exe that starts as administrator, or empty. Change it in Settings, because it goes with a task in Windows. See <see cref="Administrator"/>.</summary>
    public string AdministratorFor { get; set; } = "";

    /// <summary>Empty means Videos\BabaClips.</summary>
    public string OutputFolder { get; set; } = "";

    /// <summary>Earlier clips folders whose clips still have to move to the current one. See <see cref="ClipMover"/>.</summary>
    public List<string> MoveClipsFrom { get; set; } = [];

    /// <summary>
    /// Send your public Steam ID to deadlock-api.com to find the hero and score for Deadlock clips. It was
    /// called DeadlockLookup while it was off by default, so files that saved that "off" don't keep it off.
    /// </summary>
    public bool DeadlockNames { get; set; } = true;

    /// <summary>
    /// Shared League and Deadlock clips get a button that opens the match on OP.GG or Statlocker. Whoever has the link can then
    /// find your account. Sharing also asks OP.GG for the match, which sends it your Riot ID.
    /// </summary>
    public bool MatchLinks { get; set; } = true;

    /// <summary>Where uploaded clips live. Changing it doesn't move links you've already shared.</summary>
    public string ClipDomain { get; set; } = "babaclips.com";

    /// <summary>The website's CloudFront distribution, so publishing can clear the copies it keeps. It's DistributionId in the stack's outputs.</summary>
    public string DistributionId { get; set; } = "";

    /// <summary>Uploads stop here so storage stays under $5 a month. 0 removes the limit.</summary>
    public int StorageLimitGb { get; set; } = 200;

    /// <summary>The same for a friend's key, counting only their own clips. AWS doesn't check it, only the app does. 0 removes the limit.</summary>
    public int FriendLimitGb { get; set; } = 10;

    // ---------------------------------------------------------------------

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string DataFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "BabaClips");

    public static string FilePath => Path.Combine(DataFolder, "settings.json");

    /// <summary>
    /// How many kilobits a second a recording gets. Standard is 20 Mbps at 1080p60. More pixels and
    /// more frames need more, but less than proportionally, because neighbouring ones look alike.
    /// </summary>
    public int BitrateKbps(int width, int height) => BitrateKbps(Quality, width, height);

    /// <summary>The same for another choice of detail, for the menu in Settings.</summary>
    public int BitrateKbps(string quality, int width, int height)
    {
        if (quality.Equals("custom", StringComparison.OrdinalIgnoreCase)) return BitrateMbps * 1000;
        var factor = quality.ToLowerInvariant() switch { "small" => 0.5, "high" => 1.75, _ => 1.0 };
        var kbps = 20_000 * factor * Math.Pow(width * height / (1920.0 * 1080), 0.75) * Math.Pow(Fps / 60.0, 0.5);
        return (int)Math.Clamp(Math.Round(kbps / 500) * 500, 2_000, 200_000);
    }

    /// <summary>Everything the capture process reads. If this changes, a running capture has to restart to use it.</summary>
    public string CaptureFingerprint() => string.Join('|', RecordFullSessions, RecordFullSessions ? 0 : ClipSeconds, Fps, MaxHeight, Quality, BitrateMbps, GpuIndex,
        Microphone, MicrophoneDevice, VoiceApp, DesktopSound, OutputFolder);

    public string ResolveOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(OutputFolder))
            return Environment.ExpandEnvironmentVariables(OutputFolder);

        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(videos, "BabaClips");
    }

    /// <summary>At most half of what's free, so a small drive isn't filled before the limit is reached.</summary>
    internal static int LimitFor(long? freeBytes) =>
        freeBytes is { } free ? (int)Math.Clamp(free / 2 / (1L << 30) / 10 * 10, Storage.SmallestLimitGb, 500) : 500;

    private static long? FreeBytes(string folder)
    {
        try { return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Throws <see cref="JsonException"/> if the file was hand-edited into invalid JSON.</summary>
    public static Settings Load()
    {
        if (!File.Exists(FilePath))
        {
            // Only for a new install, so nothing changes for someone who already had settings.
            var fresh = new Settings { DeadlockNames = false };
            fresh.FolderLimitGb = LimitFor(FreeBytes(fresh.ResolveOutputFolder()));
            fresh.Save();
            return fresh;
        }

        var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
        s.ClipSeconds = Math.Clamp(s.ClipSeconds, 5, 600);
        s.Fps = Math.Clamp(s.Fps, 15, 240);
        s.BitrateMbps = Math.Clamp(s.BitrateMbps, 2, 200);
        s.GpuIndex = Math.Max(0, s.GpuIndex);
        s.MaxHeight = Math.Max(0, s.MaxHeight);
        s.KeepSessionsDays = Math.Max(0, s.KeepSessionsDays);
        s.FolderLimitGb = s.FolderLimitGb <= 0 ? 0 : Math.Max(Storage.SmallestLimitGb, s.FolderLimitGb);
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(DataFolder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
