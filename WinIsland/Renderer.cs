using SkiaSharp;
using System.Globalization;
using WinIsland.Services;

namespace WinIsland;

public sealed class HitRegion
{
    /// <summary>Window-space rect (physical pixels), already mapped through the canvas transform.</summary>
    public SKRect Rect;
    public Action OnClick = () => { };

    // Optional drag support (seek bar, volume). OnDrag fires on press and while
    // the cursor moves (live preview); OnDragCommit fires once on release. The
    // float is the horizontal cursor position as a 0..1 fraction within Rect.
    public Action<float>? OnDrag;
    public Action<float>? OnDragCommit;

    /// <summary>
    /// Optional: pressing and moving the cursor starts a drag out of the island
    /// (tray files); a press without movement runs OnClick on release instead.
    /// </summary>
    public Action? OnDragOut;
}

public interface IIslandActions
{
    void MediaControl(string action);
    void MediaSeek(float fraction);
    void MediaSeekPreview(float fraction);
    void VolumePreview(float level);
    void VolumeCommit(float level);
    void ToggleMute();
    void SelectView(ViewKind view);
    void TimerToggle();
    void TimerReset();
    void TimerSelectPreset(int index);
    void SetPosition(IslandSide side);
    void SetStyle(IslandStyle style);
    void SetLanguage(AppLanguage lang);
    void SetAccent(int argb);
    void ToggleTab(ViewKind view);
    void PickCustomAccent();
    void TestNotification();
    void ToggleTask(int index);
    void RemoveTask(int index);
    void AddTask();
    void BeginEditTask(int index);
    void ComposerCommit();
    void ComposerCancel();
    void ComposerQuickDate(int kind);   // 0 = today, 1 = tomorrow
    void ComposerAdjustDate(int days);
    void ComposerClearDate();
    void ComposerToggleTime();
    void ComposerAdjustHour(int delta);
    void ComposerAdjustMinute(int delta);
    void SetExpandMode(ExpandMode mode);
    void SetStartWithWindows(bool enabled);
    void ToggleAlert(AlertKind kind);
    void TogglePin();
    void SetUseArtColor(bool enabled);
    void SetClipboardPersist(bool enabled);
    void CopyClip(int index);
    void RemoveClip(int index);
    void ClearClips();
    void OpenNotification(NotifEntry entry);
    void RemoveNotification(NotifEntry entry);
    void ClearNotifications();
    void SetNotificationsPersist(bool enabled);
    void PasteCalendarUrl();
    void DisconnectCalendar();
    void SetCalendarReminders(bool enabled);
    void UpdateAction();
    void ToggleLyrics();
    void SetCompactLyrics(bool enabled);
    void SetShrinkOverWindows(bool enabled);
    void InstallBrowserExtension();
    void ToggleMediaApp(string aumid);
    void OpenTrayItem(TrayItem item);
    void RemoveTrayItem(TrayItem item);
    void ClearTray();
    void DragTrayItem(TrayItem item);
    void SendTrayItem(TrayItem item);
    void SendPickTo(string fingerprint);
    void CancelSendPick();
    void CancelTransfer();
    void AnswerIncoming(bool accept);
    void AiFocusInput();
    void AiSend();
    void AiStop();
    void AiNewChat();
    void AiRetry();
    void AiQuickAction(string kind);
    void AiCopy(string text);
    void SetAiProvider(WinIsland.Services.AiProvider provider);
    void SetAiHotkey(bool enabled);
    void SetAiFailover(bool enabled);
    void AiToggleSettings();
    void AiToggleClipMenu();
    void AiAddAccount();
    void AiSelectAccount(string id);
    void AiRemoveAccount(string id);
    void AiLogin();
    void BeginEditField(string id);
    void CommitField();
    void PickModel(string id);
}

/// <summary>
/// Draws the whole island with SkiaSharp based on AppState.
///
/// Every frame the pill body is drawn at its current (spring-animated) size,
/// then the compact and expanded contents are laid out at their *final* sizes
/// and scaled/blurred/faded into the body, which is what makes the transition
/// read as one shape morphing instead of two layers cross-fading. Hit regions
/// are mapped through the active canvas transform, so they stay exact while the
/// content is scaled or scrolled.
/// </summary>
public sealed partial class Renderer
{
    private readonly AppState _state;
    private readonly IIslandActions _act;

    private readonly SKTypeface _display;     // headings & numbers
    private readonly SKTypeface _displayBold;
    private readonly SKTypeface _displayLight; // thin timer digits
    private readonly SKTypeface _text;        // body copy
    private readonly SKTypeface _textSemi;
    private readonly SKTypeface _icons;

    // ---- per-frame context ----
    private SKCanvas _c = null!;
    private List<HitRegion> _regions = null!;
    private float S = 1f;              // DPI scale
    private bool _interactive;
    private double _time;
    private float _dt = 1 / 60f;
    private SKRect? _regionClip;       // local-space band outside which regions are dropped

    // ---- animation state ----
    private readonly Dictionary<string, float> _anim = new();
    private readonly HashSet<string> _touched = new();
    private bool _animating;
    private ViewKind _lastView;
    private double _viewChangedAt = -10;

    private readonly float[] _maxScroll = new float[Enum.GetValues<ViewKind>().Length];

    /// <summary>True while any eased value is still moving (the loop keeps rendering).</summary>
    public bool IsAnimating => _animating;

    // Earliest moment (seconds from now) the renderer wants another frame even
    // if nothing else changes: waveform ticks, progress bar, caret blink, clock.
    private float _wakeIn = float.PositiveInfinity;

    /// <summary>Seconds until the next frame is needed when not animating (infinity = never).</summary>
    public float WakeIn => _wakeIn;

    private void RequestWake(float seconds)
    {
        if (seconds < _wakeIn) _wakeIn = Math.Max(0.001f, seconds);
    }

    public float MaxScroll(ViewKind v) => _maxScroll[(int)v];

    // ---- palette ----
    private static readonly SKColor Fg = new(245, 245, 247);
    private static readonly SKColor Fg2 = new(255, 255, 255, 158);
    private static readonly SKColor Fg3 = new(255, 255, 255, 97);
    private static readonly SKColor Surface = new(255, 255, 255, 15);
    private static readonly SKColor Hairline = new(255, 255, 255, 18);
    private static readonly SKColor Danger = new(255, 69, 58);
    private static SKColor White(float a) => new(255, 255, 255, (byte)(Math.Clamp(a, 0f, 1f) * 255));

    private SKColor Accent => (SKColor)(uint)_state.Settings.AccentArgb;
    private SKColor _theme;            // accent or album-art color (eased)
    private float _glow;               // 0..1 strength of the album-art ambience

    public Renderer(AppState state, IIslandActions actions)
    {
        _state = state;
        _act = actions;
        _display = LoadFont("Segoe UI Variable Display", SKFontStyleWeight.SemiBold);
        _displayBold = LoadFont("Segoe UI Variable Display", SKFontStyleWeight.Bold);
        _displayLight = LoadFont("Segoe UI Variable Display", SKFontStyleWeight.Light);
        _text = LoadFont("Segoe UI Variable Text", SKFontStyleWeight.Normal);
        _textSemi = LoadFont("Segoe UI Variable Text", SKFontStyleWeight.SemiBold);
        // Load the icon font from file: FromFamilyName silently falls back to a
        // glyph-less default when the family is missing. Fluent (Win11) → MDL2 (Win10).
        _icons = SKTypeface.FromFile(@"C:\Windows\Fonts\SegoeIcons.ttf")
            ?? SKTypeface.FromFile(@"C:\Windows\Fonts\segmdl2.ttf")
            ?? SKTypeface.Default;
        _theme = Accent;
    }

    /// <summary>Segoe UI Variable (Win11) with a Segoe UI fallback (Win10).</summary>
    private static SKTypeface LoadFont(string family, SKFontStyleWeight weight)
    {
        var tf = SKTypeface.FromFamilyName(family, weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        if (tf != null && tf.FamilyName.StartsWith("Segoe UI Variable", StringComparison.OrdinalIgnoreCase))
            return tf;
        return SKTypeface.FromFamilyName("Segoe UI", weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
            ?? SKTypeface.Default;
    }

    // =====================================================================
    // Frame
    // =====================================================================

    public void Render(SKCanvas canvas, SKRect rect, float scale, float expandedness,
        List<HitRegion> regions, double timeSec, SKSize compactSize, SKSize expandedSize)
    {
        _dt = (float)Math.Clamp(timeSec - _time, 0, 0.05);
        if (_dt <= 0) _dt = 1 / 60f;
        _time = timeSec;
        _c = canvas;
        _regions = regions;
        S = scale;
        _animating = false;
        _wakeIn = float.PositiveInfinity;

        canvas.Clear(SKColors.Transparent);
        UpdateTheme();
        TrackMedia();

        if (_state.View != _lastView)
        {
            _lastView = _state.View;
            _viewChangedAt = timeSec;
        }

        float e = Clamp01(expandedness);
        bool attached = Layout.Attached(_state);
        float radius = attached
            ? Math.Min(rect.Height * 0.5f, (13 + 19 * e) * S)
            : Math.Min(rect.Height / 2f, (20 + 14 * e) * S);

        // "Sticky" shoulders: the curves joining the island to the screen edge
        // stretch while it's resizing, like a drop of liquid pulling away from
        // the top, then settle back.
        float speed = 0;
        if (_lastRect.Width > 0)
            speed = (Math.Abs(rect.Width - _lastRect.Width) + 1.6f * Math.Abs(rect.Height - _lastRect.Height)) / _dt / S;
        _lastRect = rect;
        float goo = Anim("goo", Clamp01(speed / 1100f), speed > 1 ? 14 : 6);
        float shoulder = attached ? (11 + 9 * e) * S * (1 + 0.7f * goo) : 0;

        using var shape = BuildShape(rect, radius, shoulder, attached);
        float ea = Clamp01((e - 0.3f) / 0.6f);
        var media0 = _state.Media;
        bool hasArt = media0.HasSession && !string.IsNullOrEmpty(media0.Title) && media0.Art != null;
        float backdropOn = Anim("music.backdrop", _state.View == ViewKind.Music && hasArt ? 1 : 0, 8);
        DrawBodyCached(rect, shape, radius, e, attached, ea, backdropOn, shoulder);

        canvas.Save();
        canvas.ClipPath(shape, SKClipOperation.Intersect, true);

        // ---- compact contents: grow, blur and fade away as the pill opens ----
        float ca = Clamp01(1f - e * 2.4f);
        // Minimal mode: the contents fade out as the pill shrinks to the thin bar.
        float normalH = (attached ? Layout.CompactHAttached : Layout.CompactH) * S;
        if (rect.Height < normalH)
        {
            float minH = Layout.Minimal(_state).h * S;
            float span = Math.Max(1, normalH - minH);
            float k = Clamp01((rect.Height - minH) / span);
            ca *= k * k;
        }
        if (ca > 0.01f)
        {
            var crect = new SKRect(rect.MidX - compactSize.Width / 2f, rect.Top,
                rect.MidX + compactSize.Width / 2f, rect.Top + compactSize.Height);
            float s = Math.Clamp(rect.Width / compactSize.Width, 0.8f, 1.3f);
            _interactive = false;
            BeginLayer(ca, e * 6 * S, rect);
            canvas.Translate(rect.MidX, rect.Top);
            canvas.Scale(s);
            canvas.Translate(-rect.MidX, -rect.Top);
            var alert = _state.GetActiveAlert();
            if (alert != null) DrawAlert(crect, alert);
            else DrawCompact(crect);
            canvas.Restore();
        }

        // ---- expanded contents: laid out at final size, scaled into the body ----
        if (ea > 0.01f)
        {
            float navH = (_state.Incoming != null ? 0 : Layout.NavH) * S;
            var erect = new SKRect(rect.MidX - expandedSize.Width / 2f, rect.Top,
                rect.MidX + expandedSize.Width / 2f, rect.Top + expandedSize.Height);
            var body = new SKRect(erect.Left, erect.Top, erect.Right, erect.Bottom - navH);
            float s = Math.Clamp(rect.Width / expandedSize.Width, 0.7f, 1.02f);
            _interactive = e > 0.9f;

            // Quick fade + lift when switching tabs.
            float vf = EaseOut(Clamp01((float)((timeSec - _viewChangedAt) / 0.24)));
            if (vf < 1f) _animating = true;

            var bodyClip = new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom - navH);
            canvas.Save();
            canvas.ClipRect(bodyClip);
            BeginLayer(ea * (0.25f + 0.75f * vf), (1 - ea) * 7 * S, bodyClip);
            canvas.Translate(rect.MidX, rect.Top + (1 - vf) * 8 * S);
            canvas.Scale(s);
            canvas.Translate(-rect.MidX, -rect.Top);
            DrawView(body);
            canvas.Restore();
            canvas.Restore();

            // The tab bar tracks the live pill bottom, so it never gets clipped
            // while the panel resizes between tabs.
            if (navH > 0)
            {
                BeginLayer(ea, 0, new SKRect(rect.Left, rect.Bottom - navH, rect.Right, rect.Bottom));
                DrawNav(new SKRect(rect.Left, rect.Bottom - navH, rect.Right, rect.Bottom));
                canvas.Restore();
            }
        }

        canvas.Restore(); // pill clip

        DrawToast(rect);

        // Baseline refresh for readouts that change on their own: the clock in
        // the compact pill (next minute), live stats/countdowns when open.
        if (e > 0.5f) RequestWake(1f);
        else RequestWake(60f - DateTime.Now.Second - DateTime.Now.Millisecond / 1000f + 0.05f);
        if (Layout.UpcomingEvent(_state) != null) RequestWake(30f);

        PruneAnimations();
    }

    private void DrawView(SKRect b)
    {
        if (_state.Incoming is { } incoming) { DrawIncoming(b, incoming); return; }
        switch (_state.View)
        {
            case ViewKind.Music: DrawMusic(b); break;
            case ViewKind.Timer: DrawTimer(b); break;
            case ViewKind.Camera: DrawCamera(b); break;
            case ViewKind.Tasks: DrawTasks(b); break;
            case ViewKind.Agenda: DrawAgenda(b); break;
            case ViewKind.Monitor: DrawMonitor(b); break;
            case ViewKind.Clipboard: DrawClipboard(b); break;
            case ViewKind.Notifications: DrawNotifications(b); break;
            case ViewKind.Tray: DrawTray(b); break;
            case ViewKind.Settings: DrawSettings(b); break;
            case ViewKind.Assistant: DrawAssistant(b); break;
        }
    }

    // =====================================================================
    // Body, theme and glow
    // =====================================================================

    private void UpdateTheme()
    {
        var media = _state.Media;
        SKColor target = Accent;
        float glow = 0f;
        if (_state.Settings.UseArtColor && media.HasSession && !string.IsNullOrEmpty(media.Title)
            && media.ArtColor is { } art)
        {
            target = art;
            glow = media.IsPlaying ? 1f : 0.5f;
        }
        float r = Anim("theme.r", target.Red, 5);
        float g = Anim("theme.g", target.Green, 5);
        float bl = Anim("theme.b", target.Blue, 5);
        _theme = new SKColor((byte)r, (byte)g, (byte)bl);
        _glow = Anim("theme.glow", glow, 3);
    }

    private SKRect _lastRect;

    // ---- cached soft shadows ----
    private readonly Dictionary<string, SKImage> _shadowCache = new();

    /// <summary>
    /// Draws a blurred silhouette of a path. The blur is rendered once at
    /// quarter resolution and reused while the shape's size stays the same;
    /// full-resolution Gaussian blurs of the whole panel were the main
    /// per-frame cost.
    /// </summary>
    private void SoftShadow(SKPath path, SKColor color, float sigma, float dy, string tag)
    {
        if (color.Alpha == 0) return;
        const float k = 0.25f;
        var b = path.Bounds;
        float pad = sigma * 2.6f;
        var src = new SKRect(b.Left - pad, b.Top - pad, b.Right + pad, b.Bottom + pad);
        string key = $"{tag}:{(int)(b.Width / 2)}:{(int)(b.Height / 2)}:{(int)sigma}:{(uint)color}";

        if (!_shadowCache.TryGetValue(key, out var img))
        {
            int w = Math.Max(1, (int)Math.Ceiling(src.Width * k)), h = Math.Max(1, (int)Math.Ceiling(src.Height * k));
            using var surf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surf == null) return;
            surf.Canvas.Scale(k);
            surf.Canvas.Translate(-src.Left, -src.Top);
            using var p = new SKPaint
            {
                IsAntialias = true, Color = color,
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma), // scaled by the CTM
            };
            surf.Canvas.DrawPath(path, p);
            img = surf.Snapshot();
            if (_shadowCache.Count > 32)
            {
                foreach (var v in _shadowCache.Values) v.Dispose();
                _shadowCache.Clear();
            }
            _shadowCache[key] = img;
        }

        var dst = src;
        dst.Offset(0, dy);
        using var dp = new SKPaint { FilterQuality = SKFilterQuality.Low };
        _c.DrawImage(img, dst, dp);
    }

    /// <summary>Attached mode: solid black melting down from the screen edge.</summary>
    private void DrawBezelFade(SKRect rect, float shoulder)
    {
        // Only a thin band right at the edge: enough to hide the seam with the
        // bezel without a visible black strip over the content.
        float h = Math.Min(shoulder, 14 * S) * 0.7f + 3 * S;
        using var p = new SKPaint();
        p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, rect.Top), new SKPoint(0, rect.Top + h),
            new[] { SKColors.Black, SKColors.Black.WithAlpha(0) }, new[] { 0.15f, 1f }, SKShaderTileMode.Clamp);
        _c.DrawRect(new SKRect(rect.Left - shoulder * 2, rect.Top, rect.Right + shoulder * 2, rect.Top + h), p);
    }

    /// <summary>
    /// The island outline. Floating: a rounded pill. Attached: flush with the
    /// top edge, rounded bottom corners, and concave "shoulders" that melt into
    /// the screen edge like a notch.
    /// </summary>
    private static SKPath BuildShape(SKRect r, float radius, float shoulder, bool attached)
    {
        var p = new SKPath();
        if (!attached)
        {
            p.AddRoundRect(r, radius, radius);
            return p;
        }

        const float k = 0.5523f; // cubic approximation of a quarter circle
        float L = r.Left, R = r.Right, T = r.Top, B = r.Bottom;
        float rr = Math.Min(radius, Math.Max(0, r.Height - 2));
        float s = Math.Max(0, Math.Min(shoulder, r.Height - rr));
        float sx = s * 1.7f; // wider than tall: a gentle slope melting into the edge

        p.MoveTo(L - sx, T - 2);
        p.LineTo(L - sx, T);
        p.CubicTo(L - sx + k * sx, T, L, T + s - k * s, L, T + s);
        p.LineTo(L, B - rr);
        p.CubicTo(L, B - rr + k * rr, L + rr - k * rr, B, L + rr, B);
        p.LineTo(R - rr, B);
        p.CubicTo(R - rr + k * rr, B, R, B - rr + k * rr, R, B - rr);
        p.LineTo(R, T + s);
        p.CubicTo(R, T + s - k * s, R + sx - k * sx, T, R + sx, T);
        p.LineTo(R + sx, T - 2);
        p.Close();
        return p;
    }

    private void DrawBody(SKRect rect, SKPath shape, float radius, float e, bool attached)
    {
        // Compact: pure black, tight shadow, no glow (Dynamic Island look).
        // Expanded: softer depth plus the album-art ambience. Both blurs are
        // rendered at quarter resolution and cached (see SoftShadow).
        SoftShadow(shape, new SKColor(0, 0, 0, (byte)(95 + 55 * e)), (5 + 13 * e) * S, (3 + 4 * e) * S,
            $"body:{attached}:{(int)(radius / 2)}");

        float glow = _glow * e;
        if (glow > 0.01f)
        {
            var gr = new SKRect(rect.Left + 14 * S, rect.Top + 10 * S, rect.Right - 14 * S, rect.Bottom + 10 * S);
            using var gp = new SKPath();
            gp.AddRoundRect(gr, radius, radius);
            SoftShadow(gp, _theme.WithAlpha((byte)(70 * glow)), 22 * S, 0, "glow");
        }

        using (var body = new SKPaint { IsAntialias = true })
        {
            // Attached stays pure black up top so it matches the monitor bezel.
            var top = attached ? SKColors.Black : Lerp(SKColors.Black, new SKColor(16, 16, 19), e);
            var bottom = attached ? Lerp(SKColors.Black, new SKColor(8, 8, 10), e) : Lerp(SKColors.Black, new SKColor(4, 4, 6), e);
            body.Shader = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.Top), new SKPoint(rect.Left, rect.Bottom),
                new[] { top, bottom }, new[] { 0f, 1f }, SKShaderTileMode.Clamp);
            _c.DrawPath(shape, body);
        }

        if (glow > 0.01f)
        {
            _c.Save();
            _c.ClipPath(shape, SKClipOperation.Intersect, true);
            using var tint = new SKPaint { IsAntialias = true };
            var center = new SKPoint(rect.Left + Math.Min(rect.Width * 0.25f, 90 * S), rect.Top + 20 * S);
            float rad = Math.Max(rect.Width, rect.Height) * 0.95f;
            tint.Shader = SKShader.CreateRadialGradient(center, rad,
                new[] { _theme.WithAlpha((byte)(62 * glow)), _theme.WithAlpha(0) }, new[] { 0f, 1f }, SKShaderTileMode.Clamp);
            _c.DrawRect(SKRect.Inflate(rect, 60 * S, 0), tint);
            _c.Restore();
        }

        // Hairline rim: barely-there on the compact pill, a bit of top light when
        // open. Attached mode skips the edge touching the screen top.
        using (var rim = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1f * S })
        {
            rim.Shader = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.Top), new SKPoint(rect.Left, rect.Bottom),
                attached
                    ? new[] { White(0f), White(0f), White(0.05f) }
                    : new[] { White(0.07f + 0.09f * e), White(0.055f + 0.05f * e), White(0.04f + 0.01f * e) },
                new[] { 0f, 0.45f, 1f }, SKShaderTileMode.Clamp);
            if (attached)
            {
                _c.Save();
                _c.ClipRect(new SKRect(rect.Left - 100 * S, rect.Top + 1.5f * S, rect.Right + 100 * S, rect.Bottom + 4 * S));
                _c.DrawPath(shape, rim);
                _c.Restore();
            }
            else
            {
                var inset = SKRect.Inflate(rect, -0.5f * S, -0.5f * S);
                _c.DrawRoundRect(inset, radius - 0.5f * S, radius - 0.5f * S, rim);
            }
        }
    }

    // ---- whole-body cache ----
    private SKImage? _bodyImage;
    private SKRect _bodyBlit;

    private void BlitBody()
    {
        if (_bodyImage == null) return;
        _c.DrawImage(_bodyImage, _bodyBlit, _bodyBlit);
    }
    private string _bodyKey = "", _pendingBodyKey = "";

    /// <summary>
    /// Draws the island body. When the shape and its colors haven't changed
    /// since the previous frame, the fully composed body (shadow, glow, fill,
    /// tint, rim) is reused as one 1:1 image, which costs a fraction of
    /// re-blending the large blurred layers every frame. While the island is
    /// moving it is drawn directly.
    /// </summary>
    private void DrawBodyCached(SKRect rect, SKPath shape, float radius, float e, bool attached,
        float ea, float backdropOn, float shoulder)
    {
        var dev = _c.DeviceClipBounds;
        float artT = ArtT;
        int artId = _curArt is { } ca ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(ca) : 0;
        string key = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{rect.Left:0.0},{rect.Top:0.0},{rect.Width:0.0},{rect.Height:0.0},{radius:0.0},{shape.Bounds.Width:0.0},{e:0.000},{_glow:0.00},{(uint)_theme},{attached},{dev.Width}x{dev.Height},{ea:0.000},{backdropOn:0.000},{artId},{artT:0.000}");

        void Paint()
        {
            DrawBody(rect, shape, radius, e, attached);
            // Everything behind the content, inside the island outline.
            _c.Save();
            _c.ClipPath(shape, SKClipOperation.Intersect, true);
            if (ea > 0.01f) DrawMusicBackdrop(rect, ea, backdropOn);
            if (attached) DrawBezelFade(rect, shoulder);
            _c.Restore();
        }

        if (key == _bodyKey && _bodyImage != null)
        {
            BlitBody();
            return;
        }

        if (key == _pendingBodyKey && dev.Width > 0 && dev.Height > 0)
        {
            // Stable for two frames: bake it.
            using var surf = SKSurface.Create(new SKImageInfo(dev.Width, dev.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surf != null)
            {
                var saved = _c;
                _c = surf.Canvas;
                _c.Clear(SKColors.Transparent);
                Paint();
                _c = saved;
                _bodyImage?.Dispose();
                _bodyImage = surf.Snapshot();
                _bodyKey = key;
                // Only the area around the island has pixels; copy just that.
                var b = shape.Bounds;
                var area = new SKRect(b.Left - 75 * S, b.Top, b.Right + 75 * S, b.Bottom + 75 * S);
                _bodyBlit = SKRect.Intersect(area, new SKRect(0, 0, dev.Width, dev.Height));
                if (_bodyBlit.IsEmpty) _bodyBlit = new SKRect(0, 0, dev.Width, dev.Height);
                _bodyBlit = new SKRect(MathF.Floor(_bodyBlit.Left), MathF.Floor(_bodyBlit.Top), MathF.Ceiling(_bodyBlit.Right), MathF.Ceiling(_bodyBlit.Bottom));
                BlitBody();
                return;
            }
        }

        _pendingBodyKey = key;
        Paint();
    }

    // =====================================================================
    // Track-change tracking (drives the swap animations)
    // =====================================================================

    private MediaSnapshot _curMedia = new(), _prevMedia = new();
    private string _curTextKey = "";
    private double _textChangedAt = -10;
    private SKImage? _curArt, _prevArt;
    private double _artChangedAt = -10;
    private int _trackDir = 1;

    private void TrackMedia()
    {
        var m = _state.Media;
        bool has = m.HasSession && !string.IsNullOrEmpty(m.Title);
        string key = has ? m.ArtKey : "";
        if (key != _curTextKey)
        {
            if (_curTextKey != "" && key != "")
            {
                _prevMedia = _curMedia;
                _textChangedAt = _time;
                bool recentSkip = DateTime.UtcNow.Ticks - _state.SkipTicks < TimeSpan.FromSeconds(4).Ticks;
                _trackDir = recentSkip ? _state.SkipDir : 1;
            }
            _curTextKey = key;
        }
        _curMedia = m;

        var art = has ? m.Art : null;
        if (!ReferenceEquals(art, _curArt))
        {
            // Animate real swaps; skip the very first artwork appearing at startup.
            bool animate = _curArt != null || _time - _textChangedAt < 2;
            _prevArt = _curArt;
            _curArt = art;
            _artChangedAt = animate ? _time : -10;
        }

        if (TextT < 1 || ArtT < 1) _animating = true;
    }

    private float TextT => Clamp01((float)((_time - _textChangedAt) / 0.42));
    private float ArtT => Clamp01((float)((_time - _artChangedAt) / 0.55));
    private static float EaseInOut(float t) => t < 0.5f ? 4 * t * t * t : 1 - MathF.Pow(-2 * t + 2, 3) / 2;
    private static SKColor Fade(SKColor c, float k) => c.WithAlpha((byte)(c.Alpha * Clamp01(k)));

    /// <summary>Artwork (or placeholder) with the slide-through swap when the track changes.</summary>
    private void DrawCover(SKRect r, float radius, float placeholderIcon, bool slide = true)
    {
        float t = EaseInOut(ArtT);
        if (t >= 1f)
        {
            CoverImage(_curArt, r, radius, placeholderIcon);
            return;
        }
        if (!slide)
        {
            // Small artwork: cross-fade (sliding reads as noise at this size).
            CoverImage(_prevArt, r, radius, placeholderIcon);
            BeginLayer(t, 0);
            CoverImage(_curArt, r, radius, placeholderIcon);
            _c.Restore();
            return;
        }
        _c.Save();
        _c.ClipRoundRect(new SKRoundRect(r, radius, radius), SKClipOperation.Intersect, true);
        float w = r.Width + 10 * S;
        var oldR = r; oldR.Offset(-_trackDir * w * t, 0);
        var newR = r; newR.Offset(_trackDir * w * (1 - t), 0);
        CoverImage(_prevArt, oldR, radius, placeholderIcon);
        CoverImage(_curArt, newR, radius, placeholderIcon);
        _c.Restore();
    }

    private void CoverImage(SKImage? img, SKRect r, float radius, float placeholderIcon)
    {
        if (img != null) { DrawRoundImage(img, r, radius); return; }
        RoundRect(r, radius, new SKColor(40, 40, 44));
        Icon("\uE8D6", r.MidX, r.MidY, placeholderIcon, White(0.4f));
    }

    // =====================================================================
    // Compact pill
    // =====================================================================

    private void DrawCompact(SKRect r)
    {
        var media = _state.Media;
        bool hasMusic = media.HasSession && !string.IsNullOrEmpty(media.Title);

        // Microphone privacy dot: the content gives up the trailing strip for it.
        if (Layout.MicDotOn(_state))
        {
            float dotX = r.Right - 14 * S;
            r = new SKRect(r.Left, r.Top, r.Right - Layout.MicDotW * S, r.Bottom);
            MicDot(dotX, r.MidY);
        }

        if (hasMusic) { CompactMusic(r, media); return; }
        var dl = Layout.ActiveDownload(_state);
        if (dl != null) { CompactDownload(r, dl); return; }
        if (_state.TimerRunning) { CompactTimer(r); return; }
        var ev = Layout.UpcomingEvent(_state);
        if (ev != null) { CompactEvent(r, ev); return; }
        CompactIdle(r);
    }

    /// <summary>iOS-style orange privacy dot with a soft glow; pops in when recording starts.</summary>
    private void MicDot(float cx, float cy)
    {
        float k = AnimFrom("mic.dot", 1, 0, 10);
        var orange = new SKColor(255, 159, 10);
        float r = 3.6f * S * (0.6f + 0.4f * EaseOutBack(Clamp01(k)));
        using (var glow = new SKPaint { IsAntialias = true, Color = orange.WithAlpha((byte)(90 * k)),
                   MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 3 * S) })
            _c.DrawCircle(cx, cy, r + 1.5f * S, glow);
        Circle(cx, cy, r, orange.WithAlpha((byte)(255 * Clamp01(k))));
    }

    /// <summary>Download live activity: arrow badge, file name, and a ring with the percentage (or the speed).</summary>
    private void CompactDownload(SKRect r, DownloadItem dl)
    {
        float midY = r.MidY;
        float box = 24 * S;
        var br = new SKRect(r.Left + 9 * S, midY - box / 2, r.Left + 9 * S + box, midY + box / 2);
        var accent = IosTeal;
        RoundRect(br, box / 2, accent.WithAlpha(46));
        Icon(dl.Upload ? "\uE898" : "\uE896", br.MidX, br.MidY, 11.5f * S, accent);

        float right = r.Right - 13 * S;
        float blockW = DownloadBlock(right, midY, dl, accent);
        float x0 = br.Right + 10 * S, x1 = right - blockW - 10 * S;
        Marquee(dl.Status ?? dl.Name, x0, x1, Base(midY, 12.5f), _textSemi, 12.5f * S, dl.Status != null ? Fg2 : Fg, run: true);
        RequestWake(0.5f);
    }

    /// <summary>Right-aligned progress readout: ring + "42%", or speed when the total is unknown. Returns its width.</summary>
    private float DownloadBlock(float right, float midY, DownloadItem dl, SKColor accent)
    {
        float ringR = 6 * S;
        string label;
        float progress;
        if (dl.Fraction is { } f && dl.Status == null)
        {
            label = $"{Math.Floor(f * 100)}%";
            progress = Anim("dl.ring", f, 6);
        }
        else
        {
            label = dl.Status != null ? "" : FormatSpeed(dl.BytesPerSec);
            progress = -1;
        }
        float tw = Measure(label, _display, 12 * S);
        float w = tw + ringR * 2 + 6 * S;
        float rx = right - w + ringR;
        if (progress >= 0) MiniRing(rx, midY, ringR, progress, accent);
        else
        {
            // Unknown total: a spinning arc.
            using var p = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 2 * S, StrokeCap = SKStrokeCap.Round, Color = White(0.18f) };
            _c.DrawCircle(rx, midY, ringR, p);
            p.Color = accent;
            float start = (float)(_time * 320 % 360);
            using var path = new SKPath();
            path.AddArc(new SKRect(rx - ringR, midY - ringR, rx + ringR, midY + ringR), start, 100);
            _c.DrawPath(path, p);
            RequestWake(1 / 30f);
        }
        Text(label, right, Base(midY, 12), _display, 12 * S, Fg, SKTextAlign.Right);
        return w;
    }

    private static string FormatSpeed(double bps)
    {
        if (bps < 1) return "…";
        if (bps >= 1024 * 1024) return (bps / (1024 * 1024)).ToString(bps >= 100 * 1024 * 1024 ? "0" : "0.0", Culture) + " MB/s";
        return Math.Max(1, Math.Round(bps / 1024)).ToString("0", Culture) + " KB/s";
    }

    /// <summary>
    /// Dynamic-Island style: artwork on the leading edge, live waveform in the
    /// album color on the trailing edge, title gliding in between.
    /// </summary>
    private void CompactMusic(SKRect r, MediaSnapshot media)
    {
        float midY = r.MidY;
        float artSize = 24 * S;
        var ar = new SKRect(r.Left + 9 * S, midY - artSize / 2, r.Left + 9 * S + artSize, midY + artSize / 2);

        // New artwork pops in with a small overshoot.
        float at = ArtT;
        float pop = at >= 1 ? 1 : 0.75f + 0.25f * EaseOutBack(at);
        DrawCover(SKRect.Inflate(ar, -(1 - pop) * artSize / 2, -(1 - pop) * artSize / 2), 6.5f * S, 11 * S, slide: false);

        float rightEdge = r.Right - 13 * S;
        float blockW;
        if (_state.TimerRunning)
        {
            var tc = (SKColor)(uint)_state.TimerAccentArgb;
            string t = PomodoroTimer.Format(_state.TimerRemaining);
            float tw = Measure(t, _display, 12.5f * S);
            float ringR = 6 * S;
            blockW = tw + ringR * 2 + 6 * S;
            MiniRing(rightEdge - blockW + ringR, midY, ringR, TimerProgress(), tc);
            Text(t, rightEdge, Base(midY, 12.5f), _display, 12.5f * S, Fg, SKTextAlign.Right);
        }
        else if (Layout.ActiveDownload(_state) is { } dl)
        {
            // Downloading while music plays: the ring takes the waveform's spot.
            blockW = DownloadBlock(rightEdge, midY, dl, IosTeal);
            RequestWake(0.5f);
        }
        else
        {
            blockW = Waveform(rightEdge, midY, media.IsPlaying, _theme, 1f, "wf");
        }

        float x0 = ar.Right + 10 * S, x1 = rightEdge - blockW - 10 * S;
        float tt = EaseOut(TextT);
        var col = media.IsPlaying ? Fg : Fg2;

        // Optional: the line being sung replaces the title while it plays.
        string? lyric = _state.Settings.CompactLyrics && media.IsPlaying ? _state.Lyrics.CurrentLine(media) : null;
        string shownText = lyric ?? media.Title;

        // The pill widens to fit the sung line, easing slowly so it reads as a
        // gentle breathing rather than a jump. Instrumental gaps keep the last width.
        if (Layout.CompactLyricsOn(_state))
        {
            if (media.ArtKey != _cLyricKey) { _cLyricKey = media.ArtKey; _cLyricNeed = 0; }
            float baseW = _state.TimerRunning ? 290 : 262;
            if (lyric != null)
                _cLyricNeed = Measure(lyric, _textSemi, 12.5f * S) / S + 43 + 23 + blockW / S + 8;
            _state.CompactLyricExtra = Anim("clyr.w", Math.Clamp(_cLyricNeed - baseW, 0, 170), 4);
        }
        else lyric = null;
        shownText = lyric ?? media.Title;
        if (tt < 1)
        {
            // Track change: the swap animation owns the text for now.
            _cLine = shownText; _cLinePrev = ""; _cLineAt = -10;
        }
        else
        {
            if (shownText != _cLine) { _cLinePrev = _cLine; _cLine = shownText; _cLineAt = _time; }
            float lt = EaseOut(Clamp01((float)((_time - _cLineAt) / 0.38)));
            if (lt < 1) _animating = true;
            float oA = 1 - Clamp01(lt * 2f), iA = Clamp01((lt - 0.15f) / 0.85f);
            if (oA > 0 && _cLinePrev.Length > 0)
                Marquee(_cLinePrev, x0, x1, Base(midY, 12.5f) - 8 * S * lt, _textSemi, 12.5f * S, Fade(col, oA), run: false);
            Marquee(_cLine, x0, x1, Base(midY, 12.5f) + 8 * S * (1 - lt), _textSemi, 12.5f * S,
                Fade(col, iA), run: media.IsPlaying && lt >= 1);
            ScheduleNextLyricWake(media);
            return;
        }

        float outA = 1 - Clamp01(tt * 2.2f), inA = Clamp01((tt - 0.2f) / 0.8f);
        if (outA > 0 && !string.IsNullOrEmpty(_prevMedia.Title))
            Marquee(_prevMedia.Title, x0, x1, Base(midY, 12.5f) - 9 * S * tt, _textSemi, 12.5f * S,
                Fade(Fg, outA), run: false);
        Marquee(media.Title, x0, x1, Base(midY, 12.5f) + 9 * S * (1 - tt), _textSemi, 12.5f * S,
            Fade(col, inA), run: media.IsPlaying && tt >= 1);
    }

    // Compact lyric-line swap state.
    private string _cLine = "", _cLinePrev = "";
    private double _cLineAt = -10;
    private string _cLyricKey = "";
    private float _cLyricNeed;

    /// <summary>Wakes the renderer exactly when the next synced line starts (compact lyric line).</summary>
    private void ScheduleNextLyricWake(MediaSnapshot media)
    {
        var lyr = _state.Lyrics;
        if (!_state.Settings.CompactLyrics || !_state.LyricsOpen || !media.IsPlaying || lyr.Status != LyricsStatus.Synced || lyr.Key != media.ArtKey) return;
        double t = media.ElapsedNow();
        int i = lyr.IndexAt(t);
        if (i + 1 < lyr.Lines.Length)
            RequestWake((float)(lyr.Lines[i + 1].Time - LyricsSnapshot.Lead - t) + 0.01f);
    }

    private static float EaseOutBack(float t)
    {
        const float c1 = 1.70158f, c3 = c1 + 1;
        return 1 + c3 * MathF.Pow(t - 1, 3) + c1 * MathF.Pow(t - 1, 2);
    }

    private double _marqueeStart;
    private string _marqueeText = "";

    /// <summary>
    /// Single-line text that, when too long, scrolls left in a loop with soft
    /// faded edges (pausing at the start of each cycle). Static + ellipsis when
    /// <paramref name="run"/> is false.
    /// </summary>
    private void Marquee(string s, float x0, float x1, float baseline, SKTypeface tf, float size, SKColor color, bool run)
    {
        float avail = x1 - x0;
        if (avail <= 4 * S || color.Alpha == 0) return;
        float tw = Measure(s, tf, size);
        if (tw <= avail || !run)
        {
            Text(Truncate(s, tf, size, avail), x0, baseline, tf, size, color);
            return;
        }

        if (s != _marqueeText) { _marqueeText = s; _marqueeStart = _time; }
        float gap = 40 * S, speed = 24 * S;
        const double pause = 2.4;
        double cycle = (tw + gap) / speed;
        double t = (_time - _marqueeStart) % (cycle + pause);
        float off = t < pause ? 0 : (float)((t - pause) * speed);
        // Still during the pause at the start of each loop; smooth scroll after.
        if (t < pause) RequestWake((float)(pause - t)); else _animating = true;

        var band = new SKRect(x0, baseline - size * 1.2f, x1, baseline + size * 0.5f);
        _c.SaveLayer(band, null);
        Text(s, x0 - off, baseline, tf, size, color);
        Text(s, x0 - off + tw + gap, baseline, tf, size, color);

        // Fade both edges (the leading one only while text is moving under it).
        float fl = off > 0 ? 10 * S : 0, fr = 14 * S;
        using (var mask = new SKPaint { BlendMode = SKBlendMode.DstIn })
        {
            mask.Shader = SKShader.CreateLinearGradient(new SKPoint(x0, 0), new SKPoint(x1, 0),
                new[] { SKColors.Transparent, SKColors.Black, SKColors.Black, SKColors.Transparent },
                new[] { 0f, fl / avail, 1 - fr / avail, 1f }, SKShaderTileMode.Clamp);
            _c.DrawRect(band, mask);
        }
        _c.Restore();
    }

    /// <summary>
    /// Live-Activity waveform: five rounded bars, taller in the middle, moving
    /// with layered sines; flat dots when paused. Returns the block width.
    /// </summary>
    private float Waveform(float right, float midY, bool playing, SKColor color, float scale, string key)
    {
        const int n = 5;
        float bw = 2.8f * S * scale, gap = 2.4f * S * scale, maxH = 16 * S * scale, minH = 3 * S * scale;
        float[] envelope = { 0.55f, 0.8f, 1f, 0.8f, 0.55f };
        float w = n * bw + (n - 1) * gap;
        float x = right - w;
        float tm = (float)_time;
        using var p = new SKPaint { IsAntialias = true };
        for (int i = 0; i < n; i++)
        {
            float wave = 0.5f + 0.5f * (0.6f * MathF.Sin(tm * (6.3f + i * 1.1f) + i * 2.1f)
                                       + 0.4f * MathF.Sin(tm * (9.7f - i * 0.8f) + i * 0.7f));
            float target = playing ? (0.3f + 0.7f * wave) * envelope[i] : 0f;
            float v = AnimQuiet($"{key}.{i}", target, playing ? 24 : 9);
            // Decorative motion at 30 fps (and while the bars settle after pausing).
            if (playing || v > 0.005f) RequestWake(1 / 30f);
            float h = minH + (maxH - minH) * v;
            var br = new SKRect(x, midY - h / 2, x + bw, midY + h / 2);
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, br.Top), new SKPoint(0, br.Bottom),
                new[] { Lerp(color, SKColors.White, 0.25f), color }, null, SKShaderTileMode.Clamp);
            p.Color = SKColors.White.WithAlpha(playing ? (byte)255 : (byte)150);
            _c.DrawRoundRect(br, bw / 2, bw / 2, p);
            x += bw + gap;
        }
        return w;
    }

    private void CompactTimer(SKRect r)
    {
        var tc = (SKColor)(uint)_state.TimerAccentArgb;
        string time = PomodoroTimer.Format(_state.TimerRemaining);
        float ringR = 8 * S;
        float tw = Measure(time, _display, 14.5f * S);
        float total = ringR * 2 + 9 * S + tw;
        float x = r.MidX - total / 2f;
        MiniRing(x + ringR, r.MidY, ringR, TimerProgress(), tc);
        Text(time, x + ringR * 2 + 9 * S, Base(r.MidY, 14.5f), _display, 14.5f * S, Fg);
    }

    private void CompactEvent(SKRect r, CalendarEvent ev)
    {
        var now = DateTime.Now;
        float left = r.Left + 16 * S;
        Icon("\uE787", left + 7 * S, r.MidY, 13 * S, Accent);
        left += 22 * S;

        string when = ev.IsOngoing(now) ? Loc.T("agenda.now") : string.Format(Loc.T("agenda.in"), FormatSpan(ev.Start - now));
        float ww = Measure(when, _display, 12.5f * S);
        float right = r.Right - 16 * S;
        Text(when, right, Base(r.MidY, 12.5f), _display, 12.5f * S, Accent, SKTextAlign.Right);

        string title = Truncate(ev.Title, _textSemi, 13 * S, right - ww - 10 * S - left);
        Text(title, left, Base(r.MidY, 13), _textSemi, 13 * S, Fg);
    }

    private void CompactIdle(SKRect r)
    {
        string clock = DateTime.Now.ToString("HH:mm");
        var weather = _state.Weather;
        float y = Base(r.MidY, 13.5f);

        if (!weather.HasData)
        {
            Text(clock, r.MidX, y, _display, 13.5f * S, Fg, SKTextAlign.Center);
            return;
        }

        string glyph = WeatherGlyph(weather.WeatherCode);
        string temp = $"{Math.Round(weather.TempC)}\u00b0";
        float iconSize = 14 * S, size = 13.5f * S, gap = 7 * S, dot = 3 * S;
        float iconW = Measure(glyph, _icons, iconSize);
        float tempW = Measure(temp, _display, size);
        float clockW = Measure(clock, _display, size);
        float total = iconW + gap + tempW + gap * 1.6f + dot + gap * 1.6f + clockW;
        float x = r.MidX - total / 2f;

        Text(glyph, x, Base(r.MidY, 14, icon: true), _icons, iconSize, Accent);
        x += iconW + gap;
        Text(temp, x, y, _display, size, Fg);
        x += tempW + gap * 1.6f;
        Circle(x + dot / 2, r.MidY, dot / 2, Fg3);
        x += dot + gap * 1.6f;
        Text(clock, x, y, _display, size, Fg);
    }

    // =====================================================================
    // Alerts (compact)
    // =====================================================================

    private void DrawAlert(SKRect r, AlertInfo alert)
    {
        if (alert.Image != null && alert.Progress == null && !alert.AppIcon) { NowPlayingAlert(r, alert); return; }

        float box = 38 * S;
        float left = r.Left + 12 * S;
        var ir = new SKRect(left, r.MidY - box / 2, left + box, r.MidY + box / 2);

        if (alert.Image != null && alert.AppIcon)
        {
            // App icon (notifications): its own shape, drawn whole on a faint tile.
            RoundRect(ir, 11 * S, White(0.07f));
            var inner = SKRect.Inflate(ir, -5 * S, -5 * S);
            using var p = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            var img = alert.Image;
            float sc = Math.Min(inner.Width / img.Width, inner.Height / img.Height);
            float w = img.Width * sc, h = img.Height * sc;
            _c.DrawImage(img, new SKRect(inner.MidX - w / 2, inner.MidY - h / 2, inner.MidX + w / 2, inner.MidY + h / 2), p);
        }
        else if (alert.Image != null) DrawRoundImage(alert.Image, ir, 11 * S);
        else
        {
            RoundRect(ir, 11 * S, alert.Accent.WithAlpha(46));
            Icon(alert.Icon, ir.MidX, ir.MidY, 16 * S, alert.Accent);
        }

        float tx = ir.Right + 12 * S;
        float right = r.Right - 18 * S;

        if (alert.Progress is { } progress)
        {
            float p = Clamp01(progress);
            string pct = $"{Math.Round(p * 100)}%";
            Text(alert.Title, tx, r.MidY - 3 * S, _textSemi, 13 * S, Fg);
            Text(pct, right, r.MidY - 3 * S, _display, 12 * S, Fg2, SKTextAlign.Right);
            float by = r.MidY + 10 * S, bh = 5 * S;
            RoundRect(new SKRect(tx, by - bh / 2, right, by + bh / 2), bh / 2, White(0.14f));
            float shown = Anim("alert.progress", p, 20);
            if (shown > 0)
                RoundRect(new SKRect(tx, by - bh / 2, tx + (right - tx) * shown, by + bh / 2), bh / 2, alert.Accent);
            return;
        }

        bool hasSub = !string.IsNullOrEmpty(alert.Subtitle);
        float max = right - tx;
        if (hasSub)
        {
            Text(Truncate(alert.Title, _textSemi, 13 * S, max), tx, r.MidY - 2 * S, _textSemi, 13 * S, Fg);
            Text(Truncate(alert.Subtitle!, _text, 11.5f * S, max), tx, r.MidY + 14 * S, _text, 11.5f * S, Fg2);
        }
        else
        {
            Text(Truncate(alert.Title, _textSemi, 13 * S, max), tx, Base(r.MidY, 13), _textSemi, 13 * S, Fg);
        }
    }

    /// <summary>Track-change bubble: artwork, title/artist and a live waveform.</summary>
    private void NowPlayingAlert(SKRect r, AlertInfo alert)
    {
        float box = 42 * S;
        var ir = new SKRect(r.Left + 10 * S, r.MidY - box / 2, r.Left + 10 * S + box, r.MidY + box / 2);
        float at = ArtT;
        float pop = at >= 1 ? 1 : 0.8f + 0.2f * EaseOutBack(at);
        DrawCover(SKRect.Inflate(ir, -(1 - pop) * box / 2, -(1 - pop) * box / 2), 10 * S, 16 * S, slide: false);

        var color = _state.Settings.UseArtColor ? _theme : Accent;
        float right = r.Right - 18 * S;
        float wfW = Waveform(right, r.MidY, _state.Media.IsPlaying, color, 1.1f, "wfa");

        float tx = ir.Right + 12 * S;
        float max = right - wfW - 14 * S - tx;
        float tt = EaseOut(TextT);
        float lift = 8 * S * (1 - tt);
        Text(Truncate(alert.Title, _textSemi, 13.5f * S, max), tx, r.MidY - 2 * S + lift, _textSemi, 13.5f * S, Fade(Fg, tt));
        if (!string.IsNullOrEmpty(alert.Subtitle))
            Text(Truncate(alert.Subtitle!, _text, 11.5f * S, max), tx, r.MidY + 14 * S + lift, _text, 11.5f * S, Fade(Fg2, tt));
    }

    // =====================================================================
    // Tab bar
    // =====================================================================

    private static string TabIcon(ViewKind v) => v switch
    {
        ViewKind.Music => "\uE8D6",
        ViewKind.Timer => "\uE916",
        ViewKind.Camera => "\uE722",
        ViewKind.Tasks => "\uE8FD",
        ViewKind.Agenda => "\uE787",
        ViewKind.Monitor => "\uE7F4",
        ViewKind.Clipboard => "\uE77F",
        ViewKind.Notifications => "\uEA8F",
        ViewKind.Tray => "\uE7B8",
        ViewKind.Settings => "\uE713",
        ViewKind.Assistant => RobotGlyph,
        _ => "\uE700",
    };

    private static string TabLabel(ViewKind v) => Loc.T("tab." + v.ToString().ToLowerInvariant());

    private List<ViewKind> VisibleTabs()
    {
        var list = new List<ViewKind>();
        foreach (var v in AppSettings.ToggleableTabs)
            if (_state.Settings.EnabledTabs.Contains(v)) list.Add(v);
        list.Add(ViewKind.Settings); // always reachable
        return list;
    }

    private void DrawNav(SKRect nav)
    {
        var tabs = VisibleTabs();
        var bar = new SKRect(nav.Left + 10 * S, nav.Top + 4 * S, nav.Right - 10 * S, nav.Bottom - 10 * S);
        RoundRect(bar, bar.Height / 2, White(0.055f));

        float tabW = bar.Width / tabs.Count;
        int activeIdx = Math.Max(0, tabs.IndexOf(_state.View));
        float pos = Anim("nav.pos", activeIdx, 16);
        var ind = new SKRect(bar.Left + pos * tabW + 3 * S, bar.Top + 3 * S,
            bar.Left + (pos + 1) * tabW - 3 * S, bar.Bottom - 3 * S);
        RoundRect(ind, ind.Height / 2, White(0.13f));

        for (int i = 0; i < tabs.Count; i++)
        {
            var v = tabs[i];
            var tr = new SKRect(bar.Left + i * tabW, bar.Top, bar.Left + (i + 1) * tabW, bar.Bottom);
            float on = Anim("nav.on." + v, v == _state.View ? 1 : 0, 14);
            // Over the artwork backdrop a colored icon gets lost; use white there.
            bool overBackdrop = _anim.TryGetValue("music.backdrop", out var bd) && bd > 0.5f;
            var activeCol = overBackdrop ? Fg : Accent;
            var col = Lerp(Fg2, activeCol, on);
            Icon(TabIcon(v), tr.MidX, tr.MidY, (15 + on) * S, col);
            AddRegion(SKRect.Inflate(tr, -3 * S, -3 * S), () => _act.SelectView(v), hover: v != _state.View);
        }
    }

    // =====================================================================
    // Music
    // =====================================================================

    private void DrawMusic(SKRect b)
    {
        var media = _state.Media;
        bool has = media.HasSession && !string.IsNullOrEmpty(media.Title);

        // 0 = player, 1 = lyrics. Each layout is drawn at its own size inside the
        // body (which already has the target size), and the artwork morphs
        // between the two spots while the rest cross-fades.
        float m = Anim("lyr.mode", _state.LyricsOpen ? 1 : 0, 6.5f);
        float k = m * m * (3 - 2 * m);
        var nb = CenteredBody(b, Layout.ExpandedW, 236 - Layout.NavH);
        var lb = CenteredBody(b, Layout.LyricsW, Layout.LyricsH - Layout.NavH);

        if (k <= 0.001f) { DrawMusicNormal(nb, drawArt: true); if (has) LyricsButton(nb); return; }
        if (k >= 0.999f) { DrawMusicLyrics(lb, drawArt: true, appear: 1); if (has) LyricsButton(lb); return; }

        bool interactive = _interactive;
        float outA = 1 - Clamp01(k * 1.8f);
        float inA = Clamp01((k - 0.25f) / 0.75f);

        // Player controls drift left and fade; the lyrics column slides in from the right.
        if (outA > 0.01f)
        {
            _interactive = interactive && k < 0.5f;
            BeginLayer(outA, 0, nb);
            _c.Translate(-18 * S * (1 - outA), 0);
            DrawMusicNormal(nb, drawArt: false);
            _c.Restore();
        }
        if (inA > 0.01f)
        {
            _interactive = interactive && k >= 0.5f;
            BeginLayer(Clamp01(inA * 1.4f), 0, lb);
            _c.Translate(26 * S * (1 - inA), 0);
            DrawMusicLyrics(lb, drawArt: false, appear: inA);
            _c.Restore();
        }
        _interactive = interactive;

        // Shared artwork, gliding between its two spots.
        var artN = NormalArtRect(nb);
        var artL = LyricsArtRect(lb);
        var art = new SKRect(
            artN.Left + (artL.Left - artN.Left) * k, artN.Top + (artL.Top - artN.Top) * k,
            artN.Right + (artL.Right - artN.Right) * k, artN.Bottom + (artL.Bottom - artN.Bottom) * k);
        DrawMusicArt(art, 12 * S, 38 * S, "artmorph");

        if (has)
        {
            var cb = new SKRect(nb.Left + (lb.Left - nb.Left) * k, nb.Top, nb.Right + (lb.Right - nb.Right) * k, nb.Bottom);
            LyricsButton(cb);
        }
        _animating = true;
    }

    private SKRect CenteredBody(SKRect b, float w, float h) =>
        new(b.MidX - w * S / 2, b.Top, b.MidX + w * S / 2, b.Top + h * S);

    private SKRect NormalArtRect(SKRect b)
    {
        float pad = 16 * S, size = b.Height - pad * 2;
        return new SKRect(b.Left + pad, b.Top + pad, b.Left + pad + size, b.Top + pad + size);
    }

    /// <summary>Artwork with its soft shadow and hairline edge; shrinks a little while paused, like Apple Music.</summary>
    private void DrawMusicArt(SKRect ar, float artR, float placeholder, string shadowTag)
    {
        var media = _state.Media;
        bool has = media.HasSession && !string.IsNullOrEmpty(media.Title);
        float big = Clamp01((ar.Width / S - 112) / 44); // 0 at lyrics size, 1 at player size
        using (var shp = new SKPath())
        {
            float sx = (5 + big) * S, sy = (8 + 2 * big) * S;
            shp.AddRoundRect(new SKRect(ar.Left + sx, ar.Top + sy, ar.Right - sx, ar.Bottom + sy * 0.8f), artR, artR);
            SoftShadow(shp, new SKColor(0, 0, 0, (byte)(120 + 10 * big)), (10 + 2 * big) * S, 0, shadowTag);
        }
        float playing = Anim("music.playing", has && media.IsPlaying ? 1 : 0, 9);
        float inset = (1 - playing) * (5 + 2 * big) * S;
        var shown = SKRect.Inflate(ar, -inset, -inset);
        DrawCover(shown, artR, placeholder);
        using var edge = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1 * S, Color = White(0.08f) };
        _c.DrawRoundRect(shown, artR, artR, edge);
    }

    private void DrawMusicNormal(SKRect b, bool drawArt)
    {
        var media = _state.Media;
        bool has = media.HasSession && !string.IsNullOrEmpty(media.Title);

        // ---- hero artwork: fills the body height on the left ----
        var ar = NormalArtRect(b);
        if (drawArt) DrawMusicArt(ar, 12 * S, 38 * S, "art");

        // ---- right column ----
        float x0 = ar.Right + 18 * S, x1 = b.Right - 20 * S;
        float top = ar.Top;

        if (!has)
        {
            Text(Loc.T("music.nothing"), x0, top + 22 * S, _display, 16 * S, Fg);
            foreach (var (line, i) in Wrap(Loc.T("music.hint"), _text, 12 * S, x1 - x0).Take(2).Select((l, i) => (l, i)))
                Text(line, x0, top + 42 * S + i * 16 * S, _text, 12 * S, Fg2);
            DrawVolume(x0, x1, ar.Bottom - 8 * S);
            return;
        }

        float w = x1 - x0;
        // Room for the lyrics toggle in the top-right corner.
        float tw = w - 30 * S;
        // Title/artist: the outgoing pair drifts up and fades, the new one rises in.
        float tt = EaseOut(TextT);
        float outA = 1 - Clamp01(tt * 2.2f), inA = Clamp01((tt - 0.2f) / 0.8f);
        if (outA > 0 && !string.IsNullOrEmpty(_prevMedia.Title))
            DrawTitleBlock(_prevMedia, x0, tw, top - 10 * S * tt, outA);
        DrawTitleBlock(media, x0, tw, top + 10 * S * (1 - tt), inA);

        DrawScrubber(x0, x1, top + 64 * S, media);

        // ---- transport: solid vector glyphs ----
        float cy = top + 106 * S;
        float cx = (x0 + x1) / 2f;
        float gap = 54 * S;
        DrawTransport(cx, cy, gap, 1f, media);

        DrawVolume(x0, x1, ar.Bottom - 8 * S);
    }

    /// <summary>Previous / play-pause / next centered on (cx, cy).</summary>
    private void DrawTransport(float cx, float cy, float gap, float k, MediaSnapshot media)
    {
        TransportButton(cx - gap, cy, 17 * S * k, 22 * S * k, () => _act.MediaControl("previous"), (x, y, s) => DrawSkip(x, y, s, forward: false));
        TransportButton(cx + gap, cy, 17 * S * k, 22 * S * k, () => _act.MediaControl("next"), (x, y, s) => DrawSkip(x, y, s, forward: true));
        if (media.IsPlaying)
            TransportButton(cx, cy, 24 * S * k, 26 * S * k, () => _act.MediaControl("toggle"), DrawPause);
        else
            TransportButton(cx, cy, 24 * S * k, 26 * S * k, () => _act.MediaControl("toggle"), DrawPlay);
    }

    /// <summary>Thin seek bar that thickens under the cursor (no knob), with elapsed / remaining below.</summary>
    private void DrawScrubber(float x0, float x1, float barY, MediaSnapshot media)
    {
        double dur = media.DurationSec;
        double elapsed = ComputeElapsed(media);
        if (media.IsPlaying) RequestWake(0.25f); // progress bar + elapsed time
        bool seeking = _state.MediaSeeking || DateTime.UtcNow.Ticks < _state.MediaSeekStickyTicks;
        float prog = dur > 0 ? Clamp01((float)(elapsed / dur)) : 0f;
        if (seeking)
        {
            prog = Clamp01((float)_state.MediaSeekFraction);
            if (dur > 0) elapsed = prog * dur;
        }

        var hit = new SKRect(x0 - 4 * S, barY - 10 * S, x1 + 4 * S, barY + 10 * S);
        bool hot = dur > 0 && (Hot(hit) || _state.MediaSeeking);
        float grow = Anim("seek.hot", hot ? 1 : 0, 18);
        float bh = (4 + 3 * grow) * S;
        RoundRect(new SKRect(x0, barY - bh / 2, x1, barY + bh / 2), bh / 2, White(0.2f));
        if (prog > 0)
            RoundRect(new SKRect(x0, barY - bh / 2, x0 + (x1 - x0) * prog, barY + bh / 2), bh / 2,
                White(0.72f + 0.25f * grow));
        if (_interactive && dur > 0)
            AddDragRegion(hit,
                f => _act.MediaSeekPreview(BarFraction(hit, x0, x1, f)),
                f => _act.MediaSeek(BarFraction(hit, x0, x1, f)));

        var timeCol = Lerp(Fg2, Fg, grow);
        string el = PomodoroTimer.Format((int)elapsed);
        string rem = dur > 0 ? "-" + PomodoroTimer.Format((int)Math.Max(0, dur - elapsed)) : "--:--";
        Text(el, x0, barY + 17 * S, _textSemi, 10.5f * S, timeCol);
        Text(rem, x1, barY + 17 * S, _textSemi, 10.5f * S, timeCol, SKTextAlign.Right);
    }

    private void DrawTitleBlock(MediaSnapshot m, float x0, float w, float top, float alpha)
    {
        if (alpha <= 0.01f) return;
        Text(Truncate(m.Title, _displayBold, 16.5f * S, w), x0, top + 20 * S, _displayBold, 16.5f * S, Fade(Fg, alpha));
        string artist = string.IsNullOrEmpty(m.Artist) ? "—" : m.Artist;
        Text(Truncate(artist, _text, 13 * S, w), x0, top + 40 * S, _text, 13 * S, Fade(Fg2, alpha));
    }

    /// <summary>A borderless transport control with a press-scale and hover circle.</summary>
    private void TransportButton(float cx, float cy, float size, float hitR, Action onClick,
        Action<float, float, float> glyph)
    {
        var r = new SKRect(cx - hitR, cy - hitR, cx + hitR, cy + hitR);
        bool pressed = Hot(r) && _state.PointerDown;
        float k = Anim($"tp:{(int)(cx / S)}", pressed ? 0.86f : 1f, 24);
        AddRegion(r, onClick, radius: hitR);
        glyph(cx, cy, size * k);
    }

    /// <summary>Apple-Music-style volume: small speaker, slim slider, big speaker.</summary>
    private void DrawVolume(float x0, float x1, float cy)
    {
        if (_state.Volume < 0) return; // no audio endpoint
        float level = _state.VolumeDragging ? _state.VolumeDragValue : (_state.Muted ? 0f : _state.Volume);

        // Low end doubles as the mute toggle.
        float lx = x0 + 6 * S;
        Icon(level <= 0.001f ? "\uE74F" : "\uE993", lx, cy, 11 * S, Fg2);
        AddRegion(new SKRect(lx - 11 * S, cy - 11 * S, lx + 11 * S, cy + 11 * S), () => _act.ToggleMute(), radius: 11 * S);
        float rx = x1 - 7 * S;
        // Bluetooth headphones with a battery report: their glyph and level
        // take the loud-speaker spot, like AirPods in Apple Music.
        var phones = _state.BtBatteries.FirstOrDefault(d => d.IsAudio);
        if (phones != null)
        {
            string pct = phones.Percent + "%";
            float pw = Measure(pct, _textSemi, 10.5f * S);
            var pc = phones.Percent <= 20 ? IosOrange : Fg2;
            Text(pct, x1, Base(cy, 10.5f), _textSemi, 10.5f * S, pc, SKTextAlign.Right);
            rx = x1 - pw - 11 * S;
            Icon("\uE7F6", rx, cy, 12 * S, Fg2);
        }
        else Icon("\uE995", rx, cy, 12 * S, Fg2);

        float sl = lx + 15 * S, sr = rx - 15 * S;
        var hit = new SKRect(sl - 4 * S, cy - 10 * S, sr + 4 * S, cy + 10 * S);
        bool hot = Hot(hit) || _state.VolumeDragging;
        float grow = Anim("vol.hot", hot ? 1 : 0, 18);
        float shown = _state.VolumeDragging ? level : Anim("vol.level", level, 18);
        float bh = (4 + 3 * grow) * S;
        RoundRect(new SKRect(sl, cy - bh / 2, sr, cy + bh / 2), bh / 2, White(0.2f));
        if (shown > 0)
            RoundRect(new SKRect(sl, cy - bh / 2, sl + (sr - sl) * shown, cy + bh / 2), bh / 2, White(0.72f + 0.25f * grow));

        if (_interactive)
            AddDragRegion(hit,
                f => _act.VolumePreview(BarFraction(hit, sl, sr, f)),
                f => _act.VolumeCommit(BarFraction(hit, sl, sr, f)));
    }

    // ---- vector transport glyphs (filled, softly rounded) ----

    private SKPaint GlyphPaint() => new()
    {
        IsAntialias = true, Color = Fg, Style = SKPaintStyle.StrokeAndFill,
        StrokeJoin = SKStrokeJoin.Round, StrokeWidth = 2.2f * S,
    };

    private void Triangle(SKPath p, float left, float cy, float w, float h, bool forward)
    {
        if (forward)
        {
            p.MoveTo(left, cy - h / 2); p.LineTo(left + w, cy); p.LineTo(left, cy + h / 2);
        }
        else
        {
            p.MoveTo(left + w, cy - h / 2); p.LineTo(left, cy); p.LineTo(left + w, cy + h / 2);
        }
        p.Close();
    }

    private void DrawPlay(float cx, float cy, float size)
    {
        using var p = GlyphPaint();
        using var path = new SKPath();
        float h = size, w = size * 0.86f;
        // Optical centering: a triangle's visual center sits left of its box center.
        Triangle(path, cx - w / 2 + size * 0.08f, cy, w, h, true);
        _c.DrawPath(path, p);
    }

    private void DrawPause(float cx, float cy, float size)
    {
        using var p = new SKPaint { IsAntialias = true, Color = Fg };
        float bw = size * 0.28f, h = size * 0.96f, gap = size * 0.2f;
        float r = bw * 0.32f;
        _c.DrawRoundRect(new SKRect(cx - gap / 2 - bw, cy - h / 2, cx - gap / 2, cy + h / 2), r, r, p);
        _c.DrawRoundRect(new SKRect(cx + gap / 2, cy - h / 2, cx + gap / 2 + bw, cy + h / 2), r, r, p);
    }

    private void DrawSkip(float cx, float cy, float size, bool forward)
    {
        using var p = GlyphPaint();
        using var path = new SKPath();
        float h = size * 0.78f, w = size * 0.6f;
        float left = cx - w;
        Triangle(path, left, cy, w, h, forward);
        Triangle(path, left + w * 0.92f, cy, w, h, forward);
        _c.DrawPath(path, p);
    }

    // ---- blurred-artwork backdrop ----

    private readonly List<(SKImage src, SKImage blurred)> _backdrops = new();

    /// <summary>A tiny, blurred, saturated copy of the artwork (cached for the last two artworks).</summary>
    private SKImage? Backdrop(SKImage art)
    {
        foreach (var (src, blurred) in _backdrops)
            if (ReferenceEquals(src, art)) return blurred;
        SKImage? made = null;
        try
        {
            const int N = 64;
            using var surf = SKSurface.Create(new SKImageInfo(N, N, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surf == null) return null;
            const float s = 1.45f, lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
            var sat = new[]
            {
                lr * (1 - s) + s, lg * (1 - s), lb * (1 - s), 0, 0,
                lr * (1 - s), lg * (1 - s) + s, lb * (1 - s), 0, 0,
                lr * (1 - s), lg * (1 - s), lb * (1 - s) + s, 0, 0,
                0, 0, 0, 1, 0,
            };
            using var paint = new SKPaint
            {
                FilterQuality = SKFilterQuality.Medium,
                ColorFilter = SKColorFilter.CreateColorMatrix(sat),
                ImageFilter = SKImageFilter.CreateBlur(7, 7, SKShaderTileMode.Clamp),
            };
            surf.Canvas.DrawImage(art, new SKRect(-8, -8, N + 8, N + 8), paint);
            made = surf.Snapshot();
        }
        catch { made = null; }
        if (made != null)
        {
            _backdrops.Add((art, made));
            while (_backdrops.Count > 2) { _backdrops[0].blurred.Dispose(); _backdrops.RemoveAt(0); }
        }
        return made;
    }

    /// <summary>Paints the blurred artwork behind the whole panel while on the Music tab.</summary>
    private void DrawMusicBackdrop(SKRect rect, float alpha, float on)
    {
        var media = _state.Media;
        float a = on * alpha;
        if (a < 0.01f || media.Art == null) return;
        var img = Backdrop(media.Art);
        if (img == null) return;

        var dst = SKRect.Inflate(rect, 60 * S, 20 * S);
        // Cover the attached-mode shoulders too, so the open island reads as
        // one continuous surface melting into the screen edge.
        var cover = SKRect.Inflate(rect, 60 * S, 0);
        _c.Save();
        // Cross-fade from the previous track's backdrop during the swap.
        float t = EaseInOut(ArtT);
        if (t < 1 && _prevArt != null && Backdrop(_prevArt) is { } prev)
        {
            using var pp = new SKPaint { FilterQuality = SKFilterQuality.Low, Color = SKColors.White.WithAlpha((byte)(255 * a)) };
            _c.DrawImage(prev, FitCover(prev.Width, prev.Height, dst), pp);
            a *= t;
        }
        // Bilinear is indistinguishable from bicubic on an already-blurred image
        // and far cheaper at this upscale factor.
        using (var p = new SKPaint { FilterQuality = SKFilterQuality.Low, Color = SKColors.White.WithAlpha((byte)(255 * a)) })
            _c.DrawImage(img, FitCover(img.Width, img.Height, dst), p);
        a = on * alpha;

        // Darken for legibility: lighter at the top, deeper toward the tab bar.
        using var shade = new SKPaint();
        shade.Shader = SKShader.CreateLinearGradient(new SKPoint(0, rect.Top), new SKPoint(0, rect.Bottom),
            new[] { new SKColor(0, 0, 0, (byte)(95 * a)), new SKColor(0, 0, 0, (byte)(175 * a)) },
            new[] { 0f, 1f }, SKShaderTileMode.Clamp);
        _c.DrawRect(cover, shade);
        _c.Restore();
    }

    // =====================================================================
    // Timer (iOS Clock style)
    // =====================================================================

    private static readonly SKColor IosRed = new(255, 69, 58), IosOrange = new(255, 159, 10),
        IosYellow = new(255, 214, 10), IosGreen = new(48, 209, 88), IosTeal = new(64, 200, 224),
        IosBlue = new(10, 132, 255), IosIndigo = new(94, 92, 230), IosPurple = new(191, 90, 242),
        IosPink = new(255, 55, 95), IosGray = new(142, 142, 147);

    private float TimerProgress() =>
        _state.TimerTotal > 0 ? Clamp01((float)_state.TimerRemaining / _state.TimerTotal) : 0f;

    private void DrawTimer(SKRect b)
    {
        var tc = (SKColor)(uint)_state.TimerAccentArgb;
        var presets = PomodoroTimer.Presets;
        int sel = Math.Max(0, Array.FindIndex(presets, pr => pr.Label == _state.TimerLabel));

        // ---- presets: iOS segmented control ----
        float segW = 250 * S, segH = 30 * S;
        var seg = new SKRect(b.MidX - segW / 2, b.Top + 14 * S, b.MidX + segW / 2, b.Top + 14 * S + segH);
        Segmented(seg, presets.Select(pr => Loc.T("preset." + pr.Label)).ToArray(), sel,
            i => _act.TimerSelectPreset(i), "timer.seg");

        // ---- ring with thin digits ----
        float ringR = 60 * S, stroke = 6 * S;
        float cx = b.MidX, cy = seg.Bottom + 16 * S + ringR;
        var oval = new SKRect(cx - ringR, cy - ringR, cx + ringR, cy + ringR);
        using (var track = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = White(0.12f) })
            _c.DrawOval(oval, track);
        float p = Anim("timer.arc", TimerProgress(), 10);
        if (p > 0.001f)
        {
            using var arc = new SKPaint
            {
                IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = tc, StrokeCap = SKStrokeCap.Round,
            };
            _c.DrawArc(oval, -90, 360 * p, false, arc);
        }

        string time = PomodoroTimer.Format(_state.TimerRemaining);
        Text(time, cx, cy + 10 * S, _displayLight, 34 * S, Fg, SKTextAlign.Center);

        // Under the digits: the finish time with a bell (like Clock), or the state.
        bool running = _state.TimerRunning;
        bool paused = !running && _state.TimerRemaining > 0 && _state.TimerRemaining < _state.TimerTotal;
        if (running)
        {
            string end = DateTime.Now.AddSeconds(_state.TimerRemaining).ToString("HH:mm");
            float ew = Measure(end, _textSemi, 12 * S);
            float bx = cx - (ew + 15 * S) / 2;
            Icon("\uEA8F", bx + 5 * S, cy + 28 * S, 10 * S, Fg2);
            Text(end, bx + 15 * S, Base(cy + 28 * S, 12), _textSemi, 12 * S, Fg2);
        }
        else
        {
            string sub = paused ? Loc.T("timer.paused") : Loc.T("preset." + _state.TimerLabel);
            Text(sub, cx, Base(cy + 28 * S, 12), _textSemi, 12 * S, paused ? Fg2 : tc, SKTextAlign.Center);
        }

        // ---- Clock-style round buttons flanking the ring ----
        float br = 33 * S;
        RoundButton(b.Left + 34 * S + br, cy, br, Loc.T("timer.cancel"), IosGray, tinted: false, () => _act.TimerReset());
        string label = running ? Loc.T("timer.pause") : paused ? Loc.T("timer.resume") : Loc.T("timer.start");
        RoundButton(b.Right - 34 * S - br, cy, br, label, running ? IosOrange : IosGreen, tinted: true, () => _act.TimerToggle());
    }

    // =====================================================================
    // Camera
    // =====================================================================

    private void DrawCamera(SKRect b)
    {
        var view = new SKRect(b.Left + 14 * S, b.Top + 14 * S, b.Right - 14 * S, b.Bottom - 4 * S);
        float r = 20 * S;

        lock (_state.CameraLock)
        {
            if (_state.HasCameraFrame && _state.CameraBitmap != null)
            {
                _c.Save();
                _c.ClipRoundRect(new SKRoundRect(view, r, r), SKClipOperation.Intersect, true);
                _c.Translate(view.MidX, 0);
                _c.Scale(-1, 1);
                _c.Translate(-view.MidX, 0);
                var dst = FitCover(_state.CameraBitmap.Width, _state.CameraBitmap.Height, view);
                using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
                _c.DrawBitmap(_state.CameraBitmap, dst, paint);
                _c.Restore();

                // Recording-style live dot.
                Circle(view.Left + 16 * S, view.Top + 16 * S, 4 * S, new SKColor(48, 209, 88));
                return;
            }
        }

        RoundRect(view, r, White(0.05f));
        Icon("\uE722", view.MidX, view.MidY - 12 * S, 24 * S, Fg3);
        string msg = _state.CameraError ?? Loc.T("camera.starting");
        Text(Truncate(msg, _text, 12.5f * S, view.Width - 30 * S), view.MidX, view.MidY + 22 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
    }

    // =====================================================================
    // Tasks (Reminders style)
    // =====================================================================

    private void DrawTasks(SKRect b)
    {
        if (_state.Composer.Active) { DrawComposer(b); return; }

        float padX = 20 * S;
        var tasks = _state.Settings.Tasks;
        int pending = tasks.Count(t => !t.Done);

        // Large colored list title with the open count, like a Reminders list.
        float headY = b.Top + 36 * S;
        Text(Loc.T("tab.tasks"), b.Left + padX, headY, _displayBold, 22 * S, Accent);
        Text($"{pending}", b.Right - padX, headY, _displayBold, 22 * S, Fg2, SKTextAlign.Right);

        // "+ New task" pinned at the bottom-left.
        float footH = 38 * S;
        string addLbl = Loc.T("tasks.new");
        float aw = Measure(addLbl, _textSemi, 13.5f * S) + 40 * S;
        var add = new SKRect(b.Left + 10 * S, b.Bottom - footH, b.Left + 10 * S + aw, b.Bottom - 4 * S);
        Circle(add.Left + 20 * S, add.MidY, 10 * S, Accent);
        Icon("\uE710", add.Left + 20 * S, add.MidY, 9 * S, OnColor(Accent));
        Text(addLbl, add.Left + 36 * S, Base(add.MidY, 13.5f), _textSemi, 13.5f * S, Accent);
        AddRegion(add, () => _act.AddTask(), radius: 12 * S);

        var list = new SKRect(b.Left, headY + 12 * S, b.Right, add.Top - 2 * S);
        if (tasks.Count == 0)
        {
            Text(Loc.T("tasks.none"), b.MidX, list.MidY + 4 * S, _text, 13.5f * S, Fg3, SKTextAlign.Center);
            return;
        }

        float rowH = 48 * S;
        float scroll = BeginScroll(ViewKind.Tasks, list, tasks.Count * rowH + 4 * S);
        float y = list.Top - scroll;

        for (int i = 0; i < tasks.Count; i++, y += rowH)
        {
            if (y + rowH < list.Top || y > list.Bottom) continue;
            var item = tasks[i];
            var row = new SKRect(b.Left + 8 * S, y, b.Right - 8 * S, y + rowH);
            int idx = i;

            float cbX = b.Left + padX + 11 * S, midY = row.MidY;
            float tx = cbX + 22 * S;
            float removeX = row.Right - 18 * S;

            AddRegion(new SKRect(tx - 6 * S, row.Top + 2 * S, removeX - 16 * S, row.Bottom - 2 * S),
                () => _act.BeginEditTask(idx), radius: 12 * S);

            // Reminders checkbox: hollow ring; completed = colored ring with a solid dot.
            float done = Anim("task.done." + i, item.Done ? 1 : 0, 16);
            using (var ring = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.6f * S, Color = Lerp(White(0.32f), Accent, done) })
                _c.DrawCircle(cbX, midY, 11 * S, ring);
            if (done > 0.01f) Circle(cbX, midY, 7.5f * S * done, Accent);
            AddRegion(new SKRect(cbX - 17 * S, row.Top, cbX + 17 * S, row.Bottom), () => _act.ToggleTask(idx), radius: 16 * S);

            float maxW = removeX - 14 * S - tx;
            bool hasDue = item.DueAt is not null;
            float titleY = hasDue ? midY - 2 * S : Base(midY, 14);
            Text(Truncate(item.Text, _text, 14 * S, maxW), tx, titleY, _text, 14 * S, item.Done ? Fg3 : Fg);
            if (hasDue)
            {
                var col = item.IsOverdue ? IosRed : Fg2;
                if (item.Done) col = Fg3;
                Text(FormatDue(item), tx, midY + 14 * S, _text, 11.5f * S, col);
            }

            // Remove: small gray "x" that appears on hover.
            float show = Anim("task.x." + i, Hot(row) ? 1 : 0, 14);
            if (show > 0.01f)
            {
                Circle(removeX, midY, 10 * S, White(0.12f * show));
                Icon("\uE711", removeX, midY, 8 * S, White(0.7f * show));
            }
            AddRegion(new SKRect(removeX - 13 * S, midY - 13 * S, removeX + 13 * S, midY + 13 * S),
                () => _act.RemoveTask(idx), radius: 13 * S, hover: false);

            if (i < tasks.Count - 1) Hline(tx, row.Right, row.Bottom);
        }

        EndScroll(ViewKind.Tasks, list);
    }

    /// <summary>iOS sheet-style editor: Cancel / title / Save bar, then grouped rows.</summary>
    private void DrawComposer(SKRect b)
    {
        var comp = _state.Composer;
        float barCy = b.Top + 24 * S;

        TextButton(Loc.T("tasks.cancel"), b.Left + 20 * S, barCy, _text, Accent, SKTextAlign.Left, () => _act.ComposerCancel());
        Text(Loc.T(comp.EditIndex >= 0 ? "tasks.edit" : "tasks.new"), b.MidX, Base(barCy, 14), _textSemi, 14 * S, Fg, SKTextAlign.Center);
        bool canSave = comp.Text.Trim().Length > 0;
        if (canSave)
            TextButton(Loc.T("tasks.save"), b.Right - 20 * S, barCy, _textSemi, Accent, SKTextAlign.Right, () => _act.ComposerCommit());
        else
            Text(Loc.T("tasks.save"), b.Right - 20 * S, Base(barCy, 14), _textSemi, 14 * S, Fg3, SKTextAlign.Right);

        float rowH = RowH * S;

        // ---- text field ----
        float y = b.Top + 46 * S;
        var card = Card(y, rowH, b);
        float textX = card.Left + 14 * S, tbase = Base(y + rowH / 2, 14);
        string content = comp.Text;
        if (content.Length == 0) Text(Loc.T("tasks.placeholder"), textX, tbase, _text, 14 * S, Fg3);
        else Text(Truncate(content, _text, 14 * S, card.Width - 28 * S), textX, tbase, _text, 14 * S, Fg);
        if (((int)(_time * 2) & 1) == 0)
        {
            int caret = Math.Clamp(comp.Caret, 0, content.Length);
            float cx = Math.Min(textX + Measure(content[..caret], _text, 14 * S), card.Right - 12 * S);
            using var cp = new SKPaint { IsAntialias = true, Color = Accent, StrokeWidth = 2 * S };
            _c.DrawLine(cx, y + rowH / 2 - 10 * S, cx, y + rowH / 2 + 10 * S, cp);
        }
        // Caret blink: wake exactly at the next half-second flip.
        RequestWake(0.5f - (float)(_time % 0.5));

        // ---- date / time ----
        y += rowH + 14 * S;
        card = Card(y, rowH * 2, b);

        // Date row: [icon] Data  ‹ Hoje ›  (switch)
        float cy = y + rowH / 2;
        IconTile(card.Left + 14 * S, cy, "\uE787", IosRed);
        Text(Loc.T("tasks.date"), card.Left + 50 * S, Base(cy, 14), _text, 14 * S, Fg);
        float swRight = card.Right - 14 * S;
        Switch(swRight, cy, comp.HasDate, "cmp.date");
        AddRegion(new SKRect(swRight - 48 * S, cy - 18 * S, swRight + 6 * S, cy + 18 * S),
            () => { if (comp.HasDate) _act.ComposerClearDate(); else _act.ComposerQuickDate(0); }, radius: 16 * S, hover: false);
        if (comp.HasDate)
        {
            string d = FormatDate(comp.Date);
            float dw = Math.Max(70 * S, Measure(d, _textSemi, 13 * S) + 10 * S);
            float right = swRight - 56 * S;
            MiniButton(right - 11 * S, cy, "\uE76C", () => _act.ComposerAdjustDate(1));
            Text(d, right - 26 * S - dw / 2, Base(cy, 13), _textSemi, 13 * S, Accent, SKTextAlign.Center);
            MiniButton(right - 26 * S - dw - 15 * S, cy, "\uE76B", () => _act.ComposerAdjustDate(-1));
        }
        Hline(card.Left + 50 * S, card.Right, y + rowH);

        // Time row: [icon] Hora  − 09 + : − 30 +  (switch)
        cy = y + rowH * 1.5f;
        IconTile(card.Left + 14 * S, cy, "\uE823", IosBlue);
        Text(Loc.T("tasks.time"), card.Left + 50 * S, Base(cy, 14), _text, 14 * S, Fg);
        Switch(swRight, cy, comp.HasTime, "cmp.time");
        AddRegion(new SKRect(swRight - 48 * S, cy - 18 * S, swRight + 6 * S, cy + 18 * S),
            () => _act.ComposerToggleTime(), radius: 16 * S, hover: false);
        if (comp.HasTime)
        {
            float x = swRight - 62 * S;
            MiniButton(x - 11 * S, cy, "\uE710", () => _act.ComposerAdjustMinute(5));
            Text($"{comp.Minute:00}", x - 36 * S, Base(cy, 15), _display, 15 * S, Accent, SKTextAlign.Center);
            MiniButton(x - 61 * S, cy, "\uE738", () => _act.ComposerAdjustMinute(-5));
            Text(":", x - 80 * S, Base(cy, 15), _display, 15 * S, Fg3, SKTextAlign.Center);
            MiniButton(x - 99 * S, cy, "\uE710", () => _act.ComposerAdjustHour(1));
            Text($"{comp.Hour:00}", x - 124 * S, Base(cy, 15), _display, 15 * S, Accent, SKTextAlign.Center);
            MiniButton(x - 149 * S, cy, "\uE738", () => _act.ComposerAdjustHour(-1));
        }
    }

    // =====================================================================
    // Agenda
    // =====================================================================

    private void DrawAgenda(SKRect b)
    {
        float padX = 20 * S;
        var cal = _state.Calendar;
        var now = DateTime.Now;

        float headY = b.Top + 30 * S;
        Text(Loc.T("tab.agenda"), b.Left + padX, headY, _display, 17 * S, Fg);
        Text(FormatLongDate(now), b.Right - padX, headY, _textSemi, 12 * S, Fg2, SKTextAlign.Right);

        var list = new SKRect(b.Left, headY + 12 * S, b.Right, b.Bottom);

        if (cal.Status == CalendarStatus.NotConfigured)
        {
            Icon("\uE787", b.MidX, list.Top + 40 * S, 26 * S, Accent);
            Text(Loc.T("agenda.notconfigured"), b.MidX, list.Top + 78 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
            string lbl = Loc.T("tab.settings");
            float w = Measure(lbl, _textSemi, 12.5f * S) + 32 * S;
            var btn = new SKRect(b.MidX - w / 2, list.Top + 96 * S, b.MidX + w / 2, list.Top + 128 * S);
            RoundRect(btn, btn.Height / 2, Accent);
            Text(lbl, btn.MidX, Base(btn.MidY, 12.5f), _textSemi, 12.5f * S, OnColor(Accent), SKTextAlign.Center);
            AddRegion(btn, () => _act.SelectView(ViewKind.Settings), dark: true);
            return;
        }
        if (cal.Status == CalendarStatus.Loading)
        {
            Icon("\uE895", b.MidX, list.Top + 46 * S, 22 * S, Fg3);
            Text(Loc.T("agenda.loading"), b.MidX, list.Top + 82 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
            return;
        }
        if (cal.Status == CalendarStatus.Error)
        {
            Icon("\uE7BA", b.MidX, list.Top + 46 * S, 22 * S, Danger);
            Text(Loc.T("agenda.error"), b.MidX, list.Top + 82 * S, _textSemi, 12.5f * S, Fg, SKTextAlign.Center);
            if (!string.IsNullOrEmpty(cal.Error))
                Text(Truncate(cal.Error, _text, 11 * S, b.Width - 50 * S), b.MidX, list.Top + 100 * S, _text, 11 * S, Fg3, SKTextAlign.Center);
            return;
        }

        var events = cal.Events.Where(ev => ev.End > now).ToList();
        if (events.Count == 0)
        {
            Icon("\uE787", b.MidX, list.Top + 46 * S, 24 * S, Fg3);
            Text(Loc.T("agenda.empty"), b.MidX, list.Top + 82 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
            return;
        }

        float rowH = 48 * S, dayH = 28 * S;
        // Measure content height first (day headers + rows).
        float contentH = 0;
        DateTime? day = null;
        foreach (var ev in events)
        {
            var d = ev.AllDay && ev.Start < now.Date ? now.Date : ev.Start.Date;
            if (day != d) { contentH += dayH; day = d; }
            contentH += rowH;
        }

        float scroll = BeginScroll(ViewKind.Agenda, list, contentH + 8 * S);
        float y = list.Top - scroll;
        day = null;
        var next = cal.NextTimed(now);

        foreach (var ev in events)
        {
            var d = ev.AllDay && ev.Start < now.Date ? now.Date : ev.Start.Date;
            if (day != d)
            {
                day = d;
                Text(FormatDate(d).ToUpperInvariant(), b.Left + padX, y + 19 * S, _textSemi, 10.5f * S, Fg3);
                y += dayH;
            }
            if (y + rowH >= list.Top && y <= list.Bottom)
                DrawEventRow(new SKRect(b.Left + 12 * S, y, b.Right - 12 * S, y + rowH), ev, now, ev == next);
            y += rowH;
        }

        EndScroll(ViewKind.Agenda, list);
    }

    private void DrawEventRow(SKRect row, CalendarEvent ev, DateTime now, bool isNext)
    {
        bool ongoing = ev.IsOngoing(now);
        if (ongoing || isNext) RoundRect(SKRect.Inflate(row, 0, -3 * S), 12 * S, White(ongoing ? 0.07f : 0.045f));

        float x = row.Left + 10 * S;
        var bar = new SKRect(x, row.MidY - 14 * S, x + 3.5f * S, row.MidY + 14 * S);
        RoundRect(bar, 2 * S, ev.AllDay ? Accent.WithAlpha(120) : Accent);

        float tx = bar.Right + 10 * S;
        float timeW = 46 * S;
        if (ev.AllDay)
        {
            Text(Loc.T("agenda.allday"), tx, Base(row.MidY, 11), _textSemi, 11 * S, Fg2);
        }
        else
        {
            Text(ev.Start.ToString("HH:mm"), tx, row.MidY - 1 * S, _display, 13 * S, Fg);
            Text(ev.End.ToString("HH:mm"), tx, row.MidY + 14 * S, _text, 10.5f * S, Fg3);
        }

        float cx = tx + timeW + 6 * S;
        float right = row.Right - 10 * S;

        // Right badge: "Now" / "in 25 min".
        string? badge = null;
        if (ongoing && !ev.AllDay) badge = Loc.T("agenda.now");
        else if (isNext && ev.Start - now < TimeSpan.FromHours(12)) badge = FormatSpan(ev.Start - now);
        if (badge != null)
        {
            float bw = Measure(badge, _textSemi, 10.5f * S) + 16 * S;
            var br = new SKRect(right - bw, row.MidY - 10 * S, right, row.MidY + 10 * S);
            RoundRect(br, br.Height / 2, ongoing ? Accent : Accent.WithAlpha(46));
            Text(badge, br.MidX, Base(br.MidY, 10.5f), _textSemi, 10.5f * S, ongoing ? OnColor(Accent) : Accent, SKTextAlign.Center);
            right = br.Left - 8 * S;
        }

        bool hasLoc = !string.IsNullOrEmpty(ev.Location);
        float max = right - cx;
        Text(Truncate(ev.Title, _textSemi, 13 * S, max), cx, hasLoc ? row.MidY - 1 * S : Base(row.MidY, 13), _textSemi, 13 * S, Fg);
        if (hasLoc)
            Text(Truncate(ev.Location, _text, 10.5f * S, max), cx, row.MidY + 14 * S, _text, 10.5f * S, Fg2);
    }

    // =====================================================================
    // System monitor (iOS widget style)
    // =====================================================================

    private void DrawMonitor(SKRect b)
    {
        var m = _state.Monitor;
        float pad = 14 * S, gap = 10 * S;
        float top = b.Top + 12 * S, bottom = b.Bottom - 6 * S;
        float tileW = (b.Width - pad * 2 - gap * 2) * 0.28f;

        var t1 = new SKRect(b.Left + pad, top, b.Left + pad + tileW, bottom);
        var t2 = new SKRect(t1.Right + gap, top, t1.Right + gap + tileW, bottom);
        var t3 = new SKRect(t2.Right + gap, top, b.Right - pad, bottom);

        float cpu = Anim("mon.cpu", m.CpuPercent, 6);
        float ram = Anim("mon.ram", m.RamPercent, 6);

        GaugeTile(t1, Loc.T("monitor.cpu"), "", cpu, m.HasData, IosBlue,
            string.Format(Loc.T("monitor.cores"), Environment.ProcessorCount));
        GaugeTile(t2, Loc.T("monitor.ram"), "", ram, m.HasData, IosPurple,
            m.HasData ? string.Format(Loc.T("monitor.ramof"), m.RamUsedGb.ToString("0.0"), m.RamTotalGb.ToString("0")) : "");
        NetworkTile(t3, m);
    }

    /// <summary>Widget with an open-bottom ring gauge (Apple Watch / Battery widget look).</summary>
    private void GaugeTile(SKRect r, string label, string glyph, float percent, bool hasData, SKColor color, string sub)
    {
        RoundRect(r, 20 * S, Surface);
        Text(label, r.Left + 14 * S, r.Top + 24 * S, _textSemi, 12 * S, Fg2);

        // Shift toward orange/red under heavy load, like Apple's battery colors.
        float p = Clamp01(percent / 100f);
        var col = p > 0.9f ? IosRed : p > 0.75f ? IosOrange : color;

        float ringR = Math.Min(r.Width / 2 - 18 * S, 34 * S), stroke = 7 * S;
        float cx = r.MidX, cy = r.Top + 40 * S + ringR;
        var oval = new SKRect(cx - ringR, cy - ringR, cx + ringR, cy + ringR);
        const float start = 135, sweep = 270;
        using (var tp = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = col.WithAlpha(46), StrokeCap = SKStrokeCap.Round })
            _c.DrawArc(oval, start, sweep, false, tp);
        if (hasData && p > 0.003f)
        {
            using var ap = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = col, StrokeCap = SKStrokeCap.Round };
            _c.DrawArc(oval, start, sweep * p, false, ap);
        }
        Text(hasData ? $"{Math.Round(percent)}%" : "—", cx, cy + 6 * S, _display, 17 * S, Fg, SKTextAlign.Center);
        if (!string.IsNullOrEmpty(glyph)) Icon(glyph, cx, cy + ringR - 2 * S, 10 * S, col);

        if (!string.IsNullOrEmpty(sub))
            Text(Truncate(sub, _text, 11 * S, r.Width - 16 * S), cx, r.Bottom - 14 * S, _text, 11 * S, Fg3, SKTextAlign.Center);
    }

    /// <summary>Wide widget: current rates and a Screen-Time-style bar chart of recent download.</summary>
    private void NetworkTile(SKRect r, MonitorSnapshot m)
    {
        RoundRect(r, 20 * S, Surface);
        float x = r.Left + 14 * S;
        Text(Loc.T("monitor.net"), x, r.Top + 24 * S, _textSemi, 12 * S, Fg2);

        string down = m.HasData ? MonitorService.FormatRate(m.NetDownBps) : "—";
        string up = m.HasData ? MonitorService.FormatRate(m.NetUpBps) : "—";
        Icon("\uE74B", x + 5 * S, r.Top + 45 * S, 10 * S, IosGreen);
        Text(down, x + 15 * S, r.Top + 50 * S, _display, 16 * S, Fg);
        Icon("\uE74A", x + 5 * S, r.Top + 64 * S, 9 * S, IosTeal);
        Text(up, x + 15 * S, r.Top + 68 * S, _textSemi, 11.5f * S, Fg2);

        // Bars: pair up samples so there are fewer, chunkier bars.
        var hist = m.DownHistory;
        int bars = Math.Max(1, hist.Length / 2);
        float max = 64 * 1024;
        var vals = new float[bars];
        for (int i = 0; i < bars; i++)
        {
            float v = Math.Max(hist.ElementAtOrDefault(i * 2), hist.ElementAtOrDefault(i * 2 + 1));
            vals[i] = v;
            max = Math.Max(max, v);
        }

        var chart = new SKRect(r.Left + 14 * S, r.Top + 80 * S, r.Right - 14 * S, r.Bottom - 14 * S);
        // Light guide lines.
        for (int g = 0; g <= 2; g++)
        {
            float gy = chart.Bottom - chart.Height * g / 2f;
            Hline(chart.Left, chart.Right, gy);
        }
        float slot = chart.Width / bars, bw = Math.Max(2 * S, slot * 0.58f);
        for (int i = 0; i < bars; i++)
        {
            float h = Math.Max(2 * S, chart.Height * Clamp01(vals[i] / max));
            float bx = chart.Left + i * slot + (slot - bw) / 2;
            var br = new SKRect(bx, chart.Bottom - h, bx + bw, chart.Bottom);
            bool latest = i == bars - 1;
            RoundRect(br, Math.Min(bw / 2, 3 * S), latest ? IosGreen : IosGreen.WithAlpha(150));
        }
    }

    // =====================================================================
    // Clipboard history
    // =====================================================================

    private void DrawClipboard(SKRect b)
    {
        float padX = 20 * S;
        var items = _state.Clipboard.Items;

        float headY = b.Top + 30 * S;
        Text(Loc.T("tab.clipboard"), b.Left + padX, headY, _display, 17 * S, Fg);
        float tw = Measure(Loc.T("tab.clipboard"), _display, 17 * S);
        string mode = Loc.T(_state.Settings.ClipboardPersist ? "clip.disk" : "clip.memory");
        Text(mode, b.Left + padX + tw + 10 * S, headY, _text, 11 * S, Fg3);

        if (items.Count > 0)
        {
            string clr = Loc.T("clip.clear");
            float cw = Measure(clr, _textSemi, 12 * S) + 22 * S;
            var btn = new SKRect(b.Right - padX - cw, headY - 18 * S, b.Right - padX, headY + 6 * S);
            RoundRect(btn, btn.Height / 2, White(0.08f));
            Text(clr, btn.MidX, Base(btn.MidY, 12), _textSemi, 12 * S, Fg, SKTextAlign.Center);
            AddRegion(btn, () => _act.ClearClips());
        }

        var list = new SKRect(b.Left, headY + 12 * S, b.Right, b.Bottom);
        if (items.Count == 0)
        {
            Icon("\uE77F", b.MidX, list.Top + 46 * S, 26 * S, Fg3);
            Text(Loc.T("clip.empty"), b.MidX, list.Top + 84 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
            return;
        }

        float rowH = 46 * S;
        float scroll = BeginScroll(ViewKind.Clipboard, list, items.Count * rowH + 8 * S);
        float y = list.Top - scroll;

        for (int i = 0; i < items.Count; i++, y += rowH)
        {
            if (y + rowH < list.Top || y > list.Bottom) continue;
            var item = items[i];
            var row = new SKRect(b.Left + 10 * S, y + 2 * S, b.Right - 10 * S, y + rowH - 2 * S);
            int idx = i;

            AddRegion(new SKRect(row.Left, row.Top, row.Right - 36 * S, row.Bottom), () => _act.CopyClip(idx), radius: 12 * S);

            float x = row.Left + 12 * S;
            if (i == 0) Circle(x, row.MidY - 6 * S, 3 * S, Accent);
            float tx = x + 12 * S;
            float removeX = row.Right - 16 * S;
            float max = removeX - 18 * S - tx;
            string preview = OneLine(item.Text);
            Text(Truncate(preview, _text, 13 * S, max), tx, row.MidY - 2 * S, _text, 13 * S, Fg);
            string meta = Ago(item.CopiedAt);
            if (item.Text.Length > 60) meta += $" · {item.Text.Length} chars";
            Text(meta, tx, row.MidY + 13 * S, _text, 10.5f * S, Fg3);

            float show = Anim("clip.x." + i, Hot(row) ? 1 : 0, 14);
            if (show > 0.01f) Icon("\uE711", removeX, row.MidY, 10.5f * S, White(0.6f * show));
            AddRegion(new SKRect(removeX - 13 * S, row.MidY - 13 * S, removeX + 13 * S, row.MidY + 13 * S),
                () => _act.RemoveClip(idx), radius: 13 * S);

            if (i < items.Count - 1) Hline(tx, row.Right - 10 * S, y + rowH);
        }

        EndScroll(ViewKind.Clipboard, list);
    }

    // =====================================================================
    // Notification history
    // =====================================================================

    private void DrawNotifications(SKRect b)
    {
        float padX = 20 * S;
        var hist = _state.Notifications;
        var items = hist?.Items ?? Array.Empty<NotifEntry>();

        float headY = b.Top + 30 * S;
        Text(Loc.T("tab.notifications"), b.Left + padX, headY, _display, 17 * S, Fg);
        float tw = Measure(Loc.T("tab.notifications"), _display, 17 * S);
        string mode = Loc.T(_state.Settings.NotificationsPersist ? "clip.disk" : "clip.memory");
        Text(mode, b.Left + padX + tw + 10 * S, headY, _text, 11 * S, Fg3);

        if (items.Length > 0)
        {
            string clr = Loc.T("clip.clear");
            float cw = Measure(clr, _textSemi, 12 * S) + 22 * S;
            var btn = new SKRect(b.Right - padX - cw, headY - 18 * S, b.Right - padX, headY + 6 * S);
            RoundRect(btn, btn.Height / 2, White(0.08f));
            Text(clr, btn.MidX, Base(btn.MidY, 12), _textSemi, 12 * S, Fg, SKTextAlign.Center);
            AddRegion(btn, () => _act.ClearNotifications());
        }

        var list = new SKRect(b.Left, headY + 12 * S, b.Right, b.Bottom);
        if (items.Length == 0)
        {
            Icon("\uEA8F", b.MidX, list.Top + 46 * S, 26 * S, Fg3);
            Text(Loc.T(_state.NotifDenied ? "notif.denied" : "notif.empty"), b.MidX, list.Top + 84 * S, _text, 12.5f * S, Fg2, SKTextAlign.Center);
            return;
        }

        float rowH = 56 * S;
        float scroll = BeginScroll(ViewKind.Notifications, list, items.Length * rowH + 8 * S);
        float y = list.Top - scroll;

        for (int i = 0; i < items.Length; i++, y += rowH)
        {
            if (y + rowH < list.Top || y > list.Bottom) continue;
            var item = items[i];
            var row = new SKRect(b.Left + 10 * S, y + 2 * S, b.Right - 10 * S, y + rowH - 2 * S);

            AddRegion(new SKRect(row.Left, row.Top, row.Right - 36 * S, row.Bottom), () => _act.OpenNotification(item), radius: 12 * S);

            // App icon on a faint tile, like the live alert.
            float box = 34 * S;
            var ir = new SKRect(row.Left + 8 * S, row.MidY - box / 2, row.Left + 8 * S + box, row.MidY + box / 2);
            RoundRect(ir, 10 * S, White(0.07f));
            if (hist!.Icon(item) is { } img)
            {
                var inner = SKRect.Inflate(ir, -5 * S, -5 * S);
                using var p = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
                float sc = Math.Min(inner.Width / img.Width, inner.Height / img.Height);
                float w = img.Width * sc, h = img.Height * sc;
                _c.DrawImage(img, new SKRect(inner.MidX - w / 2, inner.MidY - h / 2, inner.MidX + w / 2, inner.MidY + h / 2), p);
            }
            else Icon("\uEA8F", ir.MidX, ir.MidY, 14 * S, Fg2);

            float tx = ir.Right + 12 * S;
            float removeX = row.Right - 16 * S;
            float show = Anim("notif.x." + i, Hot(row) ? 1 : 0, 14);
            string ago = Ago(item.At);
            float agoW = Measure(ago, _text, 10.5f * S);
            float agoRight = row.Right - 10 * S;
            Text(ago, agoRight, row.MidY - 7 * S, _text, 10.5f * S, Fade(Fg3, 1 - show), SKTextAlign.Right);

            float maxTitle = agoRight - agoW - 10 * S - tx;
            Text(Truncate(OneLine(item.Title), _textSemi, 13 * S, maxTitle), tx, row.MidY - 5 * S, _textSemi, 13 * S, Fg);
            string sub = item.Body.Length > 0 ? OneLine(item.Body) : item.App;
            float maxSub = removeX - 18 * S - tx;
            Text(Truncate(sub, _text, 11.5f * S, maxSub), tx, row.MidY + 12 * S, _text, 11.5f * S, Fg2);

            if (show > 0.01f) Icon("\uE711", removeX, row.MidY + 4 * S, 10.5f * S, White(0.6f * show));
            AddRegion(new SKRect(removeX - 13 * S, row.MidY - 13 * S, removeX + 13 * S, row.MidY + 17 * S),
                () => _act.RemoveNotification(item), radius: 13 * S);

            if (i < items.Length - 1) Hline(tx, row.Right - 10 * S, y + rowH);
        }

        EndScroll(ViewKind.Notifications, list);
    }

    // =====================================================================
    // Settings (iOS Settings style)
    // =====================================================================

    private const float RowH = 44;

    private void DrawSettings(SKRect b)
    {
        var st = _state.Settings;
        var list = new SKRect(b.Left, b.Top, b.Right, b.Bottom);
        float scroll = BeginScroll(ViewKind.Settings, list, _settingsContentH);
        float y = list.Top - scroll + 6 * S;
        float startY = y;
        float rowH = RowH * S;

        // Large title, scrolls away with the content.
        Text(Loc.T("tab.settings"), b.Left + 24 * S, y + 30 * S, _displayBold, 26 * S, Fg);
        y += 44 * S;

        // ---- Appearance ----
        y = SectionHeader(Loc.T("section.appearance"), y, b);
        var card = Card(y, rowH * 5, b);
        SwatchRow(card, y);
        y = NextRow(card, y);
        var styles = new[] { IslandStyle.Attached, IslandStyle.Floating };
        SegmentRow(card, y, Loc.T("settings.style"), new[] { Loc.T("style.Attached"), Loc.T("style.Floating") },
            Array.IndexOf(styles, st.Style), i => _act.SetStyle(styles[i]), "seg.style", "\uE7F4", IosGray);
        y = NextRow(card, y);
        SwitchRow(card, y, Loc.T("settings.artcolor"), st.UseArtColor, () => _act.SetUseArtColor(!st.UseArtColor), "sw.art", "\uE8D6", IosPink);
        y = NextRow(card, y);
        var langs = new[] { AppLanguage.Portuguese, AppLanguage.English };
        SegmentRow(card, y, Loc.T("settings.language"), new[] { "PT", "EN" },
            Array.IndexOf(langs, st.Language), i => _act.SetLanguage(langs[i]), "seg.lang", "\uE774", IosBlue);
        y = NextRow(card, y);
        var sides = new[] { IslandSide.Left, IslandSide.Center, IslandSide.Right };
        SegmentRow(card, y, Loc.T("settings.position"), new[] { Loc.T("pos.Left"), Loc.T("pos.Center"), Loc.T("pos.Right") },
            Array.IndexOf(sides, st.Position), i => _act.SetPosition(sides[i]), "seg.pos", "\uE8E3", IosIndigo);
        y += rowH;
        y = Footer(Loc.T("footer.style"), y, b);

        // ---- Tabs (near the top: it's what people look for to tidy the bar) ----
        y = SectionHeader(Loc.T("section.tabs"), y, b);
        var tabs = AppSettings.ToggleableTabs;
        card = Card(y, rowH * tabs.Length, b);
        for (int i = 0; i < tabs.Length; i++)
        {
            var t = tabs[i];
            SwitchRow(card, y, TabLabel(t), st.EnabledTabs.Contains(t), () => _act.ToggleTab(t), "sw.tab." + t, TabIcon(t), TabColor(t));
            y = i < tabs.Length - 1 ? NextRow(card, y) : y + rowH;
        }
        y = Footer(Loc.T("footer.tabs"), y, b);

        // ---- Behavior ----
        y = SectionHeader(Loc.T("section.behavior"), y, b);
        card = Card(y, rowH * 3, b);
        var modes = new[] { ExpandMode.Click, ExpandMode.Hover };
        SegmentRow(card, y, Loc.T("settings.expandmode"), new[] { Loc.T("expandmode.Click"), Loc.T("expandmode.Hover") },
            Array.IndexOf(modes, st.ExpandMode), i => _act.SetExpandMode(modes[i]), "seg.expand", "\uE962", IosTeal);
        y = NextRow(card, y);
        SwitchRow(card, y, Loc.T("settings.startup"), st.StartWithWindows,
            () => _act.SetStartWithWindows(!st.StartWithWindows), "sw.startup", "\uE7E8", IosGreen);
        y = NextRow(card, y);
        SwitchRow(card, y, Loc.T("settings.shrink"), st.ShrinkOverWindows,
            () => _act.SetShrinkOverWindows(!st.ShrinkOverWindows), "sw.shrink", "\uE73F", IosIndigo);
        y += rowH;
        y = Footer(Loc.T("footer.shrink"), y, b);

        // ---- Music ----
        y = SectionHeader(Loc.T("section.music"), y, b);
        card = Card(y, rowH, b);
        SwitchRow(card, y, Loc.T("settings.compactlyrics"), st.CompactLyrics,
            () => _act.SetCompactLyrics(!st.CompactLyrics), "sw.clyrics", "\uE8D6", IosPink);
        y += rowH;
        y = Footer(Loc.T("footer.lyrics"), y, b);

        // ---- Media apps ----
        y = SectionHeader(Loc.T("section.mediaapps"), y, b);
        var apps = MediaAppList();
        if (apps.Count == 0)
        {
            card = Card(y, rowH, b);
            Text(Loc.T("mediaapps.none"), card.Left + 16 * S, Base(y + rowH / 2, 13), _text, 13 * S, Fg3);
            y += rowH;
        }
        else
        {
            card = Card(y, rowH * apps.Count, b);
            for (int i = 0; i < apps.Count; i++)
            {
                string id = apps[i];
                bool browser = MediaApps.IsBrowser(id);
                SwitchRow(card, y, MediaApps.DisplayName(id), MediaApps.IsAllowed(st, id), () => _act.ToggleMediaApp(id),
                    "sw.mapp." + MediaApps.Key(id), browser ? "\uE774" : "\uE8D6", browser ? IosBlue : IosPink);
                y = i < apps.Count - 1 ? NextRow(card, y) : y + rowH;
            }
        }
        y = Footer(Loc.T("footer.mediaapps"), y, b);

        // ---- Downloads ----
        y = SectionHeader(Loc.T("section.downloads"), y, b);
        card = Card(y, rowH, b);
        if (_state.DownloadExtension)
            InfoRow(card, y, Loc.T("dl.ext.on"), "", "\uE896", IosTeal, Fg3);
        else
            ButtonRow(card, y, Loc.T("dl.ext"), Accent, () => _act.InstallBrowserExtension(), icon: "\uE896", tile: IosTeal);
        y += rowH;
        y = Footer(Loc.T("footer.downloads"), y, b);

        // ---- Phone (LocalSend) ----
        y = SectionHeader(Loc.T("section.phone"), y, b);
        var phones = _state.AllPhones;
        if (phones.Length == 0)
        {
            card = Card(y, rowH, b);
            InfoRow(card, y, Loc.T("ls.searching"), "", "\uE8EA", IosBlue, Fg3);
            y += rowH;
        }
        else
        {
            int np = Math.Min(phones.Length, 5);
            card = Card(y, rowH * np, b);
            for (int i = 0; i < np; i++)
            {
                var p = phones[i];
                InfoRow(card, y, p.Alias, p.IsQuickShare ? "Quick Share" : "LocalSend", p.IsMobile ? "\uE8EA" : "\uE7F8", p.IsQuickShare ? IosGreen : IosBlue, Fg3);
                y = i < np - 1 ? NextRow(card, y) : y + rowH;
            }
        }
        y = Footer(Loc.T("footer.phone"), y, b);

        // ---- Alerts ----
        y = SectionHeader(Loc.T("section.alerts"), y, b);
        var kinds = new[] { AlertKind.Volume, AlertKind.Brightness, AlertKind.Battery, AlertKind.Connection, AlertKind.Mic, AlertKind.Download };
        string[] kindKeys = { "alert.volume", "alert.brightness", "alert.battery", "alert.connection", "alert.mic", "alert.download" };
        string[] kindIcons = { "\uE767", "\uE706", "\uE83F", "\uE701", "\uE720", "\uE896" };
        SKColor[] kindColors = { IosPink, IosYellow, IosGreen, IosBlue, IosOrange, IosTeal };
        card = Card(y, rowH * kinds.Length, b);
        for (int i = 0; i < kinds.Length; i++)
        {
            var k = kinds[i];
            SwitchRow(card, y, Loc.T(kindKeys[i]), IsAlertOn(k), () => _act.ToggleAlert(k), "sw.alert." + k, kindIcons[i], kindColors[i]);
            y = i < kinds.Length - 1 ? NextRow(card, y) : y + rowH;
        }
        y += 22 * S;

        // ---- Calendar ----
        y = SectionHeader(Loc.T("section.calendar"), y, b);
        bool connected = !string.IsNullOrWhiteSpace(st.CalendarUrl);
        if (connected)
        {
            card = Card(y, rowH * 3, b);
            var cal = _state.Calendar;
            string status = cal.Status switch
            {
                CalendarStatus.Ok => cal.LastSync.ToString("HH:mm"),
                CalendarStatus.Loading => Loc.T("agenda.loading"),
                CalendarStatus.Error => Loc.T("update.failed"),
                _ => "",
            };
            InfoRow(card, y, Loc.T("settings.cal.connected"), status, "\uE787", IosRed,
                cal.Status == CalendarStatus.Error ? IosRed : Fg3);
            y = NextRow(card, y);
            SwitchRow(card, y, Loc.T("settings.cal.reminders"), st.CalendarReminders,
                () => _act.SetCalendarReminders(!st.CalendarReminders), "sw.calrem", "\uEA8F", IosOrange);
            y = NextRow(card, y);
            ButtonRow(card, y, Loc.T("settings.cal.remove"), IosRed, () => _act.DisconnectCalendar(), centered: true);
            y += rowH + 22 * S;
        }
        else
        {
            card = Card(y, rowH, b);
            ButtonRow(card, y, Loc.T("settings.cal.paste"), Accent, () => _act.PasteCalendarUrl(), icon: "\uE71B", tile: IosRed);
            y += rowH;
            y = Footer(Loc.T("settings.cal.help"), y, b);
        }

        // ---- Clipboard ----
        y = SectionHeader(Loc.T("section.clipboard"), y, b);
        card = Card(y, rowH, b);
        SwitchRow(card, y, Loc.T("settings.clippersist"), st.ClipboardPersist,
            () => _act.SetClipboardPersist(!st.ClipboardPersist), "sw.clip", "\uE77F", IosIndigo);
        y += rowH;
        y = Footer(Loc.T("footer.clipboard"), y, b);

        // ---- Notifications ----
        y = SectionHeader(Loc.T("section.notifications"), y, b);
        card = Card(y, rowH * 2, b);
        SwitchRow(card, y, Loc.T("settings.notifpersist"), st.NotificationsPersist,
            () => _act.SetNotificationsPersist(!st.NotificationsPersist), "sw.notifpersist", "\uEA8F", IosRed);
        y = NextRow(card, y);
        ButtonRow(card, y, Loc.T("settings.testnotif"), Accent, () => _act.TestNotification(), icon: "\uEA8F", tile: IosOrange);
        y += rowH;
        y = Footer(Loc.T("footer.notifications"), y, b);

        // ---- Updates ----
        y = SectionHeader(Loc.T("section.updates"), y, b);
        card = Card(y, rowH * 2, b);
        InfoRow(card, y, Loc.T("update.version"), AppVersion, "\uE946", IosGray, Fg3);
        y = NextRow(card, y);
        var us = _state.Update;
        string upLabel = us switch
        {
            UpdateStatus.Checking => Loc.T("update.checking"),
            UpdateStatus.Available => string.Format(Loc.T("update.install"), _state.UpdateVersion),
            UpdateStatus.Downloading => string.Format(Loc.T("update.downloadingpct"), (int)Math.Round(_state.UpdateProgress * 100)),
            UpdateStatus.Failed => Loc.T("update.retry"),
            _ => Loc.T("tray.checkupdate"),
        };
        var upColor = us is UpdateStatus.Checking or UpdateStatus.Downloading ? Fg3 : Accent;
        ButtonRow(card, y, upLabel, upColor, () => _act.UpdateAction(), icon: "\uE895",
            tile: us == UpdateStatus.Available ? IosGreen : IosBlue);
        if (us == UpdateStatus.UpToDate)
            Text(Loc.T("update.uptodate.short"), card.Right - 34 * S, Base(y + rowH / 2, 13), _text, 13 * S, Fg3, SKTextAlign.Right);
        y += rowH;
        y = Footer(Loc.T("footer.updates"), y, b);

        _settingsContentH = y - startY + 8 * S;
        EndScroll(ViewKind.Settings, list);
    }

    private float _settingsContentH = 1200;

    /// <summary>Apps configured before plus apps seen this run, music players first, then by name.</summary>
    private List<string> MediaAppList()
    {
        var all = new Dictionary<string, string>(); // key -> aumid
        foreach (var id in _state.MediaSeenApps) all[MediaApps.Key(id)] = id;
        foreach (var k in _state.Settings.MediaApps.Keys) all.TryAdd(k, k);
        return all.Values
            .OrderBy(id => MediaApps.IsBrowser(id) ? 1 : 0)
            .ThenBy(id => MediaApps.DisplayName(id), StringComparer.OrdinalIgnoreCase)
            .Take(12).ToList();
    }

    private static readonly string AppVersion =
        (typeof(Renderer).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
         ?? typeof(Renderer).Assembly.GetName().Version?.ToString() ?? "").Split('+')[0];

    private static SKColor TabColor(ViewKind v) => v switch
    {
        ViewKind.Music => IosPink,
        ViewKind.Timer => IosOrange,
        ViewKind.Tasks => IosBlue,
        ViewKind.Agenda => IosRed,
        ViewKind.Monitor => IosGreen,
        ViewKind.Clipboard => IosIndigo,
        ViewKind.Notifications => IosRed,
        ViewKind.Tray => IosTeal,
        ViewKind.Camera => IosGray,
        ViewKind.Assistant => IosPurple,
        _ => IosGray,
    };

    private float SectionHeader(string title, float y, SKRect b)
    {
        Text(title.ToUpperInvariant(), b.Left + 32 * S, y + 14 * S, _text, 11 * S, Fg3);
        return y + 22 * S;
    }

    /// <summary>Gray explanatory text under a group, like iOS Settings footers.</summary>
    private float Footer(string text, float y, SKRect b)
    {
        float ly = y + 18 * S;
        foreach (var line in Wrap(text, _text, 11 * S, b.Width - 64 * S))
        {
            Text(line, b.Left + 32 * S, ly, _text, 11 * S, Fg3);
            ly += 15 * S;
        }
        return ly + 14 * S;
    }

    private SKRect Card(float y, float h, SKRect b)
    {
        var r = new SKRect(b.Left + 16 * S, y, b.Right - 16 * S, y + h);
        RoundRect(r, 12 * S, new SKColor(255, 255, 255, 18));
        return r;
    }

    /// <summary>Advances to the next row, drawing the inset separator iOS uses.</summary>
    private float NextRow(SKRect card, float y)
    {
        y += RowH * S;
        Hline(card.Left + 52 * S, card.Right, y);
        return y;
    }

    private SKRect RowRect(SKRect card, float y) => new(card.Left, y, card.Right, y + RowH * S);

    /// <summary>App-icon style colored square with a white glyph.</summary>
    private void IconTile(float left, float cy, string glyph, SKColor color)
    {
        float s = 27 * S;
        var r = new SKRect(left, cy - s / 2, left + s, cy + s / 2);
        using (var p = new SKPaint { IsAntialias = true })
        {
            p.Shader = SKShader.CreateLinearGradient(new SKPoint(0, r.Top), new SKPoint(0, r.Bottom),
                new[] { Lerp(color, SKColors.White, 0.12f), color }, null, SKShaderTileMode.Clamp);
            _c.DrawRoundRect(r, 7 * S, 7 * S, p);
        }
        Icon(glyph, r.MidX, r.MidY, 14 * S, SKColors.White);
    }

    private float RowLabelX(SKRect card) => card.Left + 52 * S;

    private void SwitchRow(SKRect card, float y, string label, bool on, Action toggle, string key, string icon, SKColor tile)
    {
        var row = RowRect(card, y);
        IconTile(card.Left + 14 * S, row.MidY, icon, tile);
        Text(label, RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);
        Switch(card.Right - 14 * S, row.MidY, on, key);
        AddRegion(SKRect.Inflate(row, -3 * S, -2 * S), toggle, radius: 10 * S);
    }

    private void SegmentRow(SKRect card, float y, string label, string[] options, int selected,
        Action<int> pick, string key, string icon, SKColor tile)
    {
        var row = RowRect(card, y);
        IconTile(card.Left + 14 * S, row.MidY, icon, tile);
        Text(label, RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);
        float segW = 0;
        foreach (var o in options) segW = Math.Max(segW, Measure(o, _textSemi, 12 * S));
        segW = (segW + 22 * S) * options.Length;
        var seg = new SKRect(card.Right - 12 * S - segW, row.MidY - 14 * S, card.Right - 12 * S, row.MidY + 14 * S);
        Segmented(seg, options, Math.Max(0, selected), pick, key);
    }

    private void InfoRow(SKRect card, float y, string label, string value, string icon, SKColor tile, SKColor valueColor)
    {
        var row = RowRect(card, y);
        IconTile(card.Left + 14 * S, row.MidY, icon, tile);
        Text(label, RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);
        Text(value, card.Right - 14 * S, Base(row.MidY, 13), _text, 13 * S, valueColor, SKTextAlign.Right);
    }

    private void ButtonRow(SKRect card, float y, string label, SKColor color, Action onClick,
        string? icon = null, SKColor? tile = null, bool centered = false)
    {
        var row = RowRect(card, y);
        if (centered)
        {
            Text(label, row.MidX, Base(row.MidY, 14), _text, 14 * S, color, SKTextAlign.Center);
        }
        else
        {
            if (icon != null) IconTile(card.Left + 14 * S, row.MidY, icon, tile ?? color);
            Text(label, icon != null ? RowLabelX(card) : card.Left + 16 * S, Base(row.MidY, 14), _text, 14 * S, color);
            Icon("\uE76C", card.Right - 18 * S, row.MidY, 10 * S, Fg3); // disclosure chevron
        }
        AddRegion(SKRect.Inflate(row, -3 * S, -2 * S), onClick, radius: 10 * S);
    }

    private void SwatchRow(SKRect card, float y)
    {
        var row = RowRect(card, y);
        IconTile(card.Left + 14 * S, row.MidY, "\uE790", Accent);
        Text(Loc.T("settings.accent"), RowLabelX(card), Base(row.MidY, 14), _text, 14 * S, Fg);

        var palette = AppSettings.AccentPalette;
        float r = 9 * S, gap = 8 * S;
        int count = palette.Length + 1;
        float x = card.Right - 14 * S - (count * r * 2 + (count - 1) * gap) + r;
        int current = _state.Settings.AccentArgb;

        void Swatch(SKColor fill, bool selected, Action onClick, bool plus)
        {
            float sel = Anim("swatch." + (int)(x / S), selected ? 1 : 0, 16);
            if (sel > 0.01f)
                using (var ring = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 2 * S, Color = White(sel) })
                    _c.DrawCircle(x, row.MidY, r + 3 * S, ring);
            Circle(x, row.MidY, r - sel * 1.5f * S, fill);
            if (plus) Icon("\uE710", x, row.MidY, 9 * S, Fg);
            AddRegion(new SKRect(x - r - 4 * S, row.MidY - r - 4 * S, x + r + 4 * S, row.MidY + r + 4 * S), onClick, radius: r + 4 * S);
            x += r * 2 + gap;
        }

        foreach (var argb in palette)
        {
            int picked = argb;
            Swatch((SKColor)(uint)argb, argb == current, () => _act.SetAccent(picked), false);
        }
        bool custom = Array.IndexOf(palette, current) < 0;
        Swatch(custom ? (SKColor)(uint)current : White(0.14f), custom, () => _act.PickCustomAccent(), !custom);
    }

    private bool IsAlertOn(AlertKind kind) => kind switch
    {
        AlertKind.Volume => _state.Settings.AlertVolume,
        AlertKind.Brightness => _state.Settings.AlertBrightness,
        AlertKind.Battery => _state.Settings.AlertBattery,
        AlertKind.Connection => _state.Settings.AlertConnection,
        AlertKind.Mic => _state.Settings.AlertMic,
        AlertKind.Download => _state.Settings.AlertDownload,
        _ => true,
    };

    // =====================================================================
    // Toast
    // =====================================================================

    private void DrawToast(SKRect rect)
    {
        if (_state.ToastExpiryTicks == 0) return;
        long remaining = _state.ToastExpiryTicks - DateTime.UtcNow.Ticks;
        if (remaining <= 0) return;
        // Animate the fades; just wake up for the fade-out during the hold.
        float remMs0 = remaining / (float)TimeSpan.TicksPerMillisecond;
        float elapsed0 = _state.ToastDurationMs - remMs0;
        if (elapsed0 < 160f || remMs0 < 280f) _animating = true;
        else RequestWake((remMs0 - 280f) / 1000f);

        float totalMs = _state.ToastDurationMs, fadeIn = 160f, fadeOut = 280f;
        float remMs = remaining / (float)TimeSpan.TicksPerMillisecond;
        float elapsed = totalMs - remMs;
        float f = elapsed < fadeIn ? elapsed / fadeIn : remMs < fadeOut ? remMs / fadeOut : 1f;
        f = EaseOut(Clamp01(f));
        if (f <= 0.01f) return;

        string icon = _state.ToastIcon, label = _state.ToastText;
        float size = 12.5f * S, h = 30 * S, padX = 14 * S;
        float iw = Measure(icon, _icons, 12 * S);
        float w = iw + 7 * S + Measure(label, _textSemi, size) + padX * 2;
        float top = rect.Top + 10 * S - (1 - f) * 6 * S;
        var chip = new SKRect(rect.MidX - w / 2, top, rect.MidX + w / 2, top + h);

        BeginLayer(f, 0);
        using (var sh = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 120), MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 8 * S) })
            _c.DrawRoundRect(new SKRect(chip.Left, chip.Top + 3 * S, chip.Right, chip.Bottom + 3 * S), h / 2, h / 2, sh);
        RoundRect(chip, h / 2, new SKColor(38, 38, 42));
        Icon(icon, chip.Left + padX + iw / 2, chip.MidY, 12 * S, Accent);
        Text(label, chip.Left + padX + iw + 7 * S, Base(chip.MidY, 12.5f), _textSemi, size, Fg);
        _c.Restore();
    }

    // =====================================================================
    // Controls
    // =====================================================================

    /// <summary>iOS segmented control: gray track, lighter sliding thumb, white labels.</summary>
    private void Segmented(SKRect r, string[] options, int selected, Action<int> pick, string key)
    {
        RoundRect(r, Math.Min(9 * S, r.Height / 2), new SKColor(118, 118, 128, 60));
        float w = r.Width / options.Length;
        float pos = Anim(key, selected, 18);
        var ind = new SKRect(r.Left + pos * w + 2 * S, r.Top + 2 * S, r.Left + (pos + 1) * w - 2 * S, r.Bottom - 2 * S);
        using (var sh = new SKPath())
        {
            sh.AddRoundRect(ind, 7 * S, 7 * S);
            SoftShadow(sh, new SKColor(0, 0, 0, 70), 3 * S, 1.5f * S, "seg");
        }
        RoundRect(ind, Math.Min(7 * S, ind.Height / 2), new SKColor(99, 99, 104));

        // Hairline dividers between unselected neighbors.
        for (int i = 1; i < options.Length; i++)
        {
            if (i == selected || i == selected + 1) continue;
            float dx = r.Left + i * w;
            using var dp = new SKPaint { IsAntialias = true, Color = White(0.14f), StrokeWidth = 1 * S };
            _c.DrawLine(dx, r.Top + 8 * S, dx, r.Bottom - 8 * S, dp);
        }

        for (int i = 0; i < options.Length; i++)
        {
            var seg = new SKRect(r.Left + i * w, r.Top, r.Left + (i + 1) * w, r.Bottom);
            float near = Clamp01(1 - Math.Abs(pos - i));
            Text(Truncate(options[i], _textSemi, 12 * S, w - 8 * S), seg.MidX, Base(seg.MidY, 12),
                near > 0.5f ? _textSemi : _text, 12 * S, Lerp(Fg2, Fg, near), SKTextAlign.Center);
            int idx = i;
            AddRegion(seg, () => pick(idx), radius: 7 * S, hover: i != selected);
        }
    }

    /// <summary>iOS switch: green when on, with a soft-shadowed white knob.</summary>
    private void Switch(float right, float cy, bool on, string key)
    {
        float w = 44 * S, h = 26 * S;
        var r = new SKRect(right - w, cy - h / 2, right, cy + h / 2);
        float t = Anim(key, on ? 1 : 0, 16);
        RoundRect(r, h / 2, Lerp(new SKColor(120, 120, 128, 82), IosGreen, t));
        float kr = h / 2 - 2 * S;
        float kx = r.Left + h / 2 + t * (w - h);
        Circle(kx, cy + 1 * S, kr, new SKColor(0, 0, 0, 50));
        Circle(kx, cy, kr, SKColors.White);
    }

    /// <summary>
    /// Clock-app style round button: tinted fill with a thin concentric ring and
    /// a label; shrinks slightly while pressed.
    /// </summary>
    private void RoundButton(float cx, float cy, float r, string label, SKColor tint, bool tinted, Action onClick)
    {
        var hit = new SKRect(cx - r - 5 * S, cy - r - 5 * S, cx + r + 5 * S, cy + r + 5 * S);
        bool pressed = Hot(hit) && _state.PointerDown;
        float k = Anim($"rb:{(int)(cx / S)}", pressed ? 0.92f : 1f, 24);
        float rr = r * k;
        var fill = tinted ? tint.WithAlpha(60) : White(0.16f);
        Circle(cx, cy, rr, fill);
        using (var ring = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = 1.5f * S, Color = fill })
            _c.DrawCircle(cx, cy, rr + 4 * S, ring);
        Text(Truncate(label, _textSemi, 13 * S, rr * 1.8f), cx, Base(cy, 13), _textSemi, 13 * S * k,
            tinted ? Lerp(tint, SKColors.White, 0.08f) : Fg, SKTextAlign.Center);
        AddRegion(hit, onClick, radius: r + 5 * S);
    }

    /// <summary>Small circular stepper button.</summary>
    private void MiniButton(float cx, float cy, string glyph, Action onClick)
    {
        float r = 11 * S;
        Circle(cx, cy, r, White(0.12f));
        Icon(glyph, cx, cy, 8.5f * S, Fg);
        AddRegion(new SKRect(cx - r - 2 * S, cy - r - 2 * S, cx + r + 2 * S, cy + r + 2 * S), onClick, radius: r + 2 * S);
    }

    /// <summary>Borderless text button (iOS navigation-bar style).</summary>
    private void TextButton(string label, float x, float cy, SKTypeface tf, SKColor color, SKTextAlign align, Action onClick)
    {
        float w = Measure(label, tf, 14 * S);
        Text(label, x, Base(cy, 14), tf, 14 * S, color, align);
        float left = align == SKTextAlign.Right ? x - w : align == SKTextAlign.Center ? x - w / 2 : x;
        AddRegion(new SKRect(left - 8 * S, cy - 14 * S, left + w + 8 * S, cy + 14 * S), onClick, radius: 10 * S);
    }

    private void IconButton(string glyph, float cx, float cy, float size, float hitR, Action onClick)
    {
        Icon(glyph, cx, cy, size, Fg);
        AddRegion(new SKRect(cx - hitR, cy - hitR, cx + hitR, cy + hitR), onClick, radius: hitR);
    }

    private void MiniRing(float cx, float cy, float r, float progress, SKColor color)
    {
        float stroke = Math.Max(2f * S, r * 0.32f);
        var oval = new SKRect(cx - r, cy - r, cx + r, cy + r);
        using (var t = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = color.WithAlpha(55) })
            _c.DrawOval(oval, t);
        if (progress > 0.001f)
        {
            using var a = new SKPaint { IsAntialias = true, IsStroke = true, StrokeWidth = stroke, Color = color, StrokeCap = SKStrokeCap.Round };
            _c.DrawArc(oval, -90, 360 * progress, false, a);
        }
    }

    // =====================================================================
    // Scrolling
    // =====================================================================

    /// <summary>Clips to <paramref name="area"/> and returns the eased scroll offset to draw with.</summary>
    /// <param name="key">Separate easing for another page sharing the view's scroll slot.</param>
    private float BeginScroll(ViewKind v, SKRect area, float contentH, string? key = null)
    {
        float max = Math.Max(0, contentH - area.Height);
        _maxScroll[(int)v] = max;
        float target = Math.Clamp(_state.Scroll[(int)v], 0, max);
        _state.Scroll[(int)v] = target;
        float shown = Anim("scroll." + (key ?? v.ToString()), target, 20);

        _c.Save();
        _c.ClipRect(area);
        _regionClip = area;
        return shown;
    }

    private void EndScroll(ViewKind v, SKRect area, string? key = null)
    {
        _regionClip = null;
        _c.Restore();

        float max = _maxScroll[(int)v];
        if (max <= 0.5f) return;
        float scroll = _anim.TryGetValue("scroll." + (key ?? v.ToString()), out var s) ? s : 0;
        float trackTop = area.Top + 6 * S, trackBottom = area.Bottom - 6 * S;
        float trackH = trackBottom - trackTop;
        float thumbH = Math.Max(24 * S, trackH * area.Height / (area.Height + max));
        float ty = trackTop + (trackH - thumbH) * Clamp01(scroll / max);
        float x = area.Right - 5 * S;
        RoundRect(new SKRect(x - 1.5f * S, ty, x + 1.5f * S, ty + thumbH), 1.5f * S, White(0.2f));
    }

    // =====================================================================
    // Hit regions & hover
    // =====================================================================

    private bool InRegionClip(SKRect local) =>
        _regionClip is not { } clip || (local.MidY >= clip.Top && local.MidY <= clip.Bottom);

    /// <summary>Whether the pointer is over <paramref name="local"/> (in the current canvas space).</summary>
    private bool Hot(SKRect local)
    {
        if (!_interactive || !_state.PointerInside || !InRegionClip(local)) return false;
        var m = _c.TotalMatrix.MapRect(local);
        return m.Contains(_state.PointerX, _state.PointerY);
    }

    /// <summary>
    /// Registers a click target and paints its hover/press feedback: a soft
    /// highlight that eases in on hover and deepens while pressed.
    /// </summary>
    private void AddRegion(SKRect local, Action onClick, float radius = -1, bool hover = true, bool dark = false)
    {
        if (!_interactive || !InRegionClip(local)) return;
        _regions.Add(new HitRegion { Rect = _c.TotalMatrix.MapRect(local), OnClick = onClick });
        if (!hover) return;

        bool hot = Hot(local);
        float target = hot ? (_state.PointerDown ? 2f : 1f) : 0f;
        string key = $"hv:{(int)(local.Left / 2)}:{(int)(local.Top / 2)}:{(int)(local.Width / 2)}";
        float v = AnimFrom(key, target, 0f, 20);
        if (v < 0.01f) return;

        float rad = radius >= 0 ? radius : Math.Min(local.Width, local.Height) / 2f;
        var col = dark ? new SKColor(0, 0, 0, (byte)(28 * v)) : White(0.07f * v);
        RoundRect(local, rad, col);
    }

    private void AddDragRegion(SKRect local, Action<float> onDrag, Action<float> onCommit)
    {
        if (!_interactive || !InRegionClip(local)) return;
        _regions.Add(new HitRegion { Rect = _c.TotalMatrix.MapRect(local), OnDrag = onDrag, OnDragCommit = onCommit });
    }

    /// <summary>Converts a 0..1 fraction across the padded hit rect into a fraction across the track.</summary>
    private static float BarFraction(SKRect hit, float barLeft, float barRight, float hitFraction)
    {
        float x = hit.Left + hit.Width * hitFraction;
        float span = barRight - barLeft;
        return span <= 0 ? 0 : Clamp01((x - barLeft) / span);
    }

    // =====================================================================
    // Animation helpers
    // =====================================================================

    private float Anim(string key, float target, float speed = 16f) => AnimFrom(key, target, target, speed);

    /// <summary>
    /// Like <see cref="Anim"/> but doesn't demand vsync-rate frames: for
    /// decorative motion (waveform) whose caller schedules its own wake-ups.
    /// </summary>
    private float AnimQuiet(string key, float target, float speed)
    {
        bool was = _animating;
        float v = AnimFrom(key, target, target, speed);
        _animating = was;
        return v;
    }

    /// <summary>Exponentially eases a named value toward <paramref name="target"/>.</summary>
    private float AnimFrom(string key, float target, float initial, float speed)
    {
        _touched.Add(key);
        if (!_anim.TryGetValue(key, out float v)) v = initial;
        float k = 1f - MathF.Exp(-speed * _dt);
        v += (target - v) * k;
        if (MathF.Abs(target - v) < 0.002f * Math.Max(1f, MathF.Abs(target))) v = target;
        else _animating = true;
        _anim[key] = v;
        return v;
    }

    /// <summary>Drops values that weren't used this frame (their element is gone).</summary>
    private void PruneAnimations()
    {
        if (_anim.Count != _touched.Count)
        {
            foreach (var k in _anim.Keys.ToList())
                if (!_touched.Contains(k)) _anim.Remove(k);
        }
        _touched.Clear();
    }

    private readonly Stack<SKPaint?> _layerPaints = new();

    /// <summary>Saves the canvas, optionally into a faded/blurred layer. Pair with _c.Restore().</summary>
    private void BeginLayer(float alpha, float blur, SKRect? bounds = null)
    {
        if (alpha >= 0.999f && blur < 0.3f)
        {
            _c.Save();
            return;
        }
        using var p = new SKPaint { Color = SKColors.White.WithAlpha((byte)(Clamp01(alpha) * 255)) };
        if (blur >= 0.3f) p.ImageFilter = SKImageFilter.CreateBlur(blur, blur);
        // Bounding the layer keeps offscreen work (and the blur) to the island,
        // not the whole transparent window. Skia copies the paint at SaveLayer.
        if (bounds is { } b) _c.SaveLayer(SKRect.Inflate(b, 2 * S, 2 * S), p);
        else _c.SaveLayer(p);
    }

    // =====================================================================
    // Drawing primitives
    // =====================================================================

    // Reused paints for text (allocating a paint per draw call adds up fast).
    private readonly SKPaint _tp = new() { IsAntialias = true, SubpixelText = true, LcdRenderText = false };
    private readonly SKPaint _mp = new();
    private readonly Dictionary<(string, SKTypeface, float), float> _measureCache = new();
    private readonly Dictionary<(string, SKTypeface, float, int), string> _truncCache = new();

    private void Text(string s, float x, float y, SKTypeface tf, float size, SKColor color,
        SKTextAlign align = SKTextAlign.Left)
    {
        if (color.Alpha == 0 || string.IsNullOrEmpty(s)) return;
        s = StripInvisible(s);
        _tp.Color = color;
        _tp.TextSize = size;
        var runs = Runs(s, tf);
        if (runs == null)
        {
            _tp.Typeface = tf;
            _tp.TextAlign = align;
            _c.DrawText(s, x, y, _tp);
            return;
        }

        // Mixed scripts: draw each run in a font that has its glyphs.
        float total = Measure(s, tf, size);
        float cx = align == SKTextAlign.Center ? x - total / 2 : align == SKTextAlign.Right ? x - total : x;
        _tp.TextAlign = SKTextAlign.Left;
        foreach (var (text, face) in runs)
        {
            _tp.Typeface = face;
            _c.DrawText(text, cx, y, _tp);
            cx += _tp.MeasureText(text);
        }
    }

    /// <summary>Draws an icon-font glyph centered on (cx, cy).</summary>
    private void Icon(string glyph, float cx, float cy, float size, SKColor color)
    {
        if (color.Alpha == 0) return;
        _tp.Color = color;
        _tp.Typeface = _icons;
        _tp.TextSize = size;
        _tp.TextAlign = SKTextAlign.Center;
        var bounds = new SKRect();
        _tp.MeasureText(glyph, ref bounds);
        float y = bounds.Height > 0 ? cy - bounds.MidY : cy + size * 0.36f;
        _c.DrawText(glyph, cx, y, _tp);
    }

    /// <summary>Baseline that vertically centers text of the given (logical) size on cy.</summary>
    private float Base(float cy, float logicalSize, bool icon = false) =>
        cy + logicalSize * S * (icon ? 0.36f : 0.35f);

    private float Measure(string s, SKTypeface tf, float size)
    {
        s = StripInvisible(s);
        var key = (s, tf, size);
        if (_measureCache.TryGetValue(key, out float w)) return w;
        _mp.TextSize = size;
        var runs = Runs(s, tf);
        if (runs == null)
        {
            _mp.Typeface = tf;
            w = _mp.MeasureText(s);
        }
        else
        {
            w = 0;
            foreach (var (text, face) in runs) { _mp.Typeface = face; w += _mp.MeasureText(text); }
        }
        if (_measureCache.Count > 4000) _measureCache.Clear();
        _measureCache[key] = w;
        return w;
    }

    private void RoundRect(SKRect r, float radius, SKColor color)
    {
        using var p = new SKPaint { IsAntialias = true, Color = color };
        _c.DrawRoundRect(r, radius, radius, p);
    }

    private void Circle(float x, float y, float r, SKColor color)
    {
        if (r <= 0) return;
        using var p = new SKPaint { IsAntialias = true, Color = color };
        _c.DrawCircle(x, y, r, p);
    }

    private void Hline(float x0, float x1, float y)
    {
        using var p = new SKPaint { IsAntialias = true, Color = Hairline, StrokeWidth = Math.Max(1f, 0.8f * S) };
        _c.DrawLine(x0, y, x1, y, p);
    }

    private void DrawRoundImage(SKImage img, SKRect dst, float radius)
    {
        _c.Save();
        _c.ClipRoundRect(new SKRoundRect(dst, radius, radius), SKClipOperation.Intersect, true);
        var src = FitCover(img.Width, img.Height, dst);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
        _c.DrawImage(img, src, paint);
        _c.Restore();
    }

    private static SKRect FitCover(float imgW, float imgH, SKRect dst)
    {
        float scale = Math.Max(dst.Width / imgW, dst.Height / imgH);
        float w = imgW * scale, h = imgH * scale;
        float x = dst.MidX - w / 2f, y = dst.MidY - h / 2f;
        return new SKRect(x, y, x + w, y + h);
    }

    private string Truncate(string s, SKTypeface tf, float size, float maxWidth)
    {
        if (maxWidth <= 0) return "";
        if (Measure(s, tf, size) <= maxWidth) return s;
        var key = (s, tf, size, (int)maxWidth);
        if (_truncCache.TryGetValue(key, out var cached)) return cached;
        const string ell = "…";
        // Binary search the longest prefix that fits.
        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (mid < s.Length && char.IsLowSurrogate(s[mid])) mid--; // keep surrogate pairs whole
            if (mid <= lo) { hi = lo; break; }
            if (Measure(s[..mid] + ell, tf, size) <= maxWidth) lo = mid; else hi = mid - 1;
        }
        string result = lo == 0 ? ell : s[..lo].TrimEnd() + ell;
        if (_truncCache.Count > 1000) _truncCache.Clear();
        _truncCache[key] = result;
        return result;
    }

    private List<string> Wrap(string text, SKTypeface tf, float size, float maxW)
    {
        // Break opportunities: after spaces, and around Chinese/Japanese
        // characters (those scripts don't use spaces between words).
        var tokens = new List<string>();
        var sb = new System.Text.StringBuilder();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            string el = e.GetTextElement();
            bool cjk = IsCjk(el);
            if (cjk && sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
            sb.Append(el);
            if (el == " " || cjk) { tokens.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());

        var lines = new List<string>();
        var line = "";
        foreach (var tok in tokens)
        {
            string t = line + tok;
            if (line.Trim().Length == 0 || Measure(t.TrimEnd(), tf, size) <= maxW) line = t;
            else { lines.Add(line.TrimEnd()); line = tok.TrimStart(); }
        }
        if (line.Trim().Length > 0) lines.Add(line.TrimEnd());
        return lines;
    }

    private static bool IsCjk(string el)
    {
        if (el.Length == 0) return false;
        int cp = char.ConvertToUtf32(el, 0);
        return cp is >= 0x3000 and <= 0x30FF   // CJK punctuation, Hiragana, Katakana
            or >= 0x3400 and <= 0x4DBF          // CJK Extension A
            or >= 0x4E00 and <= 0x9FFF          // CJK Unified Ideographs
            or >= 0xF900 and <= 0xFAFF          // CJK Compatibility Ideographs
            or >= 0xFF00 and <= 0xFFEF          // full-width forms
            or >= 0x20000 and <= 0x2FA1F;       // CJK Extensions B+
    }

    // =====================================================================
    // Color & math utils
    // =====================================================================

    private static float Clamp01(float v) => v < 0 ? 0 : (v > 1 ? 1 : v);
    private static float EaseOut(float t) => 1 - (1 - t) * (1 - t) * (1 - t);

    private static SKColor Lerp(SKColor a, SKColor b, float t)
    {
        t = Clamp01(t);
        return new SKColor(
            (byte)(a.Red + (b.Red - a.Red) * t),
            (byte)(a.Green + (b.Green - a.Green) * t),
            (byte)(a.Blue + (b.Blue - a.Blue) * t),
            (byte)(a.Alpha + (b.Alpha - a.Alpha) * t));
    }

    /// <summary>Readable foreground for text drawn on top of <paramref name="bg"/>.</summary>
    private static SKColor OnColor(SKColor bg)
    {
        double lum = (0.2126 * bg.Red + 0.7152 * bg.Green + 0.0722 * bg.Blue) / 255.0;
        return lum > 0.62 ? new SKColor(12, 12, 14) : SKColors.White;
    }

    // =====================================================================
    // Formatting
    // =====================================================================

    private static CultureInfo Culture => Loc.Lang == AppLanguage.English
        ? CultureInfo.GetCultureInfo("en-US") : CultureInfo.GetCultureInfo("pt-BR");

    private static string WeatherGlyph(int code) => code switch
    {
        0 => "\uE706",
        1 or 2 or 3 => "\uE753",
        45 or 48 => "\uE753",
        >= 51 and <= 67 => "\uEB42",
        >= 71 and <= 77 => "\uE753",
        >= 80 and <= 82 => "\uEB42",
        85 or 86 => "\uE753",
        >= 95 => "\uE945",
        _ => "\uE753",
    };

    private static double ComputeElapsed(MediaSnapshot media) => media.ElapsedNow();

    private static string FormatDate(DateTime d)
    {
        var today = DateTime.Today;
        if (d.Date == today) return Loc.T("date.today");
        if (d.Date == today.AddDays(1)) return Loc.T("date.tomorrow");
        if (d.Date == today.AddDays(-1)) return Loc.T("date.yesterday");
        return d.ToString("ddd, d MMM", Culture);
    }

    private static string FormatLongDate(DateTime d) => d.ToString("ddd, d MMM", Culture);

    private static string FormatDue(TaskItem item)
    {
        if (item.DueAt is not { } d) return "";
        string date = FormatDate(d);
        return item.HasTime ? $"{date} {d:HH:mm}" : date;
    }

    /// <summary>"12 min", "2 h 5 min", "3 d".</summary>
    private static string FormatSpan(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalMinutes < 60) return $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} min";
        if (t.TotalHours < 24)
        {
            int h = (int)t.TotalHours, m = t.Minutes;
            return m == 0 ? $"{h} h" : $"{h} h {m} min";
        }
        return $"{(int)t.TotalDays} d";
    }

    private static string Ago(DateTime when)
    {
        var t = DateTime.Now - when;
        if (t.TotalMinutes < 1) return Loc.T("ago.now");
        if (t.TotalHours < 1) return string.Format(Loc.T("ago.min"), (int)t.TotalMinutes);
        if (t.TotalDays < 1) return string.Format(Loc.T("ago.hour"), (int)t.TotalHours);
        return string.Format(Loc.T("ago.day"), (int)t.TotalDays);
    }

    private static string OneLine(string s)
    {
        var sb = new System.Text.StringBuilder(Math.Min(s.Length, 200));
        bool space = false;
        foreach (char ch in s)
        {
            if (sb.Length >= 200) break;
            if (char.IsWhiteSpace(ch)) { if (!space && sb.Length > 0) sb.Append(' '); space = true; }
            else { sb.Append(ch); space = false; }
        }
        return sb.ToString().TrimEnd();
    }
}
