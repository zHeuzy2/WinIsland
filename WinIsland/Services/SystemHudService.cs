using System.Management;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace WinIsland.Services;

/// <summary>
/// Surfaces a macOS-style HUD on the island when the system volume or screen
/// brightness changes. Volume is read through the Core Audio COM API
/// (<see cref="IAudioEndpointVolume"/>); brightness through WMI
/// (<c>WmiMonitorBrightness</c>), which only exists on laptop internal panels —
/// when it's absent the brightness HUD simply never fires.
/// </summary>
public sealed class SystemHudService
{
    private readonly AppState _state;
    private readonly Action _notify;

    private IAudioEndpointVolume? _endpoint;
    private float _lastVolume = -1f;
    private bool _lastMute;
    private int _lastBrightness = -1;
    private bool _primedVolume;   // skip the very first reading (baseline)

    public SystemHudService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start()
    {
        _ = Task.Run(VolumeLoopAsync);
        _ = Task.Run(StartBrightness);
    }

    // ---- Volume (Core Audio, event-driven) ----

    private IMMDeviceEnumerator? _enumerator;
    private string _deviceId = "";
    private VolumeCallback? _callback;
    private DateTime _lastDeviceCheck = DateTime.MinValue;

    private async Task VolumeLoopAsync()
    {
        while (true)
        {
            try
            {
                // Re-acquire when the default output changes (headphones, HDMI…),
                // so the slider and HUD follow whatever is actually playing.
                if (_endpoint == null || DateTime.UtcNow - _lastDeviceCheck > TimeSpan.FromSeconds(2))
                    CheckDefaultDevice();
                if (_endpoint != null)
                {
                    if (DateTime.UtcNow - _lastResolve > TimeSpan.FromSeconds(1)) ResolveAppSessions();
                    ApplyPending();
                    PollVolume();
                    PublishScopedVolume();
                }
            }
            catch { /* keep going; the device may be mid-switch */ }

            // Master volume/mute changes (keys, mixer, other apps) wake us right
            // away through the endpoint callback; the timeout only covers per-app
            // session volumes and the device check.
            await _volumeSignal.WaitAsync(1000);
        }
    }

    /// <summary>Acquires the current default render device if it differs from the one in use.</summary>
    private void CheckDefaultDevice()
    {
        _lastDeviceCheck = DateTime.UtcNow;
        _enumerator ??= (IMMDeviceEnumerator)new MMDeviceEnumerator();
        if (_enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out IMMDevice device) != 0 || device == null)
        {
            ReleaseDevice(); // no output device at all
            return;
        }
        try
        {
            device.GetId(out string id);
            if (_endpoint != null && id == _deviceId) return;

            ReleaseDevice();
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out object o) != 0) return;
            _endpoint = (IAudioEndpointVolume)o;
            try
            {
                var sid = typeof(IAudioSessionManager2).GUID;
                if (device.Activate(ref sid, 0x17, IntPtr.Zero, out object sm) == 0)
                    _sessionManager = (IAudioSessionManager2)sm;
            }
            catch { /* per-app volume unavailable; master still works */ }

            _callback ??= new VolumeCallback(Wake);
            try { _endpoint.RegisterControlChangeNotify(_callback); } catch { }

            _deviceId = id;
            _primedVolume = false;           // new device: don't flash the HUD for its level
            _lastResolve = DateTime.MinValue; // find the player's sessions on this device
        }
        finally { Release(device); }
    }

    private void ReleaseDevice()
    {
        if (_endpoint != null && _callback != null)
            try { _endpoint.UnregisterControlChangeNotify(_callback); } catch { }
        Release(_endpoint);
        _endpoint = null;
        foreach (var v in _appVolumes) Release(v);
        _appVolumes.Clear();
        Release(_sessionManager);
        _sessionManager = null;
        _deviceId = "";
    }

    /// <summary>Endpoint volume callback; fires on a Core Audio worker thread.</summary>
    [ComVisible(true)]
    public sealed class VolumeCallback : IAudioEndpointVolumeCallback
    {
        private readonly Action _wake;
        public VolumeCallback(Action wake) => _wake = wake;
        public int OnNotify(IntPtr notifyData) { _wake(); return 0; }
    }

    [ComVisible(true), Guid("657804FA-D6AD-4496-8A60-352752AF4F89"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr notifyData);
    }

    // ---- per-app volume (the media player's own audio sessions) ----

    private IAudioSessionManager2? _sessionManager;
    private readonly List<ISimpleAudioVolume> _appVolumes = new();
    private DateTime _lastResolve = DateTime.MinValue;
    private readonly Dictionary<uint, string> _procNames = new();
    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    /// <summary>
    /// Finds the audio sessions that belong to the app driving the current media
    /// session (matched by process name / package against its AppUserModelId).
    /// When nothing matches, the slider falls back to the master volume.
    /// </summary>
    private void ResolveAppSessions()
    {
        _lastResolve = DateTime.UtcNow;
        foreach (var v in _appVolumes) Release(v);
        _appVolumes.Clear();

        string aumid = _state.Media.HasSession ? _state.Media.SourceApp : "";
        if (_sessionManager == null || string.IsNullOrWhiteSpace(aumid)) return;

        // "Spotify.exe" -> "spotify"; "Chrome" -> "chrome";
        // "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" -> package "spotifyab.spotifymusic".
        string? package = null, exe;
        int bang = aumid.IndexOf('!');
        if (bang > 0)
        {
            string family = aumid[..bang];
            int us = family.IndexOf('_');
            package = (us > 0 ? family[..us] : family).ToLowerInvariant();
            exe = aumid[(bang + 1)..].ToLowerInvariant();
        }
        else
        {
            exe = Path.GetFileNameWithoutExtension(aumid).ToLowerInvariant();
        }

        if (_sessionManager.GetSessionEnumerator(out var en) != 0 || en == null) return;
        try
        {
            en.GetCount(out int count);
            var active = new List<(ISimpleAudioVolume vol, string proc)>();
            for (int i = 0; i < count; i++)
            {
                if (en.GetSession(i, out object o) != 0 || o == null) continue;
                bool keep = false;
                try
                {
                    var ctl = (IAudioSessionControl2)o;
                    if (ctl.IsSystemSoundsSession() == 0) continue; // S_OK = system sounds
                    ctl.GetProcessId(out uint pid);
                    if (pid == 0 || pid == OwnPid) continue;
                    string proc = ProcessName(pid);
                    string ident = "";
                    if (ctl.GetSessionIdentifier(out IntPtr p) == 0 && p != IntPtr.Zero)
                    {
                        ident = (Marshal.PtrToStringUni(p) ?? "").ToLowerInvariant();
                        Marshal.FreeCoTaskMem(p);
                    }

                    bool match = proc == exe
                        || ident.Contains("\\" + exe + ".exe")
                        || (package != null && ident.Contains(package));
                    if (match)
                    {
                        _appVolumes.Add((ISimpleAudioVolume)o);
                        keep = true;
                    }
                    else if (ctl.GetState(out int st) == 0 && st == 1 /* active */)
                    {
                        active.Add(((ISimpleAudioVolume)o, proc));
                        keep = true;
                    }
                }
                catch { }
                finally { if (!keep) Release(o); }
            }

            // AUMIDs that don't name the exe (e.g. Firefox uses a hash): if exactly
            // one app is producing sound, that's almost certainly the player.
            if (_appVolumes.Count == 0 && active.Select(a => a.proc).Distinct().Count() == 1)
                _appVolumes.AddRange(active.Select(a => a.vol));
            else
                foreach (var a in active) Release(a.vol);
        }
        finally { Release(en); }
    }

    private string ProcessName(uint pid)
    {
        if (_procNames.TryGetValue(pid, out var n)) return n;
        try { n = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); }
        catch { n = ""; }
        if (_procNames.Count > 200) _procNames.Clear();
        _procNames[pid] = n;
        return n;
    }

    private static void Release(object? o)
    {
        try { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
    }

    /// <summary>Publishes the app's volume when scoped, otherwise the master read by PollVolume.</summary>
    private void PublishScopedVolume()
    {
        if (_appVolumes.Count == 0) { _state.VolumeIsApp = false; return; }
        try
        {
            _appVolumes[0].GetMasterVolume(out float v);
            _appVolumes[0].GetMute(out bool m);
            _state.Volume = v;
            _state.Muted = m;
            _state.VolumeIsApp = true;
        }
        catch
        {
            // Session went away (app closed): re-resolve on the next tick.
            _lastResolve = DateTime.MinValue;
            _state.VolumeIsApp = false;
        }
    }

    // Volume changes requested from the UI are applied on the polling thread so
    // the COM endpoint is only ever used from one (MTA) thread, in order.
    private readonly SemaphoreSlim _volumeSignal = new(0, 1);
    private float _pendingVolume = float.NaN;
    private int _pendingMuteToggle;
    private long _suppressHudUntil;
    private static Guid _eventContext = Guid.NewGuid();

    /// <summary>Sets the master volume (0..1). Thread-safe; latest call wins.</summary>
    public void SetVolume(float level)
    {
        Volatile.Write(ref _pendingVolume, Math.Clamp(level, 0f, 1f));
        Wake();
    }

    /// <summary>Toggles master mute. Thread-safe.</summary>
    public void ToggleMute()
    {
        Interlocked.Exchange(ref _pendingMuteToggle, 1);
        Wake();
    }

    private void Wake()
    {
        try { _volumeSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private void ApplyPending()
    {
        if (_endpoint == null) return;
        float v = Interlocked.Exchange(ref _pendingVolume, float.NaN);
        bool toggle = Interlocked.Exchange(ref _pendingMuteToggle, 0) == 1;
        if (float.IsNaN(v) && !toggle) return;

        // Changes made from inside the island shouldn't also pop the HUD.
        Interlocked.Exchange(ref _suppressHudUntil, DateTime.UtcNow.AddMilliseconds(900).Ticks);

        // Scoped to the media app: only its sessions change, master stays put.
        if (_appVolumes.Count > 0)
        {
            try
            {
                bool muted = false;
                if (toggle) _appVolumes[0].GetMute(out muted);
                foreach (var sv in _appVolumes)
                {
                    if (!float.IsNaN(v))
                    {
                        sv.SetMasterVolume(v, ref _eventContext);
                        if (v > 0.001f) sv.SetMute(false, ref _eventContext);
                    }
                    if (toggle) sv.SetMute(!muted, ref _eventContext);
                }
                return;
            }
            catch { _lastResolve = DateTime.MinValue; /* fall through to master */ }
        }

        if (!float.IsNaN(v))
        {
            _endpoint.SetMasterVolumeLevelScalar(v, ref _eventContext);
            if (v > 0.001f) _endpoint.SetMute(false, ref _eventContext);
        }
        if (toggle)
        {
            _endpoint.GetMute(out bool m);
            _endpoint.SetMute(!m, ref _eventContext);
        }
    }

    private void PollVolume()
    {
        if (_endpoint == null) return;
        if (_endpoint.GetMasterVolumeLevelScalar(out float vol) != 0) return;
        _endpoint.GetMute(out bool mute);
        if (_appVolumes.Count == 0)
        {
            if (Math.Abs(_state.Volume - vol) > 0.001f || _state.Muted != mute) _notify(); // keep an open slider in sync
            _state.Volume = vol;
            _state.Muted = mute;
        }

        // Prime on the first read so we don't flash a HUD at startup.
        if (!_primedVolume)
        {
            _lastVolume = vol;
            _lastMute = mute;
            _primedVolume = true;
            return;
        }

        bool changed = Math.Abs(vol - _lastVolume) > 0.005f || mute != _lastMute;
        _lastVolume = vol;
        _lastMute = mute;
        if (!changed) return;
        if (!_state.Settings.AlertVolume) return;
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _suppressHudUntil)) { _notify(); return; }

        string icon = mute || vol <= 0.001f ? "\uE74F"      // muted
            : vol < 0.33f ? "\uE993"                          // low
            : vol < 0.66f ? "\uE994"                          // medium
            : "\uE995";                                       // high
        string title = mute ? Loc.T("hud.muted") : Loc.T("hud.volume");

        ShowHud(icon, title, mute ? 0f : vol, new SKColor(10, 132, 255));
    }

    // ---- Brightness (WMI events) ----

    private ManagementEventWatcher? _brightnessWatcher;

    private void StartBrightness()
    {
        // Probe once: if the WMI class isn't there (desktop / external monitor),
        // give up quietly so we never show a brightness HUD that can't change.
        int level = ReadBrightness();
        if (level < 0) return;
        _lastBrightness = level;

        try
        {
            // WMI pushes an event when the panel brightness changes, instead of
            // us running a (relatively expensive) WMI query several times a second.
            _brightnessWatcher = new ManagementEventWatcher(new ManagementScope("root\\WMI"),
                new EventQuery("SELECT * FROM WmiMonitorBrightnessEvent"));
            _brightnessWatcher.EventArrived += (_, e) =>
            {
                try { OnBrightness(Convert.ToInt32(e.NewEvent["Brightness"])); }
                catch { }
            };
            _brightnessWatcher.Start();
        }
        catch
        {
            // Events unavailable: fall back to a slow poll.
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    await Task.Delay(1000);
                    try { int l = ReadBrightness(); if (l >= 0) OnBrightness(l); } catch { }
                }
            });
        }
    }

    private void OnBrightness(int level)
    {
        if (level == _lastBrightness) return;
        _lastBrightness = level;
        if (!_state.Settings.AlertBrightness) return;

        ShowHud("\uE706", Loc.T("hud.brightness"), level / 100f, new SKColor(255, 159, 10));
    }

    /// <summary>Current brightness 0..100, or -1 when WMI brightness isn't available.</summary>
    private static int ReadBrightness()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (var o in searcher.Get())
                return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch { }
        return -1;
    }

    private void ShowHud(string icon, string title, float progress, SKColor accent)
    {
        _state.SetAlert(new AlertInfo
        {
            Icon = icon,
            Title = title,
            Accent = accent,
            Progress = Math.Clamp(progress, 0f, 1f),
        }, 1800);
        _notify();
    }

    // ---- Core Audio COM plumbing ----

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        // remaining methods unused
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
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr value, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingParam);
        [PreserveSig] int SetGroupingParam(IntPtr guid, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private enum EDataFlow { eRender, eCapture, eAll }
    private enum ERole { eConsole, eMultimedia, eCommunications }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppDevice);
        // remaining methods unused
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig]
        int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        // remaining methods unused
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IAudioEndpointVolumeCallback client);
        [PreserveSig]
        int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback client);
        [PreserveSig]
        int GetChannelCount(out int channelCount);
        [PreserveSig]
        int SetMasterVolumeLevel(float level, ref Guid eventContext);
        [PreserveSig]
        int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig]
        int GetMasterVolumeLevel(out float level);
        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig]
        int SetChannelVolumeLevel(uint channelNumber, float level, ref Guid eventContext);
        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint channelNumber, float level, ref Guid eventContext);
        [PreserveSig]
        int GetChannelVolumeLevel(uint channelNumber, out float level);
        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint channelNumber, out float level);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
        // remaining methods unused
    }
}
