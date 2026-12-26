using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BabaClips;

/// <summary>
/// The few parts of Microsoft's WebView2 that <see cref="ClipWindow"/> uses, copied from WebView2.idl. Its
/// NuGet package would add a much larger wrapper and references to WinForms and WPF.
///
/// Windows calls these by position, so every _VtblGap stands for that many skipped methods. The first
/// number in its name only keeps the names apart. Never reorder anything here. In COM a bool is two bytes
/// unless told otherwise, and these want four.
/// </summary>
internal static class WebView2
{
    /// <summary>Fails if WebView2 isn't on this PC. setup.ps1 gets the DLL, which finds the installed WebView2.</summary>
    [DllImport("WebView2Loader", CharSet = CharSet.Unicode, PreserveSig = false)]
    public static extern void CreateCoreWebView2EnvironmentWithOptions(string? browserFolder, string userDataFolder, nint options, IEnvironmentCreated created);

    [StructLayout(LayoutKind.Sequential)] public struct Color { public byte A, R, G, B; }

    [ComImport, Guid("b96d755e-0319-4e92-a296-23436f46a1fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEnvironment
    {
        void CreateCoreWebView2Controller(nint parent, IControllerCreated created);
    }

    // Failures of the calls marked PreserveSig are ignored: they happen when the browser process is
    // already going away, and ProcessFailed deals with that.
    [ComImport, Guid("c979903e-d4ca-4228-92eb-47ee3fa96eab"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IController // ICoreWebView2Controller2
    {
        [SpecialName] void _VtblGap1_1();
        [PreserveSig] int PutIsVisible([MarshalAs(UnmanagedType.Bool)] bool visible);
        [SpecialName] void _VtblGap2_1();
        [PreserveSig] int PutBounds(Native.RECT bounds);
        [SpecialName] void _VtblGap3_5();
        [PreserveSig] int MoveFocus(int reason);
        [SpecialName] void _VtblGap4_10();
        [PreserveSig] int NotifyParentWindowPositionChanged();
        [PreserveSig] int Close();
        IView GetCoreWebView2();
        [SpecialName] void _VtblGap5_1();
        void PutDefaultBackgroundColor(Color color);
    }

    [ComImport, Guid("76eceacb-0462-4d94-ac83-423a6793775e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IView // ICoreWebView2
    {
        ISettings GetSettings();
        [SpecialName] void _VtblGap1_1();
        void Navigate([MarshalAs(UnmanagedType.LPWStr)] string url);
        [SpecialName] void _VtblGap2_19();
        long AddProcessFailed(IProcessFailed handler);
        [SpecialName] void _VtblGap3_5();
        [PreserveSig] int Reload();
        [SpecialName] void _VtblGap4_1();
        [PreserveSig] int PostWebMessageAsString([MarshalAs(UnmanagedType.LPWStr)] string message);
        long AddWebMessageReceived(IMessageReceived handler);
    }

    [ComImport, Guid("0528a73b-e92d-49f4-927a-e547dddaa37d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ISettings // ICoreWebView2Settings9
    {
        [SpecialName] void _VtblGap1_7();
        void PutIsStatusBarEnabled([MarshalAs(UnmanagedType.Bool)] bool enabled);
        [SpecialName] void _VtblGap2_27();
        void PutIsNonClientRegionSupportEnabled([MarshalAs(UnmanagedType.Bool)] bool enabled);
    }

    [ComImport, Guid("0f99a40c-e962-4207-9e92-e3d542eff849"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMessage // ICoreWebView2WebMessageReceivedEventArgs
    {
        [SpecialName] void _VtblGap1_2();
        [return: MarshalAs(UnmanagedType.LPWStr)] string TryGetWebMessageAsString();
    }

    [ComImport, Guid("8155a9a4-1474-4a86-8cae-151b0fa6b8ca"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFailure // ICoreWebView2ProcessFailedEventArgs
    {
        int GetProcessFailedKind();
    }

    // ---- what WebView2 calls back --------------------------------------------

    [ComImport, Guid("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IEnvironmentCreated { void Invoke(int result, IEnvironment? environment); }

    [ComImport, Guid("6c4819f3-c9b7-4260-8127-c9f5bde7f68c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IControllerCreated { void Invoke(int result, IController? controller); }

    [ComImport, Guid("79e0aea4-990b-42d9-aa1d-0fcc2e5bc7f1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IProcessFailed { void Invoke(IView sender, IFailure failure); }

    [ComImport, Guid("57213f19-00e6-49fa-8e07-898ea01ecbd2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMessageReceived { void Invoke(IView sender, IMessage message); }

    public sealed class OnEnvironment(Action<int, IEnvironment?> action) : IEnvironmentCreated { public void Invoke(int result, IEnvironment? environment) => action(result, environment); }
    public sealed class OnController(Action<int, IController?> action) : IControllerCreated { public void Invoke(int result, IController? controller) => action(result, controller); }
    public sealed class OnFailure(Action<int> action) : IProcessFailed { public void Invoke(IView sender, IFailure failure) => action(failure.GetProcessFailedKind()); }
    public sealed class OnMessage(Action<string> action) : IMessageReceived { public void Invoke(IView sender, IMessage message) => action(message.TryGetWebMessageAsString()); }
}
