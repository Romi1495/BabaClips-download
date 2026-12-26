using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BabaClips;

/// <summary>How a clip came to be. The page knows these by number.</summary>
internal enum MedalKind { Posted, OnlyOnline, KeyPress, Automatic, Unknown }

/// <summary>
/// What Medal knows about its clips: which ones you posted, how each was made, its title and your champion.
///
/// It's in a SQLite database in the clips folder, which we read with the copy of SQLite that Windows
/// has. The details of each clip are in JSONB, SQLite's own binary form of JSON. That copy may be too old
/// to read it, so <see cref="Jsonb"/> does. Only the table with clips is read: another one holds sign-in data.
/// </summary>
internal sealed partial class MedalList
{
    public sealed record Entry(MedalKind Kind, string? Title, string? Champion);

    private readonly Dictionary<string, Entry> _byFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MedalPost> _posts = []; // by id, because two databases can hold the same one

    /// <summary>False if Medal's list is missing or unreadable, so nobody knows what was posted.</summary>
    public bool Known { get; private set; }

    public IReadOnlyCollection<MedalPost> Posts => _posts.Values;

    /// <param name="folder">Medal's clips folder.</param>
    /// <param name="settings">Medal's own folder, with its older databases and store\clips.json.</param>
    public static MedalList Read(string folder, string settings)
    {
        var list = new MedalList();
        // One for each Medal account. The one in the clips folder is newer, so it goes last.
        foreach (var place in new[] { settings, Path.Combine(folder, "Databases") })
            if (Directory.Exists(place))
                foreach (var file in Directory.EnumerateFiles(place, "medal-*.db").Order()) list.ReadDatabase(file);
        if (!list.Known) list.ReadOldList(Path.Combine(settings, "store", "clips.json"));
        return list;
    }

    public MedalPost? Post(string id) => _posts.GetValueOrDefault(id);

    public Entry? Of(string file) => _byFile.GetValueOrDefault(file);

    // Older versions of Medal put the time of posting at the end of the name, like MedalTVValorant20230509205132-1683665500.mp4.
    [GeneratedRegex(@"-(\d{10})\.\w+$", RegexOptions.CultureInvariant)]
    private static partial Regex PostedAt();

    /// <summary>
    /// The post a file belongs to. Medal no longer has the file name of old posts, but the time in the name
    /// and the length together tell which one it is.
    /// </summary>
    /// <param name="seconds">Null if the file can't be read.</param>
    /// <returns>Its id, or null if it wasn't posted.</returns>
    public string? PostOf(string file, double? seconds)
    {
        foreach (var (id, post) in _posts)
            if (file.Equals(post.File, StringComparison.OrdinalIgnoreCase)) return id;
        if (_byFile.ContainsKey(file) || PostedAt().Match(file) is not { Success: true } m) return null;
        var time = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return _posts.Where(p => Math.Abs(p.Value.Time - time) <= 2
                && (seconds is null || p.Value.Seconds is null || Math.Abs(seconds.Value - p.Value.Seconds.Value) < 0.5))
            .OrderBy(p => Math.Abs(p.Value.Time - time)).Select(p => p.Key).FirstOrDefault();
    }

    // ---- the database ------------------------------------------------------

    private void ReadDatabase(string file)
    {
        try
        {
            foreach (var (id, time, path, json) in Sqlite.Clips(file))
            {
                Known = true;
                string? Of(params string[] at) => Jsonb.Text(json, at);
                var name = string.IsNullOrEmpty(path) ? null : Characters.NameOf(path);
                var posted = Of("remoteContent", "state", "type") == "published";
                if (posted) _posts[id] = new(id, time > 1e11 ? time / 1000 : time, Number(Of("remoteContent", "videoLengthSeconds")), name ?? NameIn(Of("remoteContent", "localContentUrl")),
                    Of("remoteContent", "privacy") == "0" ? Of("remoteContent", "contentShareUrl") : null, Of("remoteContent", "category", "categoryName"), Of("title"));
                else _posts.Remove(id); // taken down since the older database
                if (name is null) continue;
                var trigger = Of("recorder", "triggerType");
                _byFile[name] = new(posted ? MedalKind.Posted
                    : Of("recorder", "clipType") == "session" || trigger == "ICYMI" ? MedalKind.Automatic
                    : trigger == "Keyboard" ? MedalKind.KeyPress : MedalKind.Unknown,
                    Of("title"), Of("recorder", "tags", "Champion"));
            }
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException) { } // then this database adds nothing
    }

    /// <summary>Clips Medal lost track of can still have their old path here.</summary>
    private static string? NameIn(string? path) => string.IsNullOrEmpty(path) ? null : Characters.NameOf(path);

    private static double? Number(string? text) => double.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : null;

    // ---- the list from before the database ---------------------------------

    private void ReadOldList(string file)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            if (json.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var clip in json.RootElement.EnumerateObject())
            {
                if (Medal.Text(clip.Value, "FilePath") is not { } path) continue;
                Known = true;
                var name = Characters.NameOf(path);
                var posted = Medal.Text(clip.Value, "Content", "state", "type") == "published";
                if (posted) _posts[name] = new(name, 0, null, name, null, null, null);
                _byFile[name] = new(posted ? MedalKind.Posted : Medal.Text(clip.Value, "clipType") == "session" ? MedalKind.Automatic : MedalKind.Unknown,
                    Medal.Text(clip.Value, "Content", "contentTitle"), null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    // ---- SQLite ------------------------------------------------------------

    /// <summary>The few calls it takes to read one table, without changing anything.</summary>
    private static class Sqlite
    {
        private const string Library = "winsqlite3"; // part of Windows 10 and 11
        private const int Ok = 0, Row = 100, Done = 101, ReadOnly = 1, IsUri = 0x40;

        static Sqlite() => NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, (name, _, _) =>
            name == Library && !OperatingSystem.IsWindows() ? NativeLibrary.Load("libsqlite3.so.0") : 0);

        [DllImport(Library)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out nint db, int flags, nint vfs);
        [DllImport(Library)] private static extern int sqlite3_close_v2(nint db);
        [DllImport(Library)] private static extern int sqlite3_busy_timeout(nint db, int milliseconds);
        [DllImport(Library)] private static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out nint query, nint rest);
        [DllImport(Library)] private static extern int sqlite3_step(nint query);
        [DllImport(Library)] private static extern int sqlite3_finalize(nint query);
        [DllImport(Library)] private static extern double sqlite3_column_double(nint query, int column);
        [DllImport(Library)] private static extern nint sqlite3_column_blob(nint query, int column);
        [DllImport(Library)] private static extern int sqlite3_column_bytes(nint query, int column);

        /// <summary>Everything is read before any of it is used, so Medal isn't kept from writing for longer than needed.</summary>
        public static List<(string Id, double Time, string? Path, byte[] Json)> Clips(string file)
        {
            // Opening a database that uses a write-ahead log adds two files beside it, unless Medal has them open already.
            var alone = UsesLog(file) && !File.Exists(file + "-wal");
            nint db = 0, query = 0;
            try
            {
                if (sqlite3_open_v2(new Uri(file).AbsoluteUri + (alone ? "?immutable=1" : "?mode=ro"), out db, ReadOnly | IsUri, 0) != Ok) throw Unreadable();
                sqlite3_busy_timeout(db, 3000);
                if (sqlite3_prepare_v2(db, "SELECT coalesce(remote_content_id, local_content_id), created_at, video_path, metadata FROM contents", -1, out query, 0) != Ok) throw Unreadable();
                var clips = new List<(string, double, string?, byte[])>();
                int step;
                while ((step = sqlite3_step(query)) == Row)
                    clips.Add((Encoding.UTF8.GetString(Bytes(query, 0)), sqlite3_column_double(query, 1), Encoding.UTF8.GetString(Bytes(query, 2)), Bytes(query, 3)));
                return step == Done ? clips : throw Unreadable();
            }
            finally
            {
                if (query != 0) sqlite3_finalize(query);
                if (db != 0) sqlite3_close_v2(db);
            }

            IOException Unreadable() => new($"{Path.GetFileName(file)} can't be read.");
        }

        private static byte[] Bytes(nint query, int column)
        {
            var from = sqlite3_column_blob(query, column); // before asking for the size, which SQLite wants in this order
            var bytes = new byte[from == 0 ? 0 : sqlite3_column_bytes(query, column)];
            if (bytes.Length > 0) Marshal.Copy(from, bytes, 0, bytes.Length);
            return bytes;
        }

        private static bool UsesLog(string file)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> start = stackalloc byte[20];
            return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && start[19] == 2;
        }
    }
}

/// <summary>
/// Finds a value in JSONB, as described at sqlite.org/jsonb.html. Each value starts with its kind in the low half of a
/// byte and its size in the high half, or in the 1, 2, 4 or 8 bytes after it.
/// </summary>
internal static class Jsonb
{
    private const int Escaped = 8, Escaped5 = 9, Object = 12;

    /// <summary>A string or a number as text. Null if it isn't there, or the data makes no sense.</summary>
    public static string? Text(ReadOnlyMemory<byte> json, params string[] path)
    {
        if (!Next(ref json, out var kind, out var value)) return null;
        foreach (var name in path)
        {
            if (kind != Object) return null;
            var inside = value;
            var found = false;
            while (!found && Next(ref inside, out _, out var key) && Next(ref inside, out kind, out value)) found = Encoding.UTF8.GetString(key.Span) == name;
            if (!found) return null;
        }
        if (kind is < 3 or > 10) return null; // null, true, false, a list or an object
        var text = Encoding.UTF8.GetString(value.Span);
        if (kind is not (Escaped or Escaped5)) return text;
        try { return JsonSerializer.Deserialize<string>($"\"{text}\""); }
        catch (JsonException) { return text; }
    }

    private static bool Next(ref ReadOnlyMemory<byte> json, out int kind, out ReadOnlyMemory<byte> value)
    {
        (kind, value) = (0, default);
        if (json.IsEmpty) return false;
        var first = json.Span[0];
        kind = first & 15;
        var size = (ulong)(first >> 4);
        var start = 1;
        if (size > 11)
        {
            var bytes = 1 << (int)(size - 12);
            if (json.Length < 1 + bytes) return false;
            Span<byte> padded = stackalloc byte[8];
            padded.Clear();
            json.Span.Slice(1, bytes).CopyTo(padded[(8 - bytes)..]);
            size = BinaryPrimitives.ReadUInt64BigEndian(padded);
            start += bytes;
        }
        if (size > (ulong)(json.Length - start)) return false;
        value = json.Slice(start, (int)size);
        json = json[(start + (int)size)..];
        return true;
    }
}
