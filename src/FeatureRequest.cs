using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BabaClips;

/// <summary>
/// A wish written in Settings. It goes to babaclips.com, where the function in cloud/babaclips.yaml makes it an issue in
/// the private repository. Nobody needs a key for it, and there is no secret in here to find.
/// </summary>
internal sealed record FeatureRequest(string Text, string Name)
{
    // Not the ClipDomain setting: requests go to whoever makes BabaClips, wherever your clips are.
    private static readonly string Address = Environment.GetEnvironmentVariable("BABACLIPS_TEST_REQUESTS") ?? "https://babaclips.com/request";

    public async Task SendAsync(CancellationToken cancel)
    {
        var version = Updates.IsRelease ? Updates.Text(Updates.Current) : "built from source";
        var body = JsonSerializer.SerializeToUtf8Bytes(new { text = Text.Trim(), name = Name.Trim(), version });
        using var request = new HttpRequestMessage(HttpMethod.Post, Address) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("x-amz-content-sha256", Convert.ToHexStringLower(SHA256.HashData(body))); // AWS refuses a body without it

        HttpStatusCode status;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var response = await http.SendAsync(request, cancel);
            status = response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException("Couldn't send it. Check your connection and try again.");
        }
        if (status == HttpStatusCode.TooManyRequests) throw new InvalidOperationException("There were too many requests today. Try again tomorrow.");
        // Only the function answers "created", so a page or an error from the website never counts as sent.
        if (status != HttpStatusCode.Created) throw new InvalidOperationException("Requests can't be delivered right now. Try again later.");
    }
}
