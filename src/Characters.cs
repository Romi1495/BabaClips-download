using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>One match, or one round of it in Siege, where you can switch characters. The score is only known once it's over.</summary>
/// <param name="Start">When the match started, if one recording can hold several. Null means the whole file.</param>
/// <param name="Match">Set if a match is split into rounds, so their scores can be added up.</param>
/// <param name="League">Only for League of Legends, and only if its log still existed when BabaClips looked.</param>
/// <param name="Deadlock">The number of a Deadlock match, for its page on Statlocker.</param>
public sealed record Played(string Character, int? Kills = null, int? Deaths = null, int? Assists = null,
    DateTime? Start = null, DateTime? End = null, string? Match = null, LeagueMatch? League = null, long? Deadlock = null);

/// <summary>A clip or recording to find the character for.</summary>
/// <param name="Made">When a recording started or a clip was saved, in UTC.</param>
internal sealed record ClipFile(string Path, double Seconds, DateTime Made)
{
    public bool IsSession => Characters.IsSession(Path);
    public bool IsTrim => Path.Contains("(trim", StringComparison.Ordinal);
    public DateTime From => IsSession ? Made : Made.AddSeconds(-Seconds);
    public DateTime To => IsSession ? Made.AddSeconds(Seconds) : Made;

    /// <summary>A match that goes on after the recording stopped has a final score you never saw.</summary>
    public bool ShowsEndOf(Played match) => IsSession && match.End <= To.AddMinutes(1);

    /// <summary>The matches this file shows. A recording can hold several, a clip belongs to the one it shows most of.</summary>
    public Played[] Choose(IEnumerable<Played> matches)
    {
        var during = matches.Where(m => m.Start < To && m.End > From).OrderBy(m => m.Start);
        return IsSession ? during.ToArray() : during.OrderByDescending(m => (m.End < To ? m.End : To) - (m.Start > From ? m.Start : From)).Take(1).ToArray();
    }
}

/// <summary>
/// Remembers who you played in each clip, in characters.json. The files keep their names, because
/// <see cref="Storage"/> only deletes files that are named the way BabaClips named them.
/// </summary>
internal static partial class Characters
{
    private static string FilePath => Path.Combine(Settings.DataFolder, "characters.json");

    [GeneratedRegex(@"^(Session|Clip) (\d{4}-\d\d-\d\d \d\d-\d\d-\d\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MadeAt();

    /// <summary>By file name, so they survive moving the folder. An unreadable list counts as empty: it only holds names.</summary>
    public static Dictionary<string, Played[]> Load() => Locked(Read);

    public static void Set(string path, params Played[] played) => Set(new Dictionary<string, Played[]> { [path] = played });

    public static void Set(IReadOnlyDictionary<string, Played[]> played)
    {
        if (played.Count == 0) return;
        Locked(() =>
        {
            var all = Read();
            foreach (var (path, matches) in played) all[NameOf(path)] = matches;
            Directory.CreateDirectory(Settings.DataFolder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        });
    }

    /// <summary>A trim shows the same character, but not the end of the match, so it gets no score.</summary>
    /// <param name="start">Where the trim starts in the original, in seconds.</param>
    public static void CopyToTrim(string original, string trim, double start, double end)
    {
        if (!Load().TryGetValue(NameOf(original), out var matches)) return;
        if (IsSession(original) && Made(original) is { } made)
            matches = matches.Where(m => m.Start is null || (m.Start < made.AddSeconds(end) && m.End > made.AddSeconds(start))).ToArray();
        if (matches.Length > 0) Set(trim, matches.Select(m => new Played(m.Character, League: m.League, Deadlock: m.Deadlock)).ToArray());
    }

    /// <summary>A combined clip shows everyone from the clips in it, without scores, because it isn't one match.</summary>
    public static void CopyToCombined(IEnumerable<string> clips, string combined)
    {
        var all = Load();
        var played = clips.SelectMany(c => all.GetValueOrDefault(NameOf(c)) ?? []).Select(m => new Played(m.Character, League: m.League, Deadlock: m.Deadlock))
            .DistinctBy(m => (m.Character, m.League?.Platform, m.League?.Game, m.Deadlock)).ToArray();
        if (played.Length > 0) Set(combined, played);
    }

    /// <summary>Also true for a trim of one. The time in its name is when it was combined, so it says nothing about the match.</summary>
    public static bool IsCombined(string path) => NameOf(path).Contains("(combined", StringComparison.Ordinal);

    /// <summary>For a trim that was made before its original had a name. Where it was cut isn't known anymore, so only if the original has a single character.</summary>
    public static Played[]? OfOriginal(string trim, IReadOnlyDictionary<string, Played[]> known)
    {
        var name = NameOf(trim);
        if (MadeAt().Match(name) is not { Success: true } m || !name.Contains("(trim", StringComparison.Ordinal)) return null;
        var time = m.Groups[2].Value;
        if (!known.TryGetValue($"Clip {time}.mp4", out var played) && !known.TryGetValue($"Session {time}.mp4", out played)) return null;
        return played.Select(p => p.Character).Distinct().ToArray() is [var only] ? [played is [var match] ? new(only, League: match.League, Deadlock: match.Deadlock) : new(only)] : null;
    }

    /// <summary>What a clip without a title is called, like "Jhin 10/0/6", or null if nobody is known. A match split into rounds counts once.</summary>
    public static string? Describe(IReadOnlyList<Played> played)
    {
        var matches = played.GroupBy(p => p.Match is null ? (object)p : p.Match).Select(rounds =>
        {
            var names = rounds.Select(p => p.Character).Distinct().ToArray();
            var scored = rounds.Where(p => p.Kills is not null).ToArray();
            return string.Join(", ", names.Take(3)) + (names.Length > 3 ? $" +{names.Length - 3}" : "")
                + (scored.Length == 0 ? "" : $" {scored.Sum(p => p.Kills)}/{scored.Sum(p => p.Deaths)}/{scored.Sum(p => p.Assists)}");
        }).Distinct().ToArray();
        return matches.Length == 0 ? null : string.Join(", ", matches.Take(3)) + (matches.Length > 3 ? $" +{matches.Length - 3}" : "");
    }

    public static string NameOf(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    public static bool IsSession(string path) => NameOf(path).StartsWith("Session ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The time in the file's name, in UTC. A recording's is when it started, a clip's is when it was saved.</summary>
    public static DateTime? Made(string path) =>
        MadeAt().Match(NameOf(path)) is { Success: true } m
        && DateTime.TryParseExact(m.Groups[2].Value, "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var made)
            ? made : null;

    private static Dictionary<string, Played[]> Read()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Dictionary<string, Played[]>>(File.ReadAllText(FilePath)) is { } saved)
                return new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The engine and the clip window both write the file.</summary>
    private static T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, "BabaClips.Characters");
        var ours = false;
        try { ours = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { ours = true; }
        try { return work(); }
        finally { if (ours) mutex.ReleaseMutex(); }
    }
}
