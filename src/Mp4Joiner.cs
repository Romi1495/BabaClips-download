using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace BabaClips;

/// <summary>What has to be the same for clips to fit together, and what tells you why they don't.</summary>
/// <param name="Picture">The settings a decoder needs, or null if the clip can't be combined with any other.</param>
/// <param name="Sound">The same for the mix. Empty if there is no sound.</param>
/// <param name="Problem">Why it can't be combined with any other, or why not with most of these.</param>
internal sealed record ClipFormat(string? Picture, string Sound, int Width, int Height, string? Problem = null);

/// <summary>
/// Puts clips one after another in a new MP4, without re-encoding, apart from the start of a trimmed clip.
///
/// A trim begins with frames you don't see, from the last keyframe on, because the ones you do see build on them. At the
/// front of a file an edit list skips those, but Firefox only follows the first entry of one, so that doesn't work
/// halfway. From the second clip on, the frames up to the next keyframe are therefore encoded anew. H.264 lets one video
/// have several sets of decoder settings, each with a number, and the new frames get a number that's still free.
/// </summary>
internal static class Mp4Joiner
{
    /// <summary>Makes an MP4 of the first frames you see of a clip, with this number for its decoder settings. We delete it.</summary>
    public delegate Task<string> EncodeStart(string clip, int frames, int number, int fps, CancellationToken cancel);

    /// <summary>Goes by the largest group that fits together, and says what's different about the others.</summary>
    public static async Task<ClipFormat[]> CompareAsync(IReadOnlyList<string> paths, CancellationToken cancel)
    {
        var all = new List<ClipFormat>();
        foreach (var path in paths) all.Add(await FormatOfAsync(path, cancel));
        var most = all.Where(f => f.Picture is not null).GroupBy(f => (f.Picture, f.Sound)).MaxBy(g => g.Count())?.First();
        return [.. all.Select(f => f.Problem is not null || most is null || (f.Picture, f.Sound) == (most.Picture, most.Sound) ? f : f with
        {
            Problem = (f.Width, f.Height) != (most.Width, most.Height) ? $"It's {f.Width} × {f.Height}, and the others are {most.Width} × {most.Height}."
                : f.Picture != most.Picture ? "It was recorded with other picture settings than the others."
                : f.Sound == "" ? "It has no sound, and the others do."
                : most.Sound == "" ? "It has sound, and the others don't."
                : "Its sound was recorded in another way than the others'.",
        })];
    }

    private static async Task<ClipFormat> FormatOfAsync(string path, CancellationToken cancel)
    {
        try
        {
            await using var source = await Mp4Source.OpenAsync(path, cancel);
            var clip = new Clip(source);
            var mix = source.Tracks.Find(t => !t.IsVideo);
            return new(clip.Codec.Signature, mix is null ? "" : $"{mix.Scale} {SoundSettings(mix)}", clip.Codec.Width, clip.Codec.Height);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return new(null, "", 0, 0, ex.Message); }
    }

    /// <param name="progress">0 to 100.</param>
    /// <returns>When each clip starts in the new one, in seconds.</returns>
    public static async Task<double[]> JoinAsync(IReadOnlyList<string> paths, string target, EncodeStart encode, Action<int> progress, CancellationToken cancel)
    {
        var tmp = target + ".tmp";
        var open = new List<Mp4Source>(); // the clips, then the starts made for them
        var made = new List<string>();
        async Task<Mp4Source> Open(string path)
        {
            open.Add(await Mp4Source.OpenAsync(path, cancel));
            return open[^1];
        }
        try
        {
            var clips = new List<Clip>();
            foreach (var path in paths) clips.Add(new(await Open(path)));
            var codec = new H264();
            foreach (var clip in clips) codec.Add(clip.Codec);

            // The start of a clip, with frames that don't need the ones you don't see.
            var number = codec.FreeNumber;
            var starts = new Dictionary<Clip, Mp4Track>();
            foreach (var clip in clips.Skip(1).Where(c => c.Start.Length > 0))
            {
                made.Add(await encode(paths[clips.IndexOf(clip)], clip.Start.Length, number, clips[0].Fps, cancel));
                var start = (await Open(made[^1])).Video;
                if (start.Count != clip.Start.Length) throw new InvalidDataException("The start of a clip couldn't be read. It may be damaged.");
                codec.Add(H264.Of(start));
                starts[clip] = start;
            }

            var scale = clips.Select(c => c.Video.Scale).Distinct().Aggregate(1L, (a, b) => a / (long)BigInteger.GreatestCommonDivisor(a, b) * b);
            if (scale > 10_000_000) scale = 90_000; // odd frame times. This is still a tenth of a millisecond exact.
            var begins = new double[clips.Count];
            for (var i = 1; i < clips.Count; i++) begins[i] = begins[i - 1] + Math.Round(clips[i - 1].Seconds * scale) / scale;
            var seconds = begins[^1] + clips[^1].Seconds;

            var tracks = new List<Mp4Output> { JoinPicture(clips, starts, begins, codec, (uint)scale) };
            tracks.AddRange(SoundsIn(clips).Select(sound => JoinSound(clips, sound, begins)));

            var said = -1;
            await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, useAsync: true))
                await Mp4Writer.WriteAsync(output, clips[0].Source, tracks, seconds, (done, all) =>
                {
                    var percent = (int)(done * 100 / Math.Max(1, all));
                    if (percent > said) progress(said = percent);
                }, cancel);
            if (Mp4.Read(tmp) is not { } result || Math.Abs(result.Seconds - seconds) > 0.1) throw new InvalidDataException("The combined clip wasn't written correctly.");
            File.Move(tmp, target, overwrite: false);
            return begins;
        }
        finally
        {
            foreach (var source in open) await source.DisposeAsync();
            foreach (var file in made) File.Delete(file);
            File.Delete(tmp);
        }
    }

    private static Mp4Output JoinPicture(List<Clip> clips, Dictionary<Clip, Mp4Track> starts, double[] begins, H264 codec, uint scale)
    {
        var frames = new List<(Mp4Sample Sample, long Shown)>(); // in the order they're decoded
        foreach (var (clip, begin) in clips.Zip(begins))
        {
            long At(int i) => (long)Math.Round((begin + clip.Video.Time(i) - clip.Begin) * scale);
            if (starts.TryGetValue(clip, out var start))
                frames.AddRange(clip.Start.Select((i, n) => (start.Sample(n), At(i))));
            var first = clip == clips[0] ? clip.FirstNeeded : clip.FirstCopied;
            frames.AddRange(Enumerable.Range(first, Math.Max(0, clip.Stop - first)).Select(i => (clip.Video.Sample(i), At(i))));
        }

        // Frames can build on later ones, so they're decoded in another order than they're shown. Decoding one per frame
        // shown, just far enough ahead that each is there in time, works however many kinds of order are in the clips.
        var shown = frames.Select(f => f.Shown).Order().ToArray();
        var ahead = frames.Select((f, i) => shown[i] - f.Shown).Max();
        var last = Math.Max(1, (long)Math.Round(clips[^1].Video.Length(clips[^1].Stop - 1) * scale));
        var samples = frames.Select((f, i) => f.Sample with
        {
            Duration = (uint)Math.Max(0, i + 1 < shown.Length ? shown[i + 1] - shown[i] : last),
            Shift = (int)(f.Shown - shown[i] + ahead),
        }).ToList();
        return new(clips[0].Video, scale, codec.Describe(clips[0].Video.Description), samples, ahead - shown[0]);
    }

    /// <summary>The mix, and every other track that all clips have. The recorder names them, and not every clip has them in the same place.</summary>
    private static List<Mp4Track[]> SoundsIn(List<Clip> clips)
    {
        var all = clips.Select(c => c.Source.Tracks.Where(t => !t.IsVideo).ToList()).ToList();
        if (all.All(t => t.Count == 0)) return [];
        if (all.Any(t => t.Count == 0)) throw new InvalidDataException("One of these clips has no sound, so it can't be combined with clips that do.");
        static bool Fit(IEnumerable<Mp4Track> tracks) => tracks.Select(t => (t.Scale, SoundSettings(t))).Distinct().Count() == 1;

        var mix = all.Select(t => t[0]).ToArray();
        if (!Fit(mix)) throw new InvalidDataException("The sound of these clips was recorded in different ways, so they can't be combined.");
        var others = all[0].Skip(1).Where(t => t.Name != "")
            .Select(t => all.Select(clip => clip.Skip(1).FirstOrDefault(o => o.Name == t.Name)).OfType<Mp4Track>().ToArray())
            .Where(t => t.Length == clips.Count && Fit(t));
        return [mix, .. others];
    }

    /// <summary>
    /// Whole frames of about 21 ms, each at the time it has in its clip. The one before a join lasts a little longer or
    /// shorter, so the difference never adds up.
    /// </summary>
    private static Mp4Output JoinSound(List<Clip> clips, Mp4Track[] tracks, double[] begins)
    {
        var scale = tracks[0].Scale;
        var frames = new List<(Mp4Sample Sample, long At)>();
        for (var c = 0; c < clips.Count; c++)
        {
            var (clip, track) = (clips[c], tracks[c]);
            var before = c == 0 ? 2 : 0.5; // the first clip can skip the frames before it, and AAC needs one to decode cleanly
            for (var i = 0; i < track.Count; i++)
            {
                var (time, length) = (track.Time(i), track.Length(i));
                if (time < clip.Begin - length * before || time >= clip.End - length / 2) continue;
                var at = (long)Math.Round((begins[c] + time - clip.Begin) * scale);
                if (frames.Count == 0) at = Math.Min(at, 0); // sound that starts late: the first frame lasts longer
                if (frames.Count == 0 || at > frames[^1].At) frames.Add((track.Sample(i), at));
            }
        }
        if (frames.Count == 0) throw new InvalidDataException("The sound of these clips couldn't be read.");
        var samples = frames.Select((f, i) => f.Sample with { Duration = i + 1 < frames.Count ? (uint)(frames[i + 1].At - f.At) : f.Sample.Duration, Shift = 0 }).ToList();
        return new(tracks[0], scale, tracks[0].Description.All, samples, -frames[0].At);
    }

    /// <summary>What a decoder needs to know about AAC sound. The box around it also holds the bitrate, which differs for every file.</summary>
    private static string SoundSettings(Mp4Track track)
    {
        var all = track.Description.All.Span;
        var at = all.IndexOf("esds"u8);
        if (at < 0) return Convert.ToHexString(all); // not AAC, so everything has to be the same
        var body = all[(at + 8)..];
        for (var p = 0; p + 2 < body.Length;)
        {
            var tag = body[p++];
            var length = 0;
            byte b;
            do { b = body[p++]; length = length << 7 | b & 0x7F; } while ((b & 0x80) != 0 && p < body.Length);
            if (tag == 5) return Convert.ToHexString(body.Slice(p, Math.Min(length, body.Length - p)));
            p += tag switch { 3 => 3, 4 => 13, _ => length }; // those two have others inside
        }
        return Convert.ToHexString(all);
    }

    /// <summary>Which frames of a clip you see, and which of them can be copied.</summary>
    private sealed class Clip
    {
        public Mp4Source Source { get; }
        public Mp4Track Video { get; }
        public H264 Codec { get; }
        public int Fps { get; }

        /// <summary>The first and the last moment you see, on the clip's own clock.</summary>
        public double Begin { get; }
        public double End { get; }
        public double Seconds => End - Begin;

        /// <summary>The keyframe that the first frame you see builds on, and the end of the frames that are needed.</summary>
        public int FirstNeeded { get; }
        public int Stop { get; }

        /// <summary>The first keyframe you see, and the frames you see before it, in the order they're shown.</summary>
        public int FirstCopied { get; }
        public int[] Start { get; }

        public Clip(Mp4Source source)
        {
            Source = source;
            Video = source.Video;
            Codec = H264.Of(Video);

            var seen = Enumerable.Range(0, Video.Count)
                .Where(i => Video.Time(i) >= -Mp4Track.Hair && Video.Time(i) < (Video.Shown ?? double.MaxValue) - Mp4Track.Hair).ToArray();
            if (seen.Length == 0) throw new InvalidDataException("There's no video in this file.");
            Begin = seen.Min(Video.Time);
            FirstNeeded = Enumerable.Range(0, seen.MinBy(Video.Time) + 1).Last(i => i == 0 || Video.IsKey(i));
            Stop = seen[^1] + 1;
            // A frame can build on one that's shown after it. Then you see that one too, a frame or two past the end.
            End = Enumerable.Range(FirstNeeded, Stop - FirstNeeded).Max(i => Video.Time(i) + Video.Length(i));

            // Frames after a keyframe can still be shown before it and build on what came earlier. Then it's no place to start.
            FirstCopied = Stop;
            var earliest = double.MaxValue;
            for (var i = Stop - 1; i >= FirstNeeded; i--)
            {
                if (Video.IsKey(i) && Video.Time(i) < earliest && Video.Time(i) >= Begin - Mp4Track.Hair) FirstCopied = i;
                earliest = Math.Min(earliest, Video.Time(i));
            }
            var copied = FirstCopied < Stop ? Video.Time(FirstCopied) : double.MaxValue;
            if (FirstCopied < Stop && !Codec.IsFreshStart(Video.Sample(FirstCopied)))
                throw new InvalidDataException("Its picture is stored in a way that can't be combined.");
            Start = [.. seen.Where(i => i < FirstCopied && Video.Time(i) < copied).OrderBy(Video.Time)];

            var usual = Enumerable.Range(0, Video.Count).Select(Video.Length).Order().ElementAt(Video.Count / 2);
            Fps = usual > 0 ? Math.Clamp((int)Math.Round(1 / usual), 1, 1000) : 60;
        }
    }

    /// <summary>The settings H.264 decoders need, as in the avcC box: numbered ones for the video (SPS) and for the pictures (PPS).</summary>
    private sealed class H264
    {
        private readonly SortedDictionary<int, byte[]> _video = [], _picture = [];
        private byte[] _head = []; // the avcC box up to the settings
        private byte[] _tail = []; // and after them

        public int Width { get; private init; }
        public int Height { get; private init; }

        /// <summary>The same for clips that fit together. Settings added when a clip was combined earlier don't count.</summary>
        public string Signature => $"{Convert.ToHexString(_video.First().Value)} {Convert.ToHexString(_picture.First().Value)}";

        public int FreeNumber => Enumerable.Range(1, 30).FirstOrDefault(n => !_video.ContainsKey(n) && !_picture.ContainsKey(n)) is > 0 and var free ? free
            : throw new InvalidDataException("These clips have been combined too many times.");

        public static H264 Of(Mp4Track track)
        {
            var all = track.Description.All;
            var kind = Box.U32(all.Span, 12) == 1 ? Encoding.ASCII.GetString(all.Span.Slice(20, 4)) : "";
            if (kind is "hvc1" or "hev1") throw new InvalidDataException("It's in H.265.");
            if (kind != "avc1" || Parts(all).Find(p => p.Type == "avcC") is not { } box) throw new InvalidDataException("It isn't in H.264.");
            var data = box.Body.Span;
            var made = new H264
            {
                Width = BinaryPrimitives.ReadUInt16BigEndian(all.Span[48..]), Height = BinaryPrimitives.ReadUInt16BigEndian(all.Span[50..]),
                _head = data[..5].ToArray(),
            };
            var p = 5;
            void Read(ReadOnlySpan<byte> data, int count, SortedDictionary<int, byte[]> into, int numberAt)
            {
                for (; count > 0; count--)
                {
                    int length = BinaryPrimitives.ReadUInt16BigEndian(data[p..]);
                    var one = data.Slice(p + 2, length).ToArray();
                    into[NumberIn(one, numberAt)] = one;
                    p += 2 + length;
                }
            }
            Read(data, data[p++] & 31, made._video, 4); // after its type, profile and level
            Read(data, data[p++], made._picture, 1);
            made._tail = data[p..].ToArray();
            if (made._video.Count == 0 || made._picture.Count == 0) throw new InvalidDataException("This file is damaged.");
            return made;
        }

        /// <summary>
        /// Whether a decoder forgets everything before this keyframe (IDR). After one that isn't, frames can still count
        /// from an earlier one, which isn't there anymore when another clip comes before it. OBS doesn't make those.
        /// </summary>
        public bool IsFreshStart(Mp4Sample frame)
        {
            var width = (_head[4] & 3) + 1; // of the length in front of each piece of the frame
            Span<byte> piece = stackalloc byte[5];
            for (long at = 0; at + width < frame.Size;)
            {
                frame.File.Position = frame.Offset + at;
                frame.File.ReadExactly(piece[..(width + 1)]);
                long length = 0;
                foreach (var b in piece[..width]) length = length << 8 | b;
                if ((piece[width] & 31) is 1 or 5) return (piece[width] & 31) == 5; // the first piece of picture
                at += width + length;
            }
            return false;
        }

        /// <summary>The boxes in the video's description, after its fixed part.</summary>
        private static List<Box> Parts(ReadOnlyMemory<byte> description)
        {
            var list = new List<Box>();
            for (var p = 16 + 86; p + 8 <= description.Length; p += list[^1].All.Length) list.Add(Box.Parse(description, p));
            return list;
        }

        public void Add(H264 other)
        {
            if (_head.Length > 0 && _head[4] != other._head[4]) throw new InvalidDataException("These clips were stored in different ways, so they can't be combined.");
            foreach (var (mine, theirs) in new[] { (_video, other._video), (_picture, other._picture) })
                foreach (var (number, settings) in theirs)
                    if (!mine.TryAdd(number, settings) && !mine[number].AsSpan().SequenceEqual(settings))
                        throw new InvalidDataException("These clips were recorded with different settings, so they can't be combined.");
            var level = Math.Max(_head.ElementAtOrDefault(3), other._head[3]);
            if (_head.Length == 0 || other._head[1] > _head[1]) (_head, _tail) = ([.. other._head], other._tail); // the profile that can do more
            _head[3] = level;
        }

        /// <summary>The description of the first clip, with the settings of all of them.</summary>
        public byte[] Describe(Box first)
        {
            var w = new BoxWriter();
            void Settings(SortedDictionary<int, byte[]> all)
            {
                foreach (var one in all.Values)
                {
                    w.Raw(new[] { (byte)(one.Length >> 8), (byte)one.Length });
                    w.Raw(one);
                }
            }
            w.Full("stsd", 0, () =>
            {
                w.U32(1);
                w.Box("avc1", () =>
                {
                    w.Raw(first.All.Slice(24, 78));
                    w.Box("avcC", () =>
                    {
                        w.Raw(_head);
                        w.Raw(new[] { (byte)(0xE0 | _video.Count) });
                        Settings(_video);
                        w.Raw(new[] { (byte)_picture.Count });
                        Settings(_picture);
                        w.Raw(_tail);
                    });
                    foreach (var part in Parts(first.All).Where(p => p.Type is not ("avcC" or "btrt"))) w.Raw(part.All); // btrt is the first clip's bitrate
                });
            });
            return w.ToArray();
        }

        /// <summary>The number is stored with as many zeros in front as it has bits after its first one.</summary>
        private static int NumberIn(byte[] settings, int at)
        {
            var bit = at * 8;
            int Next() => bit / 8 < settings.Length ? settings[bit / 8] >> 7 - bit++ % 8 & 1 : throw new InvalidDataException("This file is damaged.");
            var zeros = 0;
            while (Next() == 0) zeros++;
            var value = 1;
            for (var i = 0; i < zeros; i++) value = value << 1 | Next();
            return value - 1;
        }
    }
}
