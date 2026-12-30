using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>What a clip's page needs to know. Kept in the bucket as d/ID.json so pages can be redrawn later.</summary>
public sealed record ClipPage(string Title, string Game, DateTime Date, int Width, int Height, bool HasImage, ClipMatch? Match = null);

/// <summary>
/// The website: the files in cloud/site, plus one page per clip made from cloud/site/clip.html.
///
/// Publishing puts the files in the bucket and redraws every clip page with the new template. The
/// template goes along as _clip.html, and sharing a clip uses that copy, so the app never needs a
/// rebuild for a website change.
/// </summary>
internal static partial class Site
{
    private const string Template = "clip.html", PublishedTemplate = "_clip.html";
    private const string FiveMinutes = "public, max-age=300"; // how long a change takes to reach everyone

    // ---- pages -----------------------------------------------------------

    public static string Render(string template, string domain, string id, ClipPage page, string origin)
    {
        var values = new Dictionary<string, string>
        {
            ["title"] = page.Title,
            ["game"] = page.Game,
            ["date"] = page.Date.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture),
            ["id"] = id,
            ["domain"] = domain,
            ["width"] = page.Width.ToString(CultureInfo.InvariantCulture),
            ["height"] = page.Height.ToString(CultureInfo.InvariantCulture),
            ["video"] = $"{origin}/v/{id}.mp4",
            ["image"] = $"{origin}/t/{id}.jpg",
        };
        if (page.Match?.Link is { } match) (values["match"], values["match_site"], values["match_icon"]) = (match.Page, match.Site, match.Icon);
        var lines = Comment().Replace(template, "").Split('\n')
            .Where(line => page.HasImage || !line.Contains("{{image}}"))
            .Where(line => values.ContainsKey("match") || !line.Contains("{{match}}"));
        return Placeholder().Replace(string.Join('\n', lines),
            m => values.TryGetValue(m.Groups[1].Value, out var value) ? WebUtility.HtmlEncode(value) : m.Value);
    }

    [GeneratedRegex(@"\{\{(\w+)\}\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"<!--.*?-->\r?\n?", RegexOptions.Singleline)] private static partial Regex Comment();

    public static async Task PutPageAsync(Aws aws, string domain, string id, ClipPage page, string template, CancellationToken cancel)
    {
        await aws.PutAsync($"d/{id}.json", "application/json", FiveMinutes, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(page)), null, cancel);
        var html = Render(template, domain, id, page, $"https://{domain}");
        await aws.PutAsync(id, "text/html; charset=utf-8", FiveMinutes, new MemoryStream(Encoding.UTF8.GetBytes(html)), null, cancel);
    }

    /// <summary>The published template. The first time ever, publishes the site as it was built into the app.</summary>
    public static async Task<string> TemplateAsync(Aws aws, CancellationToken cancel)
    {
        if (await aws.GetAsync(PublishedTemplate, cancel) is { } published) return Encoding.UTF8.GetString(published);

        var files = new Dictionary<string, byte[]>();
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("site.")))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            files[name["site.".Length..]] = data;
        }
        await PutFilesAsync(aws, files, cancel);
        return Encoding.UTF8.GetString(files[Template]);
    }

    // The template goes last: once it's there, everything it refers to is too.
    private static async Task PutFilesAsync(Aws aws, Dictionary<string, byte[]> files, CancellationToken cancel, Action<string>? done = null)
    {
        foreach (var (name, data) in files.OrderBy(f => f.Key == Template))
        {
            await aws.PutAsync(name == Template ? PublishedTemplate : name, ContentType(name), FiveMinutes, new MemoryStream(data), null, cancel);
            done?.Invoke(name);
        }
    }

    private static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        ".txt" => "text/plain; charset=utf-8",
        var other => throw new InvalidDataException($"BabaClips doesn't know how to serve {other} files ({name})."),
    };

    // ---- command line ----------------------------------------------------

    public static async Task<int> RunAsync(string action, string folder)
    {
        try
        {
            if (!File.Exists(Path.Combine(folder, Template))) throw new FileNotFoundException($"There's no {Template} in {folder}.");
            switch (action)
            {
                case "preview": await new Preview(folder).RunAsync(); return 0;
                case "publish": return await PublishAsync(folder) ? 0 : 1;
                default: Console.WriteLine("Use  .\\site  to preview the website, or  .\\site publish  to put it online."); return 1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(Uploader.Explain(ex));
            return 1;
        }
    }

    /// <returns>False if anything didn't get online. It has said what by then.</returns>
    private static async Task<bool> PublishAsync(string folder)
    {
        var cancel = CancellationToken.None;
        var online = new Dictionary<string, byte[]>(); // what each address should show now
        var files = new Dictionary<string, byte[]>();
        Aws aws;
        string domain, distribution;
        try
        {
            if (!AwsAccount.Exists) throw new InvalidOperationException("Connect first: open BabaClips, then Settings, and choose your key file under Sharing.");
            var account = AwsAccount.Load();
            if (account.IsFriend) throw new InvalidOperationException("This PC has a friend's key, which can share clips but not change the website.");
            aws = new Aws(account.AccessKeyId, account.SecretAccessKey, account.Bucket);
            var settings = Settings.Load();
            (domain, distribution) = (settings.ClipDomain, settings.DistributionId.Trim());

            files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => !Path.GetFileName(f).StartsWith('.'))
                .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllBytes);
            foreach (var name in files.Keys)
            {
                if (!SafeName().IsMatch(name)) throw new InvalidDataException($"Rename \"{name}\": use only letters, numbers, dots, dashes and underscores.");
                if (name.Split('/')[0] is "v" or "t" or "d" && name.Contains('/')) throw new InvalidDataException($"The folders v, t and d hold clips. Move \"{name}\" to another one.");
                _ = ContentType(name); // complain before anything is uploaded
            }

            await PutFilesAsync(aws, files, cancel, name =>
            {
                online[name switch { Template => PublishedTemplate, "index.html" => "", _ => name }] = files[name];
                Console.WriteLine($"  {name}");
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine(online.Count == 0
                ? "NOT PUBLISHED. Nothing on the website has changed."
                : $"NOT FINISHED. Only the {online.Count} of {files.Count} files listed above are online, and no clip pages were redrawn.");
            Console.WriteLine(Uploader.Explain(ex));
            return false;
        }

        var template = Encoding.UTF8.GetString(files[Template]);
        var skipped = new List<string>();
        int redrawn = 0, clips = 0;
        try
        {
            var keys = (await aws.ListAsync("", cancel)).Select(o => o.Key).ToHashSet();
            var ids = keys.Where(k => k.Length == 10 && k.All(char.IsAsciiLetterOrDigit)).ToList();
            clips = ids.Count;
            foreach (var id in ids)
            {
                if (await SavedPageAsync(aws, id, keys.Contains($"d/{id}.json"), cancel) is not { } page) { skipped.Add(id); continue; }
                await PutPageAsync(aws, domain, id, page, template, cancel);
                redrawn++;
                if (redrawn <= MostPagesChecked) online[id] = Encoding.UTF8.GetBytes(Render(template, domain, id, page, $"https://{domain}"));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"NOT FINISHED. The website's own files are online, but only {redrawn} of {(clips == 0 ? "your" : clips)} clip pages were redrawn. The others still work, with the old look.");
            Console.WriteLine(Uploader.Explain(ex));
            Console.WriteLine("Run it again to do the rest.");
            return false;
        }

        Console.WriteLine($"Uploaded {files.Count} files and redrew {redrawn} clip page{(redrawn == 1 ? "" : "s")}.");
        if (skipped.Count > 0)
        {
            Console.WriteLine($"SKIPPED {skipped.Count} clip page{(skipped.Count == 1 ? "" : "s")}, because the title and date couldn't be read. They keep the old look:");
            foreach (var id in skipped) Console.WriteLine($"  https://{domain}/{id}");
        }
        await ClearCacheAsync(aws, distribution, cancel);
        return await SeeItOnlineAsync(domain, online) && skipped.Count == 0;
    }

    /// <summary>Without this the site still updates, only later. So a problem is worth saying, but not worth stopping for.</summary>
    private static async Task ClearCacheAsync(Aws aws, string distribution, CancellationToken cancel)
    {
        if (!DistributionId().IsMatch(distribution))
        {
            Console.WriteLine($"Old copies at CloudFront weren't cleared, because DistributionId in {Settings.FilePath} is {(distribution == "" ? "empty" : "not a distribution's ID")}. It's under Outputs of the stack in CloudFormation. They go away by themselves, usually in 5 minutes.");
            return;
        }
        try
        {
            await aws.ClearCacheAsync(distribution, cancel);
            Console.WriteLine("Told CloudFront to clear its old copies.");
        }
        catch (Exception ex) when (ex is AwsException or HttpRequestException or TaskCanceledException)
        {
            var reason = ex is AwsException { Code: "AccessDenied" or "NoSuchDistribution" }
                ? "AWS refused. Check DistributionId in settings.json against the stack's outputs in CloudFormation."
                : Uploader.Explain(ex);
            Console.WriteLine($"Old copies at CloudFront weren't cleared. {reason} They go away by themselves, usually in 5 minutes.");
        }
    }

    /// <summary>What a shared clip's page says, or null if that can't be read.</summary>
    private static async Task<ClipPage?> SavedPageAsync(Aws aws, string id, bool hasDetails, CancellationToken cancel)
    {
        if (!hasDetails) return ReadOldPage(await aws.GetAsync(id, cancel));
        try { return await aws.GetAsync($"d/{id}.json", cancel) is { } saved ? JsonSerializer.Deserialize<ClipPage>(saved) : null; }
        catch (JsonException) { return null; }
    }

    private const int MostPagesChecked = 20; // the firewall in babaclips.yaml stops an address that asks too much
    private static readonly string? TestSite = Environment.GetEnvironmentVariable("BABACLIPS_TEST_SITE"); // stands in for https://babaclips.com

    // CloudFront keeps a separate copy for each of these, and one can be old while another is new. Browsers send the first.
    private static readonly string[] Encodings = ["gzip, br", "gzip", "br", "identity"];

    /// <summary>
    /// Opens the website like a visitor would, until everything is the new version. CloudFront may keep the
    /// old one for five minutes, so it waits a little longer than that. It only sees the copies at the
    /// CloudFront location nearest to this PC.
    /// </summary>
    private static async Task<bool> SeeItOnlineAsync(string domain, Dictionary<string, byte[]> online)
    {
        var site = TestSite ?? $"https://{domain}";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var left = online.Keys.ToDictionary(path => path, _ => new Queue<string>(Encodings));
        var problem = "";
        Console.WriteLine($"Checking {site}. This can take 5 minutes. You can close the window, because the upload is done.");
        for (var until = Environment.TickCount64 + 330_000; ; await Task.Delay(TimeSpan.FromSeconds(15)))
        {
            try
            {
                foreach (var (path, encodings) in left.ToList())
                {
                    while (encodings.TryPeek(out var encoding))
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, $"{site}/{path}");
                        request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
                        using var response = await http.SendAsync(request);
                        if (!response.IsSuccessStatusCode) problem = $"{path} answers with error {(int)response.StatusCode}";
                        else if (!(await UnpackAsync(response.Content)).AsSpan().SequenceEqual(online[path])) problem = $"{path} is still the old version";
                        else { encodings.Dequeue(); continue; }
                        break; // the other copies can wait for the next round, which keeps the number of requests down
                    }
                    if (encodings.Count == 0) left.Remove(path);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { problem = " couldn't be reached from this PC"; }
            if (left.Count == 0)
            {
                Console.WriteLine("PUBLISHED. The new version is online. If your browser still shows the old one, press Ctrl+F5.");
                return true;
            }
            if (Environment.TickCount64 > until) break;
        }
        Console.WriteLine($"UPLOADED, BUT NOT SEEN ONLINE YET. {site}/{problem}{(left.Count == 1 ? "" : $". In all, {left.Count} of {online.Count} are missing")}. Look again in a few minutes.");
        return false;
    }

    private static async Task<byte[]> UnpackAsync(HttpContent content)
    {
        await using var packed = await content.ReadAsStreamAsync();
        await using Stream plain = content.Headers.ContentEncoding.LastOrDefault() switch
        {
            "gzip" => new GZipStream(packed, CompressionMode.Decompress),
            "br" => new BrotliStream(packed, CompressionMode.Decompress),
            _ => packed,
        };
        using var all = new MemoryStream();
        try { await plain.CopyToAsync(all); }
        catch (InvalidDataException) { return []; } // damaged, so it isn't the new version either
        catch (IOException ex) { throw new HttpRequestException(ex.Message, ex); }
        return all.ToArray();
    }

    [GeneratedRegex(@"^[A-Za-z0-9._/-]+$")] private static partial Regex SafeName();
    [GeneratedRegex(@"^[A-Z0-9]+$")] private static partial Regex DistributionId();

    /// <summary>Pages shared before d/ID.json existed. Their HTML was always the same, so read it from there.</summary>
    internal static ClipPage? ReadOldPage(byte[]? data)
    {
        if (data is null) return null;
        var html = Encoding.UTF8.GetString(data);
        string? Find(string pattern) => Regex.Match(html, pattern) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
        if (Find("<title>(.*?)</title>") is not { } title) return null;
        var date = DateTime.TryParseExact(Find("<p>(.*?)</p>"), "MMMM d, yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : DateTime.Today;
        int Number(string name, int fallback) => int.TryParse(Find($"og:video:{name}\" content=\"(\\d+)\""), out var n) ? n : fallback;
        return new ClipPage(title, title.EndsWith(" clip") ? title[..^5] : "", date, Number("width", 1920), Number("height", 1080), html.Contains("og:image"));
    }

    // ---- preview ---------------------------------------------------------

    /// <summary>
    /// Shows the site straight from cloud/site with your newest clip, and refreshes the browser every
    /// time you save a file. Stops by itself when the last preview tab closes.
    /// </summary>
    private sealed class Preview(string folder)
    {
        private const string Id = "PreviewYou";
        private readonly ConcurrentDictionary<Guid, BlockingCollection<string>> _tabs = new();
        private readonly HttpListener _http = new();
        private int _port = 47812;
        private string? _clip;

        public async Task RunAsync()
        {
            for (; ; _port++)
                try { _http.Prefixes.Clear(); _http.Prefixes.Add($"http://localhost:{_port}/"); _http.Start(); break; }
                catch (HttpListenerException) when (_port < 47822) { }

            var clips = new DirectoryInfo(Settings.Load().ResolveOutputFolder());
            _clip = !clips.Exists ? null : clips.EnumerateFiles("Clip *.mp4", SearchOption.AllDirectories).MaxBy(f => f.LastWriteTimeUtc)?.FullName;

            using var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            var settle = new Timer(_ => { foreach (var tab in _tabs.Values) tab.Add("reload"); });
            FileSystemEventHandler changed = (_, _) => settle.Change(150, Timeout.Infinite);
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Renamed += (_, _) => settle.Change(150, Timeout.Infinite);

            var address = $"http://localhost:{_port}/{Id}";
            Console.WriteLine($"Showing the website at {address}");
            Console.WriteLine($"Edit the files in {folder} and save. The page refreshes by itself.");
            Console.WriteLine("Close the browser tab when you're done.");
            if (Environment.GetEnvironmentVariable("BABACLIPS_NO_WINDOW") is null)
                Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose();

            _ = Task.Run(async () =>
            {
                while (_http.IsListening)
                {
                    var context = await _http.GetContextAsync();
                    _ = Task.Run(() => AnswerAsync(context));
                }
            });

            var lastSeen = Environment.TickCount64 + 50_000; // time for the browser to start
            while (Environment.TickCount64 - lastSeen < 8_000)
            {
                await Task.Delay(1000);
                if (!_tabs.IsEmpty) lastSeen = Math.Max(lastSeen - 60_000, Environment.TickCount64);
            }
        }

        private async Task AnswerAsync(HttpListenerContext c)
        {
            try
            {
                c.Response.Headers["Cache-Control"] = "no-store";
                if (c.Request.UserHostName != $"localhost:{_port}") { await Send(c, 403, "text/plain", "Forbidden"u8.ToArray()); return; }

                var path = Uri.UnescapeDataString(c.Request.Url!.AbsolutePath).TrimStart('/');
                if (path == "") path = "index.html";
                if (path == "preview-events") { await EventsAsync(c); return; }
                if (path == $"v/{Id}.mp4" && _clip is not null) { await Library.VideoAsync(c, _clip); return; }

                if (path == Id)
                {
                    var info = _clip is null ? null : Mp4.Read(_clip);
                    var game = _clip is null ? "Your game" : Uploader.GameName(_clip);
                    var page = new ClipPage($"{game} clip", game, DateTime.Now, info?.Width ?? 1920, info?.Height ?? 1080, HasImage: false, _clip is null ? null : MatchLinks.Known(_clip));
                    var html = Render(await File.ReadAllTextAsync(Path.Combine(folder, Template)), Settings.Load().ClipDomain, Id, page, origin: "");
                    await Send(c, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html + Tools));
                    return;
                }

                var file = Path.GetFullPath(Path.Combine(folder, path));
                var inside = file.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                var found = inside && File.Exists(file);
                if (!found) file = Path.Combine(folder, "404.html");
                var data = await File.ReadAllBytesAsync(file);
                if (file.EndsWith(".html")) data = [.. data, .. Encoding.UTF8.GetBytes(Tools)];
                await Send(c, found ? 200 : 404, ContentType(file), data);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { } // the tab closed, or an editor is mid-save
        }

        // Added to every page in the preview only.
        private const string Tools = $$"""

            <nav style="position:fixed;right:12px;bottom:12px;display:flex;gap:12px;padding:6px 12px;border-radius:6px;background:#000c;font:13px system-ui;z-index:9999">
              <span style="color:#aaa">Preview</span><a style="color:#fff" href="/{{Id}}">Clip</a><a style="color:#fff" href="/">Home</a><a style="color:#fff" href="/missing">Not found</a>
            </nav>
            <script>new EventSource('/preview-events').onmessage = () => location.reload();</script>
            """;

        private async Task EventsAsync(HttpListenerContext c)
        {
            var id = Guid.NewGuid();
            using var queue = new BlockingCollection<string>();
            c.Response.ContentType = "text/event-stream";
            c.Response.SendChunked = true;
            _tabs[id] = queue;
            try
            {
                while (true)
                {
                    var message = queue.TryTake(out var m, 1000) ? $"data: {m}\n\n" : ": still here\n\n";
                    await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(message));
                    await c.Response.OutputStream.FlushAsync();
                }
            }
            finally { _tabs.TryRemove(id, out _); }
        }

        private static async Task Send(HttpListenerContext c, int status, string type, byte[] data)
        {
            c.Response.StatusCode = status;
            c.Response.ContentType = type;
            c.Response.ContentLength64 = data.Length;
            await c.Response.OutputStream.WriteAsync(data);
            c.Response.Close();
        }
    }
}
