using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;
using WinIsland.Services;
using static WinIsland.Native;

namespace WinIsland;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Dev aid: `WinIsland.exe --snapshot <dir>` renders every view to PNGs
        // offscreen (no window) so design changes can be reviewed quickly.
        if (args.Length >= 1 && args[0] == "--bench")
        {
            Snapshot.Bench();
            return;
        }
        if (args.Length >= 4 && args[0] == "--demo")
        {
            Demo.Run(args[1], args[2], args[3]);
            return;
        }
        if (args.Length >= 2 && args[0] == "--snapshot")
        {
            Snapshot.Run(args[1]);
            return;
        }

        // One island per user session: a second launch (manual start on top of
        // start-with-Windows, a double click…) exits instead of stacking another.
        using var single = new Mutex(initiallyOwned: true, @"Local\WinIsland.SingleInstance", out bool isFirst);
        if (!isFirst) return;

        new IslandApp().Run();
        GC.KeepAlive(single);
    }
}

internal sealed class IslandApp : IIslandActions
{
    // Logical layout lives in Layout.cs (shared with the renderer).
    private const float WinW = Layout.WinW, WinH = Layout.WinH;
    private const float TopMargin = Layout.TopMargin;

    private IntPtr _hwnd, _memDC, _dib, _bits;
    private SKSurface? _surface;
    private int _winX, _winY, _pw, _ph;
    private float _scale = 1f;

    private readonly AppState _state = new();
    private Renderer _renderer = null!;
    private MediaService _media = null!;
    private PomodoroTimer _timer = null!;
    private NotificationService _notifications = null!;
    private CameraService _camera = null!;
    private UpdateService _updates = null!;
    private SystemHudService _hud = null!;
    private BatteryService _battery = null!;
    private ConnectivityService _connectivity = null!;
    private WeatherService _weather = null!;
    private MonitorService _monitor = null!;
    private CalendarService _calendar = null!;
    private LyricsService _lyrics = null!;
    private MicService _mic = null!;
    private DownloadService _downloads = null!;
    private AiService _ai = null!;
    private const int AiHotkeyId = 0xA1;
    private bool _aiHotkeyRegistered;
    private bool _clipListener;

    // GitHub update state. _pendingUpdate is set from a background task and read
    // on the UI thread when building the tray menu; _updating guards against
    // kicking off a second download while one is in flight.
    private volatile UpdateService.UpdateInfo? _pendingUpdate;
    private volatile bool _updating;

    private readonly Spring _sw = new(220, 24);
    private readonly Spring _sh = new(220, 24);
    private readonly Spring _sExp = new(200, 26);
    private readonly Spring _sTop = new(220, 24); // pill top inside the window (floating minimal bar hugs the edge)

    // Shrinks the closed island while a window sits under it (minimal mode).
    private CoverDetector? _cover;
    private double _coverCheckedAt = -1;
    private const double CoverCheckSec = 0.12;

    private readonly List<HitRegion> _regions = new();
    private HitRegion? _drag;

    // Software double-click detection for "pin via double-click on empty area".
    // The window class isn't registered with CS_DBLCLKS, so we track the last
    // click ourselves. _lastEmptyClickTicks == 0 means "no pending first click".
    private long _lastEmptyClickTicks;
    private float _lastEmptyClickX, _lastEmptyClickY;
    private const long DoubleClickTicks = 400 * TimeSpan.TicksPerMillisecond;
    private const float DoubleClickSlopPx = 6f;

    // Auto-collapse a click-expanded panel after a few idle seconds. The timer
    // is paused while the cursor is over the panel; 0 means "not armed".
    private long _clickIdleSinceTicks;
    // A notification was clicked open: keep the island compact until the pointer leaves.
    private volatile bool _heldByClick;
    private const long ClickIdleTicks = 5000 * TimeSpan.TicksPerMillisecond;
    private volatile bool _needsRender = true;
    private float _pillL, _pillT, _pillR, _pillB;
    private WndProc _wndProcDelegate = null!;

    // Low-level keyboard hook, installed only while the inline task composer is
    // open so we can capture typing without the (NOACTIVATE) island taking focus.
    private IntPtr _kbHook;
    private HookProc? _kbProc;

    // Low-level mouse hook, installed only while the island is click-expanded (and
    // not pinned) so a click anywhere outside the pill collapses it again.
    //
    // A WH_MOUSE_LL hook is dispatched on the thread that installed it, and the OS
    // stalls EVERY system mouse event until that thread services the callback. The
    // render thread sleeps 16ms per frame and renders while expanded, which would
    // make the whole cursor lag. So we host the hook on a dedicated thread whose
    // only job is to pump messages, keeping it responsive in microseconds.
    private IntPtr _mouseHook;
    private HookProc? _mouseProc;
    private Thread? _mouseHookThread;
    private uint _mouseHookThreadId;
    private bool _mouseHookWanted;

    // System tray icon (right-click to quit). Kept as a field so we can remove
    // it on shutdown.
    private NOTIFYICONDATA _trayIcon;
    private bool _trayAdded;
    private IntPtr _appIcon;

    // File tray drag and drop (UI thread).
    private IslandDropTarget? _dropTarget;
    private ViewKind? _viewBeforeDrop;
    private HitRegion? _pendingDragOut;   // pressed tray tile: click on release, or drag on move
    private float _pressX, _pressY;
    private bool _draggingOut;

    private LocalSendService _localSend = null!;
    private WinIsland.QuickShare.QuickShareService _quickShare = null!;

    // Work posted from background threads to run on the UI thread (RunLoop drains it).
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _uiQueue = new();

    private void RunOnUi(Action a)
    {
        _uiQueue.Enqueue(a);
        PostMessage(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
    }

    public void Run()
    {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        timeBeginPeriod(1); // 1 ms timer resolution for the fallback frame pacing
        DragDropNative.OleInitialize(IntPtr.Zero); // drag and drop needs OLE on this (STA) thread

        _state.Settings = AppSettings.Load();
        Loc.Lang = _state.Settings.Language;
        _state.LyricsOpen = _state.Settings.LyricsOpen;

        IntPtr hInstance = GetModuleHandle(null);
        _appIcon = LoadAppIcon();
        _wndProcDelegate = WindowProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = _wndProcDelegate,
            hInstance = hInstance,
            hCursor = LoadCursor(IntPtr.Zero, IDC_ARROW),
            hIcon = _appIcon,
            hIconSm = _appIcon,
            lpszClassName = "WinIslandClass",
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            "WinIslandClass", "Dynamic Island", WS_POPUP,
            0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) return;

        Action notify = () =>
        {
            _needsRender = true;
            PostMessage(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
        };

        _renderer = new Renderer(_state, this);
        _media = new MediaService(_state, notify);
        _timer = new PomodoroTimer(_state, notify);
        _notifications = new NotificationService(_state, notify);
        _camera = new CameraService(_state, notify);
        _updates = new UpdateService();
        _hud = new SystemHudService(_state, notify);
        _battery = new BatteryService(_state, notify);
        _connectivity = new ConnectivityService(_state, notify);
        _weather = new WeatherService(_state, notify);
        _monitor = new MonitorService(_state);
        _calendar = new CalendarService(_state, notify);
        _lyrics = new LyricsService(_state, notify);
        _media.TrackChanged += _lyrics.OnTrackChanged;
        // Over a window the island is a thin bar; a new song shows it for a moment.
        _media.TrackChanged += _ => RunOnUi(() =>
        {
            if (_state.Covered) _state.PeekUntilTicks = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(4).Ticks;
        });
        _mic = new MicService(_state, notify);
        _downloads = new DownloadService(_state, notify);
        _state.Tray = new TrayStore(notify);
        _localSend = new LocalSendService(_state, notify);
        // Files received from a phone also go on the tray.
        _localSend.Received += (paths, _) => RunOnUi(() => _state.Tray?.Add(paths));
        _quickShare = new WinIsland.QuickShare.QuickShareService(_state, notify);
        _quickShare.Received += (paths, _) => RunOnUi(() => _state.Tray?.Add(paths));
        _quickShare.TextReceived += text => RunOnUi(() =>
        {
            if (ClipboardHistory.WriteToClipboard(_hwnd, text)) _state.ShowToast("\uE8C8", Loc.T("qs.textcopied"));
        });
        _dropTarget = new IslandDropTarget(_hwnd, OnDropEnter, OnDropOver, OnDropLeave, OnDrop);        DragDropNative.RegisterDragDrop(_hwnd, _dropTarget);
        _state.Clipboard.SetPersist(_state.Settings.ClipboardPersist);
        _state.Notifications = new NotificationHistory(notify);
        _state.Notifications.SetPersist(_state.Settings.NotificationsPersist);

        BuildSurface();
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        _cover = new CoverDetector(_hwnd);

        AddTrayIcon();

        _media.Start();
        _notifications.Start();
        _hud.Start();
        _battery.Start();
        _connectivity.Start();
        _weather.Start();
        _monitor.Start();
        _calendar.Start();
        _mic.Start();
        _downloads.Start();
        _localSend.Start();
        _quickShare.Start();

        // Clipboard history: the OS posts WM_CLIPBOARDUPDATE on every change.
        _clipListener = AddClipboardFormatListener(_hwnd);
        _state.ClipText = ClipPreview();

        // AI assistant: answers that finish while the island is closed get an alert.
        _ai = new AiService(_state, notify);
        _ai.RouteDetected += (accountId, url, route) => RunOnUi(() =>
        {
            var acc = _state.Settings.AiAccounts.FirstOrDefault(a => a.Id == accountId);
            if (acc == null || acc.ApiUrl != url) return;
            acc.RouteUrl = url;
            acc.RouteBase = route.Base;
            acc.RouteAnthropic = route.Anthropic;
            acc.RouteBearer = route.Bearer;
            _state.Settings.Save();
            ErrorLog.Info("assistant", $"route {route.ChatUrl} (bearer={route.Bearer})");
        });
        // The pool answered with another account: it becomes the one in use.
        _ai.AccountSwitched += (provider, id) => RunOnUi(() =>
        {
            _state.Settings.AiActive[provider.ToString()] = id;
            _state.Settings.Save();
            _needsRender = true;
        });
        _ai.Finished += answer => RunOnUi(() =>
        {
            bool watching = _state.IsExpanded(_state.Settings.ExpandMode) && _state.View == ViewKind.Assistant;
            if (watching) return;
            if (answer == null) ShowAlert("\uE783", Loc.T("ai.failed"), null, 4000);
            else ShowAlert("\uE99A", Loc.T("ai.done"), OneLinePreview(answer), 6000);
        });
        RegisterAiHotkey();
        if (_state.Settings.AiProvider == AiProvider.Api) _ai.RefreshModels();
        // Keep the Run-key registration in sync with the persisted preference
        // (e.g. if the exe moved since last launch).
        SyncStartupRegistration();

        // Look for a newer GitHub release shortly after launch and every few
        // hours, without blocking startup. A hit shows an alert and enables the
        // tray / Settings "Install" action.
        _ = UpdateLoopAsync();

        RunLoop();

        // Tear down the mouse-hook thread (if it was ever spun up).
        if (_mouseHookThreadId != 0)
            PostThreadMessage(_mouseHookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        RemoveTrayIcon();
        if (_dropTarget != null) DragDropNative.RevokeDragDrop(_hwnd);
    }

    private void AddTrayIcon()
    {
        _trayIcon = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _appIcon != IntPtr.Zero ? _appIcon : LoadIcon(IntPtr.Zero, IDI_APPLICATION),
            szTip = "WinIsland",
        };
        _trayAdded = Shell_NotifyIcon(NIM_ADD, ref _trayIcon);
    }

    /// <summary>Loads logo.ico shipped next to the exe; null icon falls back to the system one.</summary>
    private static IntPtr LoadAppIcon()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "logo.ico");
            if (File.Exists(path))
                return LoadImage(IntPtr.Zero, path, IMAGE_ICON, 0, 0,
                    LR_LOADFROMFILE | LR_DEFAULTSIZE);
        }
        catch { /* fall back below */ }
        return IntPtr.Zero;
    }

    private void RemoveTrayIcon()
    {
        if (!_trayAdded) return;
        Shell_NotifyIcon(NIM_DELETE, ref _trayIcon);
        _trayAdded = false;
    }

    private void ShowTrayMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            // Offer the update action first when one is queued, otherwise a
            // manual "check for updates" entry.
            var pending = _pendingUpdate;
            if (pending != null)
            {
                AppendMenu(menu, MF_STRING, (UIntPtr)ID_TRAY_UPDATE,
                    string.Format(Loc.T("tray.installupdate"), "v" + pending.Version));
            }
            else
            {
                AppendMenu(menu, MF_STRING, (UIntPtr)ID_TRAY_UPDATE, Loc.T("tray.checkupdate"));
            }
            AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, string.Empty);
            AppendMenu(menu, MF_STRING, (UIntPtr)ID_TRAY_EXIT, Loc.T("tray.exit"));

            // The menu needs a foreground window to dismiss correctly when the
            // user clicks elsewhere; bring ours forward, then nudge it after.
            SetForegroundWindow(_hwnd);
            GetCursorPos(out POINT pt);
            uint cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD,
                pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd == ID_TRAY_EXIT) DestroyWindow(_hwnd);
            else if (cmd == ID_TRAY_UPDATE) OnTrayUpdateClicked();
        }
        finally { DestroyMenu(menu); }
    }

    // ---- GitHub updates ----

    /// <summary>
    /// Checks the latest GitHub release in the background. When a newer version
    /// is found it's stored for the tray menu; <paramref name="announce"/> also
    /// flashes an alert on the island. When nothing new is found and
    /// <paramref name="announce"/> is false (a manual check), it reports that the
    /// app is up to date.
    /// </summary>
    private async Task CheckForUpdatesAsync(bool announce)
    {
        if (_state.Update is UpdateStatus.Checking or UpdateStatus.Downloading) return;
        var before = _state.Update;
        _state.Update = UpdateStatus.Checking;
        Repaint();
        try
        {
            var info = await _updates.CheckAsync();
            if (info != null)
            {
                bool isNew = _pendingUpdate?.Version != info.Version;
                _pendingUpdate = info;
                _state.UpdateVersion = info.Version.ToString();
                _state.Update = UpdateStatus.Available;
                // Announce each new version once (startup / periodic checks), and
                // always when the user asked.
                if (isNew || !announce)
                    ShowAlert("\uE777", Loc.T("update.available.title"),
                        string.Format(Loc.T("update.available.sub"), "v" + info.Version), 7000);
            }
            else
            {
                _state.Update = _pendingUpdate != null ? UpdateStatus.Available : UpdateStatus.UpToDate;
                if (!announce) ShowAlert("\uE73E", Loc.T("update.uptodate"), null, 4000);
            }
        }
        catch
        {
            _state.Update = before == UpdateStatus.Checking ? UpdateStatus.Idle : before;
        }
        Repaint();
    }

    /// <summary>Checks GitHub on launch and every few hours while running.</summary>
    private async Task UpdateLoopAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(8)); // let startup settle first
        while (true)
        {
            await CheckForUpdatesAsync(announce: true);
            await Task.Delay(TimeSpan.FromHours(6));
        }
    }

    private void Repaint()
    {
        _needsRender = true;
        PostMessage(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Settings "Updates" row: install a pending update or check now.</summary>
    public void UpdateAction()
    {
        if (_state.Update is UpdateStatus.Checking or UpdateStatus.Downloading) return;
        OnTrayUpdateClicked();
    }

    /// <summary>Handles the tray "check / install update" entry.</summary>
    private void OnTrayUpdateClicked()
    {
        if (_pendingUpdate is { } update)
        {
            if (_updating) return;
            _updating = true;
            _ = DownloadAndInstallAsync(update);
        }
        else
        {
            ShowAlert("\uE895", Loc.T("update.checking"), null, 3000);
            _ = CheckForUpdatesAsync(announce: false);
        }
    }

    /// <summary>
    /// Downloads the installer and launches it, then quits so the upgrade can
    /// replace the running files.
    /// </summary>
    private async Task DownloadAndInstallAsync(UpdateService.UpdateInfo update)
    {
        try
        {
            _state.Update = UpdateStatus.Downloading;
            _state.UpdateProgress = 0;
            var progress = new Progress<double>(p =>
            {
                _state.UpdateProgress = (float)p;
                // HUD-style alert with a live progress bar while downloading.
                _state.SetAlert(new AlertInfo
                {
                    Icon = "\uE896",
                    Title = Loc.T("update.downloading"),
                    Progress = (float)p,
                    Accent = (SkiaSharp.SKColor)(uint)_state.Settings.AccentArgb,
                }, 60000);
                Repaint();
            });
            ShowAlert("\uE896", Loc.T("update.downloading"), "v" + update.Version, 60000);
            string installer = await _updates.DownloadAsync(update, progress);

            ShowAlert("\uE777", string.Format(Loc.T("update.ready"), "v" + update.Version), null, 5000);
            UpdateService.LaunchInstaller(installer);

            // Give the alert a beat to paint, then exit so files unlock.
            await Task.Delay(800);
            PostMessage(_hwnd, WM_APP_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            _updating = false;
            _state.Update = UpdateStatus.Failed;
            ShowAlert("\uEA39", Loc.T("update.failed"), null, 5000);
        }
    }

    /// <summary>Queues a transient island alert and requests a repaint. Thread-safe.</summary>
    private void ShowAlert(string icon, string title, string? subtitle, int durationMs)
    {
        _state.SetAlert(new AlertInfo
        {
            Icon = icon,
            Title = title,
            Subtitle = subtitle,
            Accent = (SkiaSharp.SKColor)(uint)_state.Settings.AccentArgb,
        }, durationMs);
        _needsRender = true;
        PostMessage(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
    }

    private void BuildSurface()
    {
        uint dpi = GetDpiForWindow(_hwnd);
        _scale = dpi == 0 ? 1f : dpi / 96f;
        _pw = (int)(WinW * _scale);
        _ph = (int)(WinH * _scale);

        int screenW = GetSystemMetrics(SM_CXSCREEN);
        _winX = ComputeWinX(screenW);
        _winY = Layout.Attached(_state) ? 0 : (int)(4 * _scale);
        ApplySpringFeel();

        _surface?.Dispose();
        if (_memDC != IntPtr.Zero) { DeleteDC(_memDC); _memDC = IntPtr.Zero; }
        if (_dib != IntPtr.Zero) { DeleteObject(_dib); _dib = IntPtr.Zero; }

        IntPtr screenDC = GetDC(IntPtr.Zero);
        _memDC = CreateCompatibleDC(screenDC);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = _pw,
            biHeight = -_ph,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };
        _dib = CreateDIBSection(screenDC, ref header, 0, out _bits, IntPtr.Zero, 0);
        SelectObject(_memDC, _dib);
        ReleaseDC(IntPtr.Zero, screenDC);

        _surface = SKSurface.Create(new SKImageInfo(_pw, _ph, SKColorType.Bgra8888, SKAlphaType.Premul), _bits, _pw * 4);
        _presentedOnce = false; // new DIB: next present must be a full update
        _lastDirty = default;

        // Initialise springs to the compact size.
        var (cw, ch) = TargetSize();
        _sw.Value = _sw.Target = cw;
        _sh.Value = _sh.Target = ch;
        _sTop.Value = _sTop.Target = TargetTop();
        if (_cover != null) _cover.Dirty = true;
    }

    /// <summary>Pill top inside the window: the floating minimal bar moves up to the edge.</summary>
    private float TargetTop() =>
        Layout.MinimalOn(_state) && !Layout.Attached(_state) ? 0 : Layout.Top(_state) * _scale;

    /// <summary>Where the closed island sits on screen (physical px), for the cover check.</summary>
    private RECT CompactBand()
    {
        var (cw, ch) = Layout.Compact(_state);
        float half = cw * _scale / 2f;
        int top = _winY + (int)(Layout.Top(_state) * _scale);
        return new RECT
        {
            left = _winX + (int)(_pw / 2f - half),
            right = _winX + (int)Math.Ceiling(_pw / 2f + half),
            top = top,
            bottom = top + (int)Math.Ceiling(ch * _scale),
        };
    }

    private (float w, float h) TargetSize()
    {
        bool expanded = _state.IsExpanded(_state.Settings.ExpandMode);
        if (expanded)
        {
            var (ew, eh) = Layout.Expanded(_state);
            return (ew * _scale, eh * _scale);
        }

        if (Layout.MinimalOn(_state))
        {
            var (mw, mh) = Layout.Minimal(_state);
            return (mw * _scale, mh * _scale);
        }

        var (cw, ch) = Layout.Compact(_state);
        // In click mode, swell slightly under the cursor to invite the click
        // (attached: it "drips" down a little from the screen edge).
        if (_state.Hovered && _state.Settings.ExpandMode == ExpandMode.Click
            && _state.GetActiveAlert() == null)
        {
            cw += Layout.Attached(_state) ? 14 : 10;
            ch += Layout.Attached(_state) ? 5 : 3;
        }
        return (cw * _scale, ch * _scale);
    }

    private void RunLoop()
    {
        var sw = Stopwatch.StartNew();
        double last = sw.Elapsed.TotalSeconds;

        while (true)
        {
            while (_uiQueue.TryDequeue(out var job))
            {
                try { job(); } catch (Exception ex) { ErrorLog.Write("ui job", ex); }
                _needsRender = true;
            }
            while (PeekMessage(out MSG msg, IntPtr.Zero, 0, 0, PM_REMOVE))
            {
                if (msg.message == WM_QUIT) return;
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            double now = sw.Elapsed.TotalSeconds;
            double dt = now - last;
            last = now;
            if (dt > 0.05) dt = 0.05;

            // Is a window under the island? Re-checked when windows move, at most
            // every CoverCheckSec.
            if (_cover != null && _cover.Dirty && now - _coverCheckedAt >= CoverCheckSec)
            {
                _coverCheckedAt = now;
                bool covered = _cover.Check(CompactBand());
                if (covered != _state.Covered) { _state.Covered = covered; _needsRender = true; }
            }

            // A focused text field: a running answer keeps the island open;
            // once it closes (hold over, click outside) the focus goes too.
            if (_state.FocusId == "ai" && _state.Ai.Busy) HoldFocus();
            if (_state.FocusId != null && !_state.IsExpanded(_state.Settings.ExpandMode))
            {
                _state.FocusId = null;
                _needsRender = true;
            }

            // The clickable alert that held a hover expired: hovering opens the island again.
            if (_state.HoverHeld && !_heldByClick && _state.GetActiveAlert()?.OnClick == null)
            {
                _state.HoverHeld = false;
                _needsRender = true;
            }

            var (tw, th) = TargetSize();
            _sw.Target = tw; _sh.Target = th;
            _sTop.Target = TargetTop();
            bool expanded = _state.IsExpanded(_state.Settings.ExpandMode);
            _sExp.Target = expanded ? 1 : 0;

            // Install/remove the keyboard hook to match the composer's lifetime.
            // Doing it here (on the loop thread) keeps it out of the hook callback.
            if ((_state.Composer.Active || _state.FocusId != null) && _kbHook == IntPtr.Zero) InstallKeyboardHook();
            else if (!_state.Composer.Active && _state.FocusId == null && _kbHook != IntPtr.Zero) RemoveKeyboardHook();

            // In click mode, a global mouse hook lets a click outside the pill
            // collapse the island. Only needed while click-expanded and unpinned.
            // The hook lives on its own thread, so we drive it by a wanted flag
            // rather than reading _mouseHook (which that thread owns).
            bool wantMouseHook = ((_state.Settings.ExpandMode == ExpandMode.Click && _state.ClickExpanded)
                || _state.FocusId != null) && !_state.Pinned;
            if (wantMouseHook && !_mouseHookWanted) InstallMouseHook();
            else if (!wantMouseHook && _mouseHookWanted) RemoveMouseHook();

            // Auto-collapse a click-expanded panel after it sits idle. Paused
            // while the cursor is over the panel; pinned/composer keep it open.
            bool clickIdleEligible = _state.Settings.ExpandMode == ExpandMode.Click
                && _state.ClickExpanded && !_state.Pinned && !_state.Composer.Active
                && (_state.FocusId == null || DateTime.UtcNow.Ticks >= Interlocked.Read(ref _state.FocusHoldUntil));
            if (clickIdleEligible && !_state.Hovered)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                if (_clickIdleSinceTicks == 0) _clickIdleSinceTicks = nowTicks;
                else if (nowTicks - _clickIdleSinceTicks >= ClickIdleTicks)
                {
                    _state.ClickExpanded = false;
                    _clickIdleSinceTicks = 0;
                    _needsRender = true;
                    UpdateCamera();
                }
            }
            else
            {
                _clickIdleSinceTicks = 0;
            }

            bool anim = false;
            anim |= _sw.Step(dt);
            anim |= _sh.Step(dt);
            anim |= _sExp.Step(dt);
            anim |= _sTop.Step(dt);

            // Vsync-rate frames only while something is actually moving. Static
            // states (open panel, playing music, alerts) sleep until input, a
            // service update, or the next moment the renderer asked to redraw.
            bool live = anim || _renderer.IsAnimating || _drag != null;

            if (anim || _needsRender || live)
            {
                _needsRender = false;
                Render(now);
                live |= _renderer.IsAnimating;
            }

            // Pace animation frames to the display's refresh: DwmFlush returns at
            // the next composition, so frames land exactly on vsync (60 Hz, or
            // whatever the monitor runs at).
            if (live)
            {
                if (DwmFlush() != 0) PreciseWait(sw, now, 1.0 / 60.0);
            }
            else
            {
                double wake = _renderer.WakeIn;
                double alertLeft = _state.AlertSecondsLeft();
                if (alertLeft >= 0) wake = Math.Min(wake, alertLeft + 0.01);
                if (_state.ToastExpiryTicks != 0)
                {
                    double toastLeft = (_state.ToastExpiryTicks - DateTime.UtcNow.Ticks) / 1e7;
                    if (toastLeft > 0) wake = Math.Min(wake, toastLeft + 0.01);
                }
                if (_clickIdleSinceTicks != 0) wake = Math.Min(wake, 0.25); // auto-collapse countdown
                if (_state.FocusId != null)
                {
                    long holdLeft = Interlocked.Read(ref _state.FocusHoldUntil) - DateTime.UtcNow.Ticks;
                    if (holdLeft > 0) wake = Math.Min(wake, holdLeft / 1e7 + 0.01);
                }
                if (_cover != null && _cover.Dirty)
                    wake = Math.Min(wake, Math.Max(0.005, _coverCheckedAt + CoverCheckSec - now));
                long peekLeft = _state.PeekUntilTicks - DateTime.UtcNow.Ticks;
                if (peekLeft > 0) wake = Math.Min(wake, peekLeft / 1e7 + 0.01);

                uint timeout = double.IsInfinity(wake) ? INFINITE : (uint)Math.Clamp(wake * 1000, 1, 3_600_000);
                if (MsgWaitForMultipleObjects(0, IntPtr.Zero, false, timeout, QS_ALLINPUT) == WAIT_TIMEOUT)
                    _needsRender = true;
            }
        }
    }

    /// <summary>Fallback pacing when DWM is unavailable: wait until the frame deadline.</summary>
    private static void PreciseWait(Stopwatch sw, double frameStart, double frameSec)
    {
        double deadline = frameStart + frameSec;
        while (true)
        {
            double left = deadline - sw.Elapsed.TotalSeconds;
            if (left <= 0) return;
            if (left > 0.002) Thread.Sleep(1); else Thread.SpinWait(50);
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
            {
                float lx = LoWord(lParam) - _winX;
                float ly = HiWord(lParam) - _winY;
                bool inside = lx >= _pillL && lx <= _pillR && ly >= _pillT && ly <= _pillB;
                // The thin minimal bar gets a slightly larger hover target.
                if (!inside && Layout.MinimalOn(_state))
                    inside = lx >= _pillL - 10 * _scale && lx <= _pillR + 10 * _scale && ly >= 0 && ly <= _pillB + 5 * _scale;
                return inside ? new IntPtr(HTCLIENT) : new IntPtr(HTTRANSPARENT);
            }

            case WM_MOUSEMOVE:
                _state.PointerInside = true;
                _state.PointerX = LoWord(lParam);
                _state.PointerY = HiWord(lParam);
                _needsRender = true;

                // While dragging a slider, keep it following the cursor
                // (the window has mouse capture so moves arrive even outside it).
                if (_drag != null)
                {
                    _drag.OnDrag?.Invoke(Frac(_drag.Rect, LoWord(lParam)));
                    return IntPtr.Zero;
                }
                // A pressed tray tile that moves a few pixels becomes a file drag.
                if (_pendingDragOut != null
                    && (Math.Abs(LoWord(lParam) - _pressX) > 5 || Math.Abs(HiWord(lParam) - _pressY) > 5))
                {
                    var r = _pendingDragOut;
                    _pendingDragOut = null;
                    ReleaseCapture();
                    _state.PointerDown = false;
                    r.OnDragOut?.Invoke();
                    return IntPtr.Zero;
                }
                // Hover drives expansion in Hover mode, and the small "swell"
                // affordance in Click mode.
                if (!_state.Hovered)
                {
                    // Arriving over a notification that opens its app: hold the
                    // alert so it can be clicked instead of opening the island.
                    _state.HoverHeld = _state.Settings.ExpandMode == ExpandMode.Hover
                        && !_state.IsExpanded(ExpandMode.Hover)
                        && _state.GetActiveAlert()?.OnClick != null;
                    _state.Hovered = true;
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = hWnd,
                    };
                    TrackMouseEvent(ref tme);
                }
                return IntPtr.Zero;

            case WM_SETCURSOR:
            {
                if (LoWord(lParam) != HTCLIENT) break;
                // Hand cursor over anything clickable.
                bool overRegion = false;
                if (_state.IsExpanded(_state.Settings.ExpandMode))
                {
                    float px = _state.PointerX, py = _state.PointerY;
                    lock (_regions)
                        foreach (var r in _regions)
                            if (r.Rect.Contains(px, py)) { overRegion = true; break; }
                }
                else overRegion = _state.Settings.ExpandMode == ExpandMode.Click
                    || _state.GetActiveAlert()?.OnClick != null;
                SetCursor(LoadCursor(IntPtr.Zero, overRegion ? IDC_HAND : IDC_ARROW));
                return new IntPtr(1);
            }

            case WM_MOUSELEAVE:
                // Don't collapse the island mid-drag.
                if (_drag != null) return IntPtr.Zero;
                _state.Hovered = false;
                _state.HoverHeld = false;
                _heldByClick = false;
                _state.PointerInside = false;
                _state.PointerDown = false;
                _needsRender = true;
                UpdateCamera();
                return IntPtr.Zero;

            case WM_MOUSEWHEEL:
                // Lyrics panel: browse the lines (eases back to the sung line later).
                if (_state.View == ViewKind.Music && _state.LyricsOpen
                    && _state.IsExpanded(_state.Settings.ExpandMode))
                {
                    int delta = HiWord(wParam);
                    _state.LyricsScroll += -delta / 120f * 48f * _scale;
                    _state.LyricsScrollTicks = DateTime.UtcNow.Ticks;
                    _needsRender = true;
                    return IntPtr.Zero;
                }
                // Scroll the list views when expanded.
                if (Layout.IsScrollable(_state.View)
                    && _state.IsExpanded(_state.Settings.ExpandMode)
                    && !(_state.View == ViewKind.Tasks && _state.Composer.Active))
                {
                    int delta = HiWord(wParam); // multiples of 120
                    ScrollView(_state.View, -delta / 120f * 48f * _scale);
                }
                return IntPtr.Zero;

            case WM_CLIPBOARDUPDATE:
                if (_state.Settings.EnabledTabs.Contains(ViewKind.Assistant)) _state.ClipText = ClipPreview();
                if (_state.Settings.EnabledTabs.Contains(ViewKind.Clipboard)
                    && _state.Clipboard.CaptureFromClipboard(hWnd))
                    _needsRender = true;
                return IntPtr.Zero;

            case WM_LBUTTONDOWN:
            {
                float lx = LoWord(lParam);
                float ly = HiWord(lParam);
                _state.PointerDown = true;

                // A notification on the collapsed pill: open the app that sent it.
                if (!_state.IsExpanded(_state.Settings.ExpandMode)
                    && _state.GetActiveAlert() is { OnClick: { } openAlert } clicked)
                {
                    _state.ClearAlert(clicked);
                    if (_state.Settings.ExpandMode == ExpandMode.Hover)
                    {
                        _state.HoverHeld = true;
                        _heldByClick = true;
                    }
                    try { openAlert(); } catch (Exception ex) { ErrorLog.Write("alert click", ex); }
                    _needsRender = true;
                    return IntPtr.Zero;
                }

                // Click mode: clicking the collapsed pill expands it. (This message
                // only arrives when the cursor is over the pill, via WM_NCHITTEST.)
                if (_state.Settings.ExpandMode == ExpandMode.Click
                    && !_state.IsExpanded(_state.Settings.ExpandMode))
                {
                    _state.ClickExpanded = true;
                    _needsRender = true;
                    UpdateCamera();
                    return IntPtr.Zero;
                }

                // Iterate a copy to avoid races with the render thread rebuild.
                HitRegion[] snapshot;
                lock (_regions) snapshot = _regions.ToArray();
                bool hitRegion = false;
                foreach (var r in snapshot)
                {
                    if (lx >= r.Rect.Left && lx <= r.Rect.Right && ly >= r.Rect.Top && ly <= r.Rect.Bottom)
                    {
                        hitRegion = true;
                        if (r.OnDrag != null || r.OnDragCommit != null)
                        {
                            // Draggable region (seek bar): capture the mouse so we
                            // keep receiving moves while the button is held.
                            _drag = r;
                            SetCapture(hWnd);
                            r.OnDrag?.Invoke(Frac(r.Rect, lx));
                        }
                        else if (r.OnDragOut != null)
                        {
                            // Tray tile: decide on release (click) or on move (drag out).
                            _pendingDragOut = r;
                            _pressX = lx; _pressY = ly;
                            SetCapture(hWnd);
                        }
                        else
                        {
                            r.OnClick();
                        }
                        _needsRender = true;
                        break;
                    }
                }

                // Double-click on an empty area (no control hit) toggles pin. The
                // second click of a double-click over a button lands on a region,
                // so this never fires for controls.
                if (!hitRegion)
                {
                    long now = DateTime.UtcNow.Ticks;
                    if (_lastEmptyClickTicks != 0
                        && now - _lastEmptyClickTicks <= DoubleClickTicks
                        && Math.Abs(lx - _lastEmptyClickX) <= DoubleClickSlopPx
                        && Math.Abs(ly - _lastEmptyClickY) <= DoubleClickSlopPx)
                    {
                        TogglePin();
                        _lastEmptyClickTicks = 0; // avoid a triple-click re-trigger
                    }
                    else
                    {
                        _lastEmptyClickTicks = now;
                        _lastEmptyClickX = lx;
                        _lastEmptyClickY = ly;
                    }
                }
                else
                {
                    _lastEmptyClickTicks = 0;
                }
                return IntPtr.Zero;
            }

            case WM_LBUTTONUP:
            {
                _state.PointerDown = false;
                _needsRender = true;
                if (_pendingDragOut != null)
                {
                    var pr = _pendingDragOut;
                    _pendingDragOut = null;
                    ReleaseCapture();
                    pr.OnClick();
                    return IntPtr.Zero;
                }
                if (_drag != null)
                {
                    var d = _drag;
                    _drag = null;
                    ReleaseCapture();
                    d.OnDragCommit?.Invoke(Frac(d.Rect, LoWord(lParam)));
                    _needsRender = true;
                }
                return IntPtr.Zero;
            }

            case WM_DPICHANGED:
            case WM_DISPLAYCHANGE:
                BuildSurface();
                _needsRender = true;
                return IntPtr.Zero;

            case WM_APP_UPDATE:
                _needsRender = true;
                return IntPtr.Zero;

            case WM_APP_QUIT:
                DestroyWindow(hWnd);
                return IntPtr.Zero;

            case WM_TRAYICON:
                // lParam's low word carries the mouse event over the tray icon.
                uint ev = (uint)LoWord(lParam);
                if (ev == WM_RBUTTONUP || ev == WM_CONTEXTMENU || ev == WM_LBUTTONUP)
                    ShowTrayMenu();
                return IntPtr.Zero;

            case WM_HOTKEY:
                if ((int)wParam == AiHotkeyId) ToggleAssistant();
                return IntPtr.Zero;

            case WM_DESTROY:
                if (_aiHotkeyRegistered) UnregisterHotKey(hWnd, AiHotkeyId);
                if (_clipListener) RemoveClipboardFormatListener(hWnd);
                RemoveTrayIcon();
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void Render(double timeSec)
    {
        if (_surface == null) return;

        float w = (float)_sw.Value;
        float h = (float)_sh.Value;
        float cx = _pw / 2f;
        float top = (float)_sTop.Value;
        var rect = new SKRect(cx - w / 2f, top, cx + w / 2f, top + h);

        _pillL = rect.Left; _pillT = rect.Top; _pillR = rect.Right; _pillB = rect.Bottom;

        var (cw, ch) = Layout.Compact(_state);
        var (ew, eh) = Layout.Expanded(_state);
        var newRegions = new List<HitRegion>();
        _renderer.Render(_surface.Canvas, rect, _scale, (float)_sExp.Value, newRegions, timeSec,
            new SKSize(cw * _scale, ch * _scale), new SKSize(ew * _scale, eh * _scale));
        lock (_regions) { _regions.Clear(); _regions.AddRange(newRegions); }

        _surface.Canvas.Flush();

        // Dirty area: the island plus room for its shadow, glow and shoulders,
        // unioned with last frame's so the pixels it left behind get cleared.
        float mx = 110 * _scale, mb = 80 * _scale;
        var dirty = new SKRectI(
            Math.Max(0, (int)(rect.Left - mx)), 0,
            Math.Min(_pw, (int)Math.Ceiling(rect.Right + mx)), Math.Min(_ph, (int)Math.Ceiling(rect.Bottom + mb)));
        var union = _lastDirty.IsEmpty ? dirty : SKRectI.Union(dirty, _lastDirty);
        _lastDirty = dirty;
        Present(union);
    }

    private SKRectI _lastDirty;
    private bool _presentedOnce;
    private int _lastPresentX = int.MinValue, _lastPresentY = int.MinValue;

    /// <summary>
    /// Pushes the frame to the layered window. After the first full update,
    /// only the dirty rectangle is copied, which is a fraction of the window.
    /// </summary>
    private unsafe void Present(SKRectI dirty)
    {
        var ptDst = new POINT { X = _winX, Y = _winY };
        var size = new SIZE { cx = _pw, cy = _ph };
        var ptSrc = new POINT { X = 0, Y = 0 };
        var blend = new BLENDFUNCTION
        {
            BlendOp = AC_SRC_OVER,
            SourceConstantAlpha = 255,
            AlphaFormat = AC_SRC_ALPHA,
        };

        // Full update the first time and whenever the window moved.
        bool full = !_presentedOnce || _winX != _lastPresentX || _winY != _lastPresentY;
        var rc = new RECT { left = dirty.Left, top = dirty.Top, right = dirty.Right, bottom = dirty.Bottom };
        var info = new UPDATELAYEREDWINDOWINFO
        {
            cbSize = (uint)sizeof(UPDATELAYEREDWINDOWINFO),
            hdcDst = IntPtr.Zero,
            pptDst = (IntPtr)(&ptDst),
            psize = (IntPtr)(&size),
            hdcSrc = _memDC,
            pptSrc = (IntPtr)(&ptSrc),
            crKey = 0,
            pblend = (IntPtr)(&blend),
            dwFlags = ULW_ALPHA,
            prcDirty = full ? IntPtr.Zero : (IntPtr)(&rc),
        };
        if (!UpdateLayeredWindowIndirect(_hwnd, ref info))
            UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref ptDst, ref size, _memDC, ref ptSrc, 0, ref blend, ULW_ALPHA);

        _presentedOnce = true;
        _lastPresentX = _winX;
        _lastPresentY = _winY;
    }

    // ---- IIslandActions ----
    public void MediaControl(string action)
    {
        if (action is "next" or "previous")
        {
            _state.SkipDir = action == "next" ? 1 : -1;
            _state.SkipTicks = DateTime.UtcNow.Ticks;
        }
        _media.Control(action);
        _needsRender = true;
    }

    public void MediaSeekPreview(float fraction)
    {
        _state.MediaSeeking = true;
        _state.MediaSeekFraction = fraction;
        _needsRender = true;
    }

    public void MediaSeek(float fraction)
    {
        _state.MediaSeekFraction = fraction;
        _state.MediaSeeking = false;
        // Keep the bar pinned at the new spot briefly so it doesn't snap back to
        // the stale position before GSMTC reports the updated one on its next poll.
        _state.MediaSeekStickyTicks = DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(1200).Ticks;
        _media.Seek(fraction);
        _needsRender = true;
    }

    /// <summary>Cursor X (window-local) as a clamped 0..1 fraction across a rect.</summary>
    private static float Frac(SKRect r, float x)
    {
        if (r.Width <= 0) return 0;
        float f = (x - r.Left) / r.Width;
        return f < 0 ? 0 : (f > 1 ? 1 : f);
    }

    public void SelectView(ViewKind view)
    {
        // Leaving the Tasks tab discards an open composer.
        if (_state.Composer.Active && view != ViewKind.Tasks) _state.Composer.Close();
        if (view != _state.View) _state.FocusId = null;
        _state.View = view;
        _needsRender = true;
        UpdateCamera();
        // Opening the tray: look for phones so the send buttons have targets.
        if (view == ViewKind.Tray && _quickShare != null) { _quickShare.Discover(); _localSend.Refresh(); }
    }

    public void TimerToggle() => _timer.Toggle();
    public void TimerReset() => _timer.Reset();
    public void TimerSelectPreset(int index)
    {
        if (index >= 0 && index < PomodoroTimer.Presets.Length)
            _timer.Select(PomodoroTimer.Presets[index]);
    }

    public void SetPosition(IslandSide side)
    {
        _state.Settings.Position = side;
        _state.Settings.Save();
        _winX = ComputeWinX(GetSystemMetrics(SM_CXSCREEN));
        if (_cover != null) _cover.Dirty = true;
        _needsRender = true;
    }

    public void SetStyle(IslandStyle style)
    {
        _state.Settings.Style = style;
        _state.Settings.Save();
        _winY = Layout.Attached(_state) ? 0 : (int)(4 * _scale);
        ApplySpringFeel();
        if (_cover != null) _cover.Dirty = true;
        _needsRender = true;
    }

    /// <summary>
    /// Critically damped springs (damping = 2·√stiffness): the island eases in
    /// and settles without overshooting, and the stiffness keeps it calm rather
    /// than snappy. Both styles share the feel.
    /// </summary>
    private void ApplySpringFeel()
    {
        const double size = 160, open = 140;
        _sw.Stiffness = size; _sw.Damping = 2 * Math.Sqrt(size);
        _sh.Stiffness = size; _sh.Damping = 2 * Math.Sqrt(size);
        _sExp.Stiffness = open; _sExp.Damping = 2 * Math.Sqrt(open);
    }

    public void SetLanguage(AppLanguage lang)
    {
        _state.Settings.Language = lang;
        Loc.Lang = lang;
        _state.Settings.Save();
        _needsRender = true;
    }

    public void SetAccent(int argb)
    {
        _state.Settings.AccentArgb = argb;
        _state.Settings.Save();
        _needsRender = true;
    }

    // Persisted custom-color slots for the native picker (reused across opens).
    private readonly int[] _customColors = Enumerable.Repeat(0x00FFFFFF, 16).ToArray();

    public void PickCustomAccent()
    {
        // ARGB (0xAARRGGBB) -> COLORREF (0x00BBGGRR).
        int argb = _state.Settings.AccentArgb;
        int r = (argb >> 16) & 0xFF, g = (argb >> 8) & 0xFF, b = argb & 0xFF;
        int colorRef = r | (g << 8) | (b << 16);

        var handle = GCHandle.Alloc(_customColors, GCHandleType.Pinned);
        try
        {
            var cc = new CHOOSECOLOR
            {
                lStructSize = Marshal.SizeOf<CHOOSECOLOR>(),
                hwndOwner = _hwnd,
                rgbResult = colorRef,
                lpCustColors = handle.AddrOfPinnedObject(),
                Flags = CC_RGBINIT | CC_FULLOPEN | CC_ANYCOLOR,
            };
            if (ChooseColor(ref cc))
            {
                int nr = cc.rgbResult & 0xFF;
                int ng = (cc.rgbResult >> 8) & 0xFF;
                int nb = (cc.rgbResult >> 16) & 0xFF;
                _state.Settings.AccentArgb = unchecked((int)0xFF000000) | (nr << 16) | (ng << 8) | nb;
                _state.Settings.Save();
                _needsRender = true;
            }
        }
        finally { handle.Free(); }
    }

    public void TestNotification()
    {
        // Mirror what NotificationService produces so the preview is faithful.
        // Alerts only show on the collapsed island, so the user sees it once the
        // cursor leaves the (currently expanded) Settings view.
        _testIcon ??= LoadTestIcon();
        _state.SetAlert(new AlertInfo
        {
            Icon = "\uEA8F", // bell
            Title = Loc.T("test.title"),
            Subtitle = Loc.T("test.subtitle"),
            Accent = (SKColor)(uint)_state.Settings.AccentArgb,
            Image = _testIcon,
            AppIcon = _testIcon != null,
        }, 5000);
        if (_state.Settings.EnabledTabs.Contains(ViewKind.Notifications) && _state.Notifications is { } hist)
        {
            hist.PutIcon(NotificationHistory.IconKey("", "WinIsland"), _testIcon);
            hist.Add("WinIsland", "", Loc.T("test.title"), Loc.T("test.subtitle"));
        }
        _needsRender = true;
    }

    private SKImage? _testIcon;

    /// <summary>WinIsland's own icon, so the test looks like a real app notification.</summary>
    private static SKImage? LoadTestIcon()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "logo.ico");
            return File.Exists(path) ? SKImage.FromEncodedData(File.ReadAllBytes(path)) : null;
        }
        catch { return null; }
    }

    public void ToggleTask(int index)
    {
        var t = _state.Settings.Tasks;
        if (index >= 0 && index < t.Count)
        {
            t[index].Done = !t[index].Done;
            _state.Settings.Save();
            _needsRender = true;
        }
    }

    public void RemoveTask(int index)
    {
        var t = _state.Settings.Tasks;
        if (index >= 0 && index < t.Count)
        {
            t.RemoveAt(index);
            _state.Settings.Save();
            _needsRender = true;
        }
    }

    public void AddTask()
    {
        _state.View = ViewKind.Tasks;
        _state.Composer.BeginNew();
        _needsRender = true;
    }

    public void BeginEditTask(int index)
    {
        var t = _state.Settings.Tasks;
        if (index < 0 || index >= t.Count) return;
        _state.View = ViewKind.Tasks;
        _state.Composer.BeginEdit(index, t[index]);
        _needsRender = true;
    }

    public void ComposerCommit()
    {
        var comp = _state.Composer;
        string text = comp.Text.Trim();
        if (text.Length == 0) { comp.Close(); _needsRender = true; return; }
        if (text.Length > 200) text = text[..200];

        bool hasTime = comp.HasDate && comp.HasTime;
        var due = comp.BuildDueAt();
        var tasks = _state.Settings.Tasks;

        if (comp.EditIndex >= 0 && comp.EditIndex < tasks.Count)
        {
            var item = tasks[comp.EditIndex];
            item.Text = text;
            item.DueAt = due;
            item.HasTime = hasTime;
        }
        else
        {
            tasks.Add(new TaskItem { Text = text, DueAt = due, HasTime = hasTime });
        }

        comp.Close();
        _state.Settings.Save();
        _needsRender = true;
    }

    public void ComposerCancel() { _state.Composer.Close(); _needsRender = true; }

    public void ComposerQuickDate(int kind)
    {
        _state.Composer.EnableDate(kind == 1 ? DateTime.Today.AddDays(1) : DateTime.Today);
        _needsRender = true;
    }

    public void ComposerAdjustDate(int days) { _state.Composer.AdjustDate(days); _needsRender = true; }
    public void ComposerClearDate() { _state.Composer.ClearDate(); _needsRender = true; }
    public void ComposerToggleTime() { _state.Composer.ToggleTime(); _needsRender = true; }
    public void ComposerAdjustHour(int delta) { _state.Composer.AdjustHour(delta); _needsRender = true; }
    public void ComposerAdjustMinute(int delta) { _state.Composer.AdjustMinute(delta); _needsRender = true; }

    public void SetExpandMode(ExpandMode mode)
    {
        _state.Settings.ExpandMode = mode;
        // Keep the island open right after switching so the setting stays usable;
        // in hover mode the cursor is already over it, in click mode pin the open.
        _state.ClickExpanded = true;
        _state.Settings.Save();
        _needsRender = true;
    }

    public void SetStartWithWindows(bool enabled)
    {
        _state.Settings.StartWithWindows = enabled;
        _state.Settings.Save();
        ApplyStartupRegistration(enabled);
        _needsRender = true;
    }

    public void ToggleAlert(AlertKind kind)
    {
        var s = _state.Settings;
        switch (kind)
        {
            case AlertKind.Volume: s.AlertVolume = !s.AlertVolume; break;
            case AlertKind.Brightness: s.AlertBrightness = !s.AlertBrightness; break;
            case AlertKind.Battery: s.AlertBattery = !s.AlertBattery; break;
            case AlertKind.Connection: s.AlertConnection = !s.AlertConnection; break;
            case AlertKind.Mic: s.AlertMic = !s.AlertMic; break;
            case AlertKind.Download: s.AlertDownload = !s.AlertDownload; break;
        }
        s.Save();
        _needsRender = true;
    }

    public void TogglePin()
    {
        _state.Pinned = !_state.Pinned;
        // Pinning implies the panel is open; unpinning leaves it open until the
        // next collapse trigger (mouse leave / click outside).
        if (_state.Pinned) _state.ClickExpanded = true;
        // Brief floating toast confirming the new state.
        _state.ShowToast("\uE718", Loc.T(_state.Pinned ? "pin.toast.on" : "pin.toast.off"));
        _needsRender = true;
    }

    public void ScrollView(ViewKind view, float delta)
    {
        float max = _renderer.MaxScroll(view);
        int i = (int)view;
        _state.Scroll[i] = Math.Clamp(_state.Scroll[i] + delta, 0f, max);
        _needsRender = true;
    }

    // ---- volume ----
    public void VolumePreview(float level)
    {
        _state.VolumeDragging = true;
        _state.VolumeDragValue = level;
        _hud.SetVolume(level);
        _needsRender = true;
    }

    public void VolumeCommit(float level)
    {
        _state.VolumeDragging = false;
        _state.Volume = level;
        if (level > 0.001f) _state.Muted = false;
        _hud.SetVolume(level);
        _needsRender = true;
    }

    public void ToggleMute()
    {
        _state.Muted = !_state.Muted;
        _hud.ToggleMute();
        _needsRender = true;
    }

    // ---- appearance / clipboard / calendar settings ----
    public void SetUseArtColor(bool enabled)
    {
        _state.Settings.UseArtColor = enabled;
        _state.Settings.Save();
        _needsRender = true;
    }

    public void ToggleLyrics()
    {
        _state.LyricsOpen = !_state.LyricsOpen;
        _state.Settings.LyricsOpen = _state.LyricsOpen;
        _state.Settings.Save();
        _state.LyricsScroll = 0;
        _state.LyricsScrollTicks = 0;
        _needsRender = true;
    }

    public void SetShrinkOverWindows(bool enabled)
    {
        _state.Settings.ShrinkOverWindows = enabled;
        _state.Settings.Save();
        _needsRender = true;
    }

    public void SetCompactLyrics(bool enabled)
    {
        _state.Settings.CompactLyrics = enabled;
        _state.Settings.Save();
        _needsRender = true;
    }

    // ---- file tray: drops onto the island ----

    private void OnDropEnter(int sx, int sy)
    {
        if (_draggingOut) return; // our own tile coming back over the island
        _state.DropHover = true;
        _localSend.Refresh(); // phones that just opened LocalSend show up as targets
        _quickShare.Discover(); // and Android phones with Quick Share visibility on
        OnDropOver(sx, sy);
        if (_state.View != ViewKind.Tray)
        {
            _viewBeforeDrop = _state.View;
            SelectView(ViewKind.Tray);
        }
        _needsRender = true;
    }

    private void OnDropOver(int sx, int sy)
    {
        if (!_state.DropHover) return;
        _state.DropX = sx - _winX;
        _state.DropY = sy - _winY;
        _needsRender = true;
    }

    private void OnDropLeave()
    {
        if (!_state.DropHover) return;
        _state.DropHover = false;
        if (_viewBeforeDrop is { } v) SelectView(v);
        _viewBeforeDrop = null;
        _needsRender = true;
    }

    private void OnDrop(List<string> files, int sx, int sy)
    {
        if (!_state.DropHover) return;
        _state.DropHover = false;
        _viewBeforeDrop = null;
        _state.ClickExpanded = true;
        _needsRender = true;

        // Which target is under the cursor (laid out by the renderer last frame)?
        float lx = sx - _winX, ly = sy - _winY;
        string target = "tray";
        foreach (var (rect, id) in _state.DropTargets)
            if (rect.Contains(lx, ly)) { target = id; break; }
        if (target != "tray" && _state.AllPhones.FirstOrDefault(p => p.Fingerprint == target) is { } phone)
        {
            SendTo(phone, files);
            return;
        }

        int added = _state.Tray?.Add(files) ?? 0;
        if (added > 0)
            _state.ShowToast("\uE7B8", string.Format(Loc.T("tray.added"),
                added == 1 ? Loc.T("tray.count1") : string.Format(Loc.T("tray.count"), added)), 1800);
    }

    // ---- LocalSend ----

    public void SendTrayItem(TrayItem item) => SendFiles(new List<string> { item.Path });

    /// <summary>Sends to the only phone around, or asks which one when there are several.</summary>
    private void SendFiles(List<string> paths)
    {
        var phones = _state.AllPhones;
        if (phones.Length == 1)
        {
            SendTo(phones[0], paths);
            _state.SendPick = null;
        }
        else
        {
            // Zero (still searching) or several: show the picker bar on the tray.
            _state.SendPick = paths;
            _localSend.Refresh();
            _quickShare.Discover();
        }
        _needsRender = true;
    }

    public void SendPickTo(string fingerprint)
    {
        var paths = _state.SendPick;
        _state.SendPick = null;
        if (paths != null && _state.AllPhones.FirstOrDefault(p => p.Fingerprint == fingerprint) is { } phone)
            SendTo(phone, paths);
        _needsRender = true;
    }

    public void CancelSendPick() { _state.SendPick = null; _needsRender = true; }

    public void CancelTransfer() { _localSend.CancelSend(); _quickShare.CancelSend(); _needsRender = true; }

    /// <summary>Quick Share for Android phones found that way, LocalSend for the rest.</summary>
    private void SendTo(LsDevice phone, List<string> paths)
    {
        if (phone.IsQuickShare) _ = _quickShare.SendAsync(phone, paths);
        else _ = _localSend.SendAsync(phone, paths);
    }

    public void AnswerIncoming(bool accept)
    {
        _state.Incoming?.Answer.TrySetResult(accept);
        _state.Incoming = null;
        _needsRender = true;
    }

    // ---- file tray: actions ----

    public void OpenTrayItem(TrayItem item)
    {
        _needsRender = true;
        // Check the disk now: the cached flag can lag behind (a browser still
        // finishing the file, a file that came back).
        bool exists = File.Exists(item.Path) || Directory.Exists(item.Path);
        item.Missing = !exists;
        if (!exists) { _state.ShowToast("\uE783", Loc.T("tray.missing")); return; }
        try
        {
            Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // The default app is missing or broken (e.g. an uninstalled Photos app:
            // "package not found"). Offer Windows' "Open with" picker, then Explorer.
            ErrorLog.Write("OpenTrayItem " + item.Path, ex);
            try
            {
                Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true, Verb = "openas" });
                return;
            }
            catch (Exception exAs) { ErrorLog.Write("OpenTrayItem/openas", exAs); }
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + item.Path + "\"") { UseShellExecute = true });
                _state.ShowToast("\uE8B7", Loc.T("tray.noapp"), 2200);
            }
            catch (Exception ex2)
            {
                ErrorLog.Write("OpenTrayItem/explorer", ex2);
                _state.ShowToast("\uE783", Loc.T("tray.openfailed"));
            }
        }
    }

    public void RemoveTrayItem(TrayItem item)
    {
        _state.Tray?.Remove(item);
        _needsRender = true;
    }

    public void ClearTray()
    {
        _state.Tray?.Clear();
        _state.Scroll[(int)ViewKind.Tray] = 0;
        _needsRender = true;
    }

    /// <summary>Drags a tray file out to Explorer, a chat, an upload field… (copy; the original stays put).</summary>
    public void DragTrayItem(TrayItem item)
    {
        if (item.Missing) return;
        _draggingOut = true;
        try { FileDrag.Start(_hwnd, new[] { item.Path }); }
        finally
        {
            _draggingOut = false;
            // OLE ran its own loop: the cursor may have left without a WM_MOUSELEAVE.
            _state.PointerDown = false;
            _needsRender = true;
        }
    }

    /// <summary>Turns a media app on/off for the island (Settings › Media apps).</summary>
    public void ToggleMediaApp(string aumid)
    {
        var s = _state.Settings;
        // Copy-on-write: the media thread reads this dictionary without locks.
        var next = new Dictionary<string, bool>(s.MediaApps) { [MediaApps.Key(aumid)] = !MediaApps.IsAllowed(s, aumid) };
        s.MediaApps = next;
        s.Save();
        _media.Refresh();
        _needsRender = true;
    }

    /// <summary>Opens the bundled extension folder so it can be loaded unpacked in the browser.</summary>
    public void InstallBrowserExtension()
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "extension", "chromium");
        if (!Directory.Exists(dir)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            _state.ShowToast("\uE896", Loc.T("dl.ext.toast"), 3500);
        }
        catch { }
        _needsRender = true;
    }

    public void SetClipboardPersist(bool enabled)
    {
        _state.Settings.ClipboardPersist = enabled;
        _state.Settings.Save();
        _state.Clipboard.SetPersist(enabled);
        _needsRender = true;
    }

    public void CopyClip(int index)
    {
        var items = _state.Clipboard.Items;
        if (index < 0 || index >= items.Count) return;
        if (ClipboardHistory.WriteToClipboard(_hwnd, items[index].Text))
            _state.ShowToast("\uE8C8", Loc.T("clip.copied"));
        _needsRender = true;
    }

    public void RemoveClip(int index) { _state.Clipboard.Remove(index); _needsRender = true; }
    public void ClearClips() { _state.Clipboard.Clear(); _state.Scroll[(int)ViewKind.Clipboard] = 0; _needsRender = true; }

    // ---- notification history ----

    public void OpenNotification(NotifEntry entry)
    {
        if (entry.Aumid.Length == 0) return;
        AppLauncher.Activate(entry.Aumid);
        // Get out of the way of the app coming forward.
        _state.ClickExpanded = false;
        if (_state.Settings.ExpandMode == ExpandMode.Hover)
        {
            _state.HoverHeld = true;
            _heldByClick = true;
        }
        UpdateCamera();
        _needsRender = true;
    }

    public void RemoveNotification(NotifEntry entry) { _state.Notifications?.Remove(entry); _needsRender = true; }

    public void ClearNotifications()
    {
        _state.Notifications?.Clear();
        _state.Scroll[(int)ViewKind.Notifications] = 0;
        _needsRender = true;
    }

    public void SetNotificationsPersist(bool enabled)
    {
        _state.Settings.NotificationsPersist = enabled;
        _state.Settings.Save();
        _state.Notifications?.SetPersist(enabled);
        _needsRender = true;
    }

    public void PasteCalendarUrl()
    {
        string? url = CalendarService.NormalizeUrl(GetClipboardText());
        if (url == null)
        {
            _state.ShowToast("\uE7BA", Loc.T("settings.cal.invalid"), 2200);
        }
        else
        {
            _state.Settings.CalendarUrl = url;
            _state.Settings.Save();
            _state.ShowToast("\uE787", Loc.T("settings.cal.saved"), 1800);
            _calendar.RefreshNow();
        }
        _needsRender = true;
    }

    public void DisconnectCalendar()
    {
        _state.Settings.CalendarUrl = "";
        _state.Settings.Save();
        _calendar.RefreshNow();
        _needsRender = true;
    }

    public void SetCalendarReminders(bool enabled)
    {
        _state.Settings.CalendarReminders = enabled;
        _state.Settings.Save();
        _needsRender = true;
    }

    // ---- start-with-Windows registration ----
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "WinIsland";

    /// <summary>Re-applies the persisted startup preference to the HKCU Run key.</summary>
    private void SyncStartupRegistration()
    {
        // First launch after installing: if the installer's "Start with Windows"
        // option created the Run entry, adopt it as the setting instead of
        // removing it.
        if (!AppSettings.LoadedFromDisk && RunEntryExists())
        {
            _state.Settings.StartWithWindows = true;
            _state.Settings.Save();
        }
        ApplyStartupRegistration(_state.Settings.StartWithWindows);
    }

    private static bool RunEntryExists()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) != null;
        }
        catch { return false; }
    }

    private static void ApplyStartupRegistration(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            if (enabled)
            {
                string exe = Environment.ProcessPath ?? "";
                if (exe.Length > 0) key.SetValue(RunValueName, "\"" + exe + "\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { /* registry access can fail under lockdown policies; non-fatal */ }
    }

    // ---- inline keyboard capture ----
    private void InstallKeyboardHook()
    {
        if (_kbHook != IntPtr.Zero) return;
        _kbProc = KeyboardHook;
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, GetModuleHandle(null), 0);
    }

    private void RemoveKeyboardHook()
    {
        if (_kbHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_kbHook);
        _kbHook = IntPtr.Zero;
        _kbProc = null;
    }

    // ---- click-outside-to-collapse (click expand mode) ----
    //
    // The hook is installed and serviced on a dedicated thread that does nothing
    // but pump messages. This keeps WH_MOUSE_LL dispatch instant so it never
    // throttles system-wide cursor movement, even while the render thread is busy
    // animating the expanded panel.
    private void InstallMouseHook()
    {
        _mouseHookWanted = true;

        // Lazily spin up the hook thread on first use; it lives until shutdown.
        if (_mouseHookThread == null)
        {
            using var ready = new ManualResetEventSlim(false);
            _mouseHookThread = new Thread(() => MouseHookThreadProc(ready))
            {
                IsBackground = true,
                Name = "WinIsland.MouseHook",
            };
            _mouseHookThread.Start();
            ready.Wait(); // wait until the thread message queue exists
        }

        // Ask the hook thread to set the hook (SetWindowsHookEx must run there).
        if (_mouseHookThreadId != 0)
            PostThreadMessage(_mouseHookThreadId, WM_HOOK_INSTALL, IntPtr.Zero, IntPtr.Zero);
    }

    private void RemoveMouseHook()
    {
        _mouseHookWanted = false;
        if (_mouseHookThreadId != 0)
            PostThreadMessage(_mouseHookThreadId, WM_HOOK_REMOVE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// Dedicated thread body: owns the WH_MOUSE_LL hook and pumps a message loop so
    /// the hook callback is serviced immediately. Install/remove are driven by
    /// WM_HOOK_INSTALL / WM_HOOK_REMOVE posted from the render thread.
    /// </summary>
    private void MouseHookThreadProc(ManualResetEventSlim ready)
    {
        _mouseProc = MouseHook;
        _mouseHookThreadId = GetCurrentThreadId();

        // Force the thread to create its message queue before anyone posts to it.
        PeekMessage(out _, IntPtr.Zero, WM_USER, WM_USER, PM_NOREMOVE);
        ready.Set();

        while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0))
        {
            if (msg.message == WM_HOOK_INSTALL)
            {
                if (_mouseHook == IntPtr.Zero)
                    _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc!, GetModuleHandle(null), 0);
            }
            else if (msg.message == WM_HOOK_REMOVE)
            {
                if (_mouseHook != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_mouseHook);
                    _mouseHook = IntPtr.Zero;
                }
            }
            else if (msg.message == WM_QUIT)
            {
                break;
            }
        }

        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (uint)wParam == WM_LBUTTONDOWN
            && (((_state.Settings.ExpandMode == ExpandMode.Click && _state.ClickExpanded) || _state.FocusId != null))
            && !_state.Pinned)
        {
            var ms = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            // Coordinates are screen-space; the pill lives at (_winX,_winY) with
            // the rounded body offset inside the layered window.
            float lx = ms.pt.X - _winX;
            float ly = ms.pt.Y - _winY;
            bool insidePill = lx >= _pillL && lx <= _pillR && ly >= _pillT && ly <= _pillB;
            if (!insidePill)
            {
                // Collapse on the next loop turn. Don't swallow the click so the
                // user's click still lands on whatever is underneath.
                _state.ClickExpanded = false;
                _state.FocusId = null;
                _needsRender = true;
                PostMessage(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
                UpdateCamera();
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (_state.Composer.Active || _state.FocusId != null))
        {
            uint msg = (uint)wParam;
            var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)kb.vkCode;
            bool isModifier = vk is VK_SHIFT or VK_CONTROL or VK_MENU or VK_CAPITAL
                or VK_LWIN or VK_RWIN
                or VK_LSHIFT or VK_RSHIFT or VK_LCONTROL or VK_RCONTROL or VK_LMENU or VK_RMENU;

            // Let system shortcuts through (Alt+Tab, Win combos, Alt+F4) so the
            // user is never trapped in the composer. Only the left Alt counts:
            // the right one is AltGr, which types characters (/ ? ° on ABNT2).
            bool systemCombo = (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
                || (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

            if (!systemCombo)
            {
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    if (!isModifier && (_state.FocusId != null ? HandleFieldKey(kb) : HandleComposerKey(kb)))
                    {
                        _needsRender = true;
                        PostMessage(_hwnd, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero);
                        return (IntPtr)1; // swallow so it doesn't leak to the app behind
                    }
                }
                else if (msg == WM_KEYUP && !isModifier)
                {
                    // Swallow the matching key-up too (modifiers pass through so the OS
                    // keeps tracking Shift/Caps for character translation).
                    return (IntPtr)1;
                }
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    /// <summary>Ctrl held for a shortcut (AltGr also reports Ctrl, but types characters).</summary>
    private static bool CtrlDown() =>
        (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 && (GetAsyncKeyState(VK_RMENU) & 0x8000) == 0;

    /// <summary>Returns true when the key was consumed by the composer.</summary>
    private bool HandleComposerKey(KBDLLHOOKSTRUCT kb)
    {
        var comp = _state.Composer;
        int vk = (int)kb.vkCode;
        bool ctrl = CtrlDown();

        switch (vk)
        {
            case VK_RETURN: ComposerCommit(); return true;
            case VK_ESCAPE: ComposerCancel(); return true;
            case VK_BACK: comp.Backspace(); return true;
            case VK_DELETE: comp.DeleteForward(); return true;
            case VK_LEFT: comp.MoveCaret(-1); return true;
            case VK_RIGHT: comp.MoveCaret(1); return true;
            case VK_HOME: comp.CaretHome(); return true;
            case VK_END: comp.CaretEnd(); return true;
        }

        if (ctrl)
        {
            if (vk == VK_KEY_V) comp.Insert(GetClipboardText());
            return true; // swallow other Ctrl combos rather than typing letters
        }

        string s = TranslateKey(kb);
        if (!string.IsNullOrEmpty(s)) comp.Insert(s);
        return true; // while composing, every non-modifier key is ours
    }

    /// <summary>Maps a key event to typed text, honouring Shift/Caps and layout.</summary>
    private static string TranslateKey(KBDLLHOOKSTRUCT kb)
    {
        var state = new byte[256];
        GetKeyboardState(state);
        // The LL hook fires before the OS updates its state, so refresh modifiers.
        state[VK_SHIFT] = (byte)((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0 ? 0x80 : 0);
        state[VK_CONTROL] = (byte)((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 ? 0x80 : 0);
        state[VK_MENU] = (byte)((GetAsyncKeyState(VK_MENU) & 0x8000) != 0 ? 0x80 : 0);
        state[VK_CAPITAL] = (byte)((GetKeyState(VK_CAPITAL) & 1) != 0 ? 1 : 0);

        var sb = new System.Text.StringBuilder(8);
        int rc = ToUnicode(kb.vkCode, kb.scanCode, state, sb, sb.Capacity, 0);
        if (rc <= 0) return "";

        var outSb = new System.Text.StringBuilder(rc);
        foreach (char ch in sb.ToString())
            if (!char.IsControl(ch)) outSb.Append(ch);
        return outSb.ToString();
    }

    private string GetClipboardText()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return "";
        if (!OpenClipboard(_hwnd)) return "";
        try
        {
            IntPtr h = GetClipboardData(CF_UNICODETEXT);
            if (h == IntPtr.Zero) return "";
            IntPtr ptr = GlobalLock(h);
            if (ptr == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(ptr) ?? ""; }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }

    public void ToggleTab(ViewKind view)
    {
        var enabled = _state.Settings.EnabledTabs;
        if (enabled.Contains(view)) enabled.Remove(view);
        else
        {
            // Keep the configured display order rather than append order.
            enabled.Add(view);
            enabled.Sort((x, y) =>
                Array.IndexOf(AppSettings.ToggleableTabs, x)
                    .CompareTo(Array.IndexOf(AppSettings.ToggleableTabs, y)));
        }

        // If the current view just got hidden, fall back to the first visible
        // tab (or Settings, which is always present).
        if (_state.View != ViewKind.Settings && !enabled.Contains(_state.View))
        {
            _state.View = enabled.Count > 0 ? enabled[0] : ViewKind.Settings;
            UpdateCamera();
        }

        _state.Settings.Save();
        _needsRender = true;
    }

    // ---- AI assistant ----

    private void RegisterAiHotkey()
    {
        if (_aiHotkeyRegistered) { UnregisterHotKey(_hwnd, AiHotkeyId); _aiHotkeyRegistered = false; }
        _state.AiHotkeyOk = true;
        if (!_state.Settings.AiHotkey) return;
        _aiHotkeyRegistered = RegisterHotKey(_hwnd, AiHotkeyId, MOD_ALT | MOD_NOREPEAT, VK_SPACE);
        _state.AiHotkeyOk = _aiHotkeyRegistered;
        if (!_aiHotkeyRegistered) ErrorLog.Info("assistant", "Alt+Space is taken by another app");
    }

    /// <summary>Alt+Space: open the assistant with the prompt focused, or close it.</summary>
    private void ToggleAssistant()
    {
        if (!_state.Settings.EnabledTabs.Contains(ViewKind.Assistant)) return;
        bool open = _state.FocusId == "ai" && _state.View == ViewKind.Assistant
            && _state.IsExpanded(_state.Settings.ExpandMode);
        if (open)
        {
            _state.FocusId = null;
            _state.ClickExpanded = false;
        }
        else
        {
            SelectView(ViewKind.Assistant);
            if (_state.Settings.ExpandMode == ExpandMode.Click) _state.ClickExpanded = true;
            if (_state.AiSettingsOpen) CloseAiSettings();
            _state.FocusId = "ai";
            HoldFocus();
        }
        _needsRender = true;
        UpdateCamera();
    }

    private string ClipPreview()
    {
        string s = GetClipboardText();
        return s.Length > 12000 ? s[..12000] : s;
    }

    private static string OneLinePreview(string s)
    {
        s = string.Join(" ", s.Replace('\r', ' ').Replace('\n', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));
        s = s.Replace("**", "").Replace("`", "").Replace("# ", "");
        return s.Length > 90 ? s[..90] + "…" : s;
    }

    /// <summary>Keys for the focused text field (assistant prompt or a settings value).</summary>
    private bool HandleFieldKey(KBDLLHOOKSTRUCT kb)
    {
        string? id = _state.FocusId;
        if (id == null) return false;
        bool prompt = id == "ai";
        HoldFocus();
        var f = prompt ? _state.AiInput : _state.FieldEdit;
        int vk = (int)kb.vkCode;
        bool ctrl = CtrlDown();
        bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

        switch (vk)
        {
            case VK_RETURN:
                if (prompt) { if (shift) f.Insert("\n"); else AiSend(); }
                else CommitField();
                return true;
            case VK_ESCAPE:
                _state.FocusId = null;
                if (prompt) _state.ClickExpanded = false; // Esc closes the assistant
                return true;
            case VK_BACK: f.Backspace(ctrl); return true;
            case VK_DELETE: f.DeleteForward(); return true;
            case VK_LEFT: f.MoveCaret(-1); return true;
            case VK_RIGHT: f.MoveCaret(1); return true;
            case VK_HOME: f.Home(); return true;
            case VK_END: f.End(); return true;
            case VK_UP:
            case VK_DOWN:
                if (prompt) ScrollView(ViewKind.Assistant, (vk == VK_UP ? -48 : 48) * _scale);
                return true;
        }

        if (ctrl)
        {
            if (vk == VK_KEY_V) f.Insert(GetClipboardText());
            return true;
        }

        string s = TranslateKey(kb);
        if (!string.IsNullOrEmpty(s)) f.Insert(s);
        return true;
    }

    public void AiFocusInput()
    {
        if (_state.Composer.Active) _state.Composer.Close();
        _state.FocusId = "ai";
        HoldFocus();
        _needsRender = true;
    }

    /// <summary>Keeps the island open for the focused field a few more seconds.</summary>
    private void HoldFocus() =>
        Interlocked.Exchange(ref _state.FocusHoldUntil, DateTime.UtcNow.Ticks + FocusHoldTicks);

    private const long FocusHoldTicks = 6 * TimeSpan.TicksPerSecond;

    public void AiSend()
    {
        string text = _state.AiInput.Text.Trim();
        if (text.Length == 0 || _state.Ai.Busy) return;
        _state.AiInput.Clear();
        _ai.Send(text);
        HoldFocus();
        _needsRender = true;
    }

    public void AiStop() { _ai.Cancel(); _needsRender = true; }

    public void AiNewChat()
    {
        _ai.NewChat();
        _state.AiInput.Clear();
        _state.AiClipMenu = false;
        _state.Scroll[(int)ViewKind.Assistant] = 0;
        _needsRender = true;
    }

    public void AiRetry() { _ai.Retry(); _needsRender = true; }

    public void AiQuickAction(string kind)
    {
        if (_state.Ai.Busy) return;
        string clip = GetClipboardText().Trim();
        if (clip.Length == 0) return;
        if (clip.Length > 12000) clip = clip[..12000];
        string prompt = Loc.T("ai.prompt." + kind) + "\n\n\"\"\"\n" + clip + "\n\"\"\"";
        string preview = OneLinePreview(clip);
        if (preview.Length > 60) preview = preview[..60] + "…";
        _ai.Send(prompt, Loc.T("ai.act." + kind) + ": \u201C" + preview + "\u201D");
        _state.AiClipMenu = false;
        _state.FocusId = "ai";
        HoldFocus();
        _needsRender = true;
    }

    public void AiCopy(string text)
    {
        if (ClipboardHistory.WriteToClipboard(_hwnd, text)) _state.ShowToast("\uE8C8", Loc.T("ai.copied"));
        _needsRender = true;
    }

    public void SetAiProvider(AiProvider provider)
    {
        _state.Settings.AiProvider = provider;
        _state.Settings.Save();
        if (_state.FocusId != null && _state.FocusId != "ai") _state.FocusId = null;
        _state.AiConfirmRemove = null;
        _ai.ResetModels();
        if (provider == AiProvider.Api) _ai.RefreshModels();
        _needsRender = true;
    }

    public void SetAiHotkey(bool enabled)
    {
        _state.Settings.AiHotkey = enabled;
        _state.Settings.Save();
        RegisterAiHotkey();
        _needsRender = true;
    }

    public void SetAiFailover(bool enabled)
    {
        _state.Settings.AiFailover = enabled;
        _state.Settings.Save();
        _needsRender = true;
    }

    // The settings page shares the assistant's scroll slot: the chat's
    // position is put aside while it shows.
    private float _aiChatScroll;

    public void AiToggleSettings()
    {
        if (_state.AiSettingsOpen) { CloseAiSettings(); AiFocusInput(); return; }
        if (_state.Composer.Active) _state.Composer.Close();
        _aiChatScroll = _state.Scroll[(int)ViewKind.Assistant];
        _state.Scroll[(int)ViewKind.Assistant] = 0;
        _state.AiSettingsOpen = true;
        _state.AiClipMenu = false;
        _state.FocusId = null;
        _needsRender = true;
    }

    private void CloseAiSettings()
    {
        _state.AiSettingsOpen = false;
        _state.AiConfirmRemove = null;
        if (_state.FocusId != null && _state.FocusId != "ai") { _state.FieldEdit.Clear(); _state.FocusId = null; }
        _state.Scroll[(int)ViewKind.Assistant] = _aiChatScroll;
        _needsRender = true;
    }

    public void AiToggleClipMenu()
    {
        _state.AiClipMenu = !_state.AiClipMenu;
        _needsRender = true;
    }

    /// <summary>The account in use, stored in the settings (the synthesized PC login is added on first change).</summary>
    private AiAccount? EditableAccount()
    {
        var st = _state.Settings;
        var acc = AiCatalog.ActiveAccount(st, st.AiProvider);
        if (acc == null) return null;
        if (!st.AiAccounts.Any(a => a.Id == acc.Id))
        {
            st.AiAccounts = new List<AiAccount>(st.AiAccounts) { acc };
            st.AiActive[st.AiProvider.ToString()] = acc.Id;
        }
        return acc;
    }

    public void AiAddAccount()
    {
        var st = _state.Settings;
        var p = st.AiProvider;
        var info = AiCatalog.Get(p);
        var current = AiCatalog.ActiveAccount(st, p);
        var list = new List<AiAccount>(st.AiAccounts);
        // The PC's own login stays in the pool, first.
        if (info.Kind != AiKind.Api && !list.Any(a => a.Provider == p)) list.Add(AiCatalog.DefaultAccount(p));
        var acc = new AiAccount { Provider = p, Isolated = info.Kind != AiKind.Api };
        if (info.Kind == AiKind.Api && current != null)
        {
            // Usually another key for the same endpoint: keep its address and model.
            acc.ApiUrl = current.ApiUrl;
            acc.ApiModel = current.ApiModel;
        }
        list.Add(acc);
        st.AiAccounts = list;
        st.AiActive[p.ToString()] = acc.Id;
        st.Save();
        _state.AiConfirmRemove = null;
        _ai.ResetModels();
        if (info.Kind == AiKind.Api) BeginEditField(acc.ApiUrl.Length > 0 ? "ai.key" : "ai.url");
        else AiLogin();
        _needsRender = true;
    }

    public void AiSelectAccount(string id)
    {
        var st = _state.Settings;
        st.AiActive[st.AiProvider.ToString()] = id;
        st.Save();
        _ai.ClearCooldown(id);
        _state.AiConfirmRemove = null;
        if (_state.FocusId != null && _state.FocusId != "ai") { _state.FieldEdit.Clear(); _state.FocusId = null; }
        _ai.ResetModels();
        if (st.AiProvider == AiProvider.Api) _ai.RefreshModels();
        _needsRender = true;
    }

    public void AiRemoveAccount(string id)
    {
        // First tap asks, the second removes.
        if (_state.AiConfirmRemove != id) { _state.AiConfirmRemove = id; _needsRender = true; return; }
        _state.AiConfirmRemove = null;
        var st = _state.Settings;
        var acc = st.AiAccounts.FirstOrDefault(a => a.Id == id);
        if (acc != null)
        {
            st.AiAccounts = st.AiAccounts.Where(a => a.Id != id).ToList();
            if (acc.Isolated) AiService.DeleteAccountData(acc.Id);
            string key = acc.Provider.ToString();
            if (st.AiActive.TryGetValue(key, out var cur) && cur == id)
            {
                var next = st.AiAccounts.FirstOrDefault(a => a.Provider == acc.Provider);
                if (next != null) st.AiActive[key] = next.Id; else st.AiActive.Remove(key);
            }
            st.Save();
        }
        if (_state.FocusId != null && _state.FocusId != "ai") { _state.FieldEdit.Clear(); _state.FocusId = null; }
        _ai.ResetModels();
        if (st.AiProvider == AiProvider.Api) _ai.RefreshModels();
        _needsRender = true;
    }

    public void AiLogin()
    {
        var st = _state.Settings;
        var acc = AiCatalog.ActiveAccount(st, st.AiProvider);
        if (acc == null) return;
        string? err = AiService.OpenLoginTerminal(acc, st.AiAcpCommand);
        if (err != null) ShowAlert("\uE783", Loc.T("ai.acc.loginfailed"), err, 6000);
        _needsRender = true;
    }

    public void BeginEditField(string id)
    {
        var st = _state.Settings;
        var acc = AiCatalog.ActiveAccount(st, st.AiProvider);
        bool api = st.AiProvider == AiProvider.Api;
        st.AiServiceModels.TryGetValue(st.AiProvider.ToString(), out var serviceModel);
        string value = id switch
        {
            "ai.url" => acc?.ApiUrl ?? "",
            "ai.model" => api ? acc?.ApiModel ?? "" : serviceModel ?? "",
            "ai.acc.name" => acc?.Name ?? "",
            "ai.cmd" => st.AiAcpCommand,
            _ => "", // the key is never shown again; typing replaces it
        };
        _state.FieldEdit.Set(value);
        _state.FocusId = id;
        _state.AiConfirmRemove = null;
        HoldFocus();
        // Opening the model picker with nothing listed yet: ask the API or agent.
        if (id == "ai.model" && AiCatalog.Get(st.AiProvider).Kind != AiKind.Cli && _state.AiModels.Length == 0) _ai.RefreshModels();
        _needsRender = true;
    }

    public void CommitField()
    {
        string? id = _state.FocusId;
        if (id == null || id == "ai") return;
        var st = _state.Settings;
        string v = _state.FieldEdit.Text.Trim();
        bool api = st.AiProvider == AiProvider.Api;
        var acc = id == "ai.cmd" || (id == "ai.model" && !api) ? null : EditableAccount();
        bool refresh = false;
        switch (id)
        {
            case "ai.url":
                if (acc != null) { acc.ApiUrl = v; acc.RouteUrl = ""; refresh = true; }
                break;
            case "ai.model":
            {
                // A partial name that matches a single listed model picks it.
                var models = _state.AiModels;
                if (v.Length > 0 && !models.Contains(v))
                {
                    var hits = models.Where(m => m.Contains(v, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (hits.Length == 1) v = hits[0];
                }
                if (api) { if (acc != null) acc.ApiModel = v; }
                else SetServiceModel(v);
                break;
            }
            case "ai.key":
                if (acc != null) { acc.Key = AiService.ProtectKey(v); if (api) { acc.RouteUrl = ""; refresh = true; } }
                break;
            case "ai.acc.name":
                if (acc != null) acc.Name = v;
                break;
            case "ai.cmd":
                st.AiAcpCommand = v;
                _ai.ResetModels();
                break;
        }
        st.Save();
        _state.FieldEdit.Clear();
        _state.FocusId = null;
        // A new address or key: find its route again and list the models.
        if (refresh) _ai.RefreshModels();
        _needsRender = true;
    }

    private void SetServiceModel(string model)
    {
        var st = _state.Settings;
        string key = st.AiProvider.ToString();
        if (model.Length == 0) st.AiServiceModels.Remove(key);
        else st.AiServiceModels[key] = model;
    }

    public void PickModel(string id)
    {
        var st = _state.Settings;
        if (st.AiProvider == AiProvider.Api) { if (EditableAccount() is { } acc) acc.ApiModel = id; }
        else SetServiceModel(id);
        st.Save();
        _state.FieldEdit.Clear();
        _state.FocusId = null;
        _needsRender = true;
    }

    /// <summary>Horizontal window origin for the configured anchor side.</summary>
    private int ComputeWinX(int screenW)
    {
        int margin = (int)(8 * _scale);
        return _state.Settings.Position switch
        {
            IslandSide.Left => margin,
            IslandSide.Right => screenW - _pw - margin,
            _ => (screenW - _pw) / 2,
        };
    }

    private void UpdateCamera()
    {
        bool active = _state.IsExpanded(_state.Settings.ExpandMode)
            && _state.View == ViewKind.Camera;
        _camera.SetActive(active);
    }
}
