using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>
/// Your operator and score in Siege, from the replays the game saves after every round (its MatchReplay
/// folder). The format isn't documented: what's known here comes from the open-source r6-dissect project
/// (MIT license) and from comparing files. A new season can change it, so every step is checked, and a
/// file that doesn't add up gives no score, or no name, instead of a wrong one.
///
/// Only files on disk are read, never the game, and not while it runs. Siege deletes old replays, which
/// is why the names are kept.
/// </summary>
internal static partial class SiegeReplays
{
    public const string Game = "Rainbow Six Siege";

    /// <summary>Longer than any round. Older replays are skipped without opening them.</summary>
    private static readonly TimeSpan LongestRound = TimeSpan.FromMinutes(20);

    private sealed record Round(string File, string Match, string Me, string[] Players, Played Played);

    public static Dictionary<string, Played[]> Find(IReadOnlyList<ClipFile> files)
    {
        var found = new Dictionary<string, Played[]>();
        if (files.Count == 0 || Running()) return found;
        var replays = Folders().Where(Directory.Exists).SelectMany(f => new DirectoryInfo(f).EnumerateFiles("*.rec", SearchOption.AllDirectories)).ToList();

        var rounds = new Dictionary<string, Round?>();
        foreach (var file in files)
        {
            var near = replays.Where(r => r.LastWriteTimeUtc > file.From && r.LastWriteTimeUtc - LongestRound < file.To)
                .Select(r => rounds.TryGetValue(r.FullName, out var known) ? known : rounds[r.FullName] = ReadRound(r)).OfType<Round>().ToList();
            var chosen = file.Choose(near.Select(r => r.Played));
            if (chosen.Length == 0) continue;
            if (file.IsSession) chosen = WithScores(file, chosen, near);
            found[file.Path] = chosen;
        }
        return found;
    }

    /// <summary>Adds the score of each round. If one round of a match can't be read, that match gets no score, because the total would be wrong.</summary>
    private static Played[] WithScores(ClipFile file, Played[] chosen, List<Round> rounds)
    {
        var unsure = new HashSet<string?>();
        for (var i = 0; i < chosen.Length; i++)
        {
            if (!file.ShowsEndOf(chosen[i])) continue; // the recording stopped during this round
            if (ReadScore(rounds.First(r => ReferenceEquals(r.Played, chosen[i]))) is { } s)
                chosen[i] = chosen[i] with { Kills = s.Kills, Deaths = s.Deaths, Assists = s.Assists };
            else unsure.Add(chosen[i].Match);
        }
        return chosen.Select(p => unsure.Contains(p.Match) ? p with { Kills = null, Deaths = null, Assists = null } : p).ToArray();
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // ---- the start of a replay: who played what --------------------------------

    /// <summary>The start isn't compressed. It's a list of names and values, with a set of them for each player.</summary>
    private static Round? ReadRound(FileInfo file)
    {
        try
        {
            using var stream = Open(file.FullName);
            var data = new byte[(int)Math.Min(stream.Length, 256 * 1024)];
            stream.ReadExactly(data);
            if (!data.AsSpan().StartsWith("dissect"u8)) return null;

            var about = new Dictionary<string, string>();
            var players = new List<Dictionary<string, string>>();
            foreach (var (key, value) in Header(data))
            {
                if (key == "playerid") players.Add([]);
                if (players.Count > 0) players[^1].TryAdd(key, value);
                about[key] = value;
            }

            // Someone who only watched has no player of their own.
            var me = players.FirstOrDefault(p => p["playerid"] == about.GetValueOrDefault("recordingplayerid"));
            if (me is null || OperatorName(me.GetValueOrDefault("rolename")) is not { Length: > 0 } name) return null;
            if (!DateTime.TryParseExact(about.GetValueOrDefault("datetime"), "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var start)) return null;
            // The file is finished when the round is.
            var match = about.GetValueOrDefault("id") ?? file.DirectoryName!;
            return new(file.FullName, match, me.GetValueOrDefault("playername") ?? "",
                players.Select(p => p.GetValueOrDefault("playername") ?? "").ToArray(),
                new(name, Start: start, End: file.LastWriteTimeUtc, Match: match));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }

    private static List<(string Key, string Value)> Header(byte[] data)
    {
        // It begins after the second run of seven zeros.
        int at = 7, zeros = 0;
        for (var runs = 0; runs < 2; at++)
        {
            if (at >= data.Length) throw new InvalidDataException();
            zeros = data[at] == 0 ? zeros + 1 : 0;
            if (zeros == 7) { runs++; zeros = 0; }
        }

        string Next()
        {
            if (at + 8 > data.Length) throw new InvalidDataException();
            var length = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(at));
            if (length < 0 || length > data.Length - at - 8) throw new InvalidDataException();
            at += 8 + (int)length;
            return Encoding.UTF8.GetString(data, at - (int)length, (int)length);
        }

        var list = new List<(string, string)>();
        do list.Add((Next(), Next()));
        while (list[^1].Item1 != "teamscore1");
        return list;
    }

    /// <summary>"CAPITÃO" as "Capitão". Newer seasons put invisible characters in some names.</summary>
    private static string OperatorName(string? name)
    {
        var text = new string((name ?? "").Where(c => CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.Control)).ToArray()).Trim();
        return text.ToUpperInvariant() is "IQ" ? "IQ" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text.ToLowerInvariant());
    }

    // ---- the rest of a replay: what happened ------------------------------------

    private static ReadOnlySpan<byte> FrameStart => [0x28, 0xB5, 0x2F, 0xFD];
    private static ReadOnlySpan<byte> Feed => [0x59, 0x34, 0xE5, 0x8B, 0x04];
    private static ReadOnlySpan<byte> FeedKill => [0x00, 0x22, 0xD9, 0x13, 0x3C, 0xBA];
    private static ReadOnlySpan<byte> PlayerPacket => [0x22, 0x07, 0x94, 0x9B, 0xDC];
    private static ReadOnlySpan<byte> PlayerObject => [0x27, 0xC0, 0x8D, 0xCA];
    private static ReadOnlySpan<byte> RowOwner => [0xEB, 0x21, 0x9B, 0x38];
    private static ReadOnlySpan<byte> RowOwnerEnd => [0, 0, 0, 0, 0x18, 0xA5, 0x91, 0xA1];
    private static ReadOnlySpan<byte> RowKills => [0, 0, 0, 0, 0x1C, 0xD2, 0xB1, 0x9D, 0x04];
    private static ReadOnlySpan<byte> RowAssists => [0, 0, 0, 0, 0x4D, 0x73, 0x7F, 0x9E, 0x04];

    private static (int Kills, int Deaths, int Assists)? ReadScore(Round round)
    {
        try
        {
            using var stream = Open(round.File);
            var packed = new byte[stream.Length];
            stream.ReadExactly(packed);

            var zstd = new Zstd();
            for (int at = 0, next; at < packed.Length && (next = packed.AsSpan(at).IndexOf(FrameStart)) >= 0;)
            {
                at += next;
                at += zstd.Append(packed.AsSpan(at));
            }
            return Score(zstd.Output, round);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException) { return null; }
    }

    private static (int, int, int)? Score(ReadOnlySpan<byte> data, Round round)
    {
        // Kills and deaths come from the kill feed, which names both players.
        int kills = 0;
        var dead = new HashSet<string>();
        foreach (var at in All(data, Feed))
        {
            var entry = at + Feed.Length + 38;
            if (entry + FeedKill.Length >= data.Length || !data[entry..].StartsWith(FeedKill)) continue;
            entry += FeedKill.Length;
            var killer = Text(data, ref entry);
            entry += 15;
            var target = Text(data, ref entry);
            if (target != "" && dead.Add(target) && killer == round.Me && target != round.Me) kills++;
        }

        // Assists are only on the scoreboard, whose rows are numbered instead of named.
        var rows = new List<(uint Row, uint First, uint Last)>();
        foreach (var at in All(data, RowKills))
            if (at >= 5 && data[at - 5] == 0x23)
            {
                uint row = Number(data, at - 4), total = Number(data, at + RowKills.Length);
                var i = rows.FindIndex(r => r.Row == row);
                if (i < 0) rows.Add((row, total, total));
                else rows[i] = rows[i] with { Last = total };
            }
        if (MyRow(data, round, rows) is not { } mine) return null;
        // The two have to agree, or this is someone else's row, or the format changed.
        if (mine.Last - mine.First != kills) return null;
        var assists = 0;
        foreach (var at in All(data, RowAssists))
            if (at >= 5 && data[at - 5] == 0x23 && Number(data, at - 4) == mine.Row) assists++;
        return (kills, dead.Contains(round.Me) ? 1 : 0, assists);
    }

    private static (uint Row, uint First, uint Last)? MyRow(ReadOnlySpan<byte> data, Round round, List<(uint Row, uint First, uint Last)> rows)
    {
        var order = new List<string>(); // players as they first appear
        var mine = new HashSet<ulong>(); // what the replay calls me
        foreach (var at in All(data, PlayerPacket))
        {
            var text = at + PlayerPacket.Length;
            var name = Text(data, ref text);
            if (!round.Players.Contains(name)) continue;
            if (!order.Contains(name)) order.Add(name);
            if (name != round.Me) continue;
            var from = Math.Max(0, at - 96);
            var id = from + data[from..at].LastIndexOf(PlayerObject);
            if (id >= from + 9 && data[id - 9] == 0x1B) mine.Add(BinaryPrimitives.ReadUInt64LittleEndian(data[(id - 8)..]));
        }

        // Newer replays say whose row it is.
        var linked = false;
        foreach (var at in All(data, RowOwner))
        {
            if (at < 9 || data[at - 9] != 0x1B || at + 16 > data.Length || !data[(at + 8)..].StartsWith(RowOwnerEnd)) continue;
            linked = true;
            if (!mine.Contains(BinaryPrimitives.ReadUInt64LittleEndian(data[(at - 8)..]))) continue;
            var row = Number(data, at + 4);
            var i = rows.FindIndex(r => r.Row == row);
            if (i >= 0) return rows[i];
        }
        // Older ones only keep both in the same order.
        var place = order.IndexOf(round.Me);
        return !linked && place >= 0 && rows.Count == order.Count ? rows[place] : null;
    }

    private static uint Number(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private static string Text(ReadOnlySpan<byte> data, ref int at)
    {
        int length = data[at], from = at + 1;
        at = from + length;
        return Encoding.UTF8.GetString(data.Slice(from, length));
    }

    private static List<int> All(ReadOnlySpan<byte> data, ReadOnlySpan<byte> pattern)
    {
        var places = new List<int>();
        for (int at = 0, next; (next = data[at..].IndexOf(pattern)) >= 0; at += next + pattern.Length) places.Add(at + next);
        return places;
    }

    // ---- where the replays are ---------------------------------------------------

    private static bool Running()
    {
        foreach (var name in new[] { "RainbowSix", "RainbowSix_Vulkan", "RainbowSix_DX11", "RainbowSix_BE" })
        {
            var running = Process.GetProcessesByName(name);
            foreach (var p in running) p.Dispose();
            if (running.Length > 0) return true;
        }
        return false;
    }

    [GeneratedRegex(@"""path""\s*""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex SteamLibrary();

    private static IEnumerable<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("BABACLIPS_TEST_SIEGE") is { } test) return [test];
        if (!OperatingSystem.IsWindows()) return [];
        var games = new List<string>();
        try
        {
            using var steam = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steam?.GetValue("SteamPath") is string root && Path.Combine(root, "steamapps", "libraryfolders.vdf") is var list && File.Exists(list))
                foreach (Match library in SteamLibrary().Matches(File.ReadAllText(list)))
                    if (Path.Combine(library.Groups[1].Value.Replace(@"\\", @"\"), "steamapps", "common") is var common && Directory.Exists(common))
                        games.AddRange(Directory.EnumerateDirectories(common, "Tom Clancy's Rainbow Six Siege*"));

            using var ubisoft = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
            foreach (var id in ubisoft?.GetSubKeyNames() ?? [])
            {
                using var install = ubisoft!.OpenSubKey(id);
                if (install?.GetValue("InstallDir") is string folder && folder.Contains("Rainbow Six Siege", StringComparison.OrdinalIgnoreCase)) games.Add(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        // The Steam version can be listed by Ubisoft too.
        return games.Select(g => Path.GetFullPath(Path.Combine(g, "MatchReplay"))).Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
