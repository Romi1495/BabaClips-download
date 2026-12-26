using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace BabaClips;

public sealed class AwsException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// The few AWS calls BabaClips makes, signed with Signature Version 4. The official SDK would do the
/// same but add several megabytes to a tray app that uses it for a few seconds at a time.
/// </summary>
public sealed class Aws(string accessKeyId, string secretAccessKey, string bucket)
{
    public const string Region = "us-east-1"; // where babaclips.yaml puts the bucket

    // Point this at a local S3 server for tests.
    private static readonly string? TestEndpoint = Environment.GetEnvironmentVariable("BABACLIPS_TEST_S3");

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
    })
    { Timeout = Timeout.InfiniteTimeSpan }; // big clips on slow uplinks. Each call passes a token instead.

    public async Task PutAsync(string key, string contentType, string cacheControl, Stream body,
        Action<long>? progress, CancellationToken cancel)
    {
        var length = body.Length;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(body, cancel)); // S3 rejects a damaged upload
        body.Position = 0;

        using var request = new HttpRequestMessage(HttpMethod.Put, ObjectUri(key)) { Content = new ProgressContent(body, progress) };
        request.Content.Headers.ContentLength = length;
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        request.Headers.TryAddWithoutValidation("Cache-Control", cacheControl);
        (await SendAsync(request, "s3", hash, cancel)).Dispose();
    }

    public async Task DeleteAsync(string key, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, ObjectUri(key));
        (await SendAsync(request, "s3", EmptyHash, cancel)).Dispose(); // deleting something already gone succeeds
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ObjectUri(key));
        try
        {
            using var response = await SendAsync(request, "s3", EmptyHash, cancel);
            return await response.Content.ReadAsByteArrayAsync(cancel);
        }
        catch (AwsException ex) when (ex.Code == "NoSuchKey") { return null; }
    }

    /// <summary>Adds up everything in the bucket, or only what starts with <paramref name="prefix"/>.</summary>
    public async Task<long> TotalBytesAsync(string prefix, CancellationToken cancel) => (await ListAsync(prefix, cancel)).Sum(o => o.Bytes);

    public async Task<List<(string Key, long Bytes)>> ListAsync(string prefix, CancellationToken cancel)
    {
        var filter = prefix == "" ? "" : $"&prefix={Uri.EscapeDataString(prefix)}"; // the signature wants the parameters in alphabetical order
        var all = new List<(string, long)>();
        string? next = null;
        do
        {
            var query = next is null ? $"list-type=2{filter}" : $"continuation-token={Uri.EscapeDataString(next)}&list-type=2{filter}";
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"{BucketUrl}?{query}"));
            using var response = await SendAsync(request, "s3", EmptyHash, cancel);
            var root = XDocument.Parse(await response.Content.ReadAsStringAsync(cancel)).Root!;
            var ns = root.Name.Namespace;
            all.AddRange(root.Elements(ns + "Contents").Select(c => ((string)c.Element(ns + "Key")!, (long)c.Element(ns + "Size")!)));
            next = (string?)root.Element(ns + "NextContinuationToken");
        } while (next is not null);
        return all;
    }

    /// <summary>Every key may call this. The account number gives us the bucket's name, and the user's name a friend's code.</summary>
    public async Task<(string AccountId, string UserName)> WhoAmIAsync(CancellationToken cancel)
    {
        const string body = "Action=GetCallerIdentity&Version=2011-06-15";
        using var request = new HttpRequestMessage(HttpMethod.Post, TestEndpoint is null ? $"https://sts.{Region}.amazonaws.com/" : $"{TestEndpoint}/")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        using var response = await SendAsync(request, "sts", Hash(body), cancel);
        var answer = XDocument.Parse(await response.Content.ReadAsStringAsync(cancel)).Descendants().ToList();
        string Find(string name) => answer.First(e => e.Name.LocalName == name).Value;
        return (Find("Account"), Find("Arn").Split('/')[^1]); // arn:aws:iam::123456789012:user/0a
    }

    /// <summary>Makes CloudFront forget every copy it has kept, so visitors get what's in the bucket now. Takes seconds.</summary>
    public async Task ClearCacheAsync(string distributionId, CancellationToken cancel)
    {
        // "/*" counts as one path, however many files it covers. AWS wants a different reference each time.
        var body = "<InvalidationBatch xmlns=\"http://cloudfront.amazonaws.com/doc/2020-05-31/\"><Paths><Quantity>1</Quantity><Items><Path>/*</Path></Items></Paths>"
            + $"<CallerReference>babaclips-{Guid.NewGuid():N}</CallerReference></InvalidationBatch>";
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{TestEndpoint ?? "https://cloudfront.amazonaws.com"}/2020-05-31/distribution/{distributionId}/invalidation")
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        (await SendAsync(request, "cloudfront", Hash(body), cancel)).Dispose();
    }

    private string BucketUrl => TestEndpoint is null
        ? $"https://{bucket}.s3.{Region}.amazonaws.com/"
        : $"{TestEndpoint}/{bucket}/";

    // Keys are generated by us and only use characters that need no escaping.
    private Uri ObjectUri(string key) => new(BucketUrl + key);

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string service, string payloadHash, CancellationToken cancel)
    {
        Sign(request, service, payloadHash, DateTime.UtcNow);
        var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            string code = response.StatusCode.ToString(), message = $"AWS answered {(int)response.StatusCode}";
            try
            {
                var xml = XDocument.Parse(await response.Content.ReadAsStringAsync(cancel)).Descendants().ToList();
                code = xml.FirstOrDefault(e => e.Name.LocalName == "Code")?.Value ?? code;
                message = xml.FirstOrDefault(e => e.Name.LocalName == "Message")?.Value ?? message;
            }
            catch (System.Xml.XmlException) { }
            throw new AwsException(response.StatusCode, code, message);
        }
    }

    // https://docs.aws.amazon.com/IAM/latest/UserGuide/reference_sigv-create-signed-request.html
    internal void Sign(HttpRequestMessage request, string service, string payloadHash, DateTime utc)
    {
        var uri = request.RequestUri!;
        var stamp = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var scope = $"{stamp[..8]}/{Region}/{service}/aws4_request";
        var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        request.Headers.TryAddWithoutValidation("x-amz-date", stamp);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonical = string.Join('\n', request.Method.Method, uri.AbsolutePath, uri.Query.TrimStart('?'),
            $"host:{host}", $"x-amz-content-sha256:{payloadHash}", $"x-amz-date:{stamp}", "", signedHeaders, payloadHash);
        var toSign = string.Join('\n', "AWS4-HMAC-SHA256", stamp, scope, Hash(canonical));

        var key = Encoding.UTF8.GetBytes("AWS4" + secretAccessKey);
        foreach (var part in scope.Split('/'))
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(toSign)));

        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    private static readonly string EmptyHash = Hash("");
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class ProgressContent(Stream source, Action<long>? progress) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            SerializeToStreamAsync(target, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancel)
        {
            var buffer = new byte[128 * 1024];
            long sent = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancel)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                progress?.Invoke(sent += read);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = source.Length;
            return true;
        }
    }
}
