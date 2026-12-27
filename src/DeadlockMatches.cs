using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>
/// Finds the hero and score for Deadlock clips after the match. The game has no official way to ask, so
/// this uses deadlock-api.com, a community site. It's sent your public Steam ID and nothing else, and
/// nothing at all if you turn it off in Settings. Matches are paired with clips by time, so it also works for
/// clips you already had.
/// </summary>
internal static partial class DeadlockMatches
{
    public const string Game = "Deadlock";

    /// <summary>The site can take a while to list a match, so newer files are looked up again.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromDays(2);

    /// <summary>Files that said who you played but not in which match, and were looked up again for that. Once is enough.</summary>
    private static readonly ConcurrentDictionary<string, bool> Sought = new();

    private static string Site => Environment.GetEnvironmentVariable("BABACLIPS_TEST_DEADLOCK") ?? "https://api.deadlock-api.com";
    private static string HeroesPath => Path.Combine(Settings.DataFolder, "deadlock-heroes.json");

    /// <summary>Whether a lookup could still tell us something about this file.</summary>
    public static bool Wanted(ClipFile file, IReadOnlyDictionary<string, Played[]> known) =>
        !file.IsTrim
        && (!known.TryGetValue(Characters.NameOf(file.Path), out var played)
            // A recent recording may hold a second match that isn't listed yet.
            || (file.Made > DateTime.UtcNow - Settled && (played.Length == 0 || file.IsSession))
            // From before BabaClips kept the number of the match.
            || (played.Any(p => p.Start is not null && p.Deadlock is null) && !Sought.ContainsKey(file.Path)));

    /// <summary>The page of a match. Statlocker needs nothing but the number.</summary>
    public static string PageOf(long match) => $"https://statlocker.gg/match/{match}";

    /// <summary>The match that was on at a time in a recording, or else the nearest one: Deadlock stays open between matches.</summary>
    public static long? At(Played[] played, DateTime time) => played.Where(p => p.Deadlock is not null)
        .MinBy(p => p.Start > time ? p.Start - time : p.End < time ? time - p.End : TimeSpan.Zero)?.Deadlock;

    /// <summary>Looks up the files and saves what it finds. Returns whether anything changed.</summary>
    public static async Task<bool> LookUpAsync(IReadOnlyList<ClipFile> files, CancellationToken cancel)
    {
        if (files.Count == 0 || SteamAccount() is not { } account) return false;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        var matches = new List<(int Hero, Played Played)>();
        using (var history = await GetAsync(http, $"/v1/players/{account}/match-history", cancel))
            foreach (var m in history.RootElement.EnumerateArray())
            {
                if (Number(m, "hero_id") is not { } hero || Number(m, "start_time") is not { } start || Number(m, "match_duration_s") is not { } length) continue;
                var from = DateTimeOffset.FromUnixTimeSeconds(start).UtcDateTime;
                matches.Add(((int)hero, new("", (int)(Number(m, "player_kills") ?? 0), (int)(Number(m, "player_deaths") ?? 0), (int)(Number(m, "player_assists") ?? 0),
                    from, from.AddSeconds(length), Deadlock: Number(m, "match_id"))));
            }

        // The site may not know this account yet. Don't settle old clips as unknown because of that.
        if (matches.Count == 0) return false;

        var heroes = await HeroesAsync(http, matches.Select(m => m.Hero).ToHashSet(), cancel);
        var named = matches.Where(m => heroes.ContainsKey(m.Hero)).Select(m => m.Played with { Character = heroes[m.Hero] }).ToList();
        var known = Characters.Load();
        var found = new Dictionary<string, Played[]>();
        foreach (var file in files)
        {
            var chosen = file.Choose(named);
            Sought[file.Path] = true;
            var name = Characters.NameOf(file.Path);
            // Not listed yet, or not anymore. Then what the file already says stays.
            if (chosen.Length == 0 && (file.Made > DateTime.UtcNow - Settled || known.ContainsKey(name))) continue;
            var played = chosen.Select(m => file.ShowsEndOf(m) ? m : new Played(m.Character, Start: m.Start, End: m.End, Deadlock: m.Deadlock)).ToArray();
            if (!known.TryGetValue(name, out var before) || !before.SequenceEqual(played)) found[file.Path] = played;
        }
        Characters.Set(found);
        return found.Count > 0;
    }

    /// <summary>Hero names by number, kept on disk and only fetched again when a new hero turns up.</summary>
    private static async Task<Dictionary<int, string>> HeroesAsync(HttpClient http, HashSet<int> needed, CancellationToken cancel)
    {
        try
        {
            if (JsonSerializer.Deserialize<Dictionary<int, string>>(await File.ReadAllTextAsync(HeroesPath, cancel)) is { } saved && needed.All(saved.ContainsKey))
                return saved;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }

        using var list = await GetAsync(http, "/v1/assets/heroes", cancel);
        var heroes = new Dictionary<int, string>();
        foreach (var hero in list.RootElement.EnumerateArray())
            if (Number(hero, "id") is { } id && hero.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } text)
                heroes[(int)id] = text;
        await File.WriteAllTextAsync(HeroesPath, JsonSerializer.Serialize(heroes), cancel);
        return heroes;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient http, string path, CancellationToken cancel)
    {
        using var reply = await http.GetAsync(Site + path, cancel);
        reply.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(cancel));
    }

    private static long? Number(JsonElement from, string name) =>
        from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;

    [GeneratedRegex(@"""(\d{17})""\s*\{([^}]*)\}")]
    private static partial Regex SteamUser();

    /// <summary>The account Steam last signed in with, as the short number Deadlock sites use.</summary>
    private static long? SteamAccount()
    {
        if (Environment.GetEnvironmentVariable("BABACLIPS_TEST_STEAM") is { } test) return FromLogins(test);
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        return key?.GetValue("SteamPath") is string steam ? FromLogins(Path.Combine(steam, "config", "loginusers.vdf")) : null;
    }

    private static long? FromLogins(string file)
    {
        if (!File.Exists(file)) return null;
        var users = SteamUser().Matches(File.ReadAllText(file));
        var last = users.FirstOrDefault(u => Regex.IsMatch(u.Groups[2].Value, @"""MostRecent""\s*""1""", RegexOptions.IgnoreCase)) ?? users.FirstOrDefault();
        return last is null ? null : long.Parse(last.Groups[1].Value) & 0xFFFFFFFF;
    }
}
