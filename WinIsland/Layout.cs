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

    // The layered window is larger than the biggest panel so shadows, the
    // ambient glow and the attached-mode shoulders have room.
    public const float WinW = 620, WinH = 470;
    public const float TopMargin = 16;

    public static bool Attached(AppState s) => s.Settings.Style == IslandStyle.Attached;

    /// <summary>Distance from the window top to the pill top (0 when attached to the screen edge).</summary>
    public static float Top(AppState s) => Attached(s) ? 0 : TopMargin;

    public static (float w, float h) Expanded(AppState s)
    {
        if (s.View == ViewKind.Tasks && s.Composer.Active) return (ExpandedW, 262);
        return s.View switch
        {
            ViewKind.Music => (ExpandedW, 236),
            ViewKind.Timer => (ExpandedW, 248),
            ViewKind.Camera => (ExpandedW, 276),
            ViewKind.Tasks => (ExpandedW, 348),
            ViewKind.Agenda => (ExpandedW, 312),
            ViewKind.Monitor => (ExpandedW, 232),
            ViewKind.Clipboard => (ExpandedW, 312),
            ViewKind.Settings => (ExpandedW, 420),
            _ => (ExpandedW, 220),
        };
    }

    public static (float w, float h) Compact(AppState s)
    {
        float ch = Attached(s) ? CompactHAttached : CompactH;
        if (s.GetActiveAlert() != null) return (AlertW, AlertH);

        bool hasMusic = s.Media.HasSession && !string.IsNullOrEmpty(s.Media.Title);
        if (hasMusic) return (s.TimerRunning ? 290 : 262, ch);
        if (s.TimerRunning) return (164, ch);
        if (UpcomingEvent(s) != null) return (276, ch);
        return (s.Weather.HasData ? 168 : 120, ch);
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
        v is ViewKind.Settings or ViewKind.Tasks or ViewKind.Agenda or ViewKind.Clipboard;
}
