using System.Text.Json;
using System.Text.Json.Serialization;

namespace BabaClips;

/// <summary>Something that happened in the match, for the icons above the filmstrip.</summary>
/// <param name="At">Seconds from the start of the video.</param>
/// <param name="Kind">kill, death, assist, dragon, herald, baron, voidgrubs, turret, inhibitor or ace. The window shows some of them.</param>
/// <param name="Count">How many kills are in a multikill, which is one event instead of several. Otherwise 1.</param>
/// <param name="From">When the first kill of a multikill was. Otherwise null.</param>
/// <param name="Ours">Whether it was good for your team. Null if League didn't say who did it.</param>
/// <param name="Dragon">Which dragon, in League's words, like Fire or Elder.</param>
public sealed record GameEvent(double At, string Kind, int Count = 1, double? From = null, bool? Ours = null, string? Dragon = null, bool Stolen = false);

/// <summary>
/// The events of each recording, in a small file of its own named after the video. So writing one during a match
/// doesn't touch the others, and the clip list can leave them all unread. Unlike <see cref="Bookmarks"/>, nobody made these by hand.
/// </summary>
internal static class GameEvents
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static string Folder => Path.Combine(Settings.DataFolder, "events");
    private static string FileOf(string video) => Path.Combine(Folder, Characters.NameOf(video) + ".json");

    /// <summary>The names of the videos that have events.</summary>
    public static HashSet<string> Names()
    {
        try { return Directory.EnumerateFiles(Folder, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).ToHashSet(StringComparer.OrdinalIgnoreCase); }
        catch (DirectoryNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>A file that can't be read counts as no events.</summary>
    public static GameEvent[] Load(string video)
    {
        try { return JsonSerializer.Deserialize<GameEvent[]>(File.ReadAllText(FileOf(video)), Json) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Save(string video, IReadOnlyCollection<GameEvent> events)
    {
        if (events.Count == 0) return;
        Directory.CreateDirectory(Folder);
        var tmp = FileOf(video) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(events, Json));
        File.Move(tmp, FileOf(video), overwrite: true);
    }

    /// <summary>A trim keeps the events inside it, counted from its own start.</summary>
    public static void CopyToTrim(string original, string trim, double start, double end) =>
        Save(trim, Load(original).Where(e => e.At >= start && e.At <= end).Select(e => Moved(e, -start)).ToArray());

    /// <param name="begins">When each clip starts in the combined one, in seconds.</param>
    public static void CopyToCombined(IReadOnlyList<string> clips, string combined, double[] begins) =>
        Save(combined, clips.Zip(begins).SelectMany(c => Load(c.First).Select(e => Moved(e, c.Second))).ToArray());

    public static void Remove(IEnumerable<string> videos)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var video in videos) File.Delete(FileOf(video));
    }

    private static GameEvent Moved(GameEvent e, double by) =>
        e with { At = Math.Round(e.At + by, 2), From = e.From is { } from ? Math.Max(0, Math.Round(from + by, 2)) : null };
}
