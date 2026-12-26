using System.Security.Cryptography;

namespace BabaClips;

/// <summary>Copies files between drives in a way that can be cut off at any moment without leaving half a clip that looks whole.</summary>
/// <param name="gate">Waits while a game is being captured. Asked before every 4 MB.</param>
internal sealed class SafeCopy(Func<CancellationToken, Task> gate)
{
    public const long KeepFree = 2 * Storage.GB; // so a game that's recording to the same drive isn't cut off
    public const string Partial = ".moving";    // not a video's name, so nothing lists, shares or deletes it

    /// <summary>Copies under another name, compares it with the original, and only then gives it its real name. Never replaces a file.</summary>
    /// <param name="progress">Bytes of this file so far, at most twice a second.</param>
    public async Task CopyAsync(string source, string target, Action<long> progress, CancellationToken cancel)
    {
        var partial = target + Partial;
        try
        {
            await using var input = Open(source);
            byte[] written;
            await using (var output = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, BufferSize = 1,
                Options = FileOptions.Asynchronous, PreallocationSize = input.Length, // a full drive shows right away
            }))
            {
                written = await PassAsync(input, output, progress, cancel);
                output.Flush(flushToDisk: true);
            }
            await using (var check = Open(partial))
            {
                var read = await PassAsync(check, null, null, cancel);
                if (!read.SequenceEqual(written))
                    throw new IOException($"{Path.GetFileName(source)} didn't copy correctly, so the original stays. Check the new drive.");
            }
            File.SetCreationTimeUtc(partial, File.GetCreationTimeUtc(source)); // the date on a shared clip's page
            File.SetLastWriteTimeUtc(partial, File.GetLastWriteTimeUtc(source)); // the date in the list
            File.Move(partial, target, overwrite: false);
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // the drive went away
        }
    }

    public async Task<bool> SameAsync(string a, string b, CancellationToken cancel)
    {
        await using var one = Open(a);
        await using var two = Open(b);
        if (one.Length != two.Length) return false;
        var first = await PassAsync(one, null, null, cancel);
        var second = await PassAsync(two, null, null, cancel);
        return first.SequenceEqual(second);
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>Reads to the end, copying along if there's an output, and returns the SHA-256.</summary>
    private async Task<byte[]> PassAsync(Stream input, Stream? output, Action<long>? progress, CancellationToken cancel)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4 << 20];
        var shown = Environment.TickCount64;
        while (true)
        {
            await gate(cancel);
            var read = await input.ReadAsync(buffer, cancel);
            if (read == 0) return hash.GetHashAndReset();
            hash.AppendData(buffer, 0, read);
            if (output is null) continue;
            await output.WriteAsync(buffer.AsMemory(0, read), cancel);
            if (Environment.TickCount64 - shown < 500) continue;
            shown = Environment.TickCount64;
            progress?.Invoke(input.Position);
        }
    }

    // ---- drives ------------------------------------------------------------

    public static bool OtherDriveTest => Environment.GetEnvironmentVariable("BABACLIPS_TEST_OTHER_DRIVE") is not null;

    public static bool SameDrive(string a, string b) => !OtherDriveTest
        && string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Null for a network folder.</summary>
    public static long? Free(string folder)
    {
        try { return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsInside(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static bool IsFull(IOException ex) => OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 39 or 112 : ex.HResult == 28;
}
