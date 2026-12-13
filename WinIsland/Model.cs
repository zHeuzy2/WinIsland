using SkiaSharp;

namespace WinIsland;

public enum ViewKind { Music, Timer, Camera, Tasks, Agenda, Monitor, Clipboard, Settings }

public sealed class MediaSnapshot
{
    public bool HasSession;
    public string Title = "";
    public string Artist = "";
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
    /// <summary>When set (0..1), a progress bar replaces the subtitle line.</summary>
    public float? Progress;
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

    // Interaction
    public volatile bool Hovered;
    public volatile bool Pinned;
    public volatile bool ClickExpanded; // used when ExpandMode == Click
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
        (mode == ExpandMode.Hover ? Hovered : ClickExpanded) || Pinned || Composer.Active;

    // Persisted user settings (loaded at startup, mutated on the UI thread).
    public AppSettings Settings = new();

    // Inline task composer (typing area drawn inside the Tasks view). Lives and
    // is mutated on the UI thread only.
    public readonly Composer Composer = new();

    // Clipboard history (UI thread only).
    public readonly Services.ClipboardHistory Clipboard = new();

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
