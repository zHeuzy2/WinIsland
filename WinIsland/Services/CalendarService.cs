using System.Net.Http;
using SkiaSharp;
using IcalCalendar = Ical.Net.Calendar;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent;

namespace WinIsland.Services;

/// <summary>
/// Reads the user's calendar from a secret iCal (.ics) address (e.g. Google
/// Calendar's "Secret address in iCal format"), expands recurring events for the
/// next few days and publishes them as a <see cref="CalendarSnapshot"/>. Also
/// raises an island alert shortly before timed events start.
/// </summary>
public sealed class CalendarService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
    private const int ReminderMinutes = 10;
    private const int LookAheadDays = 7;

    private readonly AppState _state;
    private readonly Action _notify;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly HashSet<string> _reminded = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    public CalendarService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start()
    {
        _ = Task.Run(RefreshLoopAsync);
        _ = Task.Run(ReminderLoopAsync);
    }

    /// <summary>Accepts https:// and webcal:// links that look like an iCal feed.</summary>
    public static string? NormalizeUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) s = "https://" + s[9..];
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        bool looksIcal = uri.AbsolutePath.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("calendar.google.com", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.Contains("/ical/", StringComparison.OrdinalIgnoreCase);
        return looksIcal ? uri.ToString() : null;
    }

    /// <summary>Forces an immediate refresh (e.g. after the URL changed).</summary>
    public void RefreshNow()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* a refresh is already queued */ }
    }

    private async Task RefreshLoopAsync()
    {
        while (true)
        {
            await RefreshAsync();
            await _wake.WaitAsync(RefreshInterval);
        }
    }

    private async Task RefreshAsync()
    {
        await _refreshGate.WaitAsync();
        try
        {
            string url = _state.Settings.CalendarUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                _state.Calendar = new CalendarSnapshot { Status = CalendarStatus.NotConfigured };
                _notify();
                return;
            }

            var prev = _state.Calendar;
            if (prev.Status != CalendarStatus.Ok)
            {
                _state.Calendar = new CalendarSnapshot { Status = CalendarStatus.Loading };
                _notify();
            }

            try
            {
                string ics = await Http.GetStringAsync(url);
                var events = await Task.Run(() => Expand(ics));
                _state.Calendar = new CalendarSnapshot
                {
                    Status = CalendarStatus.Ok,
                    LastSync = DateTime.Now,
                    Events = events,
                };
            }
            catch (Exception ex)
            {
                // Keep showing the last good list if we had one.
                _state.Calendar = prev.Status == CalendarStatus.Ok
                    ? prev
                    : new CalendarSnapshot { Status = CalendarStatus.Error, Error = ex.Message };
            }
            _notify();
        }
        finally { _refreshGate.Release(); }
    }

    private static List<CalendarEvent> Expand(string ics)
    {
        var cal = IcalCalendar.Load(ics);
        var now = DateTime.Now;
        var from = now.Date.AddDays(-1);
        var to = now.Date.AddDays(LookAheadDays);

        var list = new List<CalendarEvent>();
        foreach (var occ in cal.GetOccurrences(from, to))
        {
            if (occ.Source is not IcalEvent ev) continue;
            if (string.Equals(ev.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;

            var start = occ.Period.StartTime;
            bool allDay = ev.IsAllDay || !start.HasTime;
            DateTime s = allDay ? start.Value.Date : start.AsSystemLocal;
            DateTime e;
            if (occ.Period.EndTime != null)
                e = allDay ? occ.Period.EndTime.Value.Date : occ.Period.EndTime.AsSystemLocal;
            else if (ev.Duration != TimeSpan.Zero)
                e = s + ev.Duration;
            else
                e = allDay ? s.AddDays(1) : s.AddHours(1);
            if (e <= s) e = allDay ? s.AddDays(1) : s.AddMinutes(30);

            if (e <= now) continue;
            list.Add(new CalendarEvent
            {
                Title = string.IsNullOrWhiteSpace(ev.Summary) ? "(sem título)" : ev.Summary.Trim(),
                Location = ev.Location?.Trim() ?? "",
                Start = s,
                End = e,
                AllDay = allDay,
            });
        }

        return list
            .OrderBy(x => x.AllDay ? x.Start.Date : x.Start)
            .ThenBy(x => x.AllDay ? 0 : 1)
            .Take(60)
            .ToList();
    }

    private async Task ReminderLoopAsync()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            try { CheckReminders(); }
            catch { }
        }
    }

    private void CheckReminders()
    {
        if (!_state.Settings.CalendarReminders) return;
        var snap = _state.Calendar;
        if (snap.Status != CalendarStatus.Ok) return;

        var now = DateTime.Now;
        foreach (var ev in snap.Events)
        {
            if (ev.AllDay) continue;
            double mins = (ev.Start - now).TotalMinutes;
            if (mins < -1 || mins > ReminderMinutes) continue;

            string key = ev.Title + "|" + ev.Start.Ticks;
            if (!_reminded.Add(key)) continue;

            int m = (int)Math.Ceiling(mins);
            string sub = m <= 0 ? Loc.T("agenda.starting") : string.Format(Loc.T("agenda.reminder"), m);
            if (!string.IsNullOrEmpty(ev.Location)) sub += " · " + ev.Location;
            _state.SetAlert(new AlertInfo
            {
                Icon = "\uE787", // calendar
                Title = ev.Title,
                Subtitle = sub,
                Accent = (SKColor)(uint)_state.Settings.AccentArgb,
            }, 9000);
            _notify();
            break; // one alert at a time
        }

        if (_reminded.Count > 500) _reminded.Clear();
    }
}
