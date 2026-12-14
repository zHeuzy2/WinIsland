using SkiaSharp;

namespace WinIsland;

public enum ViewKind { Music, Timer, Camera, Tasks, Agenda, Monitor, Clipboard, Tray, Settings, Assistant, Notifications }

public sealed class MediaSnapshot
{
    public bool HasSession;
    public string Title = "";
    public string Artist = "";
    public string Album = "";
    public bool IsPlaying;
    public SKImage? Art;
    public string ArtKey = "";

    /// <summary>AppUserModelId of the app that owns the media session (e.g. "Spotify.exe", "Chrome").</summary>
    public string SourceApp = "";

    /// <summary>Dominant vivid color extracted from the album art (null for grayscale/no art).</summary>
    public SKColor? ArtColor;

    // Playback position (for the compact elapsed-time readout).
    public double PositionSec;
    public double DurationSec;
    public long PosTicks; // UtcNow ticks when Position was sampled

    /// <summary>Playback position right now: the sampled position plus the time since it was sampled.</summary>
    public double ElapsedNow()
    {
        double elapsed = PositionSec;
        if (IsPlaying && PosTicks > 0)
            elapsed += (DateTime.UtcNow.Ticks - PosTicks) / 1e7;
        if (DurationSec > 0) elapsed = Math.Min(elapsed, DurationSec);
        return Math.Max(0, elapsed);
    }
}

public enum LyricsStatus { None, Loading, Synced, Plain, NotFound }

/// <summary>A file kept on the island's tray (a reference: the file itself stays where it is).</summary>
public sealed class TrayItem
{
    public string Path { get; set; } = "";
    public DateTime AddedUtc { get; set; }

    [System.Text.Json.Serialization.JsonIgnore] public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\')) is { Length: > 0 } n ? n : Path;
    /// <summary>Refreshed by TrayStore (disk checks stay off the render thread).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public volatile bool IsFolder;
    [System.Text.Json.Serialization.JsonIgnore] public volatile bool Missing;
    /// <summary>Shell thumbnail or icon, loaded in the background.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public volatile SKImage? Thumb;
}

/// <summary>A phone or computer running LocalSend on the local network.</summary>
public sealed record LsDevice(string Fingerprint, string Alias, string Ip, int Port, string Protocol, string? DeviceType, string? DeviceModel)
{
    public DateTime LastSeenUtc { get; init; } = DateTime.UtcNow;
    public bool IsMobile => DeviceType == "mobile";
    public bool IsQuickShare => Protocol == "qs";
}

/// <summary>A phone asking to send files to this PC; answered from the island.</summary>
public sealed class IncomingRequest
{
    public string From = "";
    public int FileCount;
    public long TotalBytes;
    public string FirstName = "";
    /// <summary>Up to a few file names, for the preview chips.</summary>
    public List<string> Names = new();
    /// <summary>When the request arrived (drives the countdown; it times out after <see cref="TimeoutSec"/>).</summary>
    public DateTime CreatedUtc = DateTime.UtcNow;
    public const int TimeoutSec = 60;
    /// <summary>"LocalSend" or "Quick Share".</summary>
    public string Via = "LocalSend";
    /// <summary>Quick Share's 4-digit code (also shown on the phone), empty for LocalSend.</summary>
    public string Pin = "";
    public readonly TaskCompletionSource<bool> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>A battery level of a connected Bluetooth device.</summary>
public sealed record BtBattery(string Address, string Name, int Percent, bool IsAudio);

/// <summary>A download in progress, from the browser extension or the Downloads folder watcher.</summary>
public sealed class DownloadItem
{
    public string Id = "";
    public string Name = "";
    public long Received;
    /// <summary>Total size in bytes, or -1 when unknown (folder watcher).</summary>
    public long Total = -1;
    public double BytesPerSec;
    /// <summary>True when the data comes from the browser extension (exact progress).</summary>
    public bool Exact;

    // LocalSend transfers reuse the same live activity.
    /// <summary>Sending to a phone (up arrow) rather than downloading.</summary>
    public bool Upload;
    /// <summary>Optional status line instead of the speed ("waiting for the phone…").</summary>
    public string? Status;

    public float? Fraction => Total > 0 ? (float)Math.Clamp((double)Received / Total, 0, 1) : null;
}

public readonly record struct LyricLine(double Time, string Text);

/// <summary>Lyrics of the current track, published by LyricsService.</summary>
public sealed class LyricsSnapshot
{
    /// <summary>Track key (MediaSnapshot.ArtKey) these lyrics belong to.</summary>
    public string Key = "";
    public LyricsStatus Status = LyricsStatus.None;

    /// <summary>Time-stamped lines, sorted by time. Empty text marks an instrumental break.</summary>
    public LyricLine[] Lines = Array.Empty<LyricLine>();

    /// <summary>Unsynced lyrics, one entry per line (Status == Plain).</summary>
    public string[] PlainLines = Array.Empty<string>();

    /// <summary>Highlight lines a touch early, like Apple Music, so they never feel late.</summary>
    public const double Lead = 0.25;

    /// <summary>Index of the line being sung at <paramref name="t"/> seconds, or -1 before the first line.</summary>
    public int IndexAt(double t)
    {
        t += Lead;
        int lo = 0, hi = Lines.Length - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Lines[mid].Time <= t) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }

    /// <summary>The synced line for the given track at its current position, or null (not synced, gap, other track).</summary>
    public string? CurrentLine(MediaSnapshot media)
    {
        if (Status != LyricsStatus.Synced || Key != media.ArtKey) return null;
        int i = IndexAt(media.ElapsedNow());
        if (i < 0) return null;
        string text = Lines[i].Text;
        return text.Length == 0 ? null : text;
    }
}

public sealed class WeatherSnapshot
{
    public bool HasData;
    public double TempC;
    public int WeatherCode; // WMO weather interpretation code
    public string City = "";
}

/// <summary>System resource usage, published once per second by MonitorService.</summary>
public sealed class MonitorSnapshot
{
    public bool HasData;
    public float CpuPercent;
    public float RamPercent;
    public double RamUsedGb;
    public double RamTotalGb;
    public double NetDownBps; // bytes per second
    public double NetUpBps;

    // Oldest → newest samples (fixed length).
    public float[] CpuHistory = Array.Empty<float>();
    public float[] RamHistory = Array.Empty<float>();
    public float[] DownHistory = Array.Empty<float>();
    public float[] UpHistory = Array.Empty<float>();
}

public enum CalendarStatus { NotConfigured, Loading, Ok, Error }

public sealed class CalendarEvent
{
    public string Title = "";
    public string Location = "";
    public DateTime Start; // local time
    public DateTime End;   // local time
    public bool AllDay;

    public bool IsOngoing(DateTime now) => Start <= now && End > now;
}

public sealed class CalendarSnapshot
{
    public CalendarStatus Status = CalendarStatus.NotConfigured;
    public string? Error;
    public DateTime LastSync;
    public List<CalendarEvent> Events = new(); // upcoming/ongoing, sorted by start

    /// <summary>The next timed (non all-day) event that hasn't ended yet.</summary>
    public CalendarEvent? NextTimed(DateTime now) =>
        Events.FirstOrDefault(e => !e.AllDay && e.End > now);
}

public sealed class AlertInfo
{
    public string Icon = "";
    public string Title = "";
    public string? Subtitle;
    public SKColor Accent = new(10, 132, 255);
    public SKImage? Image; // optional artwork shown instead of the glyph
    /// <summary>Image is an app icon (drawn whole on a tile) rather than album art.</summary>
    public bool AppIcon;
    /// <summary>When set (0..1), a progress bar replaces the subtitle line.</summary>
    public float? Progress;
    /// <summary>Clicking the alert runs this (e.g. opens the app that sent a notification) and dismisses it.</summary>
    public Action? OnClick;
}

/// <summary>
/// Shared, thread-safe-ish application state. Background services update it and
/// the render loop reads it. Reference assignments for snapshots are atomic;
/// simple value fields are marked volatile.
/// </summary>
public sealed class AppState
{
    public volatile MediaSnapshot Media = new();
    public volatile WeatherSnapshot Weather = new();
    public volatile MonitorSnapshot Monitor = new();
    public volatile CalendarSnapshot Calendar = new();
    public volatile LyricsSnapshot Lyrics = new();

    // Media-session apps seen this run (AppUserModelIds), for Settings › Media apps.
    public volatile string[] MediaSeenApps = Array.Empty<string>();

    // Microphone privacy indicator (MicService): apps recording right now.
    public volatile bool MicInUse;
    public volatile string[] MicApps = Array.Empty<string>();

    // Connected Bluetooth devices that report a battery level (ConnectivityService).
    public volatile BtBattery[] BtBatteries = Array.Empty<BtBattery>();

    // Downloads in progress (DownloadService), oldest first.
    public volatile DownloadItem[] Downloads = Array.Empty<DownloadItem>();

    // LocalSend: devices seen on the network, transfers in progress (shown like
    // downloads), an incoming request waiting for Accept/Decline, and files
    // waiting for the user to pick which device to send them to (UI thread).
    public volatile LsDevice[] Phones = Array.Empty<LsDevice>();
    /// <summary>Android phones found through Quick Share (Protocol == "qs").</summary>
    public volatile LsDevice[] QsDevices = Array.Empty<LsDevice>();
    /// <summary>Every send target: Quick Share phones first (native on Android), then LocalSend devices.</summary>
    public LsDevice[] AllPhones => QsDevices.Concat(Phones).ToArray();
    public volatile DownloadItem[] Transfers = Array.Empty<DownloadItem>();
    public volatile IncomingRequest? Incoming;
    public List<string>? SendPick;
    /// <summary>Drop targets laid out by the renderer this frame (window pixels → "tray" or a device fingerprint).</summary>
    public List<(SKRect rect, string target)> DropTargets = new();
    public volatile bool DownloadExtension; // the browser extension reported in this session

    // Lyrics panel (UI thread). LyricsScroll is a manual offset from wheel
    // browsing; it eases back to the active line a few seconds after the last
    // wheel tick (LyricsScrollTicks).
    public bool LyricsOpen;
    public float LyricsScroll;
    public long LyricsScrollTicks;

    // Extra compact-pill width (logical px) to fit the sung line, eased by the renderer.
    public volatile float CompactLyricExtra;

    // Interaction
    public volatile bool Hovered;
    public volatile bool Pinned;
    public volatile bool ClickExpanded; // used when ExpandMode == Click
    // Hover mode: the pointer arrived over a clickable alert, so hovering keeps
    // the alert up instead of opening the island (until the pointer leaves).
    public volatile bool HoverHeld;

    // A window (maximized, full screen) sits under the closed island, so it
    // shrinks to a thin bar. PeekUntilTicks briefly shows it at full size
    // anyway (track change), as UTC ticks.
    public volatile bool Covered;
    public long PeekUntilTicks;

    // AI assistant: chat snapshot (swapped whole by AiService), the prompt
    // field, the inline settings editor and which field has keyboard focus
    // (null = none; "ai" = prompt, "ai.url" / "ai.model" / "ai.key" = settings).
    // A focused field holds the island open until Esc or a click outside.
    public volatile WinIsland.Services.AiSnapshot Ai = new();
    public readonly TextField AiInput = new(8000, multiline: true);
    public readonly TextField FieldEdit = new(600, multiline: false);
    public volatile string? FocusId;
    // A focused field keeps the island open only until this moment (UTC
    // ticks); typing, sending and a running answer push it forward.
    public long FocusHoldUntil;
    // False when another app already owns the Alt+Space shortcut.
    public volatile bool AiHotkeyOk = true;
    // Models offered by the configured API (GET /models), and a status line
    // ("Buscando modelos…", "12 modelos", or the error).
    public volatile string[] AiModels = Array.Empty<string>();
    public volatile string AiModelsStatus = "";
    // The assistant's own settings page (the gear in the chat) is showing.
    public volatile bool AiSettingsOpen;
    // Clipboard quick actions unfolded under the prompt bar.
    public volatile bool AiClipMenu;
    // Lines the prompt bar shows (1-4), laid out by the renderer; sizes the bar.
    public volatile int AiInputLines = 1;
    // Account waiting for a second tap to be removed (null = none).
    public volatile string? AiConfirmRemove;
    // Accounts resting after a limit (id → until, UTC), published by AiService.
    public volatile IReadOnlyDictionary<string, DateTime> AiCooldowns = new Dictionary<string, DateTime>();
    // Latest text on the clipboard (for the assistant's quick actions). UI thread.
    public string ClipText = "";
    public ViewKind View = ViewKind.Music;

    // Pointer position in window-local physical pixels (UI thread only). Drives
    // hover/press feedback in the renderer.
    public bool PointerInside;
    public float PointerX, PointerY;
    public bool PointerDown;

    // System output volume (0..1, -1 = unknown), polled by SystemHudService.
    // When the media app's own audio session is found, these reflect that app
    // only (VolumeIsApp = true); otherwise they mirror the master volume.
    public volatile float Volume = -1f;
    public volatile bool Muted;
    public volatile bool VolumeIsApp;

    // Direction of the last manual skip (+1 next, -1 previous), used to slide the
    // artwork the right way when the track changes.
    public volatile int SkipDir = 1;
    public long SkipTicks;

    // Transient toast chip shown over the expanded panel (pin mode, "copied", …).
    // ToastExpiryTicks == 0 means no toast.
    public long ToastExpiryTicks;
    public int ToastDurationMs = 1400;
    public string ToastIcon = "";
    public string ToastText = "";

    public bool ToastActive =>
        ToastExpiryTicks != 0 && DateTime.UtcNow.Ticks <= ToastExpiryTicks;

    /// <summary>Schedules a toast chip for the given duration.</summary>
    public void ShowToast(string icon, string text, int durationMs = 1400)
    {
        ToastIcon = icon;
        ToastText = text;
        ToastDurationMs = durationMs;
        ToastExpiryTicks = DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(durationMs).Ticks;
    }

    /// <summary>Per-view scroll offsets (logical px), indexed by (int)ViewKind.</summary>
    public readonly float[] Scroll = new float[Enum.GetValues<ViewKind>().Length];

    /// <summary>
    /// Whether the island body should be expanded, taking into account the
    /// configured expand mode (hover vs click), pin state and the composer.
    /// </summary>
    public bool IsExpanded(ExpandMode mode) =>
        (mode == ExpandMode.Hover ? Hovered && !HoverHeld : ClickExpanded) || Pinned || Composer.Active || DropHover || Incoming != null || (FocusId != null && DateTime.UtcNow.Ticks < Interlocked.Read(ref FocusHoldUntil));

    // File tray (UI thread). DropHover is set while files are dragged over the
    // island; DropX/DropY is the cursor in window-local physical pixels.
    public Services.TrayStore? Tray;
    public bool DropHover;
    public float DropX, DropY;

    // Persisted user settings (loaded at startup, mutated on the UI thread).
    public AppSettings Settings = new();

    // Inline task composer (typing area drawn inside the Tasks view). Lives and
    // is mutated on the UI thread only.
    public readonly Composer Composer = new();

    // Clipboard history (UI thread only).
    public readonly Services.ClipboardHistory Clipboard = new();

    // Notification history (thread-safe; created at startup with a repaint callback).
    public Services.NotificationHistory? Notifications;
    // Windows refused notification access, so nothing reaches the island or the history.
    public volatile bool NotifDenied;

    // Media seek interaction (driven on the UI thread). While the user is
    // dragging/clicking the progress bar, the bar follows the cursor instead of
    // the reported playback position. MediaSeekStickyTicks keeps the preview
    // pinned for a short moment after committing so the bar doesn't snap back
    // before GSMTC reports the new position on its next poll.
    public volatile bool MediaSeeking;
    public double MediaSeekFraction;
    public long MediaSeekStickyTicks;

    // Volume slider drag (UI thread). While dragging, the slider shows this
    // value instead of the polled one.
    public bool VolumeDragging;
    public float VolumeDragValue;

    // Timer (updated on timer thread)
    public volatile bool TimerRunning;
    public volatile int TimerRemaining;
    public volatile int TimerTotal = 25 * 60;
    public volatile string TimerLabel = "Foco";
    public int TimerAccentArgb = unchecked((int)0xFFFF6B6B);

    // Camera frame: a reusable bitmap guarded by CameraLock (written by the
    // camera thread, read by the render thread).
    public readonly object CameraLock = new();
    public SKBitmap? CameraBitmap;
    public volatile bool HasCameraFrame;
    public volatile string? CameraError;

    // Alert (transient)
    private AlertInfo? _alert;
    private long _alertExpiryTicks;
    private readonly object _alertLock = new();

    public void SetAlert(AlertInfo alert, int durationMs)
    {
        lock (_alertLock)
        {
            _alert = alert;
            _alertExpiryTicks = DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(durationMs).Ticks;
        }
    }

    /// <summary>Removes the alert if it's still the one showing.</summary>
    public void ClearAlert(AlertInfo alert)
    {
        lock (_alertLock)
            if (ReferenceEquals(_alert, alert)) _alert = null;
    }

    public AlertInfo? GetActiveAlert()
    {
        lock (_alertLock)
        {
            if (_alert == null) return null;
            if (DateTime.UtcNow.Ticks > _alertExpiryTicks)
            {
                _alert = null;
                return null;
            }
            return _alert;
        }
    }

    /// <summary>Seconds until the active alert expires, or -1 when there is none.</summary>
    public double AlertSecondsLeft()
    {
        lock (_alertLock)
        {
            if (_alert == null) return -1;
            return Math.Max(0, (_alertExpiryTicks - DateTime.UtcNow.Ticks) / 1e7);
        }
    }

    public bool ExpandedRequested => Hovered || Pinned || Composer.Active;

    // ---- app updates (written from background tasks, read by the renderer) ----
    public volatile UpdateStatus Update = UpdateStatus.Idle;
    public volatile string UpdateVersion = "";
    public volatile float UpdateProgress;
}

public enum UpdateStatus { Idle, Checking, UpToDate, Available, Downloading, Failed }
