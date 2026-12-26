using System.Runtime.InteropServices;

namespace BabaClips;

/// <summary>Windows pieces the upload menu needs: clipboard, file and folder pickers and video thumbnails.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class Shell
{
    // ---- clipboard -------------------------------------------------------

    [DllImport("user32", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint memory);

    public static bool CopyText(nint owner, string text)
    {
        for (var attempt = 0; !OpenClipboard(owner); attempt++) // another program may hold it briefly
        {
            if (attempt == 5) return false;
            Thread.Sleep(20);
        }
        try
        {
            EmptyClipboard();
            var memory = GlobalAlloc(2 /* moveable */, (nuint)(text.Length + 1) * 2);
            var p = GlobalLock(memory);
            Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
            Marshal.WriteInt16(p, text.Length * 2, 0);
            GlobalUnlock(memory);
            if (SetClipboardData(13 /* CF_UNICODETEXT */, memory) != 0) return true; // the clipboard owns it now
            GlobalFree(memory);
            return false;
        }
        finally { CloseClipboard(); }
    }

    // ---- file picker -----------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAME
    {
        public int lStructSize;
        public nint hwndOwner, hInstance;
        public string lpstrFilter;
        public nint lpstrCustomFilter;
        public int nMaxCustFilter, nFilterIndex;
        public nint lpstrFile;
        public int nMaxFile;
        public nint lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string lpstrTitle;
        public int Flags;
        public short nFileOffset, nFileExtension;
        public nint lpstrDefExt, lCustData, lpfnHook, lpTemplateName, pvReserved;
        public int dwReserved, FlagsEx;
    }

    [DllImport("comdlg32", CharSet = CharSet.Unicode)] private static extern bool GetOpenFileNameW(ref OPENFILENAME ofn);

    public static string? PickCsv(string title, nint owner = 0)
    {
        const int max = 2048;
        var buffer = Marshal.AllocHGlobal(max * 2);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            var ofn = new OPENFILENAME
            {
                lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                hwndOwner = owner,
                lpstrFilter = "CSV files\0*.csv\0All files\0*.*\0",
                nFilterIndex = 1,
                lpstrFile = buffer,
                nMaxFile = max,
                lpstrTitle = title,
                lpstrInitialDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Flags = 0x1000 | 0x800 | 0x8 | 0x80000 | 0x02000000, // must exist, keep cwd, Explorer style, not in Recent
            };
            return GetOpenFileNameW(ref ofn) ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static Task<string?> PickCsvAsync(nint owner, string title) => OnThreadOfItsOwn(() => PickCsv(title, owner));

    // ---- folder picker ---------------------------------------------------

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] private class FileOpenDialog;

    /// <summary>The whole IFileDialog in its own order, because COM calls methods by position. Unused ones have no signature.</summary>
    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes();
        void SetFileTypeIndex();
        void GetFileTypeIndex();
        void Advise();
        void Unadvise();
        void SetOptions(uint options);
        uint GetOptions();
        void SetDefaultFolder();
        void SetFolder(IShellItem folder);
        void GetFolder();
        void GetCurrentSelection();
        void SetFileName();
        void GetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel();
        IShellItem GetResult();
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint form);
    }

    [DllImport("shell32", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, in Guid iid, out IShellItem item);

    /// <summary>Windows' own folder window, in front of <paramref name="owner"/>. Null if it was cancelled.</summary>
    public static Task<string?> PickFolderAsync(nint owner, string title, string startIn) => OnThreadOfItsOwn(() => PickFolder(owner, title, startIn));

    private static Task<string?> OnThreadOfItsOwn(Func<string?> pick)
    {
        var picked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { picked.SetResult(pick()); }
            catch (Exception ex) { picked.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); // the window needs it
        thread.IsBackground = true; // so quitting doesn't wait for a choice
        thread.Start();
        return picked.Task;
    }

    private static string? PickFolder(nint owner, string title, string startIn)
    {
        const uint keepWorkingFolder = 0x8, pickFolders = 0x20, realFoldersOnly = 0x40, mustExist = 0x800;
        const uint filePath = 0x80058000;
        const int cancelled = unchecked((int)0x800704C7);

        var dialog = (IFileDialog)new FileOpenDialog();
        dialog.SetOptions(dialog.GetOptions() | keepWorkingFolder | pickFolders | realFoldersOnly | mustExist);
        dialog.SetTitle(title);
        dialog.SetOkButtonLabel("Use this folder");
        if (Directory.Exists(startIn))
        {
            SHCreateItemFromParsingName(startIn, 0, typeof(IShellItem).GUID, out IShellItem folder);
            dialog.SetFolder(folder);
        }
        var result = dialog.Show(owner);
        if (result == cancelled) return null;
        Marshal.ThrowExceptionForHR(result);
        return dialog.GetResult().GetDisplayName(filePath);
    }

    // ---- recycle bin -----------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public nint hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public nint hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    public static void Recycle(string path)
    {
        const ushort allowUndo = 0x40, noConfirmation = 0x10, silent = 0x4, noErrorUi = 0x400, warnIfPermanent = 0x4000;
        var op = new SHFILEOPSTRUCT { wFunc = 3 /* delete */, pFrom = path + "\0", fFlags = allowUndo | noConfirmation | silent | noErrorUi | warnIfPermanent };
        if (SHFileOperationW(ref op) != 0 || op.fAnyOperationsAborted != 0)
            throw new IOException("Windows couldn't move that clip to the Recycle Bin. Close anything that's using it and try again.");
    }

    // ---- thumbnail -------------------------------------------------------

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out nint bitmap);
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiplusStartupInput { public uint Version; public nint Callback; public int NoThread, NoCodecs; }

    [DllImport("shell32", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, in Guid iid, out IShellItemImageFactory item);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdiplus")] private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus")] private static extern void GdiplusShutdown(nint token);
    [DllImport("gdiplus")] private static extern int GdipCreateBitmapFromHBITMAP(nint hbitmap, nint palette, out nint bitmap);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] private static extern int GdipSaveImageToFile(nint image, string file, in Guid encoder, nint parameters);
    [DllImport("gdiplus")] private static extern int GdipDisposeImage(nint image);

    /// <summary>
    /// Asks Windows for the same thumbnail Explorer shows and returns it as a JPEG, or null if there
    /// isn't one. A clip still uploads without it.
    /// </summary>
    public static byte[]? VideoThumbnail(string path)
    {
        byte[]? jpeg = null;
        var thread = new Thread(() =>
        {
            try { jpeg = ReadThumbnail(path); }
            catch (Exception ex) when (ex is COMException or IOException or DllNotFoundException or EntryPointNotFoundException) { }
        });
        thread.SetApartmentState(ApartmentState.STA); // shell thumbnail handlers expect it
        thread.IsBackground = true;
        thread.Start();
        return thread.Join(TimeSpan.FromSeconds(15)) ? jpeg : null;
    }

    private static byte[]? ReadThumbnail(string path)
    {
        const int thumbnailOnly = 8, biggerSizeOk = 1;
        SHCreateItemFromParsingName(path, 0, typeof(IShellItemImageFactory).GUID, out IShellItemImageFactory item);
        if (item.GetImage(new SIZE { Width = 1280, Height = 720 }, thumbnailOnly | biggerSizeOk, out var hbitmap) != 0) return null;

        var file = Path.GetTempFileName();
        nint token = 0, image = 0;
        try
        {
            var input = new GdiplusStartupInput { Version = 1 };
            if (GdiplusStartup(out token, ref input, 0) != 0) return null;
            if (GdipCreateBitmapFromHBITMAP(hbitmap, 0, out image) != 0) return null;
            var jpegEncoder = new Guid("557cf401-1a04-11d3-9a73-0000f81ef32e");
            return GdipSaveImageToFile(image, file, jpegEncoder, 0) == 0 ? File.ReadAllBytes(file) : null;
        }
        finally
        {
            if (image != 0) GdipDisposeImage(image);
            if (token != 0) GdiplusShutdown(token);
            DeleteObject(hbitmap);
            File.Delete(file);
        }
    }
}
