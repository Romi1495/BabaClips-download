using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>Which match a clip is from, so its page on a stats site can be opened.</summary>
/// <param name="Game">Riot's number for the match.</param>
/// <param name="Platform">Riot's name for the server, like NA1.</param>
/// <param name="RiotId">Your name and tag at the time, like Name#TAG.</param>
/// <param name="Account">Stays the same when you change your name.</param>
/// <param name="OnDeepLol">Whether DeepLoL has it. Null until it has been asked, see <see cref="DeepLol"/>.</param>
public sealed record LeagueMatch(string Game, string Platform, string RiotId, string Account, bool? OnDeepLol = null)
{
    /// <summary>The match on DeepLoL, or null for a server it doesn't have.</summary>
    /// <param name="riotId">Your name now. DeepLoL finds you by that, not by an old one.</param>
    public string? PageOnDeepLol(string riotId)
    {
        var region = Platform switch
        {
            "NA1" => "na", "EUW1" => "euw", "EUN1" => "eun", "KR" => "kr", "JP1" => "jp", "OC1" => "oce", "BR1" => "br",
            "LA1" => "lan", "LA2" => "las", "TR1" => "tr", "RU" or "RU1" => "ru", "SG2" => "sea", "TW2" => "tw", "VN2" => "vn", "ME1" => "me",
            _ => null,
        };
        var tag = riotId.LastIndexOf('#');
        return region is null || tag < 1 ? null
            : $"https://www.deeplol.gg/summoner/{region}/{Uri.EscapeDataString(riotId[..tag])}-{Uri.EscapeDataString(riotId[(tag + 1)..])}/matches/{Platform}_{Game}";
    }
}

/// <summary>
/// What League's own logs say about a match: its number, and your champion for League clips that were made
/// before BabaClips asked the game itself (see <see cref="LeagueGame"/>). League writes a log for every match
/// and only keeps them for some days. There's no score in them. Nothing leaves this PC. They also hold sign-in
/// tokens, so never keep or show a whole line.
/// </summary>
internal static partial class LeagueLogs
{
    public const string Game = "League of Legends";

    private static readonly TimeSpan Slack = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, Played?> Read = new(); // by log, null if there's no champion of yours

    [GeneratedRegex(@"\d\) '(.+)' \*\*LOCAL\*\* - Champion\((\w+)\)")]
    private static partial Regex OwnChampion();

    [GeneratedRegex(@"-(GameID|PlatformID|PlayerID)=(\w+)")]
    private static partial Regex Argument();

    /// <summary>One run of the game is one match, so a file belongs to the match that was on at the time in its name. That works for trims too.</summary>
    public static Dictionary<string, Played[]> Find(IReadOnlyList<ClipFile> files)
    {
        var found = new Dictionary<string, Played[]>();
        if (files.Count == 0) return found;
        var logs = Logs();
        foreach (var file in files)
        {
            var during = logs.Where(m => m.Start - Slack <= file.Made && file.Made <= m.End + Slack).OrderByDescending(m => m.Start).FirstOrDefault();
            if (during.Log is not null && Match(during.Log) is { } match) found[file.Path] = [match];
        }
        return found;
    }

    /// <summary>The match that's on now. Its log is written while you load in.</summary>
    public static LeagueMatch? Current()
    {
        try { return Logs().OrderByDescending(m => m.Start).FirstOrDefault().Log is { } log ? Match(log)?.League : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // the clip window looks again
    }

    private static List<(DateTime Start, DateTime End, string Log)> Logs()
    {
        var logs = new List<(DateTime Start, DateTime End, string Log)>();
        if (Folder() is not { } folder || !Directory.Exists(folder)) return logs;
        foreach (var match in new DirectoryInfo(folder).EnumerateDirectories())
            if (DateTime.TryParseExact(match.Name, "yyyy-MM-ddTHH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var start)
                && match.EnumerateFiles("*_r3dlog.txt").FirstOrDefault() is { } log)
                logs.Add((start, log.LastWriteTimeUtc, log.FullName));
        return logs;
    }

    private static Played? Match(string log)
    {
        if (Read.TryGetValue(log, out var known)) return known;
        try
        {
            using var file = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            string? game = null, platform = null, account = null;
            Match? own = null;
            var players = 0;
            while (file.ReadLine() is { } line)
            {
                // The arguments League was started with come first, all on one line.
                if (game is null)
                    foreach (Match a in Argument().Matches(line))
                        if (a.Groups[1].Value == "GameID") game = a.Groups[2].Value;
                        else if (a.Groups[1].Value == "PlatformID") platform = a.Groups[2].Value;
                        else account = a.Groups[2].Value;

                if (line.Contains("| CONNECTION READY |", StringComparison.Ordinal)) // one line for each player, all in a row
                {
                    players++;
                    if (OwnChampion().Match(line) is { Success: true } m) own = m;
                    continue;
                }
                if (own is null) continue;
                if (own.Groups[2].Value.StartsWith("TFT", StringComparison.OrdinalIgnoreCase)) return Read[log] = null;
                // Arena has 18 players and the Practice Tool one. DeepLoL has neither, so they don't get a match.
                var league = game is null or "0" || platform is null || players != 10 ? null : new LeagueMatch(game, platform, own.Groups[1].Value, account ?? "");
                return Read[log] = new(NameOf(own.Groups[2].Value), League: league);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null; // may still be loading, so look again next time
    }

    /// <summary>The logs use Riot's internal names. Most only miss their spaces.</summary>
    private static string NameOf(string id) => id.ToLowerInvariant() switch
    {
        "belveth" => "Bel'Veth",
        "chogath" => "Cho'Gath",
        "drmundo" => "Dr. Mundo",
        "fiddlesticks" => "Fiddlesticks",
        "kaisa" => "Kai'Sa",
        "khazix" => "Kha'Zix",
        "kogmaw" => "Kog'Maw",
        "ksante" => "K'Sante",
        "leblanc" => "LeBlanc",
        "monkeyking" => "Wukong",
        "nunu" => "Nunu & Willump",
        "reksai" => "Rek'Sai",
        "renata" => "Renata Glasc",
        "velkoz" => "Vel'Koz",
        _ => NewWord().Replace(id, " "),
    };

    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex NewWord();

    private static string? Folder()
    {
        if (Environment.GetEnvironmentVariable("BABACLIPS_TEST_LEAGUE_LOGS") is { } test) return test;
        if (!OperatingSystem.IsWindows()) return null;
        var root = @"C:\Riot Games\League of Legends";
        try // Riot notes where the game is, in case it isn't in the usual place
        {
            var about = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"Riot Games\Metadata\league_of_legends.live\league_of_legends.live.product_settings.yaml"));
            if (InstallPath().Match(about) is { Success: true } m) root = m.Groups[1].Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Path.Combine(root, "Logs", "GameLogs");
    }

    [GeneratedRegex(@"^product_install_full_path:\s*""?([^""\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex InstallPath();
}
