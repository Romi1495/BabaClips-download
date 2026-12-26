using System.Buffers.Binary;
using System.Text;

namespace BabaClips;

/// <summary>
/// Cuts a piece out of an MP4 without re-encoding, so it takes a moment and loses no quality.
///
/// Video can only be decoded from a keyframe, and OBS writes one every second. The cut therefore
/// starts copying at the keyframe before the chosen frame, and an edit list tells players to begin
/// at the frame itself. The result plays from exactly the right frame, and its index is at the
/// front, ready for the web.
/// </summary>
public static class Mp4Cutter
{
    /// <summary>Writes [start, end) in seconds to <paramref name="target"/>.</summary>
    public static async Task CutAsync(string source, string target, double start, double end, CancellationToken cancel)
    {
        var tmp = target + ".tmp";
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true))
            await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, useAsync: true))
                await CutAsync(input, output, start, end, cancel);
            File.Move(tmp, target, overwrite: false);
        }
        finally { File.Delete(tmp); }
    }

    private static async Task CutAsync(Stream input, Stream output, double start, double end, CancellationToken cancel)
    {
        var boxes = Mp4.TopLevel(input);
        if (boxes.Count == 0) throw new InvalidDataException("This file is damaged, so it can't be trimmed.");
        if (boxes.Any(b => b.Type == "moof") || !boxes.Any(b => b.Type == "moov"))
            throw new InvalidDataException("This recording wasn't finished properly, so it can't be trimmed.");

        var ftyp = await Read(input, boxes[0].Start, boxes[0].Size, cancel);
        var (_, moovStart, moovSize) = boxes.First(b => b.Type == "moov");
        var moov = Box.Parse(await Read(input, moovStart, moovSize, cancel), 0);

        var movieScale = Header.Scale(moov["mvhd"]!);
        var tracks = moov.Children.Where(c => c.Type == "trak").Select(t => new Track(t, movieScale))
            .Where(t => t.Kind is "vide" or "soun" && t.Count > 0).ToList();
        var video = tracks.FirstOrDefault(t => t.Kind == "vide") ?? throw new InvalidDataException("There's no video in this file.");

        // Snap to real frames, then cut every track to the same two moments.
        (start, end) = video.SnapToFrames(start, end);
        if (end <= start) throw new InvalidDataException("The trimmed part is empty.");
        foreach (var t in tracks) t.Select(start, end);
        tracks.RemoveAll(t => t.Selected == 0);

        // Interleave half-second chunks, so playback never has to jump around the file.
        var chunks = tracks.SelectMany(t => t.MakeChunks(0.5)).OrderBy(c => c.Time).ThenBy(c => c.Track.Kind == "vide" ? 0 : 1).ToList();
        var mdat = chunks.Sum(c => c.Bytes);
        var wide = mdat > 4_000_000_000;

        byte[] Index()
        {
            var w = new BoxWriter();
            w.Box("moov", () =>
            {
                w.Raw(Header.WithDuration(moov["mvhd"]!, (long)Math.Round((end - start) * movieScale)));
                foreach (var t in tracks) t.Write(w, end - start, movieScale, wide);
            });
            return w.ToArray();
        }

        // The index's size doesn't depend on the positions in it, so build it once to measure it and
        // again with the real positions.
        long position = ftyp.Length + Index().Length + 16;
        foreach (var c in chunks) { c.NewOffset = position; position += c.Bytes; }

        await output.WriteAsync(ftyp, cancel);
        await output.WriteAsync(Index(), cancel);
        var head = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(head, 1); // 64-bit size follows
        "mdat"u8.CopyTo(head.AsSpan(4));
        BinaryPrimitives.WriteInt64BigEndian(head.AsSpan(8), mdat + 16);
        await output.WriteAsync(head, cancel);

        foreach (var c in chunks)
            foreach (var (offset, length) in c.Track.SourceRanges(c.First, c.Count))
            {
                input.Position = offset;
                await Mp4.CopyBytes(input, output, length, cancel);
            }
    }

    private static async Task<byte[]> Read(Stream s, long start, long size, CancellationToken cancel)
    {
        if (size > 512 << 20) throw new InvalidDataException("This file's index is too large.");
        var data = new byte[size];
        s.Position = start;
        await s.ReadExactlyAsync(data, cancel);
        return data;
    }

    // ---- one track -------------------------------------------------------

    private sealed class Chunk(Track track, int first, int count, double time, long bytes)
    {
        public Track Track => track;
        public int First => first;
        public int Count => count;
        public double Time => time;
        public long Bytes => bytes;
        public long NewOffset;
    }

    private sealed class Track
    {
        private readonly Box _trak, _mdia, _stbl;
        private readonly uint _scale;
        private readonly long[] _decode;  // when each sample is decoded, in track units
        private readonly int[] _shift;    // decode time + shift = presentation time
        private readonly uint[] _size, _duration;
        private readonly long[] _offset;
        private readonly HashSet<int>? _keyframes; // null means every sample is one
        private readonly double _timelineOffset;   // presentation time + this = seconds on the player's clock

        private int _first;
        private long _editStart;
        private List<Chunk> _chunks = [];

        public string Kind { get; }
        public int Count => _size.Length;
        public int Selected { get; private set; }

        public Track(Box trak, uint movieScale)
        {
            _trak = trak;
            _mdia = trak["mdia"]!;
            _stbl = _mdia["minf"]!["stbl"]!;
            _scale = Header.Scale(_mdia["mdhd"]!);
            Kind = Encoding.ASCII.GetString(_mdia["hdlr"]!.Body.Slice(8, 4).Span);

            var stsz = _stbl["stsz"]!.Body.Span;
            var same = U32(stsz, 4);
            _size = new uint[U32(stsz, 8)];
            for (var i = 0; i < _size.Length; i++) _size[i] = same != 0 ? same : U32(stsz, 12 + i * 4);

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
                for (var i = 0; i < U32(stss.Span, 4); i++) _keyframes.Add((int)U32(stss.Span, 8 + i * 4) - 1);
            }

            ReadOffsets();

            // An existing edit list says which presentation time the player shows first, and how long it waits.
            if (_trak["edts"]?["elst"]?.Body is { } elst)
            {
                var e = elst.Span;
                var long64 = e[0] == 1;
                double wait = 0;
                for (int i = 0, p = 8; i < U32(e, 4); i++, p += long64 ? 20 : 12)
                {
                    var length = long64 ? BinaryPrimitives.ReadInt64BigEndian(e[p..]) : U32(e, p);
                    var media = long64 ? BinaryPrimitives.ReadInt64BigEndian(e[(p + 8)..]) : (int)U32(e, p + 4);
                    if (media >= 0) { _timelineOffset = wait - (double)media / _scale; break; }
                    wait += (double)length / movieScale;
                }
            }
        }

        private List<(uint Count, uint Value)> Runs(string type)
        {
            var list = new List<(uint, uint)>();
            if (_stbl[type]?.Body is { } body)
                for (var i = 0; i < U32(body.Span, 4); i++) list.Add((U32(body.Span, 8 + i * 8), U32(body.Span, 12 + i * 8)));
            return list;
        }

        private void ReadOffsets()
        {
            var wide = _stbl["co64"] is not null;
            var positions = (_stbl["co64"] ?? _stbl["stco"])!.Body.Span;
            var stsc = _stbl["stsc"]!.Body.Span;
            int chunks = (int)U32(positions, 4), rules = (int)U32(stsc, 4), rule = 0, sample = 0;
            for (var chunk = 0; chunk < chunks; chunk++)
            {
                while (rule + 1 < rules && U32(stsc, 8 + (rule + 1) * 12) <= chunk + 1) rule++;
                var at = wide ? BinaryPrimitives.ReadInt64BigEndian(positions[(8 + chunk * 8)..]) : U32(positions, 8 + chunk * 4);
                for (var i = U32(stsc, 8 + rule * 12 + 4); i > 0 && sample < Count; i--, sample++)
                {
                    _offset[sample] = at;
                    at += _size[sample];
                }
            }
            if (sample != Count) throw new InvalidDataException("This file's index is incomplete, so it can't be trimmed.");
        }

        private double Time(int i) => (double)(_decode[i] + _shift[i]) / _scale + _timelineOffset;

        private const double Hair = 0.0005; // half a millisecond, for rounding

        public (double Start, double End) SnapToFrames(double start, double end)
        {
            double from = double.MaxValue, first = double.MaxValue, to = double.MaxValue, last = 0;
            for (var i = 0; i < Count; i++)
            {
                var t = Time(i);
                first = Math.Min(first, Math.Max(t, 0));
                last = Math.Max(last, t + (double)_duration[i] / _scale);
                if (t <= start + Hair && (from == double.MaxValue || t > from)) from = t;
                if (t >= end - Hair && t < to) to = t;
            }
            return (from == double.MaxValue ? first : Math.Max(from, 0), Math.Min(to, last));
        }

        public void Select(double start, double end)
        {
            int first = 0, stop = 0;
            for (var i = 0; i < Count; i++)
            {
                var t = Time(i);
                if (t <= start + Hair && (_keyframes is null || _keyframes.Contains(i))) first = i;
                if (t < end - Hair) stop = i + 1;
            }
            if (Kind == "soun" && first > 0) first--; // AAC needs the frame before to decode cleanly
            _first = first;
            Selected = Math.Max(0, stop - first);
            if (Selected > 0)
                _editStart = Math.Max(0, (long)Math.Round((start - _timelineOffset) * _scale) - _decode[first]);
        }

        public List<Chunk> MakeChunks(double seconds)
        {
            _chunks = [];
            for (int i = _first, stop = _first + Selected; i < stop;)
            {
                var begin = i;
                long bytes = 0;
                while (i < stop && (i == begin || _decode[i] - _decode[begin] < seconds * _scale)) bytes += _size[i++];
                _chunks.Add(new Chunk(this, begin, i - begin, (double)(_decode[begin] - _decode[_first]) / _scale, bytes));
            }
            return _chunks;
        }

        /// <summary>Where the samples are in the source, with neighbours joined into one read.</summary>
        public IEnumerable<(long Offset, long Length)> SourceRanges(int first, int count)
        {
            long at = _offset[first], length = 0;
            for (var i = first; i < first + count; i++)
            {
                if (_offset[i] != at + length) { yield return (at, length); at = _offset[i]; length = 0; }
                length += _size[i];
            }
            yield return (at, length);
        }

        public void Write(BoxWriter w, double seconds, uint movieScale, bool wide)
        {
            var movieLength = (long)Math.Round(seconds * movieScale);
            var samples = Enumerable.Range(_first, Selected).ToArray();

            w.Box("trak", () =>
            {
                w.Raw(Header.TrackWithDuration(_trak["tkhd"]!, movieLength));
                w.Box("edts", () => w.Full("elst", 1, () =>
                {
                    w.U32(1);
                    w.I64(movieLength);
                    w.I64(_editStart);
                    w.U32(0x00010000); // normal speed
                }));
                w.Box("mdia", () =>
                {
                    w.Raw(Header.WithDuration(_mdia["mdhd"]!, samples.Sum(i => (long)_duration[i])));
                    foreach (var c in _mdia.Children.Where(c => c.Type is not ("mdhd" or "minf"))) w.Raw(c.All);
                    w.Box("minf", () =>
                    {
                        foreach (var c in _mdia["minf"]!.Children.Where(c => c.Type != "stbl")) w.Raw(c.All);
                        w.Box("stbl", () => WriteTable(w, samples, wide));
                    });
                });
                foreach (var c in _trak.Children.Where(c => c.Type is "udta")) w.Raw(c.All); // track names
            });
        }

        private void WriteTable(BoxWriter w, int[] samples, bool wide)
        {
            w.Raw(_stbl["stsd"]!.All); // codec settings, unchanged

            void RunLength(string type, byte version, Func<int, uint> value)
            {
                var runs = new List<(uint Count, uint Value)>();
                foreach (var i in samples)
                    if (runs.Count > 0 && runs[^1].Value == value(i)) runs[^1] = (runs[^1].Count + 1, value(i));
                    else runs.Add((1, value(i)));
                w.Full(type, version, () =>
                {
                    w.U32((uint)runs.Count);
                    foreach (var (count, v) in runs) { w.U32(count); w.U32(v); }
                });
            }

            RunLength("stts", 0, i => _duration[i]);
            if (samples.Any(i => _shift[i] != 0))
                RunLength("ctts", (byte)(samples.Any(i => _shift[i] < 0) ? 1 : 0), i => (uint)_shift[i]);

            if (_keyframes is not null)
                w.Full("stss", 0, () =>
                {
                    var keys = samples.Where(_keyframes.Contains).ToList();
                    w.U32((uint)keys.Count);
                    foreach (var k in keys) w.U32((uint)(k - _first + 1));
                });

            w.Full("stsc", 0, () =>
            {
                var rules = new List<(int Chunk, int Count)>();
                for (var c = 0; c < _chunks.Count; c++)
                    if (rules.Count == 0 || rules[^1].Count != _chunks[c].Count) rules.Add((c + 1, _chunks[c].Count));
                w.U32((uint)rules.Count);
                foreach (var (chunk, count) in rules) { w.U32((uint)chunk); w.U32((uint)count); w.U32(1); }
            });

            w.Full("stsz", 0, () =>
            {
                w.U32(0);
                w.U32((uint)samples.Length);
                foreach (var i in samples) w.U32(_size[i]);
            });

            w.Full(wide ? "co64" : "stco", 0, () =>
            {
                w.U32((uint)_chunks.Count);
                foreach (var c in _chunks)
                    if (wide) w.I64(c.NewOffset);
                    else w.U32((uint)c.NewOffset);
            });
        }
    }

    // ---- boxes -----------------------------------------------------------

    private static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32BigEndian(s[at..]);

    private sealed class Box
    {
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
            if (size < header || at + size > data.Length) throw new InvalidDataException("This file's index is damaged, so it can't be trimmed.");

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
    private static class Header
    {
        public static uint Scale(Box b) => U32(b.Body.Span, b.Body.Span[0] == 1 ? 20 : 12);

        public static byte[] WithDuration(Box b, long duration) => Patch(b, b.Body.Span[0] == 1 ? 24 : 16, duration);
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

    private sealed class BoxWriter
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
}
