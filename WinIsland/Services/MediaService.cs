using SkiaSharp;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace WinIsland.Services;

/// <summary>
/// Reads the active media session (Spotify, browsers, etc.) via GSMTC and keeps
/// AppState.Media up to date. Also exposes transport controls.
/// </summary>
public sealed class MediaService
{
    private readonly AppState _state;
    private readonly Action _notify;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    private string _lastArtKey = "";
    private SKImage? _lastArt;
    private SKColor? _lastArtColor;
    private string _artRetriedKey = "";

    /// <summary>
    /// Fires on the polling thread when a new track (title/artist) shows up,
    /// including the first one after startup or after playback stopped.
    /// </summary>
    public event Action<MediaSnapshot>? TrackChanged;

    public MediaService(AppState state, Action notify)
    {
        _state = state;
        _notify = notify;
    }

    public void Start() => _ = LoopAsync();

    // Woken by GSMTC events (track, play/pause, seek, session switch) so changes
    // land immediately; the timeout is only a safety net.
    private readonly SemaphoreSlim _wake = new(0, 1);
    private GlobalSystemMediaTransportControlsSession? _watched;

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private void OnSessionEvent<TArgs>(GlobalSystemMediaTransportControlsSession s, TArgs a) => Wake();

    /// <summary>Moves the change subscriptions to the manager's current session.</summary>
    private void Watch(GlobalSystemMediaTransportControlsSession? session)
    {
        if (ReferenceEquals(session, _watched)) return;
        try
        {
            if (_watched != null)
            {
                _watched.MediaPropertiesChanged -= OnSessionEvent;
                _watched.PlaybackInfoChanged -= OnSessionEvent;
                _watched.TimelinePropertiesChanged -= OnSessionEvent;
            }
        }
        catch { /* the old session may already be gone */ }

        _watched = session;
        try
        {
            if (session != null)
            {
                session.MediaPropertiesChanged += OnSessionEvent;
                session.PlaybackInfoChanged += OnSessionEvent;
                session.TimelinePropertiesChanged += OnSessionEvent;
            }
        }
        catch { _watched = null; }
    }

    // While a track change is in flight, players often report a gap: the session
    // disappears for a moment, or the title comes back empty, before the next
    // track is published. Showing that gap blanks the island to 'Nothing playing'
    // and, because the renderer only animates track-to-track swaps, kills the
    // swap animation. So a gap shorter than this keeps the last track on screen.
    private static readonly long EmptyGraceTicks = TimeSpan.FromMilliseconds(2500).Ticks;
    private const int SlowPollMs = 3000, FastPollMs = 250;

    private MediaSnapshot? _lastGood;   // last snapshot that had a title
    private long _emptySinceTicks;      // when the current gap started (0 = no gap)
    private long _fastUntilTicks;       // poll every FastPollMs until this time
    private string _lastTrackKey = "";  // drives the now-playing alert
    private AlertInfo? _trackAlert;     // alert of the current track, to patch in late artwork
    private string _trackAlertKey = "";
    private long _trackSeenTicks;       // when the current track key first appeared
    // How long to keep fast-polling for artwork that hasn't arrived (some sources never send any).
    private static readonly long ArtWaitTicks = TimeSpan.FromSeconds(4).Ticks;

    /// <summary>
    /// Polls every FastPollMs for a few seconds (after a skip or while data is
    /// settling). <paramref name="wakeNow"/> also triggers an immediate poll; the
    /// poll loop itself passes false, or it would spin without any delay.
    /// </summary>
    private void PollFast(int ms = 3000, bool wakeNow = false)
    {
        long until = DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(ms).Ticks;
        if (until > _fastUntilTicks) _fastUntilTicks = until;
        if (wakeNow) Wake();
    }

    private async Task LoopAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => Wake();
            _manager.SessionsChanged += (_, _) => Wake();
        }
        catch { /* GSMTC unavailable */ }

        while (true)
        {
            try
            {
                var session = PickSession();
                Watch(session);
                await PollAsync(session);
            }
            catch { /* keep polling */ }
            int wait = DateTime.UtcNow.Ticks < _fastUntilTicks ? FastPollMs : SlowPollMs;
            await _wake.WaitAsync(wait);
        }
    }

    /// <summary>
    /// Picks the session to show among the apps the user allows (Settings â€º
    /// Media apps): the system's current session when allowed, otherwise an
    /// allowed one that is playing, then the app we were already showing (Windows
    /// briefly reports no session mid-skip), then any allowed one.
    /// </summary>
    private GlobalSystemMediaTransportControlsSession? PickSession()
    {
        if (_manager == null) return null;
        var settings = _state.Settings;
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
        try { sessions = _manager.GetSessions(); }
        catch { sessions = Array.Empty<GlobalSystemMediaTransportControlsSession>(); }

        var allowed = new List<GlobalSystemMediaTransportControlsSession>();
        var seen = _state.MediaSeenApps;
        foreach (var s in sessions)
        {
            string id;
            try { id = s.SourceAppUserModelId ?? ""; } catch { continue; }
            if (id.Length == 0) continue;
            if (!seen.Contains(id, StringComparer.OrdinalIgnoreCase))
                _state.MediaSeenApps = seen = seen.Append(id).ToArray();
            if (MediaApps.IsAllowed(settings, id)) allowed.Add(s);
        }
        _picked = null;
        if (allowed.Count == 0) return null;

        GlobalSystemMediaTransportControlsSession? pick = null;
        try
        {
            var current = _manager.GetCurrentSession();
            if (current != null && allowed.Any(a => SameApp(a, current))) pick = current;
        }
        catch { }
        pick ??= allowed.FirstOrDefault(IsPlayingSession);
        string last = _lastGood?.SourceApp ?? "";
        if (pick == null && last.Length > 0)
            pick = allowed.FirstOrDefault(a => string.Equals(AppId(a), last, StringComparison.OrdinalIgnoreCase));
        pick ??= allowed[0];
        _picked = pick;
        return pick;
    }

    private volatile GlobalSystemMediaTransportControlsSession? _picked;

    /// <summary>Asks for an immediate re-pick (the allowed apps changed).</summary>
    public void Refresh()
    {
        _skipHold = true; // a just-disabled app shouldn't linger through the grace period
        Wake();
    }

    private volatile bool _skipHold;

    private static string AppId(GlobalSystemMediaTransportControlsSession s)
    {
        try { return s.SourceAppUserModelId ?? ""; } catch { return ""; }
    }

    private static bool SameApp(GlobalSystemMediaTransportControlsSession a, GlobalSystemMediaTransportControlsSession b) =>
        ReferenceEquals(a, b) || string.Equals(AppId(a), AppId(b), StringComparison.OrdinalIgnoreCase);

    private static bool IsPlayingSession(GlobalSystemMediaTransportControlsSession s)
    {
        try { return s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
        catch { return false; }
    }

    private async Task PollAsync(GlobalSystemMediaTransportControlsSession? session)
    {
        var snap = new MediaSnapshot();

        if (session != null)
        {
            try
            {
                var props = await session.TryGetMediaPropertiesAsync();
                snap.HasSession = true;
                snap.Title = props.Title ?? "";
                snap.Artist = props.Artist ?? "";
                snap.Album = props.AlbumTitle ?? "";
                try { snap.SourceApp = session.SourceAppUserModelId ?? ""; } catch { }

                var pb = session.GetPlaybackInfo();
                snap.IsPlaying = pb.PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                try
                {
                    var tl = session.GetTimelineProperties();
                    snap.PositionSec = tl.Position.TotalSeconds;
                    snap.DurationSec = tl.EndTime.TotalSeconds;

                    // Anchor the interpolation to when GSMTC actually sampled the
                    // position (LastUpdatedTime), not to "now". The Position value is
                    // cached by the source app and often stays the same across several
                    // polls, so using UtcNow here resets the interpolation base every
                    // poll and makes the readout bounce (e.g. 4-5 4-5 4-5) before
                    // jumping ahead. LastUpdatedTime keeps the count moving smoothly.
                    long updatedTicks = tl.LastUpdatedTime.UtcTicks;
                    snap.PosTicks = updatedTicks > 0 ? updatedTicks : DateTime.UtcNow.Ticks;
                }
                catch { }

                snap.ArtKey = snap.Title + "|" + snap.Artist;
                if (snap.ArtKey == _lastArtKey && _lastArt != null)
                {
                    snap.Art = _lastArt;
                    snap.ArtColor = _lastArtColor;
                }
                else
                {
                    var art = await LoadArtAsync(props);
                    // Players often publish the new title a beat before the new
                    // thumbnail. Retry briefly so title and artwork change together
                    // (the UI animates both at once).
                    for (int attempt = 0; art == null && attempt < 4 && _artRetriedKey != snap.ArtKey; attempt++)
                    {
                        await Task.Delay(120);
                        props = await session.TryGetMediaPropertiesAsync();
                        if ((props.Title ?? "") + "|" + (props.Artist ?? "") != snap.ArtKey) break;
                        art = await LoadArtAsync(props);
                    }
                    _artRetriedKey = snap.ArtKey; // retry once per track, not every poll
                    if (art != null)
                    {
                        // New artwork is ready: swap and cache it.
                        snap.Art = art;
                        snap.ArtColor = ExtractVividColor(art);
                        _lastArt = art;
                        _lastArtColor = snap.ArtColor;
                        _lastArtKey = snap.ArtKey;
                    }
                    else
                    {
                        // The source app hasn't published the new thumbnail yet.
                        // Keep showing the previous art (instead of blanking to the
                        // default placeholder) and retry on the next poll by not
                        // committing the new key to the cache.
                        snap.Art = _lastArt;
                        snap.ArtColor = _lastArtColor;
                    }
                }
            }
            catch { }
        }

        long now = DateTime.UtcNow.Ticks;
        bool good = snap.HasSession && !string.IsNullOrEmpty(snap.Title);
        if (good)
        {
            _lastGood = snap;
            _emptySinceTicks = 0;
        }
        else if (_lastGood != null)
        {
            if (_emptySinceTicks == 0) _emptySinceTicks = now;
            if (!_skipHold && now - _emptySinceTicks < EmptyGraceTicks)
            {
                // Probably mid-skip: keep the last track up and poll fast so the
                // next one is picked up as soon as the player publishes it.
                snap = _lastGood;
                PollFast();
            }
            else
            {
                // The gap outlasted the grace period: playback really stopped.
                _lastGood = null;
                _lastTrackKey = "";
            }
        }

        _state.Media = snap;
        _skipHold = false;

        if (good)
        {
            if (snap.ArtKey != _lastTrackKey)
            {
                _trackSeenTicks = now;
                try { TrackChanged?.Invoke(snap); } catch { }
            }
            bool trackChanged = _lastTrackKey != "" && snap.ArtKey != _lastTrackKey;
            _lastTrackKey = snap.ArtKey;
            if (trackChanged)
            {
                _trackAlert = new AlertInfo
                {
                    Icon = "\uE8D6", // music
                    Title = snap.Title,
                    Subtitle = snap.Artist,
                    Accent = snap.ArtColor ?? (SKColor)(uint)_state.Settings.AccentArgb,
                    Image = snap.Art, // show album art when available
                };
                _trackAlertKey = snap.ArtKey;
                _state.SetAlert(_trackAlert, 4200);
            }

            if (_lastArtKey != snap.ArtKey && now - _trackSeenTicks < ArtWaitTicks)
            {
                // Title changed but the player hasn't published the new artwork
                // yet: keep polling fast so it swaps in quickly.
                PollFast(2000);
            }
            else if (_trackAlert != null && _trackAlertKey == snap.ArtKey
                     && snap.Art != null && !ReferenceEquals(_trackAlert.Image, snap.Art))
            {
                // The artwork arrived after the alert went up: patch it in.
                _trackAlert.Image = snap.Art;
                if (snap.ArtColor is { } c) _trackAlert.Accent = c;
            }
        }

        _notify();
    }

    private static async Task<SKImage?> LoadArtAsync(GlobalSystemMediaTransportControlsSessionMediaProperties props)
    {
        try
        {
            var streamRef = props.Thumbnail;
            if (streamRef == null) return null;

            using var stream = await streamRef.OpenReadAsync();
            uint size = (uint)stream.Size;
            if (size == 0) return null;

            var reader = new DataReader(stream);
            await reader.LoadAsync(size);
            var bytes = new byte[size];
            reader.ReadBytes(bytes);

            return SKImage.FromEncodedData(bytes);
        }
        catch { return null; }
    }

    /// <summary>
    /// Picks the dominant vivid color of an image: pixels are bucketed by hue,
    /// weighted by saturation and brightness, and the heaviest bucket's average
    /// is returned, lifted so it reads well on the black island. Returns null for
    /// mostly grayscale artwork.
    /// </summary>
    internal static SKColor? ExtractVividColor(SKImage img)
    {
        try
        {
            const int N = 24, Bins = 12;
            using var bmp = new SKBitmap(new SKImageInfo(N, N, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (!img.ScalePixels(bmp.PeekPixels(), SKFilterQuality.Low)) return null;

            var weight = new double[Bins];
            var sumR = new double[Bins];
            var sumG = new double[Bins];
            var sumB = new double[Bins];
            double total = 0;

            for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                var c = bmp.GetPixel(x, y);
                c.ToHsv(out float h, out float s, out float v);
                s /= 100f; v /= 100f;
                if (v < 0.18f || s < 0.22f) continue; // skip near-black / grayish
                double w = s * s * v;
                int bin = (int)(h / 360f * Bins) % Bins;
                weight[bin] += w;
                sumR[bin] += c.Red * w;
                sumG[bin] += c.Green * w;
                sumB[bin] += c.Blue * w;
                total += w;
            }

            if (total < 2.0) return null; // essentially monochrome artwork

            int best = 0;
            for (int i = 1; i < Bins; i++) if (weight[i] > weight[best]) best = i;
            var avg = new SKColor(
                (byte)(sumR[best] / weight[best]),
                (byte)(sumG[best] / weight[best]),
                (byte)(sumB[best] / weight[best]));

            // Normalize: keep the hue, guarantee enough saturation and brightness.
            avg.ToHsv(out float hh, out float ss, out float vv);
            ss = Math.Clamp(ss, 45f, 85f);
            vv = Math.Clamp(vv, 80f, 100f);
            return SKColor.FromHsv(hh, ss, vv);
        }
        catch { return null; }
    }

    public async void Control(string action)
    {
        try
        {
            var session = _picked;
            if (session == null) return;

            switch (action)
            {
                case "toggle": await session.TryTogglePlayPauseAsync(); break;
                case "next": await session.TrySkipNextAsync(); break;
                case "previous": await session.TrySkipPreviousAsync(); break;
            }
            // Some players are slow to raise change events after a command.
            PollFast(wakeNow: true);
        }
        catch { }
    }

    /// <summary>
    /// Jumps the active session to <paramref name="fraction"/> (0..1) of the
    /// current track duration. No-op when the source doesn't expose a duration
    /// or doesn't support seeking.
    /// </summary>
    public async void Seek(double fraction)
    {
        try
        {
            var session = _picked;
            if (session == null) return;

            double dur = _state.Media.DurationSec;
            if (dur <= 0) return;

            fraction = fraction < 0 ? 0 : (fraction > 1 ? 1 : fraction);
            long ticks = (long)(fraction * dur * TimeSpan.TicksPerSecond);
            await session.TryChangePlaybackPositionAsync(ticks);
        }
        catch { }
    }
}
