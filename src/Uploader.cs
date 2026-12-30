using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BabaClips;

/// <summary>What a finished upload looks like in uploads.json, keyed by the clip's path.</summary>
/// <param name="LacksMatch">The match wasn't found yet when the clip was shared, so its page can still get a button for it. See <see cref="MatchLinks"/>.</param>
public sealed record UploadedClip(string Url, DateTime UploadedUtc, long Bytes, bool LacksMatch = false);

/// <summary>
/// Puts a clip on the web: v/ID.mp4, t/ID.jpg, d/ID.json with its title and date, and a small page at
/// /ID. The page goes last, so a link never works before its video does. See Site.cs for the page.
/// </summary>
public sealed class Uploader(AwsAccount account, Settings settings)
{
    private readonly string domain = settings.ClipDomain;
    private readonly bool matchLinks = settings.MatchLinks;
    private readonly int limitGb = account.LimitGb(settings);
    private const long GB = 1_000_000_000;
    private const string OneDay = "public, max-age=86400"; // so a removed clip is gone everywhere within a day

    /// <param name="progress">0 to 100.</param>
    /// <param name="preparing">0 to 99, before the upload, if a copy has to be made that every browser can play.</param>
    /// <returns>The link, and a storage warning if the bucket is getting full.</returns>
    public async Task<(UploadedClip Clip, string? Warning)> UploadAsync(string path, byte[]? thumbnail, string? title,
        Action<int> progress, CancellationToken cancel, Action<int>? preparing = null)
    {
        var aws = new Aws(account.AccessKeyId, account.SecretAccessKey, account.Bucket);

        var (info, made) = (Mp4.Read(path), File.GetCreationTime(path)); // now, because the clip can move to another folder during the upload
        var findMatch = matchLinks && MatchLinks.Covers(path) ? MatchLinks.FindAsync(path) : null; // during the upload, so it takes no extra time
        var video = info is { Hevc: true } ? await Playable.MakeAsync(path, preparing ?? (_ => { }), cancel) : path;
        if (info is { Hevc: true }) thumbnail ??= await Playable.PictureAsync(path);
        await using var upload = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None,
            1 << 17, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        if (Mp4.Read(video) is { Sounds.Length: > 1 }) await Mp4Cutter.CopyWithMixAsync(video, upload, cancel);
        else
            await using (var original = File.OpenRead(video))
                await Mp4.CopyForWebAsync(original, upload, cancel);
        upload.Position = 0;

        var stored = await aws.TotalBytesAsync(account.CountedPrefix, cancel);
        if (limitGb > 0 && stored + upload.Length > limitGb * GB)
            throw new InvalidOperationException(
                $"You can share {limitGb} GB of clips and {stored / (double)GB:0.#} GB is used. Remove some links to make room"
                + (account.IsFriend ? "." : ", or raise StorageLimitGb in settings.json."));

        var id = NewId(account.FriendCode);
        var percent = -1;
        await aws.PutAsync($"v/{id}.mp4", "video/mp4", OneDay, upload, sent =>
        {
            var p = (int)(sent * 100 / Math.Max(1, upload.Length));
            if (p != percent) progress(percent = p);
        }, cancel);
        cancel = CancellationToken.None; // the rest is tiny, and stopping here would leave a video online that nothing links to

        if (thumbnail is not null)
            await aws.PutAsync($"t/{id}.jpg", "image/jpeg", OneDay, new MemoryStream(thumbnail), null, cancel);

        var game = GameName(path);
        var match = findMatch is null ? null : await findMatch;
        var page = new ClipPage(string.IsNullOrWhiteSpace(title) ? $"{game} clip" : title, game, made,
            info?.Width ?? 1920, info?.Height ?? 1080, thumbnail is not null, match);
        await Site.PutPageAsync(aws, domain, id, page, await Site.TemplateAsync(aws, cancel), cancel);

        var total = (stored + upload.Length) / (double)GB;
        var warning = limitGb > 0 && total > limitGb * 0.75
            ? $"{total:0.#} GB of your {limitGb} GB for shared clips is used" + (account.IsFriend ? "." : $", about ${total * 0.023:0.00} a month.")
            : null;
        return (new UploadedClip($"https://{domain}/{id}", DateTime.UtcNow, upload.Length, LacksMatch: findMatch is not null && match is null), warning);
    }

    /// <summary>Takes a shared clip offline. The page goes first, so the link stops working right away.</summary>
    public async Task RemoveAsync(string url, CancellationToken cancel)
    {
        var id = new Uri(url).AbsolutePath.Trim('/');
        if (id.Length != 10 || !id.All(char.IsAsciiLetterOrDigit)) throw new InvalidDataException("That link doesn't look like a BabaClips link.");
        var aws = new Aws(account.AccessKeyId, account.SecretAccessKey, account.Bucket);
        foreach (var key in new[] { id, $"v/{id}.mp4", $"t/{id}.jpg", $"d/{id}.json" })
            await aws.DeleteAsync(key, cancel);
    }

    /// <summary>Says what went wrong and what to do about it.</summary>
    public static string Explain(Exception ex) => ex switch
    {
        AwsException { Code: "NoSuchBucket" } => "The clip bucket doesn't exist yet. Deploy babaclips.yaml in CloudFormation first.",
        AwsException { Code: "InvalidClientTokenId" or "InvalidAccessKeyId" } => "That key doesn't work. It may have been deleted, so ask for a new one.",
        AwsException { Code: "AccessDenied" } => "This key isn't allowed to do that. Sharing may be paused because of costs, so ask whoever gave you the key.",
        AwsException { Code: "RequestTimeTooSkewed" } => "Your PC's clock is off. Sync it in Windows settings, then try again.",
        AwsException aws => $"{aws.Message} ({aws.Code})",
        HttpRequestException or TaskCanceledException => "Couldn't reach AWS. Check your connection and try again.",
        JsonException json => $"settings.json has a mistake on line {json.LineNumber + 1}. Fix it there, then try again.",
        _ => ex.Message,
    };

    /// <summary>10 characters without lookalikes, so links can't be guessed: about 58 bits, or 47 after a friend's code.</summary>
    internal static string NewId(string friendCode) =>
        friendCode + RandomNumberGenerator.GetString("123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz", 10 - friendCode.Length);

    /// <summary>Clips are filed by program name. Show people the name they'd recognise.</summary>
    internal static string GameName(string path)
    {
        return ProgramName(Path.GetFileName(Path.GetDirectoryName(path)) ?? "Clip");
    }

    internal static string ProgramName(string program)
    {
        var name = program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? program[..^4] : program;
        return name.ToLowerInvariant() switch
        {
            "rainbowsix" => "Rainbow Six Siege",
            "deadlock" or "project8" => "Deadlock",
            "javaw" => "Minecraft",
            var n when n.StartsWith("pathofexile") => "Path of Exile",
            _ => name,
        };
    }
}

/// <summary>Remembers which clips already have links.</summary>
public static class UploadHistory
{
    private static string FilePath => Path.Combine(Settings.DataFolder, "uploads.json");

    /// <summary>
    /// Goes by the game's folder and the file name. The list holds full paths, but a clip keeps its link
    /// when the clips folder moves.
    /// </summary>
    private static readonly IEqualityComparer<string> SameClip = EqualityComparer<string>.Create(
        (a, b) => string.Equals(GameAndName(a), GameAndName(b), StringComparison.OrdinalIgnoreCase),
        path => StringComparer.OrdinalIgnoreCase.GetHashCode(GameAndName(path)!));

    private static string? GameAndName(string? path) => path is null ? null : string.Join('/', path.Split('\\', '/')[^Math.Min(2, path.Split('\\', '/').Length)..]);

    private static string DamagedPath => Path.Combine(Settings.DataFolder, "uploads-damaged.json");

    /// <summary>For showing links. An unreadable list counts as empty.</summary>
    public static Dictionary<string, UploadedClip> Load()
    {
        try { return Locked(Read); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new(SameClip);
        }
    }

    /// <summary>For deciding what's safe to delete. Throws unless the whole list is there.</summary>
    public static Dictionary<string, UploadedClip> LoadStrict()
    {
        if (File.Exists(DamagedPath)) throw new IOException($"An earlier list was damaged. Repair or delete {DamagedPath} to continue.");
        return Locked(Read);
    }

    private static Dictionary<string, UploadedClip> Read()
    {
        var all = new Dictionary<string, UploadedClip>(SameClip);
        if (!File.Exists(FilePath)) return all;
        var saved = JsonSerializer.Deserialize<Dictionary<string, UploadedClip>>(File.ReadAllText(FilePath))
            ?? throw new JsonException("uploads.json is empty.");
        foreach (var (path, clip) in saved) all[path] = clip;
        return all;
    }

    /// <summary>Records a link, or forgets it when <paramref name="clip"/> is null.</summary>
    public static void Set(string path, UploadedClip? clip)
    {
        Locked(() => { Save(path, clip); return true; });
    }

    /// <summary>The tray and the clip window both use the file, and replacing it fails while the other is reading.</summary>
    private static T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, "BabaClips.Uploads");
        var ours = false;
        try { ours = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { ours = true; }
        try { return work(); }
        finally { if (ours) mutex.ReleaseMutex(); }
    }

    private static void Save(string path, UploadedClip? clip)
    {
        Dictionary<string, UploadedClip> all;
        try { all = Read(); }
        catch (JsonException)
        {
            // Start a new list, but keep the old one: it's the only record of what was shared.
            File.Copy(FilePath, DamagedPath, overwrite: true);
            all = new(SameClip);
        }
        if (clip is null) all.Remove(path);
        else all[path] = clip;
        Directory.CreateDirectory(Settings.DataFolder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <param name="Hevc">H.265, which not every browser plays. We record H.264, but clips from Medal can be either.</param>
/// <param name="Frame">How long one frame shows, in seconds, or null if the file doesn't say.</param>
/// <param name="Sounds">What the recorder called each sound track, such as "Game". Empty for a track without a name.</param>
public sealed record Mp4Info(double Seconds, int Width, int Height, bool Hevc, double? Frame, string[] Sounds);

/// <summary>The little MP4 handling we need, without a media library.</summary>
internal static class Mp4
{
    /// <summary>Length and picture size, or null for a file that's damaged or still being written.</summary>
    public static Mp4Info? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var boxes = TopLevel(file);
            var moov = boxes.Find(b => b.Type == "moov");
            if (moov.Type is null || boxes.Exists(b => b.Type == "moof")) return null;

            double seconds = 0;
            double? frame = null;
            uint ticks = 0; // per second, in the track being read
            var (hevc, video, sound) = (false, false, false); // the last two are about the track being read
            var sounds = new List<string>();
            (int Width, int Height) size = default;
            void Walk(long pos, long end)
            {
                Span<byte> head = stackalloc byte[8], body = stackalloc byte[32];
                while (pos + 8 <= end)
                {
                    file.Position = pos;
                    file.ReadExactly(head);
                    long length = BinaryPrimitives.ReadUInt32BigEndian(head);
                    if (length < 8) return;
                    switch (Encoding.ASCII.GetString(head[4..]))
                    {
                        case "trak":
                            Walk(pos + 8, pos + length);
                            sound = false;
                            break;
                        case "mdia" or "minf" or "stbl":
                        case "udta" when sound:
                            Walk(pos + 8, pos + length);
                            break;
                        case "mvhd":
                            file.ReadExactly(body);
                            var wide = body[0] == 1;
                            var scale = BinaryPrimitives.ReadUInt32BigEndian(body[(wide ? 20 : 12)..]);
                            var duration = wide ? BinaryPrimitives.ReadInt64BigEndian(body[24..]) : BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
                            if (scale > 0) seconds = (double)duration / scale;
                            break;
                        case "mdhd":
                            file.ReadExactly(body);
                            ticks = BinaryPrimitives.ReadUInt32BigEndian(body[(body[0] == 1 ? 20 : 12)..]);
                            break;
                        case "hdlr":
                            file.ReadExactly(body[..12]);
                            var kind = Encoding.ASCII.GetString(body[8..12]);
                            video = kind == "vide";
                            if (kind == "soun") { sound = true; sounds.Add(""); }
                            break;
                        case "stts" when video && frame is null && ticks > 0 && length is >= 16 and < 16 << 20:
                            var times = new byte[length - 8];
                            file.ReadExactly(times);
                            frame = UsualFrame(times) / ticks;
                            break;
                        case "stsd" when length >= 40:
                            file.ReadExactly(body);
                            hevc |= Encoding.ASCII.GetString(body[12..16]) is "hvc1" or "hev1";
                            break;
                        case "name" when sound && length is > 8 and < 256:
                            var name = new byte[length - 8];
                            file.ReadExactly(name);
                            sounds[^1] = Encoding.UTF8.GetString(name).Trim('\0');
                            break;
                        case "tkhd" when size.Width == 0: // audio tracks have no size
                            file.Position = pos + length - 8;
                            file.ReadExactly(head);
                            size = ((int)(BinaryPrimitives.ReadUInt32BigEndian(head) >> 16), (int)(BinaryPrimitives.ReadUInt32BigEndian(head[4..]) >> 16));
                            break;
                    }
                    pos += length;
                }
            }
            Walk(moov.Start + 8, moov.Start + moov.Size);
            return seconds > 0 && size.Width > 0 ? new Mp4Info(seconds, size.Width, size.Height, hevc, frame, [.. sounds]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// How long a frame usually shows, from the table of frame times (stts). It's the average of the frames close to the
    /// most common length: 60 fps can be stored as 16, 17, 17 ms, and a dropped frame shouldn't count.
    /// </summary>
    private static double? UsualFrame(ReadOnlySpan<byte> stts)
    {
        var counts = new Dictionary<uint, long>();
        for (var at = 8; at + 8 <= stts.Length; at += 8)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(stts[(at + 4)..]);
            if (length > 0) counts[length] = counts.GetValueOrDefault(length) + BinaryPrimitives.ReadUInt32BigEndian(stts[at..]);
        }
        if (counts.Count == 0) return null;
        var usual = counts.MaxBy(c => c.Value).Key;
        var near = counts.Where(c => Math.Abs((double)c.Key - usual) <= Math.Max(1, usual * .1)).ToList();
        return near.Sum(c => (double)c.Key * c.Value) / near.Sum(c => c.Value);
    }

    /// <summary>
    /// Copies a clip with its index (moov) moved from the end to the front, so browsers can start
    /// playing before the whole file arrives. OBS's own faststart option corrupts replay clips.
    /// Files that don't need it, or that look unusual, are copied unchanged.
    /// </summary>
    public static async Task CopyForWebAsync(Stream source, Stream target, CancellationToken cancel)
    {
        var boxes = TopLevel(source);
        var index = boxes.FindIndex(b => b.Type == "moov");
        // Only the layout OBS writes: ftyp first, moov last.
        if (index > 0 && index == boxes.Count - 1 && boxes[0].Type == "ftyp" && boxes[index].Size < 64 << 20)
        {
            var moov = new byte[boxes[index].Size];
            source.Position = boxes[index].Start;
            await source.ReadExactlyAsync(moov, cancel);
            if (ShiftChunkOffsets(moov, 8, moov.Length, moov.Length))
            {
                source.Position = 0;
                await CopyBytes(source, target, boxes[0].Size, cancel);
                await target.WriteAsync(moov, cancel);
                await CopyBytes(source, target, boxes[index].Start - boxes[0].Size, cancel);
                return;
            }
        }
        source.Position = 0;
        await source.CopyToAsync(target, cancel);
    }

    internal static List<(string Type, long Start, long Size)> TopLevel(Stream s)
    {
        var boxes = new List<(string, long, long)>();
        var head = new byte[16];
        for (long pos = 0; pos + 8 <= s.Length;)
        {
            s.Position = pos;
            var got = s.ReadAtLeast(head, 8, throwOnEndOfStream: false);
            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (size == 1 && got == 16) size = BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(8));
            if (size == 0) size = s.Length - pos;
            if (size < 8 || pos + size > s.Length) return []; // damaged: leave it alone
            boxes.Add((Encoding.ASCII.GetString(head, 4, 4), pos, size));
            pos += size;
        }
        return boxes;
    }

    /// <summary>The index holds absolute file positions, which all move back by the size of the index.</summary>
    private static bool ShiftChunkOffsets(byte[] data, int pos, int end, int shift)
    {
        while (pos + 8 <= end)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            if (size < 8 || size > end - pos) return false;
            var next = pos + (int)size;
            switch (Encoding.ASCII.GetString(data, pos + 4, 4))
            {
                case "trak" or "mdia" or "minf" or "stbl":
                    if (!ShiftChunkOffsets(data, pos + 8, next, shift)) return false;
                    break;

                case "stco":
                    for (var p = pos + 16; p + 4 <= next; p += 4)
                    {
                        var moved = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p)) + (long)shift;
                        if (moved > uint.MaxValue) return false;
                        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(p), (uint)moved);
                    }
                    break;

                case "co64":
                    for (var p = pos + 16; p + 8 <= next; p += 8)
                        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(p), BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(p)) + shift);
                    break;
            }
            pos = next;
        }
        return true;
    }

    internal static async Task CopyBytes(Stream from, Stream to, long count, CancellationToken cancel)
    {
        var buffer = new byte[1 << 17];
        while (count > 0)
        {
            var read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancel);
            if (read == 0) throw new EndOfStreamException("The clip ended early.");
            await to.WriteAsync(buffer.AsMemory(0, read), cancel);
            count -= read;
        }
    }
}
