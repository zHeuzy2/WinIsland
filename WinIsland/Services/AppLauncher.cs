using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WinIsland.Services;

/// <summary>
/// Brings an app forward from its AppUserModelId (what a toast notification
/// carries). An open window of the app is focused when one can be found;
/// otherwise the app is started through "shell:AppsFolder\&lt;AUMID&gt;", which
/// works for packaged and classic apps registered in Start (single-instance
/// apps then surface their existing window themselves).
/// </summary>
internal static class AppLauncher
{
    /// <summary>Focuses or launches the app. Returns immediately; the work runs on an STA thread.</summary>
    public static void Activate(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return;
        var t = new Thread(() =>
        {
            try { ActivateCore(aumid.Trim()); }
            catch (Exception ex) { ErrorLog.Write("open notification app", ex); }
        })
        { IsBackground = true, Name = "AppLauncher" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static void ActivateCore(string aumid)
    {
        // 1) A window that declares this AUMID (Chrome, Edge, UWP frames, many others).
        var hwnd = FindWindow(w => string.Equals(WindowAumid(w), aumid, StringComparison.OrdinalIgnoreCase));

        // 2) A window of the exe the Start entry points to (classic apps whose
        //    windows don't carry the AUMID themselves).
        if (hwnd == IntPtr.Zero && TargetExe(aumid) is { } exe)
            hwnd = FindWindow(w => string.Equals(ProcessPath(w), exe, StringComparison.OrdinalIgnoreCase));

        // Found: focus it and stop (relaunching would open a second window in apps like Chrome).
        if (hwnd != IntPtr.Zero) { Focus(hwnd); return; }

        // 3) Start it (or let it surface its running instance). Only for AUMIDs
        //    the shell resolves, so explorer never opens a random folder.
        if (!Resolves("shell:AppsFolder\\" + aumid)) return;
        AllowSetForegroundWindow(ASFW_ANY);
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + aumid) { UseShellExecute = false });
    }

    private static void Focus(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
    }

    /// <summary>First visible, uncloaked, top-level app window matching the predicate (z-order, front first).</summary>
    private static IntPtr FindWindow(Func<IntPtr, bool> match)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
            if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (!match(h)) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    // ---- window / process / shell lookups ----

    private static readonly PROPERTYKEY PKEY_AppUserModel_ID =
        new() { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
    private static readonly PROPERTYKEY PKEY_Link_TargetParsingPath =
        new() { fmtid = new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), pid = 2 };

    private static string? WindowAumid(IntPtr hwnd)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var obj) != 0 || obj is not IPropertyStore store) return null;
        try
        {
            var key = PKEY_AppUserModel_ID;
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.vt == VT_LPWSTR ? Marshal.PtrToStringUni(pv.p) : null; }
            finally { PropVariantClear(ref pv); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    /// <summary>The exe a Start entry launches, or null for packaged apps and shell hosts.</summary>
    private static string? TargetExe(string aumid)
    {
        var iid = typeof(IShellItem2).GUID;
        if (SHCreateItemFromParsingName("shell:AppsFolder\\" + aumid, IntPtr.Zero, ref iid, out var obj) != 0
            || obj is not IShellItem2 item) return null;
        try
        {
            var key = PKEY_Link_TargetParsingPath;
            if (item.GetString(ref key, out var p) != 0 || p == IntPtr.Zero) return null;
            string path;
            try { path = Marshal.PtrToStringUni(p) ?? ""; }
            finally { Marshal.FreeCoTaskMem(p); }
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
            // Hosts shared by many apps would match the wrong window.
            string name = Path.GetFileName(path);
            if (name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Update.exe", StringComparison.OrdinalIgnoreCase))
                return null;
            return Path.GetFullPath(path);
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    private static string? ProcessPath(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        IntPtr hp = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hp == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int len = sb.Capacity;
            return QueryFullProcessImageName(hp, 0, sb, ref len) ? sb.ToString(0, len) : null;
        }
        finally { CloseHandle(hp); }
    }

    private static bool Resolves(string parsingName)
    {
        var iid = typeof(IShellItem2).GUID;
        if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out var obj) != 0 || obj == null) return false;
        Marshal.ReleaseComObject(obj);
        return true;
    }

    // ---- interop ----

    private const int GW_OWNER = 4, GWL_EXSTYLE = -20, SW_RESTORE = 9, DWMWA_CLOAKED = 14;
    private const long WS_EX_TOOLWINDOW = 0x80;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, ASFW_ANY = unchecked((uint)-1);
    private const ushort VT_LPWSTR = 31;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt, r1, r2, r3;
        public IntPtr p;
        public IntPtr p2;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    // Only GetString is called; the slots before it keep the vtable order.
    [ComImport, Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        // IShellItem
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IntPtr ppsi);
        [PreserveSig] int GetDisplayName(uint sigdn, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attribs);
        [PreserveSig] int Compare(IntPtr psi, uint hint, out int order);
        // IShellItem2
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStoreWithCreateObject(int flags, IntPtr punk, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyStoreForKeys(IntPtr keys, uint count, int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(ref PROPERTYKEY key, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Update(IntPtr pbc);
        [PreserveSig] int GetProperty(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int GetCLSID(ref PROPERTYKEY key, out Guid clsid);
        [PreserveSig] int GetFileTime(ref PROPERTYKEY key, out long ft);
        [PreserveSig] int GetInt32(ref PROPERTYKEY key, out int i);
        [PreserveSig] int GetString(ref PROPERTYKEY key, out IntPtr psz);
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(IntPtr hp, uint flags, StringBuilder path, ref int size);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pv);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
}
