using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace BabaClips;

/// <summary>
/// Running as administrator, for people whose games do. Windows keeps the keys you press in such a game from any program
/// with fewer rights. It's off unless you choose it, because BabaClips then has full control of the PC.
///
/// The choice is a task in Windows' Task Scheduler, which may start BabaClips with those rights without asking each time.
/// Windows asks once, when the task is made or removed. A normal start, from any shortcut, hands over to the task.
/// </summary>
internal static class Administrator
{
    /// <summary>What the task starts BabaClips with, so it never hands over again if Windows gave it no extra rights.</summary>
    public const string FromTask = "elevated";
    private static readonly bool ActWithoutRights = Environment.GetEnvironmentVariable("BABACLIPS_TEST_NO_RIGHTS") is not null; // for try-install.ps1
    private const int Declined = 1223, OtherAccount = 2;

    /// <summary>Only for the copy it was turned on for, so a build you try out doesn't start the installed one.</summary>
    public static bool IsOn(Settings settings) =>
        settings.AdministratorFor.Length > 0 && settings.AdministratorFor.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Has the task start BabaClips. False if it's off or didn't work, and then BabaClips starts as usual.</summary>
    [SupportedOSPlatform("windows")]
    public static bool HandOver()
    {
        try { return (!Environment.IsPrivilegedProcess || ActWithoutRights) && IsOn(Settings.Load()) && RunTasks("/run", "/tn", TaskName(Me)) == 0; }
        catch (Exception) { return false; } // the tray says what's wrong with the settings
    }

    /// <summary>Asks Windows for permission and turns it on or off. It counts from the next start.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task ChangeAsync(bool on)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var arg in new[] { "administrator", on ? "on" : "off", Me }) info.ArgumentList.Add(arg);
        try
        {
            using var helper = Process.Start(info)!;
            await helper.WaitForExitAsync();
            if (helper.ExitCode != 0)
                throw new InvalidDataException(helper.ExitCode == OtherAccount
                    ? "This only works if your own Windows account is an administrator."
                    : "Windows didn't accept the change, so nothing changed.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Declined) { throw new InvalidDataException("You didn't allow it, so nothing changed."); }
    }

    /// <summary>The same for the friends' installer, which only needs to know whether it worked.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task<int> AskAsync(bool on)
    {
        try { await ChangeAsync(on); return 0; }
        catch (Exception ex) when (ex is InvalidDataException or Win32Exception) { return 1; }
    }

    /// <summary>The part that needs the permission. install.ps1 starts it too.</summary>
    /// <param name="user">Who asked. Windows may have been given another account's password.</param>
    [SupportedOSPlatform("windows")]
    public static int Set(bool on, string user)
    {
        if (user != Me) return OtherAccount;
        var task = TaskName(user);
        if (on)
        {
            var file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, Definition(user, Environment.ProcessPath!), Encoding.Unicode);
                if (RunTasks("/create", "/f", "/tn", task, "/xml", file) != 0) return 1;
            }
            finally { File.Delete(file); }
        }
        else if (RunTasks("/query", "/tn", task) == 0 && RunTasks("/delete", "/f", "/tn", task) != 0) return 1;

        var settings = Settings.Load();
        settings.AdministratorFor = on ? Environment.ProcessPath! : "";
        settings.Save();
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static string Me => WindowsIdentity.GetCurrent().User!.Value;

    private static string TaskName(string user) => $"BabaClips {user}"; // tasks are shared by everyone on the PC

    // Left out, Windows would stop it after three days, not start it on battery, and give it less processor time.
    private static string Definition(string user, string exe) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Starts BabaClips as administrator. Turn it off in BabaClips' settings.</Description></RegistrationInfo>
          <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>5</Priority>
          </Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{FromTask}</Arguments></Exec></Actions>
        </Task>
        """;

    private static int RunTasks(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var tasks = Process.Start(info)!;
        tasks.WaitForExit();
        return tasks.ExitCode;
    }
}
