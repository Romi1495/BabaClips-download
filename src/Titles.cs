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
                var clean = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (clean.Length > Longest) clean = clean[..(char.IsHighSurrogate(clean[Longest - 1]) ? Longest - 1 : Longest)];
                if (before == clean || (known && !replace) || (!known && clean == "")) continue;
                all[name] = clean;
                changed = true;
            }
            if (!changed) return false;
            Directory.CreateDirectory(Settings.DataFolder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
    }

    public static void Set(string path, string title, bool replace = true) => Set(new Dictionary<string, string> { [path] = title }, replace);

    public static void CopyToTrim(string original, string trim)
    {
        if (Load().TryGetValue(Characters.NameOf(original), out var title)) Set(trim, title);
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
