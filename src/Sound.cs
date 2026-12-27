using System.Globalization;
using System.Text;

namespace BabaClips;

/// <summary>
/// The sounds of a clip, each at its own level. The recorder keeps a finished mix and every source in a track of its own.
/// The page plays the sources while you move the sliders, and <see cref="Converter"/> makes the new mix when you save.
/// </summary>
internal static class Sound
{
    /// <summary>Up to twice as loud, about 6 dB.</summary>
    public const double Loudest = 2;

    private const double Piece = 5; // seconds that the page asks for at a time

    // ---- the limiter -------------------------------------------------------

    /// <summary>
    /// Leaves sound alone up to 90% of what a file can hold, and bends what's louder so it never goes past 100%. It only
    /// looks at one sample at a time, so the page (<c>limit</c> in app.js) can do exactly the same. Change both together.
    /// </summary>
    public static float Limit(float x)
    {
        var loud = Math.Abs(x);
        return loud <= .9f ? x : MathF.CopySign(.9f + .1f * MathF.Tanh((loud - .9f) / .1f), x);
    }

    // ---- what the converter is told -----------------------------------------

    /// <summary>The part of the clip in seconds, then the number of each sound track that's used and its level.</summary>
    public static string Describe(double start, double end, IEnumerable<KeyValuePair<int, double>> levels) =>
        string.Join(',', [Text(start), Text(end), .. levels.Select(l => $"{l.Key}={Text(l.Value)}")]);

    public static (double Start, double End, Dictionary<int, float> Levels) Parse(string how)
    {
        var parts = how.Split(',');
        return (Number(parts[0]), Number(parts[1]), parts[2..].Select(p => p.Split('=')).ToDictionary(p => int.Parse(p[0]), p => (float)Number(p[1])));
    }

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    /// <summary>Checks what the page asks for, and goes from names to track numbers.</summary>
    /// <returns>Without the silent ones. If all are silent, one stays, so the copy still has a sound track.</returns>
    public static Dictionary<int, double> LevelsFor(string clip, Dictionary<string, double> levels)
    {
        var sounds = Mp4.Read(clip)?.Sounds ?? [];
        var found = levels.ToDictionary(l => l.Key.Length > 0 ? Array.IndexOf(sounds, l.Key) : -1, l => l.Value);
        if (found.Count == 0 || found.ContainsKey(-1) || found.Values.Any(level => level is not (>= 0 and <= Loudest)))
            throw new InvalidDataException("This clip doesn't have those sounds.");
        var heard = found.Where(l => l.Value > 0).ToDictionary();
        return heard.Count > 0 ? heard : found.Take(1).ToDictionary();
    }

    // ---- what the page plays -------------------------------------------------

    /// <summary>Where the frames of one sound track are. A few MB for an hour, so the page can ask for piece after piece without the whole index being read again.</summary>
    private sealed record Track(string Path, DateTime Modified, string Name, double[] Times, long[] Offsets, uint[] Sizes, byte[] Header);

    private static Track[] _known = []; // of the clip in the player

    /// <summary>About 5 seconds of a track as an AAC stream, from the frame before the moment asked for, because AAC needs that one to decode cleanly.</summary>
    /// <returns>The sound and when it starts, in seconds, or null past the end.</returns>
    public static async Task<(byte[] Data, double Start)?> PieceAsync(string clip, string name, double from, CancellationToken cancel)
    {
        var track = await TrackAsync(clip, name, cancel);
        var first = Array.BinarySearch(track.Times, from + Mp4Track.Hair);
        first = Math.Max(0, (first < 0 ? ~first - 1 : first) - 1);
        var stop = first;
        while (stop < track.Times.Length && track.Times[stop] < from + Piece) stop++;
        if (stop == first || track.Times[^1] + .1 < from) return null;

        await using var file = new FileStream(clip, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
        using var data = new MemoryStream();
        for (var i = first; i < stop; i++)
        {
            var frame = new byte[7 + track.Sizes[i]];
            track.Header.CopyTo(frame, 0);
            frame[3] |= (byte)(frame.Length >> 11);
            frame[4] = (byte)(frame.Length >> 3);
            frame[5] = (byte)(frame.Length << 5 | 0x1F);
            file.Position = track.Offsets[i];
            await file.ReadExactlyAsync(frame.AsMemory(7), cancel);
            data.Write(frame);
        }
        return (data.ToArray(), track.Times[first]);
    }

    /// <summary>For when another clip is in the player.</summary>
    public static void Forget() => _known = [];

    private static async Task<Track> TrackAsync(string clip, string name, CancellationToken cancel)
    {
        var modified = File.GetLastWriteTimeUtc(clip);
        if (_known.FirstOrDefault(t => t.Path == clip && t.Modified == modified && t.Name == name) is { } known) return known;
        await using var source = await Mp4Source.OpenAsync(clip, cancel);
        Track[] all = [.. source.Tracks.Where(t => !t.IsVideo && t.Name.Length > 0).Select(t =>
        {
            var samples = Enumerable.Range(0, t.Count).Select(t.Sample).ToArray();
            return new Track(clip, modified, t.Name, [.. Enumerable.Range(0, t.Count).Select(t.Time)], [.. samples.Select(s => s.Offset)], [.. samples.Select(s => s.Size)], Header(t));
        })];
        _known = all;
        return all.FirstOrDefault(t => t.Name == name) ?? throw new InvalidDataException("This clip doesn't have that sound.");
    }

    /// <summary>The start of an ADTS header, which goes in front of each frame of an AAC stream. The length is filled in per frame.</summary>
    private static byte[] Header(Mp4Track track)
    {
        // esds, then descriptors in each other: 3 (stream), 4 (decoder), 5 (the codec's own settings).
        var all = track.Description.All.Span;
        var at = all.IndexOf("esds"u8);
        if (at < 0) throw new InvalidDataException("This kind of sound can't be adjusted.");
        at += 8;
        while (at < all.Length)
        {
            var tag = all[at++];
            while ((all[at++] & 0x80) != 0) { } // its length
            if (tag == 5) break;
            at += tag switch { 3 => 3, 4 => 13, _ => all.Length };
        }
        if (at + 2 > all.Length) throw new InvalidDataException("This kind of sound can't be adjusted.");
        int kind = all[at] >> 3, rate = (all[at] & 7) << 1 | all[at + 1] >> 7, channels = all[at + 1] >> 3 & 15;
        if (kind != 2 || rate > 12) throw new InvalidDataException("This kind of sound can't be adjusted.");
        return [0xFF, 0xF1, (byte)((kind - 1) << 6 | rate << 2 | channels >> 2), (byte)((channels & 3) << 6), 0, 0, 0xFC];
    }
}
