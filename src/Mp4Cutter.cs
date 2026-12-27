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
    /// <summary>Makes the sound for exactly this part of the clip, as an MP4 with one track. We delete it.</summary>
    public delegate Task<string> MakeSound(double start, double end);

    /// <summary>Writes [start, end) in seconds to <paramref name="target"/>.</summary>
    /// <param name="mix">For another sound than the clip's own tracks. It takes the place of all of them.</param>
    public static async Task CutAsync(string source, string target, double start, double end, CancellationToken cancel, MakeSound? mix = null)
    {
        var tmp = target + ".tmp";
        string? made = null;
        try
        {
            await using (var input = await Mp4Source.OpenAsync(source, cancel))
            {
                // Snap to real frames, then cut every track to the same two moments.
                (start, end) = SnapToFrames(input.Video, start, end);
                if (end <= start) throw new InvalidDataException("The trimmed part is empty.");
                await using var sound = mix is null ? null : await Mp4Source.OpenAsync(made = await mix(start, end), cancel);
                var tracks = input.Tracks.Where(t => sound is null || t.IsVideo).Select(t => Cut(t, start, end)).OfType<Mp4Output>().ToList();
                if (sound is not null) tracks.Add(InPlaceOf(input.Tracks.First(t => !t.IsVideo), sound.Tracks[0]));
                await using var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17, useAsync: true);
                await Mp4Writer.WriteAsync(output, input, tracks, end - start, null, cancel);
            }
            File.Move(tmp, target, overwrite: false);
        }
        finally
        {
            File.Delete(tmp);
            if (made is not null) File.Delete(made);
        }
    }

    /// <summary>
    /// Writes the whole clip with only its first sound track, the mix. What the other tracks hold isn't anywhere in the
    /// new file, so nobody you share it with can take your microphone out of it.
    /// </summary>
    public static async Task CopyWithMixAsync(string source, Stream output, CancellationToken cancel)
    {
        await using var input = await Mp4Source.OpenAsync(source, cancel);
        var seconds = (double)BoxHeader.Duration(input.MovieHeader) / input.MovieScale;
        Mp4Track[] tracks = [input.Video, .. input.Tracks.Where(t => !t.IsVideo).Take(1)];
        await Mp4Writer.WriteAsync(output, input,
            [.. tracks.Select(t => new Mp4Output(t, t.Scale, t.Description.All, [.. Enumerable.Range(0, t.Count).Select(t.Sample)], t.UnitsAfter(0, 0)))], seconds, null, cancel);
    }

    /// <summary>The new sound, with the headers of the old one, so it keeps its number and name in the file.</summary>
    private static Mp4Output InPlaceOf(Mp4Track old, Mp4Track made) =>
        new(old, made.Scale, made.Description.All, [.. Enumerable.Range(0, made.Count).Select(made.Sample)], Math.Max(0, made.UnitsAfter(0, 0)));

    private static (double Start, double End) SnapToFrames(Mp4Track video, double start, double end)
    {
        double from = double.MaxValue, first = double.MaxValue, to = double.MaxValue, last = 0;
        for (var i = 0; i < video.Count; i++)
        {
            var t = video.Time(i);
            first = Math.Min(first, Math.Max(t, 0));
            last = Math.Max(last, t + video.Length(i));
            if (t <= start + Mp4Track.Hair && (from == double.MaxValue || t > from)) from = t;
            if (t >= end - Mp4Track.Hair && t < to) to = t;
        }
        return (from == double.MaxValue ? first : Math.Max(from, 0), Math.Min(to, last));
    }

    /// <returns>Null if the track has nothing in that part.</returns>
    private static Mp4Output? Cut(Mp4Track track, double start, double end)
    {
        int first = 0, stop = 0;
        for (var i = 0; i < track.Count; i++)
        {
            var t = track.Time(i);
            if (t <= start + Mp4Track.Hair && track.IsKey(i)) first = i;
            if (t < end - Mp4Track.Hair) stop = i + 1;
        }
        if (!track.IsVideo && first > 0) first--; // AAC needs the frame before to decode cleanly
        if (stop <= first) return null;
        return new(track, track.Scale, track.Description.All, [.. Enumerable.Range(first, stop - first).Select(track.Sample)], Math.Max(0, track.UnitsAfter(first, start)));
    }
}
