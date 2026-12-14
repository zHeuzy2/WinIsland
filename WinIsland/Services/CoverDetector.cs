using System.Runtime.InteropServices;
using System.Text;

namespace WinIsland.Services;

/// <summary>
/// Tells whether an app window sits under the island (a maximized or
/// full-screen window, or any window dragged up to the top edge), so the
/// closed island can shrink out of the way. Window changes arrive through
/// WinEvent hooks on the UI thread; the check itself is a cheap EnumWindows.
/// </summary>
internal sealed class CoverDetector : IDisposable
{
    private readonly IntPtr _self;
    private readonly WinEventProc _proc;
    private readonly List<IntPtr> _hooks = new();
    private string _lastHit = "";

    /// <summary>Set by the hooks; the UI loop runs <see cref="Check"/> when it sees it.</summary>
    public volatile bool Dirty = true;

    public CoverDetector(IntPtr self)
    {
        _self = self;
        _proc = OnEvent;
        // Foreground, move/size, minimize/restore; then show/hide/destroy/location.
        Hook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND);
        Hook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MINIMIZEEND);
        Hook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE);
        Hook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE);
        Hook(EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED);
    }

    private void Hook(uint min, uint max)
    {
        var h = SetWinEventHook(min, max, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        if (h != IntPtr.Zero) _hooks.Add(h);
    }

    private void OnEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Only whole top-level windows (location changes also fire for carets,
        // cursors and controls inside windows).
        if (idObject != OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (ev == EVENT_OBJECT_LOCATIONCHANGE && GetAncestor(hwnd, GA_ROOT) != hwnd) return;
        Dirty = true;
    }

    /// <summary>True when a visible app window overlaps <paramref name="band"/> (screen pixels).</summary>
    public bool Check(Native.RECT band)
    {
        Dirty = false;
        IntPtr hit = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (Covers(h, band)) { hit = h; return false; }
            return true;
        }, IntPtr.Zero);

        // Log what made the island shrink, once per change (helps with odd overlays).
        string desc = hit == IntPtr.Zero ? "" : ClassOf(hit);
        if (desc != _lastHit)
        {
            _lastHit = desc;
            ErrorLog.Info("cover", desc.Length == 0 ? "clear" : "covered by " + desc);
        }
        return hit != IntPtr.Zero;
    }

    private bool Covers(IntPtr h, Native.RECT band)
    {
        if (h == _self || !IsWindowVisible(h) || IsIconic(h)) return false;

        long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
        // Click-through overlays (GPU/recording HUDs) and tool windows (menus,
        // tooltips, other floating widgets) don't count.
        if ((ex & (WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW)) != 0) return false;

        // Suspended UWP frames and windows on other virtual desktops are cloaked.
        if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;

        string cls = ClassOf(h);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;

        // Visible frame (GetWindowRect includes the invisible resize border,
        // which pokes 8 px past the screen on maximized windows).
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r, Marshal.SizeOf<Native.RECT>()) != 0
            && !GetWindowRect(h, out r)) return false;

        if (r.right - r.left < 100 || r.bottom - r.top < 40) return false;
        return r.left < band.right && r.right > band.left && r.top < band.bottom && r.bottom > band.top;
    }

    private static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(128);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public void Dispose()
    {
        foreach (var h in _hooks) UnhookWinEvent(h);
        _hooks.Clear();
    }

    // ---- interop ----
    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint EVENT_OBJECT_CLOAKED = 0x8017;
    private const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0;
    private const uint GA_ROOT = 2;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x20;
    private const long WS_EX_TOOLWINDOW = 0x80;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Native.RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out Native.RECT value, int size);
}
