using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <param name="State">"importing", "downloading" posts from Medal's site, or "waiting" for a game to end.</param>
/// <param name="Before">Clips of the same choice that came over in earlier imports. Not in Done or Total, which are about this one.</param>
/// <param name="Failed">Clips passed over this time, because they couldn't be read or downloaded.</param>
internal sealed record ImportProgress(string State, int Done, int Total, long Bytes, long TotalBytes, bool Copies, int Before = 0, int Failed = 0);

/// <summary>Which clips to bring in.</summary>
/// <param name="Longest">In seconds. Null means any length.</param>
/// <param name="TakeOut">Also remove clips that were imported before and don't fit this choice.</param>
internal sealed record ImportChoice(double? Longest, MedalKind[] Kinds, bool TakeOut = false)
{
    public bool Fits(double seconds, MedalKind kind) => Kinds.Contains(kind) && (Longest is null || seconds <= Longest);
}

/// <summary>What can be imported.</summary>
/// <param name="Count">How many weren't imported before.</param>
/// <param name="Clips">The length in seconds, the size in bytes, the <see cref="MedalKind"/> and whether it was imported before (1) of each, so the page can add them up while you choose.</param>
/// <param name="KnowsPosts">Medal's list could be read, so the kinds mean something.</param>
/// <param name="PostsElsewhere">Clips you posted that aren't in this folder and don't have a public page either.</param>
/// <param name="Links">Clips on this PC need no extra space, because both folders are on one drive.</param>
/// <param name="Room">How many bytes can be copied or downloaded. Null if it isn't known.</param>
internal sealed record ImportPreview(string Folder, int Count, double[][] Clips, int Already, int Mkv, int Unreadable, bool Links, long? Room, bool KnowsPosts, int PostsElsewhere);

/// <summary>
/// Brings clips made with Medal into the clips folder. Medal's own files are only read.
///
/// On one drive each clip becomes a second name for the same file (a hard link), so hundreds of
/// gigabytes take no extra space, and deleting it in one app leaves it in the other. Between drives
/// it's a checked copy.
///
/// The new names start like our own, so the list, characters and trimming treat them like any clip. The
/// "(Medal)" after the time is how <see cref="Storage"/> knows to leave them out of the size limit.
/// </summary>
internal sealed partial class Medal(Func<string> state, Action<ImportProgress?> report)
{
    private const double Long = 600; // seconds. Longer ones are called full recordings, like our own recordings.

    private sealed record Clip(FileInfo File, string Game, DateTime Time, double Seconds, bool Edited, MedalKind Kind, string? Post)
    {
        public string Key => $"{Game}/{File.Name}";
        /// <summary>A post is remembered by its id too, so it isn't downloaded once its file is gone from this PC.</summary>
        public string[] Keys => Post is null ? [Key] : [Key, MedalPost.KeyOf(Post)];
        public bool IsLong => Seconds > Long;
    }
    /// <param name="Here">Imported before and still in our clips folder, with the file it became.</param>
    /// <param name="Downloaded">Posts that were downloaded before, with the file each one is in.</param>
    /// <param name="Already">How many were imported before, also if you deleted them here since.</param>
    private sealed record Found(List<Clip> New, List<(Clip Clip, string Copy)> Here, int Already, int Mkv, int Unreadable, List<MedalPost> Online, List<(MedalPost Post, string Copy)> Downloaded, int PostsElsewhere);

    private volatile TaskCompletionSource _news = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ImportProgress _now = new("importing", 0, 0, 0, 0, false);

    /// <summary>Something changed that a waiting import may have been waiting for.</summary>
    public void Wake() => Interlocked.Exchange(ref _news, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    // ---- finding Medal -----------------------------------------------------

    /// <summary>Medal's settings and its list of clips. It also has a sign-in folder, which we never open.</summary>
    private static string OwnFolder => Environment.GetEnvironmentVariable("BABACLIPS_TEST_MEDAL")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Medal");

    /// <summary>Medal's clips folder: the one in its settings, or else where it usually is. Null if there are no videos there.</summary>
    public static string? Locate()
    {
        var places = new List<string?> { FolderInSettings(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Medal") };
        if (OperatingSystem.IsWindows()) places.Add(@"C:\Medal");
        return places.FirstOrDefault(p => p is not null && Path.IsPathFullyQualified(p) && HasVideos(p));
    }

    private static string? FolderInSettings()
    {
        try
        {
            using var settings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(OwnFolder, "store", "settings.json")));
            return Text(settings.RootElement, "recorder", "clipFolder");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static bool HasVideos(string folder) => Videos(folder).Any(f => f.Length > 0);

    /// <summary>Medal's folder also has drafts and leftovers, so there it's only finished clips. Any other folder counts by Medal's file names.</summary>
    private static IEnumerable<FileInfo> Videos(string folder)
    {
        var everywhere = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        IEnumerable<FileInfo> In(string path) => Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", everywhere) : [];
        var clips = Path.Combine(folder, "Clips");
        var all = Directory.Exists(clips) ? In(clips).Concat(In(Path.Combine(folder, "Edits")))
            : In(folder).Where(f => f.Name.StartsWith("MedalTV", StringComparison.OrdinalIgnoreCase));
        return all.Where(f => f.Extension.ToLowerInvariant() is ".mp4" or ".mkv");
    }

    // ---- reading its clips -------------------------------------------------

    // MedalTVPathofExile220261222143316990.mp4 is Path of Exile 2 on December 22, 2026 at 14:33:16.990.
    [GeneratedRegex(@"^MedalTV(?<game>.*?)(?<time>20\d{12})(\d{3})?(?=\D|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MedalName();

    private static Found Find(string folder, string to, MedalList list)
    {
        var known = Imported();
        var games = Directory.Exists(Path.Combine(folder, "Clips"))
            ? new DirectoryInfo(Path.Combine(folder, "Clips")).EnumerateDirectories().Select(d => d.Name).ToList() : [];
        var clips = new List<Clip>();
        var here = new List<(Clip, string)>();
        var posts = new HashSet<string>(); // the ones whose file is here
        int already = 0, mkv = 0, unreadable = 0;
        foreach (var file in Videos(folder).Where(f => f.Length > 0 && !SafeCopy.IsInside(f.FullName, to)))
        {
            var name = MedalName().Match(file.Name);
            var edited = file.Directory!.Name.Equals("Edits", StringComparison.OrdinalIgnoreCase) || file.Name.Contains("-trim-", StringComparison.OrdinalIgnoreCase);
            var game = file.Directory.Name;
            if (game.Equals("Edits", StringComparison.OrdinalIgnoreCase)) // no folder per game there, but the name has it without spaces
                game = games.Find(g => Squeeze(g).Equals(Squeeze(name.Groups["game"].Value), StringComparison.OrdinalIgnoreCase)) ?? (name.Success ? name.Groups["game"].Value : "Medal");
            game = GameFolder(game);

            var isMkv = file.Extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase);
            var info = isMkv ? null : Mp4.Read(file.FullName);
            var post = list.PostOf(file.Name, info?.Seconds);
            if (post is not null) posts.Add(post);
            if (isMkv) { mkv++; continue; }
            if (info is null) { unreadable++; continue; } // damaged, or still being recorded
            if (!DateTime.TryParseExact(name.Groups["time"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) time = file.LastWriteTime;
            // A long recording is named after its start and a clip after the moment it was saved, like ours. Some clips have their start instead.
            else if (info.Seconds <= Long && Math.Abs((file.LastWriteTime - time).TotalSeconds - info.Seconds) < 5) time = file.LastWriteTime;
            var clip = new Clip(file, game, time, info.Seconds, edited, post is not null ? MedalKind.Posted : list.Of(file.Name)?.Kind ?? MedalKind.Unknown, post);
            if (!clip.Keys.Any(known.Contains)) { clips.Add(clip); continue; }
            already++;
            if (CopyOf(clip, to) is { } copy) here.Add((clip, copy));
        }
        var missing = list.Posts.Where(p => !posts.Contains(p.Id)).OrderByDescending(p => p.Time)
            .Select(p => p with { Game = GameFolder(games.Find(g => Squeeze(g).Equals(Squeeze(p.Game ?? ""), StringComparison.OrdinalIgnoreCase)) ?? p.Game ?? "") }).ToList();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var downloaded = new List<(MedalPost, string)>();
        foreach (var post in missing.Where(p => known.Contains(p.Key)))
            if (CopyOf(post, to, taken) is { } copy)
            {
                taken.Add(copy);
                downloaded.Add((post, copy));
            }
        already += missing.RemoveAll(p => known.Contains(p.Key));
        var online = missing.Where(p => MedalSite.IsPage(p.Page)).ToList();
        return new(clips.OrderByDescending(c => c.Time).ToList(), here, already, mkv, unreadable, online, downloaded, missing.Count - online.Count);
    }

    private static string Squeeze(string name) => string.Concat(name.Where(char.IsLetterOrDigit));

    /// <summary>The names BabaClips shows, so both kinds of clips are under one game.</summary>
    private static string GameFolder(string name) => Squeeze(name).ToLowerInvariant() switch
    {
        "tomclancysrainbowsixsiege" => SiegeReplays.Game,
        "" => "Medal",
        _ => string.Join(' ', string.Concat(name.Where(c => !char.IsControl(c) && !"<>:\"/\\|?*".Contains(c))).Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.'),
    };

    public static ImportPreview Preview(string folder, string to)
    {
        var list = MedalList.Read(folder, OwnFolder);
        var found = Find(folder, to, list);
        var links = CanLink(folder, to);
        double[] Row(Clip c, int before) => [Rounded(c), c.File.Length, (int)c.Kind, before];
        return new(folder, found.New.Count + found.Online.Count, [.. found.New.Select(c => Row(c, 0)), .. found.Here.Select(h => Row(h.Clip, 1)),
            .. found.Online.Select(p => new[] { Rounded(p), p.GuessedBytes, (int)MedalKind.OnlyOnline, 0 })], found.Already, found.Mkv, found.Unreadable,
            links, SafeCopy.Free(to) - SafeCopy.KeepFree, list.Known, found.PostsElsewhere);
    }

    private static double Rounded(Clip clip) => Math.Round(clip.Seconds, 1); // the page chooses by the same number
    private static double Rounded(MedalPost post) => Math.Round(post.Seconds ?? 0, 1);

    // ---- the import --------------------------------------------------------

    /// <param name="inUse">Files being uploaded right now, which can't be taken out.</param>
    /// <param name="tookOut">Told how many clips were taken out, before the import starts.</param>
    /// <param name="missed">Told about each post that couldn't be downloaded.</param>
    /// <returns>How many came over, and why it stopped if it did. Importing again picks up the rest.</returns>
    public async Task<(int Count, string? Problem)> RunAsync(string folder, ImportChoice choice, IReadOnlySet<string> inUse, Action<int> tookOut, Action<MedalPost> missed, CancellationToken cancel)
    {
        var to = Path.GetFullPath(Settings.Load().ResolveOutputFolder());
        var list = MedalList.Read(folder, OwnFolder);
        var found = Find(folder, to, list);
        FillTitles(found, list);
        if (choice.TakeOut) tookOut(TakeOut(found.Here.Where(h => !choice.Fits(Rounded(h.Clip), h.Clip.Kind)), inUse));
        var clips = found.New.Where(c => choice.Fits(Rounded(c), c.Kind)).ToList();
        var posts = found.Online.Where(p => choice.Fits(Rounded(p), MedalKind.OnlyOnline)).ToList();
        var link = CanLink(folder, to);
        var characters = new Dictionary<string, Played[]>();
        // Files of clips we have already, so another one from the same second isn't taken for one of them.
        var made = found.Here.Select(h => h.Copy).Concat(found.Downloaded.Select(d => d.Copy)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copy = new SafeCopy(GameOverAsync);
        var before = found.Here.Count(h => choice.Fits(Rounded(h.Clip), h.Clip.Kind)) + found.Downloaded.Count(d => choice.Fits(Rounded(d.Post), MedalKind.OnlyOnline));
        _now = new("importing", 0, clips.Count + posts.Count, 0, clips.Sum(c => c.File.Length), !link, before);
        report(_now);
        var shown = Environment.TickCount64;
        int failed = 0, inARow = 0;
        try
        {
            foreach (var clip in clips)
            {
                cancel.ThrowIfCancellationRequested();
                if (Path.GetFullPath(Settings.Load().ResolveOutputFolder()) != to) return (_now.Done, "The clips folder changed.");
                if (!File.Exists(clip.File.FullName)) // deleted in Medal meanwhile
                {
                    _now = _now with { Total = _now.Total - 1, TotalBytes = _now.TotalBytes - clip.File.Length };
                    continue;
                }
                var target = NameFor(clip, to, made, out var there);
                made.Add(target);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (there) { }
                    else if (link) Link(clip.File.FullName, target);
                    else
                    {
                        if (SafeCopy.Free(to) is { } free && free - SafeCopy.KeepFree < clip.File.Length) return (_now.Done, "The drive with your clips folder is full.");
                        var start = _now.Bytes;
                        await copy.CopyAsync(clip.File.FullName, target, done => report(_now with { Bytes = start + done }), cancel);
                    }
                }
                catch (IOException ex) when (SafeCopy.IsFull(ex)) { return (_now.Done, "The drive with your clips folder is full."); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) // open in Medal, perhaps
                {
                    failed++;
                    _now = _now with { Failed = failed, TotalBytes = _now.TotalBytes - clip.File.Length };
                    if (++inARow == 5) return (_now.Done, ex.Message); // it isn't about this one file
                    continue;
                }
                inARow = 0;
                if (TitleOf(clip, list) is { } title) Titles.Set(target, title, replace: false);
                Remember(clip.Keys);
                if (clip.Game == LeagueLogs.Game && list.Of(clip.File.Name) is { } entry && Champion(entry, clip.IsLong && !clip.Edited) is { } played) characters[target] = [played];
                _now = _now with { Done = _now.Done + 1, Bytes = _now.Bytes + clip.File.Length };
                if (Environment.TickCount64 - shown < 250) continue;
                shown = Environment.TickCount64;
                report(_now);
            }
            var problem = failed == 0 ? null : $"{(failed == 1 ? "A clip is" : $"{failed} clips are")} open in another program, or can't be read.";
            problem = await DownloadAsync(posts, to, made, missed, cancel) ?? problem;
            return (_now.Done, problem);
        }
        finally
        {
            Characters.Set(characters);
            report(_now); // the last few may not have been reported yet
        }
    }

    /// <summary>Posts one by one. One that fails is passed over, and the next import tries it again.</summary>
    /// <returns>Why it stopped, or null if it went through all of them.</returns>
    private async Task<string?> DownloadAsync(List<MedalPost> posts, string to, HashSet<string> made, Action<MedalPost> missed, CancellationToken cancel)
    {
        if (posts.Count == 0) return null;
        using var site = new MedalSite();
        _now = _now with { State = "downloading" };
        var inARow = 0;
        for (var i = 0; i < posts.Count; i++)
        {
            var post = posts[i];
            report(_now);
            await GameOverAsync(cancel);
            if (Path.GetFullPath(Settings.Load().ResolveOutputFolder()) != to) return "The clips folder changed.";
            var (time, played) = TimeOf(post);
            var target = NameFor(post, time, to, made, out var there);
            made.Add(target);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (!there) await site.SaveAsync(post, target, time.ToUniversalTime(), cancel);
            }
            catch (Exception ex) when (ex is MedalSite.SlowDown or MedalSite.DriveFull) { return ex.Message; }
            catch (IOException ex) when (SafeCopy.IsFull(ex)) { return "The drive with your clips folder is full."; }
            catch (Exception ex) when (ex is MedalSaidNo or HttpRequestException or IOException or UnauthorizedAccessException)
            {
                missed(post);
                _now = _now with { Failed = _now.Failed + 1 };
                if (ex is MedalSaidNo { Gone: true }) continue;
                if (++inARow < 10) continue;
                return ex is HttpRequestException ? "Medal's site can't be reached." : "Medal's site isn't giving out the videos. It may have changed.";
            }
            inARow = 0;
            if (TitleOf(new(MedalKind.Posted, post.Title, null), post.Game) is { } title) Titles.Set(target, title, replace: false);
            Remember([post.Key]);
            // Posts can be days younger than the match, so looking them up by time could name the wrong champion. An empty list stops that.
            if (post.Game == LeagueLogs.Game && Champion(new(MedalKind.Posted, post.Title, null), whole: false) is { } champion) Characters.Set(target, champion);
            else if (!played) Characters.Set(target);
            _now = _now with { Done = _now.Done + 1 };
        }
        return null;
    }

    /// <returns>When you played, if the clip's old file name says so. Otherwise when you posted it.</returns>
    private static (DateTime Time, bool Played) TimeOf(MedalPost post) =>
        DateTime.TryParseExact(MedalName().Match(post.File ?? "").Groups["time"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? (time, true) : (DateTimeOffset.FromUnixTimeSeconds((long)post.Time).LocalDateTime, false);

    private static FileInfo Named(MedalPost post, DateTime time, string to, int n) =>
        new(Path.Combine(to, post.Game!, $"Clip {time.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)} (Medal{(n == 1 ? "" : $" {n}")}).mp4"));

    /// <param name="taken">Files that belong to other posts from the same second.</param>
    private static string? CopyOf(MedalPost post, string to, HashSet<string> taken)
    {
        var time = TimeOf(post).Time;
        return Enumerable.Range(1, 9).Select(n => Named(post, time, to, n)).FirstOrDefault(f => f.Exists && !taken.Contains(f.FullName) && f.LastWriteTimeUtc == time.ToUniversalTime()
            && (post.Seconds is not { } seconds || (Mp4.Read(f.FullName) is { } info && Math.Abs(info.Seconds - seconds) <= 1.5)))?.FullName;
    }

    private static string NameFor(MedalPost post, DateTime time, string to, HashSet<string> made, out bool there)
    {
        for (var n = 1; ; n++)
        {
            var file = Named(post, time, to, n);
            there = file.Exists && !made.Contains(file.FullName) && file.LastWriteTimeUtc == time.ToUniversalTime();
            if (there || !file.Exists) return file.FullName;
        }
    }

    /// <param name="made">Names that are taken by other clips.</param>
    /// <param name="there">This very clip has that name already, from an import that was cut off.</param>
    private static string NameFor(Clip clip, string to, HashSet<string> made, out bool there)
    {
        for (var n = 1; ; n++)
        {
            var file = Named(clip, to, n);
            there = file.Exists && !made.Contains(file.FullName) && IsSame(file, clip);
            if (there || !file.Exists) return file.FullName;
        }
    }

    private static FileInfo Named(Clip clip, string to, int n) =>
        new(Path.Combine(to, clip.Game, $"{(clip.IsLong && !clip.Edited ? "Session" : "Clip")} {clip.Time.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)} ({(clip.Edited ? "trim " : "")}Medal{(n == 1 ? "" : $" {n}")}).mp4"));

    private static bool IsSame(FileInfo file, Clip clip) => file.Length == clip.File.Length && file.LastWriteTimeUtc == clip.File.LastWriteTimeUtc;

    /// <summary>What a clip became when it was imported. Null if you deleted or renamed it since.</summary>
    private static string? CopyOf(Clip clip, string to) =>
        Enumerable.Range(1, 9).Select(n => Named(clip, to, n)).FirstOrDefault(f => f.Exists && IsSame(f, clip))?.FullName; // more in one second doesn't happen

    /// <summary>
    /// Undoes an import. Medal's own file must still be there, so nothing is lost: it can be imported again.
    /// Clips you shared or renamed stay, and so do trims you made from them.
    /// </summary>
    private static int TakeOut(IEnumerable<(Clip Clip, string Copy)> clips, IReadOnlySet<string> inUse)
    {
        Dictionary<string, UploadedClip> shared;
        try { shared = UploadHistory.LoadStrict(); }
        catch (JsonException) { throw new IOException("Nothing was taken out, because the list of shared clips can't be read."); } // shared clips would look unshared
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        try
        {
            foreach (var (clip, copy) in clips)
            {
                if (shared.ContainsKey(copy) || inUse.Contains(copy) || !File.Exists(clip.File.FullName)) continue;
                try { File.Delete(copy); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; } // open somewhere
                gone.UnionWith(clip.Keys);
                count++;
            }
        }
        finally { Forget(gone); }
        return count;
    }

    private async Task GameOverAsync(CancellationToken cancel)
    {
        for (var waited = false; ; waited = true)
        {
            var news = _news.Task; // before looking, so nothing that happens from here on is missed
            if (state() == "idle")
            {
                if (waited) report(_now);
                return;
            }
            report(_now with { State = "waiting" });
            await news.WaitAsync(cancel);
        }
    }

    // ---- what was imported -------------------------------------------------

    private static string ListPath => Path.Combine(Settings.DataFolder, "medal-imported.txt");

    /// <summary>One line for each, so clips you deleted here don't come back when you import newer ones.</summary>
    private static HashSet<string> Imported() =>
        File.Exists(ListPath) ? File.ReadLines(ListPath).ToHashSet(StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);

    private static void Remember(string[] keys)
    {
        Directory.CreateDirectory(Settings.DataFolder);
        File.AppendAllLines(ListPath, keys);
    }

    private static void Forget(HashSet<string> keys)
    {
        if (keys.Count == 0) return;
        var tmp = ListPath + ".tmp";
        File.WriteAllLines(tmp, File.ReadLines(ListPath).Where(key => !keys.Contains(key)));
        File.Move(tmp, ListPath, overwrite: true);
    }

    // ---- titles ------------------------------------------------------------

    private const string TitlesFilled = "(titles filled in)"; // a line in the list, which no clip can have
    private readonly Lock _filling = new();

    /// <summary>For clips imported before titles came along. It happens once, without downloading anything.</summary>
    /// <returns>Whether any clip got a title.</returns>
    public bool FillTitles()
    {
        if (!File.Exists(ListPath) || Imported().Contains(TitlesFilled) || Settings.Load().MoveClipsFrom.Count > 0 || Locate() is not { } folder) return false;
        var list = MedalList.Read(folder, OwnFolder);
        return FillTitles(Find(folder, Path.GetFullPath(Settings.Load().ResolveOutputFolder()), list), list);
    }

    private bool FillTitles(Found found, MedalList list)
    {
        lock (_filling)
        {
            if (!list.Known || Imported().Contains(TitlesFilled)) return false;
            var titles = new Dictionary<string, string>();
            foreach (var (clip, copy) in found.Here)
                if (TitleOf(clip, list) is { } title) titles[copy] = title;
            foreach (var (post, copy) in found.Downloaded)
                if (TitleOf(new(MedalKind.Posted, post.Title, null), post.Game) is { } title) titles[copy] = title;
            var changed = Titles.Set(titles, replace: false);
            Remember([TitlesFilled]);
            return changed;
        }
    }

    private static string? TitleOf(Clip clip, MedalList list) =>
        TitleOf(list.Of(clip.File.Name) ?? new(clip.Kind, clip.Post is null ? null : list.Post(clip.Post)?.Title, null), clip.Game);

    /// <summary>Your own title. The ones Medal makes up say less than the champion and the time we already show.</summary>
    private static string? TitleOf(MedalList.Entry clip, string? game) =>
        string.IsNullOrWhiteSpace(clip.Title) || clip.Title == clip.Champion || clip.Title == game
        || MatchTitle().IsMatch(clip.Title) || MomentTitle().IsMatch(clip.Title) || MadeUpTitle().IsMatch(clip.Title) ? null : clip.Title;

    [GeneratedRegex(@"^(Untitled( Screenshot)?|.* Trimmed Clip \d+)$")]
    private static partial Regex MadeUpTitle();

    // ---- champions ---------------------------------------------------------

    [GeneratedRegex(@"^(?<who>[\p{L}'.& ]+) - (?<k>\d{1,3})/(?<d>\d{1,3})/(?<a>\d{1,3})$")]
    private static partial Regex MatchTitle();

    [GeneratedRegex(@"^(Enemy Slain|Player Slain|Assist|Double Kill|Triple Kill|Quadra Kill|Penta Kill)\b.* - (?<who>[\p{L}'.& ]+)$")]
    private static partial Regex MomentTitle();

    /// <summary>Medal titles League clips by itself, like "Bard - 12/7/23" for a match and "Enemy Slain, Assist x2  - Bard" for a moment. The score only fits a whole match.</summary>
    private static Played? Champion(MedalList.Entry clip, bool whole)
    {
        var title = clip.Title ?? "";
        if (MatchTitle().Match(title) is { Success: true } m)
            return whole ? new(m.Groups["who"].Value, int.Parse(m.Groups["k"].Value), int.Parse(m.Groups["d"].Value), int.Parse(m.Groups["a"].Value)) : new(m.Groups["who"].Value);
        return MomentTitle().Match(title) is { Success: true } moment ? new(moment.Groups["who"].Value)
            : clip.Champion is { Length: > 0 } champion ? new(champion) : null;
    }

    internal static string? Text(JsonElement json, params string[] path)
    {
        foreach (var name in path)
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(name, out json)) return null;
        return json.ValueKind == JsonValueKind.String ? json.GetString() : null;
    }

    // ---- links -------------------------------------------------------------

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string file, nint security);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkOnLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string file, [MarshalAs(UnmanagedType.LPUTF8Str)] string link);

    /// <summary>Drives formatted as exFAT or FAT32 can't do it.</summary>
    private static bool CanLink(string from, string to)
    {
        if (!SafeCopy.SameDrive(from, to)) return false;
        if (!OperatingSystem.IsWindows()) return true;
        try { return new DriveInfo(Path.GetFullPath(to)).DriveFormat is "NTFS" or "ReFS"; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    private static void Link(string file, string link)
    {
        if (OperatingSystem.IsWindows() ? CreateHardLinkW(link, file, 0) : LinkOnLinux(file, link) == 0) return;
        throw new IOException($"Windows couldn't add {Path.GetFileName(file)} to your clips folder. {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");
    }
}
