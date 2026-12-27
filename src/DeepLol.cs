using System.Net.Http.Headers;
using System.Text.Json;

namespace BabaClips;

/// <summary>
/// Whether DeepLoL has a League match. It leaves out modes like Arena and shows an empty page for those, and
/// League's log doesn't name the mode, so the site is asked. It only hears the number of the match.
/// </summary>
internal static class DeepLol
{
    private static readonly string Site = Environment.GetEnvironmentVariable("BABACLIPS_TEST_DEEPLOL") ?? "https://b2c-api-cdn.deeplol.gg";

    /// <summary>DeepLoL's own page asks this address. It isn't a public API, so any surprise counts as not knowing.</summary>
    /// <returns>Null if that's unknown.</returns>
    public static async Task<bool?> HasAsync(LeagueMatch match)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("BabaClips", "1.0"));
            using var reply = await http.GetAsync($"{Site}/match/match-cached?match_id={match.Platform}_{match.Game}&platform_id={match.Platform}");
            reply.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync());
            return json.RootElement.GetProperty("match_basic_dict").GetProperty("match_id").GetString() is { Length: > 0 };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Console.WriteLine($"Couldn't ask DeepLoL about a match: {ex.Message}");
            return null;
        }
    }
}
