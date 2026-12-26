using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>A clip you posted on Medal, as its list on this PC describes it.</summary>
/// <param name="Page">Its public page on medal.tv.</param>
/// <param name="Time">When you posted it, in seconds since 1970.</param>
/// <param name="File">The name the clip had on your PC, if Medal still knows it.</param>
internal sealed record MedalPost(string Id, double Time, double? Seconds, string? File, string? Page, string? Game, string? Title)
{
    public string Key => KeyOf(Id);

    /// <summary>How the list of imported clips names a post, whether its file came from this PC or from Medal.</summary>
    public static string KeyOf(string id) => $"medal.tv/{id}";

    /// <summary>What Medal's copy of a clip roughly takes, going by one at 1080p and 60 fps. The real size is only known once it's downloaded.</summary>
    public long GuessedBytes => (long)((Seconds ?? 30) * 500_000);
}

/// <summary>Medal doesn't want any more requests right now, or has no video to give.</summary>
internal sealed class MedalSaidNo(string message, bool gone = false) : Exception(message)
{
    /// <summary>This post was deleted, so it says nothing about the others.</summary>
    public bool Gone => gone;
}

/// <summary>
/// Downloads clips you posted from their public pages on medal.tv. It doesn't sign in, so it only gets what
/// anyone with the link can see, and it asks for one thing at a time.
///
/// The page tells search engines where the video is, in a block of JSON made for that (schema.org). That's the
/// clip as it was posted. The video for link previews, which the page also has, comes with a watermark and an end card.
/// </summary>
internal sealed partial class MedalSite : IDisposable
{
    private static readonly string? TestSite = Environment.GetEnvironmentVariable("BABACLIPS_TEST_MEDAL_SITE");
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(TestSite is null ? 1 : 0.05);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60); // without any news from the site

    private readonly HttpClient _http = new() { Timeout = Patience, MaxResponseContentBufferSize = 16 << 20 };
    private bool _first = true;

    public MedalSite() => _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; clip-importer)");

    public void Dispose() => _http.Dispose();

    public static bool IsPage(string? page) => page?.StartsWith("https://medal.tv/", StringComparison.Ordinal) == true;

    [GeneratedRegex("""<script[^>]*type="application/ld\+json"[^>]*>(.*?)</script>""", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex StructuredData();

    /// <summary>Saves a post's video. The file only gets its real name once it's complete.</summary>
    /// <param name="made">When the clip was made, in UTC.</param>
    public async Task SaveAsync(MedalPost post, string target, DateTime made, CancellationToken cancel)
    {
        if (!_first) await Task.Delay(Pause, cancel);
        _first = false;

        string page;
        using (var answer = await GetAsync(new Uri(TestSite is null ? post.Page! : TestSite + new Uri(post.Page!).AbsolutePath), cancel))
            page = await answer.Content.ReadAsStringAsync(cancel);
        var address = StructuredData().Matches(page).Select(m => VideoIn(m.Groups[1].Value)).FirstOrDefault(a => a is not null)
            ?? throw new MedalSaidNo("Its page has no video.");

        var partial = target + SafeCopy.Partial;
        try
        {
            using (var video = await GetAsync(address, cancel))
            {
                var size = video.Content.Headers.ContentLength;
                if (SafeCopy.Free(Path.GetDirectoryName(target)!) is { } free && free - SafeCopy.KeepFree < (size ?? post.GuessedBytes)) throw new DriveFull();
                await using var input = await video.Content.ReadAsStreamAsync(cancel);
                await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                var buffer = new byte[1 << 17];
                while (true)
                {
                    stalled.CancelAfter(Patience);
                    var read = await input.ReadAsync(buffer, stalled.Token);
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                }
                if (size is not null && output.Length != size) throw new HttpRequestException("The download was cut off.");
                output.Flush(flushToDisk: true);
            }
            // Another length means it's some other video.
            if (Mp4.Read(partial) is not { } info || (post.Seconds is { } seconds && Math.Abs(info.Seconds - seconds) > 1.5)) throw new MedalSaidNo("Its video isn't the clip you posted.");
            File.SetLastWriteTimeUtc(partial, made); // the date in the list
            File.Move(partial, target, overwrite: false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new HttpRequestException("The download stopped."); }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The next step can't go to another site than Medal's, whatever the page says.</summary>
    private static bool IsMedal(Uri? address) => address is not null && (TestSite is not null ? address.Authority == new Uri(TestSite).Authority
        : address.Scheme == Uri.UriSchemeHttps && (address.Host == "medal.tv" || address.Host.EndsWith(".medal.tv", StringComparison.Ordinal)));

    private async Task<HttpResponseMessage> GetAsync(Uri address, CancellationToken cancel)
    {
        if (!IsMedal(address)) throw new MedalSaidNo("Its video isn't on Medal's site.");
        HttpResponseMessage answer;
        try { answer = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancel); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new HttpRequestException("Medal didn't answer."); }
        if (answer.IsSuccessStatusCode && IsMedal(answer.RequestMessage?.RequestUri)) return answer;
        var status = answer.StatusCode;
        answer.Dispose();
        throw status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable ? new SlowDown()
            : new MedalSaidNo($"Medal answered with {(int)status}.", gone: status is HttpStatusCode.NotFound or HttpStatusCode.Gone);
    }

    private static Uri? VideoIn(string json)
    {
        try
        {
            using var data = JsonDocument.Parse(json);
            return (data.RootElement.ValueKind == JsonValueKind.Array ? data.RootElement.EnumerateArray().ToArray() : [data.RootElement])
                .Select(d => Medal.Text(d, "contentUrl")).Where(a => a is not null)
                .Select(a => Uri.TryCreate(a, UriKind.Absolute, out var address) ? address : null).FirstOrDefault();
        }
        catch (JsonException) { return null; }
    }

    public sealed class SlowDown() : Exception("Medal asked BabaClips to slow down.");
    public sealed class DriveFull() : Exception("The drive with your clips folder is full.");
}
