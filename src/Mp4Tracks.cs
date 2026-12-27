using System.Buffers.Binary;
using System.Text;

namespace BabaClips;

/// <summary>An MP4 opened for <see cref="Mp4Cutter"/> and <see cref="Mp4Joiner"/>: its index, read into tracks.</summary>
internal sealed class Mp4Source : IAsyncDisposable
{
    public required FileStream File { get; init; }
    public required byte[] FileType { get; init; }
    public required Box MovieHeader { get; init; }
    public required uint MovieScale { get; init; }

    /// <summary>Picture and sound, in the file's order. Anything else is left out.</summary>
    public required List<Mp4Track> Tracks { get; init; }
    public Mp4Track Video => Tracks.Find(t => t.IsVideo) ?? throw new InvalidDataException("There's no video in this file.");

    public static async Task<Mp4Source> OpenAsync(string path, CancellationToken cancel)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        try
        {
            var boxes = Mp4.TopLevel(file);
            if (boxes.Count == 0) throw new InvalidDataException("This file is damaged.");
            if (boxes.Any(b => b.Type == "moof") || !boxes.Any(b => b.Type == "moov"))
                throw new InvalidDataException("This recording wasn't finished properly.");

            var type = await Read(file, boxes[0].Start, boxes[0].Size, cancel);
            var (_, start, size) = boxes.First(b => b.Type == "moov");
            var moov = Box.Parse(await Read(file, start, size, cancel), 0);
            var scale = BoxHeader.Scale(moov["mvhd"]!);
            return new()
            {
                File = file, FileType = type, MovieHeader = moov["mvhd"]!, MovieScale = scale,
                Tracks = [.. moov.Children.Where(c => c.Type == "trak").Select(t => new Mp4Track(file, t, scale)).Where(t => t.Kind is "vide" or "soun" && t.Count > 0)],
            };
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => File.DisposeAsync();

    private static async Task<byte[]> Read(Stream s, long start, long size, CancellationToken cancel)
    {
        if (size > 512 << 20) throw new InvalidDataException("This file's index is too large.");
        var data = new byte[size];
        s.Position = start;
        await s.ReadExactlyAsync(data, cancel);
        return data;
    }
}

/// <summary>One frame of picture or sound: where it is, and how it's played.</summary>
/// <param name="Duration">Until the next one is decoded, in track units.</param>
/// <param name="Shift">Decode time + shift = presentation time.</param>
/// <param name="IsKey">Can be decoded without the ones before it.</param>
internal readonly record struct Mp4Sample(Stream File, long Offset, uint Size, uint Duration, int Shift, bool IsKey);

/// <summary>A track as it is in a file.</summary>
internal sealed class Mp4Track
{
    /// <summary>Half a millisecond, for rounding.</summary>
    public const double Hair = 0.0005;

    private readonly Stream _file;
    private readonly Box _stbl;
    private readonly long[] _decode;  // when each sample is decoded, in track units
    private readonly int[] _shift;
    private readonly uint[] _size, _duration;
    private readonly long[] _offset;
    private readonly HashSet<int>? _keyframes; // null means every sample is one

    /// <summary>The whole track box. What's written takes its headers from it.</summary>
    public Box Trak { get; }
    public string Kind { get; }
    public bool IsVideo => Kind == "vide";
    public uint Scale { get; }
    public int Count => _size.Length;
    public bool AllKeys => _keyframes is null;

    /// <summary>Presentation time + this = seconds on the player's clock.</summary>
    public double TimelineOffset { get; }

    /// <summary>The first entry of the edit list, in seconds, or null if there's none. What comes after it isn't shown.</summary>
    public double? Shown { get; }

    /// <summary>What the recorder called it, such as "Game". Empty if it has no name.</summary>
    public string Name { get; }

    /// <summary>The codec's settings (stsd).</summary>
    public Box Description => _stbl["stsd"]!;

    public Mp4Track(Stream file, Box trak, uint movieScale)
    {
        _file = file;
        Trak = trak;
        var mdia = trak["mdia"]!;
        _stbl = mdia["minf"]!["stbl"]!;
        Scale = BoxHeader.Scale(mdia["mdhd"]!);
        Kind = Encoding.ASCII.GetString(mdia["hdlr"]!.Body.Slice(8, 4).Span);
        Name = trak["udta"] is { } about ? NameIn(about.Body.Span) : "";

        var stsz = _stbl["stsz"]!.Body.Span;
        var same = Box.U32(stsz, 4);
        _size = new uint[Box.U32(stsz, 8)];
        for (var i = 0; i < _size.Length; i++) _size[i] = same != 0 ? same : Box.U32(stsz, 12 + i * 4);

        _duration = new uint[Count];
        _decode = new long[Count];
        _shift = new int[Count];
        _offset = new long[Count];

        long time = 0;
        var n = 0;
        foreach (var (count, delta) in Runs("stts"))
            for (uint i = 0; i < count && n < Count; i++, n++) { _decode[n] = time; _duration[n] = delta; time += delta; }

        n = 0;
        foreach (var (count, shift) in Runs("ctts"))
            for (uint i = 0; i < count && n < Count; i++) _shift[n++] = (int)shift;

        if (_stbl["stss"]?.Body is { } stss)
        {
            _keyframes = [];
            for (var i = 0; i < Box.U32(stss.Span, 4); i++) _keyframes.Add((int)Box.U32(stss.Span, 8 + i * 4) - 1);
        }

        ReadOffsets();

        // An existing edit list says which presentation time the player shows first, and how long it waits.
        if (trak["edts"]?["elst"]?.Body is { } elst)
        {
            var e = elst.Span;
            var long64 = e[0] == 1;
            double wait = 0;
            for (int i = 0, p = 8; i < Box.U32(e, 4); i++, p += long64 ? 20 : 12)
            {
                var length = long64 ? BinaryPrimitives.ReadInt64BigEndian(e[p..]) : Box.U32(e, p);
                var media = long64 ? BinaryPrimitives.ReadInt64BigEndian(e[(p + 8)..]) : (int)Box.U32(e, p + 4);
                if (media >= 0)
                {
                    TimelineOffset = wait - (double)media / Scale;
                    if (length > 0) Shown = wait + (double)length / movieScale;
                    break;
                }
                wait += (double)length / movieScale;
            }
        }
    }

    private List<(uint Count, uint Value)> Runs(string type)
    {
        var list = new List<(uint, uint)>();
        if (_stbl[type]?.Body is { } body)
            for (var i = 0; i < Box.U32(body.Span, 4); i++) list.Add((Box.U32(body.Span, 8 + i * 8), Box.U32(body.Span, 12 + i * 8)));
        return list;
    }

    private void ReadOffsets()
    {
        var wide = _stbl["co64"] is not null;
        var positions = (_stbl["co64"] ?? _stbl["stco"])!.Body.Span;
        var stsc = _stbl["stsc"]!.Body.Span;
        int chunks = (int)Box.U32(positions, 4), rules = (int)Box.U32(stsc, 4), rule = 0, sample = 0;
        for (var chunk = 0; chunk < chunks; chunk++)
        {
            while (rule + 1 < rules && Box.U32(stsc, 8 + (rule + 1) * 12) <= chunk + 1) rule++;
            var at = wide ? BinaryPrimitives.ReadInt64BigEndian(positions[(8 + chunk * 8)..]) : Box.U32(positions, 8 + chunk * 4);
            for (var i = Box.U32(stsc, 8 + rule * 12 + 4); i > 0 && sample < Count; i--, sample++)
            {
                _offset[sample] = at;
                at += _size[sample];
            }
        }
        if (sample != Count) throw new InvalidDataException("This file's index is incomplete.");
    }

    private static string NameIn(ReadOnlySpan<byte> about)
    {
        for (var p = 0; p + 8 <= about.Length;)
        {
            var size = (int)Math.Min(Box.U32(about, p), int.MaxValue);
            if (size < 8 || size > about.Length - p) break;
            if (about.Slice(p + 4, 4).SequenceEqual("name"u8)) return Encoding.UTF8.GetString(about[(p + 8)..(p + size)]).Trim('\0');
            p += size;
        }
        return "";
    }

    /// <summary>When a sample is shown, in seconds on the player's clock.</summary>
    public double Time(int i) => (double)(_decode[i] + _shift[i]) / Scale + TimelineOffset;
    public double Length(int i) => (double)_duration[i] / Scale;
    public bool IsKey(int i) => _keyframes is null || _keyframes.Contains(i);
    public Mp4Sample Sample(int i) => new(_file, _offset[i], _size[i], _duration[i], _shift[i], IsKey(i));

    /// <summary>A moment on the player's clock, counted in track units from when a sample is decoded.</summary>
    public long UnitsAfter(int sample, double time) => (long)Math.Round((time - TimelineOffset) * Scale) - _decode[sample];
}

/// <summary>A track to write.</summary>
/// <param name="Like">Where the headers and the name come from.</param>
/// <param name="Description">The codec's settings (stsd).</param>
/// <param name="EditStart">The first moment that's shown, in track units from the first sample's decode time. Below zero, the track starts that much later.</param>
internal sealed record Mp4Output(Mp4Track Like, uint Scale, ReadOnlyMemory<byte> Description, IReadOnlyList<Mp4Sample> Samples, long EditStart);

/// <summary>Writes an MP4 with its index at the front, ready for the web.</summary>
internal static class Mp4Writer
{
    private sealed record Chunk(int Track, int First, int Count, double Time, long Bytes)
    {
        public long Offset { get; set; }
    }

    /// <param name="like">For the file's own headers.</param>
    /// <param name="progress">Bytes of picture and sound so far, and in all.</param>
    public static async Task WriteAsync(Stream output, Mp4Source like, IReadOnlyList<Mp4Output> tracks, double seconds, Action<long, long>? progress, CancellationToken cancel)
    {
        // Interleave half-second chunks, so playback never has to jump around the file.
        var perTrack = tracks.Select((t, i) => MakeChunks(i, t, 0.5)).ToList();
        var chunks = perTrack.SelectMany(c => c).OrderBy(c => c.Time).ThenBy(c => tracks[c.Track].Like.IsVideo ? 0 : 1).ToList();
        var mdat = chunks.Sum(c => c.Bytes);
        var wide = mdat > 4_000_000_000;

        byte[] Index()
        {
            var w = new BoxWriter();
            w.Box("moov", () =>
            {
                w.Raw(BoxHeader.WithDuration(like.MovieHeader, (long)Math.Round(seconds * like.MovieScale)));
                for (var i = 0; i < tracks.Count; i++) WriteTrack(w, tracks[i], perTrack[i], seconds, like.MovieScale, wide);
            });
            return w.ToArray();
        }

        // The index's size doesn't depend on the positions in it, so build it once to measure it and
        // again with the real positions.
        long position = like.FileType.Length + Index().Length + 16;
        foreach (var c in chunks) { c.Offset = position; position += c.Bytes; }

        await output.WriteAsync(like.FileType, cancel);
        await output.WriteAsync(Index(), cancel);
        var head = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(head, 1); // 64-bit size follows
        "mdat"u8.CopyTo(head.AsSpan(4));
        BinaryPrimitives.WriteInt64BigEndian(head.AsSpan(8), mdat + 16);
        await output.WriteAsync(head, cancel);

        long written = 0;
        foreach (var c in chunks)
        {
            foreach (var (file, offset, length) in Ranges(tracks[c.Track].Samples, c.First, c.Count))
            {
                file.Position = offset;
                await Mp4.CopyBytes(file, output, length, cancel);
            }
            progress?.Invoke(written += c.Bytes, mdat);
        }
    }

    private static List<Chunk> MakeChunks(int track, Mp4Output t, double seconds)
    {
        var chunks = new List<Chunk>();
        long time = 0;
        for (var i = 0; i < t.Samples.Count;)
        {
            var (first, begin) = (i, time);
            long bytes = 0;
            while (i < t.Samples.Count && (i == first || time - begin < seconds * t.Scale))
            {
                bytes += t.Samples[i].Size;
                time += t.Samples[i++].Duration;
            }
            chunks.Add(new(track, first, i - first, (double)begin / t.Scale, bytes));
        }
        return chunks;
    }

    /// <summary>Where the samples are, with neighbours joined into one read.</summary>
    private static IEnumerable<(Stream File, long Offset, long Length)> Ranges(IReadOnlyList<Mp4Sample> samples, int first, int count)
    {
        var file = samples[first].File;
        long at = samples[first].Offset, length = 0;
        for (var i = first; i < first + count; i++)
        {
            var s = samples[i];
            if (s.File != file || s.Offset != at + length) { yield return (file, at, length); (file, at, length) = (s.File, s.Offset, 0); }
            length += s.Size;
        }
        yield return (file, at, length);
    }

    private static void WriteTrack(BoxWriter w, Mp4Output t, List<Chunk> chunks, double seconds, uint movieScale, bool wide)
    {
        var movieLength = (long)Math.Round(seconds * movieScale);
        var trak = t.Like.Trak;
        var mdia = trak["mdia"]!;

        w.Box("trak", () =>
        {
            w.Raw(BoxHeader.TrackWithDuration(trak["tkhd"]!, movieLength));
            w.Box("edts", () => w.Full("elst", 1, () =>
            {
                var wait = t.EditStart < 0 ? (long)Math.Round((double)-t.EditStart / t.Scale * movieScale) : 0;
                w.U32(wait > 0 ? 2u : 1);
                if (wait > 0)
                {
                    w.I64(wait);
                    w.I64(-1); // nothing yet
                    w.U32(0x00010000);
                }
                w.I64(movieLength - wait);
                w.I64(Math.Max(0, t.EditStart));
                w.U32(0x00010000); // normal speed
            }));
            w.Box("mdia", () =>
            {
                w.Raw(BoxHeader.WithDuration(mdia["mdhd"]!, t.Samples.Sum(s => (long)s.Duration), t.Scale));
                foreach (var c in mdia.Children.Where(c => c.Type is not ("mdhd" or "minf"))) w.Raw(c.All);
                w.Box("minf", () =>
                {
                    foreach (var c in mdia["minf"]!.Children.Where(c => c.Type != "stbl")) w.Raw(c.All);
                    w.Box("stbl", () => WriteTable(w, t, chunks, wide));
                });
            });
            foreach (var c in trak.Children.Where(c => c.Type is "udta")) w.Raw(c.All); // track names
        });
    }

    private static void WriteTable(BoxWriter w, Mp4Output t, List<Chunk> chunks, bool wide)
    {
        var samples = t.Samples;
        w.Raw(t.Description);

        void RunLength(string type, byte version, Func<Mp4Sample, uint> value)
        {
            var runs = new List<(uint Count, uint Value)>();
            foreach (var s in samples)
                if (runs.Count > 0 && runs[^1].Value == value(s)) runs[^1] = (runs[^1].Count + 1, value(s));
                else runs.Add((1, value(s)));
            w.Full(type, version, () =>
            {
                w.U32((uint)runs.Count);
                foreach (var (count, v) in runs) { w.U32(count); w.U32(v); }
            });
        }

        RunLength("stts", 0, s => s.Duration);
        if (samples.Any(s => s.Shift != 0))
            RunLength("ctts", (byte)(samples.Any(s => s.Shift < 0) ? 1 : 0), s => (uint)s.Shift);

        if (!t.Like.AllKeys)
            w.Full("stss", 0, () =>
            {
                var keys = Enumerable.Range(0, samples.Count).Where(i => samples[i].IsKey).ToList();
                w.U32((uint)keys.Count);
                foreach (var k in keys) w.U32((uint)(k + 1));
            });

        w.Full("stsc", 0, () =>
        {
            var rules = new List<(int Chunk, int Count)>();
            for (var c = 0; c < chunks.Count; c++)
                if (rules.Count == 0 || rules[^1].Count != chunks[c].Count) rules.Add((c + 1, chunks[c].Count));
            w.U32((uint)rules.Count);
            foreach (var (chunk, count) in rules) { w.U32((uint)chunk); w.U32((uint)count); w.U32(1); }
        });

        w.Full("stsz", 0, () =>
        {
            w.U32(0);
            w.U32((uint)samples.Count);
            foreach (var s in samples) w.U32(s.Size);
        });

        w.Full(wide ? "co64" : "stco", 0, () =>
        {
            w.U32((uint)chunks.Count);
            foreach (var c in chunks)
                if (wide) w.I64(c.Offset);
                else w.U32((uint)c.Offset);
        });
    }
}

/// <summary>A piece of an MP4's index.</summary>
internal sealed class Box
{
    public static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32BigEndian(s[at..]);

    private static readonly HashSet<string> Containers = ["moov", "trak", "mdia", "minf", "stbl", "edts"];

    public required string Type { get; init; }
    public required ReadOnlyMemory<byte> All { get; init; }
    public required ReadOnlyMemory<byte> Body { get; init; }
    public List<Box> Children { get; } = [];
    public Box? this[string type] => Children.FirstOrDefault(c => c.Type == type);

    public static Box Parse(ReadOnlyMemory<byte> data, int at)
    {
        long size = U32(data.Span, at);
        var header = 8;
        if (size == 1) { size = BinaryPrimitives.ReadInt64BigEndian(data.Span[(at + 8)..]); header = 16; }
        if (size == 0) size = data.Length - at;
        if (size < header || at + size > data.Length) throw new InvalidDataException("This file's index is damaged.");

        var all = data.Slice(at, (int)size);
        var box = new Box { Type = Encoding.ASCII.GetString(all.Span.Slice(4, 4)), All = all, Body = all[header..] };
        if (Containers.Contains(box.Type))
            for (var p = 0; p + 8 <= box.Body.Length;)
            {
                var child = Parse(box.Body, p);
                box.Children.Add(child);
                p += child.All.Length;
            }
        return box;
    }
}

/// <summary>mvhd, mdhd and tkhd hold times as 32 or 64 bits depending on their version byte.</summary>
internal static class BoxHeader
{
    public static uint Scale(Box b) => Box.U32(b.Body.Span, b.Body.Span[0] == 1 ? 20 : 12);

    public static long Duration(Box b) => b.Body.Span[0] == 1 ? BinaryPrimitives.ReadInt64BigEndian(b.Body.Span[24..]) : Box.U32(b.Body.Span, 16);

    public static byte[] WithDuration(Box b, long duration) => Patch(b, b.Body.Span[0] == 1 ? 24 : 16, duration);

    public static byte[] WithDuration(Box b, long duration, uint scale)
    {
        var made = WithDuration(b, duration);
        BinaryPrimitives.WriteUInt32BigEndian(made.AsSpan(made.Length - b.Body.Length + (b.Body.Span[0] == 1 ? 20 : 12)), scale);
        return made;
    }

    public static byte[] TrackWithDuration(Box b, long duration) => Patch(b, b.Body.Span[0] == 1 ? 28 : 20, duration);

    private static byte[] Patch(Box b, int at, long duration)
    {
        var copy = b.All.ToArray();
        var field = copy.AsSpan(copy.Length - b.Body.Length + at);
        if (b.Body.Span[0] == 1) BinaryPrimitives.WriteInt64BigEndian(field, duration);
        else BinaryPrimitives.WriteUInt32BigEndian(field, (uint)Math.Min(duration, uint.MaxValue - 1));
        return copy;
    }
}

internal sealed class BoxWriter
{
    private readonly MemoryStream _out = new();
    public byte[] ToArray() => _out.ToArray();
    public void Raw(ReadOnlyMemory<byte> data) => _out.Write(data.Span);

    public void U32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        _out.Write(b);
    }

    public void I64(long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        _out.Write(b);
    }

    public void Box(string type, Action body)
    {
        var at = _out.Position;
        U32(0);
        _out.Write(Encoding.ASCII.GetBytes(type));
        body();
        var end = _out.Position;
        _out.Position = at;
        U32((uint)(end - at));
        _out.Position = end;
    }

    public void Full(string type, byte version, Action body) => Box(type, () => { U32((uint)version << 24); body(); });
}
