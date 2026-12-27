using System.Text.Json;

namespace BabaClips;

/// <summary>
/// Your champion and score, from the Live Client Data API that League itself serves on this PC during a
/// match. Riot documents it for programs like this one, so nothing touches the game or its anti-cheat.
///
/// It runs in the engine, so it's gone when the game closes. The game takes the API down with it, which
/// is why the score is read during the match and the last one is kept.
/// </summary>
internal sealed class LeagueGame : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stop = new();
    private readonly HttpClient _http;
    private string? _riotId;

    /// <summary>Null until the match has loaded, and in replays and Teamfight Tactics, which have no champion of yours.</summary>
    public Played? Played { get; private set; }

    public static bool Is(string exe) => exe.Equals("League of Legends.exe", StringComparison.OrdinalIgnoreCase);

    /// <param name="wantScore">Whether a full recording is on. A clip only needs the champion, so nothing is asked after that's known.</param>
    public LeagueGame(Func<bool> wantScore)
    {
        var port = Environment.GetEnvironmentVariable("BABACLIPS_TEST_LEAGUE") ?? "https://127.0.0.1:2999";
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            // The game signs its own certificate. The address never leaves this PC.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        })
        { BaseAddress = new Uri($"{port}/liveclientdata/"), Timeout = TimeSpan.FromSeconds(3) };
        _ = Task.Run(() => WatchAsync(wantScore));
    }

    private async Task WatchAsync(Func<bool> wantScore)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    if (Played is null && !await FindChampionAsync()) return;
                    if (Played is not null && wantScore()) await ReadScoreAsync();
                }
                // Refused or 404 while the match is loading or closing. Keep what we have.
                catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException) { }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { } // timed out
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Returns false if this match will never have one.</summary>
    private async Task<bool> FindChampionAsync()
    {
        var me = (await GetAsync("activeplayername")).GetString();
        if (string.IsNullOrEmpty(me)) return true; // still loading, or watching a replay
        if ((await GetAsync("gamestats")).GetProperty("gameMode").GetString() == "TFT") return false;

        foreach (var player in (await GetAsync("playerlist")).EnumerateArray())
        {
            if (Text(player, "riotId") != me && Text(player, "summonerName") != me) continue;
            if (Text(player, "championName") is not { Length: > 0 } champion) break;
            _riotId = me;
            Played = new(champion, League: LeagueLogs.Current());
            break;
        }
        return true;
    }

    private async Task ReadScoreAsync()
    {
        var s = await GetAsync($"playerscores?riotId={Uri.EscapeDataString(_riotId!)}");
        Played = Played! with
        {
            Kills = s.GetProperty("kills").GetInt32(),
            Deaths = s.GetProperty("deaths").GetInt32(),
            Assists = s.GetProperty("assists").GetInt32(),
        };
    }

    private static string? Text(JsonElement from, string name) => from.TryGetProperty(name, out var value) ? value.GetString() : null;

    private async Task<JsonElement> GetAsync(string path)
    {
        using var reply = await _http.GetAsync(path, _stop.Token);
        reply.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(_stop.Token));
        return json.RootElement.Clone();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _http.Dispose();
    }
}
