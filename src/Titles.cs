using System.Text.Json;

namespace BabaClips;

/// <summary>
/// The names you gave your clips, in titles.json, by file name like <see cref="Characters"/>. The files keep their
/// own names. An empty title means you cleared it, so an import doesn't bring it back.
/// </summary>
internal static class Titles
{
    private const int Longest = 80; // what the field in the clip window takes

    private static readonly Lock OneAtATime = new(); // only the clip window's process uses the file
    private static string FilePath => Path.Combine(Settings.DataFolder, "titles.json");

    public static Dictionary<string, string> Load() { lock (OneAtATime) return Read(); }

    /// <param name="replace">Off for titles that are filled in, so they never replace one you typed.</param>
    public static bool Set(IReadOnlyDictionary<string, string> titles, bool replace)
    {
        lock (OneAtATime)
        {
            var all = Read();
            var changed = false;
            foreach (var (path, title) in titles)
            {
                var name = Characters.NameOf(path);
                var known = all.TryGetValue(name, out var before);
                var clean = Clean(title);
                if (before == clean || (known && !replace) || (!known && clean == "")) continue;
                all[name] = clean;
                changed = true;
            }
            if (changed) Write(all);
            return changed;
        }
    }

    public static void Set(string path, string title, bool replace = true) => Set(new Dictionary<string, string> { [path] = title }, replace);

    public static void CopyToTrim(string original, string trim)
    {
        if (Load().TryGetValue(Characters.NameOf(original), out var title)) Set(trim, title);
    }

    /// <summary>For a title you typed just before trimming: the trim gets it, and the original what it was called before, if anything.</summary>
    public static void MoveToTrim(string original, string trim, string title, string? before)
    {
        lock (OneAtATime)
        {
            var all = Read();
            all[Characters.NameOf(trim)] = Clean(title);
            if (before is null) all.Remove(Characters.NameOf(original));
            else all[Characters.NameOf(original)] = Clean(before);
            Write(all);
        }
    }

    private static string Clean(string title)
    {
        var clean = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= Longest ? clean : clean[..(char.IsHighSurrogate(clean[Longest - 1]) ? Longest - 1 : Longest)];
    }

    private static void Write(Dictionary<string, string> all)
    {
        Directory.CreateDirectory(Settings.DataFolder);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all));
        File.Move(tmp, FilePath, overwrite: true);
    }

    private static Dictionary<string, string> Read()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) is { } saved)
                return new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { File.Move(FilePath, Path.ChangeExtension(FilePath, ".damaged.json"), overwrite: true); } // you typed these, so keep what's there
        return new(StringComparer.OrdinalIgnoreCase);
    }
}
