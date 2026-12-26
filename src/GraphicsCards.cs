using System.Runtime.InteropServices;

namespace BabaClips;

/// <summary>The PC's graphics cards, in the order OBS numbers them. Windows puts the one with the main screen first.</summary>
internal static unsafe class GraphicsCards
{
    private static readonly Lazy<List<(int Index, string Name)>> Found = new(Find); // they don't change while a program runs

    public static IReadOnlyList<(int Index, string Name)> All => Found.Value;

    private static List<(int, string)> Find()
    {
        if (!OperatingSystem.IsWindows())
            return [.. (Environment.GetEnvironmentVariable("BABACLIPS_TEST_CARDS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select((name, i) => (i, name))];

        var cards = new List<(int, string)>();
        var id = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(in id, out var factory) < 0) return cards;
        for (var i = 0; ; i++)
        {
            // Methods go by their position in dxgi.h: 12 is EnumAdapters1, 10 is GetDesc1, 2 is Release.
            nint card;
            if (((delegate* unmanaged<nint, uint, nint*, int>)Method(factory, 12))(factory, (uint)i, &card) < 0) break;
            DXGI_ADAPTER_DESC1 about;
            if (((delegate* unmanaged<nint, DXGI_ADAPTER_DESC1*, int>)Method(card, 10))(card, &about) >= 0 && (about.Flags & 2 /* drawn by the CPU */) == 0)
                cards.Add((i, new string(about.Description).Trim()));
            Release(card);
        }
        Release(factory);
        return cards;
    }

    private static void* Method(nint of, int position) => (*(void***)of)[position];
    private static void Release(nint of) => ((delegate* unmanaged<nint, uint>)Method(of, 2))(of);

    [DllImport("dxgi")] private static extern int CreateDXGIFactory1(in Guid id, out nint factory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid; // two 32-bit halves, and nothing here needs it
        public uint Flags;
    }
}
