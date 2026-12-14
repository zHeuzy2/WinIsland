namespace WinIsland;

/// <summary>
/// Logical (96-DPI) sizes of the island in each state. Shared by the window
/// (spring targets) and the renderer (the morph lays content out at its final
/// size and scales it into the animating pill).
/// </summary>
public static class Layout
{
    public const float CompactH = 40;
    public const float CompactHAttached = 36;
    public const float AlertW = 330, AlertH = 62;
    public const float NavH = 48;
    public const float ExpandedW = 440;
    public const float LyricsW = 560, LyricsH = 364;
    public const float IncomingW = 420, IncomingH = 184;
    public const float AssistantW = 480, AssistantH = 404;

    // The layered window is larger than the biggest panel so shadows, the
    // ambient glow and the attached-mode shoulders have room.
    public const float WinW = 620, WinH = 470;
    public const float TopMargin = 16;

    public static bool Attached(AppState s) => s.Settings.Style == IslandStyle.Attached;

    /// <summary>Distance from the window top to the pill top (0 when attached to the screen edge).</summary>
    public static float Top(AppState s) => Attached(s) ? 0 : TopMargin;

    public static (float w, float h) Expanded(AppState s)
    {
        if (s.Incoming != null) return (IncomingW, IncomingH);
        if (s.View == ViewKind.Tasks && s.Composer.Active) return (ExpandedW, 262);
        return s.View switch
        {
            ViewKind.Music => s.LyricsOpen ? (LyricsW, LyricsH) : (ExpandedW, 236),
            ViewKind.Timer => (ExpandedW, 248),
            ViewKind.Camera => (ExpandedW, 276),
            ViewKind.Tasks => (ExpandedW, 348),
            ViewKind.Agenda => (ExpandedW, 312),
            ViewKind.Monitor => (ExpandedW, 232),
            ViewKind.Clipboard => (ExpandedW, 312),
            ViewKind.Notifications => (ExpandedW, 312),
            ViewKind.Tray => (ExpandedW, 300),
            ViewKind.Settings => (ExpandedW, 420),
            ViewKind.Assistant => AssistantCompact(s) ? (AssistantW, NavH + AssistantBarBody(s)) : (AssistantW, AssistantH),
            _ => (ExpandedW, 220),
        };
    }

    public static (float w, float h) Compact(AppState s)
    {
        float ch = Attached(s) ? CompactHAttached : CompactH;
        if (s.GetActiveAlert() != null) return (AlertW, AlertH);

        // Room for the orange "microphone in use" dot on the trailing edge.
        float mic = MicDotOn(s) ? MicDotW : 0;
        bool hasMusic = s.Media.HasSession && !string.IsNullOrEmpty(s.Media.Title);
        if (hasMusic) return ((s.TimerRunning ? 290 : 262) + (CompactLyricsOn(s) ? s.CompactLyricExtra : 0) + mic, ch);
        if (ActiveDownload(s) != null) return (300 + mic, ch);
        if (s.TimerRunning) return (164 + mic, ch);
        if (UpcomingEvent(s) != null) return (276 + mic, ch);
        return ((s.Weather.HasData ? 168 : 120) + mic, ch);
    }

    public const float MicDotW = 16;

    /// <summary>
    /// The assistant shows just the prompt bar until there is a conversation
    /// (a sent message, an answer on its way or an error) or its settings open.
    /// </summary>
    public static bool AssistantCompact(AppState s)
    {
        if (s.AiSettingsOpen) return false;
        var ai = s.Ai;
        return ai.Messages.Length == 0 && !ai.Busy && ai.Error == null;
    }

    // Prompt bar: padding + a field that grows a line at a time (up to 4).
    public const float AiBarPad = 12, AiFieldBase = 20, AiLine = 19.5f, AiClipRowH = 42;

    public static bool AiClipMenuOn(AppState s) => s.AiClipMenu && !string.IsNullOrWhiteSpace(s.ClipText);

    /// <summary>Height of the assistant body in prompt-bar mode (above the tab bar).</summary>
    public static float AssistantBarBody(AppState s) =>
        AiBarPad * 2 + AiFieldBase + Math.Clamp(s.AiInputLines, 1, 4) * AiLine + (AiClipMenuOn(s) ? AiClipRowH : 0);

    // Minimal mode: the closed island as a thin bar while a window sits under it.
    public const float MinimalH = 6, MinimalHFloating = 5;
    public const float MinimalW = 112, MinimalWFloating = 88;

    public static (float w, float h) Minimal(AppState s) =>
        Attached(s) ? (MinimalW, MinimalH) : (MinimalWFloating, MinimalHFloating);

    /// <summary>
    /// The closed island shrinks to the thin bar: a window is under it and
    /// nothing is asking for attention (hover, alert, toast, recent track change).
    /// </summary>
    public static bool MinimalOn(AppState s)
    {
        if (!s.Settings.ShrinkOverWindows || !s.Covered) return false;
        if (s.Hovered || s.IsExpanded(s.Settings.ExpandMode)) return false;
        if (s.GetActiveAlert() != null) return false;
        long now = DateTime.UtcNow.Ticks;
        if (s.ToastExpiryTicks != 0 && s.ToastExpiryTicks > now) return false;
        return now >= s.PeekUntilTicks;
    }

    public static bool MicDotOn(AppState s) => s.MicInUse && s.Settings.AlertMic;

    /// <summary>The download shown on the compact pill (the one furthest from done), or null.</summary>
    public static DownloadItem? ActiveDownload(AppState s)
    {
        // Phone transfers always show (the user just started them).
        var tr = s.Transfers;
        if (tr.Length > 0) return tr[0];
        if (!s.Settings.AlertDownload) return null;
        var list = s.Downloads;
        if (list.Length == 0) return null;
        DownloadItem? pick = null;
        foreach (var d in list)
            if (pick == null || (d.Fraction ?? 0) < (pick.Fraction ?? 0)) pick = d;
        return pick;
    }

    /// <summary>An event that is ongoing or starts within the next hour (shown on the compact pill).</summary>
    public static CalendarEvent? UpcomingEvent(AppState s)
    {
        var cal = s.Calendar;
        if (cal.Status != CalendarStatus.Ok) return null;
        var now = DateTime.Now;
        var ev = cal.NextTimed(now);
        if (ev == null) return null;
        return ev.Start - now <= TimeSpan.FromMinutes(60) ? ev : null;
    }

    public static bool IsScrollable(ViewKind v) =>
        v is ViewKind.Settings or ViewKind.Tasks or ViewKind.Agenda or ViewKind.Clipboard or ViewKind.Notifications or ViewKind.Tray or ViewKind.Assistant;

    /// <summary>
    /// The compact pill shows the sung line instead of the title. Needs lyrics
    /// switched on (the lyrics button), the setting, playback and synced lyrics.
    /// </summary>
    public static bool CompactLyricsOn(AppState s)
    {
        var m = s.Media;
        var l = s.Lyrics;
        return s.LyricsOpen && s.Settings.CompactLyrics && m.IsPlaying && l.Status == LyricsStatus.Synced && l.Key == m.ArtKey;
    }
}
