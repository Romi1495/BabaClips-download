using System.Runtime.InteropServices;

namespace BabaClips;

/// <param name="State">"moving", "waiting" for a game to end, or "stuck" until you try again.</param>
internal sealed record MoveProgress(string State, string From, int Done, int Total, long Bytes, long TotalBytes, string? Problem = null);

/// <summary>
/// Moves clips to a new clips folder. The old folders are in settings.json until they're empty, so a
/// move that was cut off carries on the next time the clip window opens.
///
/// A clip is never without a complete copy. On the same drive Windows only changes its address. Between
/// drives it's copied under another name, compared with the original, given its real name, and only
/// then is the original deleted. Existing files are never replaced.
/// </summary>
/// <param name="state">What the tray says is being captured: "idle", "ready", "recording" and so on.</param>
/// <param name="report">Told about every step, and null when there's nothing left to move.</param>
internal sealed class ClipMover(Func<string> state, Action<MoveProgress?> report)
{
    private enum Outcome { Moved, InUse, NoRoom, NameTaken }

    private volatile TaskCompletionSource _news = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MoveProgress _now = new("moving", "", 0, 0, 0, 0);

    /// <summary>Something changed that a waiting move may have been waiting for.</summary>
    public void Wake() => Interlocked.Exchange(ref _news, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    // ---- what to move ----------------------------------------------------

    /// <summary>
    /// The newest first. In a folder that holds other things too, which only a hand-edited setting can
    /// lead to, only files with the names BabaClips gives.
    /// </summary>
    public static List<FileInfo> Files(string from, string to)
    {
        if (!Directory.Exists(from)) return [];
        var all = Storage.FolderFor(from).Equals(Path.GetFullPath(from), StringComparison.OrdinalIgnoreCase);
        var skip = SafeCopy.IsInside(to, from) ? to : null; // the new folder may be in the old one
        return new DirectoryInfo(from).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => f.Extension.ToLowerInvariant() is ".mp4" or ".mkv" && (all || Storage.IsOurs(f.Name)) && (skip is null || !SafeCopy.IsInside(f.FullName, skip)))
            .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
    }

    /// <summary>False only if we know the files don't fit.</summary>
    public static bool Fits(string from, string to, long bytes) => SafeCopy.SameDrive(from, to) || SafeCopy.Free(to) is not { } free || free - SafeCopy.KeepFree >= bytes;

    // ---- the move --------------------------------------------------------

    /// <summary>Returns when everything has moved, or when it can't go on without you. That's in the last report.</summary>
    /// <param name="finished">Takes a folder off the list in the settings.</param>
    public async Task RunAsync(Action<string> finished, CancellationToken cancel)
    {
        int done = 0, tries = 0;
        long bytes = 0;
        var settled = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var settings = Settings.Load();
            if (settings.MoveClipsFrom.FirstOrDefault() is not { } from) { report(null); return; }
            var to = Path.GetFullPath(settings.ResolveOutputFolder());
            var news = _news.Task; // before looking, so nothing that happens from here on is missed

            if (!Directory.Exists(from)) { Report("stuck", $"{from} isn't there. If it's on another drive, connect it and try again."); return; }
            var files = Files(from, to);
            _now = new("moving", from, done, done + files.Count, bytes, bytes + files.Sum(f => f.Length));

            var inUse = 0;
            string? taken = null;
            foreach (var file in files)
            {
                cancel.ThrowIfCancellationRequested();
                if (Path.GetFullPath(Settings.Load().ResolveOutputFolder()) != to) break; // you chose yet another folder
                Report("moving");
                var length = file.Length;
                switch (await MoveAsync(file, Path.Combine(to, Path.GetRelativePath(from, file.FullName)), cancel))
                {
                    case Outcome.Moved:
                        done++;
                        bytes += length;
                        _now = _now with { Done = done, Bytes = bytes };
                        break;
                    case Outcome.InUse: inUse++; break;
                    case Outcome.NameTaken: taken = file.Name; break;
                    case Outcome.NoRoom:
                        Report("stuck", $"There isn't enough room on the new drive for the rest. Free up {Math.Ceiling((_now.TotalBytes - bytes + SafeCopy.KeepFree - (SafeCopy.Free(to) ?? 0)) / (double)Storage.GB):0} GB there and try again.");
                        return;
                }
            }
            if (Path.GetFullPath(Settings.Load().ResolveOutputFolder()) != to) continue;

            // A recording that was going when you chose the folder is still being written to the old one.
            if (state() is "recording" or "finishing" or "starting" or "stopping")
            {
                Report("waiting");
                await news.WaitAsync(cancel);
                (settled, tries) = (false, 0);
            }
            else if (inUse > 0)
            {
                if (tries++ == 3) { Report("stuck", $"{(inUse == 1 ? "A clip is" : $"{inUse} clips are")} open in another program, or can't be changed. Close it and try again."); return; }
                await Task.Delay(4000, cancel);
            }
            else if (taken is not null) { Report("stuck", $"The new folder already has a different file called {taken}. Rename one of them and try again."); return; }
            else if (!settled && state() != "idle")
            {
                await Task.Delay(4000, cancel); // capture is just switching folders, and may have saved one more clip
                settled = true;
            }
            else
            {
                if (state() == "idle") RemoveEmpty(from, to);
                finished(from);
                settled = false;
            }
        }
    }

    private void Report(string state, string? problem = null) => report(_now with { State = state, Problem = problem });

    private async Task<Outcome> MoveAsync(FileInfo file, string target, CancellationToken cancel)
    {
        var source = file.FullName;
        if (!File.Exists(source)) return Outcome.Moved; // deleted meanwhile
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            if (!File.Exists(target))
            {
                using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)) { } // refused while anything writes to it
                if (Rename(source, target)) return Outcome.Moved;
                if (SafeCopy.Free(Path.GetDirectoryName(target)!) is { } free && free - SafeCopy.KeepFree < file.Length) return Outcome.NoRoom;
                var start = _now.Bytes;
                await new SafeCopy(GameOverAsync).CopyAsync(source, target, done => report(_now with { State = "moving", Bytes = start + done }), cancel);
            }
            else if (!await new SafeCopy(GameOverAsync).SameAsync(source, target, cancel)) return Outcome.NameTaken;
            File.Delete(source); // the copy is complete. A move can also have been cut off right here.
            return Outcome.Moved;
        }
        catch (IOException ex) when (SafeCopy.IsFull(ex)) { return Outcome.NoRoom; }
        catch (Exception ex) when (IsInUse(ex)) { return Outcome.InUse; }
    }

    private async Task GameOverAsync(CancellationToken cancel)
    {
        var waited = false;
        while (true)
        {
            var news = _news.Task;
            if (state() == "idle") break;
            if (!waited) Report("waiting");
            waited = true;
            await news.WaitAsync(cancel);
        }
        if (waited) Report("moving");
    }

    // ---- Windows ---------------------------------------------------------

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileExW(string from, string to, uint flags);

    /// <summary>
    /// False if it has to be copied. File.Move would copy by itself, straight to the final name, so an
    /// interruption could leave half a clip that looks whole.
    /// </summary>
    private static bool Rename(string source, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (SafeCopy.OtherDriveTest) return false;
            File.Move(source, target, overwrite: false);
            return true;
        }
        if (MoveFileExW(source, target, 8 /* on disk before it returns */)) return true;
        var error = Marshal.GetLastWin32Error();
        if (error is 32 or 33) throw new IOException("In use", unchecked((int)0x80070000) | error);
        return false;
    }

    private static bool IsInUse(Exception ex) => ex is UnauthorizedAccessException
        || (ex is IOException && (OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 32 or 33 : ex.HResult == 11));

    /// <summary>The game folders, if nothing at all is left in them.</summary>
    private static void RemoveEmpty(string from, string to)
    {
        foreach (var folder in Directory.GetDirectories(from))
            try { if (!folder.Equals(to, StringComparison.OrdinalIgnoreCase) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
