using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace WinIsland;

/// <summary>
/// OLE drag and drop for the island: <see cref="IslandDropTarget"/> receives
/// files dragged from Explorer (or any app offering CF_HDROP), and
/// <see cref="FileDrag"/> starts a shell drag of tray files so they can be
/// dropped into folders, chats, upload fieldsâ€¦ Both run on the UI (STA) thread.
/// </summary>
internal static class DragDropNative
{
    public const int DROPEFFECT_NONE = 0, DROPEFFECT_COPY = 1, DROPEFFECT_MOVE = 2, DROPEFFECT_LINK = 4;
    public const short CF_HDROP = 15;

    [DllImport("ole32.dll")] public static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] public static extern int RegisterDragDrop(IntPtr hwnd, IDropTarget target);
    [DllImport("ole32.dll")] public static extern int RevokeDragDrop(IntPtr hwnd);
    [DllImport("ole32.dll")] public static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern uint DragQueryFile(IntPtr hDrop, uint index, StringBuilder? file, uint size);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHParseDisplayName(string name, IntPtr bindCtx, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    [DllImport("shell32.dll")]
    public static extern int SHCreateShellItemArrayFromIDLists(uint count, IntPtr[] pidls, out IShellItemArray items);

    [DllImport("shell32.dll")]
    public static extern int SHDoDragDrop(IntPtr hwnd, IDataObject data, IntPtr dropSource, int okEffects, out int effect);

    [DllImport("ole32.dll")] public static extern void CoTaskMemFree(IntPtr p);

    /// <summary>Paths in a CF_HDROP data object (empty when it carries no files).</summary>
    public static List<string> Files(IDataObject data)
    {
        var result = new List<string>();
        var fmt = new FORMATETC { cfFormat = CF_HDROP, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        try
        {
            if (data.QueryGetData(ref fmt) != 0) return result;
            data.GetData(ref fmt, out STGMEDIUM medium);
            try
            {
                uint n = DragQueryFile(medium.unionmember, 0xFFFFFFFF, null, 0);
                for (uint i = 0; i < n && i < 200; i++)
                {
                    uint len = DragQueryFile(medium.unionmember, i, null, 0);
                    var sb = new StringBuilder((int)len + 1);
                    DragQueryFile(medium.unionmember, i, sb, len + 1);
                    if (sb.Length > 0) result.Add(sb.ToString());
                }
            }
            finally { ReleaseStgMedium(ref medium); }
        }
        catch { }
        return result;
    }

    public static bool HasFiles(IDataObject data)
    {
        var fmt = new FORMATETC { cfFormat = CF_HDROP, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        try { return data.QueryGetData(ref fmt) == 0; } catch { return false; }
    }
}

[ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDropTarget
{
    [PreserveSig] int DragEnter([In] IDataObject data, int keys, POINTL pt, ref int effect);
    [PreserveSig] int DragOver(int keys, POINTL pt, ref int effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop([In] IDataObject data, int keys, POINTL pt, ref int effect);
}

[StructLayout(LayoutKind.Sequential)]
internal struct POINTL { public int x, y; }

[ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDropTargetHelper
{
    [PreserveSig] int DragEnter(IntPtr hwnd, IDataObject data, ref DPOINT pt, int effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int DragOver(ref DPOINT pt, int effect);
    [PreserveSig] int Drop(IDataObject data, ref DPOINT pt, int effect);
    [PreserveSig] int Show(bool show);
}

[StructLayout(LayoutKind.Sequential)]
internal struct DPOINT { public int x, y; }

[ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
internal class DragDropHelper { }

[ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemArray
{
    [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
    // remaining methods unused
}

/// <summary>
/// Receives drags over the island window. Callbacks run on the UI thread;
/// the shell helper draws the dragged files' image under the cursor.
/// </summary>
[ComVisible(true)]
internal sealed class IslandDropTarget : IDropTarget
{
    private readonly IntPtr _hwnd;
    private readonly Action<int, int> _enter;          // screen x, y
    private readonly Action<int, int> _over;
    private readonly Action _leave;
    private readonly Action<List<string>, int, int> _drop;
    private IDropTargetHelper? _helper;
    private bool _accept;

    public IslandDropTarget(IntPtr hwnd, Action<int, int> enter, Action<int, int> over, Action leave, Action<List<string>, int, int> drop)
    {
        _hwnd = hwnd;
        _enter = enter; _over = over; _leave = leave; _drop = drop;
        try { _helper = (IDropTargetHelper)new DragDropHelper(); } catch { _helper = null; }
    }

    private static int Effect(int allowed) =>
        (allowed & DragDropNative.DROPEFFECT_COPY) != 0 ? DragDropNative.DROPEFFECT_COPY
        : (allowed & DragDropNative.DROPEFFECT_LINK) != 0 ? DragDropNative.DROPEFFECT_LINK
        : DragDropNative.DROPEFFECT_NONE;

    public int DragEnter(IDataObject data, int keys, POINTL pt, ref int effect)
    {
        _accept = DragDropNative.HasFiles(data);
        effect = _accept ? Effect(effect) : DragDropNative.DROPEFFECT_NONE;
        var p = new DPOINT { x = pt.x, y = pt.y };
        try { _helper?.DragEnter(_hwnd, data, ref p, effect); } catch { }
        if (_accept) _enter(pt.x, pt.y);
        return 0;
    }

    public int DragOver(int keys, POINTL pt, ref int effect)
    {
        effect = _accept ? Effect(effect) : DragDropNative.DROPEFFECT_NONE;
        var p = new DPOINT { x = pt.x, y = pt.y };
        try { _helper?.DragOver(ref p, effect); } catch { }
        if (_accept) _over(pt.x, pt.y);
        return 0;
    }

    public int DragLeave()
    {
        try { _helper?.DragLeave(); } catch { }
        if (_accept) _leave();
        _accept = false;
        return 0;
    }

    public int Drop(IDataObject data, int keys, POINTL pt, ref int effect)
    {
        effect = _accept ? Effect(effect) : DragDropNative.DROPEFFECT_NONE;
        var p = new DPOINT { x = pt.x, y = pt.y };
        try { _helper?.Drop(data, ref p, effect); } catch { }
        if (_accept) _drop(DragDropNative.Files(data), pt.x, pt.y);
        _accept = false;
        return 0;
    }
}

/// <summary>Starts a shell drag of files (copy/link only, so originals never move).</summary>
internal static class FileDrag
{
    private static Guid BHID_DataObject = new("B8C0BD9F-ED24-455c-83E6-D5390C4FE8C4");
    private static Guid IID_IDataObject = new("0000010e-0000-0000-C000-000000000046");

    /// <summary>Blocks until the drop (OLE runs its own modal loop). Returns false when nothing could be dragged.</summary>
    public static bool Start(IntPtr hwnd, IReadOnlyList<string> paths)
    {
        var pidls = new List<IntPtr>();
        try
        {
            foreach (var p in paths)
                if (DragDropNative.SHParseDisplayName(p, IntPtr.Zero, out IntPtr pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
                    pidls.Add(pidl);
            if (pidls.Count == 0) return false;
            if (DragDropNative.SHCreateShellItemArrayFromIDLists((uint)pidls.Count, pidls.ToArray(), out var items) != 0) return false;
            try
            {
                if (items.BindToHandler(IntPtr.Zero, ref BHID_DataObject, ref IID_IDataObject, out object o) != 0) return false;
                var data = (IDataObject)o;
                // A null drop source makes the shell supply the default one (and the drag image).
                DragDropNative.SHDoDragDrop(hwnd, data, IntPtr.Zero,
                    DragDropNative.DROPEFFECT_COPY | DragDropNative.DROPEFFECT_LINK, out _);
                Marshal.ReleaseComObject(data);
                return true;
            }
            finally { Marshal.ReleaseComObject(items); }
        }
        catch { return false; }
        finally { foreach (var p in pidls) DragDropNative.CoTaskMemFree(p); }
    }
}
