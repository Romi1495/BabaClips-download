using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>
/// Finds a League match on OP.GG. Its address for a match holds a code of its own. The interface it offers to other
/// programs (MCP) lists a player's last 20 games with that code, and the time tells which one it is. It's asked
/// when you press the button or share a clip, and for shared clips that still lack their match. It hears your Riot ID.
/// </summary>
internal static partial class OpGg
{
    private static readonly string Site = Environment.GetEnvironmentVariable("BABACLIPS_TEST_OPGG") ?? "https://mcp-api.op.gg/mcp";

    /// <param name="Page">The end of the match's address: OP.GG's code and when the match ended.</param>
    public sealed record Game(string Page, DateTime Start);

    [GeneratedRegex(@"GameHistory\(""([\w=-]+)"",""([^""]+)"",(\d+)\)")]
    private static partial Regex Listed();

    /// <returns>The newest first, or null if OP.GG can't say.</returns>
    public static async Task<Game[]?> GamesAsync(string region, string riotId)
    {
        try
        {
            var tag = riotId.LastIndexOf('#');
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("BabaClips", "1.0"));
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            var question = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new
                {
                    name = "lol_list_summoner_matches",
                    arguments = new
                    {
                        game_name = riotId[..tag], tag_line = riotId[(tag + 1)..], region = region.ToUpperInvariant(), limit = 20,
                        desired_output_fields = new[] { "data.game_history[].{id,created_at,game_length_second}" }, client_app = "BabaClips",
                    },
                },
            });
            using var reply = await http.PostAsync(Site, new StringContent(question, Encoding.UTF8, "application/json"));
            reply.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync());
            var text = json.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
            var games = Listed().Matches(text).Select(g =>
            {
                var end = DateTimeOffset.Parse(g.Groups[2].Value, CultureInfo.InvariantCulture);
                return new Game($"{Uri.EscapeDataString(g.Groups[1].Value)}/{end.ToUnixTimeMilliseconds()}", end.UtcDateTime.AddSeconds(-int.Parse(g.Groups[3].Value, CultureInfo.InvariantCulture)));
            }).OrderByDescending(g => g.Start).ToArray();
            return games.Length > 0 ? games : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or FormatException or OverflowException)
        {
            Console.WriteLine($"Couldn't ask OP.GG about a match: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The game that started at a time. The start and not the time of a clip, because Arena games overlap: you can
    /// leave one early and be in the next while the first goes on. The starts differ by 2 to 4 seconds from League's.
    /// </summary>
    public static Game? At(IEnumerable<Game> games, DateTime start) =>
        games.Where(g => (g.Start - start).Duration() < TimeSpan.FromMinutes(1)).MinBy(g => (g.Start - start).Duration());
}
