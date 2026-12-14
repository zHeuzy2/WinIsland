using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace WinIsland.Services;

/// <summary>
/// Detects apps recording from a microphone, in real time, through Core Audio:
/// every capture endpoint's audio sessions are enumerated once a second and an
/// active one means that process is capturing right now. Publishes the app names
/// to AppState (drives the orange privacy dot) and raises an alert when
/// recording starts.
/// </summary>
public sealed class MicService
{
    private readonly AppState _state;
    private readonly Action _notify;
    private static readonly uint OwnPid = (uint)Environment.ProcessId;
    private readonly Dictionary<uint, string> _names = new();
    private int _idlePolls;

    public MicService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start()
    {
        var t = new Thread(Loop) { IsBackground = true, Name = "MicService" };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
    }

    private void Loop()
    {
        IMMDeviceEnumerator? en = null;
        try { en = (IMMDeviceEnumerator)new MMDeviceEnumerator(); }
        catch { return; } // no Core Audio

        while (true)
        {
            try { Publish(Scan(en)); }
            catch { }
            Thread.Sleep(1000);
        }
    }

    private List<string> Scan(IMMDeviceEnumerator en)
    {
        var apps = new List<string>();
        if (en.EnumAudioEndpoints(EDataFlow.eCapture, 1 /* DEVICE_STATE_ACTIVE */, out var devices) != 0 || devices == null)
            return apps;
        try
        {
            devices.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (devices.Item(i, out var device) != 0 || device == null) continue;
                try { ScanDevice(device, apps); }
                finally { Release(device); }
            }
        }
        finally { Release(devices); }
        return apps;
    }

    private void ScanDevice(IMMDevice device, List<string> apps)
    {
        var iid = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(ref iid, 0x17, IntPtr.Zero, out object o) != 0 || o == null) return;
        var mgr = (IAudioSessionManager2)o;
        try
        {
            if (mgr.GetSessionEnumerator(out var sessions) != 0 || sessions == null) return;
            try
            {
                sessions.GetCount(out int n);
                for (int i = 0; i < n; i++)
                {
                    if (sessions.GetSession(i, out object so) != 0 || so == null) continue;
                    try
                    {
                        var ctl = (IAudioSessionControl2)so;
                        if (ctl.GetState(out int st) != 0 || st != 1 /* AudioSessionStateActive */) continue;
                        if (ctl.GetProcessId(out uint pid) != 0 || pid == 0 || pid == OwnPid) continue;
                        string name = AppName(pid);
                        if (name.Length > 0 && !apps.Contains(name)) apps.Add(name);
                    }
                    catch { }
                    finally { Release(so); }
                }
            }
            finally { Release(sessions); }
        }
        finally { Release(mgr); }
    }

    private void Publish(List<string> apps)
    {
        bool was = _state.MicInUse;
        if (apps.Count == 0)
        {
            // Two quiet polls in a row before clearing, so a stream restart
            // (device switch, call reconnect) doesn't blink the dot.
            if (!was || ++_idlePolls < 2) return;
            _state.MicApps = Array.Empty<string>();
            _state.MicInUse = false;
            _notify();
            return;
        }

        _idlePolls = 0;
        var prev = _state.MicApps;
        bool changed = !was || prev.Length != apps.Count || prev.Except(apps).Any();
        if (!changed) return;
        _state.MicApps = apps.ToArray();
        _state.MicInUse = true;

        // Alert when recording starts, or another app joins in.
        var added = apps.Except(prev).ToList();
        if (added.Count > 0 && _state.Settings.AlertMic)
        {
            _state.SetAlert(new AlertInfo
            {
                Icon = "\uE720", // microphone
                Title = Loc.T("mic.inuse"),
                Subtitle = string.Join(", ", added),
                Accent = new SKColor(255, 159, 10),
            }, 3500);
        }
        _notify();
    }

    /// <summary>Friendly app name ("Discord", "Google Chrome"), falling back to the process name.</summary>
    private string AppName(uint pid)
    {
        if (_names.TryGetValue(pid, out var n)) return n;
        n = "";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            n = p.ProcessName;
            try
            {
                string? desc = p.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 40) n = desc.Trim();
            }
            catch { /* elevated or protected process: keep the process name */ }
        }
        catch { }
        if (_names.Count > 100) _names.Clear();
        _names[pid] = n;
        return n;
    }

    private static void Release(object? o)
    {
        try { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
    }

    // ---- Core Audio COM plumbing ----

    private enum EDataFlow { eRender, eCapture, eAll }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IMMDeviceCollection devices);
        // remaining methods unused
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        // remaining methods unused
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(IntPtr guid, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }
}
