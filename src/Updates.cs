using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace BabaClips;

/// <summary>A newer version in the public repository.</summary>
internal sealed record NewVersion(Version Version, string Url, long Bytes, byte[] Sha256);

/// <summary>
/// Updating from inside the app, in two halves. The clip window looks for a newer release, downloads it and
/// checks it, while everything keeps running. Then a copy of the new version, running from its own folder,
/// waits for the old one to quit and swaps the two folders by renaming them. If anything goes wrong, the old
/// folder gets its name back.
///
/// Only copies made by release.ps1 update themselves. What .\install builds has version 0.0 and never looks.
/// </summary>
internal static class Updates
{
    private const string Repository = "Romi1495/BabaClips-download"; // publish.yml puts the releases there
    private static readonly string? TestApi = Environment.GetEnvironmentVariable("BABACLIPS_TEST_UPDATES"); // stands in for https://api.github.com
    private const long MB = 1 << 20;
    private const string Ready = "ready";

    // Always the program's own folder, so a copy that was never installed updates where it is.
    private static string Installed => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private static string Downloads => Path.Combine(Settings.DataFolder, "update");
    private static string New(string target) => target + ".new";
    private static string Old(string target) => target + ".old";

    public static Version Current { get; } = Short(Assembly.GetExecutingAssembly().GetName().Version!);
    public static bool IsRelease => Current > new Version(0, 0, 0);

    /// <summary>1.2 and 1.2.0 are the same version, but .NET says they aren't.</summary>
    private static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
    public static string Text(Version v) => v.Build > 0 ? v.ToString(3) : v.ToString(2);

    // ---- in the clip window ------------------------------------------------

    /// <summary>Where a person can download the newest version, for a copy that can't update itself.</summary>
    public const string DownloadPage = $"https://github.com/{Repository}/releases/latest";

    /// <summary>
    /// The program's folder if Windows doesn't let us swap it, or null. The new version goes beside it, so it's the folder
    /// around it that counts. An installed copy is fine. One that somebody extracted into Program Files isn't.
    /// </summary>
    public static string? LockedFolder()
    {
        var test = Installed + ".test";
        try
        {
            Directory.CreateDirectory(test);
            Directory.Delete(test);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Installed; }
    }

    /// <summary>The newest release, if it's newer than this. Null too if there is no release yet, or no zip in it.</summary>
    public static async Task<NewVersion?> FindAsync(CancellationToken cancel)
    {
        using var http = Client(TimeSpan.FromSeconds(20));
        using var response = await http.GetAsync($"{TestApi ?? "https://api.github.com"}/repos/{Repository}/releases/latest", cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
        return Read(json.RootElement);
    }

    internal static NewVersion? Read(JsonElement release)
    {
        var tag = release.GetProperty("tag_name").GetString()!;
        if (!Version.TryParse(tag.TrimStart('v'), out var parsed) || Short(parsed) is var version && version <= Current) return null;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != $"BabaClips-{tag.TrimStart('v')}.zip") continue;
            var url = asset.GetProperty("browser_download_url").GetString()!;
            var from = TestApi is null ? $"https://github.com/{Repository}/releases/download/" : TestApi + "/";
            // GitHub works the hash out itself when a file is uploaded. Without one there's nothing to check the download against.
            if (!url.StartsWith(from, StringComparison.OrdinalIgnoreCase)
                || asset.GetProperty("digest").GetString() is not { Length: 71 } digest || !digest.StartsWith("sha256:")) return null;
            return new(Short(parsed), url, asset.GetProperty("size").GetInt64(), Convert.FromHexString(digest["sha256:".Length..]));
        }
        return null;
    }

    /// <summary>Downloads and checks a version and puts it beside the installed one. Nothing that's in use changes.</summary>
    /// <returns>The folder to start the swap from.</returns>
    public static async Task<string> PrepareAsync(NewVersion update, Action<int> progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(Downloads);
        if (new DriveInfo(Path.GetFullPath(Downloads)).AvailableFreeSpace < update.Bytes + 500 * MB)
            throw new IOException("There isn't enough room for the update. Free up 1 GB on the drive Windows is on, then try again.");

        var zip = Path.Combine(Downloads, "BabaClips.zip");
        await DownloadAsync(update, zip, progress, cancel);

        var folder = Path.Combine(Downloads, "ready");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        ZipFile.ExtractToDirectory(zip, folder); // refuses paths that lead outside the folder
        File.Delete(zip);
        var app = Path.Combine(folder, $"BabaClips-{Text(update.Version)}", "app");
        foreach (var file in new[] { "BabaClips.exe", "BabaClips.dll", "coreclr.dll", "obs.dll", "WebView2Loader.dll", "core/win-capture/win-capture.dll", "data/libobs/default.effect" })
            if (!File.Exists(Path.Combine(app, file))) throw new InvalidDataException($"The update has no {file}, so it wasn't installed.");
        if (Short(AssemblyName.GetAssemblyName(Path.Combine(app, "BabaClips.dll")).Version!) != update.Version)
            throw new InvalidDataException("The update isn't the version it says it is, so it wasn't installed.");

        var fresh = New(Installed);
        var bytes = Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        if (SafeCopy.Free(Installed) is { } free && free < bytes + 100 * MB) // may be another drive than the one above
            throw new IOException($"There isn't enough room for the update in {Path.GetDirectoryName(Installed)}. Free up 1 GB on that drive, then try again.");
        try
        {
            if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true);
            foreach (var file in Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories))
            {
                cancel.ThrowIfCancellationRequested();
                var copy = Path.Combine(fresh, Path.GetRelativePath(app, file));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
        }
        catch
        {
            try { Directory.Delete(fresh, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return app;
    }

    private static async Task DownloadAsync(NewVersion update, string zip, Action<int> progress, CancellationToken cancel)
    {
        using var http = Client(Timeout.InfiniteTimeSpan);
        using var response = await http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        await using var from = await response.Content.ReadAsStreamAsync(cancel);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var to = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[256 * 1024];
            var (got, percent) = (0L, -1);
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            while (true)
            {
                stalled.CancelAfter(TimeSpan.FromMinutes(1)); // since the last piece, so a slow line may take as long as it needs
                int read;
                try { read = await from.ReadAsync(buffer, stalled.Token); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new IOException("The download stopped. Check your connection and try again."); }
                if (read == 0) break;
                if ((got += read) > update.Bytes) break; // more than announced, so the hash can't be right either
                hash.AppendData(buffer, 0, read);
                await to.WriteAsync(buffer.AsMemory(0, read), cancel);
                if ((int)(got * 100 / update.Bytes) is var now && now != percent) progress(percent = now);
            }
        }
        if (hash.GetHashAndReset().AsSpan().SequenceEqual(update.Sha256)) return;
        File.Delete(zip);
        throw new InvalidDataException("The download was damaged, so nothing was installed. Try again.");
    }

    private static HttpClient Client(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("BabaClips", Text(Current))); // GitHub requires one
        return http;
    }

    // ---- in the tray -------------------------------------------------------

    /// <summary>
    /// Starts the new version from its download folder and makes sure it runs on this PC. It then waits for this
    /// process to end. Throws if it doesn't run, and then nothing has changed.
    /// </summary>
    public static async Task<Process> StartSwapAsync(string from)
    {
        var info = new ProcessStartInfo(Path.Combine(from, "BabaClips.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = from, RedirectStandardOutput = true,
        };
        foreach (var arg in new[] { "update", Installed, Environment.ProcessId.ToString() }) info.ArgumentList.Add(arg);
        var swap = Process.Start(info)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { if (await swap.StandardOutput.ReadLineAsync(limit.Token) == Ready) return swap; }
        catch (OperationCanceledException) { }
        try { swap.Kill(); } catch (InvalidOperationException) { } // already gone
        throw new InvalidOperationException("The new version doesn't run on this PC.");
    }

    /// <summary>Removes what an update leaves behind. The new version was still running from there a moment ago.</summary>
    public static void CleanUp()
    {
        foreach (var folder in new[] { Downloads, Old(Installed), New(Installed) })
            for (var attempt = 0; Directory.Exists(folder) && attempt < 10; attempt++)
                try { if (folder == Old(Installed)) Discard(folder, Installed); else Directory.Delete(folder, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(2000); }
    }

    /// <summary>
    /// Deletes a version that was replaced. files.txt, which every build has since 1.0.5, says which files are ours.
    /// Anything else in there is yours, and goes to the folder that has the name now.
    /// </summary>
    internal static void Discard(string old, string now)
    {
        var list = Path.Combine(old, "files.txt");
        if (File.Exists(list))
        {
            foreach (var ours in File.ReadLines(list).Where(f => File.Exists(Path.Combine(old, f)))) File.Delete(Path.Combine(old, ours));
            foreach (var other in Directory.GetFiles(old, "*", SearchOption.AllDirectories).Where(f => f != list))
            {
                var to = Path.Combine(now, Path.GetRelativePath(old, other));
                while (Path.Exists(to)) to += " (old)";
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(other, to);
            }
        }
        Directory.Delete(old, recursive: true);
    }

    // ---- the swap, in the new version --------------------------------------

    /// <summary>
    /// Between the two renames there is no program folder for a moment. If the power goes out right then,
    /// Windows runs this again at the next sign-in, with "recover", and it finishes the job.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static int Swap(string target, string after)
    {
        var (fresh, old) = (New(target), Old(target));
        if (after == "recover")
        {
            if (!Directory.Exists(target)) Directory.Move(Directory.Exists(fresh) ? fresh : old, target);
            return 0; // Windows forgets the entry by itself
        }

        Console.WriteLine(Ready);
        try
        {
            using var tray = Process.GetProcessById(int.Parse(after));
            // Finishing a recording can take a while. If it never quits, leave everything as it is.
            if (!tray.WaitForExit(TimeSpan.FromMinutes(2))) return 1;
        }
        catch (ArgumentException) { } // it has gone already

        try
        {
            if (Directory.Exists(old)) Retry(() => Discard(old, target));
            RunAtSignIn($"\"{Environment.ProcessPath}\" update \"{target}\" recover");
            Retry(() => Directory.Move(target, old));
            try { Retry(() => Directory.Move(fresh, target)); }
            catch { Retry(() => Directory.Move(old, target)); throw; }

            if (!Start(target, "updated"))
            {
                Retry(() => Directory.Move(target, fresh));
                Retry(() => Directory.Move(old, target));
                throw new InvalidOperationException("The new version didn't start.");
            }
            RunAtSignIn(null);
            TellWindows(target);
            return 0;
        }
        catch (Exception ex)
        {
            Log(ex);
            if (Directory.Exists(target)) RunAtSignIn(null);
            Start(target, "not-updated");
            return 1;
        }
    }

    /// <summary>Virus scanners and Explorer can hold on to a folder for a moment.</summary>
    private static void Retry(Action action)
    {
        for (var attempt = 0; ; attempt++)
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 40) { Thread.Sleep(500); }
    }

    /// <summary>False if it can't be started or stops within a few seconds.</summary>
    private static bool Start(string target, string how)
    {
        try
        {
            var info = new ProcessStartInfo(Path.Combine(target, "BabaClips.exe")) { UseShellExecute = false, WorkingDirectory = Settings.DataFolder };
            info.ArgumentList.Add(how);
            using var started = Process.Start(info)!;
            return !started.WaitForExit(TimeSpan.FromSeconds(5)) || started.ExitCode == 0; // 0: you already quit it, or opened another
        }
        catch (Win32Exception ex) { Log(ex); return false; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RunAtSignIn(string? command)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\RunOnce");
        if (command is null) key.DeleteValue("BabaClipsUpdate", throwOnMissingValue: false);
        else { key.SetValue("BabaClipsUpdate", command); key.Flush(); } // on the drive before anything is renamed
    }

    /// <summary>Windows' list of installed apps shows the version the installer wrote there. There's no entry if BabaClips came from a zip.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void TellWindows(string target)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\BabaClips_is1", writable: true);
            if (key?.GetValue("InstallLocation") is string folder && Path.TrimEndingDirectorySeparator(folder).Equals(target, StringComparison.OrdinalIgnoreCase))
                key.SetValue("DisplayVersion", Text(Current));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { } // only a number in a list
    }

    private static void Log(Exception ex)
    {
        try { File.WriteAllText(Path.Combine(Settings.DataFolder, "update-error.log"), $"{DateTime.Now}\n{ex}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
