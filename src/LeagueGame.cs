using System.Text.Json;

namespace BabaClips;

/// <summary>
/// Your champion, your score and what happened, from the Live Client Data API that League itself serves on this PC during a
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
    private readonly Task _watching;
    private string? _riotId;
    private JsonElement _players;
    private (string Video, LeagueEvents Events)? _events; // of the recording that's on

    /// <summary>Null until the match has loaded, and in replays and Teamfight Tactics, which have no champion of yours.</summary>
    public Played? Played { get; private set; }

    public static bool Is(string exe) => exe.Equals("League of Legends.exe", StringComparison.OrdinalIgnoreCase);

    /// <param name="wantScore">Whether a full recording is on. A clip only needs the champion, so nothing is asked after that's known.</param>
    /// <param name="recorded">The recording that's on and how many seconds it has so far, or null.</param>
    public LeagueGame(Func<bool> wantScore, Func<(string Video, double Seconds)?> recorded)
    {
        var port = Environment.GetEnvironmentVariable("BABACLIPS_TEST_LEAGUE") ?? "https://127.0.0.1:2999";
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            // The game signs its own certificate. The address never leaves this PC.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        })
        { BaseAddress = new Uri($"{port}/liveclientdata/"), Timeout = TimeSpan.FromSeconds(3) };
        _watching = Task.Run(() => WatchAsync(wantScore, recorded));
    }

    private async Task WatchAsync(Func<bool> wantScore, Func<(string Video, double Seconds)?> recorded)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                if (Played is null && await TryAsync(FindChampionAsync) is false) return;
                if (Played is null || !wantScore()) continue;
                await TryAsync(ReadScoreAsync);
                await TryAsync(() => ReadEventsAsync(recorded));
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Null if League didn't answer, or not with what we expect. It refuses while the match is loading or closing.</summary>
    private async Task<bool?> TryAsync(Func<Task<bool>> ask)
    {
        try { return await ask(); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return null; }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { return null; } // timed out
    }

    /// <summary>Returns false if this match will never have one.</summary>
    private async Task<bool> FindChampionAsync()
    {
        var me = (await GetAsync("activeplayername")).GetString();
        if (string.IsNullOrEmpty(me)) return true; // still loading, or watching a replay
        if ((await GetAsync("gamestats")).GetProperty("gameMode").GetString() == "TFT") return false;

        var players = await GetAsync("playerlist");
        foreach (var player in players.EnumerateArray())
        {
            if (Text(player, "riotId") != me && Text(player, "summonerName") != me) continue;
            if (Text(player, "championName") is not { Length: > 0 } champion) break;
            _riotId = me;
            _players = players;
            Played = new(champion, League: LeagueLogs.Current());
            break;
        }
        return true;
    }

    private async Task<bool> ReadScoreAsync()
    {
        var s = await GetAsync($"playerscores?riotId={Uri.EscapeDataString(_riotId!)}");
        Played = Played! with
        {
            Kills = s.GetProperty("kills").GetInt32(),
            Deaths = s.GetProperty("deaths").GetInt32(),
            Assists = s.GetProperty("assists").GetInt32(),
        };
        return true;
    }

    private async Task<bool> ReadEventsAsync(Func<(string Video, double Seconds)?> recorded)
    {
        // The game's clock and the length of the video, as close together as they get.
        var clock = (await GetAsync("gamestats")).GetProperty("gameTime").GetDouble();
        if (recorded() is not var (video, seconds)) return false;
        var list = await GetAsync("eventdata");

        if (_events?.Video != video) _events = (video, new(_players, _riotId!));
        var events = _events.Value.Events;
        if (!events.Add(list, clock, seconds)) return true;
        try { GameEvents.Save(video, events.Events()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine($"Game events not saved: {ex.Message}"); }
        return true;
    }

    /// <summary>For the log, without anybody's name. No kills of yours next to a score that has some means that League writes names in a new way.</summary>
    public string? Summary => _events is var (_, events)
        ? $"League events: {string.Join(", ", events.Events().GroupBy(e => e.Kind).Select(g => $"{g.Count()} {g.Key}"))}{(events.Unknown.Count > 0 ? $"; unknown: {string.Join(", ", events.Unknown)}" : "")}"
        : null;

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
        _watching.Wait(TimeSpan.FromSeconds(2)); // it may be asking OBS how long the recording is
        _http.Dispose();
    }
}
