using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Reflection;

namespace BabaClips;

/// <summary>
/// The games' own icons, for the Game menu and Settings. BabaClips ships none: a list says where Medal has each one, and it's
/// downloaded once. A game that isn't on the list gets the icon of its program. Without either, the page shows its letters.
/// </summary>
public static class GameIcons
{
    private const int Biggest = 2 << 20;
    private static readonly HashSet<string> Unlisted = []; // so the list isn't read again for them
    private static readonly string Site = Environment.GetEnvironmentVariable("BABACLIPS_TEST_ICONS") ?? "https://cdn.medal.tv/";
    private static string Folder => Path.Combine(Settings.DataFolder, "icons");

    /// <summary>Only letters and digits, because folder names lack the rest. icons/games.py does the same.</summary>
    private static string Key(string game) => string.Concat(game.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    // The words in front keep names like "con" from being Windows' own.
    private static string FromMedal(string game) => Path.Combine(Folder, $"game-{Key(game)}");
    private static string FromProgram(string game) => Path.Combine(Folder, $"program-{Key(game)}");

    /// <summary>The file with a game's icon, or null.</summary>
    public static string? Find(string game) =>
        new[] { FromMedal(game), FromProgram(game) }.FirstOrDefault(f => new FileInfo(f) is { Exists: true, Length: > 0 });

    /// <summary>What kind of picture it is, or null if it isn't one we show.</summary>
    public static string? TypeOf(ReadOnlySpan<byte> data) =>
        data is [0x89, 0x50, 0x4E, 0x47, ..] ? "image/png"
        : data is [0xFF, 0xD8, 0xFF, ..] ? "image/jpeg"
        : data is [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] ? "image/webp"
        : data is [0, 0, 1, 0, ..] ? "image/x-icon" : null;

    /// <summary>Gets the icons that aren't here yet, one at a time. Call it once at a time too.</summary>
    /// <param name="wait">True once it should stop, because a game is on. The next call goes on.</param>
    /// <returns>Whether there are new ones.</returns>
    public static async Task<bool> DownloadAsync(IEnumerable<string> games, Func<bool> wait, CancellationToken cancel)
    {
        var missing = games.Where(g => Key(g).Length > 0 && !Unlisted.Contains(Key(g)) && Wanted(FromMedal(g))).DistinctBy(Key).ToList();
        if (missing.Count == 0) return false;
        var pictures = Addresses(missing.Select(Key).ToHashSet());
        var any = false;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = Biggest };
        foreach (var game in missing)
        {
            if (!pictures.TryGetValue(Key(game), out var address)) { Unlisted.Add(Key(game)); continue; }
            if (wait()) break;
            byte[] picture = [];
            using (var reply = await http.GetAsync(Site + address, cancel))
            {
                if (reply.IsSuccessStatusCode) picture = await reply.Content.ReadAsByteArrayAsync(cancel);
                else if (reply.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Gone)) break; // the site has trouble
            }
            if (TypeOf(picture) is null) picture = []; // an empty file says when we last asked
            Save(FromMedal(game), picture);
            any |= picture.Length > 0;
        }
        return any;
    }

    private static bool Wanted(string file) =>
        new FileInfo(file) is var f && (!f.Exists || (f.Length == 0 && DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(1)));

    private static Dictionary<string, string> Addresses(HashSet<string> keys)
    {
        using var packed = Assembly.GetExecutingAssembly().GetManifestResourceStream("icons.games.txt.gz")!;
        using var lines = new StreamReader(new GZipStream(packed, CompressionMode.Decompress));
        var found = new Dictionary<string, string>();
        while (lines.ReadLine() is { } line)
            if (line.Split(' ') is [var key, var address] && keys.Contains(key)) found[key] = address;
        return found;
    }

    private static void Save(string file, byte[] data)
    {
        Directory.CreateDirectory(Folder);
        var partial = file + SafeCopy.Partial;
        File.WriteAllBytes(partial, data);
        File.Move(partial, file, true);
    }

    /// <summary>Keeps the icon of a game's program. It only reads the file on the drive, once, and never the running game.</summary>
    public static void KeepFromProgram(string game, string program)
    {
        // Minecraft runs in Java, whose icon is a cup of coffee.
        if (Key(game).Length == 0 || Path.GetFileName(program).StartsWith("java", StringComparison.OrdinalIgnoreCase) || File.Exists(FromProgram(game))) return;
        try { Save(FromProgram(game), IconOf(program) ?? []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { } // then it has letters
    }

    // ---- icons in programs ---------------------------------------------------

    /// <summary>
    /// The icon File Explorer shows for a program, as an .ico file, or null if it has none. A program keeps the sizes of its icon
    /// apart, with a list of them. An .ico file is that list followed by the sizes.
    /// </summary>
    public static byte[]? IconOf(string program)
    {
        const int icon = 3, group = 14, entry = 14, icoEntry = 16;
        using var file = new FileStream(program, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (Resources.Open(file) is not { } resources) return null;
        if (resources.First(group) is not { } list || list.Length < 6) return null;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(4));
        var sizes = new List<(byte[] About, byte[] Picture)>();
        for (var i = 0; i < count && 6 + (i + 1) * entry <= list.Length; i++)
        {
            var about = list[(6 + i * entry)..(6 + (i + 1) * entry)];
            if (resources.Get(icon, BinaryPrimitives.ReadUInt16LittleEndian(about.AsSpan(12))) is { } picture) sizes.Add((about, picture));
        }
        if (sizes.Count == 0) return null;

        using var made = new MemoryStream();
        using var write = new BinaryWriter(made);
        write.Write([0, 0, 1, 0]);
        write.Write((ushort)sizes.Count);
        var at = 6 + sizes.Count * icoEntry;
        foreach (var (about, picture) in sizes)
        {
            write.Write(about, 0, 8);
            write.Write(picture.Length);
            write.Write(at);
            at += picture.Length;
        }
        foreach (var (_, picture) in sizes) write.Write(picture);
        return made.ToArray();
    }

    /// <summary>Reads just enough of a Windows program to find its icons. Games can be hundreds of MB, so it jumps to what it needs.</summary>
    private sealed class Resources
    {
        private readonly FileStream _file;
        private readonly List<(uint Address, uint Length, uint At)> _sections = [];
        private uint _start; // where the resources begin in the file

        private Resources(FileStream file) => _file = file;

        public static Resources? Open(FileStream file)
        {
            var r = new Resources(file);
            if (r.Read(0, 64) is not [(byte)'M', (byte)'Z', ..] dos) return null;
            var pe = BinaryPrimitives.ReadUInt32LittleEndian(dos.AsSpan(60));
            if (r.Read(pe, 24) is not [(byte)'P', (byte)'E', 0, 0, ..] header) return null;
            var sections = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
            var optional = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(20));
            if (r.Read(pe + 24, optional) is not { Length: >= 2 } more) return null;
            var directories = BinaryPrimitives.ReadUInt16LittleEndian(more) == 0x20B ? 112 : 96; // 64 or 32 bits
            if (more.Length < directories + 24 || r.Read(pe + 24 + optional, sections * 40) is not { } table) return null;
            for (var i = 0; i < sections; i++)
            {
                uint At(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 40 + offset));
                r._sections.Add((At(12), Math.Max(At(8), At(16)), At(20)));
            }
            var address = BinaryPrimitives.ReadUInt32LittleEndian(more.AsSpan(directories + 16)); // the third one is the resources
            if (address == 0 || r.InFile(address) is not { } start) return null;
            r._start = start;
            return r;
        }

        /// <summary>The first of a kind, which for a list of icons is the one Windows shows.</summary>
        public byte[]? First(int kind) => Under(0, kind) is { } names && Entries(names) is [var name, ..] ? Data(name.At) : null;
        public byte[]? Get(int kind, int id) => Under(0, kind) is { } names && Under(names, id) is { } at ? Data(at) : null;

        private uint? Under(uint folder, int id) => Entries(folder).Where(e => e.Id == id).Select(e => (uint?)(e.At)).FirstOrDefault();

        /// <summary>What's in a folder of resources. The highest bit of a place marks another folder.</summary>
        private List<(uint Id, uint At)> Entries(uint folder)
        {
            folder &= int.MaxValue;
            if (Read(_start + folder, 16) is not { } head) return [];
            var count = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(12)) + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(14));
            if (Read(_start + folder + 16, count * 8) is not { } entries) return [];
            return Enumerable.Range(0, count).Select(i => (BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8)), BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i * 8 + 4)))).ToList();
        }

        /// <summary>One resource, in the first language there is.</summary>
        private byte[]? Data(uint languages)
        {
            if (Entries(languages) is not [var first, ..] || Read(_start + first.At, 16) is not { } about) return null;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(about.AsSpan(4));
            return InFile(BinaryPrimitives.ReadUInt32LittleEndian(about)) is { } at && length is > 0 and <= Biggest ? Read(at, (int)length) : null;
        }

        private uint? InFile(uint address) =>
            _sections.Where(s => address >= s.Address && address - s.Address < s.Length).Select(s => (uint?)(address - s.Address + s.At)).FirstOrDefault();

        private byte[]? Read(uint at, int length)
        {
            if (length < 0 || at + (long)length > _file.Length) return null;
            _file.Position = at;
            var data = new byte[length];
            _file.ReadExactly(data);
            return data;
        }
    }
}
