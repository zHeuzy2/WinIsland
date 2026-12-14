using System.Runtime.InteropServices;
using SkiaSharp;

namespace WinIsland.Services;

/// <summary>
/// App icons through the shell: "shell:AppsFolder\&lt;AppUserModelId&gt;" resolves
/// any app registered in Start (packaged or classic desktop), and
/// IShellItemImageFactory renders its icon at the requested size. Used where
/// WinRT's AppInfo.GetLogo comes back empty (all classic desktop apps).
/// </summary>
internal static class ShellIcon
{
    // Shell image extraction is only reliable on an STA thread: calls from the
    // (MTA) thread pool fail now and then. One dedicated STA worker runs them in order.
    private static readonly System.Collections.Concurrent.BlockingCollection<Action> Queue = new();

    static ShellIcon()
    {
        var t = new Thread(() => { foreach (var job in Queue.GetConsumingEnumerable()) { try { job(); } catch { } } })
        { IsBackground = true, Name = "ShellIcon" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static Task<SKImage?> OnSta(Func<SKImage?> work)
    {
        var tcs = new TaskCompletionSource<SKImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() => { try { tcs.SetResult(work()); } catch { tcs.SetResult(null); } });
        return tcs.Task;
    }

    public static Task<SKImage?> FromAumidAsync(string aumid, int size) => OnSta(() => FromAumid(aumid, size));
    public static Task<SKImage?> FromPathAsync(string path, int size) => OnSta(() => FromPath(path, size));
    public static SKImage? FromAumid(string aumid, int size)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return null;
        return Render("shell:AppsFolder\\" + aumid, size, SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY);
    }

    /// <summary>Thumbnail of a file (image/video/PDF preview) or its icon when it has none.</summary>
    public static SKImage? FromPath(string path, int size) =>
        string.IsNullOrWhiteSpace(path) ? null
        : Render(path, size, SIIGBF_BIGGERSIZEOK) ?? Render(path, size, SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY);

    private static SKImage? Render(string parsingName, int size, int flags)
    {
        IntPtr hbmp = IntPtr.Zero;
        object? item = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out item) != 0 || item == null)
                return null;
            var factory = (IShellItemImageFactory)item;
            if (factory.GetImage(new SIZE { cx = size, cy = size }, flags, out hbmp) != 0 || hbmp == IntPtr.Zero)
                return null;
            return FromHBitmap(hbmp);
        }
        catch { return null; }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }
    }

    private static SKImage? FromHBitmap(IntPtr hbmp)
    {
        if (GetObject(hbmp, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0) return null;
        int w = bm.bmWidth, h = bm.bmHeight;
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, // top-down
            biPlanes = 1, biBitCount = 32,
        };
        var pixels = new byte[w * h * 4];
        IntPtr dc = GetDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, hbmp, 0, (uint)h, pixels, ref bmi, 0) == 0) return null;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }

        // Icons come with per-pixel alpha (already premultiplied). A bitmap
        // without any alpha would be fully transparent: make it opaque instead.
        bool anyAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { anyAlpha = true; break; }
        if (!anyAlpha) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        return SKImage.FromPixelCopy(info, pixels, w * 4);
    }

    private const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bmi, uint usage);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
}
