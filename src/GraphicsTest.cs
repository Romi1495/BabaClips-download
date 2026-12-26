using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ObsKit.NET;
using ObsKit.NET.Native.Types;

namespace BabaClips;

/// <summary>
/// Records a few seconds of the desktop with every graphics card and encoder in the PC, and writes a report that's safe
/// to send to someone. It runs the real engine, so what works here works the same way in <see cref="Engine"/>.
/// </summary>
internal static partial class GraphicsTest
{
    private const int ClipSeconds = 4;
    private static readonly string Report = Path.Combine(Settings.DataFolder, "graphics-test.txt");
    private static readonly string Scratch = Path.Combine(Settings.DataFolder, "graphics-test");

    private sealed record Card(int Index, string Name) { public string Driver { get; set; } = "unknown"; }

    // ---- inside the engine ------------------------------------------------

    /// <summary>The defaults, so reports can be compared and nothing depends on, or changes, someone's own settings.</summary>
    public static Settings EngineSettings(CaptureTarget target) => new()
    {
        OutputFolder = target.TestFolder, GpuIndex = target.TestCard, ClipSeconds = ClipSeconds, Microphone = false, VoiceApp = "",
    };

    /// <summary>Tells the test which encoders there are and if the capture shows anything. Only the brightness is looked at.</summary>
    public static void Describe(Action<string, string> send, IEnumerable<string> encoders)
    {
        send("test-encoders", string.Join(',', VideoEncoders.HardwareIn(encoders)));

        var brightest = -1;
        using (Obs.SubscribeRawVideo(VideoFormat.BGRA, 64, 36, (in ObsKit.NET.Video.RawVideoFrame frame) =>
        {
            var max = 0;
            var pixels = frame.GetPackedPlane();
            for (var i = 0; i < pixels.Length; i++)
                if (i % 4 != 3 && pixels[i] > max) max = pixels[i];
            if (max > Volatile.Read(ref brightest)) Volatile.Write(ref brightest, max);
        }, frameRateDivisor: 6))
        {
            // The first frames are always black, while Windows starts the capture.
            for (var i = 0; i < 40 && Volatile.Read(ref brightest) < 24; i++) Thread.Sleep(100);
        }
        send("test-picture", Volatile.Read(ref brightest) switch { < 0 => "none", < 24 => "black", _ => "yes" });
    }

    // ---- the test itself --------------------------------------------------

    public static int Run(CaptureTarget target, bool fromTray)
    {
        using var cancel = new CancellationTokenSource();
        if (fromTray) // it closes our input to stop us
            new Thread(() => { while (Console.In.ReadLine() is not null) { } cancel.Cancel(); }) { IsBackground = true }.Start();

        Directory.CreateDirectory(Settings.DataFolder);
        var report = new StringBuilder();
        void Line(string text = "") => report.AppendLine(text);

        try
        {
            Line("BabaClips graphics card test");
            Line("Each line below is a few seconds of your desktop, recorded and then deleted. No sound was recorded.");
            Line("This file has no names, file names or pictures in it. Please send it back to whoever asked for it.");
            Line();
            Line($"Windows {Environment.OSVersion.Version}, screen {target.Width} x {target.Height}, {Environment.ProcessorCount} processor threads");

            // The usual choice first. It also tells which cards and encoders there are.
            var usual = Try(target, 0, "", cancel.Token);
            foreach (var card in usual.Cards)
                Line($"Card {card.Index}: {card.Name}, driver {card.Driver}");
            Line($"Encoders found: {(usual.Encoders.Length == 0 ? "none" : string.Join(", ", usual.Encoders.Select(VideoEncoders.Name)))}");
            Line();
            Write("What BabaClips would use", usual);

            foreach (var card in usual.Cards)
                foreach (var encoder in usual.Encoders)
                    Write($"Card {card.Index} with {VideoEncoders.Name(encoder)}", Try(target, card.Index, encoder, cancel.Token));

            File.WriteAllText(Report, report.ToString());
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true, ArgumentList = { Report } })?.Dispose();
            return 0;
        }
        catch (OperationCanceledException) { return 2; }
        finally { DeleteScratch(); }

        void Write(string title, Result result)
        {
            Line($"{(result.Problems.Count == 0 ? "OK    " : "FAILED")}  {title}");
            foreach (var line in result.Details.Concat(result.Problems)) Line($"        {line}");
            foreach (var line in result.Log.Distinct().Take(12)) Line($"        log: {line}");
            Line();
        }
    }

    private sealed class Result
    {
        public List<Card> Cards { get; } = [];
        public string[] Encoders { get; set; } = [];
        public List<string> Details { get; } = [];
        public List<string> Problems { get; } = [];
        public List<string> Log { get; } = [];
    }

    private static Result Try(CaptureTarget target, int card, string encoder, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        DeleteScratch();
        Directory.CreateDirectory(Scratch);

        var result = new Result();
        var events = new BlockingCollection<(string Name, string Data)>();
        // A process for each try, because a driver that crashes takes the whole process with it.
        var info = EngineHost.SelfStartInfo([.. (target with { TestFolder = Scratch, TestCard = card, TestEncoder = encoder }).ToArgs()]);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        using var engine = Process.Start(info)!;
        engine.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) events.Add(("exit", ""));
            else if (e.Data.StartsWith('@'))
            {
                var parts = e.Data[1..].Split(' ', 2);
                events.Add((parts[0], parts.Length > 1 ? parts[1] : ""));
            }
            else if (e.Data.StartsWith("Encoding with ", StringComparison.Ordinal)) lock (result) result.Details.Add(e.Data);
            else if (e.Data.Contains(" didn't work, so trying ")) lock (result) result.Log.Add(e.Data);
        };
        engine.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (result) ReadLog(e.Data, result); };
        engine.BeginOutputReadLine();
        engine.BeginErrorReadLine();

        try
        {
            // The engine's answers, or a problem for the report. Its warnings and other news are kept on the way.
            bool Wait(string name, int seconds, string otherwise)
            {
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < seconds)
                {
                    if (!events.TryTake(out var e, 200, cancel)) continue;
                    lock (result)
                    {
                        if (e.Name == "test-encoders") result.Encoders = e.Data.Split(',', StringSplitOptions.RemoveEmptyEntries);
                        if (e.Name == "test-picture" && e.Data != "yes") result.Problems.Add(e.Data == "black" ? "The picture is black" : "There were no frames");
                        if (e.Name == "test-stats") AddStats(e.Data, result);
                        if (e.Name == "encoder-failed")
                        {
                            result.Problems.Add("The encoder stopped working while recording");
                            return false;
                        }
                        if (e.Name is "warning" or "error" or "clip-failed") result.Problems.Add(Clean(e.Data));
                        if (e.Name == name)
                        {
                            if (name is "clip-saved" or "recording-saved") CheckFile(name == "clip-saved" ? "Clip" : "Recording", e.Data, target, result);
                            return true;
                        }
                        if (e.Name == "exit" || (e.Name, name) == ("clip-failed", "clip-saved"))
                        {
                            if (e.Name == "exit") result.Problems.Add(otherwise);
                            return false;
                        }
                    }
                }
                lock (result) result.Problems.Add($"{otherwise}, after waiting {seconds} seconds");
                return false;
            }

            void Send(string command)
            {
                try { engine.StandardInput.WriteLine(command); engine.StandardInput.Flush(); }
                catch (IOException) { } // it has gone, which Wait reports
            }

            if (!Wait("ready", 40, "Capture didn't start")) return result;
            Send("record");
            if (!Wait("recording-started", 10, "Recording didn't start")) return result;
            if (cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(ClipSeconds + 1))) throw new OperationCanceledException();
            Send("clip");
            if (!Wait("clip-saved", 25, "The clip wasn't saved")) return result;
            Send("record");
            if (!Wait("recording-saved", 35, "The recording wasn't saved")) return result;
            Send("stop");
            Wait("stopped", 20, "It didn't stop properly");
            return result;
        }
        finally
        {
            try
            {
                engine.StandardInput.Close(); // also tells it to stop
                if (!engine.WaitForExit(10_000)) engine.Kill(entireProcessTree: true);
                engine.WaitForExit(); // for the last lines of its log
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    private static void AddStats(string data, Result result)
    {
        var n = data.Split(' ').Select(double.Parse).ToArray();
        double Percent(double part, double all) => all > 0 ? part / all * 100 : 0;
        var (slowEncoder, slowPicture) = (Percent(n[1], n[0]), Percent(n[3], n[2]));
        result.Details.Add(string.Create(CultureInfo.InvariantCulture, $"Frames skipped by the encoder {slowEncoder:0.0}%, missed while drawing {slowPicture:0.0}%"));
        if (slowEncoder > 2) result.Problems.Add("The encoder is too slow for 60 frames a second");
    }

    private static void CheckFile(string what, string path, CaptureTarget target, Result result)
    {
        var size = Engine.FitHeight(target.Width, target.Height, new Settings().MaxHeight);
        if (!path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) // OBS before 30.2, on Linux
            result.Details.Add($"{what}: {new FileInfo(path).Length / 1000} kB, not looked into");
        else if (Mp4.Read(path) is not { } video)
            result.Problems.Add($"{what}: the file is damaged");
        else
        {
            var mbps = new FileInfo(path).Length * 8 / video.Seconds / 1e6;
            result.Details.Add(string.Create(CultureInfo.InvariantCulture, $"{what}: {video.Width} x {video.Height}, {video.Seconds:0.0} seconds, {mbps:0.0} Mbps"));
            if ((video.Width, video.Height) != size) result.Problems.Add($"{what}: the size should be {size.Width} x {size.Height}");
            if (video.Seconds < ClipSeconds - 1.5) result.Problems.Add($"{what}: too short");
        }
    }

    /// <summary>
    /// OBS's log has file names, and those have the name of the Windows account. So only lines of a known form are
    /// used: the list of cards, and what the encoders say about themselves.
    /// </summary>
    private static void ReadLog(string line, Result result)
    {
        if (CardLine().Match(line) is { Success: true } card)
        {
            var index = int.Parse(card.Groups[1].Value);
            if (result.Cards.All(c => c.Index != index)) result.Cards.Add(new Card(index, card.Groups[2].Value.Trim()));
        }
        else if (DriverLine().Match(line) is { Success: true } driver && result.Cards.Count > 0)
            result.Cards[^1].Driver = driver.Groups[1].Value;
        else if (EncoderLine().IsMatch(line) && !line.Contains("obs_output_set_mixers") /* harmless, always there */ && result.Log.Count < 40)
            result.Log.Add(Clean(line));
    }

    [GeneratedRegex(@"^\[\w+\]\s+Adapter (\d+): (.+)$")] private static partial Regex CardLine();
    [GeneratedRegex(@"^\[\w+\]\s+Driver Version: ([\d.]+)")] private static partial Regex DriverLine();
    [GeneratedRegex(@"^\[(Error|Warning)\] .*(amf|nvenc|qsv|encod)|>>> |fall(ing)? back", RegexOptions.IgnoreCase)] private static partial Regex EncoderLine();
    [GeneratedRegex(@"([A-Za-z]:|\\\\|/)[^\s'"",]*[\\/].*")] private static partial Regex PathText();

    private static string Clean(string text)
    {
        text = PathText().Replace(text, "(file)");
        foreach (var name in new[] { Environment.UserName, Environment.MachineName })
            if (name.Length > 2) text = text.Replace(name, "(name)", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static void DeleteScratch()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                if (Directory.Exists(Scratch)) Directory.Delete(Scratch, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 10) return; // the next test tries again
                Thread.Sleep(200);
            }
        }
    }
}
