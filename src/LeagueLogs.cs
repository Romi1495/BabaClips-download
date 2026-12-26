using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>
/// Your champion in League clips that were made before BabaClips asked the game itself (see
/// <see cref="LeagueGame"/>). League writes a log for every match and keeps them for a while, and each one
/// names the champion you loaded in with. There's no score in them. Nothing leaves this PC.
/// </summary>
internal static partial class LeagueLogs
{
    public const string Game = "League of Legends";

    private static readonly TimeSpan Slack = TimeSpan.FromMinutes(1);
    private static readonly ConcurrentDictionary<string, string> Read = new(); // log -> champion, or empty for none

    [GeneratedRegex(@"\*\*LOCAL\*\* - Champion\((\w+)\)")]
    private static partial Regex OwnChampion();

    /// <summary>One run of the game is one match, so a file belongs to the match that was on at the time in its name. That works for trims too.</summary>
    public static Dictionary<string, Played[]> Find(IReadOnlyList<ClipFile> files)
    {
        var found = new Dictionary<string, Played[]>();
        if (files.Count == 0 || Folder() is not { } folder || !Directory.Exists(folder)) return found;

        var matches = new List<(DateTime Start, DateTime End, string Log)>();
        foreach (var match in new DirectoryInfo(folder).EnumerateDirectories())
            if (DateTime.TryParseExact(match.Name, "yyyy-MM-ddTHH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var start)
                && match.EnumerateFiles("*_r3dlog.txt").FirstOrDefault() is { } log)
                matches.Add((start, log.LastWriteTimeUtc, log.FullName));

        foreach (var file in files)
        {
            var during = matches.Where(m => m.Start - Slack <= file.Made && file.Made <= m.End + Slack).OrderByDescending(m => m.Start).FirstOrDefault();
            if (during.Log is not null && Champion(during.Log) is { Length: > 0 } champion) found[file.Path] = [new(champion)];
        }
        return found;
    }

    private static string Champion(string log)
    {
        if (Read.TryGetValue(log, out var champion)) return champion;
        try
        {
            using var file = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (file.ReadLine() is { } line)
                if (OwnChampion().Match(line) is { Success: true } m)
                    return Read[log] = m.Groups[1].Value.StartsWith("TFT", StringComparison.OrdinalIgnoreCase) ? "" : NameOf(m.Groups[1].Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return ""; // may still be loading, so look again next time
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
