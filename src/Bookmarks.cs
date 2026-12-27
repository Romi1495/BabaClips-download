using System.Text.Json;

namespace BabaClips;

/// <summary>
/// The moments you marked with the clip key during a full recording, in bookmarks.json: seconds from the start of the
/// video, by file name like <see cref="Characters"/>, so they survive moving the folder.
/// </summary>
internal static class Bookmarks
{
    private static string FilePath => Path.Combine(Settings.DataFolder, "bookmarks.json");

    public static Dictionary<string, double[]> Load() => Locked(Read);

    public static void Add(string path, double at) => Change(all =>
        all[Characters.NameOf(path)] = [.. all.GetValueOrDefault(Characters.NameOf(path)) ?? [], Math.Round(at, 2)]);

    /// <summary>A trim keeps the bookmarks inside it, counted from its own start.</summary>
    public static void CopyToTrim(string original, string trim, double start, double end)
    {
        if (!Load().TryGetValue(Characters.NameOf(original), out var marks)) return;
        var inside = marks.Where(m => m >= start && m <= end).Select(m => Math.Round(m - start, 2)).ToArray();
        if (inside.Length > 0) Change(all => all[Characters.NameOf(trim)] = inside);
    }

    /// <param name="begins">When each clip starts in the combined one, in seconds.</param>
    public static void CopyToCombined(IReadOnlyList<string> clips, string combined, double[] begins)
    {
        var all = Load();
        var marks = clips.Zip(begins).SelectMany(c => (all.GetValueOrDefault(Characters.NameOf(c.First)) ?? []).Select(m => Math.Round(c.Second + m, 2))).ToArray();
        if (marks.Length > 0) Change(all => all[Characters.NameOf(combined)] = marks);
    }

    /// <summary>For files that are gone for good. One in the Recycle Bin keeps its bookmarks, because you may put it back.</summary>
    public static void Remove(IReadOnlyCollection<string> paths)
    {
        if (paths.Count > 0) Change(all => { foreach (var path in paths) all.Remove(Characters.NameOf(path)); });
    }

    private static void Change(Action<Dictionary<string, double[]>> change) => Locked(() =>
    {
        var all = Read();
        change(all);
        Directory.CreateDirectory(Settings.DataFolder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all));
        File.Move(tmp, FilePath, overwrite: true);
        return true;
    });

    private static Dictionary<string, double[]> Read()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(FilePath)) is { } saved)
                return new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { File.Move(FilePath, Path.ChangeExtension(FilePath, ".damaged.json"), overwrite: true); } // nothing else knows these, so keep what's there
        return new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The engine, the tray and the clip window all write the file.</summary>
    private static T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, "BabaClips.Bookmarks");
        var ours = false;
        try { ours = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { ours = true; }
        try { return work(); }
        finally { if (ours) mutex.ReleaseMutex(); }
    }
}
