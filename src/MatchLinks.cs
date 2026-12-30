using System.Text.Json;

namespace BabaClips;

/// <summary>The match a shared clip is from, for the button on its page. Everyone with the link can read this.</summary>
/// <param name="League">Always with OP.GG's code, and without the number of your account.</param>
/// <param name="Deadlock">The number of the match, for Statlocker.</param>
public sealed record ClipMatch(LeagueMatch? League = null, long? Deadlock = null)
{
    /// <summary>The site and the match's address there, made when a page is drawn, so publishing the website corrects every page if a site changes.</summary>
    public (string Site, string Icon, string Page)? Link =>
        League is { OpGg: not null, RiotId: { } name } && League.PageOnOpGg(name) is { } page ? ("OP.GG", "opgg", page)
        : Deadlock is { } number ? ("Statlocker", "statlocker", DeadlockMatches.PageOf(number)) : null;
}

/// <summary>
/// Finds the match for a clip's page. OP.GG often doesn't have it yet when you share a clip. Then uploads.json says that
/// the page still lacks it, and the clip window adds it later.
/// </summary>
internal static class MatchLinks
{
    /// <summary>OP.GG only tells us about the last 20 games, so older clips have no chance anymore.</summary>
    private static readonly TimeSpan KeepTrying = TimeSpan.FromDays(7);
    private static readonly string? TestSite = Environment.GetEnvironmentVariable("BABACLIPS_TEST_SITE"); // stands in for https://babaclips.com

    /// <summary>Whether clips of this game can have a match at all.</summary>
    public static bool Covers(string path) => Uploader.GameName(path) is LeagueLogs.Game or DeadlockMatches.Game;

    /// <summary>What BabaClips knows without asking anyone. Null if a file shows several matches, because then none is the right one.</summary>
    public static ClipMatch? Known(string path)
    {
        var all = Characters.Load();
        return all.GetValueOrDefault(Characters.NameOf(path)) switch
        {
            [{ League: { OpGg: not null, Region: not null } league }] => new(league with { RiotId = NameNow(all, league), Account = "" }),
            [{ Deadlock: { } number }] => new(Deadlock: number),
            _ => null,
        };
    }

    /// <summary>The match, asking OP.GG if that's needed.</summary>
    public static async Task<ClipMatch?> FindAsync(string path)
    {
        try
        {
            if (Known(path) is { } known) return known;
            if (Unfound(path) is not { } league) return null;
            await AskOpGgAsync(league);
            return Known(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; } // sharing works without it
    }

    /// <summary>
    /// Asks OP.GG for a player's last 20 games and keeps the code of every match in the answer, because older ones drop off its list.
    /// </summary>
    /// <returns>The games, or null if OP.GG can't say.</returns>
    public static async Task<OpGg.Game[]?> AskOpGgAsync(LeagueMatch match)
    {
        if (match.Region is not { } region || await OpGg.GamesAsync(region, NameNow(Characters.Load(), match)) is not { } games) return null;
        var found = new Dictionary<string, Played[]>();
        foreach (var (file, played) in Characters.Load())
            if (played is [{ League: { OpGg: null, Start: { } start } league } only] && SameAccount(league, match) && OpGg.At(games, start) is { } game)
                found[file] = [only with { League = league with { OpGg = game.Page } }];
        Characters.Set(found);
        return games;
    }

    /// <summary>After a change of name, your newest clip on the same account has the name OP.GG knows you by.</summary>
    public static string NameNow(Dictionary<string, Played[]> all, LeagueMatch match) =>
        all.Values.SelectMany(p => p).Select(p => p.League).OfType<LeagueMatch>().Where(m => SameAccount(m, match))
            .MaxBy(m => long.TryParse(m.Game, out var n) ? n : 0)?.RiotId ?? match.RiotId;

    private static bool SameAccount(LeagueMatch a, LeagueMatch b) => a == b || (a.Account != "" && a.Account == b.Account && a.Platform == b.Platform);

    private static LeagueMatch? Unfound(string path) =>
        Characters.Load().GetValueOrDefault(Characters.NameOf(path)) is [{ League: { OpGg: null, Start: not null, Region: not null } league }] ? league : null;

    // ---- pages that went online without their match --------------------------

    /// <summary>Shared clips whose page can still get its button.</summary>
    private static List<string> Waiting() => UploadHistory.Load()
        .Where(u => u.Value.LacksMatch && DateTime.UtcNow - u.Value.UploadedUtc < KeepTrying).Select(u => u.Key).ToList();

    /// <param name="ask">Whether OP.GG may be asked. If not, only what is known by now is added.</param>
    /// <param name="pages">Held while a page changes, so that a link you remove at that moment doesn't come back.</param>
    public static async Task AddMissingAsync(Settings settings, bool ask, SemaphoreSlim pages, CancellationToken cancel)
    {
        if (!settings.MatchLinks || Waiting() is not { Count: > 0 } waiting || !AwsAccount.Exists) return;

        // One question covers every clip of the same account.
        var asked = new List<LeagueMatch>();
        foreach (var path in ask ? waiting : [])
            if (Unfound(path) is { } league && !asked.Exists(a => SameAccount(a, league)))
            {
                asked.Add(league);
                await AskOpGgAsync(league);
            }

        string? template = null;
        foreach (var path in waiting)
        {
            if (Known(path) is not { } match) continue;
            await pages.WaitAsync(cancel);
            try
            {
                if (!UploadHistory.Load().TryGetValue(path, out var clip) || !clip.LacksMatch) continue;
                var account = AwsAccount.Load();
                var aws = new Aws(account.AccessKeyId, account.SecretAccessKey, account.Bucket);
                var link = new Uri(clip.Url);
                var id = link.AbsolutePath.Trim('/');
                // From the website, because a friend's key may replace its own pages but not read them.
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                using var reply = await http.GetAsync($"{TestSite ?? $"https://{link.Host}"}/d/{id}.json", cancel);
                reply.EnsureSuccessStatusCode();
                var page = JsonSerializer.Deserialize<ClipPage>(await reply.Content.ReadAsByteArrayAsync(cancel)) ?? throw new JsonException("The page has no details.");
                template ??= await Site.TemplateAsync(aws, cancel);
                await Site.PutPageAsync(aws, link.Host, id, page with { Match = match }, template, cancel);
                UploadHistory.Set(path, clip with { LacksMatch = false });
            }
            // The next time the window opens tries again.
            catch (Exception ex) when (ex is HttpRequestException or AwsException or JsonException or IOException || (ex is TaskCanceledException && !cancel.IsCancellationRequested))
            {
                Console.WriteLine($"Couldn't add the match to a shared clip: {ex.Message}");
            }
            finally { pages.Release(); }
        }
    }
}
