using ObsKit.NET.Encoders;
using ObsSettings = ObsKit.NET.Core.Settings;

namespace BabaClips;

/// <summary>
/// Which video encoder to use. OBS lists an encoder when any graphics card in the PC has it, so with two cards the
/// list alone doesn't say what the card OBS runs on can do.
/// </summary>
internal static class VideoEncoders
{
    public const string Nvidia = "obs_nvenc_h264_tex", Amd = "h264_texture_amf", Intel = "obs_qsv11_v2", Cpu = "obs_x264";

    /// <summary>All H.264, because every browser and phone plays it.</summary>
    private static readonly string[] Hardware = [Nvidia, Amd, Intel];

    /// <summary>
    /// The encoders to try, best first: the one on the card OBS runs on, because its frames never leave that card, then
    /// other cards', which get each frame through system memory, and the CPU last.
    /// </summary>
    public static List<string> Order(IEnumerable<string> available, string? card)
    {
        var own = OwnEncoder(card);
        return [.. Hardware.Intersect(available).OrderBy(id => id == own ? 0 : 1), Cpu]; // the sort keeps ties in place
    }

    public static IEnumerable<string> HardwareIn(IEnumerable<string> available) => Hardware.Intersect(available);

    /// <summary>The encoder that a graphics card with this name has, or null if we don't know the maker.</summary>
    public static string? OwnEncoder(string? card)
    {
        bool Has(string word) => card?.Contains(word, StringComparison.OrdinalIgnoreCase) == true;
        return Has("NVIDIA") || Has("GeForce") ? Nvidia
            : Has("AMD") || Has("Radeon") ? Amd
            : Has("Intel") ? Intel
            : null;
    }

    public static string Name(string id) => id switch
    {
        Nvidia => "NVENC (NVIDIA)",
        Amd => "AMF (AMD)",
        Intel => "Quick Sync (Intel)",
        Cpu => "x264 (CPU)",
        _ => id,
    };

    /// <summary>Settings by OBS's own names. Every encoder makes a keyframe each second, so trims can cut there without re-encoding.</summary>
    public static Dictionary<string, object> Options(string id, int kbps)
    {
        var options = new Dictionary<string, object> { ["bitrate"] = (long)kbps, ["keyint_sec"] = 1L, ["rate_control"] = "VBR" };
        switch (id)
        {
            case Nvidia:
                options["max_bitrate"] = (long)(kbps * 3 / 2);
                options["preset"] = "p4";
                options["profile"] = "high";
                // The three options below spend 3D/CUDA time the game could be using. The rest of
                // NVENC runs on its own chip block.
                options["multipass"] = "disabled";
                options["lookahead"] = false;
                options["adaptive_quantization"] = false;
                break;

            case Amd: // allows peaks of 1.5 times the bitrate by itself
                options["preset"] = "quality";
                options["profile"] = "high";
                break;

            case Intel:
                // OBS keeps these two in 16 bits, so 76,000 would silently become 10,464.
                options["bitrate"] = Math.Min(kbps, 65_000L);
                options["max_bitrate"] = Math.Min(kbps * 3L / 2, 65_000L);
                options["target_usage"] = "TU4";
                options["profile"] = "high";
                // The default looks 60 frames ahead, which costs the graphics chip time and puts bookmarks and
                // the end of a clip a second behind. This is the only setting that turns it off.
                options["latency"] = "ultra-low";
                break;

            default:
                options["rate_control"] = "CBR";
                options["preset"] = "veryfast";
                break;
        }
        return options;
    }

    /// <summary>
    /// The OBS encoder to create. The usual NVENC one reads frames straight from the card, but OBS always sets it up on
    /// the first card. If OBS runs on another one, it can start and then fail on every frame. This one gets its frames
    /// through system memory, so it works from any card. OBS's AMD and Intel encoders switch over by themselves.
    /// </summary>
    public static string TypeFor(string id, string? card, int index) =>
        id == Nvidia && (index != 0 || card is not null && OwnEncoder(card) != Nvidia) ? "obs_nvenc_h264_soft" : id;

    /// <summary>OBS only opens the encoder when an output starts, so this succeeds even if the card can't do it.</summary>
    public static VideoEncoder Create(string id, int kbps, string? card, int index)
    {
        using var s = new ObsSettings();
        foreach (var (key, value) in Options(id, kbps))
        {
            if (value is string text) s.Set(key, text);
            else if (value is long number) s.Set(key, number);
            else s.Set(key, (bool)value);
        }
        return new VideoEncoder(TypeFor(id, card, index), "video", s);
    }
}
