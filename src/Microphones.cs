using System.Runtime.InteropServices;
using ObsKit.NET;
using ObsKit.NET.Sources;

namespace BabaClips;

/// <summary>What Windows says about the PC's microphones.</summary>
internal static class Microphones
{
    /// <summary>Leaves the choice to <see cref="MicrophoneTrack"/>. Anything else in the settings is the ID of one microphone.</summary>
    public const string Default = "default";

    /// <summary>The microphones that are connected. Empty if Windows doesn't answer.</summary>
    public static IReadOnlyList<(string Id, string Name)> All()
    {
        if (!OperatingSystem.IsWindows())
            return [.. (Environment.GetEnvironmentVariable("BABACLIPS_TEST_MICROPHONES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(name => ($"id of {name}", name))];
        try
        {
            var devices = NewEnumerator();
            devices.EnumAudioEndpoints(Capture, Active, out var found);
            found.GetCount(out var count);
            var all = new List<(string, string)>();
            for (var i = 0u; i < count; i++)
            {
                found.Item(i, out var device);
                device.GetId(out var id);
                all.Add((id, Text(device, FriendlyName) ?? "Microphone"));
            }
            return all;
        }
        catch (Exception ex) when (IsRefusal(ex)) { return []; }
    }

    /// <summary>
    /// The microphone to record if nobody chose one, and why. The one the voice chat uses is open already, so opening
    /// it too changes nothing. Opening another can switch a headset to call mode, which can silence everything else.
    /// </summary>
    public static (string? Id, string Name, MicrophoneReason Reason) Choose(string voiceApp)
    {
        var all = All();
        var usual = DefaultId();
        foreach (var (id, name) in all.OrderByDescending(m => m.Id == usual))
            if (UsedBy(id).Contains(voiceApp, StringComparer.OrdinalIgnoreCase)) return (id, name, MicrophoneReason.VoiceChat);

        if (usual is null) return (null, "", MicrophoneReason.None);
        var its = all.FirstOrDefault(m => m.Id == usual).Name ?? "Microphone";
        return IsBluetooth(usual) && UsedBy(usual).Count == 0 ? (null, its, MicrophoneReason.Bluetooth) : (usual, its, MicrophoneReason.Default);
    }

    /// <summary>
    /// Null if there is none. This is the ordinary default and not the one for calls, which OBS takes: opening that
    /// one makes Windows think a call began, and turn down every other program.
    /// </summary>
    private static string? DefaultId()
    {
        if (!OperatingSystem.IsWindows()) return All() is [var first, ..] ? first.Id : null;
        try
        {
            if (NewEnumerator().GetDefaultAudioEndpoint(Capture, ForEverything, out var device) != 0 || device is null) return null;
            device.GetId(out var id);
            return id;
        }
        catch (Exception ex) when (IsRefusal(ex)) { return null; }
    }

    // .NET turns Windows' error codes into many kinds of exceptions.
    private static bool IsRefusal(Exception ex) => ex is COMException or InvalidCastException or NotImplementedException or ArgumentException or UnauthorizedAccessException or FileNotFoundException;

    /// <summary>Whether it belongs to a Bluetooth headset, which goes silent or sounds like a phone while its microphone is open.</summary>
    private static bool IsBluetooth(string id)
    {
        if (!OperatingSystem.IsWindows()) return id.Contains("Bluetooth");
        try
        {
            var devices = NewEnumerator();
            if (devices.GetDevice(id, out var microphone) != 0 || microphone is null) return false;
            if (OnBluetooth(microphone)) return true;

            // A laptop's sound chip can stand between Windows and the microphone. The headset's sound output still tells.
            if (Container(microphone) is not { } headset || headset == ThisPc) return false;
            devices.EnumAudioEndpoints(Render, Active, out var outputs);
            outputs.GetCount(out var count);
            for (var i = 0u; i < count; i++)
            {
                outputs.Item(i, out var output);
                if (Container(output) == headset && OnBluetooth(output)) return true;
            }
            return false;
        }
        catch (Exception ex) when (IsRefusal(ex)) { return false; }
    }

    /// <summary>The programs, other than BabaClips, that are listening to it right now, such as Discord.exe.</summary>
    private static List<string> UsedBy(string id)
    {
        var programs = new List<string>();
        if (!OperatingSystem.IsWindows()) return Environment.GetEnvironmentVariable("BABACLIPS_TEST_MICROPHONE_USED") is { } used && id.EndsWith(used) ? ["Discord.exe"] : programs;
        try
        {
            if (NewEnumerator().GetDevice(id, out var device) != 0 || device is null) return programs;
            var sessions = ((IAudioSessionManager2)Activate(device, typeof(IAudioSessionManager2))).GetSessionEnumerator();
            for (var i = 0; i < sessions.GetCount(); i++)
            {
                var session = (IAudioSessionControl2)sessions.GetSession(i);
                if (session.GetState() != 1 /* active */) continue;
                var exe = Native.ProcessExe((uint)session.GetProcessId()) ?? "";
                if (!exe.Equals("BabaClips.exe", StringComparison.OrdinalIgnoreCase)) programs.Add(exe);
            }
        }
        catch (Exception ex) when (IsRefusal(ex)) { } // then nothing we know of
        return programs;
    }

    private static bool OnBluetooth(IMMDevice device)
    {
        // The plug at the other end names the hardware, such as {2}.\\?\bthhfenum#bthhfpaudio#8&39e29755&0&97#...
        try
        {
            ((IDeviceTopology)Activate(device, typeof(IDeviceTopology))).GetConnector(0, out var plug);
            plug.GetDeviceIdConnectedTo(out var hardware);
            return hardware.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase) || hardware.Contains("bthenum", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsRefusal(ex)) { return false; }
    }

    private static object Activate(IMMDevice device, Type type)
    {
        device.Activate(type.GUID, 23 /* CLSCTX_ALL */, 0, out var made);
        return made;
    }

    private static string? Text(IMMDevice device, PROPERTYKEY key) => Read(device, key, value => value.Type == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(value.Pointer) : null);
    private static Guid? Container(IMMDevice device) => Read(device, ContainerId, value => value.Type == 72 /* VT_CLSID */ ? Marshal.PtrToStructure<Guid>(value.Pointer) : (Guid?)null);

    private static T Read<T>(IMMDevice device, PROPERTYKEY key, Func<PROPVARIANT, T> take)
    {
        device.OpenPropertyStore(0 /* read */, out var properties);
        properties.GetValue(key, out var value);
        try { return take(value); }
        finally { PropVariantClear(ref value); }
    }

    // ---- Windows' own names and numbers, from mmdeviceapi.h, audiopolicy.h and devicetopology.h

    private const int Render = 0, Capture = 1, Active = 1, ForEverything = 0; // eConsole; 2 would be calls

    private static readonly PROPERTYKEY FriendlyName = new() { Set = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Number = 14 };
    private static readonly PROPERTYKEY ContainerId = new() { Set = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Number = 2 };
    private static readonly Guid ThisPc = new("00000000-0000-0000-ffff-ffffffffffff");

    private static IMMDeviceEnumerator NewEnumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    [DllImport("ole32")] private static extern int PropVariantClear(ref PROPVARIANT value);

    [StructLayout(LayoutKind.Sequential)] private struct PROPERTYKEY { public Guid Set; public int Number; }
    [StructLayout(LayoutKind.Sequential)] private struct PROPVARIANT { public ushort Type; private readonly ushort _1, _2, _3; public nint Pointer; private readonly nint _4; }

    [ComImport, Guid("bcde0395-e52f-467c-8e3d-c4579291692e")] private class MMDeviceEnumerator;

    // Calls go by position, so methods that nothing here uses are listed too.
    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int states, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
    }

    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(in Guid type, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object made);
        void OpenPropertyStore(int access, out IPropertyStore properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PROPERTYKEY key);
        void GetValue(in PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport, Guid("2a07407e-6497-4a18-9787-32f79bd0d98f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        void GetConnectorCount(out uint count);
        void GetConnector(uint index, out IConnector connector);
    }

    [ComImport, Guid("9c2c4058-23f5-41de-877a-df3af236a09e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        void GetType(out int type);
        void GetDataFlow(out int flow);
        void ConnectTo(IConnector other);
        void Disconnect();
        void IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        void GetConnectedTo(out IConnector other);
        void GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl(nint session, int flags, out nint control);
        void GetSimpleAudioVolume(nint session, int flags, out nint volume);
        IAudioSessionEnumerator GetSessionEnumerator();
    }

    [ComImport, Guid("e2f5bb11-0570-40ca-acdd-3aa01277dee8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        int GetCount();
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetSession(int index);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState();
        void GetDisplayName(out nint name);
        void SetDisplayName(nint name, nint context);
        void GetIconPath(out nint path);
        void SetIconPath(nint path, nint context);
        void GetGroupingParam(out Guid group);
        void SetGroupingParam(in Guid group, nint context);
        void RegisterAudioSessionNotification(nint events);
        void UnregisterAudioSessionNotification(nint events);
        void GetSessionIdentifier(out nint id);
        void GetSessionInstanceIdentifier(out nint id);
        int GetProcessId();
    }
}

internal enum MicrophoneReason { None, Default, VoiceChat, Bluetooth }

/// <summary>
/// The microphone in a recording: the one chosen in Settings, or else <see cref="Microphones.Choose"/>, which
/// changes while you play when Discord joins a call or you pick another default.
/// </summary>
internal sealed class MicrophoneTrack : IDisposable
{
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(3); // only while capturing

    private readonly object _lock = new();
    private readonly string _voiceApp;
    private readonly uint _channel;
    private readonly int _track;
    private readonly Timer? _look;
    private Source? _source;
    private string? _open, _said;
    private bool _disposed;

    public MicrophoneTrack(string device, string voiceApp, uint channel, int track)
    {
        (_voiceApp, _channel, _track) = (voiceApp, channel, track);
        if (device.Length > 0 && device != Microphones.Default)
        {
            Open(device); // your own choice, Bluetooth or not
            return;
        }
        Follow();
        _look = new Timer(_ => Follow(), null, LookEvery, LookEvery);
    }

    private void Follow()
    {
        if (!Monitor.TryEnter(_lock)) return; // the last look is still busy
        try
        {
            if (_disposed) return;
            var (id, name, reason) = Microphones.Choose(_voiceApp);
            Say(reason switch
            {
                MicrophoneReason.VoiceChat => $"Recording the microphone {_voiceApp} uses: {name}",
                MicrophoneReason.Default => $"Recording Windows' default microphone: {name}",
                MicrophoneReason.Bluetooth => $"Not recording {name}, because it's on a Bluetooth headset and no other program uses it",
                _ => "Windows doesn't see a microphone",
            });
            Open(id);
        }
        catch (Exception ex) { Say($"Can't record the microphone: {ex.Message}"); } // the game's recording goes on
        finally { Monitor.Exit(_lock); }
    }

    private void Say(string text)
    {
        if (text != _said) Console.WriteLine(text);
        _said = text;
    }

    /// <summary>Records this one from now on, or none. Its track stays, and is silent without one.</summary>
    private void Open(string? id)
    {
        if (id == _open) return;
        if (id is null) Close();
        else
        {
            using var settings = new ObsKit.NET.Core.Settings();
            settings.Set("device_id", id);
            if (_source is not null) _source.Update(settings);
            else
            {
                // From the start, because AudioInputCapture first opens the default for calls and then switches.
                _source = new Source(AudioInputCapture.WindowsTypeId, "Microphone", settings);
                _source.SetAudioTracks(1, _track);
                Obs.SetOutputSource(_channel, _source);
            }
        }
        _open = id;
    }

    private void Close()
    {
        if (_source is null) return;
        Obs.ClearOutputSource(_channel);
        _source.Dispose();
        _source = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _look?.Dispose();
            Close();
        }
    }
}
