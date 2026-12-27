using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BabaClips;

/// <summary>
/// H.264 copies of H.265 clips, for playing and sharing. Medal saves many clips in H.265. Edge, which shows our window,
/// only plays that with an extension from Microsoft's store, and otherwise plays the sound over a black picture. Many
/// browsers that open a shared link are the same. The clip itself is never changed. A copy is made when it's first
/// needed, and the ones used longest ago make room for new ones.
/// </summary>
internal static class Playable
{
    private const long MostBytes = 5 * Storage.GB;
    private static readonly SemaphoreSlim One = new(1); // a conversion keeps the whole PC busy
    private static readonly ConcurrentDictionary<string, bool> NoPicture = new(); // so a damaged clip isn't tried on every refresh

    private static string Folder => Path.Combine(Settings.DataFolder, "playable");

    /// <summary>Goes by name, size and date, so it's still found after the clips folder moves, and not after the clip changes.</summary>
    private static string FileFor(string clip, string extension)
    {
        var file = new FileInfo(clip);
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{file.Name}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"));
        return Path.Combine(Folder, Convert.ToHexStringLower(key)[..24] + extension);
    }

    /// <summary>The copy, or null if there is none yet.</summary>
    public static string? Find(string clip)
    {
        var copy = FileFor(clip, ".mp4");
        if (!File.Exists(copy)) return null;
        try { File.SetLastWriteTimeUtc(copy, DateTime.UtcNow); } // used now
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return copy;
    }

    /// <param name="progress">0 to 99.</param>
    public static async Task<string> MakeAsync(string clip, Action<int> progress, CancellationToken cancel)
    {
        await One.WaitAsync(cancel);
        try
        {
            if (Find(clip) is { } ready) return ready;
            var copy = FileFor(clip, ".mp4");
            Directory.CreateDirectory(Folder);
            var size = new FileInfo(clip).Length;
            if (SafeCopy.Free(Folder) is { } free && free - SafeCopy.KeepFree < size * 2)
                throw new IOException("There isn't enough room on the drive to make this clip playable.");

            var partial = copy + SafeCopy.Partial;
            try
            {
                // Without the graphics card it's slower, but doesn't depend on a driver.
                if (!await RunAsync("video", clip, partial, "hardware", progress, cancel) && !await RunAsync("video", clip, partial, "software", progress, cancel))
                    throw new IOException("This clip couldn't be made playable.");
                if (Mp4.Read(partial) is not { Hevc: false } made || Mp4.Read(clip) is not { } was || Math.Abs(made.Seconds - was.Seconds) > 1)
                    throw new IOException("This clip couldn't be made playable. It may be damaged.");
                File.Move(partial, copy, overwrite: true);
            }
            finally { Delete(partial); }
            MakeRoom(copy);
            return copy;
        }
        finally { One.Release(); }
    }

    /// <summary>The first frames of a clip, encoded anew for <see cref="Mp4Joiner"/>, which deletes the file. It takes one or two seconds, so it doesn't wait for <see cref="One"/>.</summary>
    public static async Task<string> StartOfAsync(string clip, int frames, int number, int fps, CancellationToken cancel)
    {
        Directory.CreateDirectory(Folder);
        var start = Path.Combine(Folder, $"{Guid.NewGuid():N}{SafeCopy.Partial}");
        try
        {
            if (await RunAsync("start", clip, start, $"{frames},{number},{fps}", _ => { }, cancel)) return start;
            throw new IOException("The start of a clip couldn't be encoded. The clip may be damaged.");
        }
        catch
        {
            Delete(start);
            throw;
        }
    }

    /// <summary>One sound track, mixed from several of a clip's. Whoever asks deletes the file.</summary>
    /// <param name="progress">0 to 99.</param>
    public static async Task<string> MixAsync(string clip, string how, Action<int> progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(Folder);
        var mix = Path.Combine(Folder, $"{Guid.NewGuid():N}{SafeCopy.Partial}");
        try
        {
            if (await RunAsync("mix", clip, mix, how, progress, cancel)) return mix;
            throw new IOException("The sound couldn't be mixed, so nothing was saved. The clip may be damaged, or the drive is full.");
        }
        catch
        {
            Delete(mix);
            throw;
        }
    }

    /// <summary>A picture for the list, which Windows can't make of these clips either. Null if that fails.</summary>
    public static async Task<byte[]?> PictureAsync(string clip)
    {
        var picture = FileFor(clip, ".jpg");
        try
        {
            if (!File.Exists(picture))
            {
                if (NoPicture.ContainsKey(picture)) return null;
                Directory.CreateDirectory(Folder);
                var partial = $"{picture}.{Guid.NewGuid():N}{SafeCopy.Partial}";
                try
                {
                    if (!await RunAsync("picture", clip, partial, "software", _ => { }, CancellationToken.None)) { NoPicture[picture] = true; return null; }
                    File.Move(partial, picture, overwrite: true);
                }
                finally { Delete(partial); }
            }
            return await File.ReadAllBytesAsync(picture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>For a clip that's about to be deleted.</summary>
    public static void Forget(string clip)
    {
        Delete(FileFor(clip, ".mp4"));
        Delete(FileFor(clip, ".jpg"));
    }

    private static async Task<bool> RunAsync(string kind, string clip, string target, string how, Action<int> progress, CancellationToken cancel)
    {
        var info = EngineHost.SelfStartInfo("convert", kind, clip, target, how);
        if (Environment.GetEnvironmentVariable("BABACLIPS_TEST_CONVERTER") is { } test) (info.FileName, _) = (test, info.ArgumentList.Remove(Path.Combine(AppContext.BaseDirectory, "BabaClips.dll")));
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (int.TryParse(e.Data, out var percent)) progress(percent); };
        process.ErrorDataReceived += (_, _) => { }; // FFmpeg's complaints about encoders that aren't there
        process.Start(); // its input stays open. If we go away it closes, and the process stops.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } // finished already
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(cancel); }
        catch (OperationCanceledException)
        {
            process.Kill();
            process.WaitForExit(5000); // so its file can be deleted
            throw;
        }
        return process.ExitCode == 0 && File.Exists(target);
    }

    private static void MakeRoom(string keep)
    {
        var copies = new DirectoryInfo(Folder).GetFiles("*.mp4").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        long total = 0;
        foreach (var copy in copies)
            if ((total += copy.Length) > MostBytes && copy.FullName != keep) Delete(copy.FullName);
        foreach (var rest in new DirectoryInfo(Folder).GetFiles("*" + SafeCopy.Partial).Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))) Delete(rest.FullName);
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // open somewhere. MakeRoom gets it later.
    }
}
