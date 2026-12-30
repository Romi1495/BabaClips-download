using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>
/// Keeps the clips folder under the size you chose by deleting the oldest files for good. The Recycle
/// Bin would keep using the same space.
///
/// Full recordings go first. Clips you never shared go only if that isn't enough. Trims, shared files,
/// files you renamed and anything BabaClips didn't make are never deleted. Clips imported from Medal don't
/// even count: they're usually another name for a file Medal has, so deleting them would free nothing.
/// </summary>
internal static partial class Storage
{
    public const long GB = 1L << 30; // what Windows calls a GB, so the numbers match File Explorer
    public const int SmallestLimitGb = 10;

    /// <param name="Imported">From Medal. Not part of the total.</param>
    public sealed record Usage(long Recordings, long Clips, long Kept, long Imported = 0)
    {
        public long Total => Recordings + Clips + Kept;
    }

    /// <param name="Problem">Why nothing could be deleted, if so.</param>
    public sealed record Result(int Recordings, int Clips, long Bytes, Usage Left, bool StillOver, string? Problem = null);

    private sealed record Item(FileInfo File, long Bytes, bool IsSession, DateTime Made, bool Kept, bool Imported);

    // Exactly the names BabaClips gives. "Clip 2026-12-25 16-33-02 (trim).mp4" or a name you changed has more after the time.
    [GeneratedRegex(@"^(Session|Clip) (\d{4}-\d\d-\d\d \d\d-\d\d-\d\d)(.*)\.(mp4|mkv)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OurName();

    // What Medal's importer puts after the time. A trim you make of one has "(trim)" after it and is a file of its own.
    [GeneratedRegex(@"^ \((trim )?Medal( \d+)?\)(?! \(trim)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FromMedal();

    /// <summary>Whether BabaClips named this file. You may have added to the name.</summary>
    public static bool IsOurs(string name) => OurName().IsMatch(name);

    private static readonly Lock OneAtATime = new();

    public static Usage Measure(string folder)
    {
        var items = Find(folder, SharedNames());
        long Sum(Func<Item, bool> which) => items.Where(which).Sum(i => i.Bytes);
        return new(Sum(i => !i.Kept && i.IsSession), Sum(i => !i.Kept && !i.IsSession), Sum(i => i.Kept && !i.Imported), Sum(i => i.Imported));
    }

    /// <summary>What <see cref="CleanUp"/> would delete, without deleting it.</summary>
    /// <param name="moveFrom">Counts this folder too, as if its clips had moved already.</param>
    public static Result Preview(Settings settings, IReadOnlySet<string> inUse, string? moveFrom = null) => Run(settings, inUse, delete: false, moveFrom);

    /// <param name="inUse">Files being watched, trimmed or uploaded right now. They're left for next time.</param>
    public static Result CleanUp(Settings settings, IReadOnlySet<string> inUse)
    {
        lock (OneAtATime) return Run(settings, inUse, delete: true);
    }

    private static Result Run(Settings settings, IReadOnlySet<string> inUse, bool delete, string? moveFrom = null)
    {
        HashSet<string> shared;
        try { shared = SharedNames(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Without the list, shared clips look like any other, so leave everything alone.
            return new(0, 0, 0, new(0, 0, 0), false, $"Old recordings weren't deleted, because the list of shared clips couldn't be read. {ex.Message}");
        }

        var items = Find(settings.ResolveOutputFolder(), shared);
        if (moveFrom is not null) items = items.Concat(Find(moveFrom, shared)).DistinctBy(i => i.File.FullName, StringComparer.OrdinalIgnoreCase).ToList(); // one can be inside the other
        items.RemoveAll(i => i.Imported);
        var (now, limit) = (DateTime.Now, settings.FolderLimitGb * GB);
        long total = items.Sum(i => i.Bytes), freed = 0;
        int recordings = 0, clips = 0;
        var gone = new HashSet<Item>();
        var busy = false; // a recording had to be skipped

        void Remove(Item item, string why)
        {
            if (inUse.Contains(item.File.FullName)) { busy |= item.IsSession; return; }
            if (delete)
            {
                try
                {
                    // Refused while anything is still writing to it, so a recording in progress is safe.
                    using (new FileStream(item.File.FullName, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
                    item.File.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { busy |= item.IsSession; return; } // open somewhere. Next time.
                Log($"{item.File.FullName} ({item.Bytes / (double)GB:0.00} GB, {why})");
            }
            gone.Add(item);
            total -= item.Bytes;
            freed += item.Bytes;
            if (item.IsSession) recordings++; else clips++;
        }

        if (settings.KeepSessionsDays > 0)
            foreach (var item in items.Where(i => i.IsSession && !i.Kept && i.Made < now.AddDays(-settings.KeepSessionsDays)))
                Remove(item, $"older than {settings.KeepSessionsDays} days");

        if (limit > 0 && total > limit)
        {
            // If trims and shared clips fill the limit on their own, new files would vanish the moment
            // they're saved. So the newest recording and today's clips always stay.
            var newest = items.Where(i => i.IsSession).MaxBy(i => i.Made);
            var candidates = items
                .Where(i => !i.Kept && !gone.Contains(i) && i != newest && (i.IsSession || i.Made < now.AddDays(-1)))
                .OrderByDescending(i => i.IsSession).ThenBy(i => i.Made);
            foreach (var item in candidates)
            {
                if (total <= limit) break;
                if (!item.IsSession && busy) break; // don't give up clips for a recording that can go once you close it
                Remove(item, $"over the {settings.FolderLimitGb} GB limit");
            }
        }

        if (delete)
            try
            {
                Bookmarks.Remove(gone.Select(i => i.File.Name).ToList());
                GameEvents.Remove(gone.Select(i => i.File.Name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // they only take a few bytes

        long Left(Func<Item, bool> which) => items.Where(i => !gone.Contains(i) && which(i)).Sum(i => i.Bytes);
        var left = new Usage(Left(i => !i.Kept && i.IsSession), Left(i => !i.Kept && !i.IsSession), Left(i => i.Kept));
        return new(recordings, clips, freed, left, limit > 0 && total > limit);
    }

    /// <summary>
    /// Where clips go if you pick this folder. Every video under the clips folder shows up in the clip
    /// window, so a drive or a folder with other things in it gets a BabaClips folder inside. That can be
    /// the one the program is in, and then it gets another name.
    /// </summary>
    public static string FolderFor(string picked)
    {
        var folder = new DirectoryInfo(picked);
        var own = folder.Name.Equals("BabaClips", StringComparison.OrdinalIgnoreCase) || folder.Name.Equals("BabaClips clips", StringComparison.OrdinalIgnoreCase)
            || (folder.Parent is not null && (!folder.EnumerateFileSystemInfos().Any() || HoldsClips(folder)));
        var chosen = own ? folder.FullName : Path.Combine(folder.FullName, "BabaClips");
        return IsProgramFolder(chosen) ? chosen + " clips" : chosen;
    }

    /// <summary>An update replaces that folder and removing BabaClips deletes it, so no clips may go in there.</summary>
    public static bool IsProgramFolder(string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a clips folder: nothing but folders in it, and our files in one of those.</summary>
    private static bool HoldsClips(DirectoryInfo folder) =>
        !folder.EnumerateFiles("*", new EnumerationOptions()).Any() // skips hidden ones, such as desktop.ini
        && folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true })
            .Any(f => OurName().IsMatch(f.Name));

    private static List<Item> Find(string folder, HashSet<string> shared)
    {
        if (!Directory.Exists(folder)) return [];
        var items = new List<Item>();
        var everywhere = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", everywhere))
        {
            var name = OurName().Match(file.Name);
            if (!name.Success || !DateTime.TryParseExact(name.Groups[2].Value, "yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var made))
                continue;
            file.Refresh(); // a folder listing shows an old size for a file that's still growing
            if (!file.Exists) continue;
            items.Add(new(file, file.Length, name.Groups[1].Value.Equals("Session", StringComparison.OrdinalIgnoreCase), made,
                Kept: name.Groups[3].Length > 0 || shared.Contains(file.Name), Imported: FromMedal().IsMatch(name.Groups[3].Value)));
        }
        return items;
    }

    /// <summary>File names rather than paths, so shared clips stay safe if you move the folder.</summary>
    private static HashSet<string> SharedNames() =>
        UploadHistory.LoadStrict().Keys.Select(p => p[(p.LastIndexOfAny(['\\', '/']) + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static void Log(string text)
    {
        try { File.AppendAllText(Path.Combine(Settings.DataFolder, "deleted.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
