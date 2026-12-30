using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>
/// Turns League's list of everything that happened in the match into the events of one recording. Other players'
/// names are only used to see which team did something, and never kept.
/// </summary>
/// <param name="players">What League's playerlist says.</param>
/// <param name="me">Your Riot ID, or the name League uses for you.</param>
internal sealed partial class LeagueEvents(JsonElement players, string me)
{
    private sealed record Seen(double Time, int Order, double At, string Name, JsonElement Details);

    private readonly Dictionary<string, (bool Mine, string Team)> _names = NamesIn(players, me);
    private readonly Dictionary<int, Seen> _seen = [];

    /// <summary>Kinds this doesn't know, for the log. A new season can bring some.</summary>
    public HashSet<string> Unknown { get; } = [];

    private string? OurTeam => _names.Values.FirstOrDefault(n => n.Mine).Team;

    // "Turret_T1_L_03_A", "Barracks_T2_R1", "Minion_T100L1S09N0001" and newer ones like "Turret_TOrder_L1_P3_123".
    [GeneratedRegex("_T(100|200|1|2|Order|Chaos)(?![0-9a-z])")]
    private static partial Regex TeamInName();

    /// <summary>
    /// Every name League could use for a player: with the tag, without it, and the old summoner name. Riot's sample
    /// doesn't show which one the events have. A name that fits two players is left out, so nobody gets another's kills.
    /// </summary>
    private static Dictionary<string, (bool, string)> NamesIn(JsonElement players, string me)
    {
        var names = new List<(string Name, int Player, bool Mine, string Team)>();
        var number = 0;
        foreach (var player in players.EnumerateArray())
        {
            string?[] own = [Text(player, "riotId"), Text(player, "riotIdGameName"), Text(player, "summonerName")];
            var mine = own[0] == me || own[2] == me;
            foreach (var name in own.OfType<string>().Where(n => n.Length > 0).Distinct())
                names.Add((name, number, mine, Text(player, "team") ?? ""));
            number++;
        }
        return names.GroupBy(n => n.Name).Where(g => g.Select(n => n.Player).Distinct().Count() == 1).ToDictionary(g => g.Key, g => (g.First().Mine, g.First().Team));
    }

    /// <summary>
    /// Adds what's new in League's list. An event from 3 seconds ago on the game's clock belongs 3 seconds back in the
    /// video. That's worked out once per event, right after it happened, so loading screens and pauses don't matter.
    /// </summary>
    /// <param name="gameTime">The game's clock, in seconds.</param>
    /// <param name="videoTime">How much video there was at that moment.</param>
    /// <returns>Whether anything was new.</returns>
    public bool Add(JsonElement list, double gameTime, double videoTime)
    {
        lock (_seen) // the engine asks for the summary from its own thread
        {
            var before = _seen.Count;
            foreach (var e in list.GetProperty("Events").EnumerateArray())
            {
                if (!e.TryGetProperty("EventID", out var id) || _seen.ContainsKey(id.GetInt32())) continue;
                var time = e.GetProperty("EventTime").GetDouble();
                _seen[id.GetInt32()] = new(time, id.GetInt32(), videoTime - (gameTime - time), Text(e, "EventName") ?? "", e.Clone());
            }
            return _seen.Count > before;
        }
    }

    /// <summary>What belongs on the recording. Events from before it started are left out.</summary>
    public List<GameEvent> Events()
    {
        // A multikill has the same time as its last kill, and has to come after it.
        List<Seen> all;
        lock (_seen) all = [.. _seen.Values.OrderBy(s => s.Time).ThenBy(s => s.Name == "Multikill").ThenBy(s => s.Order)];
        var events = new List<GameEvent>();
        foreach (var seen in all)
        {
            var e = seen.Details;
            var killer = Text(e, "KillerName") ?? "";
            var at = Math.Round(seen.At, 2);
            if (seen.Name == "Multikill" && IsMe(killer)) Join(events, e.GetProperty("KillStreak").GetInt32(), at);
            if (at < 0) continue;

            GameEvent? found = seen.Name switch
            {
                "ChampionKill" when IsMe(killer) => new(at, "kill", Ours: true),
                "ChampionKill" when IsMe(Text(e, "VictimName") ?? "") => new(at, "death", Ours: false),
                "ChampionKill" when e.TryGetProperty("Assisters", out var helpers) && helpers.EnumerateArray().Any(h => IsMe(h.GetString() ?? "")) => new(at, "assist", Ours: true),
                "DragonKill" => new(at, "dragon", Ours: IsOurs(killer), Dragon: Text(e, "DragonType"), Stolen: IsStolen(e)),
                "HeraldKill" => new(at, "herald", Ours: IsOurs(killer), Stolen: IsStolen(e)),
                "BaronKill" => new(at, "baron", Ours: IsOurs(killer), Stolen: IsStolen(e)),
                "HordeKill" => new(at, "voidgrubs", Ours: IsOurs(killer), Stolen: IsStolen(e)),
                "TurretKilled" => new(at, "turret", Ours: Not(TeamOf(Text(e, "TurretKilled") ?? ""))),
                "InhibKilled" => new(at, "inhibitor", Ours: Not(TeamOf(Text(e, "InhibKilled") ?? ""))),
                "Ace" => new(at, "ace", Ours: Text(e, "AcingTeam") is { Length: > 0 } team && OurTeam is not null ? team.Equals(OurTeam, StringComparison.OrdinalIgnoreCase) : null),
                _ => null,
            };
            if (found is not null) events.Add(found);
            else if (seen.Name is not ("ChampionKill" or "Multikill" or "GameStart" or "MinionsSpawning" or "FirstBrick" or "FirstBlood" or "GameEnd" or "InhibRespawningSoon" or "InhibRespawned"))
                Unknown.Add(seen.Name);
        }
        return events;
    }

    /// <summary>Makes one event of your last kills. A triple kill takes the double kill before it along.</summary>
    private static void Join(List<GameEvent> events, int count, double at)
    {
        GameEvent? last = null;
        double? from = null;
        for (var (i, left) = (events.Count - 1, count); i >= 0 && left > 0; i--)
        {
            if (events[i].Kind != "kill") continue;
            left -= events[i].Count;
            from = events[i].From ?? events[i].At;
            last ??= events[i];
            events.RemoveAt(i);
        }
        if (last is null) return; // they were all before the recording
        events.Add(last with { At = Math.Max(last.At, at), Count = count, From = from });
    }

    private bool IsMe(string name) => _names.TryGetValue(name, out var player) && player.Mine;

    private bool? IsOurs(string killer) => TeamOf(killer) is { } team && OurTeam is { } ours ? team == ours : null;

    private bool? Not(string? team) => team is not null && OurTeam is { } ours ? team != ours : null;

    /// <summary>ORDER or CHAOS, for a player, or for a minion or building with its team in its name.</summary>
    private string? TeamOf(string name) =>
        _names.TryGetValue(name, out var player) ? player.Team
            : TeamInName().Match(name) is { Success: true } m ? m.Groups[1].Value is "1" or "100" or "Order" ? "ORDER" : "CHAOS"
            : null;

    private static bool IsStolen(JsonElement e) => e.TryGetProperty("Stolen", out var value) && value.ToString().Equals("true", StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement from, string name) => from.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
