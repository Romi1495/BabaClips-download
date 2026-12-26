using System.Diagnostics;

namespace BabaClips;

/// <summary>Owns one engine process. Events are raised on background threads.</summary>
internal sealed class EngineHost : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _log;
    private readonly object _logLock = new();

    public CaptureTarget Target { get; }

    /// <summary>Set when we asked it to stop, so the tray can tell a crash from a normal exit.</summary>
    public bool StopRequested { get; private set; }

    public EngineHost(CaptureTarget target, Action<EngineHost, string, string> onEvent, Action<EngineHost, int> onExit)
    {
        Target = target;
        Directory.CreateDirectory(Settings.DataFolder);
        _log = new StreamWriter(Path.Combine(Settings.DataFolder, "engine.log"), append: false) { AutoFlush = true };

        var psi = SelfStartInfo([.. target.ToArgs()]);
        psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = psi.StandardErrorEncoding = System.Text.Encoding.UTF8;

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            Log(e.Data);
            if (!e.Data.StartsWith('@')) return;
            var space = e.Data.IndexOf(' ');
            onEvent(this, e.Data[1..(space < 0 ? e.Data.Length : space)], space < 0 ? "" : e.Data[(space + 1)..]);
        };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        _process.Exited += (_, _) =>
        {
            _process.WaitForExit(); // drain redirected output so events arrive before the exit
            onExit(this, _process.ExitCode);
        };

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    /// <summary>Starts this same program in another mode, taking commands on its stdin.</summary>
    public static ProcessStartInfo SelfStartInfo(params string[] args)
    {
        var exe = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false),
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "BabaClips.dll"));
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return psi;
    }

    public void Send(string command)
    {
        try
        {
            _process.StandardInput.WriteLine(command);
            _process.StandardInput.Flush();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* already exiting */ }
    }

    public void RequestStop()
    {
        if (StopRequested) return;
        StopRequested = true;
        Send("stop");
    }

    public void StopAndWait(TimeSpan timeout)
    {
        RequestStop();
        if (!_process.WaitForExit(timeout))
            Kill();
    }

    public void Kill()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
    }

    public void Log(string line)
    {
        lock (_logLock)
        {
            try { _log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {line}"); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_logLock) _log.Dispose();
        _process.Dispose();
    }
}
